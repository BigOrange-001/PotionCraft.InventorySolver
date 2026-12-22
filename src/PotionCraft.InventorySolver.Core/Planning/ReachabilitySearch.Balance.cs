using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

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
        void Score(float[] arcs)
        {
            _stats.BalanceTests++;
            var p=root.Position;
            var hp=root.Health;
            float worst=hp;
            for (int j=0;j<n;j++)
            {
                var path=chain[j].Path.Full;
                damage.Accumulate(p,path,arcs[j],ref hp,ref worst);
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
            var steps=new RecipeStep[n];
            for (int j=0;j<n;j++)
            {
                var m=chain[j];
                steps[j]=j==n-1 && arcs[j]<max[j]-.004f ?
                    new RecipeStep(m.Id,m.Path.Definition.Name,1,"搅至药效延长线",p,
                        expectedAngle:root.Angle,travelDistance:arcs[j],stirToEnd:false)
                    : m.Step(m.Path.GrindAtArc(arcs[j]));
            }
            if (!Finish(Append(root.Steps,steps),p,root.Angle)) return;
            won=_hit!=null && pool.Publish(_request,_hit);
            _hit=null;
            if (won) _stats.BalanceWins++;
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
