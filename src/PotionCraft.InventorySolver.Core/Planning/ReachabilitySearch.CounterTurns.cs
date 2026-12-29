using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // The two salt purchases are independent. Even an upright effect can
    // benefit from steering a short section, then undoing most of the turn.
    // Use the first lanes for different geometries, with a shared cost bound.
    private void CounterTurns(Prefix root,int pass)
    {
        if (!_request.AllowRotationSalts || _order.ForbidsSalts || root.Tail!=null ||
            root.Depth>=_options.MaxIngredients || _materials.Length==0 ||
            Math.Abs(TierRules.DeltaAngle(root.Angle,_world.BaseAngle))>.0001f) return;
        var salts=_world.Salts;
        var sun=_request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==salts.SunId && i.Count>0);
        var moon=_request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==salts.MoonId && i.Count>0);
        if (sun==null || moon==null || salts.SunDeltaDegrees*salts.MoonDeltaDegrees>=0) return;
        var pool=_lane.Shared.Pool!;
        var clock=Stopwatch.StartNew();
        var limit=Math.Min(.32,_options.BudgetSeconds*.075);
        var origin=_world.BasePosition;
        var portals=_request.AllowVortex && _world.Map.Vortexes.Count!=0;
        var gateLane=portals && _lane.Count>1 && _lane.Index==1;
        var grain=Math.Min(Math.Abs(salts.SunDeltaDegrees),Math.Abs(salts.MoonDeltaDegrees));
        if (grain<.0001f || _lane.Index>0 && !portals) return;
        var step=Math.Clamp((int)Math.Round(2.5f/grain),1,12);
        var phase=pass%step;
        var pairs=new List<(Turn first,Turn second)>();
        var seen=new HashSet<(int,int)>();
        void Pair(int a,int b)
        {
            // Positive counts denote the first purchase being Moon Salt.
            if (a==0 || b<=0) return;
            var first=a>0 ? moon : sun;
            var second=a>0 ? sun : moon;
            int n=Math.Abs(a);
            if (n>first.Count || b>second.Count || !seen.Add((a,b))) return;
            pairs.Add((new Turn(first,n,n*(a>0 ? salts.MoonDeltaDegrees : salts.SunDeltaDegrees)),
                new Turn(second,b,b*(a>0 ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees))));
        }
        foreach (int sign in new[]{1,-1})
        {
            float unit=Math.Abs(sign>0 ? salts.MoonDeltaDegrees : salts.SunDeltaDegrees);
            float opposite=Math.Abs(sign>0 ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees);
            var max=Math.Min(sign>0 ? moon.Count : sun.Count,(int)(90f/unit));
            for (int n=1;n<=max;n++)
            {
                if ((n&127)==0) { Check(); if (clock.Elapsed.TotalSeconds>=limit) return; }
                if (n>step && (n+phase)%step!=0) continue;
                int cancel=(int)Math.Round(n*unit/opposite);
                Pair(sign*n,cancel);
                Pair(sign*n,Math.Max(1,cancel/2));
                foreach (float leave in CounterOffsets)
                {
                    int d=(int)Math.Round(leave/opposite);
                    Pair(sign*n,cancel+d);
                    Pair(sign*n,cancel-d);
                }
            }
        }
        double Price((Turn first,Turn second) pair) => pair.first.Price+pair.second.Price;
        pairs.Sort((a,b)=>Price(a).CompareTo(Price(b)));
        var broad=pairs.ToArray();
        var due=new TurnChoices(_request,_goal);
        for (int i=0;i<_materials.Length;i++)
        {
            Check();
            var m=_materials[(i+pass)%_materials.Length];
            if (m.Path.Definition.IsTeleportation || !CanAdd(root.Used,m,root.Cost) ||
                !_order.TerminalMaterialsSatisfied(root.Used.Add(m.Id)) ||
                !WorthTrying(root.Depth+1,root.Cost+m.Price,pool)) continue;
            var until=limit*(i+1)/_materials.Length;
            if (clock.Elapsed.TotalSeconds>=until) continue;
            var path=m.Path.Full;
            var reverse=PourRayTrack.Build(m.Path,_axis*(-1),partial:true);
            var gates=portals ? _world.Map.Vortexes.Where(g=>
                Math.Max(0,g.ColliderCenter.DistanceTo(origin)-g.ColliderRadius-_world.Physics.Radius-
                    _world.Physics.Offset.Length)+RayGap(g.ExitCenter)<path.Length)
                .OrderBy(g=>g.EntryCenter.DistanceTo(origin)+RayGap(g.ExitCenter)).ToArray() :
                Array.Empty<VortexDefinition>();
            bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=until; }
            var extra=(pass%6) switch { 1=>.25f,3=>.85f,5=>1.7f,_=>0f };
            var goal=_target+_axis*extra;
            var pivots=m.WaterCuts;
            var opposite=salts.SunDeltaDegrees == -salts.MoonDeltaDegrees;
            if (opposite && gates.Length!=0 && (gateLane || _lane.Count==1))
            {
                double cutoff=until-(_lane.Count==1 ? .55 : .22)*limit/_materials.Length;
                CounterAtLanding(root,m,reverse,gates,goal,sun,moon,due,pass,
                    ()=>Stop() || clock.Elapsed.TotalSeconds>=cutoff);
            }
            // On a continuation, first tighten the two doses of a previous
            // improvement independently. Always leave time for new turns.
            pairs.Clear();
            seen.Clear();
            if (_lane.CounterBest.TryGetValue(m.Id,out var prior))
            {
                for (int a=-step;a<=step;a++)
                for (int b=-step;b<=step;b++)
                    Pair(prior.first+a,prior.second+b);
                pairs.Sort((a,b)=>Price(a).CompareTo(Price(b)));
            }
            var neighbors=pairs.Count;
            pairs.AddRange(broad);
            for (int j=0;j<pairs.Count;j++)
            {
                if (Stop()) break;
                bool local=j<neighbors;
                if (local && clock.Elapsed.TotalSeconds>=until-.13*limit/_materials.Length) continue;
                var pair=pairs[j];
                var cost=root.Cost+m.Price+Price(pair);
                if (!WorthTrying(root.Depth+1,cost,pool)) continue;
                var heading=root.Angle+pair.first.Degrees+pair.second.Degrees;
                var extension=local ? prior.extra : extra;
                if (extension==0 && !WorthTrying(root.Depth+1,cost+due.Due(heading),pool)) continue;
                var a=pair.first.Degrees;
                var b=pair.second.Degrees;
                var rotation=new Point2(1,0).Rotate(b);
                Point2 Frame(Point2 v)=>new(Point2.Dot(_axis,v),Point2.Cross(_axis,v));

                // If a jump fixes the new position, solve the remaining
                // displacement first. The counter-turn may happen immediately
                // after landing, or later on the same paid contour.
                bool Join(VortexDefinition? gate,float start,float pivot,float end)
                {
                    if (Stop()) return true;
                    if (start<.01f || end<=pivot+.015f || start>pivot) return false;
                    bool Attempt(float cut)=>Stop() ||
                        TryCounterTurn(root,m,cut,gate,start,pivot,end,pair.first,pair.second);
                    if (gate==null) return Attempt(start);
                    var shift=gate.ColliderCenter-origin-_world.Physics.Offset.Rotate(root.Angle+a);
                    var center=path.AtDistance(start)-shift.Rotate(-a);
                    return InsideDisk(path,center,gate.ColliderRadius+_world.Physics.Radius-.035f,
                        .01f,start-.02f,Attempt);
                }

                var aim=_target+_axis*extension;
                if (local && prior.pivot>0)
                {
                    // Keep the winning geometry while adjusting the doses.
                    // A different pivot changes both continuous intersections.
                    var delta=(aim-(prior.gate?.ExitCenter ?? origin)).Rotate(-a);
                    var radius=.24f/(1<<(pass%5));
                    for (int q=-2;q<=2;q++)
                    {
                        var pivot=prior.pivot+q*radius;
                        if (pivot<.03f || pivot>=path.Length-.015f) continue;
                        var at=path.AtDistance(pivot);
                        if (reverse.VisitPoint(m.Terminal,Frame(delta-at+at.Rotate(b)),rotation,
                            (s,t)=>s+.02f<pivot && Join(prior.gate,s,pivot,t))) break;
                    }
                    continue;
                }
                if ((!opposite || local) && (gateLane || _lane.Count==1))
                {
                    foreach (var gate in gates)
                    {
                        var need=Frame((aim-gate.ExitCenter).Rotate(-a-b));
                        reverse.VisitPoint(m.Terminal,need,new Point2(1,0),(s,t)=>Join(gate,s,s,t));
                        if (Stop()) break;
                    }
                }

                // For a fixed middle cursor v the two remaining unknowns
                // are continuous. Solve -D(s)+R(b)D(t) in the original frame.
                // Without a gate, s is the cursor at the return to the base.
                bool Pivots(VortexDefinition? gate)
                {
                    var delta=(aim-(gate?.ExitCenter ?? origin)).Rotate(-a);
                    if (delta.Length>=path.Length) return false;
                    int stride=Math.Max(1,pivots.Length/24);
                    for (int k=pass%stride;k<pivots.Length;k+=stride)
                    {
                        int index=pivots[k];
                        var at=path.Points[index];
                        var pivot=path.ArcAt(index);
                        var need=Frame(delta-at+at.Rotate(b));
                        if (reverse.VisitPoint(m.Terminal,need,rotation,
                            (s,t)=>s+.02f<pivot && Join(gate,s,pivot,t))) return true;
                    }
                    return false;
                }
                if (!gateLane && Pivots(null)) continue;
                if (gateLane || _lane.Count==1 || pass%2==0)
                    foreach (var gate in gates)
                        if (Stop() || Pivots(gate)) break;
            }
        }
    }

    private static readonly float[] CounterOffsets={1,4,8,11,16,22,29,38,50};

    // At a settled jump the exit position is fixed. Equal and opposite
    // salt steps make the final heading depend only on Moon minus Sun.
    // First intersect the tail with the goal for this difference. Then
    // buy the cheapest common part that can put the earlier stroke in the gate.
    private void CounterAtLanding(Prefix root,Material m,PourRayTrack reverse,VortexDefinition[] gates,
        Point2 goal,InventoryEntry sun,InventoryEntry moon,TurnChoices due,int pass,Func<bool> stop)
    {
        var pool=_lane.Shared.Pool!;
        var path=m.Path.Full;
        var unit=_world.Salts.MoonDeltaDegrees;
        var max=(int)Math.Floor(180.0001f/Math.Abs(unit));
        var baseCost=root.Cost+m.Price;
        var origin=_world.BasePosition;
        var offset=_world.Physics.Offset.Rotate(root.Angle);
        var stride=Math.Clamp((int)Math.Round(2.5f/Math.Abs(unit)),1,12);
        // Broad headings first, then the skipped integer doses. Offset
        // the first sweep on subsequent slices to avoid a fixed cut-off.
        for (int sweep=0;sweep<2;sweep++)
        for (int n=0;n<=max;n++)
        {
            if (stop() || !WorthTrying(root.Depth+1,baseCost,pool)) return;
            if ((n==0 || (n+pass/2)%stride==0)!=(sweep==0)) continue;
            for (int net=-n;net<=n;net+=Math.Max(1,2*n))
            {
                if (net>moon.Count || -net>sun.Count) continue;
                float spin=net*unit;
                double minimum=baseCost+(net<0 ? sun.BasePrice : moon.BasePrice)*n;
                if (goal.DistanceTo(_target)<.0001f) minimum+=due.Due(root.Angle+spin);
                if (!WorthTrying(root.Depth+1,minimum,pool)) continue;
                foreach (var gate in gates)
                {
                    if (stop()) return;
                    var delta=(goal-gate.ExitCenter).Rotate(-spin);
                    var need=new Point2(Point2.Dot(_axis,delta),Point2.Cross(_axis,delta));
                    var toGate=gate.ColliderCenter-origin;
                    var radius=gate.ColliderRadius+_world.Physics.Radius-.035f;
                    if (radius<=0) continue;
                    reverse.VisitPoint(m.Terminal,need,new Point2(1,0),(s,t)=>
                    {
                        if (t<s+.015f || s<.03f || s+radius+offset.Length<toGate.Length) return false;
                        var at=path.AtDistance(s)+offset;
                        // For an entire dose interval, pull the gate back
                        // through the middle angle and inflate it by the
                        // largest possible deviation of its center. An empty
                        // intersection excludes all early cuts in this range.
                        bool Search(int lo,int hi,int sign)
                        {
                            if (lo>hi || !WorthTrying(root.Depth+1,minimum+
                                lo*(sun.BasePrice+moon.BasePrice),pool)) return false;
                            if (stop()) return true;
                            var shift=sign>0 ? Math.Max(0,net) : Math.Max(0,-net);
                            var angle=sign*unit*(shift+(lo+hi)*.5f);
                            var center=at-toGate.Rotate(-angle);
                            if (lo<hi)
                            {
                                var spread=2*toGate.Length*MathF.Sin((hi-lo)*Math.Abs(unit)*MathF.PI/720f);
                                if (!InsideDisk(path,center,radius+spread+.0001f,.01f,s-.02f,_=>true)) return false;
                                int mid=(lo+hi)/2;
                                return Search(lo,mid,sign) || Search(mid+1,hi,sign);
                            }
                            int a=lo+shift,b=a-sign*net;
                            var first=new Turn(sign>0 ? moon : sun,a,a*sign*unit);
                            var second=new Turn(sign>0 ? sun : moon,b,-b*sign*unit);
                            return InsideDisk(path,center,radius,.01f,s-.02f,
                                u=>stop() || TryCounterTurn(root,m,u,gate,s,s,t,first,second));
                        }
                        int limit=Math.Min(max-n,Math.Min(moon.Count-Math.Max(0,net),sun.Count-Math.Max(0,-net)));
                        Search(0,limit,1);
                        Search(0,limit,-1);
                        // Different post-jump intersections can admit cheaper entries.
                        return stop();
                    });
                }
            }
        }
    }

    private bool TryCounterTurn(Prefix root,Material m,float cut,VortexDefinition? gate,
        float start,float pivot,float end,Turn first,Turn second)
    {
        var path=m.Path.Full;
        var origin=_world.BasePosition;
        var name=m.Path.Definition.Name;
        var steps=new List<RecipeStep>(root.Steps);
        // The leading section can itself cross bones. Consume it with
        // shorter returns while upright. Arc length bounds how far each
        // intermediate point can be from the base, including the pour.
        var physics=_world.Physics;
        var room=HazardTree().SignedDistance(origin+physics.Offset.Rotate(root.Angle),out _)-
            physics.Radius-physics.Clearance-.04f;
        var pieces=room>.1f && cut>room && root.Position.DistanceTo(origin)<.0001f
            ? (int)Math.Ceiling(cut/room) : 1;
        float consumed=0;
        for (int i=1;i<=pieces;i++)
        {
            Check();
            var next=i==pieces ? cut : cut*i/pieces;
            var at=(i==1 ? root.Position : origin)+(path.AtDistance(next)-path.AtDistance(consumed));
            var water=at.DistanceTo(origin);
            if (water<.001f) return false;
            steps.Add(new RecipeStep(m.Id,name,i==1 ? 1 : 0,"搅到回拉点",at,
                i==1 ? RecipeAction.Ingredient : RecipeAction.Stir,root.Angle,next-consumed,false));
            steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒回起点，留住剩余路径",
                origin,RecipeAction.Pour,root.Angle,water));
            consumed=next;
        }
        var pos=origin;
        var cursor=cut;
        float spin=0;
        void Pay(Turn turn)
        {
            if (turn.Grains==0) return;
            spin+=turn.Degrees;
            var salt=turn.Salt!;
            steps.Add(new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",pos,RecipeAction.Salt,
                root.Angle+spin,amount:turn.Grains));
        }
        void Stir(float next)
        {
            pos+=(path.AtDistance(next)-path.AtDistance(cursor)).Rotate(spin);
            steps.Add(new RecipeStep(m.Id,name,0,"搅至标记处",pos,RecipeAction.Stir,
                root.Angle+spin,next-cursor,next>=path.Length-.0001f));
            cursor=next;
        }
        Pay(first);
        if (gate!=null)
        {
            Stir(start);
            if (_sim.TouchingVortex(pos,root.Angle+spin,-.015f)!=gate) return false;
            steps.Add(PortalStep(gate,root.Angle+spin));
            pos=gate.ExitCenter;
        }
        if (pivot>cursor) Stir(pivot);
        Pay(second);
        Stir(end);
        if (RayGap(pos)>.01f) return false;
        _stats.GeometryIntersections++;
        if (!Finish(steps.ToArray(),pos,root.Angle+spin)) return false;
        bool won=_hit!=null && PublishWaveHit(_hit);
        _hit=null;
        if (won)
        {
            float beyond=Point2.Dot(pos-_target,_axis);
            _lane.CounterBest[m.Id]=(first.Salt!.Id==_world.Salts.MoonId ? first.Grains : -first.Grains,
                second.Grains,pivot>start ? pivot : 0,beyond>.001f ? beyond : 0,gate);
            _stats.GeometrySolved=true;
        }
        return won;
    }
}
