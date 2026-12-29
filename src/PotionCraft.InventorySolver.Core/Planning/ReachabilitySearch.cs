using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Each lane owns its opening materials. Subsequent moves can use the entire
// inventory. Only the immutable tracks and obstacle field are shared.
internal sealed partial class ReachabilitySearch
{
    private readonly SearchRequest _request;
    private readonly WorldSnapshot _world;
    private readonly SearchOptions _options;
    private readonly SearchDiagnostics _stats;
    private readonly OrderConstraints _order;
    private readonly MaterialCostLedger _prices;
    private readonly BrewingSimulator _sim, _routing;
    private readonly Func<bool> _expired;
    private readonly Point2 _axis, _target;
    private readonly int _goal, _width;
    private readonly bool _hasSwamp;
    private readonly float _joinMargin, _tierInterior;
    private readonly Frontier _lane;
    private Material[] _materials = Array.Empty<Material>(), _openings = Array.Empty<Material>();
    private readonly List<RecipeStep> _trace = new();
    private ObstaclePotential? _field;
    private SearchCandidate? _hit;
    private bool _joining;
    private sealed class EndOfProbe : Exception { }

    internal sealed class Inputs
    {
        internal bool UseTravel;
        internal bool LimitedSteering;
        internal SharedParetoPool? Pool;
        internal Approaches? Samples;
        internal readonly Prefix?[] Transfers=new Prefix?[32];
        internal Material[]? Materials;
        internal readonly object FieldGate = new();
        internal ObstaclePotential? Field;
        internal EconomyField? Prices, TerrainPrices;
        internal ReachabilityFloor? Floor;
        internal PassageField? Passages;
        internal readonly object PassageGate=new();
        internal HealthField? Recovery;
        internal Exposure? Damage;
        internal TideMap? Tides;
        internal Retreat? Approach;
        internal readonly Tide.Bank TideBank=new();
        internal readonly object TideLock=new();
        internal readonly object HealthGate=new();
        internal readonly object PriceGate=new(),ContactGate=new();
        internal ShapeBvh? Hazards;
        internal readonly Arrivals Windows=new(), Links=new();
        internal readonly object ReverseGate=new();
        internal SuffixField? Reverse;
    }

    internal sealed class Frontier
    {
        internal readonly Inputs Shared;
        internal readonly int Index, Count;
        internal Wave? Work;
        internal RecipePlan? FocusedOn;
        internal readonly Dictionary<int,RecipePlan> CheckedReturns=new();
        internal readonly Dictionary<string,(int first,int second,float pivot,float extra,VortexDefinition? gate)> CounterBest=new();
        internal int FocusIndex;
        internal bool Spare, StraightPassComplete;
        internal List<Prefix>? Nodes;
        internal int Depth, Single, Pair;
        internal float BestGap = float.PositiveInfinity, BestWalk = float.PositiveInfinity;
        internal int Stagnant;
        internal bool TangentsChecked, PortalsChecked, ControlsChecked, PairsRotated, Joined;
        internal int Steering, GuidedSteering, Round, SteeringPass, CounterPass, Combinations;
        internal int NextBatch, BatchBackoff, SkirtPass;
        internal int BridgeShare;
        internal RecipePlan? Unrotated;
        internal int OpeningPass, WaterPairs, MixPass, Discount, DrawRound, FanPass, TransitPass;
        internal Frontier(Inputs shared, int index, int count)
        { Shared = shared; Index = index; Count = count; }
    }

    internal sealed class Material
    {
        public readonly IngredientPathProfile Path;
        public readonly PourRayTrack Track, Terminal;
        internal readonly Lazy<Support> Envelope;
        public readonly int[] WaterCuts;
        // Each request has its own materials. Share the last exact rotation
        // of the full path instead of allocating a polyline for each offer.
        private sealed class Turned
        {
            internal readonly float Degrees;
            internal readonly Polyline Path;
            internal Turned(float degrees, Polyline path) { Degrees=degrees; Path=path; }
        }
        private Turned? _turned;
        internal Polyline Oriented(float degrees)
        {
            if (degrees==0) return Path.Full;
            var cached=Volatile.Read(ref _turned);
            if (cached!=null && cached.Degrees==degrees) return cached.Path;
            var path=Path.Full.Rotate(degrees);
            Volatile.Write(ref _turned,new Turned(degrees,path));
            return path;
        }
        public readonly double Price;
        public readonly int Limit;
        public string Id => Path.Definition.Id;
        internal Material(Material original,Point2 axis)
        {
            Path=original.Path;
            Envelope=new Lazy<Support>(()=>new Support(Path.Full,axis,
                Path.Definition.UngroundFraction*Path.Full.Length,!Path.Definition.IsTeleportation));
            Track=PourRayTrack.Build(Path,axis);
            Terminal=Path.Definition.IsTeleportation ? Track : PourRayTrack.Build(Path,axis,partial:true);
            WaterCuts=original.WaterCuts;
            Price=original.Price;
            Limit=original.Limit;
        }
        public Material(IngredientDefinition def, InventoryEntry stock, IngredientUsage used, Point2 axis)
        {
            Path = IngredientPathProfile.For(def, stock.Count);
            Envelope=new Lazy<Support>(()=>new Support(Path.Full,axis,
                def.UngroundFraction*Path.Full.Length,!def.IsTeleportation));
            Track = PourRayTrack.Build(Path, axis);
            Terminal = def.IsTeleportation ? Track : PourRayTrack.Build(Path,axis,partial:true);
            WaterCuts = WaterKnots(Path);
            Price = stock.BasePrice;
            used.TryGetValue(Id, out var previous);
            Limit = stock.Count + previous;
        }
        public RecipeStep Step(float grind) => new(Id, Path.Definition.Name, grind,
            Path.Definition.IsTeleportation ? "搅拌并等待传送完成" : "冷锅搅到底", null,
            isTeleportation: Path.Definition.IsTeleportation);
    }

    internal sealed class Prefix
    {
        public readonly Point2 Position;
        public readonly RecipeStep[] Steps;
        public readonly IngredientUsage Used;
        public readonly double Cost;
        public readonly int Depth;
        public readonly float Health, Angle;
        public readonly Remainder? Tail;
        public Prefix(Point2 position, RecipeStep[] steps, IngredientUsage used, double cost, float health, float angle, int depth = 0, Remainder? tail = null)
        { Tail = tail; Depth = depth; Position = position; Steps = steps; Used = used; Cost = cost; Health = health; Angle = angle; }
    }

    internal ReachabilitySearch(SearchRequest request, SearchOptions options, SearchDiagnostics stats, int goal,
        OrderConstraints order, Func<bool> expired, CancellationToken cancellation, Frontier lane,Point2? waypoint=null)
    {
        _request = request; _world = request.World; _options = options; _stats = stats;
        _order = order; _goal = goal; _expired = expired;
        _prices = new MaterialCostLedger(request.Snapshot);
        _target = waypoint ?? request.Target.Position;
        var vector = _target - _world.BasePosition;
        _axis = vector / vector.Length;
        _sim = new BrewingSimulator(_world.Map, _world.Physics, cancellation, request.AllowVortex, useAtlas: false);
        // Explore different contact timings before closing cells. Always use
        // the canonical simulator plus independent render phases at Finish.
        _routing=_world.Physics.UseTriggerUpdates && lane.Count>1 && lane.Index%3!=0
            ? _sim.WithRenderCadence(lane.Index%3==1 ? 30 : 60,(lane.Index%5)*.2f) : _sim;
        _lane = lane;
        _hasSwamp = _world.Map.Zones.Any(z => z.Kind == ZoneKind.Swamp);
        _joinMargin = request.ContactRadius;
        if (_goal == 3 && !_hasSwamp)
        {
            // Only the very small central disk qualifies for tier III. Bound the
            // transverse displacement at the far end of a radial pull, not at its start.
            var lo = 0f;
            for (int k = 0; k < 16; k++)
            {
                var d = (lo + _joinMargin) * .5f;
                if (_world.Tiers.RawPower(d, 0) >= 1) lo = d;
                else _joinMargin = d;
            }
            // Use the inner disk as a source of additional proposals.
            // Leave a third of the nominal radius for control error before
            // subjecting each candidate to the usual full replay screen.
            _tierInterior=lo*.66f;
            var span = _world.Map.Bounds;
            var diagonal = new Point2(span.MaxX - span.MinX, span.MaxY - span.MinY).Length;
            _joinMargin = Math.Min(request.ContactRadius, _joinMargin * diagonal / vector.Length + .0001f);
        }
        // Reserve space for both the current and next layers plus ranked moves.
        var share = Math.Max(1, options.MemoryMiB / (options.EnableHybridAStar ? 2 : 1) / lane.Count);
        var requested = Math.Clamp(options.BeamWidth, 8, 192);
        _width = Math.Min(requested, share * 32);
        stats.MemoryLimited = _width < requested;
    }

    internal static string? Unavailable(SearchRequest request, OrderConstraints order, int goal)
    {
        var brew = request.Snapshot.Brew;
        if (brew == null) return "缺少药瓶快照。";
        if (request.Compound != null || order.RequiresExtra) return "请使用多效求解。";
        if (!BeamSearch.IsSupportedBase(request.Snapshot.BaseId)) return "仅支持水、油、酒基底。";
        if (brew.Heat > .001f || brew.MortarIngredientId.Length > 0) return "请先冷却并清空研钵。";
        if (request.PendingSegments.Count != 0) return "几何搜索暂不支持锅里的剩余路径。可在设置勾选「同时启用原版 Hybrid A*」。";
        if (request.Target.Discovery == EffectDiscovery.Collected || brew.CollectedEffects.Contains(request.Target.EffectId))
            return "本锅已收集该药效，请换一锅。";
        if (brew.CollectedEffects.Count + goal > 5) return "剩余药效槽不足，请降低目标等级或换一锅。";
        if (request.Target.Position.DistanceTo(request.World.BasePosition) < .0001f) return "目标与原点重合，无法计算加水方向。";
        if (order.UnsupportedReason != null) return "尚未支持的要求：" + order.UnsupportedReason;
        if (!order.TierSatisfiesMandatory(goal)) return "目标等级与顾客要求冲突。";
        return order.InitialViolation(request.Snapshot, request.Target, request.RespectOrder);
    }

    // A rigorously limited inventory case. With no available rotation, a
    // bottle starting at its base orientation remains there under every
    // permitted control, including arbitrary pulls and vortex transitions.
    internal static string? LockedAngle(SearchRequest request,OrderConstraints order)
    {
        var world=request.World;
        if (request.Snapshot.Brew is not { } brew || brew.Angle!=world.BaseAngle ||
            request.Compound!=null || request.PendingSegments.Count>0) return null;
        var salts=world.Salts;
        if (request.AllowRotationSalts && !order.ForbidsSalts && request.Snapshot.Inventory.Any(i=>
            i.Count>0 && (i.Id==salts.SunId || i.Id==salts.MoonId))) return null;
        var offset=Math.Abs(TierRules.DeltaAngle(brew.Angle,request.Target.Rotation));
        var distance=world.Tiers.Distance;
        if (offset<.0001f || distance.PreWrap is 2 or 4 || distance.PostWrap is 2 or 4) return null;
        var best=distance.ValueRange(0,request.ContactRadius+world.Physics.Offset.Length).Maximum+
            world.Tiers.Angle.Evaluate(offset);
        if (!(best<.99999f)) return null;
        return $"当前无法使用旋转盐。瓶身与目标相差 {offset:0.##}°，保持该角度无法达到 III 级。";
    }

    public static SearchCandidate? Find(SearchRequest request, SearchOptions options, SearchDiagnostics stats, int goal,
        OrderConstraints order, Func<bool> expired, CancellationToken cancellation, Frontier? lane = null)
    {
        if (expired() || Unavailable(request, order, goal) != null) return null;
        var probe = new ReachabilitySearch(request, options, stats, goal, order, expired, cancellation,
            lane ?? new Frontier(new Inputs(), 0, 1));
        try { probe.Run(request.Snapshot.Brew!); }
        catch (EndOfProbe) { stats.GeometryTimedOut = true; }
        stats.GeometrySolved |= probe._hit != null;
        return probe._hit;
    }

    private void Check()
    {
        if (_expired()) throw new EndOfProbe();
    }

    private void Run(BrewSnapshot brew)
    {
        if (!_sim.InitialPositionAllowed(brew.Position)) return;
        var stock = _request.Snapshot.Inventory.Where(i => i.IsIngredient && i.Count > 0)
            .ToDictionary(i => i.Id, StringComparer.Ordinal);
        var used = new IngredientUsage(brew.UsedComponents.Where(i => i.IsIngredient).ToDictionary(i => i.Id, i => i.Count),
            stock.Keys.ToArray());
        var root = new Prefix(brew.Position, Array.Empty<RecipeStep>(), used, 0, brew.Health, brew.Angle);
        if (_lane.Index == 0 && _lane.Nodes == null && _order.TerminalMaterialsSatisfied(used) &&
            Finish(root.Steps, root.Position, brew.Angle)) return;
        var inputs = _lane.Shared;
        lock (inputs)
        {
            Check();
            if (inputs.Materials == null)
            {
                var materials = new List<Material>();
                foreach (var def in _world.Ingredients)
                {
                    Check();
                    if (stock.TryGetValue(def.Id, out var item) && !_order.Forbidden(def.Id) &&
                        (_options.IngredientFamily == null || _options.IngredientFamily == def.Id))
                        materials.Add(new Material(def, item, used, _axis));
                }
                inputs.Materials = materials.OrderBy(m => m.Price).ThenBy(m => m.Id, StringComparer.Ordinal).ToArray();
            }
            _materials = inputs.Materials;
            if (inputs.Pool != null && _target.DistanceTo(_world.BasePosition) >= 20)
                inputs.Floor ??= new ReachabilityFloor(_request, _materials.Select(m =>
                    (stock[m.Id].PriceKnown ? m.Price : 0, m.Path.MaxTravel)), _goal==3);
            if (_lane.Count>1 && _options.MemoryMiB>=128 && _options.BudgetSeconds>=1)
                inputs.Samples??=new Approaches(_options.MemoryMiB);
        }
        _openings = _lane.Count == 1 ? _materials :
            _materials.Where((_, i) => i % _lane.Count == _lane.Index).ToArray();
        if (_openings.Length == 0 && _materials.Length > 0)
            _openings = new[] { _materials[_lane.Index % _materials.Length] };
        if (_openings.Length == 0) return;
        // Explore different cost contours in the first slice. Leave other
        // lanes on the exact pair, portal and count openings.
        // Keep a deterministic, price-heavy terrain search alongside the
        // randomized waves. It buys a complete queue before the first turn
        // and can join a reverse arrival without first finding a short plan.
        bool broadOpening=_lane.Index is 0 or 2 or 6 or 7;
        if (inputs.Pool!=null && _goal==3 && _lane.Count>=6 && _options.BudgetSeconds>=1 &&
            !inputs.LimitedSteering && !broadOpening && _request.Optimization==OptimizationMode.CostFirst &&
            !_order.PrefersCount && !_lane.Spare && _request.Compound==null &&
            _target.DistanceTo(root.Position)>=28 && _options.MaxIngredients>3)
        {
            lock (inputs.FieldGate)
            {
                Check();
                if (inputs.Field==null) { PrepareField(brew); inputs.Field=_field; }
                else _field=inputs.Field;
            }
            if (!_lane.ControlsChecked && _request.AllowVortex)
            {
                foreach (var m in _openings) ReversePortals(root,m,Math.Min(.075,.06*_options.BudgetSeconds/_openings.Length));
                _lane.ControlsChecked=true;
            }
            _lane.Work??=new Wave { Scout=true, SweepContacts=_lane.Index%3==0, Variant=2*_lane.Index-1+24*(_lane.Index/6) };
            SearchWave(root);
            return;
        }
        // Do not wait for the obstacle field or a first incumbent to start
        // matching two reachability fronts. Keep the other lanes independent.
        if (!_lane.Joined && !_lane.Spare && _lane.Work == null && _lane.Nodes == null &&
            _goal == 3 && inputs.Pool != null && _options.MaxIngredients >= 4 &&
            _lane.Count >= 4 && IsFrontLane && _options.BudgetSeconds >= .5 &&
            _target.DistanceTo(root.Position) >= 28 && Math.Abs(TierRules.DeltaAngle(brew.Angle, _world.BaseAngle)) < .0001f)
        {
            _lane.Joined = true;
            _joining = true;
            try { JoinFronts(root); }
            finally { _joining = false; }
        }
        // On a large team, let one lane try a direct chain while the
        // others inspect short controls, rotations and portal entries.
        if (_lane.Index == 0 && _lane.Count >= 6 && _lane.Nodes == null && !_lane.ControlsChecked &&
            _lane.Work == null && !_lane.Spare && _goal == 3 && inputs.Pool != null &&
            _options.BudgetSeconds >= .5 && _options.MaxIngredients > 2 && _target.DistanceTo(root.Position) >= 9)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var limit = Math.Min(.18, _options.BudgetSeconds * .1);
            StrokeSweep.Find(_request, new EffectGoal(_request.Target, _goal, _request.ContactRadius), _options,
                _sim, () => _expired() || timer.Elapsed.TotalSeconds >= limit,
                (steps, from, stop) =>
                {
                    if (!WorthTrying(steps.Length, _prices.Estimate(steps).Added, inputs.Pool) ||
                        !TryStop(steps, from, brew.Angle, stop)) return false;
                    Publish();
                    return true;
                }, hitLimit: 1, maxDepth: 12, canTurnAtEnd: _request.AllowRotationSalts && !_order.ForbidsSalts);
        }
        // A useful tail may start behind the bottle and initially point
        // away from the effect. Explore it before resuming the ordinary wave.
        if (inputs.LimitedSteering && inputs.Pool!=null && _options.MaxIngredients>0 &&
            _lane.Index<2 && (_lane.CounterPass==0 || _options.Checkpoint))
            CounterTurns(root,_lane.CounterPass++);
        if (_lane.Spare)
        {
            _field=inputs.Field;
            var prefix=Focus();
            _lane.Spare=false;
            if (prefix==null)
            {
                if (_options.BudgetSeconds<1 || !_options.Checkpoint || inputs.Pool==null) return;
                int pass=++_lane.OpeningPass;
                if (_request.AllowRotationSalts && !_order.ForbidsSalts && _lane.Index%3==0 &&
                    _target.DistanceTo(root.Position)>9 && double.IsPositiveInfinity(inputs.Pool.GoalGold(_goal,1)))
                    SearchChords(root,retry:++_lane.SteeringPass);
                if (inputs.Pool.GoalGold(_goal,1)<=_materials[0].Price+.00001) return;
                _lane.Work=new Wave { Variant=pass+8 };
                SearchWave(root);
                return;
            }
            _stats.RestartedAt=prefix.Depth;
            _lane.Work=new Wave();
            SearchWave(prefix);
            return;
        }
        if (_lane.Work != null)
        {
            _field = inputs.Field;
            if (_goal==3 && _lane.Index%6==3 && (_lane.Count>=8 ||
                _request.Optimization==OptimizationMode.CountFirst || _order.PrefersCount) &&
                _options.Checkpoint && _options.BudgetSeconds>=1 &&
                _request.AllowRotationSalts && !_order.ForbidsSalts && inputs.Pool!=null &&
                _target.DistanceTo(root.Position)>=12 && double.IsPositiveInfinity(inputs.Pool.GoalGold(_goal,1)))
                SearchChords(root,retry:++_lane.SteeringPass);
            SearchWave(root);
            return;
        }
        if (inputs.Pool != null && _options.MaxIngredients > 0 && _goal == 3 && !_lane.ControlsChecked)
        {
            foreach (var m in _openings)
            {
                Check();
                if (!CanAdd(root.Used, m, root.Cost) || !_order.TerminalMaterialsSatisfied(root.Used.Add(m.Id))) continue;
                if (ControlFinish(root, m, true))
                {
                    Publish();
                    if (Math.Abs(TierRules.DeltaAngle(root.Angle,_request.Target.Rotation))>.1f &&
                        !m.Path.Definition.IsTeleportation && DrawToGoal(root,m)) Publish();
                }
                TurnInPlace(root, m, true);
                if (_request.AllowVortex && _options.BudgetSeconds>=.5)
                    ReversePortals(root,m,Math.Min(.15,.06*_options.BudgetSeconds/_openings.Length));
            }
            _lane.ControlsChecked = true;
        }
        if (_request.AllowRotationSalts && !_order.ForbidsSalts && (_goal == 3 || inputs.LimitedSteering) && inputs.Pool != null)
        {
            if (_request.RainbowCap == RainbowCapMode.Salted && !_lane.TangentsChecked && _lane.Index==0 && _options.BudgetSeconds>=1 &&
                (_request.Optimization==OptimizationMode.CountFirst || _order.PrefersCount))
            {
                _lane.TangentsChecked=true;
                FollowTangents(root);
            }
            if (!inputs.LimitedSteering || _lane.Index < _materials.Length)
                for (; _lane.Steering < _openings.Length; _lane.Steering++)
                    SteerSingle(root, _openings[_lane.Steering]);
        }
        // A lane checking a one- or two-material finish need not wait for
        // another lane to finish building the obstacle field.
        if (_lane.Depth > 0) { lock (inputs.FieldGate) _field = inputs.Field; }
        _stats.CheckpointStates = _lane.Nodes?.Count ?? 0;
        var frontier = _lane.Nodes ??= new List<Prefix> { root };
        var cap = Math.Min(_options.MaxIngredients, SharedParetoPool.MaxCount);
        while (_lane.Depth < cap && frontier.Count > 0)
        {
            Check();
            var depth = _lane.Depth;
            // Keep the layered search for early hits. A price lane can also
            // refine a distant I/II contact with intermediate pours and turns.
            bool economy = _goal < 3 && _lane.Count >= 4 && _lane.Index % 6 == 1 &&
                _request.Optimization == OptimizationMode.CostFirst && !_order.PrefersCount &&
                _options.BudgetSeconds >= 1 && _target.DistanceTo(root.Position) >= 28;
            var refine = depth == 0 && inputs.Pool != null &&
                (inputs.LimitedSteering || (_goal == 3 || economy) && (cap > 2 || _request.AllowVortex && _world.Map.Vortexes.Count > 0)) &&
                (_lane.Count == 1 || _lane.Index % 6 != 5);
            _stats.GeometryDepth = depth;
            _stats.FrontierBytes = Math.Max(_stats.FrontierBytes, frontier.Count * (1024L + depth * 512L));
            // Advance a cursor only after the whole prefix was checked. A timed-out
            // intersection is retried with the next segment's clock and token.
            for (; _lane.Single < frontier.Count; _lane.Single++)
            {
                _stats.GeometryPrefixes++;
                if (Close(frontier[_lane.Single], false))
                {
                    if (!refine) return;
                    Publish();
                }
            }
            if (_request.AllowVortex && !_lane.PortalsChecked && DirectPortal(frontier))
            {
                if (!refine) return;
                Publish();
            }
            _lane.PortalsChecked = true;
            if (depth + 1 >= cap && !refine) break;
            for (; depth + 1 < cap && _lane.Pair < frontier.Count; _lane.Pair++)
                if (Close(frontier[_lane.Pair], true))
                {
                    if (!refine) return;
                    Publish();
                }
            if (depth == 0)
            {
                if (inputs.Pool!=null && _goal==3 && cap>=2 &&
                    Math.Abs(TierRules.DeltaAngle(root.Angle,_world.BaseAngle))<.0001f)
                {
                    for (;_lane.WaterPairs<_openings.Length;_lane.WaterPairs++)
                        PullPairs(root,_openings[_lane.WaterPairs]);
                }
                if (!_lane.PairsRotated && _goal==3 && inputs.Pool!=null && cap>=2 &&
                    _request.AllowRotationSalts && !_order.ForbidsSalts &&
                    Math.Abs(TierRules.DeltaAngle(root.Angle,_request.Target.Rotation))>=1)
                {
                    foreach (var a in _openings)
                    {
                        if (!CanAdd(root.Used,a,root.Cost)) continue;
                        var usedFirst=root.Used.Add(a.Id);
                        foreach (var b in _materials)
                        {
                            Check();
                            if (!WorthTrying(2,root.Cost+a.Price+b.Price,inputs.Pool)) break;
                            if (CanAdd(usedFirst,b,root.Cost+a.Price) && _order.TerminalMaterialsSatisfied(usedFirst.Add(b.Id)))
                                RotatedPairs(root,a,b,true);
                        }
                    }
                    _lane.PairsRotated=true;
                }
                lock (inputs.FieldGate)
                {
                    Check();
                    if (inputs.Field == null) { PrepareField(brew); inputs.Field = _field; }
                    else _field = inputs.Field;
                }
                if (refine)
                {
                    // For distant goals keep the economy group expanding
                    // cheap prefixes while count lanes try long salt turns.
                    bool prioritizeCost = _request.Optimization == OptimizationMode.CostFirst &&
                        !_order.PrefersCount && _lane.Count >= 8 && _lane.Index % 6 == 1 &&
                        _target.DistanceTo(root.Position) >= 28;
                    if (!economy && !prioritizeCost && _field != null && _request.AllowRotationSalts && !_order.ForbidsSalts)
                    {
                        // A second copy can cost less than rotating every bend of the first one.
                        // Keep the unrotated wave and compare both alternatives in the same pool.
                        var priceTurns = inputs.LimitedSteering && _request.Optimization==OptimizationMode.CostFirst &&
                            !_order.PrefersCount && _lane.Index%6==4;
                        SearchChords(root,discount:priceTurns);
                        for (; _lane.GuidedSteering < _openings.Length; _lane.GuidedSteering++)
                            SteerSingle(root, _openings[_lane.GuidedSteering], true);
                    }
                    SearchWave(root);
                    return;
                }
            }
            var next = Grow(frontier, depth);
            foreach (var child in next)
                if (child.Steps[^1].Action == RecipeAction.Vortex && _order.TerminalMaterialsSatisfied(child.Used) &&
                    Finish(child.Steps, child.Position, child.Steps[^1].ExpectedAngle)) return;
            if (next.Count > 0)
            {
                float best = next.Min(p => RayGap(p.Position));
                var field = _field;
                float walk = field == null ? float.PositiveInfinity : next.Min(p => field.DistanceAt(p.Position));
                if (best < _lane.BestGap - .05f || walk < _lane.BestWalk - .05f)
                {
                    _lane.BestGap = Math.Min(best, _lane.BestGap);
                    _lane.BestWalk = Math.Min(walk, _lane.BestWalk);
                    _lane.Stagnant = 0;
                }
                else _lane.Stagnant++;
                _stats.BestRayGap = _lane.BestGap;
                _stats.StagnantLayers = Math.Max(_stats.StagnantLayers, _lane.Stagnant);
            }
            frontier = _lane.Nodes = next;
            _lane.Depth++;
            _lane.Single = _lane.Pair = 0;
            _lane.PortalsChecked = false;
        }
    }

    private void PrepareField(BrewSnapshot brew)
    {
        if (_world.Map.Zones.Count == 0 && _world.Map.Vortexes.Count == 0) return;
        var portals = _request.AllowVortex && _world.Map.Vortexes.Count > 0;
        _field = (portals ? _options.Guidance?.Portals : _options.Guidance?.Walk)
            ?? ObstaclePotentialCache.Find(_request, portals);
        if (_field != null) return;
        var grid = ObstaclePotentialCache.GetOrBuildGrid(_world);
        Check();
        _field = ObstaclePotential.Build(_world.Map, _world.Physics, brew.Position, _target, _world.BasePosition,
            _world.SpatialIndex, !portals, Check, _expired, grid);
        if (!_field.Complete) _field = null;
    }

    private bool CanAdd(IngredientUsage used, Material m, double cost)
    {
        used.TryGetValue(m.Id, out var count);
        return count < m.Limit && cost + m.Price <= _options.GoldLimit && _order.MayAdd(used, m.Id);
    }

    private bool Close(Prefix prefix, bool pair)
    {
        Check();
        var delta = _target - prefix.Position;
        var x = Point2.Dot(_axis, delta); var y = Point2.Cross(_axis, delta);
        foreach (var first in prefix.Steps.Length == 0 ? _openings : _materials)
        {
            Check();
            if (!CanAdd(prefix.Used, first, prefix.Cost)) continue;
            var after = prefix.Used.Add(first.Id);
            if (!pair)
            {
                if (_order.TerminalMaterialsSatisfied(after) && Join(prefix, first, null, x, y)) return true;
                continue;
            }
            foreach (var second in _materials)
            {
                if (!first.Track.Overlaps(_lane.Shared.Pool!=null ? second.Terminal : second.Track, x, y, _joinMargin + .0001f)) continue;
                if (!CanAdd(after, second, prefix.Cost + first.Price) ||
                    !_order.TerminalMaterialsSatisfied(after.Add(second.Id))) continue;
                if (Join(prefix, first, second, x, y)) return true;
            }
        }
        return false;
    }

    private void PairFinish(Prefix node,Material[] choices,float x,float y,float minPrice)
    {
        var pool=_lane.Shared.Pool!;
        var depth=node.Depth+2;
        var bill=node.Cost;
        // A small positive tolerance protects the float conversion of minPrice.
        foreach (var first in choices)
        {
            if (!WorthTrying(depth,bill+first.Price+minPrice-.0001,pool)) break;
            if (!CanAdd(node.Used,first,bill)) continue;
            var after=node.Used.Add(first.Id);
            foreach (var second in choices)
            {
                if (!WorthTrying(depth,bill+first.Price+second.Price,pool)) break;
                if (!first.Track.Overlaps(second.Terminal,x,y,_tierInterior+.0001f) ||
                    !CanAdd(after,second,bill+first.Price) ||
                    !_order.TerminalMaterialsSatisfied(after.Add(second.Id))) continue;
                if (Join(node,first,second,x,y)) Publish();
            }
        }
    }

    private bool Join(Prefix prefix, Material first, Material? second, float x, float y)
    {
        var track = (_lane.Shared.Pool!=null ? second?.Terminal : second?.Track) ?? PourRayTrack.Zero;
        if (second!=null && !_refitting && _reattach==null && !_hasSwamp &&
            !first.Path.HasCacheDifference && !second.Path.HasCacheDifference &&
            first.Envelope.Value.Separated(second.Envelope.Value,x,y,_joinMargin))
        {
            _stats.EnvelopePrunes++;
            return false;
        }
        var trials = 0;
        bool Stop() { Check(); return trials >= 12; }
        bool Try(float a, float b)
        {
            if (Stop()) return true;
            var g = first.Path.GrindAtArc(a);
            var h = second?.Path.GrindAtArc(b) ?? 0;
            var predicted = prefix.Position + first.Path.EndAtGrind(g);
            var partial=second!=null && !second.Path.Definition.IsTeleportation &&
                b<second.Path.Full.Length*second.Path.Definition.UngroundFraction-.001f;
            if (second != null) predicted += partial ? second.Path.Full.AtDistance(b) : second.Path.EndAtGrind(h);
            if (RayGap(predicted) > _request.ContactRadius + .0001f) return false;
            if (_goal == 3 && _world.Tiers.RawPower(RayGap(predicted), 0) < .99998f &&
                !_hasSwamp) return false;
            trials++; _stats.GeometryIntersections++;
            var end = Advance(prefix, first, g);
            if (end != null && second != null)
                end=partial ? AdvanceTail(new Edge(end,second,1,predicted,null,b,0,true)) :
                    Advance(end, second, h);
            return end != null && Finish(end.Steps, end.Position, end.Angle);
        }
        if (first.Track.Overlaps(track, x, y, .00001f))
            first.Track.Visit(track, x, y, 0, Try, Stop);
        // A contact can be valid off-centre too. Always replay to check actual grade.
        if (_hit == null && trials == 0)
            first.Track.Visit(track, x, y, _joinMargin, Try, Stop);
        // A physically blocked centre hit should not preclude attempts
        // on either side. The same grade test applies to every stop.
        if (_tierInterior>.001f && _hit==null && trials>0 && _refitting)
        {
            float side=_tierInterior*.8f;
            float near=x-_tierInterior*.53f;
            first.Track.Visit(track,near,y+side,0,Try,Stop);
            if (_hit==null) first.Track.Visit(track,near,y-side,0,Try,Stop);
        }
        return _hit != null;
    }

    private RecipeReplayResult Replay(IReadOnlyList<RecipeStep> steps)
    {
        _stats.GeometryReplays++;
        _trace.Clear();
        var plan = new RecipePlan(_request.Snapshot.Sequence, _request.Target.Id, steps, "", _goal);
        var result=RecipeReplay.Run(_request, plan, simulator: _sim, trace: _trace, checkpoint: Check, followArcMarkers:false);
        if (_request.ExactSkirts>0) KeepSkirtCommands(steps,_trace);
        return result;
    }

    internal static void KeepSkirtCommands(IReadOnlyList<RecipeStep> steps,List<RecipeStep> trace)
    {
        // Keep the commanded arc, not the measured length of a clipped
        // polyline. Repeatedly feeding that length back can shift a
        // later stir across a vortex or tier boundary.
        for (int i=0;i<trace.Count;i++)
        {
            var live=trace[i];
            var cmd=steps[i];
            if (live.Action is not (RecipeAction.Stir or RecipeAction.Pour) ||
                cmd.TravelDistance<=0 || cmd.TravelDistance==live.TravelDistance ||
                live.Action==RecipeAction.Stir && (cmd.StirToEnd || cmd.AdaptiveStir)) continue;
            trace[i]=new RecipeStep(live.IngredientId,live.Name,live.GrindFraction,live.Instruction,
                live.ExpectedPosition,live.Action,live.ExpectedAngle,cmd.TravelDistance,live.StirToEnd,
                live.MinimumGrind,live.IsTeleportation,live.Amount,live.TargetHeat,live.ExpectedRemainingPathLength,
                live.GrindInterval,live.PositionTolerance,live.AdaptiveStir,live.QueueOnly);
        }
    }

    // Distance from the target to the *segment* available by pouring back.
    private float RayGap(Point2 position)
    {
        var delta = _world.BasePosition - position;
        var t = Math.Clamp(Point2.Dot(_target - position, delta) / Math.Max(1e-10f, Point2.Dot(delta, delta)), 0, 1);
        return (position + delta * t).DistanceTo(_target);
    }
}
