using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // Preserve unpaid choices across time slices. The two heaps refer to
        // the SAME exact simulated states. One favors low predicted final
        // price and one makes progress when a cheap corridor is obstructed.
        // Only replayed empty-tail states go here. CarryPool handles curves.
        internal sealed class PaidFront
        {
            private readonly struct Entry
            {
                internal readonly Stop Stop;
                internal readonly (int,int,int,int,int) Cell;
                internal Entry(Stop p,(int,int,int,int,int) cell) { Stop=p; Cell=cell; }
            }

            private readonly MinPriorityQueue<Entry> _price=new(),_distance=new();
            private readonly Dictionary<(int,int,int,int,int),(double cost,Stop? pending)> _seen=new();
            private readonly float _scale;
            private int _take;
            internal PaidFront(float scale) => _scale=scale;
            internal bool Full => _seen.Count>=4096 || _price.Count+_distance.Count>=12288;
            internal bool Empty => _price.Count==0;
            internal int Size => _seen.Count;

            // Approximate dominance is confined to this exploratory lane.
            // It must never be used to invalidate a different route.
            internal bool Offer(Stop node,double distance,int supply=0)
            {
                if (Full || node.Tail!=null || !double.IsFinite(distance)) return false;
                int x=(int)MathF.Round(node.At.X*_scale), y=(int)MathF.Round(node.At.Y*_scale);
                var key=(x,y,(int)MathF.Round(node.Angle/6),Math.Min(2,(int)(node.Health*3)),supply);
                if (_seen.TryGetValue(key,out var twin) && twin.cost<=node.Cost+.000001) return false;
                _seen[key]=(node.Cost,node);
                var entry=new Entry(node,key);
                float h=(float)distance+5*(1-node.Health);
                _price.Push(entry,(float)node.Cost+1.14f*h,node.Cost);
                _distance.Push(entry,(float)(.34*node.Cost)+h,node.Cost);
                return true;
            }
            internal Stop? Take(double limit)
            {
                var queue=++_take%5==0 ? _price : _distance;
                while (_price.Count>0 || _distance.Count>0)
                {
                    if (!queue.TryPop(out var item,out _))
                    {
                        queue=queue==_price ? _distance : _price;
                        continue;
                    }
                    if (_seen[item.Cell].pending!=item.Stop) continue;
                    _seen[item.Cell]=(item.Stop.Cost,null);
                    if (item.Stop.Cost<=limit+.00001) return item.Stop;
                }
                return null;
            }
        }

        private sealed partial class LegSearch
        {
            internal PaidFront? Frontier;
            internal int PricePops, PriceAdds, RadialProbes, RadialMoves, PriceHits;
            internal int SettledSkips;

            // Given a purchase, test interior grinds for access to a cheap
            // radial corridor. The best endpoint often lies on the wrong
            // side of a wall even when the needed ray crosses the curve.
            private void Rays(Stop start,IngredientCostField field,Point2 target,int variant,
                double limit,Action<Stop> accept)
            {
                double first=field.Cost(start.At);
                if (!double.IsFinite(first) || start.Tail!=null || _expired()) return;
                var candidates=new List<(double rank,Material m,float grind,float length)>();
                foreach (var m in _tour._ordinary)
                {
                    if (start.Cost+m.Item.BasePrice>limit || _expired()) break;
                    if (!start.Available(m)) continue;
                    var full=m.Profile.Full;
                    double best=double.PositiveInfinity;
                    float draw=0, grind=0;
                    // Vary the phase between expansions but include the exact
                    // endpoint. Rank the best opportunity per ingredient.
                    int count=Math.Clamp((int)Math.Ceiling(full.Length/.58f),3,25);
                    for (int i=0;i<=count;i++)
                    {
                        float g=i==count ? 1 : (i+(variant%9)*.11f)/count;
                        var point=start.At+m.Profile.EndAtGrind(g);
                        var length=field.Pull(_world,point,start.Angle,start.Health,default,out var cost);
                        RadialProbes++;
                        if (length<.6f || !float.IsFinite(cost)) continue;
                        var end=point+(_home-point)*(length/point.DistanceTo(_home));
                        double rank=cost+m.Item.BasePrice+.035*end.DistanceTo(target)-Math.Min(3,.1*length);
                        if (rank>=best) continue;
                        best=rank; draw=length; grind=g;
                    }
                    if (draw>0) candidates.Add((best,m,grind,draw));
                }
                candidates.Sort((a,b)=>a.rank.CompareTo(b.rank));
                int tested=0, kept=0;
                foreach (var entry in candidates)
                {
                    if (tested++>=10 || kept>=3 || _expired()) break;
                    var step=Travel(start,entry.m,entry.grind);
                    if (step==null || step.At.DistanceTo(_home)<.1f) continue;
                    var inward=_home-step.At;
                    float f=Math.Min(1,entry.length/inward.Length);
                    var pulled=Pour(step,step.At+inward*f);
                    if (pulled==null) continue;
                    RadialMoves++;
                    FreeMoves++;
                    accept(pulled);
                    ++kept;
                }
            }
        }
    }
}
