using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class SearchRequest
{
    // The quota applies to the whole bottle. A segment inherits the bounded
    // inventory but does not have to exhaust it at an intermediate pickup.
    public int ExactSkirts { get; }
    public int RemainingSkirts { get; }
    public string? SkirtViolation { get; }
    public GameSnapshot PricingSnapshot { get; }

    // A pour never increases angular distance from the base. Grant the
    // best possible position even if it cannot be reached at this angle.
    internal static int AngleGrainFloor(SearchRequest request,EffectTarget target,int goal)
    {
        if (goal<2 || !float.IsFinite(target.Rotation) || !float.IsFinite(request.World.BaseAngle) ||
            !(request.World.PourDegreesPerUnit>=0)) return 0;
        var world=request.World;
        var tiers=world.Tiers;
        double step=Math.Max(Math.Abs(world.Salts.SunDeltaDegrees),Math.Abs(world.Salts.MoonDeltaDegrees));
        if (!double.IsFinite(step) || step<.0001 || tiers.Angle.PreWrap is 2 or 4 || tiers.Angle.PostWrap is 2 or 4 ||
            tiers.Distance.PreWrap is 2 or 4 || tiers.Distance.PostWrap is 2 or 4) return 0;
        float peak=tiers.Distance.ValueRange(0,float.MaxValue).Maximum;
        float required=(goal==3 ? 1 : tiers.Middle)-.000002f;
        float lo=0,hi=180;
        for (int i=0;i<21;i++)
        {
            float mid=(lo+hi)*.5f;
            if (tiers.Angle.ValueRange(mid,180).Maximum+peak>=required) lo=mid;
            else hi=mid;
        }
        double degrees=Math.Abs(TierRules.DeltaAngle(world.BaseAngle,target.Rotation))-hi;
        return Math.Max(0,(int)Math.Ceiling((degrees-.01)/step-1e-5));
    }

    internal readonly struct SkirtBounds
    {
        internal readonly int Pieces,Angle,Geometry;
        internal SkirtBounds(int pieces,int angle,int geometry)
        { Pieces=pieces; Angle=angle; Geometry=geometry; }
        // Steering and final alignment can spend the same grains.
        internal int Grains => Math.Max(Angle,Geometry);
    }

    private SkirtBounds?[]? _bounds;
    // UI callers may only read a finished proof. Computing the geometric
    // bound, or waiting on a background search, would stall the game thread.
    public bool AtKnownSaltFloor(RecipePlan plan)
    {
        if (ExactSkirts == 0 || !IsFreshPot(this) || plan.IsFallback || !plan.MeetsOrder ||
            plan.PredictedTier is < 1 or > 3 || !AcceptsSkirts(plan.Steps) ||
            plan.SaltGrains != plan.Steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)) return false;
        if (plan.SaltGrains == 0) return true;
        var cache = _bounds;
        if (cache == null || !System.Threading.Monitor.TryEnter(cache)) return false;
        try { return cache[plan.PredictedTier]?.Grains == plan.SaltGrains; }
        finally { System.Threading.Monitor.Exit(cache); }
    }

    internal SkirtBounds SkirtFloor(int goal)
    {
        if (ExactSkirts==0 || !IsFreshPot(this) || SkirtViolation!=null) return default;
        var cache=System.Threading.LazyInitializer.EnsureInitialized(ref _bounds,()=>new SkirtBounds?[4])!;
        goal=Math.Clamp(goal,0,3);
        lock (cache) return cache[goal] ??= ComputeFloor(goal);
    }

    private SkirtBounds ComputeFloor(int goal)
    {
        var def=World.Ingredients.FirstOrDefault(i=>i.Id==SearchPolicy.PhantomSkirtId);
        if (def==null || def.IsTeleportation) return default;
        int geometry=SkirtGeometryFloor.Grains(this,goal);
        if (Compound!=null)
        {
            var compound=SkirtCompoundFloor.For(this);
            return new SkirtBounds(0,compound.GrainsFromAngles,Math.Max(geometry,compound.GrainsFromTravel));
        }
        var profile=IngredientPathProfile.For(def,RemainingSkirts);
        var floor=new ReachabilityFloor(this,new[] { (1d,profile.MaxTravel) },goal==3);
        var angle=AngleGrainFloor(this,Target,goal);
        geometry=Math.Max(geometry,SkirtGeometryFloor.TerminalGrains(this,goal,Math.Max(angle,geometry)));
        geometry=Math.Max(geometry,SkirtGeometryFloor.SharedTurnGrains(this,goal,Math.Max(angle,geometry)));
        return new SkirtBounds(floor.From(World.BasePosition).Pieces,angle,geometry);
    }

    private bool RotationSalt(string id) => id.Length != 0 && (id == World.Salts.SunId || id == World.Salts.MoonId);

    private (GameSnapshot, int, string?) PrepareSkirts(GameSnapshot source)
    {
        int used = 0;
        string? error = null;
        if (source.Brew != null)
            foreach (var item in source.Brew.UsedComponents)
            {
                if (item.Count <= 0) continue;
                if (item.IsIngredient && item.Id == SearchPolicy.PhantomSkirtId) used += item.Count;
                else if (item.IsIngredient || item.Category == "Salt" && !RotationSalt(item.Id))
                    error = $"本锅已使用{item.Name}，幻影裙模式只允许幻影裙、日盐和月盐。";
            }
        int remaining = Math.Max(0, ExactSkirts - used);
        if (ExactSkirts > SearchPolicy.MaxSkirts) error = $"幻影裙份数上限为 {SearchPolicy.MaxSkirts}。";
        else if (used > ExactSkirts) error = $"本锅已用 {used} 份幻影裙，超过指定的 {ExactSkirts} 份。";

        // Every feasible completion has the same ingredient charge. Equal,
        // positive unit weights let existing cost bounds compare grains exactly.
        int available = 0;
        var inventory = new List<InventoryEntry>(3);
        foreach (var item in source.Inventory)
        {
            int count = item.Count;
            if (item.IsIngredient && item.Id == SearchPolicy.PhantomSkirtId)
            {
                available = Math.Max(0, count);
                count = Math.Min(count, remaining);
            }
            else if (!AllowRotationSalts || item.IsIngredient || !RotationSalt(item.Id)) continue;
            if (count > 0) inventory.Add(new InventoryEntry(item.Id, item.Name, item.Category, count,
                item.IsIngredient, basePrice: 1, priceKnown: true));
        }
        if (remaining > available)
            error ??= $"本锅还需 {remaining} 份幻影裙，当前可用 {available} 份。";
        if (RespectOrder && source.Order != null)
            error ??= new OrderConstraints(source.Order, true).SkirtViolation(ExactSkirts);
        return (new GameSnapshot(source.Sequence, source.Availability, source.Message, source.BaseId, source.BaseName,
            source.Order, source.Brew, inventory, source.Targets), remaining, error);
    }

    public bool AcceptsSkirts(IEnumerable<RecipeStep> steps)
    {
        if (ExactSkirts == 0) return true;
        if (SkirtViolation != null) return false;
        int needed = RemainingSkirts;
        bool waitingForStir = false;
        long sun = 0, moon = 0;
        foreach (var step in steps)
        {
            if (step.Action == RecipeAction.Ingredient)
            {
                if (step.IngredientId != SearchPolicy.PhantomSkirtId || step.Amount != 1 || --needed < 0) return false;
                waitingForStir = step.QueueOnly || !(step.StirToEnd || step.AdaptiveStir || step.TravelDistance > 0);
            }
            else if (step.Action == RecipeAction.Stir && (step.StirToEnd || step.AdaptiveStir || step.TravelDistance > 0))
                waitingForStir = false;
            else if (step.Action == RecipeAction.Salt)
            {
                if (!AllowRotationSalts || step.Amount <= 0 || !RotationSalt(step.IngredientId)) return false;
                if (step.IngredientId == World.Salts.SunId) sun += step.Amount;
                else moon += step.Amount;
            }
        }
        if (needed != 0 || waitingForStir || sun + moon > int.MaxValue) return false;
        foreach (var item in Snapshot.Inventory)
        {
            if (item.Id == World.Salts.SunId) sun -= item.Count;
            if (item.Id == World.Salts.MoonId) moon -= item.Count;
        }
        return sun <= 0 && moon <= 0;
    }

    // Keep search weights inside the worker. Report the real gold or V3
    // ledger, while preserving the salt-only objective for later comparisons.
    internal SearchCandidate ForDisplay(SearchCandidate candidate)
    {
        var p = candidate.Plan;
        if (ExactSkirts == 0 || p.RankBySalt) return candidate;
        var actual = new MaterialCostLedger(PricingSnapshot).Estimate(p.Steps);
        var salt = p.Steps.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount);
        var plan = new RecipePlan(p.SnapshotSequence, p.TargetId, p.Steps, p.Consumption, p.PredictedTier,
            p.MinimumHealth, p.MeetsOrder, salt, p.UsesVortex, p.GoalTier, p.MandatoryTier,
            p.GrindCertificate, actual, OptimizationMode.CostFirst, rankBySalt: true);
        return new SearchCandidate(plan, candidate.Position, candidate.Angle, candidate.Power);
    }

    internal IEnumerable<SearchCandidate> ForDisplay(IEnumerable<SearchCandidate> results)
    {
        if (ExactSkirts == 0) return results;
        var ordered = results.Where(c => AcceptsSkirts(c.Plan.Steps)).Select(ForDisplay)
            .OrderBy(c => c, CandidateVerification.ByCost).ToList();
        if (!SafeOnly && ordered.Count > 1)
        {
            var choice = ordered.FirstOrDefault(c => SkirtClearance.Prefer(this, c, ordered[0]));
            if (choice != null)
            {
                ordered.Remove(choice);
                ordered.Insert(0, choice);
            }
        }
        return ordered;
    }
}
