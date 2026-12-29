using System;
using System.Collections.Generic;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed class PathSamplingCache
{
    public PathSamplingCache(int prefixKey, IEnumerable<Point2> points) { PrefixKey = prefixKey; Path = new Polyline(points); }
    public int PrefixKey { get; }
    public Polyline Path { get; }
}

// Explicit opt-in. A rotation-only snapshot cannot silently grant access
// to healing or path deletion. The native coefficients are asset data.
public sealed class AuxiliarySaltSettings
{
    public readonly string LifeId,VoidId;
    public readonly float Healing,Erasure;
    public AuxiliarySaltSettings(string lifeId,float healing,string voidId,float erasure)
    {
        if (string.IsNullOrEmpty(lifeId) || string.IsNullOrEmpty(voidId) || lifeId==voidId ||
            !float.IsFinite(healing) || !float.IsFinite(erasure) || healing<=0 || erasure<=0)
            throw new ArgumentException("Missing auxiliary salt parameters");
        LifeId=lifeId; VoidId=voidId; Healing=healing; Erasure=erasure;
    }
    public float Refill(float health,int grains)
    {
        if (health<=0) return 0;
        for (int i=0;i<grains && health<1;i++) health+=Healing;
        return Math.Min(1,health);
    }
}

public sealed class RotationSaltSettings
{
    public static readonly RotationSaltSettings None = new RotationSaltSettings("", "", 0, "", "", 0);
    public RotationSaltSettings(string sunId, string sunName, float sunDeltaDegrees, string moonId, string moonName, float moonDeltaDegrees)
    {
        SunId = sunId; SunName = sunName; SunDeltaDegrees = sunDeltaDegrees;
        MoonId = moonId; MoonName = moonName; MoonDeltaDegrees = moonDeltaDegrees;
    }
    public string SunId { get; }
    public string SunName { get; }
    public float SunDeltaDegrees { get; }
    public string MoonId { get; }
    public string MoonName { get; }
    public float MoonDeltaDegrees { get; }
}

public sealed class PendingSegment
{
    public PendingSegment(Polyline path, bool isTeleportation)
    {
        Path = path; IsTeleportation = isTeleportation;
    }
    public Polyline Path { get; }
    public bool IsTeleportation { get; }
}

public sealed class IngredientDefinition
{
    public IngredientDefinition(string id, string name, IEnumerable<CubicSegment> curves, float spacing, float ungroundFraction,
        IEnumerable<Point2>? nativePoints = null, Point2? axisX = null, Point2? axisY = null, IEnumerable<PathSamplingCache>? caches = null,
        bool isTeleportation = false)
    { Id = id; Name = name; Curves = Frozen.Copy(curves); Spacing = spacing; UngroundFraction = ungroundFraction;
        NativePoints = nativePoints == null ? null : new Polyline(nativePoints); AxisX = axisX ?? new Point2(1, 0); AxisY = axisY ?? new Point2(0, 1);
        Caches = Frozen.Copy(caches ?? Array.Empty<PathSamplingCache>()); IsTeleportation = isTeleportation; }
    public string Id { get; }
    public string Name { get; }
    public IReadOnlyList<CubicSegment> Curves { get; }
    public float Spacing { get; }
    public float UngroundFraction { get; }
    public Polyline? NativePoints { get; }
    public Point2 AxisX { get; }
    public Point2 AxisY { get; }
    public IReadOnlyList<PathSamplingCache> Caches { get; }
    public bool IsTeleportation { get; }
}

public sealed class WorldSnapshot
{
    public WorldSnapshot(MapGeometry map, PhysicsSettings physics, TierRules tiers, IEnumerable<IngredientDefinition> ingredients,
        Point2 basePosition, float baseAngle, float pourDegreesPerUnit, RotationSaltSettings? salts = null)
        :this(map,physics,tiers,ingredients,basePosition,baseAngle,pourDegreesPerUnit,salts,null) {}
    public WorldSnapshot(MapGeometry map, PhysicsSettings physics, TierRules tiers, IEnumerable<IngredientDefinition> ingredients,
        Point2 basePosition, float baseAngle, float pourDegreesPerUnit, RotationSaltSettings? salts,AuxiliarySaltSettings? extra)
    { _motion = new Lazy<FreeMotionAtlas>(()=>new FreeMotionAtlas(this),true);
        ExtraSalts=extra; Map = map; Physics = physics; Tiers = tiers; Ingredients = Frozen.Copy(ingredients); BasePosition = basePosition;
        BaseAngle = baseAngle; PourDegreesPerUnit = pourDegreesPerUnit; Salts = salts ?? RotationSaltSettings.None; }
    public MapGeometry Map { get; }
    public SpatialHash SpatialIndex=>Map.SpatialIndex;
    public MapFieldAtlas FieldAtlas=>Map.FieldAtlas;
    private readonly Lazy<FreeMotionAtlas> _motion;
    internal FreeMotionAtlas Motion => _motion.Value;
    public void PrepareStaticGeometry()
    {
        _ = SpatialIndex;
        _ = FieldAtlas;
        _ = MapObstacleGrid.ForWorld(this);
        _ = Motion;
    }
    public PhysicsSettings Physics { get; }
    public TierRules Tiers { get; }
    public IReadOnlyList<IngredientDefinition> Ingredients { get; }
    public Point2 BasePosition { get; }
    public float BaseAngle { get; }
    public float PourDegreesPerUnit { get; }
    public RotationSaltSettings Salts { get; }
    public AuxiliarySaltSettings? ExtraSalts { get; }
}

public sealed partial class SearchRequest
{
    public static bool IsFreshPot(SearchRequest request)
    {
        var brew = request.Snapshot.Brew;
        return brew != null && brew.Health >= .9999f && brew.Heat <= .001f && request.PendingSegments.Count == 0 &&
            brew.UsedComponents.Count == 0 && brew.CollectedEffects.Count == 0 && brew.MortarIngredientId.Length == 0 &&
            brew.Position.DistanceTo(request.World.BasePosition) < .001f &&
            Math.Abs(TierRules.DeltaAngle(brew.Angle, request.World.BaseAngle)) < .001f;
    }

    public SearchRequest(WorldSnapshot world, GameSnapshot snapshot, EffectTarget target, float contactRadius, Polyline remainingPath,
        bool rotatePathOnPour, bool respectOrder, string revision, bool allowRotationSalts = true, bool allowVortex = SearchPolicy.AllowVortexByDefault,
        IEnumerable<PendingSegment>? pendingSegments = null, OptimizationMode optimization = OptimizationMode.CostFirst,
        IEnumerable<string>? selectedBonuses = null, int maxTargetTier = 3, CompoundSpec? compound = null,
        bool safeOnly = SearchPolicy.SafeOnlyByDefault, RainbowCapMode rainbowCap = RainbowCapMode.Avoid, int exactSkirts = 0)
    {
        if (exactSkirts < 0) throw new ArgumentOutOfRangeException(nameof(exactSkirts));
        ExactSkirts = exactSkirts;
        if (exactSkirts > 0) { rainbowCap = RainbowCapMode.Avoid; optimization = OptimizationMode.CostFirst; }
        World = world; Target = target; ContactRadius = contactRadius; RemainingPath = remainingPath;
        RotatePathOnPour = rotatePathOnPour; RespectOrder = respectOrder; Revision = revision;
        RainbowCap = rainbowCap;
        AllowRotationSalts = allowRotationSalts && rainbowCap != RainbowCapMode.Plain; AllowVortex = allowVortex;
        PricingSnapshot = SearchPolicy.ForRainbowMode(snapshot, rainbowCap);
        if (exactSkirts == 0) Snapshot = PricingSnapshot;
        else
        {
            (Snapshot, RemainingSkirts, SkirtViolation) = PrepareSkirts(PricingSnapshot);
            Revision += "/skirts/" + exactSkirts;
        }
        SafeOnly = safeOnly;
        Optimization = optimization;
        SelectedBonuses = Frozen.Copy(selectedBonuses ?? Array.Empty<string>());
        Compound = compound; MaxTargetTier = TargetTierPolicy.NormalizeCap(maxTargetTier);
        PendingSegments = pendingSegments != null
            ? Frozen.Copy(pendingSegments)
            : (remainingPath.Length > 0.0001f ? Frozen.Copy(new[] { new PendingSegment(remainingPath, false) }) : Frozen.Copy(Array.Empty<PendingSegment>()));
    }
    public WorldSnapshot World { get; }
    public GameSnapshot Snapshot { get; }
    public EffectTarget Target { get; }
    public float ContactRadius { get; }
    public Polyline RemainingPath { get; }
    public bool RotatePathOnPour { get; }
    public bool RespectOrder { get; }
    public string Revision { get; }
    public bool AllowRotationSalts { get; }
    public RainbowCapMode RainbowCap { get; }
    public bool MatchesSaltSettings(bool allowRotationSalts, bool allowSaltedRainbowCap) =>
        (ExactSkirts > 0 || allowSaltedRainbowCap == (RainbowCap == RainbowCapMode.Salted)) &&
        AllowRotationSalts == (allowRotationSalts && RainbowCap != RainbowCapMode.Plain);
    public bool AllowVortex { get; }
    public bool SafeOnly { get; }
    public IReadOnlyList<PendingSegment> PendingSegments { get; }
    public OptimizationMode Optimization { get; }
    public IReadOnlyList<string> SelectedBonuses { get; }
    public CompoundSpec? Compound { get; }
    public int MaxTargetTier { get; }
}

public sealed class SearchOptions
{
    public SearchOptions(double budgetSeconds = 2, int beamWidth = 64, int maxIngredients = 15, bool enableEnhancedActions = true,
        SearchLane lane = SearchLane.General, SharedParetoPool? sharedPool = null, OneStepCapture? capture = null,
        RouteSearchGuidance? guidance = null, string? ingredientFamily = null, double goldLimit = double.PositiveInfinity,
        int memoryMiB = SearchBudget.DefaultMemoryMiB, bool checkpoint = false, bool enableReachability = true,
        int workers = 0, bool enableHybridAStar = false)
    {
        if (double.IsNaN(goldLimit) || goldLimit < 0) throw new ArgumentOutOfRangeException(nameof(goldLimit));
        BudgetSeconds = budgetSeconds; BeamWidth = beamWidth; MaxIngredients = maxIngredients; EnableEnhancedActions = enableEnhancedActions;
        Lane = lane; SharedPool = sharedPool; Capture = capture ?? guidance?.Capture; Guidance = guidance; IngredientFamily = ingredientFamily;
        GoldLimit = goldLimit;
        MemoryMiB = Math.Clamp(memoryMiB, 1, 4096);
        Checkpoint = checkpoint;
        EnableReachability = enableReachability;
        EnableHybridAStar = enableHybridAStar;
        Workers = CooperativeSearchEngine.ResolveWorkers(workers);
    }
    public RouteSearchGuidance? Guidance { get; }
    public string? IngredientFamily { get; }
    public double GoldLimit { get; }
    public OneStepCapture? Capture { get; }
    public SearchLane Lane { get; }
    public SharedParetoPool? SharedPool { get; }
    public int MemoryMiB { get; }
    public bool Checkpoint { get; }
    public bool EnableReachability { get; }
    public bool EnableHybridAStar { get; }
    public int Workers { get; }
    internal int OpeningIndex { get; set; }
    internal int OpeningGroups { get; set; } = 1;
    public double BudgetSeconds { get; }
    public int BeamWidth { get; }
    public int MaxIngredients { get; }
    internal SearchOptions ForSkirts(SearchRequest request) => request.ExactSkirts == 0 || MaxIngredients >= request.RemainingSkirts ? this :
        new SearchOptions(BudgetSeconds, BeamWidth, request.RemainingSkirts, EnableEnhancedActions, Lane, SharedPool,
            Capture, Guidance, IngredientFamily, GoldLimit, MemoryMiB, Checkpoint, EnableReachability, Workers, EnableHybridAStar)
        { OpeningIndex = OpeningIndex, OpeningGroups = OpeningGroups };
    public bool EnableEnhancedActions { get; }
    // BeamWidth is retained as an API-compatible effort setting; there is no beam truncation.
    public int BucketCapacity => Math.Max(4, Math.Min(8, BeamWidth / 32));
    public int MaxOpenStates => Math.Max(2048, BeamWidth * 256);
}

public sealed class SearchDiagnostics
{
    public int HybridLanes { get; internal set; }
    public int GeometryLanes { get; internal set; }
    public long GeometryPrefixes { get; internal set; }
    public int[]? TourDepths { get; internal set; }
    public int SkippedReviews { get; internal set; }
    public int BlockedPrefixes { get; internal set; }
    public int FailedStrokes { get; internal set; }
    public long MotionChecks { get; internal set; }
    public long MotionHits { get; internal set; }
    public int ChordChecks { get; internal set; }
    public int ChordHits { get; internal set; }
    public int OrdinaryTours { get; internal set; }
    public int FreeMoves { get; internal set; }
    public int ExitOptions { get; internal set; }
    public int DrawTransfers { get; internal set; }
    public int SlideTransfers { get; internal set; }
    public int StirTransfers { get; internal set; }
    public int JoinOffers { get; internal set; }
    public int JoinHits { get; internal set; }
    public int GeometryDepth { get; internal set; }
    public float? BestRayGap { get; internal set; }
    public int StagnantLayers { get; internal set; }
    public int BoundPrunes { get; internal set; }
    public int EnvelopePrunes { get; internal set; }
    public int VortexTargets { get; internal set; }
    public int VortexArrivals { get; internal set; }
    public int TangentPlans { get; internal set; }
    public int BeamLandings { get; internal set; }
    public int RepeatedLandings { get; internal set; }
    public int SkippedLandings { get; internal set; }
    public int GeometryIntersections { get; internal set; }
    public int GeometryReplays { get; internal set; }
    public double GeometryMilliseconds { get; internal set; }
    public double ExploreSeconds { get; internal set; }
    public double RebuildSeconds { get; internal set; }
    public double PolishSeconds { get; internal set; }
    public int PairProbes { get; internal set; }
    public int CorridorLegs { get; internal set; }
    public int CorridorLinks { get; internal set; }
    public int TailCycles { get; internal set; }
    public int FragilePrefixes { get; internal set; }
    public int IngredientFields { get; internal set; }
    public int ExcludedDepartures { get; internal set; }
    public int VerifiedShapes { get; internal set; }
    public int FreshTrials { get; internal set; }
    public int ReturnTrials { get; internal set; }
    public int PaidCrossings { get; internal set; }
    public int TrialFinishes { get; internal set; }
    public int ExchangeAttempts { get; internal set; }
    public int LibraryAttempts { get; internal set; }
    public int LibraryAccepted { get; internal set; }
    public int LibraryDonors { get; internal set; }
    public int LibraryJoins { get; internal set; }
    public int LibraryWins { get; internal set; }
    public int TravelTrials { get; internal set; }
    public int TravelArrivals { get; internal set; }
    public int ExchangeReplays { get; internal set; }
    public int ExchangeMatches { get; internal set; }
    public int ExchangeAccepted { get; internal set; }
    public int ExchangeCrossWins { get; internal set; }
    public int ExchangeRecords { get; internal set; }
    public int TuneAttempts { get; internal set; }
    public int TuneFitted { get; internal set; }
    public int TuneReplayed { get; internal set; }
    public int TuneAccepted { get; internal set; }
    public int TuneRecords { get; internal set; }
    public int TuneProtected { get; internal set; }
    public int TuneRecovered { get; internal set; }
    public int CoursePops { get; internal set; }
    public int CoursePurchases { get; internal set; }
    public int CourseFree { get; internal set; }
    public int CourseContacts { get; internal set; }
    public int CourseFinishes { get; internal set; }
    public int CourseAccepted { get; internal set; }
    public int OrderActive { get; internal set; }
    public int OrderExplored { get; internal set; }
    public int OrderWidenings { get; internal set; }
    public int DeferredBatches { get; internal set; }
    public int DeferredScreens { get; internal set; }
    public int FullRollouts { get; internal set; }
    public int FullFinishes { get; internal set; }
    public int FullAccepted { get; internal set; }
    public int TrialWins { get; internal set; }
    public int PurchaseForks { get; internal set; }
    public int PurchaseWins { get; internal set; }
    public int DriftWarnings { get; internal set; }
    public int SettledSkips { get; internal set; }
    public int CoupledFits { get; internal set; }
    public int EntryMisses { get; internal set; }
    public int TipMisses { get; internal set; }
    public int BlockedShots { get; internal set; }
    public int ShotLandings { get; internal set; }
    public int ShotContacts { get; internal set; }
    public int TurnedShots { get; internal set; }
    public int DrawnShots { get; internal set; }
    public int GuardFits { get; internal set; }
    public int GuardLandings { get; internal set; }
    public int RimFits { get; internal set; }
    public int RimContacts { get; internal set; }
    public int PricePops { get; internal set; }
    public int PriceAdds { get; internal set; }
    public int PriceHits { get; internal set; }
    public int FrontWins { get; internal set; }
    public int RadialProbes { get; internal set; }
    public int RadialMoves { get; internal set; }
    public int SeamPairs { get; internal set; }
    public int SeamProbes { get; internal set; }
    public int SeamMatches { get; internal set; }
    public int SeamWins { get; internal set; }
    public int WaterJoinPairs { get; internal set; }
    public int WaterJoinWins { get; internal set; }
    public int ReusedJoins { get; internal set; }
    public int PaymentBids { get; internal set; }
    public int PaymentProbes { get; internal set; }
    public int PaymentWins { get; internal set; }
    public int DriftSearches { get; internal set; }
    public int DriftLandings { get; internal set; }
    public int IntervalProbes { get; internal set; }
    public int IntervalWins { get; internal set; }
    public int IntervalRestarts { get; internal set; }
    public int IntervalAdvances { get; internal set; }
    public int IntervalFinishes { get; internal set; }
    public int IntervalAttempts { get; internal set; }
    public double IntervalSeconds { get; internal set; }
    public int CrossRouteAttempts { get; internal set; }
    public int CrossRouteWins { get; internal set; }
    public int WideIntervalWins { get; internal set; }
    public int LongestReplacement { get; internal set; }
    public int ChallengerWins { get; internal set; }
    public int ViaWins { get; internal set; }
    public int JumpWins { get; internal set; }
    public int TraverseWins { get; internal set; }
    public int PickupAttempts { get; internal set; }
    public int PickupWins { get; internal set; }
    public int DrawStepsSaved { get; internal set; }
    public IReadOnlyDictionary<string,double>? EdgeCosts { get; internal set; }
    public IReadOnlyDictionary<string,double>? PrefixCosts { get; internal set; }
    public IReadOnlyDictionary<string,int>? OrderAttempts { get; internal set; }
    public IReadOnlyDictionary<string,double>? OrderVerified { get; internal set; }
    public IReadOnlyDictionary<string,int>? ChainTotals { get; internal set; }
    public Dictionary<string,int> QueueReviews { get; } = new();
    public int PortfolioWaves { get; internal set; }
    public double GeometryWorkerSeconds { get; internal set; }
    public bool GeometrySolved { get; internal set; }
    public bool GeometryTimedOut { get; internal set; }
    public int DeferredEdges { get; internal set; }
    public int RefitTrials { get; internal set; }
    public int RefitWins { get; internal set; }
    public int GateRefitWins { get; internal set; }
    public double GateRefitSavings { get; internal set; }
    public int StitchWins { get; internal set; }
    public int RebuildTrials { get; internal set; }
    public int RebuildWins { get; internal set; }
    public int ReverseWindows { get; internal set; }
    public int ReverseAttempts { get; internal set; }
    public int ReverseWins { get; internal set; }
    public int BridgeAttempts { get; internal set; }
    public int BridgeWins { get; internal set; }
    public int SlideAttempts { get; internal set; }
    public int SlideWins { get; internal set; }
    public int HullFamilies { get; internal set; }
    public int HullWins { get; internal set; }
    public int SweepPairs { get; internal set; }
    public int SweepWins { get; internal set; }
    public int RotatedPairWins { get; internal set; }
    public int RestartedAt { get; internal set; }
    public int FocusedLanes { get; internal set; }
    public int DiversifiedLanes { get; internal set; }
    public int ChordMoves { get; internal set; }
    public int ChordFinishes { get; internal set; }
    public int SingleReplays { get; internal set; }
    public int SingleNominal { get; internal set; }
    public int SingleFragile { get; internal set; }
    public int SingleMotion { get; internal set; }
    public int SingleHealth { get; internal set; }
    public int SingleDistance { get; internal set; }
    public int SingleAngle { get; internal set; }
    public int SlideAcrossTrials { get; internal set; }
    public int WallClips { get; internal set; }
    public int WallRedirects { get; internal set; }
    public int QueueBridgeTrials { get; internal set; }
    public int QueueBridgeWins { get; internal set; }
    public int SlideAcrossWins { get; internal set; }
    public int ReentryTrials { get; internal set; }
    public int ReentryWins { get; internal set; }
    public int InverseWins { get; internal set; }
    public int TripleSweeps { get; internal set; }
    public int TripleWins { get; internal set; }
    public int TripleChains { get; internal set; }
    public int ChainWins { get; internal set; }
    public int DoseTests { get; internal set; }
    public int DoseReplays { get; internal set; }
    public int DoseWins { get; internal set; }
    public int GateTests { get; internal set; }
    public int GateArrivals { get; internal set; }
    public int GateWins { get; internal set; }
    public int GateSurvivals { get; internal set; }
    public int GateLandings { get; internal set; }
    public int DrawTests { get; internal set; }
    public int DrawWins { get; internal set; }
    public int ExitStates { get; internal set; }
    public int ExitReplays { get; internal set; }
    public int ExitWins { get; internal set; }
    public int MixtureSets { get; internal set; }
    public int MixtureStates { get; internal set; }
    public int MixtureReplays { get; internal set; }
    public int MixtureWins { get; internal set; }
    public int MeetMixWins { get; internal set; }
    public int MeetMixPairs { get; internal set; }
    public int SweepOrigins { get; internal set; }
    public int SweepOriginReplays { get; internal set; }
    public int SweepOriginWins { get; internal set; }
    public int SweepHeadDraws { get; internal set; }
    public int SweepHeadDrawWins { get; internal set; }
    public int PriceStrokes { get; internal set; }
    public int PriceStops { get; internal set; }
    public int PriceWins { get; internal set; }
    public int UndoDraws { get; internal set; }
    public int UndoWins { get; internal set; }
    public int QueueFits { get; internal set; }
    public int QueueFinishes { get; internal set; }
    public int OffsetFits { get; internal set; }
    public int OffsetFinishes { get; internal set; }
    public int RelayStarts { get; internal set; }
    public int RelayWins { get; internal set; }
    public int FanFamilies { get; internal set; }
    public int FanHits { get; internal set; }
    public int FanWins { get; internal set; }
    public int FanPullHits { get; internal set; }
    public int FanPullWins { get; internal set; }
    public int TransitPairs { get; internal set; }
    public int TransitStarts { get; internal set; }
    public int TransitWins { get; internal set; }
    public int RequeueTrials { get; internal set; }
    public int RequeueWins { get; internal set; }
    public int DirectionPrograms { get; internal set; }
    public int DirectionTrials { get; internal set; }
    public int DirectionWins { get; internal set; }
    public int SuffixPrograms { get; internal set; }
    public int SuffixTrials { get; internal set; }
    public int SuffixWins { get; internal set; }
    public int GateChords { get; internal set; }
    public int GateQueues { get; internal set; }
    public int GateQueueWins { get; internal set; }
    public int OrbitCuts { get; internal set; }
    public int OrbitTrials { get; internal set; }
    public int OrbitWins { get; internal set; }
    public int DelayChains { get; internal set; }
    public int DelayAngles { get; internal set; }
    public int DelayTrials { get; internal set; }
    public int DelayWins { get; internal set; }
    public int BalanceTests { get; internal set; }
    public int BalanceWins { get; internal set; }
    public int RecastTests { get; internal set; }
    public int RecastWins { get; internal set; }
    public int MudProbes { get; internal set; }
    public int MudSkips { get; internal set; }
    public int ArrangeTests { get; internal set; }
    public int ArrangeWins { get; internal set; }
    public int PumpTests { get; internal set; }
    public int PumpWins { get; internal set; }
    public int RimPullTests { get; internal set; }
    public int RimPullWins { get; internal set; }
    public int RimTests { get; internal set; }
    public int RimWins { get; internal set; }
    public int PullPairTests { get; internal set; }
    public int PullPairWins { get; internal set; }
    public int BarrierStarts { get; internal set; }
    public float? BarrierGap { get; internal set; }
    public int SeparateTrials { get; internal set; }
    public int SeparateWins { get; internal set; }
    public int BatchTrials { get; internal set; }
    public int BatchWins { get; internal set; }
    public int QueueAppends { get; internal set; }
    public int QueuePartialAppends { get; internal set; }
    public int LiveGateStarts { get; internal set; }
    public int MultiRegionWindows { get; internal set; }
    public int MultiRegionHits { get; internal set; }
    public int MultiRegionFinishes { get; internal set; }
    public int RegionWindows { get; internal set; }
    public int RegionHits { get; internal set; }
    public int RegionFinishes { get; internal set; }
    public int BundleWins { get; internal set; }
    public int TideExpanded { get; internal set; }
    public int TideTrials { get; internal set; }
    public int TideWins { get; internal set; }
    public int CorridorPasses { get; internal set; }
    public int CorridorCrossings { get; internal set; }
    public int CorridorReplays { get; internal set; }
    public int CorridorWins { get; internal set; }
    public int TransferFits { get; internal set; }
    public int TransferWins { get; internal set; }
    public int TideEdges { get; internal set; }
    public int TideTurns { get; internal set; }
    public int TideFree { get; internal set; }
    public int TideNear { get; internal set; }
    public int TideSeeds { get; internal set; }
    public int LinkPairs { get; internal set; }
    public int LinkFinishes { get; internal set; }
    public int LocalTrials { get; internal set; }
    public int LocalFinishes { get; internal set; }
    public int WindowSearches { get; internal set; }
    public long WindowStates { get; internal set; }
    public int WindowTrials { get; internal set; }
    public int WindowFinishes { get; internal set; }
    public int DetourTrials { get; internal set; }
    public int DetourWins { get; internal set; }
    public int ExchangeTrials { get; internal set; }
    public int ExchangeWins { get; internal set; }
    public float? OneGap { get; internal set; }
    public float? PairGap { get; internal set; }
    internal void AccumulateGeometry(SearchDiagnostics other)
    {
        GeometryPrefixes += other.GeometryPrefixes;
        JoinOffers += other.JoinOffers;
        JoinHits += other.JoinHits;
        GeometryWorkerSeconds += other.GeometryMilliseconds*.001;
        PortfolioWaves += other.PortfolioWaves;
        GeometryDepth = Math.Max(GeometryDepth, other.GeometryDepth);
        if (other.BestRayGap is { } gap && (!BestRayGap.HasValue || gap < BestRayGap.Value)) BestRayGap = gap;
        StagnantLayers = Math.Max(StagnantLayers, other.StagnantLayers);
        BoundPrunes += other.BoundPrunes;
        EnvelopePrunes += other.EnvelopePrunes;
        VortexTargets += other.VortexTargets;
        VortexArrivals += other.VortexArrivals;
        TangentPlans += other.TangentPlans;
        BeamLandings += other.BeamLandings;
        RepeatedLandings += other.RepeatedLandings;
        SkippedLandings += other.SkippedLandings;
        GeometryIntersections += other.GeometryIntersections;
        GeometryReplays += other.GeometryReplays;
        StitchWins += other.StitchWins;
        RebuildTrials += other.RebuildTrials;
        RebuildWins += other.RebuildWins;
        RefitTrials += other.RefitTrials;
        OrdinaryTours += other.OrdinaryTours;
        FreeMoves += other.FreeMoves;
        ExitOptions += other.ExitOptions;
        DrawTransfers += other.DrawTransfers;
        SlideTransfers += other.SlideTransfers;
        StirTransfers += other.StirTransfers;
        RefitWins += other.RefitWins;
        GateRefitWins += other.GateRefitWins;
        GateRefitSavings += other.GateRefitSavings;
        ReverseWindows+=other.ReverseWindows;
        ReverseAttempts+=other.ReverseAttempts;
        ReverseWins+=other.ReverseWins;
        BridgeAttempts+=other.BridgeAttempts;
        BridgeWins+=other.BridgeWins;
        SlideAttempts+=other.SlideAttempts;
        SlideWins+=other.SlideWins;
        HullFamilies+=other.HullFamilies;
        HullWins+=other.HullWins;
        SweepPairs+=other.SweepPairs;
        SweepWins+=other.SweepWins;
        RotatedPairWins+=other.RotatedPairWins;
        if (other.RestartedAt>0) FocusedLanes++;
        ChordMoves += other.ChordMoves;
        ChordFinishes += other.ChordFinishes;
        SingleReplays += other.SingleReplays;
        SingleNominal += other.SingleNominal;
        SingleFragile += other.SingleFragile;
        SingleMotion+=other.SingleMotion;
        SingleHealth+=other.SingleHealth;
        SingleDistance+=other.SingleDistance;
        SingleAngle+=other.SingleAngle;
        SlideAcrossTrials+=other.SlideAcrossTrials;
        WallClips+=other.WallClips;
        WallRedirects+=other.WallRedirects;
        QueueBridgeTrials+=other.QueueBridgeTrials;
        QueueBridgeWins+=other.QueueBridgeWins;
        SlideAcrossWins+=other.SlideAcrossWins;
        ReentryTrials+=other.ReentryTrials;
        ReentryWins+=other.ReentryWins;
        InverseWins+=other.InverseWins;
        TripleSweeps+=other.TripleSweeps;
        TripleWins+=other.TripleWins;
        TripleChains+=other.TripleChains;
        ChainWins+=other.ChainWins;
        DoseTests+=other.DoseTests;
        DoseReplays+=other.DoseReplays;
        DoseWins+=other.DoseWins;
        GateTests+=other.GateTests;
        GateArrivals+=other.GateArrivals;
        GateWins+=other.GateWins;
        GateSurvivals+=other.GateSurvivals;
        GateLandings+=other.GateLandings;
        DrawTests+=other.DrawTests;
        DrawWins+=other.DrawWins;
        ExitStates+=other.ExitStates;
        ExitReplays+=other.ExitReplays;
        ExitWins+=other.ExitWins;
        MixtureSets+=other.MixtureSets;
        TravelTrials+=other.TravelTrials;
        TravelArrivals+=other.TravelArrivals;
        MixtureStates+=other.MixtureStates;
        MixtureReplays+=other.MixtureReplays;
        MixtureWins+=other.MixtureWins;
        MeetMixWins+=other.MeetMixWins;
        MeetMixPairs+=other.MeetMixPairs;
        SweepOrigins+=other.SweepOrigins;
        SweepOriginReplays+=other.SweepOriginReplays;
        SweepOriginWins+=other.SweepOriginWins;
        SweepHeadDraws+=other.SweepHeadDraws;
        SweepHeadDrawWins+=other.SweepHeadDrawWins;
        PriceStrokes+=other.PriceStrokes;
        PriceStops+=other.PriceStops;
        PriceWins+=other.PriceWins;
        UndoDraws+=other.UndoDraws;
        UndoWins+=other.UndoWins;
        QueueFits+=other.QueueFits;
        QueueFinishes+=other.QueueFinishes;
        OffsetFits+=other.OffsetFits;
        OffsetFinishes+=other.OffsetFinishes;
        RelayStarts+=other.RelayStarts;
        RelayWins+=other.RelayWins;
        FanFamilies+=other.FanFamilies;
        FanHits+=other.FanHits;
        FanWins+=other.FanWins;
        FanPullHits+=other.FanPullHits;
        FanPullWins+=other.FanPullWins;
        TransitPairs+=other.TransitPairs;
        TransitStarts+=other.TransitStarts;
        TransitWins+=other.TransitWins;
        RequeueTrials+=other.RequeueTrials;
        RequeueWins+=other.RequeueWins;
        DirectionPrograms+=other.DirectionPrograms;
        DirectionTrials+=other.DirectionTrials;
        DirectionWins+=other.DirectionWins;
        SuffixPrograms+=other.SuffixPrograms;
        SuffixTrials+=other.SuffixTrials;
        SuffixWins+=other.SuffixWins;
        GateChords+=other.GateChords;
        GateQueues+=other.GateQueues;
        GateQueueWins+=other.GateQueueWins;
        OrbitCuts+=other.OrbitCuts;
        OrbitTrials+=other.OrbitTrials;
        OrbitWins+=other.OrbitWins;
        DelayChains+=other.DelayChains;
        DelayAngles+=other.DelayAngles;
        DelayTrials+=other.DelayTrials;
        DelayWins+=other.DelayWins;
        BalanceTests+=other.BalanceTests;
        BalanceWins+=other.BalanceWins;
        RecastTests+=other.RecastTests;
        RecastWins+=other.RecastWins;
        MudProbes+=other.MudProbes;
        MudSkips+=other.MudSkips;
        ArrangeTests+=other.ArrangeTests;
        ArrangeWins+=other.ArrangeWins;
        PumpTests+=other.PumpTests;
        PumpWins+=other.PumpWins;
        RimPullTests+=other.RimPullTests;
        RimPullWins+=other.RimPullWins;
        RimTests+=other.RimTests;
        RimWins+=other.RimWins;
        PullPairTests+=other.PullPairTests;
        PullPairWins+=other.PullPairWins;
        BarrierStarts+=other.BarrierStarts;
        if (other.BarrierGap is { } gapAcross) BarrierGap=Math.Min(BarrierGap ?? float.MaxValue,gapAcross);
        SeparateTrials+=other.SeparateTrials;
        SeparateWins+=other.SeparateWins;
        BatchTrials+=other.BatchTrials;
        BatchWins+=other.BatchWins;
        QueueAppends+=other.QueueAppends;
        QueuePartialAppends+=other.QueuePartialAppends;
        LiveGateStarts+=other.LiveGateStarts;
        MultiRegionWindows+=other.MultiRegionWindows;
        MultiRegionHits+=other.MultiRegionHits;
        MultiRegionFinishes+=other.MultiRegionFinishes;
        RegionWindows+=other.RegionWindows;
        RegionHits+=other.RegionHits;
        RegionFinishes+=other.RegionFinishes;
        BundleWins+=other.BundleWins;
        TideExpanded+=other.TideExpanded;
        TideTrials+=other.TideTrials;
        TideWins+=other.TideWins;
        CorridorPasses+=other.CorridorPasses;
        CorridorCrossings+=other.CorridorCrossings;
        CorridorReplays+=other.CorridorReplays;
        CorridorWins+=other.CorridorWins;
        TransferFits+=other.TransferFits;
        TransferWins+=other.TransferWins;
        TideEdges+=other.TideEdges;
        TideTurns+=other.TideTurns;
        TideFree+=other.TideFree;
        TideNear+=other.TideNear;
        TideSeeds+=other.TideSeeds;
        LinkPairs+=other.LinkPairs;
        LinkFinishes+=other.LinkFinishes;
        LocalTrials+=other.LocalTrials;
        LocalFinishes+=other.LocalFinishes;
        WindowSearches+=other.WindowSearches;
        WindowStates+=other.WindowStates;
        WindowTrials+=other.WindowTrials;
        WindowFinishes+=other.WindowFinishes;
        DetourTrials+=other.DetourTrials;
        DetourWins+=other.DetourWins;
        ExchangeTrials += other.ExchangeTrials;
        ExchangeWins += other.ExchangeWins;
        if (other.OneGap is { } one) OneGap=Math.Min(OneGap ?? float.MaxValue,one);
        if (other.PairGap is { } two) PairGap=Math.Min(PairGap ?? float.MaxValue,two);
        GeometrySolved |= other.GeometrySolved;
        GeometryTimedOut |= other.GeometryTimedOut;
        VortexSimulations += other.VortexSimulations;
        RejectedIntervals += other.RejectedIntervals;
        MemoryLimited |= other.MemoryLimited;
    }
    public int WorkerBudget { get; internal set; }
    public int SearchLanes { get; internal set; }
    public int PeakWorkers { get; internal set; }
    public long FrontierBytes { get; internal set; }
    public bool MemoryLimited { get; internal set; }
    public int CheckpointStates { get; internal set; }
    public double PotentialMilliseconds { get; internal set; }
    public int PotentialCells { get; internal set; }
    public int PotentialSeeds { get; internal set; }
    public bool PotentialComplete { get; internal set; }
    public int Templates { get; internal set; }
    public long LightExpandedNodes { get; internal set; }
    public int CountPriceSeeds { get; internal set; }
    public long RepricedSeedStates { get; internal set; }
    public long EnhancedExpandedNodes { get; internal set; }
    public double? EnhancedStartSeconds { get; internal set; }
    public double StageOneBestGold { get; internal set; } = double.PositiveInfinity;
    public long GoldBoundPrunes { get; internal set; }
    public long SaltBoundPrunes { get; internal set; }
    public long VortexPathQueries { get; internal set; }
    public long VortexPrefixCandidates { get; internal set; }
    public long VortexSimulations { get; internal set; }
    public long VortexPruned { get; internal set; }
    public long VortexCacheHits { get; internal set; }
    public long ExpandedNodes { get; internal set; }
    public long GeneratedNodes { get; internal set; }
    public long DeduplicatedNodes { get; internal set; }
    public int OpenHighWater { get; internal set; }
    public int WeightChanges { get; internal set; }
    public int PolishRuns { get; internal set; }
    public int ResumedSlices { get; internal set; }
    public int RejectedIntervals { get; internal set; }
    public int DeferredProofs { get; internal set; }
    public double ValidationMilliseconds { get; internal set; }
    public int LandmarkSteps { get; internal set; }
    public int MaterialFamilies { get; internal set; }
    public int ImprovementProbes { get; internal set; }
    public long TransferredProbeStates { get; internal set; }
    public long IntermediateStops { get; internal set; }
    public long VortexTransitions { get; internal set; }
    public int OrderRefinements { get; internal set; }
    public int RejectedReplays { get; internal set; }
    public bool PotentialCacheHit { get; internal set; }
    internal SearchDiagnostics Copy() => (SearchDiagnostics)MemberwiseClone();
    public double? FirstCandidateSeconds { get; internal set; }
    public double? FirstGoalSeconds { get; internal set; }
}

public sealed class SearchCandidate
{
    public SearchCandidate(RecipePlan plan, Point2 position, float angle, float power)
    { Plan = plan; Position = position; Angle = angle; Power = power; }
    public RecipePlan Plan { get; }
    public Point2 Position { get; }
    public float Angle { get; }
    public float Power { get; }
}

public sealed class SearchOutcome
{
    public SearchOutcome(SolverStatus status, string detail, IEnumerable<SearchCandidate> candidates, long expanded, int depth, double seconds,
        SearchDiagnostics? diagnostics = null, SearchRequest? validationRequest = null, bool bonusFallback = false)
    { Status = status; Detail = detail; Candidates = Frozen.Copy(candidates); Expanded = expanded; Depth = depth; Seconds = seconds; Diagnostics = diagnostics?.Copy();
        ValidationRequest = validationRequest; BonusFallback = bonusFallback; }
    public SolverStatus Status { get; }
    public string Detail { get; }
    public IReadOnlyList<SearchCandidate> Candidates { get; }
    public long Expanded { get; }
    public int Depth { get; }
    public double Seconds { get; }
    public SearchDiagnostics? Diagnostics { get; }
    public SearchRequest? ValidationRequest { get; }
    public bool BonusFallback { get; }
}

// A semantic revision changes only when captured game state or the selected objective changes.
// A new polling sequence alone never expires a job.
public sealed class SearchRevision
{
    private long _version;
    public long Current => Interlocked.Read(ref _version);
    public long Advance() => Interlocked.Increment(ref _version);
    public void Check(long expected, CancellationToken cancellation)
    { cancellation.ThrowIfCancellationRequested(); if (Current != expected) throw new OperationCanceledException("Snapshot expired.", cancellation); }
}
