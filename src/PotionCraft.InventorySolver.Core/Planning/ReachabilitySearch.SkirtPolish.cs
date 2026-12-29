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
    internal static void PolishSkirts(SearchRequest request,SearchOptions options,SearchDiagnostics stats,
        OrderConstraints order,Func<bool> expired,CancellationToken token,Frontier lane)
    {
        if (expired() || lane.Shared.Pool==null || !request.AllowRotationSalts || order.ForbidsSalts) return;
        var search=new ReachabilitySearch(request,options,stats,3,order,expired,token,lane) { _refitting=true };
        try
        {
            while (lane.Shared.Pool.At(request.RemainingSkirts)?.Plan is {PredictedTier:3, SaltGrains:>0} plan)
            {
                search.Check();
                if (search.RelaxSkirt(plan)) continue;
                if (search.InvertSkirt(plan)) continue;
                if (search.RegrindSkirt(plan)) continue;
                search.ReduceBends(plan);
                if (ReferenceEquals(lane.Shared.Pool.At(request.RemainingSkirts)?.Plan,plan)) break;
            }
        }
        catch (EndOfProbe) { }
    }

    // Moving a turn from x to x+dx adds (R_before-R_after)P'(x)dx.
    // After changing discrete doses, move all the cuts together to close
    // the endpoint error. The least-squares system has just two rows even
    // for very long recipes. Only a complete simulation may publish a win.
    private void ReduceBends(RecipePlan plan)
    {
        var source=plan.Steps;
        int last=source.Count-1;
        while (last>=0 && source[last].Action is RecipeAction.Collect or RecipeAction.Pour or RecipeAction.Salt) last--;
        if (last<1 || source[last].Action!=RecipeAction.Stir) return;
        int seam=last-1;
        while (seam>=0 && source[seam].Action is RecipeAction.Stir or RecipeAction.Salt) seam--;
        if (seam<0) return;
        var settings=_world.Salts;
        float unit=settings.MoonDeltaDegrees;
        if (unit<.001f || Math.Abs(unit+settings.SunDeltaDegrees)>.00001f) return;
        var moon=_request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==settings.MoonId);
        var sun=_request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==settings.SunId);
        if (moon==null || sun==null) return;
        var turns=new List<int>();
        var travel=new List<float>();
        int pending=0;
        float arc=0;
        for (int i=seam+1;i<=last;i++)
        {
            var s=source[i];
            if (s.Action==RecipeAction.Salt)
            {
                pending+=s.IngredientId==moon.Id ? s.Amount : -s.Amount;
                continue;
            }
            arc+=s.TravelDistance;
            if (pending==0 && travel.Count>0) travel[^1]=arc;
            else { turns.Add(pending); travel.Add(arc); }
            pending=0;
        }
        int n=turns.Count;
        if (n<2 || arc<=.1f) return;
        Polyline? actual=null;
        Point2 start=default;
        float angle=0;
        var replay=RecipeReplay.RunObserved(_request,plan,simulator:_sim,checkpoint:Check,
            observeTail:(i,where,heading,_,tail)=>{
                if (i==seam) { actual=tail; start=where; angle=heading; }
            });
        if (!replay.Success || actual==null || actual.Length+.005f<arc) return;
        var path=actual;
        var prefix=source.Take(seam+1).ToArray();
        int prepaid=prefix.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
        var cost=new TurnChoices(_request);
        var pool=_lane.Shared.Pool!;
        var dx=new Point2[n];
        var spin=new Point2[n];
        var x=new float[n];
        var delta=new int[n];
        var trial=new List<RecipeStep>(prefix.Length+2*n);
        var before=source[last].ExpectedPosition??_target;
        float baseExtra=Math.Max(0,Point2.Dot(before-_target,_axis));
        Point2 Rotate(Point2 v,int i)=>new(v.X*spin[i].X-v.Y*spin[i].Y,v.X*spin[i].Y+v.Y*spin[i].X);
        Point2 Position()
        {
            Point2 prev=default;
            var at=start;
            for (int j=0;j<n;j++)
            {
                var next=path.AtDistance(x[j]);
                at+=Rotate(next-prev,j);
                prev=next;
            }
            return at;
        }

        bool Project(Point2 stop)
        {
            travel.CopyTo(x);
            for (int iter=0;iter<12;iter++)
            {
                if ((iter&3)==0) Check();
                var error=stop-Position();
                if (error.Length<.0009f) return true;
                if (error.Length>12) return false;
                float xx=.0001f,xy=0,yy=.0001f;
                for (int j=0;j<n;j++)
                {
                    float lo=Math.Max(0,x[j]-.009f),hi=Math.Min(path.Length,x[j]+.009f);
                    var tangent=(path.AtDistance(hi)-path.AtDistance(lo))/Math.Max(.00001f,hi-lo);
                    var d=Rotate(tangent,j);
                    if (j+1<n) d-=Rotate(tangent,j+1);
                    dx[j]=d;
                    xx+=d.X*d.X;
                    xy+=d.X*d.Y;
                    yy+=d.Y*d.Y;
                }
                var det=xx*yy-xy*xy;
                if (det<1e-9f) break;
                var v=new Point2(yy*error.X-xy*error.Y,xx*error.Y-xy*error.X)/det;
                for (int j=0;j<n;j++)
                {
                    float lo=j==0 ? .004f : x[j-1]+.004f;
                    float hi=j+1==n ? path.Length : x[j+1]-.004f;
                    if (lo>hi) return false;
                    x[j]=Math.Clamp(x[j]+Math.Clamp(Point2.Dot(dx[j],v),-1.7f,1.7f),lo,hi);
                }
            }
            return stop.DistanceTo(Position())<.005f;
        }

        bool Fit(int i,int j,int drop,float extra)
        {
            Check();
            int spent=prepaid,total=0;
            for (int k=0;k<n;k++)
            {
                int old=turns[k];
                var q=k==i || k==j ? old-Math.Sign(old)*drop : old;
                delta[k]=q;
                total+=q;
                spent+=Math.Abs(q);
                spin[k]=new Point2(1,0).Rotate(total*unit);
            }
            var aim=_target+_axis*extra;
            float heading=angle+total*unit;
            if (extra>0) heading+=BrewingSimulator.PourRotation(aim,_target,_world.BasePosition,heading,
                _world.BaseAngle,_world.PourDegreesPerUnit);
            if (spent+(int)cost.Due(heading)>=plan.SaltGrains || !Project(aim)) return false;
            trial.Clear();
            trial.AddRange(prefix);
            for (int k=0;k<n;k++)
            {
                if (delta[k]!=0)
                {
                    var item=delta[k]>0 ? moon : sun;
                    trial.Add(new RecipeStep(item.Id,item.Name,0,"转动剩余曲线",null,RecipeAction.Salt,amount:Math.Abs(delta[k])));
                }
                trial.Add(new RecipeStep(SearchPolicy.PhantomSkirtId,"幻影裙",0,"搅到标记处",null,RecipeAction.Stir,
                    travelDistance:x[k]-(k==0 ? 0 : x[k-1]),stirToEnd:x[k]>=path.Length-.0001f));
            }
            OfferSkirt(trial);
            return !ReferenceEquals(pool.At(_request.RemainingSkirts)?.Plan,plan);
        }
        // Sum-preserving paired reductions are tried alongside individual
        // turns: paying for the final angle can otherwise cancel all gains.
        int phase=_lane.Index+_lane.SkirtPass;
        var priority=Enumerable.Range(0,n).Where(i=>turns[i]!=0)
            .OrderByDescending(i=>Math.Abs(turns[i])).ToArray();
        var extras=new[]{baseExtra,0,.17f,.6f,1.55f,3.4f}.Distinct().ToArray();
        foreach (var step in new[]{180,80,38,16,6,2,1})
        {
            for (int a=0;a<priority.Length;a++)
            {
                int i=priority[(a+phase)%priority.Length];
                if (Math.Abs(turns[i])<step) continue;
                int other=-1;
                for (int r=1;r<n;r++)
                {
                    var j=(i+r)%n;
                    if (Math.Sign(turns[j])==-Math.Sign(turns[i]) && Math.Abs(turns[j])>=step)
                    { other=j; break; }
                }
                foreach (float extra in extras)
                    if ((other>=0 && Fit(i,other,step,extra)) || Fit(i,-1,step,extra)) return;
            }
        }
    }
}
