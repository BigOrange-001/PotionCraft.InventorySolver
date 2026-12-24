using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

// Ranks ordered ingredient queues. A projected landing only proposes work for
// the continuous solver; it must never be returned as an executable recipe.
public sealed class MaterialChainPlanner
{
    public sealed class Proposal
    {
        public readonly IngredientPathProfile[] Links;
        public readonly float[] Grinds;
        public readonly Point2 Tip;
        public readonly double Cost, Rank;
        public readonly string Key;
        internal Proposal(IngredientPathProfile[] links, float[] grinds, Point2 tip, double cost, double rank)
        {
            Links=links; Grinds=grinds; Tip=tip; Cost=cost; Rank=rank;
            Key=string.Join("/",links.Select(p=>p.Definition.Id));
        }
    }

    readonly SearchRequest request;
    readonly ObstaclePotential field;
    readonly MaterialCostLedger prices;
    readonly IngredientPathProfile[] stock;
    readonly float pricePerUnit;
    public IReadOnlyList<IngredientPathProfile> Stock => stock;

    public MaterialChainPlanner(SearchRequest request, ObstaclePotential field)
    {
        this.request=request;
        this.field=field;
        prices=new MaterialCostLedger(request.Snapshot);
        var inventory=request.Snapshot.Inventory.Where(i=>i.IsIngredient && i.Count>0).ToDictionary(i=>i.Id);
        stock=request.World.Ingredients.Where(i=>inventory.ContainsKey(i.Id))
            .Select(i=>IngredientPathProfile.For(i,inventory[i.Id].Count)).OrderBy(p=>prices.Price(p.Definition.Id)).ToArray();
        pricePerUnit=stock.Length==0?1:stock.Min(p=>(float)prices.Price(p.Definition.Id)/Math.Max(.1f,p.Full.End.Length));
    }

    // Distance still requiring paid displacement, allowing a pull toward base.
    // Penalize draws beyond the atlas' conservative clearance without excluding them.
    float Gap(Point2 at)
    {
        var goal=request.Target.Position;
        var inward=request.World.BasePosition-at;
        var d=inward.Length;
        if(d<.001f) return goal.DistanceTo(at);
        var u=inward/d;
        float t=Math.Max(0,Math.Min(d,Point2.Dot(goal-at,u)));
        if(t<=0) return goal.DistanceTo(at);
        float safe=request.World.Motion.Trace(at,null);
        return (at+u*t).DistanceTo(goal)+.2f*Math.Max(0,t-safe);
    }

    public Proposal[] Propose(IEnumerable<Point2> projectedTips, int width, Func<bool> stop)
    {
        var goal=request.Target.Position;
        var tips=projectedTips.Select(p=>new Proposal(Array.Empty<IngredientPathProfile>(),Array.Empty<float>(),
            p,0,Gap(p))).OrderBy(p=>p.Rank).Take(width).ToList();
        var seeds=new Dictionary<string,Proposal>();
        if (tips.Count==0 || stock.Length==0) return Array.Empty<Proposal>();
        // Increase search depth with the unpaid displacement. The caller can also
        // propose from a live handoff after the paid path has been consumed.
        var depthLimit=Math.Max(2,2+(int)Math.Ceiling(tips[0].Rank/Math.Max(1,stock.Average(p=>p.Full.End.Length))));
        for(int depth=1;depth<=depthLimit && tips.Count>0 && !stop();depth++)
        {
            var children=new List<Proposal>();
            foreach(var parent in tips)
            {
                if(stop()) break;
                foreach(var p in stock)
                {
                    if (parent.Links.Count(q=>q==p)>=p.Stock) continue;
                    var cost=parent.Cost+prices.Price(p.Definition.Id);
                    var path=p.Full;
                    // Include the closest point on the actual polyline along with
                    // full-grind and template endpoints. Only the last link may
                    // stop stirring before reaching its unground endpoint.
                    float arc=0,best=float.PositiveInfinity;
                    var delta=goal-parent.Tip;
                    for(int j=1;j<path.Points.Count;j++)
                    {
                        var a=path.Points[j-1]; var v=path.Points[j]-a;
                        float t=Math.Max(0,Math.Min(1,Point2.Dot(delta-a,v)/Math.Max(.00000001f,Point2.Dot(v,v))));
                        var miss=(a+v*t).DistanceTo(delta);
                        if(miss>=best) continue;
                        best=miss; arc=path.ArcAt(j-1)+v.Length*t;
                    }
                    float grind=p.GrindAtArc(arc);
                    var end=parent.Tip+p.EndAtGrind(grind);
                    var gap=Gap(end);
                    foreach(var template in p.Templates)
                    {
                        var at=parent.Tip+template.Path.End;
                        var g=Gap(at);
                        if(g<gap) {gap=g;end=at;grind=template.Grind;}
                    }
                    var terrain=field.DistanceAt(end);
                    if(!float.IsFinite(terrain)) terrain=gap+6;
                    var score=cost+pricePerUnit*(2.5*Math.Max(0,gap-request.ContactRadius*.65)
                        +.22*Math.Min(terrain,gap+10));
                    var child=new Proposal(parent.Links.Append(p).ToArray(),parent.Grinds.Append(grind).ToArray(),
                        end,cost,score);
                    children.Add(child);
                    if(!seeds.TryGetValue(child.Key,out var old) || child.Rank<old.Rank) seeds[child.Key]=child;
                }
            }
            // Preserve inexpensive combinations and different landing regions,
            // including different orders that happen to end at the same point.
            var ordered=children.OrderBy(c=>c.Rank).ToList();
            tips=ordered.GroupBy(c=>((int)Math.Round(c.Tip.X),(int)Math.Round(c.Tip.Y)))
                .Select(g=>g.First()).Take(width/2)
                .Concat(children.OrderBy(c=>c.Cost).ThenBy(c=>c.Rank).Take(width/4))
                .Concat(ordered).Distinct().Take(width).ToList();
        }
        return seeds.Values.OrderBy(p=>p.Rank).ToArray();
    }
}
