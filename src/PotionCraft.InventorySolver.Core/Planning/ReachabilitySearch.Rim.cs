using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // For an exit anywhere in a disk of radius r, the projection of
    // target - center + D(cut) on the suffix must get within r of the
    // pour ray. Intersect the surviving entry disks with cheap prefixes,
    // then solve the spiral angle and the final stir jointly.
    internal static bool TailReachesRay(Geometry.Polyline path,float cut,Point2 center,
        Point2 target,Point2 axis,float radius)
    {
        var head=path.AtDistance(cut);
        var origin=center-target-head;
        float max=radius*radius;
        bool Touch(Point2 p)
        {
            float d=Point2.Cross(axis,p),x=Math.Min(0,Point2.Dot(axis,p));
            return d*d+x*x<=max;
        }
        var end=path.End+origin;
        if (Touch(end)) return true;
        for (int j=path.Points.Count-1;j>0 && path.ArcAt(j)>cut;j--)
        {
            var start=(path.ArcAt(j-1)<cut ? head : path.Points[j-1])+origin;
            if (Touch(start)) return true;
            var step=end-start;
            var a=Point2.Cross(axis,start);
            var b=Point2.Cross(axis,step);
            if (a*(a+b)<=0 && Math.Abs(b)>1e-8f && Touch(start-step*(a/b))) return true;
            if (Point2.Dot(axis,start)<0 || Point2.Dot(axis,end)<0)
            {
                float t=-Point2.Dot(start,step)/Math.Max(1e-12f,Point2.Dot(step,step));
                if (t>0 && t<1 && Touch(start+step*t)) return true;
            }
            end=start;
        }
        return false;
    }

    // Clip the translated entry point q - f*d to the whirlpool disk.
    // The vector d is from the base to an earlier point in this stroke.
    internal static bool PullInterval(Point2 q,Point2 d,float radius,out float lo,out float hi)
    {
        lo=0; hi=0;
        var length=d.Length;
        if (length<.001f || radius<=0) return false;
        var unit=d/length;
        var side=Point2.Cross(unit,q);
        var disc=radius*radius-side*side;
        if (disc<=0) return false;
        float at=Point2.Dot(unit,q),half=MathF.Sqrt(disc);
        lo=Math.Clamp((at-half)/length,0,1);
        hi=Math.Clamp((at+half)/length,0,1);
        return hi>lo+.0001f;
    }

    private void MatchRim()
    {
        var portals=_world.Map.Vortexes;
        if (portals.Count==0 || _world.Physics.Vortex.SpiralThetaPower!=1 || _options.MaxIngredients<2) return;
        var bank=_lane.Shared.Samples;
        var pool=_lane.Shared.Pool!;
        var cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        var lane=_lane.Index/3;
        int round=_lane.Round;
        bool pair=lane%3==0 || bank==null;
        bool spiral=(lane+round)%3!=0;
        bool draw=(lane+round)%2!=0 && !_hasSwamp;
        bool lowCount=lane%3==2 || pair && (lane/3+round)%2==0;
        var fee=pool.GoalGold(_goal,lowCount ? 2 : cap);
        var brew=_request.Snapshot.Brew!;
        var initial=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var root=new Prefix(brew.Position,Array.Empty<RecipeStep>(),initial,0,brew.Health,brew.Angle);
        var timer=Stopwatch.StartNew();
        var seconds=Math.Min(.35,_options.BudgetSeconds*.062);
        bool Stop() { Check(); return timer.Elapsed.TotalSeconds>=seconds; }
        bool Boost(Prefix node,VortexDefinition gate) => spiral && !Stop() && MatchPourArc(node,gate,Stop);
        var pivots=portals.OrderBy(p=>RayGap(p.EntryCenter)).Take(7).ToArray();
        var rng=new Random(104729*round+479*lane+113);
        var choices=_materials.Where(m=>!m.Path.Definition.IsTeleportation && m.Price<fee &&
            CanAdd(initial,m,0)).ToArray();
        if (choices.Length==0) return;
        int skip=(round*5+lane*9)%choices.Length;
        for (int k=0;k<choices.Length;k++)
        {
            var m=choices[(k+skip)%choices.Length];
            var path=m.Path.Full;
            var stride=Math.Max(.065f,path.Length/(64+(lane+round)%4*23));
            foreach (var v in pivots)
            {
                var radius=v.ColliderRadius+_world.Physics.Radius-.022f;
                if (RayGap(v.EntryCenter)>path.Length+radius) continue;
                float phase=(float)rng.NextDouble();
                for (float cut=.012f+phase*stride;cut<path.Length-.01f;cut+=stride)
                {
                    if (Stop()) return;
                    var lead=path.AtDistance(cut);
                    var need=_target-v.EntryCenter+lead;
                    if (!m.Terminal.Overlaps(PourRayTrack.Zero,Point2.Dot(_axis,need),Point2.Cross(_axis,need),radius) ||
                        !TailReachesRay(path,cut,v.EntryCenter,_target,_axis,radius+.032f)) continue;
                    var center=v.ColliderCenter-lead;
                    int tests=0;
                    bool Try(Prefix before)
                    {
                        int count=before.Depth+1;
                        var cost=before.Cost+m.Price;
                        if (before.Tail!=null || count>cap || !WorthTrying(count,cost,pool) ||
                            !CanAdd(before.Used,m,before.Cost) || !_order.TerminalMaterialsSatisfied(before.Used.Add(m.Id))) return false;
                        var at=before.Position+lead;
                        if ((at+_world.Physics.Offset.Rotate(before.Angle)).DistanceTo(v.ColliderCenter)>radius ||
                            at.DistanceTo(v.EntryCenter)<.26f) return false;
                        if (Stop()) return true;
                        tests++;
                        _stats.RimTests++;
                        var node=AdvanceTail(new Edge(before,m,1,at,null,cut,0,true));
                        if (node==null || !(SweepFinish(node,v) || Boost(node,v))) return false;
                        _stats.RimWins++;
                        return true;
                    }
                    bool WithDraw(Prefix before)
                    {
                        if (!draw || before.Tail!=null || !CanAdd(before.Used,m,before.Cost) ||
                            before.Depth>=cap || !WorthTrying(before.Depth+1,before.Cost+m.Price,pool) ||
                            Math.Abs(TierRules.DeltaAngle(before.Angle,_world.BaseAngle))>.0001f) return false;
                        var relative=before.Position-_world.BasePosition;
                        var radial=before.Position+lead-v.ColliderCenter+_world.Physics.Offset.Rotate(before.Angle);
                        if (radial.Length<radius-.10f && rng.Next(4)!=0) return false;
                        var side=0f;
                        int probes=0;
                        var limit=Math.Max(1,m.WaterCuts.Length/26);
                        for (int i=-1;i<m.WaterCuts.Length;i+=limit)
                        {
                            var arc=i<0 ? 0 : path.ArcAt(m.WaterCuts[i]);
                            if (arc>=cut-.03f) break;
                            var vector=relative+path.AtDistance(arc);
                            if (!PullInterval(radial,vector,radius,out var lo,out var hi)) continue;
                            var f=((round+i+lane)%3) switch { 0=>lo+.013f*(hi-lo),1=>hi-.013f*(hi-lo),_=>.5f*(hi+lo) };
                            float amount=vector.Length*f;
                            if (amount<.025f || Math.Abs(amount-side)<.15f) continue;
                            side=amount;
                            if (Stop()) return true;
                            if (probes++>=4) break;
                            var first=i<0 ? before : AdvanceTail(new Edge(before,m,1,default,null,arc,0,true));
                            if (first==null) continue;
                            var after=Pull(first,first.Position-vector*f);
                            if (after==null) continue;
                            var node=AdvanceTail(new Edge(after,i<0 ? m : null,1,default,null,cut,0,true));
                            if (node==null || _sim.TouchingVortex(node.Position,node.Angle,-.005f)!=v) continue;
                            _stats.RimPullTests++;
                            if (SweepFinish(node,v) || Boost(node,v)) { _stats.RimPullWins++; return true; }
                        }
                        return false;
                    }
                    if (Try(root) || WithDraw(root)) return;
                    if (pair)
                    {
                        var aim=center-root.Position-_world.Physics.Offset.Rotate(root.Angle);
                        foreach (var item in _materials)
                        {
                            if (item.Price+m.Price>=fee || !WorthTrying(2,item.Price+m.Price,pool)) break;
                            if (!CanAdd(root.Used,item,0) || !CanAdd(root.Used.Add(item.Id),m,item.Price)) continue;
                            var a=item.Path.Full;
                            if (InsideDisk(a,aim,radius,a.Length*item.Path.Definition.UngroundFraction,a.Length,s=>
                            {
                                var before=Advance(root,item,item.Path.GrindAtArc(s));
                                return before!=null && Try(before);
                            })) return;
                            if (draw && a.End.DistanceTo(aim)<radius+3.5f && Advance(root,item,1) is {} full &&
                                WithDraw(full)) return;
                            if (tests>12) break;
                        }
                        continue;
                    }
                    int ix=Approaches.Bin(center.X),iy=Approaches.Bin(center.Y);
                    var searchRadius=radius+_world.Physics.Offset.Length+(draw ? 2.5f : 0);
                    int pad=Approaches.Bin(searchRadius)+1;
                    var nearby=new List<(Prefix p,double score)>();
                    for (int x=ix-pad;x<=ix+pad;x++)
                    for (int y=iy-pad;y<=iy+pad;y++)
                    {
                        var p=bank!.At(x,y);
                        if (p==null || p.Depth>=cap || p.Cost+m.Price>=fee || p.Tail!=null) continue;
                        var distance=p.Position.DistanceTo(center);
                        if (distance>searchRadius) continue;
                        nearby.Add((p,(lowCount ? p.Depth*10 : 0)+p.Cost+(draw ? Math.Abs(distance-radius) : -distance*1.2)+rng.NextDouble()*3));
                    }
                    foreach (var (p,_) in nearby.OrderBy(t=>t.score).Take(10))
                        if (Try(p) || WithDraw(p)) return;
                }
            }
        }
    }
}
