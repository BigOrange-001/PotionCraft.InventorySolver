using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Preserve a small group of promising chains. At every mutation two
    // controls remain free for the final ray intersection, so moving one
    // early pivot does not freeze the rest of the recipe.
    private bool BalanceHealth(Prefix root,List<Material> chain,RecipeStep[] seed,Random rng,Func<bool> stop)
    {
        var shared=_lane.Shared;
        Exposure damage;
        lock (shared.HealthGate) damage=shared.Damage ??= new Exposure(_world);
        var pop=new List<(float loss,float[] arcs)>();
        int n=chain.Count;
        var initial=new float[n];
        var min=new float[n];
        var max=new float[n];
        var last=chain[n-1];
        for (int j=0;j<n;j++)
        {
            var m=chain[j];
            max[j]=m.Path.Full.Length;
            min[j]=j==n-1 ? 0 : max[j]*m.Path.Definition.UngroundFraction;
            initial[j]=seed[j].IngredientId==m.Id ? m.Path.AtGrind(seed[j].GrindFraction).Length : max[j];
        }
        int trials=0;
        bool won=false;
        var pool=shared.Pool!;
        bool level=Math.Abs(TierRules.DeltaAngle(root.Angle,_world.BaseAngle))<.00001f;
        void Score(float[] arcs,int drawAt=-1,float cut=0,Point2 shift=default)
        {
            _stats.BalanceTests++;
            var p=root.Position;
            var hp=root.Health;
            float worst=hp;
            Point2 start=default;
            for (int j=0;j<n;j++)
            {
                var path=chain[j].Path.Full;
                if (j==drawAt)
                {
                    start=p+path.AtDistance(cut);
                    damage.Accumulate(p,path,cut,ref hp,ref worst);
                    damage.Line(start,start-shift,shift.Length,ref hp,ref worst);
                    p-=shift;
                    damage.Accumulate(p,path,arcs[j],ref hp,ref worst,cut);
                }
                else damage.Accumulate(p,path,arcs[j],ref hp,ref worst);
                p+=path.AtDistance(arcs[j]);
            }
            var distance=RayGap(p);
            var loss=distance+Math.Max(0,.075f-worst)*3.6f-worst*.02f;
            if (pop.Count==14 && pop[^1].loss<=loss) return;
            if (pop.Any(e=>Math.Abs(loss-e.loss)<.00001f)) return;
            var copy=(float[])arcs.Clone();
            int insert=pop.FindIndex(e=>e.loss>=loss);
            pop.Insert(insert<0 ? pop.Count : insert,(loss,copy));
            if (pop.Count>14) pop.RemoveAt(14);
            if (distance>.041f || worst<-.045f || trials++>=24 || stop()) return;
            var steps=new RecipeStep[n+(drawAt>=0 ? 2 : 0)];
            int index=0;
            for (int j=0;j<n;j++)
            {
                var m=chain[j];
                var grind=m.Path.GrindAtArc(arcs[j]);
                if (j==drawAt)
                {
                    steps[index++]=new RecipeStep(m.Id,m.Path.Definition.Name,grind,"搅至加水点",start,
                        expectedAngle:root.Angle,travelDistance:cut,stirToEnd:false);
                    steps[index++]=new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒到标记处",
                        start-shift,RecipeAction.Pour,root.Angle,shift.Length);
                    steps[index++]=new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅完剩余路径",null,
                        RecipeAction.Stir,root.Angle,arcs[j]-cut);
                }
                else steps[index++]=j==n-1 && arcs[j]<max[j]-.004f ?
                    new RecipeStep(m.Id,m.Path.Definition.Name,1,"搅至药效延长线",p,
                        expectedAngle:root.Angle,travelDistance:arcs[j],stirToEnd:false)
                    : m.Step(grind);
            }
            if (!Finish(Append(root.Steps,steps),p,root.Angle)) return;
            won=_hit!=null && pool.Publish(_request,_hit);
            _hit=null;
            if (won) { _stats.BalanceWins++; if (drawAt>=0) _stats.DrawWins++; }
        }
        Score(initial);
        for (int turn=0;turn<330 && !won && !stop();turn++)
        {
            var arcs=(float[])(turn<3 ? initial : pop[rng.Next(pop.Count)].arcs).Clone();
            int first=turn<n-1 ? turn : rng.Next(n-1);
            if (turn==1) max.CopyTo(arcs,0);
            if (turn>2)
            {
                int changes=rng.Next(1,4);
                for (int i=0;i<changes;i++)
                {
                    var j=rng.Next(n-1);
                    var size=(turn%4) switch { 0=>.08f,1=>.4f,2=>1.25f,_=>3f };
                    var delta=((float)rng.NextDouble()*2-1)*size;
                    arcs[j]=Math.Clamp(arcs[j]+delta,min[j],max[j]);
                }
            }
            var need=_target-root.Position;
            for (int j=0;j<n-1;j++)
                if (j!=first) need-=chain[j].Path.Full.AtDistance(arcs[j]);
            // Alternatively keep all grinds except the last. Moving the
            // water cut on any earlier stroke translates the entire suffix.
            // Solve the draw amount and final stopping point together.
            if (level && turn%3!=0)
            {
                int at=rng.Next(n-1);
                var cut=arcs[at]*(float)(.012+rng.NextDouble()*.966);
                var radial=root.Position-_world.BasePosition+chain[at].Path.Full.AtDistance(cut);
                for (int j=0;j<at;j++) radial+=chain[j].Path.Full.AtDistance(arcs[j]);
                var delta=need-chain[first].Path.Full.AtDistance(arcs[first]);
                float u=Point2.Dot(_axis,delta),v=Point2.Cross(_axis,delta);
                if (radial.Length>.025f && last.Terminal.Forward-Math.Min(0,Point2.Dot(radial,_axis))>=u)
                {
                    var line=PourRayTrack.FromArc(new[]{
                        new PourRayTrack.Vertex(default,_axis,0),
                        new PourRayTrack.Vertex(radial*(-1),_axis,1)});
                    int hits=0,checks=0;
                    float previous=-1;
                    last.Terminal.Visit(line,u,v,0,(arc,f)=>
                    {
                        if (arc<.014f || f*radial.Length<.01f || Math.Abs(f-previous)*radial.Length<.08f)
                            return false;
                        previous=f;
                        arcs[n-1]=arc;
                        _stats.DrawTests++;
                        Score(arcs,at,cut,radial*f);
                        return won || ++hits>=4;
                    },()=>++checks>960 || won);
                    if (won || hits>0 && turn%2!=0) continue;
                }
            }
            var x=Point2.Dot(_axis,need);
            var y=Point2.Cross(_axis,need);
            int tries=0,work=0;
            bool Halt() => ++work>760 || tries>=5 || won;
            chain[first].Track.Visit(last.Terminal,x,y,0,(a,b)=>
            {
                if (b<.012f) return false;
                arcs[first]=a;
                arcs[n-1]=b;
                Score(arcs);
                return ++tries>=5 || won;
            },Halt);
            if (tries==0) Score(arcs);
        }
        return won;
    }
}
