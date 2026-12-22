using System;
using System.Collections.Generic;
using System.Diagnostics;
using PotionCraftInventorySolver.Core.Geometry;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Aim A(u) - f*A(s) into the disk translated by the cut of
    // B. Solve the interval in f rather than picking a few pour sizes.
    // In particular an early draw can remove the lateral bulge of A
    // without giving up most of its forward displacement.
    private Prefix? AlignGate(Prefix root,Material a,Point2 need,float radius,Func<bool> stop,Random rng)
    {
        var path=a.Path.Full;
        float lower=path.Length*a.Path.Definition.UngroundFraction;
        Prefix? best=null;
        if (InsideDisk(path,need,radius,lower,path.Length,u=>
        {
            best=Advance(root,a,a.Path.GrindAtArc(u));
            return best!=null;
        })) return best;
        if (a.Path.Definition.IsTeleportation ||
            Math.Abs(TierRules.DeltaAngle(root.Angle,_world.BaseAngle))>.00001f) return null;
        var offset=root.Position-_world.BasePosition;
        int stride=Math.Max(1,path.Points.Count/67);
        var shift=rng.Next(stride);
        for (int i=path.Points.Count-1;i>0;i-=stride)
        {
            float u=path.ArcAt(i);
            if (u<lower) break;
            var error=path.Points[i]-need;
            if (error.Length>radius+offset.Length+u) continue;
            if (stop()) return null;
            for (int j=1+shift;j<i;j+=stride)
            {
                var v=offset+path.Points[j];
                if (!PullInterval(error,v,radius,out var lo,out var hi)) continue;
                float f=(lo+hi)*.5f;
                var d=f*v.Length;
                if (d<.01f || u-path.ArcAt(j)<.02f) continue;
                var water=new Draw(path.ArcAt(j),d);
                best=WaterStroke(new Edge(root,a,1,default,null,u,0,false,water:water));
                if (best!=null) return best;
            }
        }
        return null;
    }

    // A full return discards the first part of A. When both herbs are
    // already queued, one dose can turn the remainder of A and all of B.
    // For a fixed cursor on B, solve for an ordered chord of A. Search
    // supporting directions of the chord set, retaining only real chords
    // (a convex combination of two incompatible grinds is not a route).
    internal static bool GateChord(Polyline path,float min,Point2 target,float radius,
        out float first,out float last)
    {
        first=last=0;
        float length=target.Length;
        if (length<.01f || length>path.Length+radius || min>path.Length || radius<=0) return false;
        var axis=target/length;
        float left=-90,right=90;
        float closest=float.PositiveInfinity;
        for (int sweep=0;sweep<13;sweep++)
        {
            float angle=(left+right)*.5f;
            var dir=axis.Rotate(angle);
            float low=0,high=float.NegativeInfinity,begin=0;
            float u=0,v=0;
            for (int i=1;i<path.Points.Count;i++)
            {
                var h=Point2.Dot(path.Points[i],dir);
                float arc=path.ArcAt(i);
                if (arc>=min)
                {
                    if (path.ArcAt(i-1)<min)
                    {
                        float d=Point2.Dot(path.AtDistance(min),dir)-low;
                        if (d>high) { high=d; u=begin; v=min; }
                    }
                    if (h-low>high) { high=h-low; u=begin; v=arc; }
                }
                if (h<low) { low=h; begin=arc; }
            }
            if (high+radius<Point2.Dot(dir,target)-.00001f) return false;
            var error=path.AtDistance(v)-path.AtDistance(u)-target;
            float distance=error.Length;
            if (distance<closest && v-u>.01f)
            {
                closest=distance;
                first=u;
                last=v;
                if (distance<radius-.03f) return true;
            }
            if (Point2.Cross(dir,error)>0) right=angle; else left=angle;
        }
        return closest<radius;
    }

    private Prefix? TurnThroughGate(Prefix root,Material a,Material b,VortexDefinition gate,
        float cursor,Turn turn)
    {
        if (turn.Salt==null || a.Path.Definition.IsTeleportation ||
            root.Position.DistanceTo(_world.BasePosition)>.00001f ||
            Math.Abs(TierRules.DeltaAngle(root.Angle,_world.BaseAngle))>.0001f) return null;
        float angle=root.Angle+turn.Degrees;
        var target=(gate.ColliderCenter-root.Position-_world.Physics.Offset.Rotate(angle)).Rotate(-turn.Degrees)
            -b.Path.Full.AtDistance(cursor);
        var contour=a.Path.Full;
        float radius=gate.ColliderRadius+_world.Physics.Radius-.004f;
        _stats.GateChords++;
        if (!GateChord(contour,contour.Length*a.Path.Definition.UngroundFraction,target,radius,
                out float draw,out float stop)) return null;
        float grind=a.Path.GrindAtArc(stop);
        var stroke=a.Path.AtGrind(grind);
        if (stroke.Length<draw+.01f) return null;
        var steps=new List<RecipeStep>(root.Steps);
        steps.Add(new RecipeStep(a.Id,a.Path.Definition.Name,grind,"先投料",root.Position,
            expectedAngle:root.Angle,queueOnly:true));
        int index=steps.Count;
        steps.Add(new RecipeStep(b.Id,b.Path.Definition.Name,1,"先投料",root.Position,
            expectedAngle:root.Angle,queueOnly:true));
        if (draw>0)
        {
            var p=stroke.AtDistance(draw);
            if (p.Length<.005f) return null;
            steps.Add(new RecipeStep(a.Id,a.Path.Definition.Name,0,"搅至加水点",
                root.Position+p,RecipeAction.Stir,root.Angle,draw,false));
            steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                "倒回起点",root.Position,RecipeAction.Pour,root.Angle,p.Length));
        }
        steps.Add(new RecipeStep(turn.Salt.Id,turn.Salt.Name,0,"一起旋转剩余路径",
            root.Position,RecipeAction.Salt,angle,amount:turn.Grains));
        var entry=root.Position+(stroke.End-stroke.AtDistance(draw)+b.Path.Full.AtDistance(cursor)).Rotate(turn.Degrees);
        if (_sim.TouchingVortex(entry,angle,-.003f)!=gate) return null;
        steps.Add(new RecipeStep(b.Id,b.Path.Definition.Name,0,"搅至漩涡入口",
            entry,RecipeAction.Stir,angle,stroke.Length-draw+cursor,false));
        // The prefix is speculative. Full replay checks the whole queue,
        // contact history, and health before any solution can be offered.
        var pivot=new Prefix(entry,steps.ToArray(),root.Used.Add(a.Id).Add(b.Id),
            root.Cost+a.Price+b.Price+turn.Price,1,angle,root.Depth+2,
            new Remainder(b,index,cursor,turn.Degrees));
        _stats.GateQueues++;
        return ThroughPortal(pivot,gate);
    }

    // A completed flight fixes the new origin. First test the entire
    // intervening curve against the bones. Only then solve the approach
    // to the first gate. The predicted health of 1 here never authorises
    // a plan: all accepted paths must replay from the original bottle.
    private void ChainGates()
    {
        if (_hasSwamp || _materials.Length<1 || _options.MaxIngredients<2 ||
            _world.Map.Vortexes.Count<2 || !_world.Physics.InstantRegeneration) return;
        var pool=_lane.Shared.Pool!;
        int cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        var fee=Math.Min(pool.GoalGold(_goal,cap),_options.GoldLimit);
        if (!double.IsFinite(fee) || fee<2*_materials[0].Price) return;
        var clock=Stopwatch.StartNew();
        var seconds=Math.Min(.21,.046*_options.BudgetSeconds);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=seconds; }
        int lane=_lane.Index/4;
        int round=_lane.Round;
        var rng=new Random(17381*round+2039*lane);
        var brew=_request.Snapshot.Brew!;
        var used=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var root=new Prefix(brew.Position,Array.Empty<RecipeStep>(),used,0,brew.Health,brew.Angle);
        var offset=_world.Physics.Offset.Rotate(root.Angle);
        var gates=_world.Map.Vortexes;
        var salts=_world.Salts;
        var turns=new List<Turn>{default};
        if (_request.AllowRotationSalts && !_order.ForbidsSalts)
            foreach (var item in _request.Snapshot.Inventory)
            {
                var unit=item.Id==salts.SunId ? salts.SunDeltaDegrees : item.Id==salts.MoonId ? salts.MoonDeltaDegrees : 0;
                if (Math.Abs(unit)<.0001f) continue;
                foreach (int n in new[]{1,2,3+rng.Next(15)})
                    if (n<=item.Count) turns.Add(new Turn(item,n,n*unit));
            }
        bool tight=turns.Count>1 && fee<3*_materials[0].Price && (round+lane)%3!=2;
        if (tight)
        {
            turns=turns.Where(t=>t.Salt!=null && t.Price+2*_materials[0].Price<fee)
                .OrderBy(t=>t.Price).ToList();
            if (turns.Count==0) return;
            // Share small angles across parallel lanes rather than spending
            // the whole slice at the first material and direction.
            int family=(round+lane)/3*2+(round+lane)%3;
            turns=new List<Turn> { turns[family%turns.Count] };
        }
        var choices=_materials.Where(m=>!m.Path.Definition.IsTeleportation &&
            CanAdd(root.Used,m,0) && m.Price+_materials[0].Price<fee).ToArray();
        if (choices.Length==0) return;
        if (tight) Array.Sort(choices,(a,b)=>b.Path.Full.Length.CompareTo(a.Path.Full.Length));
        float Radius(VortexDefinition v) => v.ColliderRadius+_world.Physics.Radius-.016f;
        var pairs=(from a in gates where a.ColliderCenter.DistanceTo(root.Position)<23
                   from b in gates where b!=a && a.ExitCenter.DistanceTo(b.ColliderCenter)<15
                   let gap=Math.Min(RayGap(b.ExitCenter),RayGap(b.EntryCenter)-Radius(b))
                   where gap<12 orderby gap+a.EntryCenter.DistanceTo(root.Position)*.19f select (a,b,gap)).ToArray();
        int first=lane==0 || tight && (lane+round)%2==0 ? 0 : (round*3+lane)%choices.Length;
        for (int k=0;k<choices.Length;k++)
        {
            var m=choices[(first+k)%choices.Length];
            if (m.Price+_materials[0].Price>=fee) continue;
            var path=m.Path.Full;
            var wide=path.Bounds;
            float diameter=new Point2(wide.MaxX-wide.MinX,wide.MaxY-wide.MinY).Length;
            var earlier=_materials.Where(x=>x.Price+m.Price<fee && CanAdd(used,x,0) &&
                CanAdd(used.Add(x.Id),m,x.Price) && _order.TerminalMaterialsSatisfied(used.Add(x.Id).Add(m.Id))).ToArray();
            foreach (var (entrance,exit,gap) in pairs)
            {
                var between=exit.ColliderCenter-entrance.ExitCenter;
                if (diameter+Radius(exit)<between.Length || gap>diameter) continue;
                float gate=Radius(entrance);
                var approach=entrance.ColliderCenter-root.Position-offset;
                int variant=(round+lane)%turns.Count;
                for (int j=0;j<turns.Count;j++)
                {
                    if (Stop()) return;
                    var spin=turns[(j+variant)%turns.Count];
                    if (m.Price+spin.Price+_materials[0].Price>=fee) continue;
                    float angle=root.Angle+spin.Degrees;
                    var curve=spin.Salt==null ? path : path.Rotate(spin.Degrees);
                    var delta=between-_world.Physics.Offset.Rotate(angle);
                    var radius=Radius(exit);
                    var inlet=tight ? (entrance.ColliderCenter-root.Position-_world.Physics.Offset.Rotate(angle))
                            .Rotate(-spin.Degrees) : approach;
                    float step=tight ? .0105f : Math.Max(.025f,path.Length/485);
                    var lead=(float)rng.NextDouble()*step;
                    for (float s=.013f+lead;s<path.Length-Math.Max(.02f,gap);s+=step)
                    {
                        var center=delta+curve.AtDistance(s);
                        if (!curve.Bounds.Expand(radius).Contains(center)) continue;
                        if (Stop()) return;
                        var need=inlet-path.AtDistance(s);
                        bool reachable=false;
                        foreach (var candidate in earlier)
                        {
                            if (candidate.Price+m.Price+spin.Price>=fee) break;
                            if (candidate.Path.Full.Length+gate+.016f<need.Length) continue;
                            if (tight)
                            {
                                var bounds=candidate.Path.Full.Bounds;
                                var dx=Math.Max(0,Math.Abs(need.X)-(bounds.MaxX-bounds.MinX));
                                var dy=Math.Max(0,Math.Abs(need.Y)-(bounds.MaxY-bounds.MinY));
                                if (dx*dx+dy*dy>(gate+.016f)*(gate+.016f)) continue;
                            }
                            reachable=true;
                            break;
                        }
                        if (!reachable) continue;
                        Prefix? before=null;
                        bool tried=false,queued=false;
                        InsideDisk(curve,center,radius,s+.035f,curve.Length-.025f,t=>
                        {
                            if (Stop()) return true;
                            var rest=curve.TailRelative(s).Prefix(t-s);
                            _stats.GateTests++;
                            var probe=RecipeReplay.Stir(_world.Physics,_routing,entrance.ExitCenter,rest,angle,1,Check);
                            if (probe.Success) _stats.GateSurvivals++;
                            else if (!tight) return false;
                            if (!tried)
                            {
                                tried=true;
                                foreach (var a in earlier)
                                {
                                    if (a.Price+m.Price+spin.Price>=fee || Stop()) break;
                                    if (tight && spin.Salt!=null)
                                    {
                                        before=TurnThroughGate(root,a,m,entrance,s,spin);
                                        if (before!=null) { queued=true; break; }
                                        continue;
                                    }
                                    var prior=AlignGate(root,a,need,gate,Stop,rng);
                                    if (prior==null) continue;
                                    var start=AdvanceTail(new Edge(prior,m,1,default,null,s,0,true));
                                    if (start==null || _sim.TouchingVortex(start.Position,root.Angle,-.005f)!=entrance) continue;
                                    before=ThroughPortal(start,entrance);
                                    if (before==null) continue;
                                    if (spin.Salt is {} salt)
                                    {
                                        var stepSalt=new RecipeStep(salt.Id,salt.Name,0,"旋转传送后剩余路径",
                                            before.Position,RecipeAction.Salt,angle,amount:spin.Grains);
                                        before=new Prefix(before.Position,Append(before.Steps,stepSalt),before.Used,
                                            before.Cost+spin.Price,before.Health,angle,before.Depth,
                                            new Remainder(m,before.Tail!.Start,s,spin.Degrees));
                                    }
                                    break;
                                }
                            }
                            if (before==null) return true;
                            bool TryEntry(float entry)
                            {
                                if (entry<s+.01f || entry>=curve.Length-.008f ||
                                    (curve.AtDistance(entry)-center).Length>radius || Stop()) return false;
                                var second=AdvanceTail(new Edge(before,null,0,default,null,entry,0,true));
                                if (second==null || _sim.TouchingVortex(second.Position,angle,-.005f)!=exit) return false;
                                _stats.GateArrivals++;
                                bool result=false;
                                if (RayGap(exit.ExitCenter)<curve.Length-entry+.06f &&
                                    ThroughPortal(second,exit) is {} landed)
                                {
                                    _stats.GateLandings++;
                                    result=CloseTail(landed,landed.Tail!);
                                }
                                if (!result) result=SweepFinish(second,exit);
                                if (result)
                                {
                                    _stats.GateWins++;
                                    if (queued) _stats.GateQueueWins++;
                                    fee=Math.Min(fee,pool.GoalGold(_goal,cap));
                                }
                                return result;
                            }
                            if (TryEntry(t)) return true;
                            // Crossing a narrow bone field can leave only a short
                            // interval between recovery and the next collision.
                            if (queued)
                            {
                                float shift=(float)rng.NextDouble()*.02f;
                                for (int k=1;k<=20 && !Stop();k++)
                                    if (TryEntry(t-.02f*k+shift) || TryEntry(t+.02f*k-shift)) return true;
                            }
                            return false;
                        });
                    }
                }
            }
        }
    }
}
