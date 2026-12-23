using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    // Search complete orders. A leg starts at a set of actual handoffs,
    // including any paid suffix, not at the center of the previous effect.
    internal sealed partial class EffectTour
    {
        private readonly SearchRequest _request;
        private readonly SearchOptions _options;
        private readonly WorldSnapshot _world;
        private readonly Point2 _home;
        private readonly float _angle, _reserve;
        private readonly CancellationToken _token;
        private readonly Material[] _stock;
        private readonly Material[] _ordinary;
        private readonly float _reach;
        private readonly InventoryEntry[] _salts;
        private readonly double _rate;
        private readonly VortexDefinition[] _gates;
        // Equal visited sets can share a prefix ending on the same effect.
        // Keep the whole state (including the paid tail and stock history).
        // Workers read a stable generation and merge only between batches.
        internal sealed class Cache
        {
            internal readonly Dictionary<EffectGoal, ObstaclePotential> Fields = new();
            internal readonly Dictionary<EffectGoal, ObstaclePotential> Inward = new();
            internal readonly Dictionary<EffectGoal, ObstaclePotential> Fine = new();
            internal readonly Dictionary<(int, int), List<Stop>> Bank = new();
            internal readonly Dictionary<(int, int), List<Stop>> Ordinary = new();
        }
        private readonly Cache _cache;
        private readonly Dictionary<EffectGoal, int> _bits;
        internal sealed class Material
        {
            internal readonly InventoryEntry Item;
            internal readonly IngredientPathProfile Profile;
            internal readonly float Reach;
            internal Material(InventoryEntry item, IngredientDefinition definition)
            {
                Item = item;
                Profile = IngredientPathProfile.For(definition, item.Count);
                Reach = Profile.MaxTravel;
            }
        }

        internal sealed class Stop
        {
            internal readonly Point2 At;
            internal readonly float Health, Angle;
            internal readonly double Cost;
            internal readonly int Count;
            internal readonly RecipeStep? Step;
            internal readonly Stop? Parent;
            internal readonly Polyline? Tail;
            internal Stop(Point2 at, float hp, Stop? parent = null, RecipeStep? step = null,
                double price = 0, Polyline? tail = null, float angle = 0)
            {
                At = at; Health = hp; Parent = parent; Step = step;
                Angle = step?.ExpectedAngle ?? angle;
                Count = (parent?.Count ?? 0) + (step?.Action == RecipeAction.Ingredient ? 1 : 0);
                Cost = (parent?.Cost ?? 0) + price;
                Tail = tail;
            }

            internal bool Available(Material m)
            {
                var left = m.Item.Count;
                if (left > Count) return true;
                for (var s = this; s != null; s = s.Parent)
                    if (s.Step?.Action == RecipeAction.Ingredient && s.Step.IngredientId == m.Item.Id && --left == 0)
                        return false;
                return true;
            }

            internal RecipeStep[] Steps()
            {
                var list = new List<RecipeStep>();
                for (var s = this; s?.Step != null; s = s.Parent) list.Add(s.Step);
                list.Reverse();
                return list.ToArray();
            }
        }

        internal EffectTour(SearchRequest request, SearchOptions options, OrderConstraints rules, CancellationToken token, Cache cache)
        {
            _cache = cache;
            _request = request; _options = options; _token = token;
            _bits = request.Compound!.Goals.Select((g, i) => (g, bit:1 << i)).ToDictionary(x => x.g, x => x.bit);
            _world = request.World;
            _home = _world.BasePosition;
            _angle = request.Snapshot.Brew!.Angle;
            _reserve = request.SafeOnly ? ReachabilitySearch.HealthReserve(_world.Physics) : 0;
            var entries = request.Snapshot.Inventory.Where(i => i.IsIngredient && i.Count > 0 &&
                !rules.Forbidden(i.Id) && i.PriceKnown && i.BasePrice > 0).ToDictionary(i => i.Id);
            _stock = _world.Ingredients.Where(d => entries.ContainsKey(d.Id))
                .Select(d => new Material(entries[d.Id], d)).OrderBy(m => m.Item.BasePrice).ToArray();
            _ordinary = _stock.Where(m => !m.Profile.Definition.IsTeleportation).ToArray();
            _reach = _ordinary.Select(m => m.Reach).DefaultIfEmpty().Max();
            _salts = request.AllowRotationSalts && !rules.ForbidsSalts
                ? request.Snapshot.Inventory.Where(s => s.Count > 0 && !rules.Forbidden(s.Id) &&
                    s.PriceKnown && (s.Id == _world.Salts.SunId || s.Id == _world.Salts.MoonId)).ToArray()
                : Array.Empty<InventoryEntry>();
            _rate = _stock.Select(m => m.Item.BasePrice / Math.Max(.001, m.Reach * 1.001 + .02)).DefaultIfEmpty().Min();
            _gates = request.AllowVortex ? _world.Map.Vortexes.ToArray() : Array.Empty<VortexDefinition>();
        }

        private Point2 ClosestPour(Point2 p, Point2 target)
        {
            var delta = _home - p;
            return p + delta * Math.Clamp(Point2.Dot(target - p, delta) / Math.Max(.000001f, Point2.Dot(delta, delta)), 0, 1);
        }

        private float Gap(Point2 p, Point2 target) => ClosestPour(p, target).DistanceTo(target);

        // A pour is a contraction about home. Before the first portal,
        // any endpoint is a point on the inward segment plus displacements
        // whose combined length cannot exceed paid travel. Grant free travel
        // after that first portal. Subtract both contact radii at each leg.
        private double[] Bounds(EffectGoal[] order, out double estimate)
        {
            var lower = new double[order.Length + 1];
            estimate = 0;
            for (int i = order.Length - 1; i >= 0; --i)
            {
                var p = i == 0 ? _request.Snapshot.Brew!.Position : order[i-1].Target.Position;
                var r = i == 0 ? 0 : order[i-1].Radius + _world.Physics.Offset.Length;
                var target = order[i].Target.Position;
                var direct = Gap(p, target) - order[i].Radius - _world.Physics.Offset.Length;
                var floor = direct;
                foreach (var g in _gates)
                {
                    float entry = Gap(p, g.ColliderCenter) - g.ColliderRadius - _world.Physics.Radius - _world.Physics.Offset.Length;
                    floor = Math.Min(floor, entry);
                    direct = Math.Min(direct, Math.Max(0, entry) + Gap(g.ExitCenter, target) + 2);
                }
                lower[i] = lower[i+1] + _rate * Math.Max(0, floor - r - .03);
                estimate += Math.Max(0, direct - r);
            }
            return lower;
        }

        internal long Run(List<EffectGoal[]> paths, int round, ParallelOptions parallel, Func<bool> expired,
            Func<double> ceiling, Func<RecipeStep[],bool> submit, SearchDiagnostics stats,
            Func<bool>? verificationExpired = null)
        {
            if (_stock.Length == 0) return 0;
            var orders = paths.Select(order => {
                var floor = Bounds(order, out var estimate);
                return (order, floor, estimate);
            }).OrderBy(o => o.estimate).ToArray();
            long expanded = 0;
            var counts = new int[paths[0].Length + 1];
            int lanes = Math.Min(_options.Workers, Math.Max(1, _options.MemoryMiB / 8));
            if (_options.BudgetSeconds > 1 && _options.MemoryMiB >= 128)
            {
                var grid = ObstaclePotentialCache.GetOrBuildGrid(_world, broadClearance:true);
                var inward = round>0 && _cache.Fields.Count>=paths[0].Length;
                var fields = inward ? _cache.Inward : _cache.Fields;
                Parallel.ForEach(paths[0].Where(g => !fields.ContainsKey(g)).ToArray(), parallel, goal =>
                {
                    var field = ObstaclePotential.Build(_world.Map, _world.Physics, _request.Snapshot.Brew!.Position,
                        goal.Target.Position, _home, _world.SpatialIndex, !_request.AllowVortex,
                        _token.ThrowIfCancellationRequested, expired, grid, discountPour:inward);
                    if (field.Complete) lock (fields) fields[goal] = field;
                });
            }
            bool longOrder = paths[0].Length >= 4 && paths[0].All(g => g.Tier == 1);
            bool herbsOnly = longOrder && _ordinary.Length == _stock.Length;
            for (int batch = 0; !expired(); batch++)
            {
                var limit = ceiling();
                // Give ordinary materials their own trials and prefix bank
                // without replacing the original mixed-stock trials. The
                // parallelism limit still applies to the whole batch.
                // Spend some workers on the deepest screened arrivals, while
                // other workers remain free to replace a costly first leg.
                var advanced = longOrder && (_cache.Bank.Count != 0 || _cache.Ordinary.Count != 0)
                    ? orders.Select(o => (job:o, depth:Depth(o.order))).Where(x => x.depth > 0)
                        .OrderByDescending(x => x.depth).ThenBy(x => x.job.estimate)
                        .Take(lanes).Select(x => x.job).ToArray()
                    : Array.Empty<(EffectGoal[] order, double[] floor, double estimate)>();
                int Depth(EffectGoal[] order)
                {
                    int mask = 0, depth = 0;
                    for (int k = 0; k < order.Length - 1; ++k)
                    {
                        int bit = _bits[order[k]];
                        mask |= bit;
                        if (_cache.Ordinary.ContainsKey((mask,bit)) || _cache.Bank.ContainsKey((mask,bit))) depth = k + 1;
                    }
                    return depth;
                }
                var extra = _ordinary.Length == 0 || herbsOnly ? 0 : (lanes + 3) / 4;
                var hits = new List<Stop>[lanes + extra];
                var workers = new LegSearch[lanes + extra];
                var used = 0;
                var concurrency = new ParallelOptions { MaxDegreeOfParallelism = lanes, CancellationToken = _token };
                Parallel.For(0, workers.Length, concurrency, i =>
                {
                    var ordinary = i < extra || herbsOnly && (i + round) % 3 == 0;
                    var ticket = batch * lanes + (i < extra ? (4*i + round + batch * lanes / orders.Length) % lanes : i-extra);
                    // Periodically search the low-price orders independently.
                    // A cheap arrival can be crowded out by fast crystal moves
                    // or by an earlier cached prefix with no easy way out.
                    bool frugal = round % 3 == 1;
                    int pass = (frugal ? round / 3 : round % 4) + ticket / orders.Length;
                    // Mix cheap, exploratory and long-stride searches early.
                    int phase = frugal ? round / 3 : round;
                    var index = (ticket + 7 * phase) % orders.Length;
                    var job = orders[index];
                    // Revisit a promising penultimate state even if this
                    // order would otherwise come late in the next slice.
                    if (!frugal && ticket % 4 == 3 && (round > 0 || batch >= 2))
                    {
                        for (int offset = 0; offset < orders.Length; ++offset)
                        {
                            var candidate = orders[(index+offset) % orders.Length];
                            var order = candidate.order;
                            int mask = 0;
                            for (int k = 0; k < order.Length-1; ++k) mask |= _bits[order[k]];
                            if (!_cache.Bank.ContainsKey((mask, _bits[order[^2]]))) continue;
                            job = candidate;
                            break;
                        }
                    }
                    bool scout = longOrder && (i + round + batch) % 2 == 0;
                    if (scout && advanced.Length != 0)
                        job = advanced[(i / 2 + batch + round) % advanced.Length];
                    if (job.floor[0] > limit || expired()) return;
                    var search = workers[i] = new LegSearch(this, expired, pass, ticket + (frugal ? 13 : 16) * phase,
                        limit, frugal, ordinary, scout:scout);
                    hits[i] = search.Follow(job.order, job.floor);
                    Interlocked.Increment(ref counts[search.Reached]);
                    Interlocked.Add(ref expanded, search.Expanded);
                    Interlocked.Increment(ref used);
                });
                if (used == 0)
                {
                    if ((batch + 1) * lanes >= orders.Length) break;
                    continue;
                }
                foreach (var worker in workers)
                {
                    if (worker == null) continue;
                    if (worker.Ordinary) stats.OrdinaryTours++;
                    stats.FreeMoves += worker.FreeMoves;
                    stats.ExitOptions += worker.ExitOptions;
                    stats.DrawTransfers += worker.DrawTransfers;
                    stats.SlideTransfers += worker.SlideTransfers;
                    stats.StirTransfers += worker.StirTransfers;
                    foreach (var (key, point) in worker.Saved)
                    {
                        var bank = worker.Ordinary ? _cache.Ordinary : _cache.Bank;
                        if (!bank.TryGetValue(key, out var stops)) bank[key] = stops = new List<Stop>();
                        var at = point.At + (point.Tail?.End ?? default);
                        var twin = stops.FindIndex(s => s.At.DistanceTo(point.At) < .2f &&
                            Math.Abs(s.Health - point.Health) < .1f &&
                            Math.Abs(TierRules.DeltaAngle(s.Angle,point.Angle)) < 2 &&
                            (s.At + (s.Tail?.End ?? default)).DistanceTo(at) < .2f);
                        if (twin >= 0 && stops[twin].Cost <= point.Cost) continue;
                        if (twin >= 0) stops.RemoveAt(twin);
                        stops.Add(point);
                        stops.Sort((a, b) => a.Cost.CompareTo(b.Cost));
                        if (stops.Count > 8) stops.RemoveAt(8);
                    }
                }
                stats.GeometryLanes = Math.Max(stats.GeometryLanes, Math.Min(used,lanes));
                stats.PeakWorkers = Math.Max(stats.PeakWorkers, Math.Min(used,lanes));
                foreach (var hit in hits.Where(h => h != null).SelectMany(h => h).OrderBy(h => h.Cost))
                {
                    // The soft cut-off stops expansion. A slower sibling
                    // must not discard a finished route awaiting verification.
                    if ((verificationExpired ?? expired)()) break;
                    if (hit.Cost > ceiling() + .000001) break;
                    var steps = hit.Steps();
                    var trace = new List<RecipeStep>();
                    var plan = new RecipePlan(_request.Snapshot.Sequence, _request.Target.Id, steps, "", _request.Compound!.Goals[0].Tier);
                    stats.GeometryReplays++;
                    if (!RecipeReplay.Run(_request, plan, trace:trace, correctFinalPour:false).Success) continue;
                    if (submit(trace.ToArray())) break;
                }
            }
            stats.GeometryPrefixes += expanded;
            stats.TourDepths = counts;
            return expanded;
        }

        private sealed partial class LegSearch
        {
            private readonly EffectTour _tour;
            private readonly BrewingSimulator _sim;
            private readonly Func<bool> _expired;
            private readonly double _limit, _weight;
            private readonly int _width, _seed;
            private readonly bool _stride, _frugal, _repair, _scout, _bridge;
            internal readonly bool Ordinary;
            internal int FreeMoves;
            internal int ExitOptions, DrawTransfers, SlideTransfers, StirTransfers;
            private readonly float _angle, _reserve;
            private readonly WorldSnapshot _world;
            private readonly Point2 _home;
            internal long Expanded;
            internal int Reached;
            internal readonly List<((int, int), Stop)> Saved = new();

            internal LegSearch(EffectTour tour, Func<bool> expired, int pass, int seed, double limit, bool frugal, bool ordinary, bool repair = false, bool scout = false, bool bridge = false)
            {
                _tour = tour; _expired = expired; _seed = seed;
                Ordinary = ordinary;
                _repair = repair;
                _scout = scout;
                _bridge = bridge;
                _frugal = frugal && !ordinary;
                _stride = !ordinary && !frugal && seed % 4 == 3;
                _limit = limit; _angle = tour._angle;
                _reserve = frugal ? tour._reserve : tour._request.SafeOnly ? Math.Max(tour._reserve, (seed % 4) * .035f) : 0;
                _home = tour._home; _world = tour._world;
                _width = Math.Min(26, 7 + pass * (frugal ? 4 : 3) + (seed % 3) * 2);
                _weight = (seed % 5) switch { 0 => 2.3, 1 => 3.7, 2 => 1.85, 3 => 6.5, _ => 2.7 };
                if (scout)
                {
                    _width = Math.Min(14, 7 + seed % 8);
                    _weight = 3.5 + seed % 4;
                    if (tour._request.SafeOnly) _reserve = Math.Max(_reserve, .13f + .06f * (seed % 3));
                }
                if (bridge)
                {
                    _width = Math.Min(32, 14 + seed % 17);
                    _weight = 1.9 + .45 * (seed % 5);
                }
                _sim = new BrewingSimulator(_world.Map, _world.Physics, tour._token, tour._request.AllowVortex,
                    _world.SpatialIndex, false);
            }

            internal List<Stop> Follow(EffectGoal[] order, double[] floor)
            {
                var brew = _tour._request.Snapshot.Brew!;
                var layer = new List<Stop> { new Stop(brew.Position, brew.Health, angle:brew.Angle) };
                var mask = 0;
                int begin = 0;
                if (_scout)
                {
                    int prefix = 0;
                    for (int k = 0; k < order.Length - 1; ++k)
                    {
                        int bit = _tour._bits[order[k]];
                        prefix |= bit;
                        var cache = _tour._cache;
                        var pool = new List<Stop>();
                        if (cache.Ordinary.TryGetValue((prefix,bit), out var plain)) pool.AddRange(plain);
                        if ((!Ordinary || _tour._stock.Length == _tour._ordinary.Length) &&
                            cache.Bank.TryGetValue((prefix,bit), out var known)) pool.AddRange(known);
                        if (pool.Count == 0) continue;
                        begin = Reached = k + 1;
                        mask = prefix;
                        layer = pool.OrderBy(s => s.Cost + (_seed % 2 == 0 ? 4 * s.Count : 0)).Take(6).ToList();
                    }
                }
                else if (_stride)
                {
                    for (int i = 0; i < order.Length - 1; ++i) mask |= _tour._bits[order[i]];
                    if (_tour._cache.Bank.TryGetValue((mask,_tour._bits[order[^2]]),out var known))
                    {
                        begin = Reached = order.Length - 1;
                        layer = new List<Stop>(known);
                    }
                    else mask = 0;
                }
                for (int i = begin; i < order.Length; i++)
                {
                    if (_expired()) return new List<Stop>();
                    var next = i + 1 < order.Length ? order[i + 1] : null;
                    int bit = _tour._bits[order[i]];
                    mask |= bit;
                    var bank = Ordinary ? _tour._cache.Ordinary : _tour._cache.Bank;
                    bank.TryGetValue((mask,bit), out var shared);
                    if (_scout || !Ordinary && (_frugal || _seed % 4 == 0)) shared = null;
                    if (shared != null && _seed % 3 == 1 && next != null)
                    {
                        layer = new List<Stop>(shared);
                        continue;
                    }
                    if (layer.Count > 0) layer = Leg(layer, order[i], next, floor[i+1]);
                    if (layer.Count > 0 && next != null && _tour._options.MemoryMiB >= 128)
                    {
                        // The short screen prevents a fragile first crossing
                        // from spoiling every permutation that reuses it.
                        var start = _tour._request;
                        var query = new SearchRequest(_world, start.Snapshot, order[0].Target, order[0].Radius,
                            Polyline.Empty, start.RotatePathOnPour, false, start.Revision, allowVortex:start.AllowVortex,
                            allowRotationSalts:start.AllowRotationSalts, maxTargetTier:order[0].Tier,
                            compound:new CompoundSpec(order.Take(i + 1)), rainbowCap: start.RainbowCap);
                        var probe = start.SafeOnly ? _sim.WithSpoonFrames(30,.35f) : _sim;
                        var other = _sim.WithRenderCadence(30, .7f);
                        int saved = 0;
                        var passed = _scout && start.SafeOnly ? new List<Stop>() : null;
                        var edge = passed == null ? null : _sim.WithSpoonFrames(30, 0);
                        foreach (var s in layer.OrderBy(p => p.Cost).Take(passed == null ? 4 : 8))
                        {
                            var marker = s;
                            while (marker.Parent != null && marker.Step?.Action != RecipeAction.Collect) marker = marker.Parent;
                            var plan = new RecipePlan(start.Snapshot.Sequence, query.Target.Id, marker.Steps(), "", order[0].Tier);
                            var replay = RecipeReplay.Run(query, plan, simulator:probe, correctFinalPour:false);
                            if (!replay.Success || replay.MinimumHealth <= _tour._reserve) continue;
                            if (start.SafeOnly)
                            {
                                var test = RecipeReplay.Run(query, plan, simulator:other, correctFinalPour:false);
                                if (!test.Success || test.MinimumHealth <= _tour._reserve) continue;
                            }
                            if (edge != null)
                            {
                                var early = RecipeReplay.Run(query, plan, simulator:edge, correctFinalPour:false);
                                if (!early.Success || early.MinimumHealth <= _tour._reserve) continue;
                                passed!.Add(s);
                            }
                            Saved.Add(((mask,bit),s));
                            if (++saved >= (passed == null ? 2 : 4)) break;
                        }
                        // Do not extend a prefix that already failed the
                        // frame screen. Other lanes can still repair it.
                        if (passed != null) layer = passed;
                    }
                    if (shared != null && next != null) layer.AddRange(shared);
                    if (!Ordinary && !_frugal && next != null && _seed % 4 == 2 &&
                        _tour._cache.Ordinary.TryGetValue((mask,bit), out var cheap))
                        layer.AddRange(cheap);
                    if (layer.Count != 0) Reached = i + 1;
                }
                return layer;
            }

            private Stop? Pour(Stop p, Point2 end)
            {
                var distance = p.At.DistanceTo(end);
                if (distance < .01f) return null;
                var move = _sim.Pour(p.At, end, _home, p.Angle, _world.BaseAngle,
                    _world.PourDegreesPerUnit, p.Health, out var angle);
                if (!move.Success || move.Minimum <= _reserve) return null;
                var tail = p.Tail;
                if (tail != null && _tour._request.RotatePathOnPour && p.Angle != angle)
                    tail = tail.Rotate(BrewingSimulator.PourRotation(p.At,end,_home,p.Angle,
                        _world.BaseAngle,_world.PourDegreesPerUnit));
                return new Stop(end, move.Health, p, new RecipeStep("base:" + _tour._request.Snapshot.BaseId,
                    "倒基底液", 0, "加水到标记处", end, RecipeAction.Pour, angle, distance, false), tail:tail);
            }

            private Stop? Travel(Stop p, Material? m, float grind = 1, float stop = -1)
            {
                Expanded++;
                var path = m == null ? p.Tail! : m.Profile.AtGrind(grind);
                bool partial = stop > 0 && stop < path.Length - .002f;
                bool crystal = m?.Profile.Definition.IsTeleportation == true;
                float hp;
                Point2 at;
                if (crystal)
                {
                    if (partial) return null;
                    var flight = _sim.Teleport(p.At, path, p.Angle, p.Health);
                    at = p.At + path.End;
                    hp = flight.Health;
                    if (!flight.Success || flight.Minimum <= _reserve || !_sim.InitialPositionAllowed(at)) return null;
                }
                else
                {
                    var step = RecipeReplay.Stir(_world.Physics, _sim, p.At, partial ? path.Prefix(stop) : path,
                        p.Angle, p.Health, null);
                    if (!step.Success || step.Minimum <= _reserve) return null;
                    at = step.EndPosition;
                    hp = step.Health;
                }
                var tail = partial ? path.TailRelative(stop) : null;
                var action = new RecipeStep(m?.Item.Id ?? "", m?.Item.Name ?? "沿余路搅拌", m == null ? 0 : grind,
                    partial ? "搅到标记处，保留余路" : "冷锅搅到底", at, m == null ? RecipeAction.Stir : RecipeAction.Ingredient,
                    p.Angle, partial ? stop : path.Length, !partial, isTeleportation:crystal);
                return new Stop(at, hp, p, action, m?.Item.BasePrice ?? 0, tail);
            }

            private readonly struct Move
            {
                internal readonly Stop Parent;
                internal readonly Material Item;
                internal readonly float Grind;
                internal readonly Point2 End;
                internal readonly double Rank;
                internal Move(Stop p, Material m, float grind, Point2 end, double rank)
                { Parent = p; Item = m; Grind = grind; End = end; Rank = rank; }
            }

            private List<Stop> Leg(List<Stop> incoming, EffectGoal goal, EffectGoal? next, double remaining)
            {
                var target = goal.Target.Position;
                bool rotate = goal.Tier > 1 && _tour._salts.Length != 0;
                var aim = AimRadius(_world, goal, rotate ? goal.Target.Rotation : _angle, out var outer);
                var inner = goal.Tier == 3 ? 0 : Math.Max(0, 2 * aim - outer);
                var radius = goal.Tier == 3 ? outer * .68f : Math.Min(outer - .045f, aim + .08f);
                var hits = new List<Stop>();
                if (radius <= 0) return hits;
                var fringe = new List<Stop>();
                var moves = new List<Move>();
                var seen = new Dictionary<(int,int,int), double>();
                _tour._cache.Fields.TryGetValue(goal, out var field);
                if (_repair ? _seed%5 == 0 : _stride || _frugal || (Ordinary ? _seed % 3 == 0 : _seed % 3 != 2)) field = null;
                bool directed = (_repair && _seed%4!=0 || Ordinary && _seed%3==0) &&
                    _tour._cache.Inward.ContainsKey(goal);
                if (_scout)
                {
                    directed = _tour._cache.Inward.ContainsKey(goal) && _seed % 3 != 2;
                    if (!directed) _tour._cache.Fields.TryGetValue(goal, out field);
                }
                if (directed) field = _tour._cache.Inward[goal];
                if (_bridge && _tour._cache.Fine.TryGetValue(goal, out var precise))
                {
                    directed = true;
                    field = precise;
                }
                // Extra portal entries can displace useful cheap approaches.
                // Keep the original directed beam on some workers and give
                // transfers a separate arrival list on the exploratory lanes.
                bool transfers = directed && (rotate || (_repair ? _seed % 2 == 0 : _seed % 5 == 0));
                var gates = _tour._gates.Where(g => _tour.Gap(g.ExitCenter, target) + 2 < _tour.Gap(g.EntryCenter, target))
                    .OrderBy(g => _tour.Gap(g.ExitCenter, target)).Take(5).ToArray();

                if (directed)
                    gates = _tour._gates.Where(g => field!.DistanceAt(g.ExitCenter,.35f)+1 <
                        field.DistanceAt(g.EntryCenter,.35f)+g.ColliderRadius*2).ToArray();

                double Distance(Point2 p)
                {
                    // A radial pull can be lethal through the outer wall.
                    // On escape lanes charge real distance until a safe
                    // inward move actually succeeds. A projected endpoint
                    // alone makes every point on a blocked ray look close.
                    if (_bridge && field != null)
                    {
                        var cost = field.DistanceAt(p, .14f + .12f * (_seed % 6));
                        if (float.IsFinite(cost)) return cost;
                    }
                    if (_stride && !_scout && !directed) return p.DistanceTo(target);
                    double gap = _tour.Gap(p, target);
                    if (field != null)
                    {
                        var walk = field.DistanceAt(p, .45f);
                        if (float.IsFinite(walk)) return .8 * walk + .2 * gap;
                    }
                    foreach (var gate in gates)
                        gap = Math.Min(gap, p.DistanceTo(gate.EntryCenter) + _tour.Gap(gate.ExitCenter, target) + 1);
                    return gap;
                }

                bool escape = _scout ? _seed % 3 != 0 : Ordinary ? _seed % 3 == 1 : !_frugal && (_stride || _seed % 4 == 1 || _seed % 5 == 3);
                double Rank(Stop p) => (escape ? .12 : 1) * p.Cost + _weight * Distance(p.At) + (1 - p.Health) * 4;
                if (_bridge) escape = false;
                bool sweep = _bridge || _scout || _repair && _seed % 3 != 0;
                ObstaclePotential? onward = null;
                if (sweep && next != null && !_tour._cache.Inward.TryGetValue(next, out onward))
                    _tour._cache.Fields.TryGetValue(next, out onward);
                double Future(Stop p)
                {
                    if (next == null) return p.Cost;
                    if (sweep) return p.Cost + 2.1 * TailDistance(p, next.Target.Position, onward) + 7 * (1 - p.Health);
                    var end = p.At + (p.Tail?.End ?? default);
                    return p.Cost + 1.65 * _tour.Gap(end, next.Target.Position) + (1 - p.Health) * (_frugal ? 3 : 9);
                }

                bool Collect(Stop? p)
                {
                    if (p == null || p.Cost + remaining - (p.Tail?.Length ?? 0) * _tour._rate > _limit + .00001) return false;
                    var d = p.At.DistanceTo(target);
                    if (d > outer - (goal.Tier == 3 ? .008f : .025f) ||
                        goal.Tier == 1 && p.Angle == _angle && d < inner + .025f) return false;
                    return CollectAt(p, goal, next, hits, d, rotate);
                }

                void Contact(Stop p)
                {
                    Collect(p);
                    var v = _home - p.At;
                    if (v.Length < .025f) return;
                    var unit = v / v.Length;
                    var offset = target - p.At;
                    var normal = Point2.Cross(unit, offset);
                    var disc = radius * radius - normal * normal;
                    if (disc < 0) return;
                    var mid = Point2.Dot(unit, offset);
                    float half = MathF.Sqrt(disc);
                    foreach (var s in new[] { mid - half, mid + half })
                        if (s > .025f && s <= v.Length) Collect(Pour(p, p.At + unit * s));
                }

                // Both stops can be valuable. The shorter grind pays for
                // no tail, the longer one can cross another region for free.
                void Split(Stop p, Material? item)
                {
                    var path = item == null ? p.Tail! : item.Profile.Full;
                    var delta = target - p.At;
                    if (path.Bounds.Expand(radius).Contains(delta))
                        ReachabilitySearch.InsideDisk(path, delta, radius, .015f, path.Length, arc =>
                        {
                            if (goal.Tier == 1 && p.Angle == _angle && (path.AtDistance(arc)-delta).Length < inner + .04f) return false;
                            bool hit = false;
                            if (item != null && arc >= path.Length * item.Profile.Definition.UngroundFraction)
                                hit = Collect(Travel(p, item, item.Profile.GrindAtArc(arc)));
                            if (item == null || !item.Profile.Definition.IsTeleportation && (next != null || !hit))
                                hit |= Collect(Travel(p, item, stop:arc));
                            return hit;
                        });
                }

                int followUps = 0;
                void AfterGate(Stop p, List<Stop> arrivals)
                {
                    FinishMove(p, arrivals);
                    if (p.Tail == null || !sweep || followUps++ >= 3 || _expired()) return;
                    DrawStroke(p, null, target, radius, s => FinishMove(s, arrivals));
                    PourPortals(p, gates, Distance, s => FinishMove(s, arrivals));
                }

                void FinishMove(Stop p, List<Stop> arrivals)
                {
                    Contact(p);
                    if (p.Tail != null)
                    {
                        Split(p, null);
                        var end = Travel(p, null);
                        if (end == null) return;
                        p = end;
                        Contact(p);
                    }
                    arrivals.Add(p);
                }

                int bends = 0, trims = 0, turns = 0;
                var alternatives = new List<Stop>();
                void Adjust(Stop p, Material? item, List<Stop> arrivals)
                {
                    void Offer(Stop stop) => FinishMove(stop, arrivals);
                    DrawStroke(p, item, target, radius, Offer);
                    if (sweep) StirIntoGate(p, item, gates, Distance, target, s => AfterGate(s, arrivals));
                    if (bends >= 2 || _tour._gates.Length == 0 || _expired()) return;
                    var path = item == null ? p.Tail! : item.Profile.Full;
                    foreach (var gate in _tour._gates)
                    {
                        var center = gate.ColliderCenter - p.At - _world.Physics.Offset.Rotate(p.Angle);
                        var reach = gate.ColliderRadius + _world.Physics.Radius - .1f;
                        if (!path.Bounds.Expand(reach).Contains(center)) continue;
                        if (ReachabilitySearch.InsideDisk(path, center, reach, .025f, path.Length, arc =>
                        {
                            var pivot = Travel(p, item, stop:arc);
                            if (pivot == null || _sim.TouchingVortex(pivot.At, pivot.Angle, 0) != gate) return false;
                            var through = _tour.Gap(gate.ExitCenter, target) < _tour.Gap(pivot.At, target);
                            Steer(pivot, gate, target, through, Offer);
                            bends++;
                            return true;
                        })) break;
                    }
                }

                void Handoff(Stop p)
                {
                    Contact(p);
                    if (Ordinary && _tour._request.AllowVortex && bends < 2 &&
                        _sim.TouchingVortex(p.At, p.Angle, 0) is { } gate)
                    {
                        bends++;
                        if (Teleport(p, gate) is { } exit) FinishMove(exit, fringe);
                        else Steer(p, gate, target, true, s => FinishMove(s, fringe));
                    }
                    if (transfers && gates.Length != 0 && (p.Tail != null || p.Count >= _tour._options.MaxIngredients))
                        PourPortals(p, gates, Distance, s => FinishMove(s, fringe));
                    if (p.Tail == null) { fringe.Add(p); return; }
                    Split(p, null);
                    if (rotate) AimStroke(p, null, target, goal.Target.Rotation, null, Collect);
                    Portals(p, null, fringe);
                    if ((Ordinary || sweep) && fringe.Count < 4) Adjust(p, null, fringe);
                    var end = Travel(p, null);
                    if (end != null) { Contact(end); fringe.Add(end); }
                }

                foreach (var p in incoming)
                {
                    Handoff(p);
                    if (transfers && p.Tail != null && fringe.Count <= _width)
                        SlideEntry(p, gates, Distance, s => FinishMove(s, fringe));
                    var projection = _tour.ClosestPour(p.At, target);
                    if (projection.DistanceTo(_home) > .1f && Pour(p, projection) is { } projected) Handoff(projected);
                    if (Pour(p, _home) is { } reset) Handoff(reset);
                    if (p.At.DistanceTo(_home) > 2 && Pour(p, (p.At + _home) * .5f) is { } half) Handoff(half);
                }

                // The portal entry can precede even the shortest grind.
                // Heat at the entry, translate the unspent suffix to the
                // exit, and replay it before buying another ingredient.
                void Portals(Stop p, Material? m, List<Stop> arrivals)
                {
                    if (gates.Length == 0 || m?.Profile.Definition.IsTeleportation == true) return;
                    var path = m == null ? p.Tail! : m.Profile.Full;
                    foreach (var g in gates)
                    {
                        var center = g.ColliderCenter - p.At - _world.Physics.Offset.Rotate(p.Angle);
                        float reach = g.ColliderRadius + _world.Physics.Radius - .16f;
                        bool canAim = transfers && turns < 2 && _tour._salts.Length != 0 &&
                            center.Length <= path.Length + 2 * _world.Physics.Offset.Length;
                        if ((!canAim && !path.Bounds.Expand(reach).Contains(center)) ||
                            (directed ? field!.DistanceAt(g.ExitCenter,.35f)+1 > field.DistanceAt(p.At,.35f)
                                      : _tour.Gap(g.ExitCenter,target) + 3 > _tour.Gap(p.At,target))) continue;
                        if (canAim &&
                            AimStroke(p, m, g.ColliderCenter, p.Angle, g, s => { FinishMove(s, alternatives); return true; }))
                            turns++;
                        ReachabilitySearch.InsideDisk(path, center, reach, .02f, path.Length, arc =>
                        {
                            var start = Travel(p, m, stop:arc);
                            if (start == null || _sim.TouchingVortex(start.At, start.Angle, 0) != g) return false;
                            var exit = Teleport(start, g);
                            if (exit == null)
                            {
                                if (Ordinary && bends < 2 && !_expired())
                                {
                                    bends++;
                                    Steer(start, g, target, true, s => FinishMove(s, arrivals));
                                }
                                return false;
                            }
                            if (transfers && exit.Tail != null && m != null && trims < 3 && !_expired())
                            {
                                trims++;
                                ExitCuts(p, m, g, arc, target, Distance, s => FinishMove(s, alternatives));
                            }
                            if (sweep && exit.Tail != null && followUps < 3)
                            {
                                AfterGate(exit, alternatives);
                                return true;
                            }
                            if (exit.Tail != null) Split(exit, null);
                            var result = exit.Tail == null ? exit : Travel(exit, null);
                            if (result == null) return false;
                            Contact(result);
                            arrivals.Add(result);
                            return true;
                        });
                    }
                }

                fringe.AddRange(alternatives);
                alternatives.Clear();
                int steps = Math.Min(_tour._options.MaxIngredients, 12 + (int)(fringe.Select(p => _stride ?
                    p.At.DistanceTo(target) : _tour.Gap(p.At, target))
                    .DefaultIfEmpty(0).Min() / 2.6));
                // An apparently short radial return may be blocked. Budget
                // a detour using the obstacle field, within the paid cap.
                if (_bridge && field != null && fringe.Count != 0)
                {
                    var walk = fringe.Min(s => field.DistanceAt(s.At, .15f));
                    if (float.IsFinite(walk))
                        steps = Math.Min(_tour._options.MaxIngredients, Math.Max(steps, 12 + (int)(walk / 2.6f)));
                }
                int first = -1;
                for (int depth = 0; depth < steps && fringe.Count != 0; depth++)
                {
                    if (_expired()) break;
                    if (hits.Count != 0 && first < 0) first = depth;
                    if (first >= 0 && depth > first + (_repair ? 2 + _seed%3 : _scout ? 0 : _seed%2)) break;
                    if (_scout && hits.Count >= 3) break;
                    var chosen = new HashSet<(int,int,int)>();
                    var arrivals = new List<Stop>();
                    moves.Clear();
                    bends = trims = turns = followUps = 0;
                    foreach (var p in fringe.OrderBy(Rank))
                    {
                        // steps bounds this leg. Count is cumulative across
                        // all legs and is limited only by the whole-pot cap.
                        if (p.Count >= _tour._options.MaxIngredients || !chosen.Add(StateCell(p.At, .55f,p.Angle))) continue;
                        if (chosen.Count > _width || _expired()) break;
                        if (transfers && chosen.Count == 1 && (_repair || depth == 0))
                            SlideEntry(p, gates, Distance, s => FinishMove(s, alternatives));
                        if (transfers && chosen.Count <= 5 && gates.Length > 0)
                            PourPortals(p, gates, Distance, s => FinishMove(s, alternatives));
                        var before = _tour.ClosestPour(p.At, target);
                        if (depth > 0 && before.DistanceTo(p.At) > 2)
                        {
                            var pull = _stride ? p.At + (before-p.At) * (.25f + ((_seed + depth) % 7)*.125f) : before;
                            if ((_frugal || !seen.ContainsKey(PourCell(p,pull))) && Pour(p, pull) is { } inward)
                            {
                                arrivals.Add(inward);
                                if (!_frugal) seen[StateCell(pull,1.4f,inward.Angle)] = p.Cost;
                            }
                        }
                        if (directed && p.At.DistanceTo(_home)>2)
                        {
                            // Find the best bend along the whole radial segment.
                            // Only the simulator may authorize the actual pull.
                            var ray = _home-p.At;
                            float length=ray.Length;
                            var unit=ray/length;
                            var top=field!.DistanceAt(p.At,.55f);
                            float best=0;
                            for (float r=1;r<length;r+=field.CellSize)
                            {
                                float score=field.DistanceAt(p.At+unit*r,.55f);
                                if (score<top-.06f) { top=score; best=r; }
                            }
                            for (int k=0;k<4 && best>.5f;k++,best*=.64f)
                            {
                                var point = p.At + unit*best;
                                var key = PourCell(p,point);
                                if (seen.TryGetValue(key,out var old) && old<=p.Cost) continue;
                                if (Pour(p,point) is not { } stop) continue;
                                seen[key]=p.Cost;
                                arrivals.Add(stop);
                                Contact(stop);
                                break;
                            }
                        }
                        else if (_repair && depth > 0 && p.At.DistanceTo(_home) > 3)
                        {
                            // A short inward pull can expose a bend even when
                            // the projection on the target ray crosses a wall.
                            var radial = _home - p.At;
                            float f = Math.Min(1,(1.5f + ((_seed + depth)%6)*1.8f)/radial.Length);
                            var at = p.At + radial*f;
                            if (!seen.ContainsKey(PourCell(p,at)) && Pour(p,at) is { } bent)
                            {
                                seen[StateCell(at,1.4f,bent.Angle)]=p.Cost;
                                arrivals.Add(bent);
                            }
                        }
                        bool efficient = Ordinary && _seed % 3 == 2;
                        double initialGap = efficient ? Distance(p.At) : 0;
                        foreach (var m in Ordinary ? _tour._ordinary : _tour._stock)
                        {
                            var price = p.Cost + m.Item.BasePrice;
                            if (price > _limit + .000001) break;
                            if (!p.Available(m)) continue;
                            Split(p, m);
                            if (rotate && turns < 3 && p.At.DistanceTo(target) <= m.Reach + .001f &&
                                AimStroke(p, m, target, goal.Target.Rotation, null, Collect)) turns++;
                            if (arrivals.Count < _width) Portals(p, m, arrivals);
                            void Add(float grind)
                            {
                                var end = p.At + m.Profile.EndAtGrind(grind);
                                var cell = StateCell(end,1.4f,p.Angle);
                                if (seen.TryGetValue(cell, out var old) && old <= price) return;
                                var distance = Distance(end);
                                var priority = (escape ? .02 : 1) * p.Cost + m.Item.BasePrice + _weight * distance;
                                // Occasionally pursue reach before price, e.g. crossing
                                // a narrow barrier with a crystal rather than stalling.
                                if (escape && m.Profile.Definition.IsTeleportation)
                                    priority -= (_seed % 5 == 3 ? .90 : .84) * m.Item.BasePrice;
                                if (escape) priority += (1 - p.Health) * 12;
                                // Reward progress per gold on a subset of
                                // lanes. Keep detours in the other beams.
                                if (efficient && distance < initialGap)
                                    priority -= 12 * Math.Min(1, (initialGap - distance) / m.Item.BasePrice);
                                if (_frugal && _seed % 5 == 3 && m.Profile.Definition.IsTeleportation)
                                    priority -= .84 * m.Item.BasePrice;
                                if (_stride && !_scout)
                                    priority = distance * 6 + Math.Min(m.Item.BasePrice, 14) + 5 * (1 - p.Health);
                                moves.Add(new Move(p, m, grind, end, priority));
                            }
                            Add(1);
                            Add(_repair ? ((_seed*7+depth*11)%17)/17f : (_seed % 4) * .21f);
                            if (_stride && m.Profile.Definition.IsTeleportation) Add((_seed % 11) * .05f);
                        }
                    }
                    moves.Sort((a,b) => a.Rank.CompareTo(b.Rank));
                    if ((Ordinary || sweep) && hits.Count == 0)
                    {
                        var probed = new HashSet<Material>();
                        foreach (var move in moves)
                        {
                            if (_expired() || probed.Count >= 5) break;
                            if (probed.Add(move.Item)) Adjust(move.Parent, move.Item, arrivals);
                        }
                        if (sweep && _tour._ordinary.Length < 5 && hits.Count == 0 && !_expired())
                        {
                            // With just a few herbs, use the remaining trials
                            // for different starts. A partial return may put
                            // the same gate outside the next stroke's fan.
                            var starts = new HashSet<(Stop,Material)>();
                            var distinctItems = new HashSet<Material>();
                            foreach (var move in moves)
                            {
                                if (starts.Count >= 5 || _expired()) break;
                                if (starts.Add((move.Parent,move.Item)) && !distinctItems.Add(move.Item))
                                    Adjust(move.Parent, move.Item, arrivals);
                            }
                        }
                    }
                    chosen.Clear();
                    if (!Ordinary && !_frugal && hits.Count == 0 && (_seed % 2 == 0 || depth > 3))
                    {
                        // Keep a separate far-reaching escape from a cheap
                        // but blocked corridor. Still charge its actual price.
                        foreach (var jump in moves.Where(m => m.Item.Profile.Definition.IsTeleportation)
                            .OrderBy(m => _tour.Gap(m.End,target) + .007 * (m.Item.Item.BasePrice + m.Parent.Cost)).Take(10))
                        {
                            if (chosen.Count >= 2) break;
                            var cell = StateCell(jump.End,.75f,jump.Parent.Angle);
                            if (chosen.Contains(cell)) continue;
                            var at = Travel(jump.Parent, jump.Item, jump.Grind);
                            if (at == null) continue;
                            chosen.Add(cell);
                            Contact(at);
                            arrivals.Add(at);
                        }
                    }
                    int trials = 0;
                    foreach (var move in moves)
                    {
                        if (chosen.Count >= _width || _expired() || !_frugal && ++trials > _width * 30) break;
                        var cell = StateCell(move.End,.75f,move.Parent.Angle);
                        if (chosen.Contains(cell)) continue;
                        var at = Travel(move.Parent, move.Item, move.Grind);
                        if (at == null) continue;
                        chosen.Add(cell);
                        seen[StateCell(at.At,1.4f,at.Angle)] = at.Cost;
                        Contact(at);
                        arrivals.Add(at);
                    }
                    arrivals.AddRange(alternatives);
                    alternatives.Clear();
                    fringe = arrivals;
                }

                var diverse = new HashSet<(int,int,int,int,int)>();
                return hits.OrderBy(Future).Where(s =>
                {
                    var (x,y) = Cell(s.At, 2);
                    var (u,v) = Cell(s.At + (s.Tail?.End ?? default), 2);
                    return diverse.Add((x,y,u,v,AngleBin(s.Angle)));
                }).Take(next == null ? 3 : _width).ToList();
            }

            // Co-located bottles can spend very different amounts of salt
            // at the next effect. Preserve distinct orientation classes.
            private static int AngleBin(float angle) => (int)Math.Round(TierRules.DeltaAngle(0,angle)/5);
            private static (int,int,int) StateCell(Point2 point,float scale,float angle)
            {
                var (x,y) = Cell(point,scale);
                return (x,y,AngleBin(angle));
            }
            private (int,int,int) PourCell(Stop p,Point2 end) => StateCell(end,1.4f,p.Angle +
                BrewingSimulator.PourRotation(p.At,end,_home,p.Angle,_world.BaseAngle,_world.PourDegreesPerUnit));

            private static (int,int) Cell(Point2 point, float scale) =>
                ((int)Math.Round(point.X * scale), (int)Math.Round(point.Y * scale));
        }
    }
}
