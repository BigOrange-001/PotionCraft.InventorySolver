using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    // A small final turn costs some extra grains but can recover the
    // angular margin lost when a swamp changes the stop across frame rates.
    internal static RecipeStep[]? CenterFinish(SearchRequest request,RecipeStep[] script)
    {
        if (request.ExactSkirts==0 || !request.SafeOnly || script.Length<2 ||
            request.Compound?.Find(script[^1].IngredientId) is not {Tier:3} goal) return null;
        var last=script[^1];
        int n=script.Length-(script[^2].Action==RecipeAction.Salt ? 2 : 1);
        if (n<1) return null;
        var salt=request.World.Salts;
        var start=script[n-1].ExpectedAngle;
        float delta=TierRules.DeltaAngle(start,goal.Target.Rotation);
        float rate=delta<0 ? salt.SunDeltaDegrees : salt.MoonDeltaDegrees;
        if (Math.Abs(rate)<.0001f) return null;
        int grains=(int)Math.Round(delta/rate);
        float angle=start+grains*rate;
        if (grains<0 || Math.Abs(TierRules.DeltaAngle(last.ExpectedAngle,angle))<.001f) return null;
        var result=script.Take(n).ToList();
        if (grains>0)
            result.Add(new RecipeStep(delta<0 ? salt.SunId : salt.MoonId,delta<0 ? salt.SunName : salt.MoonName,
                0,"旋转至目标角度",last.ExpectedPosition,RecipeAction.Salt,angle,amount:grains,
                expectedRemainingPathLength:last.ExpectedRemainingPathLength));
        result.Add(new RecipeStep(last.IngredientId,last.Name,0,last.Instruction,last.ExpectedPosition,
            RecipeAction.Collect,angle,amount:last.Amount,expectedRemainingPathLength:last.ExpectedRemainingPathLength));
        return result.ToArray();
    }

    // Rebind the markers after shifting the last spoon stop. A slightly
    // longer or shorter stir can put both the nominal stop and the late
    // trigger ticks within the same grade-III circle.
    private static IEnumerable<RecipeStep[]> FinishOffsets(SearchRequest request,RecipeStep[] original)
    {
        var centered=CenterFinish(request,original);
        if (centered==null) yield break;
        yield return centered;
        int i=centered.Length-(centered[^2].Action==RecipeAction.Salt ? 3 : 2);
        if (i<0 || centered[i] is not {Action:RecipeAction.Stir, StirToEnd:false} stir) yield break;
        foreach (float d in new[]{.012f,-.012f,.024f,-.024f})
        {
            if (stir.TravelDistance+d<.005f) continue;
            var trial=(RecipeStep[])centered.Clone();
            trial[i]=new RecipeStep(stir.IngredientId,stir.Name,0,stir.Instruction,stir.ExpectedPosition,
                RecipeAction.Stir,stir.ExpectedAngle,stir.TravelDistance+d,false);
            if (SolverRoutes.Replay(request,trial) is {} rebound) yield return rebound;
        }
    }

    private sealed partial class SkirtTour
    {
        // For cuts c,d in the remaining curve the displacement is a sum of
        // two independently rotated chords, C(c) and C(d)-C(c). A triangle
        // with the target vector as base gives both feasible headings. Only
        // then do we round to salt grains and run the real simulator.
        private sealed class Anchor
        {
            internal readonly int Index, Cost;
            internal readonly Step Pose;
            internal Anchor(int index,int cost,Step pose) { Index=index; Cost=cost; Pose=pose; }
        }
        private readonly List<Anchor> _anchors=new();
        private readonly Random _tweak=new(91407);
        private RecipePlan? _anchored;
        private int _anchorCursor;

        private void SetAnchors(RecipePlan plan)
        {
            _anchored=plan;
            _anchors.Clear();
            _anchorCursor=0;
            var steps=plan.Steps;
            int start=0,cost=0;
            var paid=new int[steps.Count];
            for (int i=0;i<steps.Count;i++)
            {
                var s=steps[i];
                if (s.Action==RecipeAction.Ingredient || i+1<steps.Count && s.Action==RecipeAction.Collect) start=i;
                if (s.Action==RecipeAction.Salt) cost+=s.Amount;
                paid[i]=cost;
            }
            void Observe(int i,Point2 at,float angle,float hp,Polyline tail)
            {
                if (i<start || i+1>=steps.Count || cost==paid[i] || tail.Length<.25f) return;
                if (i!=start && steps[i+1].Action!=RecipeAction.Salt &&
                    steps[i].Action!=RecipeAction.Vortex && steps[i].Action!=RecipeAction.Pour) return;
                _anchors.Add(new Anchor(i,paid[i],new Step(at,angle,hp,tail)));
            }
            if (!RecipeReplay.RunObserved(_request,plan,simulator:_sim,observeTail:Observe,correctFinalPour:false).Success)
                _anchors.Clear();
        }

        private void TightenTail(RecipePlan plan)
        {
            if (_anchored!=plan) SetAnchors(plan);
            if (_anchorCursor>=320) return;
            if (_anchors.Count==0 || _request.Compound!.Find(plan.Steps[^1].IngredientId) is not {} goal) return;
            var started=Stopwatch.GetTimestamp();
            double slice=Math.Min(.045,_options.BudgetSeconds*.019);
            bool Stop()=>_expired() || Stopwatch.GetTimestamp()-started>slice*Stopwatch.Frequency;
            var offered=new List<(Anchor Anchor,Step Tail)>();
            int record=plan.SaltGrains;
            float RandomUnit()=>(float)_tweak.NextDouble();
            var target=goal.Target;
            for (int n=0;n<32 && !Stop();n++)
            {
                int cursor=_anchorCursor++;
                var anchor=_anchors[cursor%_anchors.Count];
                var p=anchor.Pose;
                if (cursor>=_anchors.Count && RandomUnit()<.38f && Draw(p,p.At.DistanceTo(_origin)*RandomUnit()) is {} wet)
                    p=wet;
                var tail=p.Tail;
                float remaining=tail.Length;
                float pour=0;
                float r=goal.Tier==1 ? .37f+RandomUnit()*1.05f : goal.Tier==2 && cursor>=_anchors.Count ? .24f*RandomUnit() : 0;
                var mark=target.Position+new Point2(r,0).Rotate(RandomUnit()*360f);
                var direction=mark-_origin;
                direction/=Math.Max(.001f,direction.Length);
                if (cursor>=_anchors.Count && RandomUnit()<.35f)
                    pour=RandomUnit()*Math.Min(7f,Math.Max(0,remaining-mark.DistanceTo(p.At)));
                var diff=mark+direction*pour-p.At;
                var d=diff.Length;
                if (d<.04f || d>remaining) continue;
                int budget=record-anchor.Cost;
                if (budget<1) continue;
                int checks=0;
                void Try(int a,int b,float first,float end)
                {
                    int charge=Math.Abs(a)+Math.Abs(b);
                    if (charge>=budget || Stop()) return;
                    if (goal.Tier==3 && pour==0)
                    {
                        var angle=p.Angle+(a+b)*_world.Salts.MoonDeltaDegrees;
                        if (charge+Math.Abs(Dose(target.Rotation-angle))-35>=budget) return;
                    }
                    if (++checks>56 || Turn(p,a) is not {} initial || Stir(initial,first) is not {} middle) return;
                    var at=middle;
                    if (end-first>.006f)
                    {
                        if (Turn(middle,b) is not {} pivot || Stir(pivot,end-first) is not {} final) return;
                        at=final;
                    }
                    if (pour>.01f)
                    {
                        if (Draw(at,pour) is not {} drawn) return;
                        at=drawn;
                    }
                    if (Collect(at,goal) is not {} hit || hit.Grains>=budget) return;
                    budget=hit.Grains;
                    record=anchor.Cost+budget;
                    offered.Add((anchor,hit));
                }
                var direct=Cut(tail,d);
                if (direct>.01f) Try(Dose(Angle(tail.AtDistance(direct),diff)),0,direct,direct);
                const int samples=30;
                float phase=RandomUnit();
                for (int k=0;k<samples && checks<56 && !Stop();k++)
                {
                    float end=k==0 ? remaining : d+(remaining-d)*(k-phase)/(samples-1);
                    var delta=tail.AtDistance(end);
                    float offset=RandomUnit();
                    for (int j=0;j<samples && checks<56;j++)
                    {
                        var first=end*(j+offset)/samples;
                        var arm=tail.AtDistance(first);
                        var forearm=delta-arm;
                        float x=arm.Length,y=forearm.Length;
                        if (x<.01f || y<.01f || x+y<d || Math.Abs(x-y)>d) continue;
                        var turn=MathF.Acos(Math.Clamp((x*x+d*d-y*y)/(2*x*d),-1,1))*(180f/MathF.PI);
                        var heading=Angle(arm,diff);
                        for (int side=-1;side<=1;side+=2)
                        {
                            int a=Dose(heading+side*turn);
                            if (Math.Abs(a)>=budget) continue;
                            var residual=diff.Rotate(-a*_world.Salts.MoonDeltaDegrees)-arm;
                            int b=Dose(Angle(forearm,residual));
                            Try(a,b,first,end);
                        }
                    }
                }
            }
            for (int i=offered.Count-1;i>=0 && !_expired();i--)
            {
                var candidate=offered[i];
                var replacement=plan.Steps.Take(candidate.Anchor.Index+1).Concat(candidate.Tail.Steps()).ToArray();
                if (_submit(replacement)) break;
            }
        }
    }
}
