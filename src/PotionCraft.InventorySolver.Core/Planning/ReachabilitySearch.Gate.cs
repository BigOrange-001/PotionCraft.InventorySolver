using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        var choices=_materials.Where(m=>!m.Path.Definition.IsTeleportation &&
            CanAdd(root.Used,m,0) && m.Price+_materials[0].Price<fee).ToArray();
        if (choices.Length==0) return;
        float Radius(VortexDefinition v) => v.ColliderRadius+_world.Physics.Radius-.016f;
        var pairs=(from a in gates where a.ColliderCenter.DistanceTo(root.Position)<23
                   from b in gates where b!=a && a.ExitCenter.DistanceTo(b.ColliderCenter)<15
                   let gap=Math.Min(RayGap(b.ExitCenter),RayGap(b.EntryCenter)-Radius(b))
                   where gap<12 orderby gap+a.EntryCenter.DistanceTo(root.Position)*.19f select (a,b,gap)).ToArray();
        int first=lane==0 ? 0 : (round*3+lane)%choices.Length;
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
                    float step=Math.Max(.025f,path.Length/485);
                    var lead=(float)rng.NextDouble()*step;
                    for (float s=.013f+lead;s<path.Length-Math.Max(.02f,gap);s+=step)
                    {
                        var center=delta+curve.AtDistance(s);
                        if (!curve.Bounds.Expand(radius).Contains(center)) continue;
                        if (Stop()) return;
                        var need=approach-path.AtDistance(s);
                        bool reachable=false;
                        foreach (var candidate in earlier)
                        {
                            if (candidate.Price+m.Price+spin.Price>=fee) break;
                            if (candidate.Path.Full.Length+gate>=need.Length) { reachable=true; break; }
                        }
                        if (!reachable) continue;
                        Prefix? before=null;
                        bool tried=false;
                        InsideDisk(curve,center,radius,s+.035f,curve.Length-.025f,t=>
                        {
                            if (Stop()) return true;
                            var rest=curve.TailRelative(s).Prefix(t-s);
                            _stats.GateTests++;
                            var probe=RecipeReplay.Stir(_world.Physics,_routing,entrance.ExitCenter,rest,angle,1,Check);
                            if (!probe.Success) return false;
                            _stats.GateSurvivals++;
                            if (!tried)
                            {
                                tried=true;
                                foreach (var a in earlier)
                                {
                                    if (a.Price+m.Price+spin.Price>=fee || Stop()) break;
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
                            var second=AdvanceTail(new Edge(before,null,0,default,null,t,0,true));
                            if (second==null || _sim.TouchingVortex(second.Position,angle,-.005f)!=exit) return false;
                            _stats.GateArrivals++;
                            bool result=false;
                            if (RayGap(exit.ExitCenter)<curve.Length-t+.04f &&
                                ThroughPortal(second,exit) is {} landed)
                            {
                                _stats.GateLandings++;
                                result=CloseTail(landed,landed.Tail!);
                            }
                            if (!result) result=SweepFinish(second,exit);
                            if (result)
                            {
                                _stats.GateWins++;
                                fee=Math.Min(fee,pool.GoalGold(_goal,cap));
                            }
                            return result;
                        });
                    }
                }
            }
        }
    }
}
