using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public readonly struct RecipeReplayResult
{
    public RecipeReplayResult(bool success, Point2 position, float angle, float minimumHealth, int tier, string failure = "")
    { Failure = failure; Success = success; Position = position; Angle = angle; MinimumHealth = minimumHealth; Tier = tier; }
    // Positive only for a simulated cold stroke that failed during replay.
    internal int FailedStrokePrefix { get; }
    // The action where a stress probe failed can guide scheduling. Only
    // FailedStrokePrefix on the fixed cadence screen is a hard exclusion.
    internal int FailedAt { get; }
    internal RecipeReplayResult(Point2 position,float angle,float minimum,string failure,int prefix,bool cold=true)
        : this(false,position,angle,minimum,0,failure)
    {
        FailedAt=prefix;
        FailedStrokePrefix=cold ? prefix : 0;
    }
    public string Failure { get; }
    public bool Success { get; }
    public Point2 Position { get; }
    public float Angle { get; }
    public float MinimumHealth { get; }
    public int Tier { get; }
}

// Full forward execution with caller-chosen grinding. It is also used by joint boundary
// checks, so inventory, real leftover paths and special actions cannot disappear in a proof.
public static partial class RecipeReplay
{
    // A measured stroke or pour can differ by a few ulps. Feeding that
    // distance back into a long queued path can miss the next vortex.
    public static RecipeStep[] BindCommands(IReadOnlyList<RecipeStep> steps, IReadOnlyList<RecipeStep> trace)
    {
        if (trace.Count != steps.Count) throw new ArgumentException("Incomplete replay trace");
        var commands = new RecipeStep[steps.Count];
        for (int i = 0; i < steps.Count; ++i)
        {
            var s = steps[i];
            var live = trace[i];
            var marker = s.AdaptiveStir || s.Action == RecipeAction.VortexArc ? s.ExpectedPosition : live.ExpectedPosition;
            commands[i] = new RecipeStep(s.IngredientId, s.Name, s.GrindFraction, s.Instruction, marker, s.Action,
                live.ExpectedAngle, s.TravelDistance, s.StirToEnd, s.MinimumGrind, s.IsTeleportation, s.Amount,
                s.TargetHeat, live.ExpectedRemainingPathLength, positionTolerance:s.PositionTolerance,
                adaptiveStir:s.AdaptiveStir, queueOnly:s.QueueOnly).WithArcLanding(live.ExpectedPosition);
        }
        return commands;
    }

    // Saved recipes may have been recorded with the safety filter off.
    // Run the same screen as a search, against today's map before spending.
    public static bool SafeToReplay(SearchRequest request, RecipePlan plan, Action checkpoint)
    {
        var replay = Run(request, plan, checkpoint: checkpoint, correctFinalPour: false);
        return replay.Success && replay.Tier == plan.PredictedTier && replay.MinimumHealth > 0 &&
            (!request.SafeOnly || replay.MinimumHealth > ReachabilitySearch.HealthReserve(request.World.Physics) &&
                ReachabilitySearch.ToleratesDrift(request, plan, () => false, checkpoint: checkpoint));
    }

    public static RecipeReplayResult Run(SearchRequest request, RecipePlan plan, IReadOnlyList<float>? grinds = null,
        IReadOnlyDictionary<string, IngredientPathProfile>? capturedProfiles = null, BrewingSimulator? simulator = null,
        IList<RecipeStep>? trace = null, Action? checkpoint = null, Point2? nominalStart = null,
        Action<int, Point2, float, float, float>? observe = null,
        Func<int, int, float>? pulseDelta = null, PulseTiming pulseTiming = PulseTiming.WithCooling,
        Action<float, PendingSegment[]>? onCollect = null, bool correctFinalPour = true,bool followArcMarkers=true,
        Func<int,BrewingSimulator>? stepSimulator=null,Action<int,float>? onDamage=null)
        => RunObserved(request,plan,grinds,capturedProfiles,simulator,trace,checkpoint,nominalStart,observe,
            pulseDelta,pulseTiming,onCollect,correctFinalPour,followArcMarkers,stepSimulator,onDamage);

    internal static RecipeReplayResult RunObserved(SearchRequest request, RecipePlan plan, IReadOnlyList<float>? grinds = null,
        IReadOnlyDictionary<string, IngredientPathProfile>? capturedProfiles = null, BrewingSimulator? simulator = null,
        IList<RecipeStep>? trace = null, Action? checkpoint = null, Point2? nominalStart = null,
        Action<int, Point2, float, float, float>? observe = null,
        Func<int, int, float>? pulseDelta = null, PulseTiming pulseTiming = PulseTiming.WithCooling,
        Action<float, PendingSegment[]>? onCollect = null, bool correctFinalPour = true,bool followArcMarkers=true,
        Func<int,BrewingSimulator>? stepSimulator=null,Action<int,float>? onDamage=null,
        Action<int,Point2,float,float,Polyline>? observeTail=null,
        Action<int,Point2,float,Polyline>? observeStroke=null, ReplayCache? cache=null,int unchanged=-1)
    {
        var motions=unchanged>0 && cache?.Checkpoint==checkpoint && pulseDelta==null && stepSimulator==null &&
            observeStroke==null && observeTail==null && observe==null && onCollect==null && onDamage==null && trace==null
            ? cache : null;
        var profiles = capturedProfiles ?? MakeProfiles(request);
        request = CustomerBonuses.Apply(request);
        var brew = request.Snapshot.Brew!; var position = brew.Position; var angle = brew.Angle; var health = brew.Health; var minimum = health;
        var pending = new List<PendingSegment>(request.PendingSegments); var stock = new Dictionary<string, int>(StringComparer.Ordinal);
        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var i in request.Snapshot.Inventory) stock[i.Id] = i.Count;
        foreach (var i in brew.UsedComponents) if (i.IsIngredient) used[i.Id] = i.Count;
        var constraints = new OrderConstraints(request.Snapshot.Order, request.RespectOrder);
        simulator ??= new BrewingSimulator(request.World.Map, request.World.Physics, allowVortex: request.AllowVortex,useAtlas:false);
        var nominalPosition = nominalStart ?? position;
        int through=0;
        RecipeReplayResult Fail(string reason = "Action") =>
            new RecipeReplayResult(position,angle,minimum,reason,through,cold:false);
        if (constraints.UnsupportedReason != null || !constraints.TierSatisfiesMandatory(plan.PredictedTier) ||
            constraints.InitialViolation(request.Snapshot, request.Target, request.RespectOrder) != null) return Fail("Order");
        var compound = request.Compound;
        if ((compound != null || constraints.RequiresExtra) && !constraints.Accepts(request, plan.Steps, plan.PredictedTier)) return Fail("Goals");
        var target = request.Target;
        var radius = request.ContactRadius;
        var nextCollect = -1;
        // The final throw must contribute actual stirring distance. Its
        // vertex count identifies the suffix even after rotations and
        // partial stirs change the length of the path ahead of it.
        int unstartedSkirtPoints = 0;
        List<Polyline>? queued = null;
        Point2 queueEnd=default;
        float queueArc=0;
        for (var index = 0; index < plan.Steps.Count; index++)
        {
            through=index+1;
            checkpoint?.Invoke();
            if (stepSimulator!=null) simulator=stepSimulator(index);
            if (compound != null && index > nextCollect)
            {
                nextCollect = index;
                while (nextCollect < plan.Steps.Count && plan.Steps[nextCollect].Action != RecipeAction.Collect) nextCollect++;
                if (nextCollect >= plan.Steps.Count) return Fail("Missing collect");
                var goal = compound.Find(plan.Steps[nextCollect].IngredientId);
                if (goal == null) return Fail("Unknown effect");
                target = goal.Target;
                radius = goal.Radius;
            }
            var s = plan.Steps[index];
            var travel = s.TravelDistance;
            var from = position;
            if (s.Action == RecipeAction.Ingredient)
            {
                if (!stock.TryGetValue(s.IngredientId, out var count) || count <= 0 || !constraints.MayAdd(used, s.IngredientId) ||
                    !profiles.TryGetValue(s.IngredientId, out var profile) || profile.Definition.IsTeleportation != s.IsTeleportation) return Fail();
                stock[s.IngredientId] = count - 1; used.TryGetValue(s.IngredientId, out count); used[s.IngredientId] = count + 1;
                var grind = grinds == null ? s.GrindFraction : grinds[index];
                var path = cache?.Grind(index,profile,grind) ?? profile.AtGrind(grind);
                if (request.ExactSkirts > 0) unstartedSkirtPoints = path.Points.Count;
                if (s.QueueOnly)
                {
                    // Defer geometry until the last contiguous ordinary throw.
                    // Check stock, grind and constraints on every original step.
                    // A search indexing individual purchase boundaries needs
                    // the actual curve after each throw, including the first.
                    if (observeTail==null && !s.IsTeleportation && pending.Count==0 &&
                        index+1<plan.Steps.Count && plan.Steps[index+1] is
                            { Action:RecipeAction.Ingredient, QueueOnly:true, IsTeleportation:false })
                    {
                        (queued??=new List<Polyline>()).Add(path);
                        if (trace!=null || observe!=null)
                        {
                            if (queued.Count==1) { queueEnd=path.End; queueArc=path.Length; }
                            else path.MeasureAppend(ref queueEnd,ref queueArc);
                        }
                    }
                    else if (queued is { Count: > 0 })
                    {
                        queued.Add(path);
                        pending.Add(new PendingSegment(cache?.Join(index,queued) ?? Polyline.JoinQueued(queued), false));
                        queued.Clear();
                        queueArc=0;
                    }
                    else if (!s.IsTeleportation && pending.Count > 0 && !pending[pending.Count - 1].IsTeleportation)
                        pending[pending.Count - 1] = new PendingSegment(pending[pending.Count - 1].Path.Append(path), false);
                    else pending.Add(new PendingSegment(path, s.IsTeleportation));
                }
                else if (s.IsTeleportation)
                {
                    if (pending.Count > 0) return Fail();
                    var flight = simulator.Teleport(position, path, angle, health);
                    if (onDamage!=null && flight.Minimum<health) onDamage(index,flight.Minimum);
                    if (!flight.Success) return Fail(flight.Reason); minimum = Math.Min(minimum, flight.Minimum); health = flight.Health; position += path.End;
                    if (!simulator.InitialPositionAllowed(position)) return Fail();
                }
                else
                {
                    if (pending.Count > 0)
                    {
                        if (pending.Count != 1 || pending[0].IsTeleportation) return Fail("Queue");
                        pending[0] = new PendingSegment(pending[0].Path.Append(path), false);
                    }
                    else pending.Add(new PendingSegment(path, false));
                }
            }
            if (s.Action == RecipeAction.Stir || s.Action == RecipeAction.Teleport || s.Action == RecipeAction.Ingredient && !s.IsTeleportation && !s.QueueOnly)
            {
                if (pending.Count == 0) return Fail();
                var segment = pending[0]; pending.RemoveAt(0);
                if (segment.IsTeleportation)
                {
                    var moved = simulator.Teleport(position, segment.Path, angle, health);
                    if (onDamage!=null && moved.Minimum<health) onDamage(index,moved.Minimum);
                    if (!moved.Success) return Fail(moved.Reason); health = moved.Health; minimum = Math.Min(minimum, moved.Minimum); position += segment.Path.End;
                    if (!simulator.InitialPositionAllowed(position)) return Fail();
                }
                else
                {
                    var distance = s.StirToEnd ? segment.Path.Length : s.TravelDistance;
                    if (s.AdaptiveStir)
                    {
                        var direction = segment.Path.End / Math.Max(0.00001f, segment.Path.End.Length);
                        distance = Math.Max(0, Point2.Dot(s.ExpectedPosition!.Value - position, direction));
                    }
                    if (distance > segment.Path.Length + 0.0001f) return Fail();
                    var prefix = s.StirToEnd ? new Polyline.StrokeView(segment.Path) :
                        new Polyline.StrokeView(segment.Path, distance);
                    travel = prefix.Length;
                    if (unstartedSkirtPoints > 0 && pending.Count == 0 &&
                        travel > segment.Path.ArcAt(Math.Max(0, segment.Path.Points.Count - unstartedSkirtPoints)) + .0001f)
                        unstartedSkirtPoints = 0;
                    observeStroke?.Invoke(index,position,angle,s.StirToEnd ? segment.Path : segment.Path.Prefix(distance));
                    var moved = motions==null ? Stir(request.World.Physics, simulator, position, prefix, angle, health, checkpoint) :
                        motions.Stroke(index,unchanged,simulator,request.World.Physics,position,angle,health,segment.Path,
                            prefix,s.StirToEnd ? float.PositiveInfinity : distance,checkpoint);
                    if (onDamage!=null && moved.Minimum<health) onDamage(index,moved.Minimum);
                    minimum = Math.Min(minimum, moved.Minimum);
                    position = moved.EndPosition;
                    health = moved.Health;
                    if (!moved.Success) return new RecipeReplayResult(position,angle,minimum,moved.Reason,index+1);
                    var tail = s.StirToEnd ? Polyline.Empty :
                        cache?.Tail(index,segment.Path,distance) ?? segment.Path.TailRelative(distance);
                    if (tail.Length > 0.0001f) pending.Insert(0, new PendingSegment(tail, false));
                }
            }
            else if (s.Action == RecipeAction.Pour)
            {
                var basePosition = request.World.BasePosition; var nominalEnd = s.ExpectedPosition!.Value;
                var total = nominalPosition.DistanceTo(basePosition); var actualTotal = position.DistanceTo(basePosition);
                var fraction = total > 1e-6f ? nominalPosition.DistanceTo(nominalEnd) / total : 1;
                // A recorded non-terminal pour is a commanded distance. When a swamp
                // shifted its start, replay that input instead of scaling it by the old radius.
                if (s.TravelDistance > 0 && actualTotal > 0 && nominalEnd.DistanceTo(basePosition) > 1e-6f)
                    fraction = Math.Min(1, s.TravelDistance / actualTotal);
                var end = position + (basePosition - position) * fraction;
                var last = index + 1 == (compound == null ? plan.Steps.Count - 1 : nextCollect) && plan.Steps[index + 1].Action == RecipeAction.Collect;
                if (correctFinalPour && last && total > 1e-6f && actualTotal > 1e-6f && Math.Abs(TierRules.DeltaAngle(angle, request.World.BaseAngle)) < 0.00001f)
                {
                    var delta = basePosition - nominalPosition;
                    var f = Math.Max(0, Math.Min(1, Point2.Dot(target.Position - nominalPosition, delta) / Point2.Dot(delta, delta)));
                    var nearest = nominalPosition + delta * f;
                    if (nearest.DistanceTo(nominalEnd) < 0.025f)
                    {
                        var actualDelta = basePosition - position;
                        f = Math.Max(0, Math.Min(1, Point2.Dot(target.Position - position, actualDelta) / Point2.Dot(actualDelta, actualDelta)));
                        end = position + actualDelta * f + (nominalEnd - nearest);
                    }
                }
                var speed = request.World.PourDegreesPerUnit;
                // Pouring may continue rotating at the origin after the translation is finished.
                var extra = end.DistanceTo(basePosition) < 1e-6f && speed > 0
                    ? Math.Max(0, Math.Abs(TierRules.DeltaAngle(angle, s.ExpectedAngle)) / speed - actualTotal) : 0;
                var rotation = BrewingSimulator.PourRotation(position, end, basePosition, angle, request.World.BaseAngle, speed, extra);
                var moved = simulator.Pour(position, end, basePosition, angle, request.World.BaseAngle, speed, health, out var finalAngle, extra);
                if (onDamage!=null && moved.Minimum<health) onDamage(index,moved.Minimum);
                if (!moved.Success) return Fail(moved.Reason); health = moved.Health; minimum = Math.Min(minimum, moved.Minimum); position = end; angle = finalAngle;
                if (request.RotatePathOnPour) RotatePending(rotation);
            }
            else if (s.Action == RecipeAction.Salt)
            {
                var salts = request.World.Salts;
                if (constraints.ForbidsSalts || s.Amount <= 0 ||
                    !stock.TryGetValue(s.IngredientId, out var count) || count < s.Amount) return Fail();
                stock[s.IngredientId] = count - s.Amount;
                var extra=request.World.ExtraSalts;
                if (extra!=null && s.IngredientId==extra.LifeId)
                {
                    health=extra.Refill(health,s.Amount);
                    Record();
                    nominalPosition=s.ExpectedPosition ?? position;
                    continue;
                }
                if (extra!=null && s.IngredientId==extra.VoidId)
                {
                    // The experiment only erases the entire final ordinary
                    // hint. Keep crystal and partial-erasure semantics separate.
                    if (pending.Count!=1 || pending[0].IsTeleportation ||
                        s.Amount*extra.Erasure<pending[0].Path.Length-.00001f) return Fail("Void remainder");
                    pending.Clear();
                    Record();
                    nominalPosition=s.ExpectedPosition ?? position;
                    continue;
                }
                if (!request.AllowRotationSalts || s.IngredientId!=salts.SunId && s.IngredientId!=salts.MoonId)
                    return Fail();
                var delta = s.Amount * (s.IngredientId == request.World.Salts.SunId ? request.World.Salts.SunDeltaDegrees : request.World.Salts.MoonDeltaDegrees);
                var moved = simulator.RotateInPlace(position, angle, delta, health);
                if (onDamage!=null && moved.Minimum<health) onDamage(index,moved.Minimum);
                if (!moved.Success) return Fail(moved.Reason); health = moved.Health; minimum = Math.Min(minimum, moved.Minimum); angle += delta;
                RotatePending(delta);
            }
            else if (s.Action == RecipeAction.Vortex)
            {
                var vortex = simulator.TouchingVortex(position, angle, extraClearance: 0);
                if (!request.AllowVortex || vortex == null || "vortex:" + vortex.Id != s.IngredientId) return Fail();
                var moved = motions==null ? simulator.SimulateVortex(vortex, position, angle, health, s.TargetHeat, out _,
                    pulseDelta==null ? null : frame=>pulseDelta(index,frame),checkpoint) :
                    motions.Vortex(index,unchanged,simulator,position,angle,health,vortex,s.TargetHeat,checkpoint);
                if (onDamage!=null && moved.Minimum<health) onDamage(index,moved.Minimum);
                if (!moved.Success) return Fail(moved.Reason); health = moved.Health; minimum = Math.Min(minimum, moved.Minimum); position = vortex.ExitCenter;
            }
            else if (s.Action == RecipeAction.VortexArc)
            {
                var v = simulator.TouchingVortex(position, angle, 0);
                if (!request.AllowVortex || v == null || "vortex:" + v.Id != s.IngredientId) return Fail("Arc entry");
                var moved = simulator.FollowArc(v, position, angle, health, s.TravelDistance,
                    pulseDelta == null ? null : frame => pulseDelta(index,frame), checkpoint,
                    coolBeforeMotion: pulseTiming == PulseTiming.WithCooling,
                    marker:followArcMarkers ? s.ExpectedPosition : null);
                if (onDamage!=null && moved.Minimum<health) onDamage(index,moved.Minimum);
                if (!moved.Success) return Fail(moved.Reason);
                position = moved.EndPosition; health = moved.Health; minimum = Math.Min(minimum,moved.Minimum);
            }
            else if (s.Action == RecipeAction.VortexPulse)
            {
                if(!request.AllowVortex)return Fail();
                var pulse=simulator.SimulateHeatPulse(position,angle,health,s.TargetHeat,
                    renderDelta: pulseDelta == null ? null : frame => pulseDelta(index, frame), timing:pulseTiming);
                if (onDamage!=null && pulse.Travel.Minimum<health) onDamage(index,pulse.Travel.Minimum);
                if(!pulse.Travel.Success)return Fail(pulse.Travel.Reason);
                position=pulse.Position;health=pulse.Travel.Health;minimum=Math.Min(minimum,pulse.Travel.Minimum);
            }
            else if (s.Action == RecipeAction.Collect)
            {
                var contact = (position + request.World.Physics.Offset.Rotate(angle)).DistanceTo(target.Position);
                var tier = request.World.Tiers.Tier(position.DistanceTo(target.Position), Math.Abs(TierRules.DeltaAngle(angle, target.Rotation)),
                    contact <= radius ? float.PositiveInfinity : -1);
                Record();
                if (tier != (compound == null ? plan.PredictedTier : s.Amount) ||
                    !simulator.Move(position, position, angle, health).Success || simulator.TouchingVortex(position, angle) != null)
                    return Fail("Collect");
                if (index == plan.Steps.Count - 1 && (unstartedSkirtPoints > 0 || !request.AcceptsSkirts(plan.Steps)))
                    return Fail("PhantomSkirt quota");
                onCollect?.Invoke(health, pending.ToArray());
                if (index == plan.Steps.Count - 1)
                    return new RecipeReplayResult(constraints.TerminalMaterialsSatisfied(used), position, angle, minimum, plan.PredictedTier);
                if (compound == null) return Fail("Unexpected collect");
                nominalPosition = s.ExpectedPosition ?? position;
                continue;
            }
            if (s.Action == RecipeAction.Pour) travel = from.DistanceTo(position);
            Record();
            // An unbound search prefix has no saved stop to scale from. Its
            // actual endpoint anchors the following radial pull.
            nominalPosition = s.ExpectedPosition ?? position;
            void RotatePending(float degrees)
            {
                for (var i=0;i<pending.Count;i++)
                {
                    var part=pending[i];
                    var path=cache?.Rotate(index,part.Path,degrees) ?? part.Path.Rotate(degrees);
                    pending[i]=new PendingSegment(path,part.IsTeleportation);
                }
            }
            void Record()
            {
                if (trace == null && observe == null && observeTail==null) return;
                var remaining = queueArc; foreach (var part in pending) remaining += part.Path.Length;
                observe?.Invoke(index, position, angle, health, remaining);
                if (observeTail!=null && queued is not {Count:>0} && pending.Count==1 && !pending[0].IsTeleportation)
                    observeTail(index,position,angle,health,pending[0].Path);
                trace?.Add(new RecipeStep(s.IngredientId, s.Name, grinds == null ? s.GrindFraction : grinds[index],
                    s.Instruction, position, s.Action, angle, travel, s.StirToEnd, s.MinimumGrind,
                    s.IsTeleportation, s.Amount, s.TargetHeat, remaining, s.GrindInterval, s.PositionTolerance, s.AdaptiveStir, s.QueueOnly));
            }
        }
        return Fail();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WorldSnapshot,Dictionary<string,IngredientPathProfile>> ProfileMaps=new();
    // Both incremental expansion and the final replay use exactly the same stroke.
    internal static StirResult Stir(PhysicsSettings physics, BrewingSimulator simulator, Point2 start,
        Polyline path, float angle, float health, Action? checkpoint)
        => Stir(physics, simulator, start, new Polyline.StrokeView(path), angle, health, checkpoint);

    internal static StirResult Stir(PhysicsSettings physics, BrewingSimulator simulator, Point2 start,
        in Polyline.StrokeView path, float angle, float health, Action? checkpoint)
    {
        if (simulator.IsContactFree(start, path.Bounds, angle))
        {
            var free = simulator.MoveContactFree(path.Length, health);
            return new StirResult(free.Success, start + path.End, free.Health, free.Minimum, free.Reason);
        }
        if (physics.ColdStirArc > 0 || physics.SwampPathDeletion > 0)
            return simulator.StirPhysical(start, path, angle, health, checkpoint);
        var minimum = health;
        for (var i = 1; i < path.Count; i++)
        {
            if ((i & 31) == 0) checkpoint?.Invoke();
            var moved = simulator.StirSegment(start, path[i] - path[i - 1], angle, health);
            if (!moved.Success) return moved;
            start = moved.EndPosition;
            health = moved.Health;
            minimum = Math.Min(minimum, moved.Minimum);
        }
        return new StirResult(true, start, health, minimum);
    }

    private static Dictionary<string,IngredientPathProfile> MakeProfiles(SearchRequest request)=>ProfileMaps.GetValue(request.World,BuildProfiles);
    private static Dictionary<string, IngredientPathProfile> BuildProfiles(WorldSnapshot world)
    {
        var result = new Dictionary<string, IngredientPathProfile>(StringComparer.Ordinal);
        foreach (var ingredient in world.Ingredients) result[ingredient.Id] = IngredientPathProfile.For(ingredient, 0);
        return result;
    }
}
