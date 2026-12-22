using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Local optimization of a verified incumbent. Geometry only proposes actions.
// Publish() checks the executed trace again with the original inventory and order.
internal sealed partial class InverseRouteSearch
{
    private readonly SearchRequest _request;
    private readonly WorldSnapshot _world;
    private readonly MaterialCostLedger _prices;
    private readonly OrderConstraints _order;
    private readonly SharedParetoPool _pool;
    private readonly SearchOptions _options;
    private readonly Func<bool> _expired;
    private readonly BrewingSimulator _sim;
    private readonly Point2 _origin, _target, _axis;
    private readonly float _distance;
    private readonly Material[] _materials;
    private readonly int _cap;
    private readonly bool _turns;
    private readonly double _saltFloor;
    private readonly float _angleTolerance;
    private readonly List<RecipeStep> _trace = new();
    private int _attempts;
    private readonly int _maxTrials;
    private int _refinementBudget;
    private readonly List<(float Residual, List<RecipeStep> Actions)> _near = new();
    public int Probes { get; private set; }

    private sealed class Material
    {
        public readonly IngredientPathProfile Profile;
        public readonly double Price;
        public readonly float Reach;
        public readonly RayIndex Ray;
        public IngredientDefinition Def => Profile.Definition;
        public Polyline Path => Profile.Full;
        public float Minimum => Path.Length * Def.UngroundFraction;
        public Material(IngredientDefinition def, InventoryEntry item, Point2 axis)
        {
            Profile = IngredientPathProfile.For(def, item.Count);
            Price = item.BasePrice;
            Reach = Path.Points.Max(p => p.Length);
            Ray = new RayIndex(Path, axis);
        }
    }

    public InverseRouteSearch(SearchRequest request, SearchOptions options, SharedParetoPool pool, Func<bool> expired)
    {
        _request = request;
        _options = options;
        _world = request.World;
        _order = new OrderConstraints(request.Snapshot.Order, request.RespectOrder);
        _pool = pool;
        _expired = expired;
        _origin = _world.BasePosition;
        _target = request.Target.Position;
        _distance = _target.DistanceTo(_origin);
        _axis = (_target - _origin) / Math.Max(.00001f, _distance);
        _cap = Math.Min(15, options.MaxIngredients);
        _maxTrials = Math.Clamp(options.BeamWidth * 2, 48, 2048);
        _prices = new MaterialCostLedger(request.Snapshot);
        _turns = request.AllowRotationSalts && !_order.ForbidsSalts;
        _sim = new BrewingSimulator(_world.Map, _world.Physics, allowVortex: request.AllowVortex, useAtlas: false);
        var stock = request.Snapshot.Inventory.ToDictionary(i => i.Id, StringComparer.Ordinal);
        _materials = _world.Ingredients.Where(d => stock.TryGetValue(d.Id, out var item) && item.IsIngredient &&
                item.Count > 0 && !_order.Forbidden(d.Id) && (options.IngredientFamily == null || options.IngredientFamily == d.Id))
            .Select(d => new Material(d, stock[d.Id], _axis)).OrderBy(m => m.Price).ToArray();
        var salts = _world.Salts;
        var degrees = Math.Abs(TierRules.DeltaAngle(_world.BaseAngle, request.Target.Rotation));
        // A pour can only reduce rotation relative to the base. Even an exact
        // centre hit needs at least this much total angular motion from salt.
        float low = 0, high = 180;
        for (var i = 0; i < 18; i++)
        {
            var mid = (low + high) * .5f;
            if (_world.Tiers.RawPower(0, mid) >= 1) low = mid; else high = mid;
        }
        double Rate(string id, float unit) => Math.Abs(unit) > .000001f ? _prices.Price(id) / Math.Abs(unit) : double.PositiveInfinity;
        _angleTolerance = high;
        _saltFloor = degrees <= high ? 0 : (degrees - high) *
            Math.Min(Rate(salts.MoonId, salts.MoonDeltaDegrees), Rate(salts.SunId, salts.SunDeltaDegrees));
    }

    private bool Done => _attempts >= _maxTrials + _refinementBudget || _expired();
    private bool Useful(int count, double cost) => count <= _cap && cost <= _options.GoldLimit &&
        cost < _pool.GoalGold(3, count) - .000001;

    public void Run(int lane, IReadOnlyList<SearchCandidate> seeds)
    {
        if (_distance < .0001f || Done) return;
        switch (lane)
        {
            case 0: RepeatedMaterials(); break;
            case 1: PortalJoins(); break;
            case 2:
                if (_order.MaxIngredientTypes != 1) MixedMaterials();
                if (!Done) SplitTurns();
                break;
            case 3: RefineSeeds(seeds); break;
        }
        _refinementBudget = _maxTrials / 2;
        foreach (var start in _near.OrderBy(trial => trial.Residual))
        {
            if (Done) break;
            Polish(start.Actions);
        }
    }

    private RecipeStep Add(Material m, float arc, Point2 end, bool queue = false)
    {
        var full = arc >= m.Minimum;
        return new RecipeStep(m.Def.Id, m.Def.Name, m.Profile.GrindAtArc(arc),
            queue ? "研磨后投入，暂不搅拌" : m.Def.IsTeleportation ? "搅拌并等待传送完成" :
                full ? "冷锅搅到底" : "冷锅搅到标记处停手", end, travelDistance: queue ? 0 : arc,
            stirToEnd: full && !queue, isTeleportation: m.Def.IsTeleportation, queueOnly: queue);
    }

    private RecipeStep Turn(string id, int grains, Point2 position, float angle) =>
        new RecipeStep(id, _request.Snapshot.Inventory.First(i => i.Id == id).Name, 0, "按粒数加入旋转盐",
            position, RecipeAction.Salt, angle, amount: grains);

    private RecipeStep? Correction(Point2 at, float angle)
    {
        var distance = at.DistanceTo(_target);
        bool Fits(float a) => _world.Tiers.RawPower(distance, TierRules.DeltaAngle(a, _request.Target.Rotation)) >= 1;
        if (!_turns || Fits(angle) || _world.Tiers.RawPower(distance, 0) < 1) return null;
        var salts = _world.Salts;
        var best = double.PositiveInfinity;
        RecipeStep? turn = null;
        foreach (var item in _request.Snapshot.Inventory)
        {
            var unit = item.Id == salts.MoonId ? salts.MoonDeltaDegrees : item.Id == salts.SunId ? salts.SunDeltaDegrees : 0;
            if (Math.Abs(unit) < .00001f || item.Count <= 0) continue;
            var rotation = TierRules.DeltaAngle(angle, _request.Target.Rotation);
            if (rotation * unit < 0) rotation += Math.Sign(unit) * 360;
            var hi = Math.Min(item.Count, (int)Math.Round(rotation / unit));
            if (hi <= 0 || !Fits(angle + hi * unit)) continue;
            var lo = 0;
            while (hi > lo + 1)
            {
                var mid = (lo + hi) / 2;
                if (Fits(angle + mid * unit)) hi = mid; else lo = mid;
            }
            if (hi * item.BasePrice >= best) continue;
            best = hi * item.BasePrice;
            turn = Turn(item.Id, hi, at, angle + hi * unit);
        }
        return turn;
    }

    private RecipeReplayResult Evaluate(IReadOnlyList<RecipeStep> steps)
    {
        _attempts++;
        _trace.Clear();
        var trial = new RecipePlan(_request.Snapshot.Sequence, _request.Target.Id, steps, "");
        return RecipeReplay.Run(_request, trial, simulator: _sim, trace: _trace);
    }

    // Called with a prefix without the collection action. Always use observed
    // positions and remaining lengths, especially after a swamp or a pivot.
    private bool Finish(RecipeReplayResult arrival)
    {
        if (Done || _world.Tiers.RawPower(arrival.Position.DistanceTo(_target), 0) < 1) return false;
        var correction = Correction(arrival.Position, arrival.Angle);
        var angle = correction?.ExpectedAngle ?? arrival.Angle;
        var power = _world.Tiers.RawPower(arrival.Position.DistanceTo(_target),
            TierRules.DeltaAngle(angle, _request.Target.Rotation));
        if (power < 1) return false;
        if (correction != null) _trace.Add(correction);
        _trace.Add(new RecipeStep("effect:" + _request.Target.EffectId, "收集 III 级", 0,
            "确认 III 级后拉风箱收集", arrival.Position, RecipeAction.Collect, angle));
        var cost = _prices.Estimate(_trace);
        if (!Useful(_trace.Count(s => s.Action == RecipeAction.Ingredient), cost.Added)) return false;
        var plan = new RecipePlan(_request.Snapshot.Sequence, _request.Target.Id, _trace, PlanSummary.Consumption(_trace),
            minimumHealth: arrival.MinimumHealth, saltGrains: _trace.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount),
            usesVortex: _trace.Any(s => s.Action == RecipeAction.Vortex || s.Action == RecipeAction.VortexPulse),
            mandatoryTier: _order.MandatoryTier, materialCost: cost,
            optimization: _order.PrefersCount ? OptimizationMode.CountFirst : _request.Optimization);
        return ReachabilitySearch.ToleratesDrift(_request, plan, _expired, _sim) &&
            _pool.Publish(_request, new SearchCandidate(plan, arrival.Position, angle, power));
    }

    private bool Close(List<RecipeStep> steps)
    {
        if (Done) return false;
        var arrival = Evaluate(steps);
        if (_trace.Count != steps.Count) return false;
        var relative = arrival.Position - _origin;
        var length2 = Point2.Dot(relative, relative);
        if (length2 > 0)
        {
            var ratio = Point2.Dot(relative, _target - _origin) / length2;
            if (ratio > 0 && ratio < 1 && Math.Abs(Point2.Cross(_axis, relative)) * ratio < .1f)
            {
                var poured = _origin + relative * ratio;
                var adjusted = new List<RecipeStep>(_trace)
                {
                    new RecipeStep("", "倒基底", 0, "慢倒至标记处停手", poured, RecipeAction.Pour)
                };
                var result = Evaluate(adjusted);
                if (_trace.Count == adjusted.Count && TryFinish(result)) return true;
                if (Done) return false;
                arrival = Evaluate(steps);
            }
        }
        return _trace.Count == steps.Count && TryFinish(arrival);
    }

    private bool TryFinish(RecipeReplayResult arrival)
    {
        var residual = arrival.Position.DistanceTo(_target);
        if (_world.Tiers.RawPower(residual, 0) >= 1) return Finish(arrival);
        if (residual > .65f || Done) return false;
        // Keep only physically completed prefixes. Endpoint derivatives must
        // never be estimated from a failed simulation or an unverified tail.
        var slot = 0;
        for (var i = 1; i < _near.Count; i++)
            if (_near[i].Residual > _near[slot].Residual) slot = i;
        if (_near.Count < 8) _near.Add((residual, new List<RecipeStep>(_trace)));
        else if (residual < _near[slot].Residual) _near[slot] = (residual, new List<RecipeStep>(_trace));
        return false;
    }
}
