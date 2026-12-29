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
    private sealed partial class SkirtTour
    {
        // Each pass has a hard, inclusive salt budget. An empty beam is not
        // an infeasibility proof. Reserve most of the deadline for widening
        // under the best replayed recipe (or without a cap if none survived).
        private void OpenBudgets(Step start,EffectGoal[][] orders,int lower,Action<int> noteCap,int round)
        {
            if (_request.PendingSegments.Count!=0 || _expired()) return;
            long end=Stopwatch.GetTimestamp()+(long)(Math.Min(.016,_options.BudgetSeconds*.04)*Stopwatch.Frequency);
            var before=_rng;
            _rng=new Random(104729+113*round);
            try
            {
                int band=0;
                foreach (int extra in new[]{0,72,240,560,1200,2600})
                {
                    if (_expired() || Stopwatch.GetTimestamp()>=end || _incumbent()<=lower) break;
                    int cap=Math.Min(_incumbent()-1,lower+extra);
                    _ceiling=cap+1;
                    noteCap(cap);
                    _pass=band++;
                    _guided=false;
                    _width=2+_pass%3;
                    _price=.022f;
                    for (int k=0;k<Math.Min(orders.Length,2);k++)
                    {
                        if (_expired() || Stopwatch.GetTimestamp()>=end) break;
                        var path=orders[k==0 ? 0 : 1+_pass%(orders.Length-1)];
                        var suffix=new float[path.Length];
                        for (int j=path.Length-2;j>=0;j--)
                            suffix[j]=suffix[j+1]+Math.Max(0,_guides[path[j+1]].Distance(path[j].Target.Position)-_guides[path[j]].Radius);
                        var heads=new List<Step> { start };
                        for (int j=0;j<path.Length && heads.Count>0 && !_expired() && Stopwatch.GetTimestamp()<end;j++)
                            heads=Leg(heads,_guides[path[j]],j+1<path.Length ? _guides[path[j+1]] : null,suffix[j],j+1);
                        if (_incumbent()<_ceiling) return;
                    }
                    if (_incumbent()==_ceiling) break;
                }
            }
            finally
            {
                _ceiling=int.MaxValue;
                noteCap(int.MaxValue);
                _rng=before;
                _guided=false;
            }
        }

        // Pick a first cut x without salt and a second cut y. The free pour
        // can erase an overshoot on the target ray. A circle/ray intersection
        // gives both possible rotations of v(y)-v(x); quantize once and
        // replay the physical path, including any swamp deletion.
        private void RayCuts(Step start,Guide guide,Action<Step> land,Func<bool> done)
        {
            var target=guide.Target-_origin;
            var distance=target.Length;
            if (distance<.1f || start.Tail.Length<.5f) return;
            var axis=target/distance;
            var path=start.Tail;
            var goal=guide.Goal;
            float reach=goal.Tier==1 ? Math.Min(1,guide.Radius*.75f) : goal.Tier==2 ? .11f : 0;
            float minimum=distance-reach;
            int left=_limit()-start.Grains;
            if (left<=0 || minimum>(start.At-_origin).Length+path.Length) return;
            var list=new List<(float rank,int turn,float x,float y)>();
            int split=Math.Min(17,3+(int)(path.Length*.46f));
            int count=Math.Min(38,6+(int)path.Length);
            float shift=(.382f*_pass)%1;
            for (int i=0;i<=split;i++)
            {
                float x=i==0 ? 0 : path.Length*(i-shift)/(split+1);
                var at=path.AtDistance(x);
                var center=start.At+at-_origin;
                float lateral=Point2.Cross(axis,center),along=Point2.Dot(axis,center);
                for (int j=1;j<=count;j++)
                {
                    float y=j==count ? path.Length : x+(path.Length-x)*(j-shift)/count;
                    var move=path.AtDistance(y)-at;
                    float disc=Point2.Dot(move,move)-lateral*lateral;
                    if (disc<0) continue;
                    float root=MathF.Sqrt(disc);
                    for (int sign=1;sign>=-1;sign-=2)
                    {
                        float t=along+root*sign;
                        if (t<minimum) break;
                        int turn=Dose(Angle(move,axis*t-center));
                        if (Math.Abs(turn)>=left) continue;
                        float angle=start.Angle+turn*(turn>=0 ? _world.Salts.MoonDeltaDegrees : -_world.Salts.SunDeltaDegrees);
                        float draw=t-minimum;
                        if (draw>.01f)
                            angle+=BrewingSimulator.PourRotation(axis*t,axis*minimum,default,angle,_world.BaseAngle,_world.PourDegreesPerUnit);
                        int close=goal.Tier==1 ? 0 : Math.Max(0,Math.Abs(Dose(goal.Target.Rotation-angle))-(goal.Tier==3?24:137));
                        float rank=Math.Abs(turn)+close+y*(2+2*(_pass%3));
                        list.Add((rank,turn,x,y));
                    }
                }
            }
            list.Sort((a,b)=>a.rank.CompareTo(b.rank));
            var tried=new HashSet<(int,int)>();
            int checks=0;
            foreach (var (_,turn,x,y) in list)
            {
                if (done() || _expired() || checks>=10) break;
                if (!tried.Add(((int)y,turn/15))) continue;
                ++checks;
                var p=x<.005f ? start : Stir(start,x);
                if (p==null || Turn(p,turn) is not {} bend || Stir(bend,y-x) is not {} moved) continue;
                var draw=DrawDistance(moved.At,_origin+axis*minimum,_origin);
                if (Draw(moved,draw) is {} hit) land(hit);
            }
        }
    }
}
