using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    internal static void ProbeSkirts(SearchRequest request, SearchOptions options, SearchDiagnostics stats,
        OrderConstraints order, Func<bool> expired, CancellationToken cancellation, Frontier lane,bool useLibrary)
    {
        int count=request.RemainingSkirts;
        if (count<=0 || count>options.MaxIngredients || expired() || lane.Shared.Pool==null ||
            Unavailable(request,order,3)!=null) return;
        var probe=new ReachabilitySearch(request,options,stats,3,order,expired,cancellation,lane) { _refitting=true };
        try
        {
            if (lane.Index==0 && !order.ForbidsSalts && !lane.StraightPassComplete)
            {
                SkirtStraightener.Search(request,count,expired,probe.OfferSkirt);
                // The guide is deterministic. A cut short by the budget
                // may need another slice, a finished pass does not.
                lane.StraightPassComplete=!expired();
            }
            if (lane.Index==1 || lane.Index==2 || lane.Count==1)
            {
                int pass=lane.SkirtPass++;
                if (useLibrary && count>=2 && lane.Index!=2 && pass==0 && SearchRequest.IsFreshPot(request))
                    foreach (var seed in SolverRoutes.SkirtEntries(request,count-1))
                        if (seed.Resolve(request) is {} shorter) probe.SkirtLead(count,shorter);
                int trials=lane.Count==1 ? 450 : Math.Clamp((int)(options.BudgetSeconds*1350),650,8000);
                probe.FitSkirtChords(count,trials,pass);
                if (lane.Index!=2) probe.SkirtCuts(count,pass);
            }
        }
        catch (EndOfProbe) { }
    }

    private void OfferSkirt(IReadOnlyList<RecipeStep> steps)
    {
        Check();
        var end=Replay(steps);
        if (_trace.Count!=steps.Count || end.MinimumHealth<=0) return;
        if (Finish(_trace.ToArray(),end.Position,end.Angle)) Publish();
    }

    private void SkirtCuts(int count,int pass)
    {
        var brew=_request.Snapshot.Brew!;
        var origin=_world.BasePosition;
        if (brew.Position.DistanceTo(origin)>.0001f || Math.Abs(TierRules.DeltaAngle(brew.Angle,_world.BaseAngle))>.0001f) return;
        var def=_world.Ingredients.FirstOrDefault(i=>i.Id==SearchPolicy.PhantomSkirtId && !i.IsTeleportation);
        if (def==null || _order.Forbidden(def.Id)) return;
        var profile=IngredientPathProfile.For(def,count);
        var path=profile.Full;
        var reverse=PourRayTrack.Build(profile,_axis*(-1),partial:true);
        var forward=PourRayTrack.Build(profile,_axis,partial:true);
        var seam=count>=2 ? PourRayTrack.Build(profile,_axis) : null;
        var pool=_lane.Shared.Pool!;
        var settings=_world.Salts;
        var stock=_request.Snapshot.Inventory;
        var positive=stock.FirstOrDefault(i=>i.Id==settings.MoonId);
        var negative=stock.FirstOrDefault(i=>i.Id==settings.SunId);
        var unit=settings.MoonDeltaDegrees;
        if (unit<=.001f || Math.Abs(unit+settings.SunDeltaDegrees)>.00001f) return;
        var due=new TurnChoices(_request,3);
        var baseAngle=_world.BaseAngle;
        var maxDisplacement=0f;
        foreach (var p in path.Points) maxDisplacement=Math.Max(maxDisplacement,p.Length);
        var gates=new List<VortexDefinition?> { null };
        if (_request.AllowVortex)
        {
            gates.AddRange(_world.Map.Vortexes.Where(v=>v.ColliderCenter.DistanceTo(origin)<
                    maxDisplacement*2+_world.Physics.Radius+v.ColliderRadius+_world.Physics.Offset.Length &&
                    v.ExitCenter.DistanceTo(_target)<maxDisplacement*(count>1 ? 3 : 4))
                .OrderBy(v=>v.ColliderCenter.DistanceTo(origin)+v.ExitCenter.DistanceTo(_target)));
        }
        bool Better(float grainCost)=>grainCost+count<pool.GoalGold(3)-.0001;
        bool Allowed(int g)=>g==0 || !_order.ForbidsSalts && _request.AllowRotationSalts &&
            (g>0 ? positive?.Count>=g : negative?.Count>=-g);
        var radius=_world.Physics.Radius;
        // Before enumerating seam cuts, bound each portal approach in the
        // direction of its centre. A legal chord has its start before its
        // end. The maximum projected difference is attained at vertices,
        // so one scan per opening heading suffices for every later bend.
        var approaches=new Dictionary<int,List<VortexDefinition?>>();
        List<VortexDefinition?> GatesFor(int a)
        {
            if (gates.Count<=1) return gates;
            if (approaches.TryGetValue(a,out var found)) return found;
            found=new List<VortexDefinition?> { null };
            for (int i=1;i<gates.Count;i++)
            {
                var v=gates[i]!;
                var center=(v.ColliderCenter-origin-_world.Physics.Offset.Rotate(baseAngle+a*unit)).Rotate(-a*unit);
                float distance=center.Length;
                float need=distance-v.ColliderRadius-radius-.001f;
                if (need<=0) { found.Add(v); continue; }
                var direction=center/distance;
                float least=0;
                for (int j=1;j<path.Points.Count;j++)
                {
                    float projection=Point2.Dot(direction,path.Points[j]);
                    if (projection-least>=need) { found.Add(v); break; }
                    least=Math.Min(least,projection);
                }
            }
            return approaches[a]=found;
        }
        var room=Math.Max(.35f,HazardTree().SignedDistance(origin+_world.Physics.Offset.Rotate(baseAngle),out _)-
            radius-_world.Physics.Clearance-.05f);
        var minArc=profile.AtGrind(0).Length;
        var steps=new List<RecipeStep>();
        void Enqueue(float grind)=>steps.Add(new RecipeStep(def.Id,def.Name,grind,"投料，保留路径",null,queueOnly:true));
        void Stir(float amount,bool end=false)=>steps.Add(new RecipeStep(def.Id,def.Name,0,"搅到标记处",null,
            RecipeAction.Stir,travelDistance:amount,stirToEnd:end));
        void Salt(int grains)
        {
            if (grains==0) return;
            var item=(grains>0 ? positive : negative)!;
            steps.Add(new RecipeStep(item.Id,item.Name,0,"转动剩余曲线",null,RecipeAction.Salt,amount:Math.Abs(grains)));
        }
        void Reset(float arc,bool finish)
        {
            int parts=Math.Max(1,(int)Math.Ceiling(arc/room));
            for (int i=0;i<parts;i++)
            {
                Stir(arc/parts,finish && i+1==parts);
                steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒回起点，保留后段",origin,
                    RecipeAction.Pour,baseAngle));
            }
        }

        // Holding the seam y fixed leaves a pair of continuous cursors x,z.
        // The first displacement is R(a)(P(y)-P(x)), the other R(b)P(z)
        // for a new throw, R(b)(P(z)-P(y)) on the same curve. A portal
        // changes the origin of this equation, retaining the paid cursor.
        void Attempt(int a,int b,bool paired,bool early,float extension,VortexDefinition? gate)
        {
            Check();
            int delta=paired && !early ? b : b-a;
            int paid=Math.Abs(a)+Math.Abs(delta);
            if (!Allowed(a) || !Allowed(delta) || !Better(paid)) return;
            var final=baseAngle+(a+delta)*unit;
            if (extension==0 && !Better(paid+due.Due(final))) return;
            var aim=_target+_axis*extension;
            if (extension>0)
            {
                var correction=BrewingSimulator.PourRotation(aim,_target,origin,final,baseAngle,_world.PourDegreesPerUnit);
                if (!Better(paid+due.Due(final+correction)-1)) return;
            }
            var anchor=gate?.ExitCenter ?? origin;
            var local=(aim-anchor).Rotate(-a*unit);
            if (local.Length>maxDisplacement*(paired?3:4)) return;
            var rotation=new Point2(1,0).Rotate((b-a)*unit);
            var stride=pass==0 ? 24 : 13;
            int tried=0;
            // With no discarded prefix both unknowns are cut lengths. Solve
            // the grind at the seam and the final stir together, including
            // the short solutions between two samples of the outer sweep.
            if (paired && gate==null)
            {
                var frame0=new Point2(Point2.Dot(_axis,local),Point2.Cross(_axis,local));
                if (seam!.VisitPoint(forward,frame0,rotation,(join,last)=>{
                    if (last<=.03f) return false;
                    Check();
                    steps.Clear();
                    for (int j=2;j<count;j++) { Enqueue(0); Reset(minArc,true); }
                    Enqueue(profile.GrindAtArc(join));
                    if (early) Enqueue(1);
                    Salt(a);
                    Stir(join,!early);
                    if (!early) Enqueue(1);
                    Salt(delta);
                    Stir(last);
                    OfferSkirt(steps);
                    return !Better(paid) || ++tried>=3;
                })) return;
            }
            for (int k=0;k<path.Points.Count-1;k+=stride)
            {
                var i=(k+pass*7)%(path.Points.Count-1);
                var y=path.ArcAt(i);
                if (paired && y<minArc || !paired && i==0) continue;
                var pivot=path.Points[i];
                var need=local-pivot;
                if (!paired) need+=pivot.Rotate((b-a)*unit);
                if (need.Length>2*maxDisplacement+.001f) continue;
                var frame=new Point2(Point2.Dot(_axis,need),Point2.Cross(_axis,need));
                bool Test(float x,float z)
                {
                    bool straight=!paired && a==b;
                    if (straight ? z<=x+.03f : x>=y-.03f || z<=(paired ? 0 : y)+.03f) return false;
                    bool Offer(float cut)
                    {
                        Check();
                        steps.Clear();
                        int transfers=count-(paired?2:1);
                        for (int j=0;j<transfers;j++)
                        {
                            Enqueue(0);
                            Reset(minArc,true);
                        }
                        Enqueue(paired ? profile.GrindAtArc(y) : 1);
                        if (paired && early) Enqueue(1);
                        if (cut>.0001f) Reset(cut,false);
                        Salt(a);
                        if (gate!=null)
                        {
                            Stir(x-cut);
                            steps.Add(PortalStep(gate,baseAngle+a*unit));
                        }
                        if (!straight) Stir(y-x,paired && !early);
                        if (paired && !early) Enqueue(1);
                        Salt(delta);
                        Stir(paired ? z : z-(straight ? x : y));
                        OfferSkirt(steps);
                        return ++tried>=3 || !Better(paid);
                    }
                    if (gate==null) return Offer(x);
                    var center=path.AtDistance(x)-(gate.ColliderCenter-origin-
                        _world.Physics.Offset.Rotate(baseAngle+a*unit)).Rotate(-a*unit);
                    return InsideDisk(path,center,gate.ColliderRadius+radius-.02f,0,x-.02f,Offer);
                }
                if (reverse.VisitPoint(forward,frame,rotation,Test)) break;
                if (!paired && a==b) break;
            }
        }
        int span=(int)Math.Round(180/unit);
        var chosen=new HashSet<(int,int)>();
        var bends=new List<(int a,int b,int credit)>();
        void Add(int a,int b)
        {
            if (Math.Abs(a)>span || Math.Abs(b)>span || !chosen.Add((a,b))) return;
            int pay=Math.Abs(a)+Math.Min(Math.Abs(b-a),Math.Abs(b));
            bends.Add((a,b,pay+(int)due.Due(baseAngle+b*unit)));
        }
        var preferred=(int)Math.Round(TierRules.DeltaAngle(baseAngle,_request.Target.Rotation)/unit);
        int hop=Math.Max(1,span/16);
        Add(0,0);
        for (int i=-16;i<=16;i++)
        {
            int a=i*hop+pass*3%hop;
            Add(0,a); Add(a,0); Add(a,a); Add(a,preferred); Add(a,preferred-a);
            Add(a,-a);
        }
        for (int i=-16;i<=16;i+=2)
        for (int j=-16;j<=16;j+=2) Add(i*hop,j*hop);
        var ordered=bends.OrderBy(t=>t.credit).ThenBy(t=>Math.Abs(t.a)+Math.Abs(t.b)).ToArray();
        // Interleave short overshoots with exact hits in price order.
        // A cheap return used to wait for every direct turn pair.
        var extensions=new[] { 0f,.8f,2.25f };
        for (int index=0;index<ordered.Length*extensions.Length;index++)
        {
            if (!Better(0)) return;
            var bend=ordered[count>=2 ? index/extensions.Length : index%ordered.Length];
            var extra=extensions[count>=2 ? index%extensions.Length : index/ordered.Length];
            foreach (var gate in GatesFor(bend.a))
            {
                if (count>=2)
                {
                    Attempt(bend.a,bend.b,true,true,extra,gate);
                    if (bend.a!=0) Attempt(bend.a,bend.b,true,false,extra,gate);
                }
                Attempt(bend.a,bend.b,false,false,extra,gate);
            }
        }
    }
}
