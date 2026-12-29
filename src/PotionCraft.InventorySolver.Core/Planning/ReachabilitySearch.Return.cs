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
    internal static void RefineReturns(SearchRequest request, SearchOptions options, SearchDiagnostics stats,
        OrderConstraints order, Func<bool> expired, CancellationToken token, Frontier lane)
    {
        if (!request.AllowVortex || lane.Shared.Pool==null || lane.Shared.Materials==null || expired()) return;
        var pass=new ReachabilitySearch(request,options,stats,3,order,expired,token,lane)
            { _materials=lane.Shared.Materials, _refitting=true };
        try { pass.ReduceReturnSalt(); }
        catch (EndOfProbe) { stats.GeometryTimedOut=true; }
    }

    // After the final stir, the unused contour may turn without changing
    // any paid displacement. The last pour can cross a gate even when its
    // two endpoints are outside. Keep the paid stop until a cheaper full
    // replay has been admitted to the same pool.
    private void ReduceReturnSalt()
    {
        if (_world.PourDegreesPerUnit<=0 || _world.Physics.Vortex.SpiralThetaPower!=1 ||
            _world.Map.Vortexes.Count==0) return;
        var pool=_lane.Shared.Pool!;
        var cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        for (int k=0;k<=cap;k++)
        {
            var plan=pool.At(k)?.Plan;
            if (plan==null || plan.PredictedTier!=_goal || plan.MaterialCost==null ||
                _lane.CheckedReturns.TryGetValue(k,out var seen) && ReferenceEquals(seen,plan)) continue;
            Check();
            var steps=plan.Steps;
            if (steps.Count>=3 && steps[^1].Action==RecipeAction.Collect &&
                steps[^2].Action==RecipeAction.Salt && steps[^3].Action==RecipeAction.Pour &&
                (steps[^2].IngredientId==_world.Salts.SunId || steps[^2].IngredientId==_world.Salts.MoonId))
            {
                var first=steps.Count-3;
                while (first>0 && steps[first-1].Action==RecipeAction.Pour) first--;
                var angle=steps[^3].ExpectedAngle;
                var back=TierRules.DeltaAngle(angle,_world.BaseAngle);
                var wanted=TierRules.DeltaAngle(angle,_request.Target.Rotation);
                if (back*wanted>0) TryReturnGates(plan,first);
            }
            // A timeout leaves this candidate eligible for the next slice.
            _lane.CheckedReturns[k]=plan;
        }
    }

    private void TryReturnGates(RecipePlan plan,int first)
    {
        var brew=_request.Snapshot.Brew!;
        var steps=plan.Steps;
        var from=first==0 ? brew.Position : steps[first-1].ExpectedPosition;
        if (from==null || steps[^3].ExpectedPosition is not {} stop) return;
        var candidates=new List<int>();
        var physics=_world.Physics;
        _world.Map.QueryVortexes(Bounds2.Segment(from.Value,stop).Expand(physics.Radius+physics.Offset.Length),candidates);
        if (candidates.Count==0) return;
        var prefix=steps.Take(first).ToArray();
        var cost=_prices.Estimate(prefix).Added;
        var pool=_lane.Shared.Pool!;
        if (!WorthTrying(plan.IngredientCount,cost,pool)) return;

        // Recover the actual bottle state immediately before the pour.
        // All queued paths are retained in the prefix for the final replay.
        var at=brew.Position;
        var heading=brew.Angle;
        var hp=brew.Health;
        _stats.GeometryReplays++;
        var replay=RecipeReplay.Run(_request,plan,simulator:_sim,checkpoint:Check,followArcMarkers:false,
            observe:(i,p,a,h,_)=>{if (i==first-1) { at=p; heading=a; hp=h; }});
        if (!replay.Success || replay.Tier!=_goal) return;
        var held=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        foreach (var s in prefix)
            if (s.Action==RecipeAction.Ingredient) held=held.Add(s.IngredientId);
        var start=new Prefix(at,prefix,held,cost,hp,heading,plan.IngredientCount);
        var back=TierRules.DeltaAngle(heading,_world.BaseAngle);
        foreach (var index in candidates)
        {
            var gate=_world.Map.Vortexes[index];
            var radius=gate.ColliderRadius+physics.Radius-physics.Offset.Length-.06f;
            if (radius<=0 || !CutRange(at,stop,gate.ColliderCenter,gate.ColliderCenter,radius,0,out _,out _)) continue;

            // A full water stroke ends on the near rim. The next heating
            // stroke moves outward, replenishing distance for another pour.
            // Keep intermediate exits in case the last one is obstructed.
            var draws=new List<Prefix>();
            DrawInGate(start,gate,back,drawn=>
            {
                draws.Add(drawn);
                var need=TierRules.DeltaAngle(drawn.Angle,_request.Target.Rotation);
                return back*need<=0 || _world.Tiers.RawPower(.008f,need)>=1;
            });
            for (int i=draws.Count-1;i>=0;i--)
            {
                Check();
                if (!WorthTrying(plan.IngredientCount,cost,pool)) return;
                ReturnToRay(draws[i],gate);
            }
        }
    }

    // Intersect the clockwise spiral with the outward ray through the
    // target. Correct the ideal arc against the simulated steering pulses
    // before pricing any residual turn with the ordinary finish logic.
    private void ReturnToRay(Prefix drawn,VortexDefinition gate)
    {
        Span<float> roots=stackalloc float[12];
        var pitch=_world.Physics.Vortex.SpiralStep;
        var count=SpiralDrawRoots(_world.BasePosition,drawn.Position,gate.EntryCenter,_target,pitch,roots);
        for (int i=0;i<count;i++)
        {
            if (!PredictArc(drawn.Position,gate,roots[i],out _,out var travel)) continue;
            _stats.PumpTests++;
            Prefix? exit=null;
            for (int step=0;step<3;step++)
            {
                Check();
                var arc=Bend(new Edge(drawn,null,0,default,gate,0,travel,false),gate);
                if (arc==null || exit!=null && RayGap(arc.Position)>=RayGap(exit.Position)) break;
                exit=arc;
                var error=Point2.Cross(_axis,arc.Position-_target);
                if (Math.Abs(error)<.0007f) break;
                var radial=arc.Position-gate.EntryCenter;
                if (radial.Length<.12f) break;
                var tangent=new Point2(radial.Y,-radial.X)-radial*(pitch/(2*MathF.PI*radial.Length));
                var rate=Point2.Cross(_axis,tangent)/tangent.Length;
                if (Math.Abs(rate)<.03f) break;
                travel-=Math.Clamp(error/rate,-.1f,.1f);
                if (travel<.04f) break;
            }
            if (exit==null || _world.Tiers.RawPower(RayGap(exit.Position),0)<1 ||
                !Finish(exit.Steps,exit.Position,exit.Angle)) continue;
            if (_hit!=null && PublishWaveHit(_hit)) _stats.PumpWins++;
            _hit=null;
            if (!WorthTrying(drawn.Depth,drawn.Cost,_lane.Shared.Pool!)) return;
        }
    }
}
