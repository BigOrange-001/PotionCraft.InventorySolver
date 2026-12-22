using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // For a fixed set of grinds with no intervening water, steering or
    // swamp, a subset has the same endpoint in every order. Test a new
    // prefix only if it can bring more health to the rest of the chain.
    // The bound is local to this proposal. No global search cell closes.
    internal static bool FindOrder(int size,float initial,int last,Func<int,int,float,float> advance,
        Func<int[],bool> accept,Func<bool> stop)
    {
        if (size<1 || size>12 || last>=size) return false;
        var best=new float[1<<size];
        var order=new int[size];
        bool Extend(int used,int depth,float hp)
        {
            if (stop() || hp<=0) return false;
            if (depth==size) return accept(order);
            if (best[used]>=hp) return false;
            best[used]=hp;
            for (int i=0;i<size;i++)
            {
                if ((used&(1<<i))!=0 || i==last && depth<size-1) continue;
                var after=advance(used,i,hp);
                if (after<=0) continue;
                order[depth]=i;
                if (Extend(used|(1<<i),depth+1,after)) return true;
            }
            return false;
        }
        return Extend(0,0,initial);
    }

    private bool Arrange(Prefix start,RecipeStep[] steps,Point2 end,Func<bool> stop)
    {
        int n=steps.Length;
        if (n<3 || n>12 || _hasSwamp || start.Tail!=null) return false;
        var index=_fitIndex ??= System.Linq.Enumerable.ToDictionary(_materials,m=>m.Id,StringComparer.Ordinal);
        var paths=new Geometry.Polyline[n];
        var before=new Point2[1<<n];
        before[0]=start.Position;
        var fixedLast=-1;
        for (int i=0;i<n;i++)
        {
            var action=steps[i];
            if (action.Action!=RecipeAction.Ingredient || action.QueueOnly) return false;
            var path=index[action.IngredientId].Path;
            paths[i]=path.AtGrind(action.GrindFraction);
            if (action.StirToEnd) continue;
            if (fixedLast>=0 || action.IsTeleportation) return false;
            if (action.TravelDistance>=path.Full.Length*path.Definition.UngroundFraction+.0005f)
            {
                var g=path.GrindAtArc(action.TravelDistance);
                steps[i]=index[action.IngredientId].Step(g);
                paths[i]=path.AtGrind(g);
            }
            else
            {
                fixedLast=i;
                paths[i]=paths[i].Prefix(action.TravelDistance);
            }
        }
        int work=0;
        float reserve=HealthReserve(_world.Physics);
        _stats.ArrangeTests++;
        float AdvanceOrder(int mask,int i,float hp)
        {
            if (work++>220 || stop()) return 0;
            for (int j=0;j<i;j++)
                if ((mask&(1<<j))==0 && j!=fixedLast && steps[j].IngredientId==steps[i].IngredientId &&
                    steps[j].GrindFraction==steps[i].GrindFraction && steps[i].StirToEnd) return 0;
            var from=before[mask];
            var path=paths[i];
            var to=from+path.End;
            if (!_sim.InitialPositionAllowed(to)) return 0;
            before[mask|(1<<i)]=to;
            if (steps[i].IsTeleportation)
            {
                var flight=_sim.Teleport(from,path,start.Angle,hp);
                return flight.Success && flight.Minimum>reserve ? flight.Health : 0;
            }
            var next=RecipeReplay.Stir(_world.Physics,_sim,from,path,start.Angle,hp,Check);
            return next.Success && next.Minimum>reserve ? next.Health : 0;
        }
        bool Verify(int[] permutation)
        {
            var variant=new RecipeStep[n];
            for (int i=0;i<n;i++) variant[i]=steps[permutation[i]];
            if (!Finish(Append(start.Steps,variant),end,start.Angle)) return false;
            Publish();
            _stats.ArrangeWins++;
            return true;
        }
        return FindOrder(n,start.Health,fixedLast,AdvanceOrder,Verify,()=>work>220 || stop());
    }
}
