using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

using Profile = PotionCraftInventorySolver.Core.Planning.IngredientPathProfile;

namespace PotionCraftInventorySolver.Core.Planning;

// All state below is private to a single worker. No Unity object, delegate or curve enters this search.
public sealed partial class HybridAStarSearch
{
    private sealed class Node
    {
        public Point2 Position;
        public float Angle, Health, Minimum = 1, Distance;
        public PackedInventory Stock;
        public IngredientUsage Used = null!;
        public List<PendingSegment> Pending = new List<PendingSegment>();
        public StepTrail Steps;
        public int Cost, SaltGrains, VortexCount, ZeroDepth, SunUsed, MoonUsed;
        public int Family = -1;
        public double RawCost, ProtectedCost, SaltCost;
        public float G, H;
        public bool Charged, Retired, Expanded, Counted, Offered, PendingBlocked, SingleKind;
        public float[]? PourStops;public int PourCursor;
        public int Stage, ActionCursor;
        public ActionChoice[]? Actions;
        public Node? LastMaterialSource;
        public int LastMaterialIndex = -1;
        public float LastGrind;
        public Node Copy() => new Node
        {
            Position = Position, Angle = Angle, Health = Health, Minimum = Minimum, Distance = Distance,
            Stock = Stock, Used = Used,
            Pending = new List<PendingSegment>(Pending), Steps = Steps,
            Cost = Cost, SaltGrains = SaltGrains, VortexCount = VortexCount, ZeroDepth = ZeroDepth,
            SunUsed = SunUsed, MoonUsed = MoonUsed, Family = Family, SingleKind=SingleKind,
            RawCost = RawCost, ProtectedCost = ProtectedCost, SaltCost = SaltCost,
            PendingBlocked = PendingBlocked,
            LastMaterialSource = LastMaterialSource, LastMaterialIndex = LastMaterialIndex, LastGrind = LastGrind
        };
        public void Consume(int index, string id, double price, double protectedPrice)
        {
            Stock = Stock.Take(index);
            Used = Used.Add(id);
            if(SingleKind&&Family<0)Family=index;
            RawCost += price; ProtectedCost += protectedPrice;
        }
    }

    private SearchRequest _request = null!;
    private OrderConstraints _constraints = null!;
    private BrewingSimulator _simulator = null!;
    private Profile[] _profiles = Array.Empty<Profile>();
    private readonly List<SearchCandidate> _candidates = new List<SearchCandidate>();
    private readonly List<StirSubSegment> _trace = new List<StirSubSegment>();
    private readonly Stopwatch _watch = new Stopwatch();
    private CancellationToken _cancellation;
    private SearchRevision? _revision;
    private long _expectedRevision, _expanded;
    private SearchOptions _options = null!;
    private int _depth, _sunStock, _moonStock, _nativeCacheCorrections, _goalTier, _maxAllowedTier;
    private double _passDeadlineSeconds;
    private bool _timedOut, _vortexActive, _hasUnmodeledSalts, _lowVariety;
    private bool _ordinaryProbe, _enhancedActions;
    private float _bestProjection;
    private SpatialHash _spatial = null!;
    private ObstaclePotential? _potential, _regularPotential, _vortexPotential;
    private MinPriorityQueue<Node> _open = new MinPriorityQueue<Node>();
    private Dictionary<StateKey, List<Node>> _buckets = new Dictionary<StateKey, List<Node>>();
    private readonly struct StateKey : IEquatable<StateKey>
    {
        private readonly int _x, _y, _a, _hp, _used, _pending, _family;
        public StateKey(Node node, bool fineGrid = false)
        {
            var posCell = fineGrid ? 0.18f : 0.3f;
            var angCell = fineGrid ? 2f : 3f;
            _x = (int)Math.Round(node.Position.X / posCell); _y = (int)Math.Round(node.Position.Y / posCell);
            _a = (int)Math.Round(node.Angle / angCell); _hp = (int)Math.Round(node.Health * 10);
            _family = node.Family;
            _used = 0; foreach (var item in node.Used) _used ^= HashCode.Combine(item.Key, item.Value);
            _pending = 17; foreach (var item in node.Pending) _pending = unchecked(_pending * 31 + HashCode.Combine(item.IsTeleportation, item.Path.Signature));
        }
        public bool Equals(StateKey other) => _x == other._x && _y == other._y && _a == other._a && _hp == other._hp &&
            _family == other._family && _used == other._used && _pending == other._pending;
        public override bool Equals(object? obj) => obj is StateKey key && Equals(key);
        public override int GetHashCode() => HashCode.Combine(_x, _y, _a, _hp, _used, _pending, _family);
    }
    private SearchDiagnostics _diagnostics = new SearchDiagnostics();
    private float _weight, _distancePerIngredient, _costPerDistance, _goldPerDistance, _radialTargetDistance;
    private Point2 _radialDir;
    private (int Index, float Reach, double UnitCost)[] _radialProfiles = Array.Empty<(int, float, double)>();
    private (int Index, float Reach, double UnitCost)[] _radialCountProfiles = Array.Empty<(int, float, double)>();
    private MaterialCostLedger _prices = null!;
    private OptimizationMode _optimization, _planOptimization;
    private double _priceScale = 1, _minimumAddedCost = 1;
    private Frontier _light = new Frontier(), _heavy = new Frontier();
    private Frontier _frontier = null!;
    private Node? _root;
    private double _sliceStart;
    private double _sliceEnd;
    private readonly Dictionary<SearchCandidate, SearchCandidate> _certified = new Dictionary<SearchCandidate, SearchCandidate>();
    public string? RetainedRevision => _root == null ? null : _request.Revision;

    public SearchOutcome Search(SearchRequest request, SearchOptions? options = null, CancellationToken cancellation = default,
        SearchRevision? revision = null, long expectedRevision = 0)
    {
        request = CustomerBonuses.Apply(request);
        _request = request; _options = (options ?? new SearchOptions()).ForSkirts(request); _constraints = new OrderConstraints(request.Snapshot.Order, request.RespectOrder);
        _planOptimization = _optimization = _constraints.PrefersCount ? OptimizationMode.CountFirst : request.Optimization;
        _prices = new MaterialCostLedger(request.Snapshot);
        _cancellation = cancellation; _revision = revision; _expectedRevision = expectedRevision; _expanded = 0; _depth = 0;
        _timedOut = false; _vortexActive = false; _candidates.Clear(); _bestProjection = float.PositiveInfinity; _nativeCacheCorrections = 0;
        _memory.Reset(_options.MemoryMiB);
        _diagnostics = new SearchDiagnostics(); _potential = null; _regularPotential = null; _vortexPotential = null;
        _light = new Frontier(); _heavy = new Frontier(); _root = null;
        _certified.Clear(); _sliceEnd = _options.BudgetSeconds;
        _queuedSeeds.Clear();
        _vortexPhysics.Clear();
        _sliceStart = 0; _watch.Restart(); Check();
        var brew = request.Snapshot.Brew;
        if (brew == null) return Outcome(SolverStatus.Unavailable, "药瓶快照缺失。");
        if (!IsSupportedBase(request.Snapshot.BaseId))
            return Outcome(SolverStatus.Unsupported, "当前基底暂不支持求解：" + request.Snapshot.BaseName + "。仅支持水、油、酒基底。");
        if (_constraints.RequiresExtra && request.Compound == null) return Outcome(SolverStatus.Unavailable, "缺少兼容副效快照。");
        if (_constraints.UnsupportedReason != null) return Outcome(SolverStatus.Unsupported, "必须条件尚未支持：" + _constraints.UnsupportedReason);
        var violation = request.SkirtViolation ?? _constraints.InitialViolation(request.Snapshot, request.Target, request.RespectOrder);
        if (violation != null) return Outcome(SolverStatus.KnownImpossible, violation);
        if (_constraints.RequiredTier < 1 || _constraints.RequiredTier > 3) return Outcome(SolverStatus.Unsupported, "订单要求的等级无法识别。");
        if (brew.CollectedEffects.Count(e => e == request.Target.EffectId) >= 3 && _constraints.RequiredTier == 3)
            return request.RemainingSkirts == 0 && _constraints.TerminalMaterialsSatisfied(brew.UsedComponents.Where(i => i.IsIngredient).ToDictionary(i => i.Id, i => i.Count)) ?
                Outcome(SolverStatus.Tier3Reached, "本锅已经收集该三级药效，且用料必须条件已满足。") :
                Outcome(SolverStatus.Unsupported, "药效已三级，但必选用料尚未满足；暂不为已收集目标规划补料。");
        if (request.Target.Discovery == EffectDiscovery.Collected) return Outcome(SolverStatus.KnownImpossible, "本锅已收集此药效，无法在同一地图点补升等级；请换一锅。");
        if (brew.CollectedEffects.Count >= 5) return Outcome(SolverStatus.Unsupported, "不规划挤出旧药效槽；请使用至少有一个空槽的锅。");
        var remainingSlots = TargetTierPolicy.RemainingSlots(brew.CollectedEffects.Count);
        var requestedCap = TargetTierPolicy.NormalizeCap(request.MaxTargetTier);
        if (_constraints.MandatoryTier.HasValue && requestedCap < _constraints.MandatoryTier.Value)
            return Outcome(SolverStatus.Unsupported, "当前目标等级上限（" + TargetTierPolicy.Label(requestedCap) + "）低于顾客强制要求的 " +
                PlanSummary.Grade(_constraints.MandatoryTier.Value) + " 级；请提高药效等级或点击「取消筛选」。");
        _goalTier = TargetTierPolicy.GoalTier(_constraints.RequiredTier, requestedCap);
        _maxAllowedTier = Math.Min(_goalTier, remainingSlots);
        if (brew.Heat > 0.001f) return Outcome(SolverStatus.Unsupported, "请先等待锅完全冷却后再求解。");
        if (brew.MortarIngredientId.Length > 0) return Outcome(SolverStatus.Unsupported, "请先清空研钵或将研钵材料放回背包，再求解。");

        _spatial = request.World.SpatialIndex;
        var initialCheck = new BrewingSimulator(request.World.Map, request.World.Physics, cancellation, allowVortex: true, spatialIndex: _spatial);
        if (!initialCheck.InitialPositionAllowed(brew.Position))
            return Outcome(SolverStatus.Unsupported, "药瓶位于保守力场/边界模型之外，请先回到地图内部。");

        _profiles = request.World.Ingredients.Select(d => new { Definition = d,
            Stock = request.Snapshot.Inventory.FirstOrDefault(i => i.Id == d.Id)?.Count ?? 0 })
            .Where(p => p.Stock > 0 && !_constraints.Forbidden(p.Definition.Id) &&
                (_options.IngredientFamily == null || p.Definition.Id == _options.IngredientFamily))
            .Select(p => Profile.For(p.Definition, p.Stock)).ToArray();
        _lowVariety = _profiles.Length <= 2 || (_constraints.MaxIngredientTypes.HasValue && _constraints.MaxIngredientTypes.Value <= 2);
        _nativeCacheCorrections = _profiles.Count(p => p.HasCacheDifference);
        _diagnostics.Templates = _profiles.Sum(p => p.Templates.Count);
        var reaches = _profiles.Select(p => p.Full.Points.Max(pt => pt.Length)).Where(r => r > 0.1f).OrderBy(r => r).ToArray();
        _distancePerIngredient = reaches.Length > 0 ? Math.Max(1, reaches[^1]) : 4;
        _minimumAddedCost = _profiles.Length == 0 ? 1 : _profiles.Min(p => _prices.Price(p.Definition.Id));
        _priceScale = Math.Max(0.01, _profiles.Where(p => _prices.Price(p.Definition.Id) > 0).Select(p => _prices.Price(p.Definition.Id)).DefaultIfEmpty(1).Min());
        {
            var minRate = _profiles.Select(p => new { Price = Math.Max(0, _prices.Price(p.Definition.Id)), Reach = p.Full.Points.Max(pt => pt.Length) })
                .Where(x => x.Reach > 0.1f)
                .Select(x => x.Price / x.Reach)
                .DefaultIfEmpty(_minimumAddedCost)
                .Min();
            _goldPerDistance = (float)(minRate / _priceScale);
        }
        _costPerDistance = _optimization == OptimizationMode.CountFirst ? 1f / _distancePerIngredient : _goldPerDistance;
        var baseToTarget = request.Target.Position - request.World.BasePosition;
        _radialTargetDistance = baseToTarget.Length;
        if (_radialTargetDistance > 0.001f)
        {
            _radialDir = baseToTarget / _radialTargetDistance;
            var radialList = new List<(int Index, float Reach, double UnitCost)>();
            for (var i = 0; i < _profiles.Length; i++)
            {
                var reach = 0f;
                foreach (var pt in _profiles[i].Full.Points) reach = Math.Max(reach, Point2.Dot(pt, _radialDir));
                if (reach <= 0.05f) continue;
                var cost = Math.Max(0, _prices.Price(_profiles[i].Definition.Id));
                radialList.Add((i, reach, cost / reach));
            }
            radialList.Sort((a, b) => a.UnitCost.CompareTo(b.UnitCost));
            _radialProfiles = radialList.ToArray();
            _radialCountProfiles = radialList.Select(p => (p.Index, p.Reach, UnitCost: 1.0 / p.Reach)).OrderBy(p => p.UnitCost).ToArray();
        }
        else
        {
            _radialDir = default;
            _radialProfiles = Array.Empty<(int, float, double)>();
            _radialCountProfiles = Array.Empty<(int, float, double)>();
        }

        var salts = request.World.Salts;
        _sunStock = salts.SunId.Length > 0 ? request.Snapshot.Inventory.FirstOrDefault(i => i.Id == salts.SunId)?.Count ?? 0 : 0;
        _moonStock = salts.MoonId.Length > 0 ? request.Snapshot.Inventory.FirstOrDefault(i => i.Id == salts.MoonId)?.Count ?? 0 : 0;
        _hasUnmodeledSalts = request.Snapshot.Inventory.Any(i => !i.IsIngredient && i.Category == "Salt" && i.Count > 0 &&
            i.Id != salts.SunId && i.Id != salts.MoonId);

        var initialPending = new List<PendingSegment>(request.PendingSegments);
        var root = new Node
        {
            Position = brew.Position, Angle = brew.Angle, Health = brew.Health, Minimum = brew.Health,
            SingleKind=_options.Lane==SearchLane.SingleKind&&_constraints.MaxIngredientTypes==1,
            Pending = initialPending, Stock = new PackedInventory(_profiles.Select(p => p.Stock).ToArray()),
            Used = new IngredientUsage(brew.UsedComponents.Where(i => i.IsIngredient).ToDictionary(i => i.Id, i => i.Count, StringComparer.Ordinal),_profiles.Select(p=>p.Definition.Id).ToArray())
        };
        _root = root;
        _simulator = initialCheck;
        foreach (var id in _constraints.RequiredIngredients)
            if (!root.Used.ContainsKey(id) && !_profiles.Any(p => p.Definition.Id == id))
                return request.Snapshot.Inventory.Any(i => i.Id == id && i.Count > 0) && !_constraints.Forbidden(id) ?
                    Outcome(SolverStatus.Unsupported, "必选/主要材料未被当前地图快照收录：" + id) :
                    Outcome(SolverStatus.KnownImpossible, "必选/主要材料库存缺失或被另一必须条件禁用：" + id);

        var tryVortexPass = request.AllowVortex && request.World.Map.Vortexes.Count > 0 && _options.BudgetSeconds > 0;
        // A single weak/swamp-only path has no route choice; pure crystal flights ignore
        // bone walls. Their full physics still runs, but a ground-routing field adds no guidance.
        var needsField = _profiles.Any(p => !p.Definition.IsTeleportation) && request.World.Map.Zones.Any(z =>
            z.Kind == ZoneKind.Strong || z.Kind == ZoneKind.Excluded || z.Kind == ZoneKind.ForcefieldEdge ||
            z.Kind == ZoneKind.Weak && _diagnostics.Templates > 7);
        var broadClearance = _options.Lane == SearchLane.Clearance && needsField;
        if (_options.Guidance is { } guidance && !broadClearance)
        {
            _regularPotential = guidance.Walk;
            _vortexPotential = guidance.Portals;
            _potential = request.AllowVortex ? _vortexPotential ?? _regularPotential : _regularPotential;
            _diagnostics.PotentialCells = _potential.CellCount;
            _diagnostics.PotentialSeeds = _potential.SeedCount;
            _diagnostics.PotentialComplete = _potential.Complete;
            _diagnostics.PotentialCacheHit = true;
        }
        else if (_options.BudgetSeconds > 0 && needsField)
        {
            var potentialStart = _watch.Elapsed.TotalSeconds;
            var preparationEnd = Math.Min(_options.BudgetSeconds * 0.25, _watch.Elapsed.TotalSeconds + 0.35);
            var grid = ObstaclePotentialCache.GetOrBuildGrid(request.World, broadClearance);

            ObstaclePotential ResolveField(bool allowVortex)
            {
                var cached = ObstaclePotentialCache.Find(request, allowVortex, broadClearance);
                if (cached != null)
                {
                    _diagnostics.PotentialCacheHit = true;
                    return cached;
                }
                var jumpCost = 0f;
                var jump = broadClearance ? null : CheapestCrystalJump(out jumpCost);
                var built = ObstaclePotential.Build(request.World.Map, request.World.Physics, brew.Position, request.Target.Position,
                    request.World.BasePosition, _spatial, !allowVortex, Check, () => _watch.Elapsed.TotalSeconds >= preparationEnd, grid, jump, jumpCost);
                ObstaclePotentialCache.Store(request, built, allowVortex, broadClearance);
                return built;
            }

            _regularPotential = ResolveField(false);
            if (tryVortexPass && _watch.Elapsed.TotalSeconds < preparationEnd) _vortexPotential = ResolveField(true);
            _potential = _regularPotential;
            var diagField = _regularPotential;
            _diagnostics.PotentialMilliseconds = (_watch.Elapsed.TotalSeconds - potentialStart) * 1000;
            _diagnostics.PotentialCells = diagField.CellCount;
            _diagnostics.PotentialSeeds = diagField.SeedCount;
            _diagnostics.PotentialComplete = diagField.Complete;
        }
        RunStagedSearch(root);

        return Finish(root);
    }

    public SearchOutcome Continue(SearchOptions? options = null, CancellationToken cancellation = default,
        SearchRevision? revision = null, long expectedRevision = 0)
    {
        if (_root == null) throw new InvalidOperationException("No retained search context.");
        _diagnostics.ResumedSlices++;
        _light.FamilyProbed = false; _heavy.FamilyProbed = false;
        _options = (options ?? _options).ForSkirts(_request); _cancellation = cancellation; _revision = revision; _expectedRevision = expectedRevision;
        _timedOut = false; _sliceStart = _watch.Elapsed.TotalSeconds; _watch.Start(); Check();
        var end = _sliceStart + _options.BudgetSeconds; _sliceEnd = end;
        PrepareContinuation();
        var tryVortexPass = _request.AllowVortex && _request.World.Map.Vortexes.Count > 0;
        if (tryVortexPass && _vortexPotential == null)
        {
            var grid = ObstaclePotentialCache.GetOrBuildGrid(_request.World);
            var prepEnd = Math.Min(end, _watch.Elapsed.TotalSeconds + 0.2);
            _vortexPotential = ObstaclePotentialCache.Find(_request, true) ??
                ObstaclePotential.Build(_request.World.Map, _request.World.Physics, _request.Snapshot.Brew!.Position, _request.Target.Position,
                    _request.World.BasePosition, _spatial, false, Check, () => _watch.Elapsed.TotalSeconds >= prepEnd, grid);
            ObstaclePotentialCache.Store(_request, _vortexPotential, true);
        }
        RunStagedSearch(_root);

        return Finish(_root);
    }

    private SearchOutcome Finish(Node root)
    {
        Check();
        var brew = _request.Snapshot.Brew!; var request = _request;
        RefineOrdinaryOrder();
        CertifyCandidates();
        if (HasGoalCandidate())
            return Outcome(_goalTier == 3 ? SolverStatus.Tier3PlanReady : SolverStatus.OrderPlanReady,
                "Anytime Hybrid A* 已找到符合必须条件的方案；有限预算和网格分桶不保证全局最少。候选仍须主线程曲线复核。");

        var rotationPossible = CanUseRotationSalts() && (_sunStock > 0 || _moonStock > 0);
        var minArcAngle = MinimumAngleOnPourArc(brew.Angle, request.World.BaseAngle, request.Target.Rotation);
        var angleBoundary = !rotationPossible && _maxAllowedTier >= 2 &&
            (_maxAllowedTier == 3
                ? request.World.Tiers.RawPower(0, minArcAngle) < 1
                : request.World.Tiers.RawPower(0, minArcAngle) < request.World.Tiers.Middle);
        if (_candidates.Count > 0)
            return Outcome(SolverStatus.BudgetExhaustedFallback,
                PlanSummary.Describe(_candidates[0].Plan) + "；继续搜索可尝试更高等级。" +
                (angleBoundary ? " 当前角度限制三级，需要旋转盐或漩涡。" : ""));

        if (_profiles.Length == 0 && root.Pending.Count == 0 && !rotationPossible)
        {
            if (_hasUnmodeledSalts)
                return Outcome(SolverStatus.Unsupported, "当前普通/晶体材料均不可用，但背包中仍有未建模盐种（如生命/虚空/贤者盐）；暂无法证明全库存无解。");
            if (request.World.Map.Vortexes.Count > 0 && !request.AllowVortex)
                return Outcome(SolverStatus.BudgetExhausted, "避漩涡模式下可用材料为空；可尝试开启“允许利用漩涡”或补充材料。");
            if (NearestPourPoint(brew.Position).DistanceTo(request.Target.Position) > request.ContactRadius + request.World.Physics.Offset.Length)
                return Outcome(SolverStatus.KnownImpossible, "可用材料库存为空，现有位置及直线倒基底无法接触目标；需要" + TargetDirection() + "方向的材料。");
            return Outcome(SolverStatus.BudgetExhausted, "当前只剩倒基底动作；有限终端采样尚未找到安全的目标等级，不能据此证明无解。");
        }
        if (angleBoundary)
        {
            if (!_request.AllowRotationSalts && !_constraints.ForbidsSalts && (_sunStock > 0 || _moonStock > 0))
                return Outcome(SolverStatus.Unsupported, "目标角度不在倒基底可达范围，且当前已关闭“允许使用旋转盐”；可开启旋转盐开关后重算。");
            if (_hasUnmodeledSalts)
                return Outcome(SolverStatus.Unsupported, "目标角度不在倒基底可达范围，背包含未建模盐种（如贤者盐），暂不判定全库存无解。");
            return Outcome(SolverStatus.Unsupported, "目标角度不在当前角度→基底角度的倒水可达范围，且缺少可用的太阳盐/月亮盐库存。");
        }
        var vortexHint = request.World.Map.Vortexes.Count > 0 && !request.AllowVortex ? "（当前为避漩涡模式，可勾选“允许利用漩涡”扩展搜索）" : "";
        return Outcome(SolverStatus.BudgetExhausted, (_memory.Full ? "已达到搜索状态内存预算；" : _timedOut ? "时间预算已用尽；" : "已到本轮节点/材料上限；") +
            "尚未找到可行方案，不代表库存无解。" + vortexHint + " 最接近目标射线误差 " +
            (_bestProjection < float.PositiveInfinity ? _bestProjection.ToString("F2", CultureInfo.InvariantCulture) : "—") +
            "；可继续搜索或补充" + TargetDirection() + "方向/绕行材料。");
    }

    private void RunSearchPass(Node root, Frontier frontier, bool enhanced, double deadlineSeconds, bool stopOnFirstGoal = false)
    {
        SelectFrontier(frontier, enhanced);

        if (_constraints.MaxIngredientTypes != 1 && !_frontier.FeasibleProbed &&
            deadlineSeconds - _watch.Elapsed.TotalSeconds > 0.15 &&
            (_profiles.Any(p => p.Definition.IsTeleportation) || !_request.World.Physics.InstantRegeneration ||
             GuidanceDistance(root.Position) > _distancePerIngredient * 1.3f))
        {
            _frontier.FeasibleProbed = true;
            ProbeFeasibleUpperBound(root, deadlineSeconds, stopOnFirstGoal);
            SelectFrontier(frontier, enhanced);
        }
        if (stopOnFirstGoal && HasGoalCandidate()) return;

        ProbeMaterialFamilies(root, deadlineSeconds);
        if (!_frontier.Initialized)
        {
            _frontier.Initialized = true; Offer(root.Copy());
            if (enhanced) foreach (var seed in _queuedSeeds) Offer(seed.State.Copy());
        }
        if (_frontier.RestoredSlice != _diagnostics.ResumedSlices)
        {
        _frontier.RestoredSlice = _diagnostics.ResumedSlices;
        for (var i = _frontier.Deferred.Count - 1; i >= 0; i--)
        {
            var n = _frontier.Deferred[i];
            if (n.Retired) { _frontier.Deferred.RemoveAt(i); continue; }
            if (n.Cost > _options.MaxIngredients || BoundCost(n) > BestGoalCost() || n.Stage >= 7 &&
                (n.Cost >= _options.MaxIngredients || BoundCost(n) + MinimumActionCost() > BestGoalCost())) continue;
            _frontier.Deferred.RemoveAt(i);
            if (n.Offered) _open.Push(n, ContinuationPriority(n), n.RawCost); else Offer(n);
        }
        }
        var firstFamiliesWithoutGoal = !enhanced && !_heavy.Initialized && _constraints.MaxIngredientTypes == 1 &&
            _frontier.Families != null && _frontier.FamilyRounds >= _frontier.Families.Count && !HasGoalCandidate();
        RunFrontierLoop(firstFamiliesWithoutGoal ? Math.Min(deadlineSeconds, _watch.Elapsed.TotalSeconds + 0.02) : deadlineSeconds,
            allowWeightDrop: true, stopOnFirstGoal: stopOnFirstGoal);
    }

    private void ProbeFeasibleUpperBound(Node root, double passDeadlineSeconds, bool firstFeasibleOnly = false)
    {
        // A stage/quantum deadline caps the work; it must not apply the budget fraction
        // a second time and halve the original lightweight feasibility rollout again.
        // A CountFirst bootstrap owns the already allocated lightweight phase until
        // its first feasible route; a short nested timer must not preempt that work
        // just before the last material. Normal price improvement retains its slice.
        var probeEnd = firstFeasibleOnly ? passDeadlineSeconds :
            Math.Min(passDeadlineSeconds, _watch.Elapsed.TotalSeconds + Math.Min(0.28, _options.BudgetSeconds * 0.18));
        if (probeEnd <= _watch.Elapsed.TotalSeconds + 0.01) return;

        var savedOpt = _optimization;
        var savedRate = _costPerDistance;
        var savedFrontier = _frontier;
        var savedOpen = _open;
        var savedBuckets = _buckets;
        var savedWeight = _weight;
        var exploredFrontiers = new List<Frontier>();

        try
        {
            var probeFrontier = new Frontier { Weight = 2.2f, Initialized = true, FeasibleProbed = true };
            exploredFrontiers.Add(probeFrontier);
            // A cheap feasibility lane must not be disabled by an expensive queued seed.
            // With an upper bound already present, retain the user's objective instead of
            // imposing that seed's material count as a cap on cheaper multi-material routes.
            var improvingGoal = HasGoalCandidate();
            if (improvingGoal) _diagnostics.ImprovementProbes++;
            _optimization = improvingGoal ? savedOpt : OptimizationMode.CountFirst;
            _costPerDistance = _optimization == OptimizationMode.CountFirst ? 1f / _distancePerIngredient : _goldPerDistance;
            _frontier = probeFrontier;
            _open = probeFrontier.Open;
            _buckets = probeFrontier.Buckets;
            _weight = 2.2f;
            _passDeadlineSeconds = probeEnd;
            Offer(root.Copy());
            if (!improvingGoal) foreach (var seed in _queuedSeeds) Offer(seed.State.Copy());
            if (improvingGoal && _optimization == OptimizationMode.CostFirst &&
                _profiles.Any(p => !p.Definition.IsTeleportation) && _profiles.Any(p => p.Definition.IsTeleportation))
            {
                _ordinaryProbe = true;
                RunFrontierLoop(_watch.Elapsed.TotalSeconds + (probeEnd - _watch.Elapsed.TotalSeconds) * 0.5,
                    allowWeightDrop: false, stopOnFirstGoal: true);
                _ordinaryProbe = false;
                probeFrontier = new Frontier { Weight = 2.2f, Initialized = true, FeasibleProbed = true };
                exploredFrontiers.Add(probeFrontier);
                _frontier = probeFrontier; _open = probeFrontier.Open; _buckets = probeFrontier.Buckets;
                _passDeadlineSeconds = probeEnd; Offer(root.Copy());
                foreach (var seed in _queuedSeeds) Offer(seed.State.Copy());
            }
            RunFrontierLoop(probeEnd, allowWeightDrop: false, stopOnFirstGoal: true);
        }
        catch (BudgetEndedException) { }
        finally
        {
            _optimization = savedOpt;
            _ordinaryProbe = false;
            _costPerDistance = savedRate;
            _frontier = savedFrontier;
            _open = savedOpen;
            _buckets = savedBuckets;
            _weight = savedWeight;
            _passDeadlineSeconds = passDeadlineSeconds;
            _timedOut = false;
            // An interrupted rollout is useful work, not just a possible terminal answer.
            // Reprice its live frontier under the main objective, preserving the complete
            // physical state and inventory rather than restarting all long routes at root.
            foreach (var explored in exploredFrontiers)
                foreach (var bucket in explored.Buckets.Values)
                    foreach (var node in bucket)
                        if (!node.Retired && !node.Expanded && node.Cost > 0)
                        { Offer(CopyForResume(node)); _diagnostics.TransferredProbeStates++; }
        }
    }

    private void RunFrontierLoop(double deadlineSeconds, bool allowWeightDrop, bool stopOnFirstGoal)
    {
        _passDeadlineSeconds = deadlineSeconds;
        var startTime = _sliceStart;
        var duration = Math.Max(0.001, SearchDeadline(_sliceEnd) - startTime);
        var initialGoalCost = BestGoalCost();
        try
        {
            if (allowWeightDrop && _frontier == _light && !_frontier.LandmarkProbed)
                ProbeLandmarkRoute(_root!);
            else if (allowWeightDrop && _frontier == _heavy && !_frontier.LandmarkProbed)
                _frontier.LandmarkProbed = true;

            while (!_memory.Full && (_frontier.Suspended != null || _open.Count > 0 || _frontier.Overflow.Count > 0 || _frontier.Adjustments.Count > 0))
            {
                if (stopOnFirstGoal && BestGoalCost() < initialGoalCost) break;
                CheckBudget();
                if (_open.Count < _options.MaxOpenStates / 2)
                    while (_open.Count < _options.MaxOpenStates / 2 && _frontier.Overflow.TryPop(out var delayed, out _))
                        if (!delayed.Retired && !delayed.Expanded) _open.Push(delayed, Priority(delayed), delayed.RawCost);
                var node = _frontier.Suspended;
                if (node == null)
                {
                    var adjustmentTurn = _frontier.Adjustments.Count > 0 && (++_frontier.PopCursor % 4 == 0 || _open.Count == 0);
                    if (adjustmentTurn) _frontier.Adjustments.TryPop(out node, out _);
                    else if (!_open.TryPop(out node, out _)) break;
                }
                if (node.Retired || node.Expanded) { _frontier.Suspended = null; continue; }
                _frontier.Suspended = node;
                if (allowWeightDrop)
                {
                    var elapsed = (_watch.Elapsed.TotalSeconds - startTime) / duration;
                    var desiredWeight = elapsed > 0.72 ?
                        SearchPolicy.FinalWeight : _candidates.Count > 0 || elapsed > 0.38 ? SearchPolicy.ImprovementWeight : SearchPolicy.InitialWeight;
                    if (desiredWeight < _weight)
                    {
                        _weight = desiredWeight; _diagnostics.WeightChanges++;
                        ResortOpenActions();
                        _open.Rebuild(ContinuationPriority, n => !n.Retired && !n.Expanded);
                        _frontier.Adjustments.Rebuild(ContinuationPriority, n => !n.Retired && !n.Expanded);
                    }
                }
                if (node.Stage == 0)
                {
                    if (!node.Counted) { node.Counted = true; _diagnostics.ExpandedNodes++;
                        if (_enhancedActions) _diagnostics.EnhancedExpandedNodes++; else _diagnostics.LightExpandedNodes++;
                        _depth = Math.Max(_depth, node.Cost); }
                    Evaluate(node); node.Stage++;
                    _actionResults.Clear();
                    try { TryCapture(node); }
                    finally { foreach(var captured in _actionResults)Offer(captured);_actionResults.Clear(); }
                }
                if (BoundCost(node) > BestGoalCost() || ExceedsGoldBound(node.RawCost, node.Cost)) { _frontier.Deferred.Add(node); _frontier.Suspended = null; continue; }
                // Each stage commits independently. A budget interrupt keeps the current stage
                // suspended; its valid children are offered in finally before resuming next slice.
                _actionResults.Clear();
                try
                {
                    switch (node.Stage)
                    {
                        case 1:
                            // Resolve a selected shortcut/queued rotation before a possibly
                            // long stir; otherwise a short quantum can repeatedly restart
                            // stirring the very tail that the vortex was meant to bypass.
                            if (_vortexActive && ShouldTryFullVortex(node))
                            { var vortex = TryVortexNode(node); if (vortex != null) { Evaluate(vortex); _actionResults.Add(vortex); } }
                            ExpandIntermediateRotations(node, _actionResults);
                            ExpandHeatPulses(node,_actionResults);
                            node.Stage++; break;
                        case 2:
                            if (node.Pending.Count > 0)
                            {
                                var progressed = node.Pending[0].IsTeleportation ? TeleportPendingFront(node) :
                                    TravelNormalSegment(node, node.Pending[0].Path, null, 0, node.Pending.GetRange(1, node.Pending.Count - 1), _actionResults);
                                if (progressed != null) { progressed.ZeroDepth = 0; _actionResults.Add(progressed); }
                            }
                            node.Stage++; break;
                        case 3: case 4: case 5: case 6:
                            node.PourStops ??= GeometricPourStops(node);
                            if(node.PourCursor<node.PourStops.Length)
                            {
                                var fraction=node.PourStops[node.PourCursor++];
                                var atBase=node.Position.DistanceTo(_request.World.BasePosition)<.0001f;
                                var angle=Math.Abs(TierRules.DeltaAngle(node.Angle,_request.World.BaseAngle));
                                var poured=PourNode(node,atBase?1:fraction,
                                    atBase&&_request.World.PourDegreesPerUnit>0?angle*fraction/_request.World.PourDegreesPerUnit:0);
                                if(poured!=null){poured.ZeroDepth=node.ZeroDepth+1;_actionResults.Add(poured);}
                            }
                            else node.Stage=7;
                            break;
                        default:
                            if (node.Cost >= _options.MaxIngredients ||
                                _planOptimization == OptimizationMode.CountFirst &&
                                _options.SharedPool?.HasShorterGoal(_goalTier, node.Cost + 1, _request.AllowVortex) == true)
                            { _frontier.Deferred.Add(node); _frontier.Suspended = null; continue; }
                            if (BoundCost(node) + MinimumActionCost() > BestGoalCost()) { _frontier.Deferred.Add(node); _frontier.Suspended = null; continue; }
                            if (node.Actions == null)
                            {
                                var actions = RankActions(node);
                                if (!_memory.Admit(32L * actions.Length)) throw new BudgetEndedException();
                                node.Actions = actions;
                            }
                            var batch = _lowVariety ? 6 : 3;
                            var end = Math.Min(node.Actions.Length, node.ActionCursor + batch);
                            while (node.ActionCursor < end)
                            {
                                CheckBudget(); var action = node.Actions[node.ActionCursor]; var profile = _profiles[action.Index];
                                if (action.Kind == 2) ExpandCrystal(node, action.Index, profile, _actionResults);
                                else if (action.Kind == 3)
                                {
                                    var queued = QueueIngredient(node, action.Index, profile, action.Grind);
                                    if (queued != null) _actionResults.Add(queued);
                                }
                                else
                                {
                                    var prepared = FlushTeleportSegments(node);
                                    if (prepared != null)
                                    {
                                        if (action.Kind == 1) PolishLastMaterials(prepared, action.Index, profile, _actionResults);
                                        else
                                        {
                                            var moved = ExpandNormalAt(prepared, action.Index, profile, action.Grind, _actionResults);
                                            if (moved != null) _actionResults.Add(moved);
                                        }
                                    }
                                }
                                node.ActionCursor++;
                            }
                            if (node.ActionCursor >= node.Actions.Length) { node.Actions = null; node.Expanded = true; }
                            else _open.Push(node, ContinuationPriority(node), node.RawCost);
                            break;
                    }
                }
                finally { foreach (var addition in _actionResults) Offer(addition); _actionResults.Clear(); }
                if (node.Expanded || node.Stage >= 7 && node.Actions != null) _frontier.Suspended = null;
            }
        }
        catch (BudgetEndedException) { _timedOut = true; }
        catch (OperationCanceledException) { _watch.Stop(); throw; }
        finally { _frontier.Weight = _weight; }
    }

    private double BestGoalCost()
    {
        var best = double.PositiveInfinity;
        foreach (var c in _candidates) if (c.Plan.MeetsOrder && c.Plan.PredictedTier == _goalTier)
            best = Math.Min(best, (_optimization == OptimizationMode.CountFirst ? c.Plan.IngredientCount + (_planOptimization == OptimizationMode.CostFirst ? PlanSaltCost(c.Plan) / _priceScale : 0) : c.Plan.MaterialCost?.Added ?? c.Plan.IngredientCount) +
                (c.Plan.MaterialCost?.Complete != true && _certified.TryGetValue(c, out var proof) && proof.Plan.GrindCertificate?.HasNarrowStep == true ? Math.Max(MinimumActionCost(), _priceScale) : 0));
        return best;
    }
    private double BoundCost(Node node) => _optimization == OptimizationMode.CountFirst ?
        node.Cost + (_planOptimization == OptimizationMode.CostFirst ? node.SaltCost / _priceScale : 0) : node.RawCost;
    private double MinimumActionCost() => _optimization == OptimizationMode.CountFirst ? 1 : _minimumAddedCost;
    private float Objective(Node node) => _optimization == OptimizationMode.CountFirst ? (float)BoundCost(node) :
        (float)((node.RawCost + (node.ProtectedCost - node.RawCost) * 0.01) / _priceScale);
    private bool HasGoalCandidate() => !double.IsPositiveInfinity(BestGoalCost());
    private float Priority(Node node) => node.G + _weight * node.H;
    private void Offer(Node node)
    {
        if (_memory.Full) return;
        _diagnostics.GeneratedNodes++;
        if (node.Cost > _options.MaxIngredients || ExceedsGoldBound(node.RawCost, node.Cost) || HasGoalCandidate() && BoundCost(node) > BestGoalCost())
        { if (Admit(node)) _frontier.Deferred.Add(node); return; }
        node.G = Objective(node) +
            (node.Distance + node.Pending.Sum(p => p.Path.Length)) * 0.003f + node.Pending.Count * 0.02f + node.VortexCount * 0.08f +
            SearchPolicy.SafetyPreference(node.Minimum, _request.World.Physics.PreferredSafeHealth);
        node.H = Rank(node);
        var fineGrid = _lowVariety && node.Cost >= 2;
        var key = new StateKey(node, fineGrid);
        if (!_buckets.TryGetValue(key, out var bucket))
        {
            if (!Admit(node)) return;
            _buckets[key] = bucket = new List<Node>();
        }
        if (bucket.Exists(existing => !existing.Retired && Dominates(existing, node, fineGrid))) { _diagnostics.DeduplicatedNodes++; return; }
        if (!Admit(node)) return;
        foreach (var existing in bucket) if (Dominates(node, existing, fineGrid)) existing.Retired = true;
        bucket.RemoveAll(n => n.Retired);
        var bucketCap = _lowVariety ? Math.Max(_options.BucketCapacity * 2, 16) : _options.BucketCapacity;
        if (bucket.Count >= bucketCap)
        {
            // Keep inventory diversity; stocks of mandatory materials are already separated by
            // the exact constraint signature. Other stock vectors compete only within this cell.
            var worst = bucket[0];
            for (var i = 1; i < bucket.Count; i++) if (Priority(bucket[i]) > Priority(worst)) worst = bucket[i];
            if (Priority(worst) <= Priority(node)) { _diagnostics.DeduplicatedNodes++; return; }
            worst.Retired = true; bucket.Remove(worst);
        }
        bucket.Add(node);
        node.Offered = true;
        // Keep new grammar branches resumable without replacing every ordinary-route
        // expansion. A queued/partial path gives optimistic endpoint progress before its
        // next physical action; it must not monopolize the frontier on that estimate alone.
        // Single-kind/low-variety and existing-pot takeover keep their full action budget.
        var broadQuery = !_lowVariety && _request.PendingSegments.Count == 0;
        var atVortexEntry = _vortexActive && _simulator.TouchingVortex(node.Position, node.Angle) != null;
        var newGrammarTail = _enhancedActions && broadQuery && node.Pending.Count > 0 && !atVortexEntry;
        var baseAdjustment = node.ZeroDepth > 0 && node.Steps.Count > 0 && node.Steps[^1].Action == RecipeAction.Pour &&
            (_enhancedActions ? node.ZeroDepth > 1 || broadQuery && node.Pending.Count == 0 && !atVortexEntry : node.ZeroDepth >= 4);
        if (newGrammarTail || baseAdjustment)
        {
            _frontier.Adjustments.Push(node, Priority(node), node.RawCost); return;
        }
        if (_open.Count >= _options.MaxOpenStates && _diagnostics.GeneratedNodes - _frontier.LastCompaction > 1024)
        {
            _open.Rebuild(ContinuationPriority, n => !n.Retired && !n.Expanded); _frontier.LastCompaction = _diagnostics.GeneratedNodes;
        }
        if (_open.Count >= _options.MaxOpenStates)
        {
            if (_frontier.Overflow.Count < _options.MaxOpenStates) _frontier.Overflow.Push(node, Priority(node), node.RawCost);
            else node.Retired = true;
            return;
        }
        _open.Push(node, Priority(node), node.RawCost); _diagnostics.OpenHighWater = Math.Max(_diagnostics.OpenHighWater, _open.Count);
    }

    private static bool Dominates(Node a, Node b, bool fineGrid = false)
    {
        var minDist = fineGrid ? 0.04f : 0.08f;
        if (a.RawCost > b.RawCost + 0.000001 || a.G > b.G + 0.00001f || a.Health < b.Health || a.SunUsed > b.SunUsed || a.MoonUsed > b.MoonUsed ||
            a.Position.DistanceTo(b.Position) >= minDist || Math.Abs(TierRules.DeltaAngle(a.Angle, b.Angle)) >= 1 || a.Pending.Count != b.Pending.Count) return false;
        for (var i = 0; i < a.Stock.Length; i++) if (a.Stock[i] < b.Stock[i]) return false;
        for (var i = 0; i < a.Pending.Count; i++) if (a.Pending[i].IsTeleportation != b.Pending[i].IsTeleportation ||
            a.Pending[i].Path.Signature != b.Pending[i].Path.Signature) return false;
        // Hashes select buckets only. Exact counts preserve mandatory/main ingredient constraints.
        if (a.Used.Count != b.Used.Count) return false;
        foreach (var item in a.Used) if (!b.Used.TryGetValue(item.Key, out var count) || count != item.Value) return false;
        return true;
    }

    private float RadialLowerBound(Point2 position, PackedInventory stock, float pendingMaxRadial, int decrementIndex = -1)
    {
        var profiles = _optimization == OptimizationMode.CountFirst ? _radialCountProfiles : _radialProfiles;
        if (_vortexActive || _radialTargetDistance <= 0.001f || profiles.Length == 0) return 0f;
        var effectiveRadius = _request.ContactRadius + _request.World.Physics.Offset.Length;
        var currentProj = Math.Max(0f, Math.Max(Point2.Dot(position - _request.World.BasePosition, _radialDir), pendingMaxRadial));
        var needed = _radialTargetDistance - effectiveRadius - currentProj;
        if (needed <= 0) return 0f;
        var remaining = needed;
        var cost = 0.0;
        for (var i = 0; i < profiles.Length && remaining > 0; i++)
        {
            var entry = profiles[i];
            var count = stock[entry.Index] - (entry.Index == decrementIndex ? 1 : 0);
            if (count <= 0) continue;
            var take = Math.Min(remaining, count * entry.Reach);
            cost += take * entry.UnitCost;
            remaining -= take;
        }
        if (remaining > 0)
            cost += remaining * (profiles[^1].UnitCost * 4.0 + _costPerDistance * _priceScale);
        return (float)(_optimization == OptimizationMode.CountFirst ? cost : cost / _priceScale);
    }

    private float EstimateDistanceH(Point2 future, PackedInventory stock, int vortexCount, float pendingMaxRadial = float.NegativeInfinity, int decrementIndex = -1)
    {
        var distance = GuidanceDistance(future);
        var isoH = distance * _costPerDistance;
        var radialH = RadialLowerBound(future, stock, pendingMaxRadial, decrementIndex);
        var distH = Math.Max(isoH, radialH);
        if (radialH > isoH && _radialTargetDistance > 0.001f)
        {
            var effectiveRadius = _request.ContactRadius + _request.World.Physics.Offset.Length;
            var currentProj = Math.Max(0f, Math.Max(Point2.Dot(future - _request.World.BasePosition, _radialDir), pendingMaxRadial));
            var radialNeed = Math.Max(0f, _radialTargetDistance - effectiveRadius - currentProj);
            distH += Math.Min(0.05f, Math.Max(0f, distance - radialNeed) * 0.005f);
        }
        return distH;
    }

    private float PendingMaxRadial(Node node)
    {
        if (node.Pending.Count == 0 || _radialTargetDistance <= 0.001f) return float.NegativeInfinity;
        var best = Point2.Dot(node.Position - _request.World.BasePosition, _radialDir);
        var offset = node.Position;
        foreach (var segment in node.Pending)
        {
            foreach (var pt in segment.Path.Points)
                best = Math.Max(best, Point2.Dot(offset + pt - _request.World.BasePosition, _radialDir));
            offset += segment.Path.End;
        }
        return best;
    }

    private float Rank(Node node)
    {
        var future = node.Position;
        foreach (var segment in node.Pending) future += segment.Path.End;
        var distH = EstimateDistanceH(future, node.Stock, node.VortexCount, PendingMaxRadial(node));
        if (_vortexActive && node.Pending.Count > 0 && !node.PendingBlocked)
            distH = Math.Min(distH, PendingGuidance(node, node.Position) * _costPerDistance + .04f);
        // A stopped prefix of a failed sweep cannot claim the unreachable tail endpoint
        // as its current progress. Translation/rotation reopens that geometric question.
        if (node.PendingBlocked) distH = Math.Max(distH, EstimateDistanceH(node.Position, node.Stock, node.VortexCount));
        if (node.Family >= 0)
        {
            var family = _profiles[node.Family];
            var reach = MaximumReach(family);
            var unit = _optimization == OptimizationMode.CountFirst ? 1f : (float)(_prices.Price(family.Definition.Id) / _priceScale);
            var familyDistance = GuidanceDistance(future);
            if (node.PendingBlocked) familyDistance = Math.Max(familyDistance, GuidanceDistance(node.Position));
            distH = familyDistance * unit / Math.Max(1, reach);
            if(!_vortexActive)distH=Math.Max(distH,(float)Math.Ceiling(Math.Max(0,EndpointError(future)-_request.ContactRadius)/Math.Max(.001f,reach))*unit);
        }
        if (_vortexActive && _simulator.TouchingVortex(node.Position,node.Angle,extraClearance:-0.0001f) is { } touching)
            distH=Math.Min(distH,VortexFutureH(node,touching)+0.08f);
        if(node.Steps.Count>0&&node.Steps[^1].Action==RecipeAction.Vortex&&PendingMayFinish(node,node.Position)) distH=0;
        var missing = 0;
        var missingCost = 0.0;
        foreach (var id in _constraints.RequiredIngredients)
            if (!node.Used.TryGetValue(id, out var count) || count == 0)
            {
                missing++;
                missingCost += _prices.Price(id) / _priceScale;
            }
        if (missing > 0)
            distH = _optimization == OptimizationMode.CountFirst ? distH + missing * 0.8f : Math.Max(distH, (float)missingCost) + missing * 0.05f;
        var angle = Math.Abs(TierRules.DeltaAngle(node.Angle, _request.Target.Rotation));
        var healthWeight = _request.World.Physics.InstantRegeneration ? 0.3f : 0.6f;
        return distH + (1 - node.Health) * healthWeight +
            angle * (CanUseRotationSalts() && (_sunStock > 0 || _moonStock > 0) ? 0.001f : 0.006f);
    }
    private float GuidanceDistance(Point2 point)
    {
        var field = _potential?.DistanceAt(point) ?? float.PositiveInfinity;
        if (!float.IsInfinity(field)) return field;
        var direct = point.DistanceTo(_request.Target.Position);
        var ray = NearestPourPoint(point).DistanceTo(_request.Target.Position);
        return Math.Min(direct, ray * 1.4f + direct * 0.08f) + (_potential?.Complete == true ? 5 : 0);
    }

    private static List<PendingSegment> RotatePending(List<PendingSegment> segments, float deltaDegrees)
    {
        if (segments.Count == 0 || Math.Abs(deltaDegrees) < 1e-5f) return new List<PendingSegment>(segments);
        return segments.Select(s => new PendingSegment(s.Path.Rotate(deltaDegrees), s.IsTeleportation)).ToList();
    }

    public static float MinimumAngleOnPourArc(float angle, float baseAngle, float target)
    {
        var arc = TierRules.DeltaAngle(angle, baseAngle); var relative = TierRules.DeltaAngle(angle, target);
        if (Math.Sign(arc) == Math.Sign(relative) && Math.Abs(relative) <= Math.Abs(arc)) return 0;
        return Math.Min(Math.Abs(relative), Math.Abs(TierRules.DeltaAngle(baseAngle, target)));
    }
    public static bool IsSupportedBase(string baseId) => baseId == "Water" || baseId == "Oil" || baseId == "Wine";
    private void Check()
    {
        try { _cancellation.ThrowIfCancellationRequested(); _revision?.Check(_expectedRevision, _cancellation); }
        catch (OperationCanceledException) { _watch.Stop(); throw; }
    }
    private string TargetDirection()
    {
        var delta = _request.Target.Position - _request.World.BasePosition;
        var angle = ((Math.Atan2(delta.Y, delta.X) * 180 / Math.PI + 360) % 360 + 22.5) % 360;
        return new[] { "向右", "右上", "向上", "左上", "向左", "左下", "向下", "右下" }[(int)(angle / 45)];
    }
    private void CheckBudget() { Check(); if (_watch.Elapsed.TotalSeconds >= _passDeadlineSeconds) throw new BudgetEndedException(); }
    private SearchOutcome Outcome(SolverStatus status, string detail)
    {
        _watch.Stop();
        _diagnostics.FrontierBytes = _memory.Used;
        _diagnostics.MemoryLimited = _memory.Full;
        var published = _candidates.Select(c => _certified.TryGetValue(c, out var value) ? value : GrindRobustness.Exact(c, _request)).ToArray();
        Array.Sort(published, CandidateVerification.Compare);
        return new SearchOutcome(status,
        detail + (_nativeCacheCorrections > 0 ? " " + _nativeCacheCorrections + " 条材料路径使用已捕获的原版等距缓存校准。" : ""),
        _options.SharedPool == null ? _request.ForDisplay(published) : published,
        _expanded, _depth, _watch.Elapsed.TotalSeconds - _sliceStart, _diagnostics);
    }
    private sealed class BudgetEndedException : Exception { }
}
