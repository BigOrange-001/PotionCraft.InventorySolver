using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A successful prefix need not end at its old coordinates. Replace a
    // complete group of ingredients, including all intermediate operations,
    // and refit both sides of the cut. The next portal absorbs translation
    // anywhere inside its disk; otherwise refit through to the target.
    private void Shortcut()
    {
        var pool=_lane.Shared.Pool!;
        var lane=_lane.Index;
        var rng=new Random(5909+lane*1033+_lane.Round*1949);
        var dict=_materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var slots=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        for (int pass=0;pass<3;pass++)
        {
            Check();
            var choices=Enumerable.Range(2,slots-1).Select(i=>pool.At(i)).OfType<SearchCandidate>()
                .Where(c=>c.Plan.PredictedTier==3 && c.Plan.MaterialCost?.Complete==true)
                .OrderBy(c=>c.Plan.MaterialCost!.Added).ToArray();
            if (choices.Length==0) return;
            var plan=choices[pass==0 && lane%2==0 ? rng.Next(choices.Length) : 0].Plan;
            var steps=plan.Steps;
            int last=steps.Count-1;
            if (last>0 && steps[last-1].Action==RecipeAction.Salt) last--;
            if (last<=0) return;
            var anchors=new List<(int at,int depth,double cost,Point2 pos)> { (0,0,0,_request.Snapshot.Brew!.Position) };
            int depth=0;
            double total=0;
            for (int i=0;i<last;i++)
            {
                var s=steps[i];
                if (s.Action==RecipeAction.Ingredient) depth++;
                if (s.Action is RecipeAction.Ingredient or RecipeAction.Salt) total+=_prices.Price(s.IngredientId)*s.Amount;
                if (s.ExpectedPosition is not { } p) continue;
                if (i+1==last || s.ExpectedRemainingPathLength<.0001f && steps[i+1].Action==RecipeAction.Ingredient)
                    anchors.Add((i+1,depth,total,p));
            }
            if (anchors.Count<3) return;
            var cuts=new List<(int i,int j,double priority)>();
            for (int i=0;i<anchors.Count-1;i++)
            for (int j=i+1;j<anchors.Count;j++)
            {
                var a=anchors[i];
                var b=anchors[j];
                int count=b.depth-a.depth;
                if (count<1 || count==depth) continue;
                var excess=b.cost-a.cost-.95*b.pos.DistanceTo(a.pos);
                cuts.Add((i,j,excess/(1+count*.4)+rng.NextDouble()*10));
            }
            bool improved=false;
            foreach (var cut in cuts.OrderByDescending(c=>c.priority))
            {
                Check();
                var a=anchors[cut.i];
                var b=anchors[cut.j];
                int remaining=depth-(b.depth-a.depth);
                var delta=b.pos-a.pos;
                double paid=total-(b.cost-a.cost);
                bool Compete(int n,double extra) => remaining+n<=slots && WorthTrying(remaining+n,paid+extra,pool);
                bool Probe(params RecipeStep[] inserted)
                {
                    Check();
                    var actions=new List<RecipeStep>(steps.Count);
                    for (int i=0;i<a.at;i++) actions.Add(steps[i]);
                    actions.AddRange(inserted);
                    for (int i=b.at;i<last;i++) actions.Add(steps[i]);
                    _stats.RefitTrials++;
                    int end=a.at+inserted.Length;
                    if (!(pass!=1 && RestoreJoin(actions.ToArray(),dict,end,b.pos,rng,pass>0)) &&
                        !Fit(actions.ToArray(),dict,a.at,rng,pass>0)) return false;
                    improved=_hit!=null && pool.Publish(_request,_hit);
                    _hit=null;
                    if (improved) _stats.RefitWins++;
                    return improved;
                }
                if (Compete(0,0) && delta.Length<5 && Probe()) break;
                // Project each replacement independently before adjusting
                // all controls. Distance here is a ranking, not a hard test.
                foreach (var m in _materials)
                {
                    if (!Compete(1,m.Price)) break;
                    if ((lane/4+pass)%2==0 && m.Price<b.cost-a.cost-.001 &&
                        ShortcutControl(m,a.pos,b.pos,a.at>0 ? steps[a.at-1].ExpectedAngle :
                            _request.Snapshot.Brew!.Angle,Probe)) break;
                    if (!m.Path.Full.Bounds.Expand(3.6f).Contains(delta)) continue;
                    var g=Project(m.Path,delta);
                    if (m.Path.EndAtGrind(g).DistanceTo(delta)>3.6f) continue;
                    if (Probe(m.Step(g))) break;
                }
                if (improved) break;
                if (b.depth-a.depth<2 || !Compete(2,2*_materials[0].Price)) continue;
                // Exact two-contour replacement. Preserve the old heading
                // and let the suffix move if a different start is better.
                var need=new Point2(Point2.Dot(_axis,delta),Point2.Cross(_axis,delta));
                int trials=0;
                foreach (var m in _materials)
                {
                    if (!Compete(2,m.Price+_materials[0].Price) || trials>=8) break;
                    foreach (var n in _materials)
                    {
                        if (!Compete(2,m.Price+n.Price) || trials>=8) break;
                        if (!m.Track.Overlaps(n.Track,need.X,need.Y,.0001f)) continue;
                        m.Track.VisitPoint(n.Track,need,new Point2(1,0),(x,y)=>
                        {
                            trials++;
                            return Probe(m.Step(m.Path.GrindAtArc(x)),n.Step(n.Path.GrindAtArc(y))) || trials>=8;
                        });
                        if (improved) break;
                    }
                    if (improved) break;
                }
                if (improved) break;
            }
            if (!improved) return;
        }
    }
}
