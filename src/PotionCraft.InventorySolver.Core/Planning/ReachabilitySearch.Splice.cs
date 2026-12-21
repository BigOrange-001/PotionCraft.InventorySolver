using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Replace an interior interval of the current query's plan. Its endpoint
    // is a new ray from the base, independent of the final effect's own ray.
    // The unchanged suffix tests all later contacts, inventory and health.
    private void Splice()
    {
        var pool=_lane.Shared.Pool!;
        var plans=Enumerable.Range(2,Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount)-1)
            .Select(i=>pool.At(i)).OfType<SearchCandidate>().Select(c=>c.Plan)
            .Where(p=>p.PredictedTier==3 && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added).ToArray();
        if (plans.Length==0) return;
        int lane=_lane.Index;
        var plan=plans[lane%2==0 ? 0 : (_lane.Round+lane/2)%plans.Length];
        var steps=plan.Steps;
        var origin=_world.BasePosition;
        var brew=_request.Snapshot.Brew!;
        var anchors=new List<(int index,Point2 p,double price,int depth)>();
        var baseAngle=_world.BaseAngle;
        if (Math.Abs(TierRules.DeltaAngle(brew.Angle,baseAngle))<1e-5f)
            anchors.Add((0,brew.Position,0,0));
        double total=0;
        int depth=0;
        var last=steps.Count-1;
        if (last>0 && steps[last-1].Action==RecipeAction.Salt) last--;
        for (int i=0;i<last;i++)
        {
            var s=steps[i];
            if (s.Action==RecipeAction.Ingredient) { total+=_prices.Price(s.IngredientId); depth++; }
            if (s.Action==RecipeAction.Salt) total+=_prices.Price(s.IngredientId)*s.Amount;
            if (s.ExpectedPosition is { } at && s.ExpectedRemainingPathLength<.0001f &&
                Math.Abs(TierRules.DeltaAngle(s.ExpectedAngle,baseAngle))<.0001f)
                anchors.Add((i+1,at,total,depth));
        }
        if (anchors.Count<2) return;
        int start=(lane/2+_lane.Round*3)%(anchors.Count-1);
        bool priceOnly=lane%2==0;
        for (int n=0;n<anchors.Count-1;n++)
        {
            Check();
            var end=1+(start+n)%(anchors.Count-1);
            var b=anchors[end];
            var ray=b.p-origin;
            if (ray.Length<.01f) continue;
            var axis=ray/ray.Length;
            var tracks=new Dictionary<Material,PourRayTrack>();
            PourRayTrack Track(Material m)
            {
                if (!tracks.TryGetValue(m,out var t))
                    tracks.Add(m,t=PourRayTrack.Build(m.Path,axis));
                return t;
            }
            for (int back=1;back<=end;back++)
            {
                var a=anchors[end-back];
                var removed=b.depth-a.depth;
                if (removed<1) continue;
                var delta=b.p-a.p;
                var x=Point2.Dot(axis,delta);
                var y=Point2.Cross(axis,delta);
                var spent=b.price-a.price;
                bool Acceptable(double added,int count) =>
                    (added+1e-6<spent || !priceOnly && count<removed) &&
                    WorthTrying(depth-removed+count,total-spent+added,pool);
                foreach (var m in _materials)
                {
                    Check();
                    if (priceOnly && m.Price>=spent-1e-6) break;
                    if (Acceptable(m.Price,1) && TryPair(m,null)) return;
                    if (removed<2) continue;
                    foreach (var other in _materials)
                    {
                        if (!Acceptable(m.Price+other.Price,2)) break;
                        if (TryPair(m,other)) return;
                    }
                }

                bool TryPair(Material m,Material? second)
                {
                    var firstTrack=Track(m);
                    var next=second==null ? PourRayTrack.Zero : Track(second);
                    if (!firstTrack.Overlaps(next,x,y,.00001f)) return false;
                    int attempts=0;
                    bool improved=false;
                    bool Stop() { Check(); return attempts>=3; }
                    bool Test(float s,float t)
                    {
                        if (Stop()) return true;
                        attempts++; _stats.RefitTrials++;
                        var first=m.Path.GrindAtArc(s);
                        var landing=a.p+m.Path.EndAtGrind(first);
                        var replacement=new List<RecipeStep>(steps.Count+2);
                        for (int j=0;j<a.index;j++) replacement.Add(steps[j]);
                        replacement.Add(m.Step(first));
                        if (second!=null)
                        {
                            var grind=second.Path.GrindAtArc(t);
                            landing+=second.Path.EndAtGrind(grind);
                            replacement.Add(second.Step(grind));
                        }
                        var distance=landing.DistanceTo(b.p);
                        if (distance>.0001f)
                            replacement.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒到标记处停手",
                                b.p,RecipeAction.Pour,baseAngle,travelDistance:distance));
                        for (int j=b.index;j<last;j++) replacement.Add(steps[j]);
                        var result=Replay(replacement);
                        if (_trace.Count!=replacement.Count ||
                            !Finish(_trace.ToArray(),result.Position,result.Angle)) return false;
                        if (_hit!=null && pool.Publish(_request,_hit))
                        {
                            improved=true;
                            _stats.RefitWins++;
                        }
                        _hit=null;
                        return improved;
                    }
                    firstTrack.Visit(next,x,y,0,Test,Stop);
                    return improved;
                }
            }
        }
    }
}
