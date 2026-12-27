using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A slow-regeneration base carries contact phase errors into the next
    // stroke. Allow a second native tick for a shifted crossing or exit.
    internal static float HealthReserve(PhysicsSettings p) =>
        p.ColdStirArc*Math.Abs(p.Strong)*(p.InstantRegeneration ? 1 : 2);
    private float RequiredReserve => _request.SafeOnly ? HealthReserve(_world.Physics) : 0;

    // Teleportation sets the position but does not reset a paid tail or
    // a heading modified by earlier pours. Drop earlier controls only
    // after landing with an empty queue and no previous salt rotations.
    internal static int DriftStart(RecipePlan plan)
    {
        int start=0;
        for (int i=0;i<plan.Steps.Count;i++)
        {
            var s=plan.Steps[i];
            if (s.Action==RecipeAction.Salt) break;
            if (s.Action==RecipeAction.Vortex && s.ExpectedRemainingPathLength is <=.00001f)
                start=i+1;
        }
        return start;
    }

    private static readonly (int Hz, float Phase, bool Spoon)[] Cadences =
        (from hz in new[] { 30, 60, 144, 90, 120, 165 }
         from phase in new[] { 0f, .35f, .7f }
         let fast = hz switch { 30 => 240, 60 => 360, 90 => 200, 120 => 300, _ => 0 }
         from sample in new[] { (hz, phase, false), (hz, phase, true), (fast, phase, true) }
         where sample.Item1 != 0
         select sample).ToArray();

    // Only independent simulator calls run on workers. Check the budget
    // on the caller before each batch and consume results in cadence order.
    internal static bool CheckCadences(ParallelOptions? parallel, Func<bool> expired,
        Func<int, (RecipeReplayResult Result, bool Swamp)> frame,
        Func<RecipeReplayResult, bool> safe, ref bool swamp)
    {
        var width = Math.Clamp(parallel?.MaxDegreeOfParallelism ?? 1, 1, Cadences.Length);
        var samples = width > 1 ? new (RecipeReplayResult Result, bool Swamp)[width] : null;
        for (int start = 0; start < Cadences.Length; start += width)
        {
            if (expired()) return false;
            var count = Math.Min(width, Cadences.Length - start);
            if (samples != null)
            {
                var offset = start;
                Parallel.For(0, count, parallel!, i => { samples[i] = frame(offset + i); });
                if (expired()) return false;
            }
            for (int i = 0; i < count; i++)
            {
                var sample = samples == null ? frame(start + i) : samples[i];
                swamp |= sample.Swamp;
                if (!safe(sample.Result)) return false;
            }
        }
        return true;
    }

    private static RecipeStep Shift(RecipeStep s, float delta) => new RecipeStep(s.IngredientId,s.Name,s.GrindFraction,s.Instruction,
        s.ExpectedPosition,s.Action,s.ExpectedAngle,Math.Max(0,s.TravelDistance+delta),s.StirToEnd,
        s.MinimumGrind,s.IsTeleportation,s.Amount,s.TargetHeat,s.ExpectedRemainingPathLength,s.GrindInterval,
        s.PositionTolerance,s.AdaptiveStir,s.QueueOnly);

    // Reuse the same joint extremum for steering and for the mandatory
    // independent replay. Never feed a shortened trial back as a recipe.
    private static void ShortQueueCorner(IReadOnlyList<RecipeStep> steps,RecipeStep[] altered,float[] g)
    {
        for (int i=0;i<steps.Count;i++)
        {
            var step=steps[i];
            g[i]=Math.Max(0,step.GrindFraction-.0001f);
            if (step.Action is RecipeAction.Ingredient or RecipeAction.Stir &&
                !step.StirToEnd && !step.QueueOnly && !step.IsTeleportation)
                altered[i]=Shift(step,.0005f);
        }
    }

    // Changing a fully consumed throw before a jump translates the
    // approach without changing the paid suffix on the far side. Never
    // discard a grazing entry based only on its nominal clearance.
    private static float EntryRoom(SearchRequest request,IReadOnlyList<RecipeStep> steps,int i,
        RecipeAction action=RecipeAction.Vortex)
    {
        if(i<1 || steps[i].Action!=action || steps[i-1].ExpectedPosition is not {} p)
            return float.PositiveInfinity;
        var physics=request.World.Physics;
        var hit=p+physics.Offset.Rotate(steps[i-1].ExpectedAngle);
        var gate=request.World.Map.ClosestVortex(hit,physics.Radius+.001f);
        return gate==null?float.PositiveInfinity:
            gate.ColliderRadius+physics.Radius-hit.DistanceTo(gate.ColliderCenter);
    }

    // A drift of the last approach and an earlier grind error can add
    // constructively even when each one alone passes the entry test.
    private static IEnumerable<RecipePlan> EntryCorners(SearchRequest request,RecipePlan plan)
    {
        var steps=plan.Steps;
        for(int i=1;i<steps.Count;i++)
        {
            // After a jump the cursor can still carry an earlier stir
            // error. Test both signs together across the last few controls
            // before a grazing spiral, including the approach to the jump.
            if(EntryRoom(request,steps,i,RecipeAction.VortexArc)<.006f)
            {
                var controls=new List<int>(5);
                for(int j=i-1;j>=0 && controls.Count<5;j--)
                {
                    var s=steps[j];
                    if(s.Action==RecipeAction.Vortex && s.ExpectedRemainingPathLength is <=.0001f)break;
                    if(s.Action is RecipeAction.Pour or RecipeAction.VortexArc ||
                        s.Action is RecipeAction.Ingredient or RecipeAction.Stir &&
                        !s.StirToEnd && !s.QueueOnly && !s.IsTeleportation)controls.Add(j);
                }
                if(controls.Count>=2)
                for(int mask=0;mask<(1<<controls.Count);mask++)
                {
                    var shifted=steps.ToArray();
                    for(int k=0;k<controls.Count;k++)
                        shifted[controls[k]]=Shift(steps[controls[k]],(mask&(1<<k))==0 ? -.0005f : .0005f);
                    yield return new RecipePlan(plan.SnapshotSequence,plan.TargetId,shifted,plan.Consumption,plan.PredictedTier);
                }
            }
            if(EntryRoom(request,steps,i)>.012f)continue;
            int stroke=-1,grind=-1;
            for(int j=i-1;j>=0;j--)
            {
                var a=steps[j];
                if(a.Action==RecipeAction.Vortex)break;
                if(stroke<0 && (a.Action is RecipeAction.Pour or RecipeAction.VortexArc ||
                    a.Action is RecipeAction.Ingredient or RecipeAction.Stir && !a.StirToEnd &&
                    !a.QueueOnly && !a.IsTeleportation))stroke=j;
                if(stroke>=0 && j<stroke && a.Action==RecipeAction.Ingredient && !a.IsTeleportation)
                { grind=j; break; }
            }
            if(grind<0)continue;
            var original=steps[grind];
            for(int mask=0;mask<4;mask++)
            {
                var g=Math.Clamp(original.GrindFraction+((mask&1)==0?.0001f:-.0001f),0,1);
                if(g==original.GrindFraction)continue;
                var altered=steps.ToArray();
                altered[grind]=ChangeEntryGrind(original,g);
                altered[stroke]=Shift(steps[stroke],mask<2?.0005f:-.0005f);
                yield return new RecipePlan(plan.SnapshotSequence,plan.TargetId,altered,plan.Consumption,plan.PredictedTier);
            }
        }
    }

    private static RecipeStep ChangeEntryGrind(RecipeStep a,float grind) => new RecipeStep(
        a.IngredientId,a.Name,grind,a.Instruction,a.ExpectedPosition,a.Action,a.ExpectedAngle,a.TravelDistance,
        a.StirToEnd,a.MinimumGrind,a.IsTeleportation,a.Amount,a.TargetHeat,a.ExpectedRemainingPathLength,
        a.GrindInterval,a.PositionTolerance,a.AdaptiveStir,a.QueueOnly);

    private bool _movingEntry;
    private bool RecenterEntry(RecipePlan plan)
    {
        if (_movingEntry || !_request.SafeOnly || !plan.UsesVortex || _hasSwamp)return false;
        _movingEntry=true;
        try
        {
            var prefix=plan.Steps.Take(plan.Steps.Count-1).ToArray();
            for(int i=1;i<prefix.Length;i++)
            {
                var room=EntryRoom(_request,prefix,i);
                if(room>.012f)continue;
                for(int j=i-1;j>=0;j--)
                {
                    var a=prefix[j];
                    if(a.Action==RecipeAction.Vortex)break;
                    if(a.Action!=RecipeAction.Ingredient || a.QueueOnly || !a.StirToEnd ||
                        a.IsTeleportation || a.ExpectedRemainingPathLength is not <=.0001f)continue;
                    var m=Array.Find(_materials,v=>v.Id==a.IngredientId);
                    if(m==null || m.Path.HasCacheDifference)continue;
                    float at=m.Path.PrefixAt(a.GrindFraction).Length;
                    foreach(float delta in new[]{.012f,-.012f,.035f,-.035f,.004f,-.004f,.08f,-.08f})
                    {
                        Check();
                        var grind=m.Path.GrindAtArc(at+delta);
                        if(grind==a.GrindFraction)continue;
                        prefix[j]=ChangeEntryGrind(a,grind);
                        var replay=Replay(prefix);
                        prefix[j]=a;
                        if(_trace.Count!=prefix.Length || EntryRoom(_request,_trace,i)<room+.0005f)continue;
                        if(Finish(_trace.ToArray(),replay.Position,replay.Angle))return true;
                    }
                    break;
                }
            }
            return false;
        }
        finally { _movingEntry=false; }
    }

    // An even refresh-rate cycle would otherwise pair each frequency with
    // only one cooling order. Flip the phase on each complete pass.
    internal static PulseTiming MixedTiming(int seed,int ordinary,int cycle)
    {
        int pass=cycle>0 && seed>=ordinary ? (seed-ordinary)/cycle : 0;
        return (seed+pass)%2==0 ? PulseTiming.AfterCooling : PulseTiming.WithCooling;
    }

    // A finite stress screen, independent of the interval certificate. Use
    // fixed-distance pours even when replay could automatically re-aim one.
    internal static bool ToleratesDrift(SearchRequest request, RecipePlan plan, Func<bool> expired,
        BrewingSimulator? simulator = null, Action? checkpoint = null,
        Action<RecipeReplayResult>? rejected = null, ParallelOptions? parallel = null, Action<float>? minimum = null,
        Action<int>? cadenceFailure = null)
    {
        // Reserve health against contact-order drift.
        // This is a candidate filter; an in-progress brew is never stopped here.
        // Callers have already checked the exact route. Opting into risk
        // removes only the extra reserve and perturbation screen.
        if (!request.SafeOnly) return plan.MinimumHealth > 0;
        var reserve = HealthReserve(request.World.Physics);
        if (plan.MinimumHealth <= reserve)
        {
            rejected?.Invoke(new RecipeReplayResult(false,default,0,plan.MinimumHealth,0,"Reserve"));
            return false;
        }
        float low=plan.MinimumHealth;
        bool Safe(RecipeReplayResult result)
        {
            low=Math.Min(low,result.MinimumHealth);
            if (result.Success && result.Tier==plan.PredictedTier && result.MinimumHealth>reserve) return true;
            rejected?.Invoke(result);
            return false;
        }
        var steps = plan.Steps;
        // A compound recipe can collect its primary effect first. The
        // terminal margin then belongs to a different target and grade.
        var lastGoal = request.Compound != null && steps.Count > 0
            ? request.Compound.Find(steps[^1].IngredientId) : null;
        var finalTarget = lastGoal?.Target ?? request.Target;
        var finalTier = lastGoal?.Tier ?? plan.PredictedTier;
        bool swamp=false;
        if (request.World.Physics.UseTriggerUpdates && request.World.Physics.FixedDeltaTime>0 &&
            steps.Any(s=>s.Action==RecipeAction.Ingredient && !s.IsTeleportation || s.Action==RecipeAction.Stir))
        {
            simulator ??= new BrewingSimulator(request.World.Map,request.World.Physics,
                allowVortex:request.AllowVortex,useAtlas:false);
            (RecipeReplayResult Result, bool Swamp) Frame(int index)
            {
                var (hz, phase, spoon) = Cadences[index];
                var probe = spoon ? simulator.WithSpoonFrames(hz, phase) : simulator.WithRenderCadence(hz, phase);
                var result = RecipeReplay.Run(request, plan, simulator: probe, checkpoint: checkpoint,
                    pulseDelta: (_, _) => 1f / hz, correctFinalPour: false);
                return (result, probe.SwampFrames > 0);
            }
            var workers = checkpoint == null && steps.Count > 4 ? parallel : null;
            bool AcceptFrame(RecipeReplayResult r)
            {
                // Only this group uses the same, unperturbed controls at
                // every cadence. Random grind/corner failures do not qualify.
                if (r.FailedStrokePrefix>0) cadenceFailure?.Invoke(r.FailedStrokePrefix);
                return Safe(r);
            }
            if (!CheckCadences(workers, expired, Frame, AcceptFrame, ref swamp)) return false;
        }
        // Long compound plans can require hundreds of independent full
        // replays. Keep private simulators, produce inputs in original RNG
        // order and fold results on the caller in that same order.
        int lanes=checkpoint==null && simulator!=null && request.Compound is { Goals.Count: >=4 } &&
            steps.Count>10 && finalTier==1 ? Math.Clamp(parallel?.MaxDegreeOfParallelism??1,1,24) : 1;
        var probes=new BrewingSimulator?[lanes];
        probes[0]=simulator;
        var results=new RecipeReplayResult[lanes];
        bool CheckGroup(int count,Func<int,BrewingSimulator?,RecipeReplayResult> run)
        {
            for (int start=0;start<count;start+=lanes)
            {
                if (expired()) return false;
                if (lanes==1)
                {
                    results[0]=run(start,simulator);
                    if (!Safe(results[0])) return false;
                    continue;
                }
                int n=Math.Min(lanes,count-start);
                int offset=start;
                Parallel.For(0,n,parallel!,i=>
                {
                    var probe=probes[i]??=simulator!.CopyForReplay();
                    results[i]=run(offset+i,probe);
                });
                if (expired()) return false;
                for (int i=0;i<n;i++) if (!Safe(results[i])) return false;
            }
            return true;
        }
        // A small position shift can remove a single clear frame between
        // two bone patches. Probe a wider contact band on a separate
        // simulator, especially at low FPS with several ticks per frame.
        var physics=request.World.Physics;
        if (simulator!=null && physics.UseTriggerUpdates && physics.InstantRegeneration &&
            low<.14f && steps.Count>4)
        {
            float margin=Math.Min(.005f,.001f+.00016f*plan.IngredientCount);
            if (!CheckGroup(20,(i,worker)=>
            {
                int hz=(i/5) switch { 0=>30,1=>60,2=>144,_=>240 };
                int phase=i%5;
                var probe=worker!.WithBoneMargin(hz,(phase+.25f)/5,margin);
                return RecipeReplay.Run(request,plan,simulator:probe,checkpoint:checkpoint,
                    pulseDelta:(_,_)=>1f/hz,pulseTiming:phase%2==0 ? PulseTiming.AfterCooling : PulseTiming.WithCooling,
                    correctFinalPour:false);
            })) return false;
        }
        var g = new float[steps.Count];
        for (var trial = 0; trial < 6; trial++)
        {
            for (var i = 0; i < steps.Count; i++)
            {
                int mask = trial < 2 ? 0 : trial < 4 ? i : i >> 1;
                g[i] = Math.Clamp(steps[i].GrindFraction + (((mask ^ trial) & 1) == 0 ? .0001f : -.0001f), 0, 1);
            }
            if (expired()) return false;
            var result = RecipeReplay.Run(request, plan, g, simulator:simulator, checkpoint:checkpoint, correctFinalPour:false);
            if (!Safe(result)) return false;
        }
        var bends = steps.Any(s => s.Action is RecipeAction.VortexArc or RecipeAction.Vortex);
        if (bends)
        {
            var corners=new List<RecipePlan>(lanes);
            bool CheckCorners() => CheckGroup(corners.Count,(i,worker)=>
                RecipeReplay.Run(request,corners[i],simulator:worker,checkpoint:checkpoint,correctFinalPour:false));
            foreach (var corner in EntryCorners(request,plan))
            {
                corners.Add(corner);
                if (corners.Count<lanes) continue;
                if (!CheckCorners()) return false;
                corners.Clear();
            }
            if (!CheckCorners()) return false;
            int[] rates={30,60,90,120,144,165,240};
            if (!CheckGroup(rates.Length*2,(i,worker)=>
            {
                int fps=rates[i/2];
                var timing=i%2==0 ? PulseTiming.WithCooling : PulseTiming.AfterCooling;
                return RecipeReplay.Run(request,plan,simulator:worker,checkpoint:checkpoint,
                    pulseDelta:(_,_)=>1f/fps,pulseTiming:timing,correctFinalPour:false);
            })) return false;
        }
        // A high refresh rate can change the very last cooling tick
        // while an arc is still moving. Require a small positional margin
        // at the actual final angle, including turns made before the stop.
        bool hot=bends && steps.Any(s=>s.Action==RecipeAction.VortexArc);
        if (hot && finalTier==3 && steps[^1].ExpectedPosition is {} at)
        {
            var angle=steps[^1].ExpectedAngle;
            if (request.World.Tiers.RawPower(at.DistanceTo(finalTarget.Position)+.004f,
                TierRules.DeltaAngle(angle,finalTarget.Rotation))<1)
            {
                rejected?.Invoke(new RecipeReplayResult(false,at,angle,plan.MinimumHealth,0,"Collect"));
                return false;
            }
        }
        bool Sensitive(RecipeStep s) => s.Action is RecipeAction.Pour or RecipeAction.VortexArc ||
            s.Action is RecipeAction.Stir or RecipeAction.Ingredient && !s.StirToEnd && !s.QueueOnly;
        // A nominally safe instant-regeneration route can still spend an
        // extra fraction of a stir in bones when the grind, stir and spoon
        // phase move together. Probe those controls jointly near the reserve.
        bool narrow=physics.UseTriggerUpdates && physics.InstantRegeneration &&
            request.Compound!=null && low<reserve*2;
        bool fragileHealth=physics.UseTriggerUpdates && !physics.InstantRegeneration && low<.20f;
        if (swamp || fragileHealth || narrow || steps.Any(Sensitive))
        {
            var altered = steps.ToArray();
            // Every queued grind can shorten the available stroke while
            // every partial stir consumes more of it. A random joint draw
            // rarely reaches this corner, even after hundreds of replays.
            if (steps.Any(s=>s.Action is RecipeAction.Ingredient or RecipeAction.Stir &&
                !s.QueueOnly && !s.StirToEnd && !s.IsTeleportation))
            {
                ShortQueueCorner(steps,altered,g);
                if (expired()) return false;
                var shortQueue=new RecipePlan(plan.SnapshotSequence,plan.TargetId,altered,plan.Consumption,plan.PredictedTier);
                if (!Safe(RecipeReplay.Run(request,shortQueue,g,simulator:simulator,
                    checkpoint:checkpoint,correctFinalPour:false))) return false;
            }
            var rand = new Random(152401);
            int ordinary=bends || plan.SaltGrains>0 ? 32 : 8;
            // Changing the input phase can move the exact point where a
            // swamp starts deleting path. Perturb it jointly with the grind
            // and travel controls. The audit uses a separate random stream.
            int frames=swamp ? 192 : fragileHealth || narrow ? 96 : hot && physics.UseTriggerUpdates ? 24 : 0;
            int cycle=swamp || fragileHealth ? 0 : narrow ? 8 : hot ? 6 : 0;
            // The sinusoidal probe has little accumulated timing drift.
            // Also check independent per-frame jitter on multi-effect arcs.
            bool jitter=hot && request.Compound!=null && frames>0;
            if (jitter && frames<48) frames=48;
            if (frames!=0) simulator??=new BrewingSimulator(request.World.Map,request.World.Physics,
                allowVortex:request.AllowVortex,useAtlas:false);
            var samples=new (RecipePlan plan,float[] grinds,int hz)[lanes];
            for (int offset=0;offset<ordinary+frames;offset+=lanes)
            {
                int count=Math.Min(lanes,ordinary+frames-offset);
                for (int j=0;j<count;j++)
                {
                    int k=offset+j;
                    if (expired()) return false;
                    var grinds=samples[j].grinds??new float[steps.Count];
                    for (int i=0;i<steps.Count;i++)
                    {
                        var s=steps[i];
                        grinds[i]=Math.Clamp(s.GrindFraction+(float)(rand.NextDouble()*2-1)*.0001f,0,1);
                        if (Sensitive(s))
                            altered[i]=Shift(s,(k<2 ? 2*k-1 : (float)(rand.NextDouble()*2-1))*.0005f);
                    }
                    int hz=(k%3) switch {0=>30,1=>144,_=>240};
                    if (k>=ordinary)
                    {
                        hz=(k%9) switch { 0=>30,1=>60,2=>90,3=>120,4=>144,5=>165,6=>240,7=>360,_=>rand.Next(30,361) };
                        if (narrow && !swamp)
                            hz=(k%8) switch { 0=>30,1=>90,2=>165,3=>210,4=>240,5=>260,6=>300,_=>360 };
                        else if (hot && !swamp && !fragileHealth)
                            hz=(k%6) switch { 0=>30,1=>144,2=>210,3=>260,4=>300,_=>360 };
                    }
                    var variant=new RecipePlan(plan.SnapshotSequence,plan.TargetId,altered,plan.Consumption,plan.PredictedTier);
                    samples[j]=(variant,grinds,hz);
                }
                if (!CheckGroup(count,(j,worker)=>
                {
                    var (sample,grinds,hz)=samples[j];
                    int seed=offset+j;
                    var probe=seed<ordinary ? worker : worker!.WithSpoonFrames(hz,(seed*.618034f)%1);
                    var clock=jitter && seed>=ordinary+frames/2 ? new Random(152401+seed) : null;
                    return RecipeReplay.Run(request,sample,grinds,simulator:probe,checkpoint:checkpoint,
                        pulseTiming:MixedTiming(seed,ordinary,cycle),correctFinalPour:false,
                        pulseDelta:!bends ? null : (step,frame) =>
                            (1+.16f*(clock==null ? MathF.Sin(step*3.31f+frame*1.61f+seed) : (float)(2*clock.NextDouble()-1)))/hz);
                })) return false;
                // The sole tier-III worker must still check final alignment.
                if (finalTier==3 && offset>=ordinary)
                {
                    var result=results[0];
                    var allowance=swamp ? .006f : .002f;
                    if (request.World.Tiers.RawPower(result.Position.DistanceTo(finalTarget.Position)+allowance,
                        TierRules.DeltaAngle(result.Angle,finalTarget.Rotation))<1)
                    {
                        rejected?.Invoke(new RecipeReplayResult(false,result.Position,result.Angle,result.MinimumHealth,0,"Collect"));
                        return false;
                    }
                }
            }
            if (bends || plan.SaltGrains > 0)
            {
                var controls=Enumerable.Range(0,steps.Count).Where(i=>Sensitive(steps[i])).ToArray();
                if (!CheckGroup(controls.Length*2,(j,worker)=>
                {
                    var changed=steps.ToArray();
                    int i=controls[j/2];
                    changed[i]=Shift(steps[i],j%2==0 ? -.0005f : .0005f);
                    var input=new RecipePlan(plan.SnapshotSequence,plan.TargetId,changed,plan.Consumption,plan.PredictedTier);
                    return RecipeReplay.Run(request,input,simulator:worker,checkpoint:checkpoint,correctFinalPour:false);
                })) return false;
            }
        }
        // Opposite local errors can cancel in the all-positive test. Near
        // a grade boundary, measure the response of each input in isolation,
        // then align the errors along several axes and replay those corners.
        var end = steps[^1];
        var longTail=steps.Count>14 && (steps.Count(s=>s.Action==RecipeAction.Salt)>=4 ||
            steps.Any(s=>s.Action==RecipeAction.Vortex && s.ExpectedRemainingPathLength is >.0001f));
        if (end.ExpectedPosition is { } center && finalTier==3 &&
            (longTail || request.World.Tiers.RawPower(center.DistanceTo(finalTarget.Position)+.016f,
                TierRules.DeltaAngle(end.ExpectedAngle,finalTarget.Rotation))<1))
        {
            var changes=new Point2[steps.Count];
            var distances=new Point2[steps.Count];
            var altered=steps.ToArray();
            var variant=new RecipePlan(plan.SnapshotSequence,plan.TargetId,altered,plan.Consumption,plan.PredictedTier);
            for (int i=0;i<steps.Count;i++) g[i]=steps[i].GrindFraction;
            RecipeReplayResult Run(bool modify) => RecipeReplay.Run(request,modify ?
                    new RecipePlan(plan.SnapshotSequence,plan.TargetId,altered,plan.Consumption,plan.PredictedTier) : variant,
                    g,simulator:simulator,checkpoint:checkpoint,correctFinalPour:false);
            var nominal=Run(false);
            if (!Safe(nominal)) return false;
            int start=request.Compound==null ? DriftStart(plan) : 0;
            for (int i=start;i<steps.Count;i++)
            {
                if (expired()) return false;
                var step=steps[i];
                if (step.Action==RecipeAction.Ingredient)
                {
                    var sign=step.GrindFraction>=.5f ? -1 : 1;
                    g[i]=step.GrindFraction+sign*.0001f;
                    var shifted=Run(false);
                    g[i]=step.GrindFraction;
                    if (!Safe(shifted)) return false;
                    changes[i]=(shifted.Position-nominal.Position)*sign;
                }
                if (Sensitive(step))
                {
                    altered[i]=Shift(step,.0005f);
                    var shifted=Run(true);
                    altered[i]=step;
                    if (!Safe(shifted)) return false;
                    distances[i]=shifted.Position-nominal.Position;
                }
            }
            for (int k=0;k<8;k++)
            {
                if (expired()) return false;
                var d=new Point2(1,0).Rotate(k*45);
                for (int i=start;i<steps.Count;i++)
                {
                    if (steps[i].Action==RecipeAction.Ingredient)
                        g[i]=Math.Clamp(steps[i].GrindFraction+Math.Sign(Point2.Dot(d,changes[i]))*.0001f,0,1);
                    if (Sensitive(steps[i]))
                        altered[i]=Shift(steps[i],Math.Sign(Point2.Dot(d,distances[i]))*.0005f);
                }
                if (!Safe(Run(true))) return false;
            }
        }
        minimum?.Invoke(low);
        return true;
    }
}
