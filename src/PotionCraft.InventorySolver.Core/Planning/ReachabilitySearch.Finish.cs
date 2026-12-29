using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Adjacent radial pulls can usually be expressed by one input. A
    // tiny isolated pull can also be dispensable, but stroke placement,
    // bottle rotation, health, and cold-tick rounding may all change.
    // The caller therefore retains the original until complete replay.
    internal static List<RecipeStep>? CoalescePours(IReadOnlyList<RecipeStep> source)
    {
        List<RecipeStep>? result=null;
        for (int i=0;i<source.Count;i++)
        {
            var current=source[i];
            if (current.Action!=RecipeAction.Pour)
            {
                result?.Add(current);
                continue;
            }
            var sum=current.TravelDistance;
            int j=i;
            while (j+1<source.Count && source[j+1].Action==RecipeAction.Pour)
                sum+=source[++j].TravelDistance;
            if (j==i && sum>.0015f)
            {
                result?.Add(current);
                continue;
            }
            result??=source.Take(i).ToList();
            i=j;
            if (sum<=.0015f) continue;
            var end=source[j];
            result.Add(new RecipeStep(end.IngredientId,end.Name,0,end.Instruction,end.ExpectedPosition,
                RecipeAction.Pour,end.ExpectedAngle,sum));
        }
        return result;
    }

    // When only a tiny tail remains, the physical end is a repeatable
    // stop. Offer it only for the final stir. A subsequent turn or pour
    // still has to succeed in replay with the new endpoint.
    internal static RecipeStep[]? FinishTinyTail(IReadOnlyList<RecipeStep> steps)
    {
        for (int i=steps.Count-1;i>=0;i--)
        {
            var s=steps[i];
            if (s.Action is RecipeAction.Collect or RecipeAction.Pour or RecipeAction.Salt) continue;
            if (s.Action is not (RecipeAction.Stir or RecipeAction.Ingredient) || s.QueueOnly ||
                s.IsTeleportation || s.StirToEnd || s.AdaptiveStir ||
                s.ExpectedRemainingPathLength is not (>=0 and <=.003f)) return null;
            var result=steps.ToArray();
            result[i]=new RecipeStep(s.IngredientId,s.Name,s.GrindFraction,"搅完剩余路径",s.ExpectedPosition,
                s.Action,s.ExpectedAngle,s.TravelDistance,true,s.MinimumGrind,s.IsTeleportation,
                s.Amount,s.TargetHeat,0,s.GrindInterval,s.PositionTolerance);
            return result;
        }
        return null;
    }

    private bool Finish(RecipeStep[] steps, Point2 from, float angle)
    {
        if (_reattach!=null)
        {
            _hit=_reattach(steps,from,angle);
            return _hit!=null;
        }
        var delta = _world.BasePosition - from;
        var length = delta.Length;
        var radius = _request.ContactRadius;
        if (RayGap(from) > radius + _world.Physics.Offset.Length + .0001f) return false;
        if (TryStop(steps, from, angle, from)) return true;
        if (length < .0001f) return false;
        var direction = delta / length;
        var best = Point2.Dot(_target - from, direction);
        if (best > 0 && TryStop(steps, from, angle, from + direction * Math.Min(length, best))) return true;
        if (_goal == 3) return false;

        // Lower-grade orders require a deliberate offset. Restrict the probes
        // to the portion of the actual pour segment that can touch the effect.
        radius += _world.Physics.Offset.Length;
        var lateral = Point2.Cross(direction, _target - from);
        var half = MathF.Sqrt(Math.Max(0, radius * radius - lateral * lateral));
        var lo = Math.Max(0, best - half); var hi = Math.Min(length, best + half);
        for (var i = 1; i < 16 && hi > lo; i++)
            if (TryStop(steps, from, angle, from + direction * (lo + (hi - lo) * i / 16))) return true;
        return false;
    }

    internal static int AvailableDose(InventoryEntry stock,RecipeStep[] actions)
    {
        int rest=stock.Count;
        foreach (var action in actions)
            if (action.Action==RecipeAction.Salt && action.IngredientId==stock.Id)
                rest=Math.Max(0,rest-action.Amount);
        return rest;
    }

    internal sealed class Proposal
    {
        internal readonly RecipeStep[] Steps;
        internal readonly Point2 From, Stop;
        internal readonly float Angle;
        internal readonly double Cost;
        internal Proposal(RecipeStep[] steps,Point2 from,Point2 stop,float angle,double cost)
        { Steps=steps; From=from; Stop=stop; Angle=angle; Cost=cost; }
    }

    private bool _checkingProposal;

    // Queue nominal improvements only after the first verified solution.
    // Pending candidates neither set a bound nor escape to the result pool.
    // Recompute the final action and run the full physical/robustness screen
    // for each selected candidate, cheapest first.
    private bool Defer(RecipeStep[] prefix,Point2 from,Point2 stop,float angle,double cost)
    {
        var w=_lane.Work;
        if (_checkingProposal || _refitting || _joining || w?.Scout!=true ||
            _options.BudgetSeconds<2 || !_request.SafeOnly || _reattach!=null) return false;
        var old=_lane.Shared.Pool!.GoalGold(_goal);
        if (old-cost>8 || cost>=old-.00001) return false;
        var next=w.Proposals;
        int at=0;
        while (at<next.Count && next[at].Cost<cost-.00001) at++;
        if (at>=4 || at<next.Count && next[at].Cost<=cost+.00001) return true;
        if (next.Count==0)
            w.VerifyAt=System.Diagnostics.Stopwatch.GetTimestamp()+System.Diagnostics.Stopwatch.Frequency/4;
        next.Insert(at,new Proposal(prefix,from,stop,angle,cost));
        if (next.Count>4) next.RemoveAt(4);
        return true;
    }

    private void VerifyNext(Wave wave)
    {
        var list=wave.Proposals;
        if (list.Count==0) return;
        if (list[0].Cost>=_lane.Shared.Pool!.GoalGold(_goal)-.00001)
        {
            list.Clear();
            return;
        }
        var p=list[0];
        _checkingProposal=true;
        try
        {
            if (TryStop(p.Steps,p.From,p.Angle,p.Stop)) Publish();
            list.RemoveAt(0);
        }
        finally { _checkingProposal=false; }
    }

    private bool TryStop(RecipeStep[] prefix, Point2 from, float angle, Point2 stop, int retry=0,
        RecipeStep? previousDose=null,float observedDistance=0,bool preferCenter=false)
    {
        Check();
        var initial=angle;
        var distance = stop.DistanceTo(_target);
        var pour = stop.DistanceTo(from);
        if (pour > 0)
            angle += BrewingSimulator.PourRotation(from, stop, _world.BasePosition, angle, _world.BaseAngle, _world.PourDegreesPerUnit);
        bool Fits(float a)
        {
            var contact = (stop + _world.Physics.Offset.Rotate(a)).DistanceTo(_target);
            return contact <= _request.ContactRadius &&
                _world.Tiers.Tier(distance, TierRules.DeltaAngle(a, _request.Target.Rotation), float.PositiveInfinity) == _goal;
        }

        RecipeStep? turn = null;
        if (!Fits(angle) || retry>0)
        {
            if (_goal != 3 || !_request.AllowRotationSalts || _order.ForbidsSalts ||
                _world.Tiers.RawPower(distance, 0) < 1) return false;
            var salts = _world.Salts;
            var bestCost = double.PositiveInfinity;
            foreach (var item in _request.Snapshot.Inventory)
            {
                var unit = item.Id == salts.SunId ? salts.SunDeltaDegrees : item.Id == salts.MoonId ? salts.MoonDeltaDegrees : 0;
                if (Math.Abs(unit) < .00001f || item.Count <= 0) continue;
                var degrees = TierRules.DeltaAngle(angle, _request.Target.Rotation);
                if (unit * degrees < 0) degrees += Math.Sign(unit) * 360;
                var grains = Math.Min(AvailableDose(item,prefix), (int)Math.Round(degrees / unit));
                if (grains <= 0 || !Fits(angle + grains * unit)) continue;
                // Leave room for small grind and travel errors. At the exact
                // threshold even the last float conversion can lose a grade.
                var turns = prefix.Count(s => s.Action == RecipeAction.Salt);
                var turnsInFlow = prefix.Count(s => s.Action == RecipeAction.VortexArc);
                var margin = turnsInFlow > 0 ? Math.Min(.034f, .006f + turnsInFlow*.003f) :
                    turns > 1 ? Math.Min(.024f, .0035f + turns*.00105f) :
                    prefix.Length <= 5 ? .00072f : .002f;
                // Use the same positional reserve as the hot-arc screen on
                // the first attempt. Its physical replay and all perturbation
                // tests still have to pass. Retain larger margins on retry.
                if (retry==0 && turnsInFlow>0 && !_hasSwamp && _world.Physics.InstantRegeneration &&
                    _request.Optimization==OptimizationMode.CostFirst && _lane.Shared.Pool!=null) margin=.0041f;
                if (retry==1) margin+=.0017f;
                if (retry==2) margin=Math.Max(margin+.004f,Math.Min(.047f,.002f+prefix.Length*.00085f));
                if (retry==2 && _hasSwamp)
                {
                    int strokes=prefix.Count(s=>s.Action==RecipeAction.Stir ||
                        s.Action==RecipeAction.Ingredient && !s.QueueOnly && !s.IsTeleportation);
                    margin=Math.Max(margin,Math.Min(.039f,.019f+strokes*.0011f));
                }
                bool Stable(float a) => Fits(a) &&
                    _world.Tiers.RawPower(Math.Max(observedDistance,distance + margin),
                        TierRules.DeltaAngle(a, _request.Target.Rotation)) >= 1;
                var room = _request.SafeOnly && Stable(angle + grains * unit);
                var lo = 0;
                // If the estimated error exceeds the entire tier radius,
                // a retry must try the closest attainable angle. Falling
                // back to the nominal minimum would repeat the failed dose.
                while (!preferCenter && (room || retry==0) && grains > lo + 1)
                {
                    var mid = (grains + lo) / 2;
                    if (room ? Stable(angle + mid * unit) : Fits(angle + mid * unit)) grains = mid; else lo = mid;
                }
                if (grains * item.BasePrice >= bestCost) continue;
                bestCost = grains * item.BasePrice;
                turn = new RecipeStep(item.Id, item.Name, 0, "按粒数加入旋转盐", stop,
                    RecipeAction.Salt, angle + grains * unit, amount: grains);
            }
            if (turn == null) return false;
            if (turn.Amount==previousDose?.Amount && turn.IngredientId==previousDose.IngredientId)
                return retry<2 && TryStop(prefix,from,initial,stop,retry+1,previousDose,observedDistance);
        }

        var actions = new List<RecipeStep>(prefix);
        if (pour > 0)
            actions.Add(new RecipeStep("base:" + _request.Snapshot.BaseId, "倒基底", 0, "缓慢倒到标记处停手",
                stop, RecipeAction.Pour, angle, travelDistance: pour));
        if (turn != null) actions.Add(turn);
        actions.Add(new RecipeStep("effect:" + _request.Target.EffectId, "收集 " + PlanSummary.Grade(_goal),
            0, "确认等级后拉风箱收集", stop, RecipeAction.Collect, turn?.ExpectedAngle ?? angle));
        var cost = _prices.Estimate(actions);
        if (_skirtGrainLimit is int grainsLimit && cost.Added>_request.RemainingSkirts+grainsLimit+.00001) return false;
        if (_lane.Work?.Scout==true && _lane.Shared.Pool is {} shared &&
            cost.Added>shared.GoalGold(_goal)+.00001) return false;
        if (cost.Added > _options.GoldLimit || !_order.Accepts(_request, actions, _goal)) return false;
        var pieces=prefix.Count(s => s.Action == RecipeAction.Ingredient);
        if ((_lane.Work != null || _refitting || _joining) && _lane.Shared.Pool is { } pool && !WorthTrying(pieces, cost.Added, pool))
            return false;
        if (pieces==1) _stats.SingleReplays++;
        var result = Replay(actions);
        if (!result.Success || result.Tier != _goal) return false;
        if (_lane.Shared.Pool!=null && FinishTinyTail(_trace) is {} toEnd)
        {
            var trial=Replay(toEnd);
            if (trial.Success && trial.Tier==_goal && trial.MinimumHealth>=result.MinimumHealth-.003f)
                result=trial;
            else
            {
                result=Replay(actions);
                if (!result.Success || result.Tier!=_goal) return false;
            }
        }
        if (retry==0 && !preferCenter && Defer(prefix,from,stop,initial,cost.Added)) return false;
        if (pieces==1) _stats.SingleNominal++;
        var plan = new RecipePlan(_request.Snapshot.Sequence, _request.Target.Id, _trace, PlanSummary.Consumption(_trace),
            _goal, result.MinimumHealth, saltGrains: _trace.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount),
            usesVortex: _trace.Any(s => s.Action is RecipeAction.Vortex or RecipeAction.VortexPulse or RecipeAction.VortexArc), goalTier: _goal,
            mandatoryTier: _order.MandatoryTier, materialCost: cost,
            optimization: _order.PrefersCount ? OptimizationMode.CountFirst : _request.Optimization);
        var power = _world.Tiers.RawPower(result.Position.DistanceTo(_target),
            TierRules.DeltaAngle(result.Angle, _request.Target.Rotation));
        var candidate = new SearchCandidate(plan, result.Position, result.Angle, power);
        var adjust=true;
        float required=observedDistance;
        void Reject(RecipeReplayResult failure)
        {
            var physics=_world.Physics;
            bool hp=failure.MinimumHealth<=HealthReserve(physics);
            var error=failure.Position.DistanceTo(_target);
            bool grade=!hp && failure.Failure=="Collect";
            if (pieces==1)
            {
                if (hp) _stats.SingleHealth++;
                else if (!grade) _stats.SingleMotion++;
                else if (_world.Tiers.RawPower(error,0)<1) _stats.SingleDistance++;
                else _stats.SingleAngle++;
            }
            // At zero collider offset, adding salt at the final stationary
            // stop cannot undo an earlier death, lost portal or missed ray.
            if (physics.Offset.Length<1e-6f && (!grade || _world.Tiers.RawPower(error,0)<1)) adjust=false;
            if (grade)
            {
                var extra=_hasSwamp && prefix.Length>10 ? .003f : .0005f;
                required=Math.Max(required,error+extra);
            }
        }
        if (_lane.Shared.Pool != null && !ToleratesDrift(_request, plan, _expired, _sim, Check,Reject))
        {
            _stats.RejectedIntervals++;
            if (RecenterEntry(plan)) return true;
            if (pieces==1) _stats.SingleFragile++;
            // A plan at the exact grade boundary can often be rescued by
            // turning a few grains further, without redoing the entire path.
            // A large in-path turn can nominally meet the grade with no
            // terminal salt. Give it the same recovery opportunity.
            return adjust && retry<2 && !_expired() &&
                (turn!=null || Math.Abs(TierRules.DeltaAngle(angle,_request.Target.Rotation))>.2f) &&
                TryStop(prefix,from,initial,stop,retry+1,turn,required);
        }
        // Preserve an exact, replayed answer even if the robustness pass hits the deadline.
        _hit = GrindRobustness.Exact(candidate, _request);
        if (_lane.Shared.Pool!=null && _goal==3 && !_expired() &&
            CoalescePours(plan.Steps) is {} simpler && _order.Accepts(_request,simpler,_goal))
        {
            var moved=Replay(simpler);
            if (moved.Success && moved.Tier==_goal && moved.MinimumHealth>=plan.MinimumHealth-.003f)
            {
                var next=new RecipePlan(plan.SnapshotSequence,plan.TargetId,_trace,plan.Consumption,
                    _goal,moved.MinimumHealth,saltGrains:plan.SaltGrains,usesVortex:plan.UsesVortex,
                    goalTier:_goal,mandatoryTier:plan.MandatoryTier,materialCost:cost,optimization:plan.Optimization);
                if (ToleratesDrift(_request,next,_expired,_sim,Check))
                {
                    var value=_world.Tiers.RawPower(moved.Position.DistanceTo(_target),
                        TierRules.DeltaAngle(moved.Angle,_request.Target.Rotation));
                    candidate=new SearchCandidate(next,moved.Position,moved.Angle,value);
                    _hit=GrindRobustness.Exact(candidate,_request);
                }
            }
        }
        // As in Wave, publish a fixed grind only after drift checks. Computing
        // a wider manual interval must not hold up the first executable plan.
        if (_lane.Work != null || _refitting || _joining) return true;
        var profiles = _materials.ToDictionary(m => m.Id, m => m.Path, StringComparer.Ordinal);
        try
        {
            var certified = GrindRobustness.Certify(candidate, _request, Check, profiles);
            if (GrindRobustness.VerifyBoundaryProduct(certified, _request, Check, profiles, _world.SpatialIndex))
            {
                var normalized=GrindRobustness.NormalizeExecution(certified, _request, profiles);
                if (ReferenceEquals(normalized,certified) || _lane.Shared.Pool==null ||
                    ToleratesDrift(_request, normalized.Plan, _expired, _sim, Check)) _hit=normalized;
            }
        }
        catch (InvalidOperationException)
        {
            // A failed interval proof must not discard the exact replay above.
            _stats.RejectedIntervals++;
        }
        return true;
    }
}
