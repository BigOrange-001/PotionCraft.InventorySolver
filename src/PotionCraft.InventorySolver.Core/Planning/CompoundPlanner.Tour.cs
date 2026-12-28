using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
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
        private readonly HashSet<string> _scarce;
        private readonly double _rate;
        private readonly VortexDefinition[] _gates;
        // Equal visited sets can share a prefix ending on the same effect.
        // Keep the whole state (including the paid tail and stock history).
        // Workers read a stable generation and merge only between batches.
        internal sealed class Cache
        {
            internal bool UseTravel;
            internal MotionCache? Motion;
            internal StrokeFailures? Strikes;
            internal StrokeFailures? BadStarts;
            internal readonly WeakBranches Weak = new();
            internal readonly Routes Choices = new();
            internal readonly RaceStarts Starts = new();
            internal readonly Connections Joins = new();
            internal readonly Repairs Refits = new();
            internal readonly RecipeExchange Exchange = new();
            internal readonly Retuning Tuning = new();
            internal readonly Courses Sailing = new();
            internal readonly OrderSelection Selection = new();
            internal Corridors? Prices;
            internal readonly Dictionary<EffectGoal, IngredientCostField> Paid = new();
            internal readonly HashSet<RecipeStep[]> Failures = new(new SameOperations());
            internal PairIndex? Pairs;
            internal Competition? Race;
            internal LongChainBank? LongPaths;
            internal readonly ChainCounts Chains = new();
            internal readonly Dictionary<EffectGoal, ObstaclePotential> Fields = new();
            internal readonly Dictionary<EffectGoal, ObstaclePotential> Inward = new();
            internal readonly Dictionary<(int, int), List<Stop>> Bank = new();
            internal readonly Dictionary<(int, int), List<Stop>> Ordinary = new();
        }
        private readonly Cache _cache;
        private readonly MotionCache? _motion;
        private readonly Dictionary<EffectGoal, int> _bits;
        internal sealed class Material
        {
            internal readonly InventoryEntry Item;
            internal readonly IngredientPathProfile Profile;
            internal readonly float Reach, Span;
            internal Material(InventoryEntry item, IngredientDefinition definition)
            {
                Item = item;
                Profile = IngredientPathProfile.For(definition, item.Count);
                Reach = Profile.MaxTravel;
                var box = Profile.Full.Bounds;
                Span = new Point2(box.MaxX - box.MinX, box.MaxY - box.MinY).Length;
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
            internal ChainTrace? Trace;
            internal int Warnings;
            internal readonly int SaltTag;
            internal readonly int Collected;
            internal Stop(Point2 at, float hp, Stop? parent = null, RecipeStep? step = null,
                double price = 0, Polyline? tail = null, float angle = 0)
            {
                At = at; Health = hp; Parent = parent; Step = step;
                Angle = step?.ExpectedAngle ?? angle;
                Count = (parent?.Count ?? 0) + (step?.Action == RecipeAction.Ingredient ? 1 : 0);
                Cost = (parent?.Cost ?? 0) + price;
                SaltTag=parent?.SaltTag ?? 0;
                Collected=(parent?.Collected ?? 0)+(step?.Action==RecipeAction.Collect ? 1 : 0);
                if (step?.Action==RecipeAction.Salt)
                    SaltTag=unchecked(SaltTag+step.IngredientId.GetHashCode()*step.Amount);
                Tail = tail;
                Trace = parent?.Trace;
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
            if (options.MemoryMiB>=128)
            {
                if (cache.Motion==null || cache.Motion.World!=_world || cache.Motion.Vortex!=request.AllowVortex)
                    cache.Motion=new MotionCache(_world,request.AllowVortex,options.MemoryMiB);
                _motion=cache.Motion;
            }
            _home = _world.BasePosition;
            _angle = request.Snapshot.Brew!.Angle;
            _reserve = request.SafeOnly ? ReachabilitySearch.HealthReserve(_world.Physics) : 0;
            var entries = request.Snapshot.Inventory.Where(i => i.IsIngredient && i.Count > 0 &&
                !rules.Forbidden(i.Id) && i.PriceKnown && i.BasePrice > 0).ToDictionary(i => i.Id);
            _stock = _world.Ingredients.Where(d => entries.ContainsKey(d.Id))
                .Select(d => new Material(entries[d.Id], d)).OrderBy(m => m.Item.BasePrice).ToArray();
            _ordinary = _stock.Where(m => !m.Profile.Definition.IsTeleportation).ToArray();
            _travelStock = new Lazy<Dictionary<string, Material>>(() => _ordinary.ToDictionary(m => m.Item.Id));
            _reach = _ordinary.Select(m => m.Reach).DefaultIfEmpty().Max();
            _salts = request.AllowRotationSalts && !rules.ForbidsSalts
                ? request.Snapshot.Inventory.Where(s => s.Count > 0 && !rules.Forbidden(s.Id) &&
                    s.PriceKnown && (s.Id == _world.Salts.SunId || s.Id == _world.Salts.MoonId)).ToArray()
                : Array.Empty<InventoryEntry>();
            _scarce=new HashSet<string>(_stock.Where(m=>m.Item.Count<options.MaxIngredients)
                .Select(m=>m.Item.Id),StringComparer.Ordinal);
            _rate = _stock.Select(m => m.Item.BasePrice / Math.Max(.001, m.Reach * 1.001 + .02)).DefaultIfEmpty().Min();
            _gates = request.AllowVortex ? _world.Map.Vortexes.ToArray() : Array.Empty<VortexDefinition>();
        }

        private Point2 ClosestPour(Point2 p, Point2 target)
        {
            var delta = _home - p;
            return p + delta * Math.Clamp(Point2.Dot(target - p, delta) / Math.Max(.000001f, Point2.Dot(delta, delta)), 0, 1);
        }

        private float Gap(Point2 p, Point2 target) => ClosestPour(p, target).DistanceTo(target);

        // Only used to keep different inventory states in different beam
        // buckets. Availability and final replay still use the exact counts.
        private int Supply(Stop p)
        {
            if (_scarce.Count==0) return p.SaltTag;
            int key=p.SaltTag;
            for (var q=p;q?.Step!=null;q=q.Parent)
                if (q.Step.Action==RecipeAction.Ingredient &&
                    _scarce.Contains(q.Step.IngredientId))
                    key=unchecked(key+q.Step.IngredientId.GetHashCode()*q.Step.Amount);
            return key;
        }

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

        internal long Run(List<EffectGoal[]> paths, int round, ParallelOptions parallel, Func<bool> interrupted,
            Func<double> ceiling, Func<RecipeStep[],bool> submit, SearchDiagnostics stats,
            Func<bool>? verificationExpired = null, double deadline = double.PositiveInfinity)
        {
            if (_stock.Length == 0) return 0;
            Func<bool> expired=()=>interrupted() || Stopwatch.GetTimestamp()>=deadline;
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
            // Short slices keep their cheap opening. Larger jobs can build
            // the directed field even if they never request a second slice.
            if (paths[0].Length>=2 && (round>0 || _options.BudgetSeconds>=8) &&
                _options.MemoryMiB>=512 && _options.BudgetSeconds>=2 &&
                _cache.Prices == null && !expired())
                _cache.Prices = Corridors.Build(this, paths[0], parallel, expired);
            var prices = _cache.Prices;
            var reserve=prices!=null && paths[0].Length>=2 && _options.MemoryMiB>=512 &&
                _options.BudgetSeconds>=1 && !_request.Compound!.Auto
                ? _cache.LongPaths??=new LongChainBank() : null;
            // A short order can also have an expensive shared approach. Once the
            // early cold search has run, let verified arrivals compete for the
            // remaining budget while keeping independent whole-tour workers.
            bool relay = !longOrder && paths[0].Length>=2 && paths.Count>1 &&
                !_request.Compound!.Auto && _options.BudgetSeconds>=1.5 &&
                _options.MemoryMiB>=512 && lanes>=3 && round>=2;
            var race = (longOrder || relay) && paths.Count > 1 && prices != null
                ? _cache.Race??=new Competition() : null;
            if (race!=null)
            {
                foreach (var job in orders)
                    race.Labels[OrderKey(job.order)]=string.Join(">",job.order.Select(g=>g.Target.EffectId));
            }
            // Build once per goal, in the same clock and memory budget as the tour.
            // Parallel searches share completed fields, never a partially built table.
            // The ingredient graph is also useful when only two legal
            // orders remain. A long mixed-tier approach may need a cheap
            // detour before the expensive, tightly aligned finish.
            bool guide=prices!=null && paths[0].Length>=2 && lanes>=3;
            if ((race != null || guide) && round >= 2 && _options.MemoryMiB >= 1024 &&
                _world.Physics.InstantRegeneration && _cache.Paid.Count < paths[0].Length &&
                _options.BudgetSeconds >= 2 && !expired())
            {
                var profiles = _stock.Select(m => m.Profile).ToArray();
                var todo = paths[0].Where(g => !_cache.Paid.ContainsKey(g)).ToArray();
                Parallel.ForEach(todo, parallel, goal =>
                {
                    if (expired()) return;
                    var field = new IngredientCostField(_request, profiles, new MaterialCostLedger(_request.Snapshot),
                        _reserve, expired, goal);
                    if (field.Complete) lock (_cache.Paid) _cache.Paid[goal] = field;
                });
            }
            stats.IngredientFields = _cache.Paid.Count;
            if (prices != null && _cache.Pairs==null && !expired())
                _cache.Pairs=PairIndex.Build(_ordinary,expired);
            for (int batch = 0; !expired(); batch++)
            {
                var limit = ceiling();
                // The least-tried orders keep a share of each batch. The other workers
                // pursue the cheapest predicted complete tours, including unspent path.
                // Mixed-grade estimates have particularly uneven runtimes.
                // Leave work for lanes whose first order finishes quickly.
                bool refill=(race==null || relay) && lanes>=3 && _options.BudgetSeconds>=1.5 &&
                    _options.MemoryMiB>=512 && paths[0].Length>=2;
                int jobs = refill ? 4*lanes : race == null ? lanes :
                    Math.Max(lanes, Math.Min(orders.Length, lanes * 3));
                var selection=_cache.Selection;
                var active=selection.Choose(this,paths);
                var allowed=active==paths ? orders : orders.Where(o=>selection.Selected(OrderKey(o.order))).ToArray();
                stats.OrderActive=active.Count;
                stats.OrderWidenings=selection.Revisions;
                bool focus = race != null && race.Verified.Count > 0 &&
                    race.Attempts.Count>=Math.Min(5,active.Count);
                int independent = race == null ? 0 : Math.Min(active.Count, Math.Max(1, jobs / (focus ? 6 : 3)));
                var ranked = prices == null ? allowed : allowed.OrderBy(o => Estimate(o.order)).ToArray();
                var priority = focus ? OrderTrials(ranked.Select(o=>o.order).ToArray(),race!,independent)
                    : Array.Empty<EffectGoal[]>();
                var field = race == null ? allowed : (focus ?
                    priority.Select(path=>ranked.First(o=>o.order==path)) :
                    ranked.OrderBy(o=>race.Attempts.GetValueOrDefault(OrderKey(o.order))).Take(independent))
                    .Concat(ranked).Distinct().Take(jobs).ToArray();
                var departures = race == null ? Array.Empty<Checkpoint>()
                    : Departures(active, race, limit, jobs / (relay ? 4 : 2), focus);
                // Do not wait for all permutations before attempting to
                // finish a promising branch. Preserve the independent quota.
                var trials = focus ? _cache.Starts.Take(this, Math.Min(departures.Length,lanes / 2 + 1),
                    limit, stats) : Array.Empty<Trial>();
                var resume = reserve?.Take(Math.Max(1, lanes / 6)) ?? Array.Empty<Checkpoint>();
                var requested=_request.Compound!.Goals.ToArray();
                int streams=requested.Length>=2 && requested.Length==paths[0].Length && lanes>=3 && prices!=null &&
                    _ordinary.Length>0 && _options.MemoryMiB>=512 && _options.BudgetSeconds>=1
                    ? Math.Max(1,lanes/(longOrder ? 5 : 8)) : 0;
                var courses=_cache.Sailing.Take(this,requested,streams,limit);
                var hits = new List<Stop>[jobs + resume.Length + courses.Length];
                var workers = new LegSearch[hits.Length];
                double seconds = Math.Min(2, _options.BudgetSeconds * .45);
                // Orders compete independently of the repair budget. As soon
                // as any bottle passes, also try replacing paid spans in it.
                bool improve=_cache.Refits.HasWork && seconds>=.25;
                var edits = improve && lanes>=3 && _options.MemoryMiB>=512
                    ? _cache.Refits.Take(this,_cache.Refits.BatchSize(lanes,seconds),limit,expired)
                    : Array.Empty<Repairs.Request>();
                var refits = new RefitResult?[edits.Length];
                var exchanges=lanes>=2 && _options.MemoryMiB>=512 && seconds>=.18
                    ? _cache.Exchange.Take(this,Math.Max(1,lanes/3),limit,expired)
                    : Array.Empty<RecipeExchange.Offer>();
                var merged=new ExchangeResult?[exchanges.Length];
                var tune=lanes>=2 && seconds>=.18 && !expired()
                    ? _cache.Tuning.Take(Math.Min(5,(lanes+1)/2),limit)
                    : Array.Empty<Retuning.Edit[]>();
                var adjusted=new TuneResult?[tune.Length];
                var used = 0;
                var concurrency = new ParallelOptions { MaxDegreeOfParallelism = lanes, CancellationToken = _token };
                // Seal one generation periodically. Fast workers take more orders while
                // difficult ones yield their screened handoffs to the next generation.
                var waveEnd = race == null && !refill ? deadline :
                    Math.Min(deadline,Stopwatch.GetTimestamp()+seconds*Stopwatch.Frequency);
                bool WaveDone() => interrupted() || Stopwatch.GetTimestamp()>=waveEnd;
                Parallel.For(0, workers.Length+edits.Length+exchanges.Length+tune.Length, concurrency, lane =>
                {
                    if (WaveDone()) return;
                    if (lane<tune.Length)
                    {
                        var slice=Stopwatch.StartNew();
                        var cap=Math.Min(_options.GoldLimit,limit*1.06);
                        adjusted[lane]=Retune(tune[lane],cap,()=>WaveDone() || slice.Elapsed.TotalSeconds>=seconds*.08);
                        Interlocked.Increment(ref used);
                        return;
                    }
                    lane-=tune.Length;
                    if (lane<exchanges.Length)
                    {
                        var slice=Stopwatch.StartNew();
                        var cap=race==null ? limit : Math.Min(_options.GoldLimit,limit*1.10);
                        var candidate=merged[lane]=Exchange(exchanges[lane],round+batch+lane,
                            ()=>WaveDone() || slice.Elapsed.TotalSeconds>=seconds*.14,cap);
                        Interlocked.Add(ref expanded,candidate.Expanded);
                        Interlocked.Increment(ref used);
                        return;
                    }
                    lane-=exchanges.Length;
                    if (lane<edits.Length)
                    {
                        var slice=Stopwatch.StartNew();
                        var cap=edits[lane].Challenger ? edits[lane].Span.Route[^1].Cost : limit;
                        var refit=refits[lane]=Refit(edits[lane],
                            ()=>WaveDone() || slice.Elapsed.TotalSeconds>=seconds*.52,cap);
                        Interlocked.Add(ref expanded,refit.Expanded);
                        Interlocked.Increment(ref used);
                        return;
                    }
                    int course=lane-edits.Length;
                    if (course<courses.Length)
                    {
                        var slice=Stopwatch.StartNew();
                        int pos=jobs+resume.Length+course;
                        var calculator=workers[pos]=new LegSearch(this,
                            ()=>WaveDone() || slice.Elapsed.TotalSeconds>=seconds*(longOrder ? .38 : .085),
                            1,round+batch+course,limit,true,true,corridor:true);
                        hits[pos]=calculator.Sail(courses[course],requested);
                        Interlocked.Add(ref expanded,calculator.Expanded);
                        Interlocked.Increment(ref used);
                        return;
                    }
                    int indexInBatch=course-courses.Length;
                    int slot=indexInBatch<resume.Length ? jobs+indexInBatch : indexInBatch-resume.Length;
                    if (slot>=jobs)
                    {
                        if (expired()) return;
                        var start=resume[slot-jobs];
                        var path=ContinuationOrder(start,paths);
                        int seed=(round+1)*73+batch*17+slot;
                        if (expired()) return;
                        if (path!=start.Order) start.State.Trace!.Mark(Stage.Reordered);
                        var continuation=workers[slot]=new LegSearch(this,WaveDone,2+seed%3,seed,
                            _options.GoldLimit,false,seed%4!=0,continuation:true,corridor:seed%2!=0);
                        hits[slot]=continuation.Follow(path,Bounds(path,out _),start);
                        Interlocked.Increment(ref counts[continuation.Reached]);
                        Interlocked.Add(ref expanded,continuation.Expanded);
                        Interlocked.Increment(ref used);
                        return;
                    }
                    int ticket = batch * jobs + slot;
                    if (slot % 2 == 0 && slot/2 < trials.Length)
                    {
                        var trial = trials[slot/2];
                        var start = trial.Start;
                        int seed = 97 * (round + 1) + 31 * batch + slot + trial.Visits;
                        // Give new and productive branches complete attempts.
                        // A persistent queue belongs to exactly one transition;
                        // never replay it under the goal of another transition.
                        bool full=trial.Resumptions>0 || trial.FromBottle || start.Next+1<start.Order.Length &&
                            (trial.Visits+batch+slot/2)%3!=1;
                        bool queued=trial.UseQueue && !full;
                        double budget=full ? Math.Min(_options.GoldLimit,limit*1.12) : limit;
                        var probe = workers[slot] = new LegSearch(this, WaveDone, 2+seed%3, seed,
                            budget, seed%2==0, (trial.Detour || seed%5!=0) && _ordinary.Length>0,
                            continuation:true, corridor:queued || seed%4!=1,
                            finishFirst:full && start.Order.Length>=3 && (seed%4!=0 || trial.Resumptions>0))
                            { Trial=trial, Rollout=full, Frontier=queued ? trial.Pending : null };
                        var path=trial.FromBottle && trial.Visits>0 && (!trial.Detour || trial.Visits%3==0)
                            ? ContinuationOrder(new Checkpoint(start.State,start.Order,start.Next,start.Score)
                                {Visits=2},paths) : start.Order;
                        hits[slot] = probe.Follow(path, Bounds(path, out _), start, !full);
                        if (full && hits[slot].Count==0 && WaveDone() && probe.LastPurchase is {} p &&
                            p.Collected<path.Length && p.Count>start.State.Count)
                        {
                            double quote=Estimate(path,p,p.Collected)-WeakBranches.Penalty(p);
                            probe.Interrupted=new Checkpoint(p,path,p.Collected,quote);
                        }
                        Interlocked.Increment(ref counts[probe.Reached]);
                        Interlocked.Add(ref expanded, probe.Expanded);
                        Interlocked.Increment(ref used);
                        return;
                    }
                    var from = slot % 2 == 0 && slot/2 < departures.Length ? departures[slot/2] : null;
                    int index = slot - Math.Min((slot+1)/2, departures.Length);
                    bool ordered = from == null && index < independent;
                    // Retain some end-to-end attempts with the independent seed
                    // schedule. A cached prefix is only one way into the next leg.
                    bool fresh=relay && !ordered && from==null && (slot+batch)%3!=0;
                    var job = race == null || fresh ? ranked[ticket % ranked.Length] :
                        from == null ? field[index % field.Length] : (order:from.Order, floor:Bounds(from.Order, out _), estimate:from.Score);
                    // Vary stock, heuristic and seed independently across waves.
                    int phase = race == null || fresh ? round + ticket - slot : round + batch;
                    if (focus && from != null) phase += slot/7;
                    bool scout = !ordered && from == null && longOrder && (slot + phase) % 2 == 0;
                    bool corridor = prices != null && (slot + phase) % 3 == 1;
                    bool ordinary = _ordinary.Length > 0 && (race == null || fresh
                        ? (ticket + round) % 3 == 0 : (slot / 3 + phase) % 2 == 0);
                    bool frugal = race == null || fresh ? round % 3 == 1 : (slot + phase) % 4 == 1;
                    if (refill && slot>=lanes)
                    {
                        ordinary=_ordinary.Length>0 && (ticket/2+round)%3!=1;
                        frugal=(ticket+round)%4==1;
                        corridor=prices!=null && (ticket/3+batch)%2==1;
                    }
                    int pass = race == null || fresh ? round % 4 + ticket / orders.Length : (phase + slot / 2) % 4;
                    if (refill && slot>=lanes) pass=(round+slot/2+batch)%5;
                    int variant = race == null || fresh ? ticket + 13 * round : ticket + 17 * round + 7 * batch;
                    if (focus && from != null) variant += slot/7;
                    // Explore a new permutation without another order's incumbent cap.
                    int key = ordered ? OrderKey(job.order) : 0;
                    double local = ordered && !race!.Attempts.ContainsKey(key) ? _options.GoldLimit : limit;
                    if (focus && ordered && slot % 4 == 1)
                        local = Math.Min(_options.GoldLimit, limit * 1.12);
                    if (job.floor[0] > local || expired()) return;
                    var search = workers[slot] = new LegSearch(this, WaveDone, pass, variant,
                        local, frugal, ordinary, scout:scout, bridge:!corridor && (slot + phase) % 5 == 2,
                        corridor:corridor);
                    search.OrderedKey = key;
                    if (ordered && focus) search.Practice=true;
                    hits[slot] = search.Follow(job.order, job.floor, from, focus && from != null);
                    Interlocked.Increment(ref counts[search.Reached]);
                    Interlocked.Add(ref expanded, search.Expanded);
                    Interlocked.Increment(ref used);
                });
                for (int j=0;j<adjusted.Length;j++)
                {
                    var fit=adjusted[j];
                    _cache.Tuning.Defer(tune[j],fit?.Tried ?? 0);
                    if (fit==null) continue;
                    stats.TuneAttempts+=fit.Tried;
                    stats.TuneFitted+=fit.Fitted;
                    stats.TuneReplayed+=fit.Replayed;
                    stats.TuneProtected+=fit.Protected;
                }
                for (int j=0;j<merged.Length;j++)
                {
                    if (merged[j] is not {} bid) { _cache.Exchange.Defer(exchanges[j]); continue; }
                    ++stats.ExchangeAttempts;
                    stats.ExchangeReplays+=bid.Checks;
                    if (bid.Steps!=null) ++stats.ExchangeMatches;
                }
                for (int j=0;j<refits.Length;j++)
                    if (refits[j]==null) --edits[j].Visits;
                for (int j=0;j<courses.Length;j++)
                    stats.CourseFinishes+=hits[jobs+resume.Length+j]?.Count ?? 0;
                for (int j=0;j<resume.Length;j++)
                {
                    if (workers[jobs+j]==null) reserve!.Defer(resume[j]);
                    else if (resume[j].FromRepair)
                    {
                        var run=workers[jobs+j];
                        ++stats.IntervalRestarts;
                        if (run.Reached>resume[j].Next) ++stats.IntervalAdvances;
                        if (hits[jobs+j] is { Count: >0 }) ++stats.IntervalFinishes;
                    }
                }
                if (used == 0)
                {
                    if (race != null || (batch + 1) * jobs >= orders.Length) break;
                    continue;
                }
                foreach (var worker in workers)
                {
                    if (worker == null) continue;
                    if (worker.Trial is { } trial)
                    {
                        if (trial.Opportunity>0) ++stats.PurchaseForks;
                        if (trial.Visits++ == 0) ++stats.FreshTrials;
                        else ++stats.ReturnTrials;
                        _cache.Starts.NoteWork(trial,worker.Expanded);
                        if (worker.Interrupted is {} paused)
                            _cache.Starts.Suspend(this,trial,paused);
                    }
                    stats.DeferredBatches+=worker.DeferredBatches;
                    stats.DeferredScreens+=worker.DeferredScreens;
                    if (worker.Rollout) ++stats.FullRollouts;
                    if (worker.ScheduledOrder!=0) selection.Started(worker.ScheduledOrder);
                    stats.OrderExplored=selection.Attempted;
                    stats.CoursePops+=worker.CoursePops;
                    stats.CoursePurchases+=worker.CoursePurchases;
                    stats.CourseFree+=worker.CourseFree;
                    stats.CourseContacts+=worker.CourseContacts;
                    stats.ChordChecks+=worker.ChordChecks;
                    stats.ChordHits+=worker.ChordHits;
                    stats.CoupledFits+=worker.CoupledFits;
                    stats.EntryMisses+=worker.EntryMisses;
                    stats.TipMisses+=worker.TipMisses;
                    stats.BlockedShots+=worker.BlockedShots;
                    stats.ShotLandings+=worker.ShotLandings;
                    stats.ShotContacts+=worker.ShotContacts;
                    stats.TurnedShots+=worker.TurnedShots;
                    stats.DrawnShots+=worker.DrawnShots;
                    stats.GuardFits+=worker.GuardFits;
                    stats.GuardLandings+=worker.GuardLandings;
                    stats.RimFits+=worker.RimFits;
                    stats.RimContacts+=worker.RimContacts;
                    stats.PricePops+=worker.PricePops;
                    stats.PriceAdds+=worker.PriceAdds;
                    stats.RadialProbes+=worker.RadialProbes;
                    stats.RadialMoves+=worker.RadialMoves;
                    stats.PriceHits+=worker.PriceHits;
                    stats.SettledSkips+=worker.SettledSkips;
                    stats.MotionChecks+=worker.MotionChecks;
                    stats.TravelTrials+=worker.TravelTrials;
                    stats.TravelArrivals+=worker.TravelArrivals;
                    stats.MotionHits+=worker.MotionHits;
                    if (reserve!=null)
                        foreach (var checkpoint in worker.Protected) reserve.Save(checkpoint);
                    if (race!=null && worker.OrderedKey!=0)
                    {
                        int key=worker.OrderedKey;
                        race.Attempts.TryGetValue(key,out int visits);
                        race.Attempts[key]=visits+1;
                        if (worker.Practice)
                        {
                            if (!race.Costs.TryGetValue(key,out var effort))
                                race.Costs[key]=effort=new Competition.Effort();
                            effort.Record(race.Verified.GetValueOrDefault(key,double.PositiveInfinity),worker.Expanded);
                        }
                    }
                    if (worker.Ordinary) stats.OrdinaryTours++;
                    stats.FreeMoves += worker.FreeMoves;
                    stats.ExitOptions += worker.ExitOptions;
                    stats.DrawTransfers += worker.DrawTransfers;
                    stats.SlideTransfers += worker.SlideTransfers;
                    stats.StirTransfers += worker.StirTransfers;
                    stats.PairProbes += worker.PairProbes;
                    stats.CorridorLegs += worker.CorridorLegs;
                    stats.CorridorLinks += worker.CorridorLinks;
                    stats.TailCycles += worker.TailCycles;
                    stats.FragilePrefixes += worker.FragilePrefixes;
                    foreach (var (key, point) in worker.Saved)
                    {
                        if (race != null) ShareArrival(race,point);
                        if (race != null && _cache.Paid.Count > 0)
                        {
                            _cache.Starts.Observe(this, point, paths, stats);
                            _cache.Joins.Record(this,point,false,limit);
                        }
                        var bank = worker.Ordinary ? _cache.Ordinary : _cache.Bank;
                        if (!bank.TryGetValue(key, out var stops)) bank[key] = stops = new List<Stop>();
                        var at = point.At + (point.Tail?.End ?? default);
                        var twin = stops.FindIndex(s => s.At.DistanceTo(point.At) < .2f &&
                            Math.Abs(s.Health - point.Health) < .1f &&
                            Math.Abs(TierRules.DeltaAngle(s.Angle,point.Angle)) < 2 &&
                            (s.At + (s.Tail?.End ?? default)).DistanceTo(at) < .2f && SimilarBend(s,point) &&
                            Supply(s)==Supply(point));
                        if (twin >= 0 && stops[twin].Cost <= point.Cost) continue;
                        if (twin >= 0) stops.RemoveAt(twin);
                        KeepPrefix(stops,point,8);
                        if (point.Trace != null && stops.Contains(point)) point.Trace.Mark(Stage.Saved);
                    }
                }
                stats.GeometryLanes = Math.Max(stats.GeometryLanes, Math.Min(used,lanes));
                stats.PeakWorkers = Math.Max(stats.PeakWorkers, Math.Min(used,lanes));
                foreach (var refit in refits)
                {
                    if (refit==null) continue;
                    stats.DriftSearches+=refit.Drifts;
                    stats.DriftLandings+=refit.Fitted;
                    stats.IntervalProbes+=refit.Changes.Count;
                    _cache.Refits.Spent(refit);
                    ++stats.IntervalAttempts;
                    if (refit.Borrowed) ++stats.CrossRouteAttempts;
                    if (refit.TriedPickup) ++stats.PickupAttempts;
                    stats.IntervalSeconds+=refit.Seconds;
                    if (refit.Retry is {} retry)
                    {
                        reserve?.Save(retry);
                        // A cheap new inlet can improve an unrelated tour
                        // even when this prefix cannot finish on its own.
                        if (race!=null) _cache.Joins.Record(this,retry.State,false,limit);
                    }
                }
                foreach (var fit in adjusted.OfType<TuneResult>().Where(x=>x.Steps!=null).OrderBy(x=>x.Cost))
                {
                    if ((verificationExpired ?? expired)()) break;
                    double prior=ceiling();
                    if (fit.Cost>=prior-.001 && !_cache.Choices.Improves(fit.Steps!,fit.Cost)) continue;
                    if (!submit(fit.Steps!)) continue;
                    ++stats.TuneAccepted;
                    if (fit.Adjusted) ++stats.TuneRecovered;
                    if (fit.Cost<prior-.001) ++stats.TuneRecords;
                    break;
                }
                foreach (int j in Enumerable.Range(0,merged.Length).Where(i=>merged[i]?.Steps!=null)
                    .OrderBy(i=>merged[i]!.Price))
                {
                    if ((verificationExpired ?? expired)()) break;
                    var change=merged[j]!;
                    double prior=ceiling();
                    if (change.Price>=prior-.001 && (race==null || change.Price>prior*1.1 ||
                        !_cache.Choices.Improves(change.Steps!,change.Price))) continue;
                    if (!submit(change.Steps!)) continue;
                    ++stats.ExchangeAccepted;
                    if (exchanges[j].Crossing) ++stats.ExchangeCrossWins;
                    if (ceiling()<prior-.001) ++stats.ExchangeRecords;
                    break;
                }
                foreach (var edit in refits.OfType<RefitResult>().SelectMany(x=>x.Changes).OrderBy(x=>x.Cost))
                {
                    if ((verificationExpired ?? expired)()) break;
                    bool chase=edit.Cost>=ceiling()-.001;
                    if (chase && (edit.Cost>ceiling()*1.12 || !_cache.Choices.Improves(edit.Steps,edit.Cost)))
                        continue;
                    if (!submit(edit.Steps)) continue;
                    _cache.Refits.Accepted(edit);
                    ++stats.IntervalWins;
                    if (edit.Span.Borrowed) ++stats.CrossRouteWins;
                    if (chase) ++stats.ChallengerWins;
                    if (edit.Via) ++stats.ViaWins;
                    if (edit.Jump) ++stats.JumpWins;
                    if (edit.Traverse) ++stats.TraverseWins;
                    if (edit.Pickup) ++stats.PickupWins;
                    stats.DrawStepsSaved+=edit.SavedSteps;
                    if (edit.Before>4) ++stats.WideIntervalWins;
                    stats.LongestReplacement=Math.Max(stats.LongestReplacement,edit.After);
                    break;
                }
                if (race != null && _cache.Paid.Count > 0)
                    for (int j=0; j<hits.Length; ++j)
                        if (hits[j] != null && hits[j].Count > 0)
                        {
                            if (workers[j].Trial != null) ++stats.TrialFinishes;
                            if (workers[j].Rollout) ++stats.FullFinishes;
                            _cache.Starts.Observe(this, hits[j][0], paths, stats);
                            _cache.Joins.Record(this,hits[j][0],true,limit);
                        }
                int reserveChecks = race == null ? 0 : 1;
                foreach (var (hit,worker) in hits.SelectMany((group,j) =>
                    group?.Select(h=>(h,workers[j])) ?? Enumerable.Empty<(Stop,LegSearch)>()).OrderBy(h=>h.Item1.Cost))
                {
                    // The soft cut-off stops expansion. A slower sibling
                    // must not discard a finished route awaiting verification.
                    if ((verificationExpired ?? expired)()) break;
                    bool extra = hit.Cost > ceiling() + .000001;
                    if (extra && (reserveChecks == 0 || hit.Cost > ceiling()*1.12)) break;
                    var steps = hit.Steps();
                    if (_cache.BadStarts?.Contains(steps) == true) { ++stats.ExcludedDepartures; continue; }
                    if (extra)
                    {
                        if (!_cache.Choices.Improves(steps, hit.Cost)) continue;
                        --reserveChecks;
                    }
                    var trace = new List<RecipeStep>();
                    var plan = new RecipePlan(_request.Snapshot.Sequence, _request.Target.Id, steps, "", _request.Compound!.Goals[0].Tier);
                    stats.GeometryReplays++;
                    hit.Trace?.Mark(Stage.Tried);
                    if (!RecipeReplay.Run(_request, plan, trace:trace, correctFinalPour:false).Success) continue;
                    hit.Trace?.Mark(Stage.Replayed);
                    var actual = trace.ToArray();
                    if (submit(actual))
                    {
                        worker.Trial?.Delivered(hit.Cost);
                        if (worker.Rollout) ++stats.FullAccepted;
                        if (worker.CoursePops>0) ++stats.CourseAccepted;
                        if (!extra && worker.Trial!=null) ++stats.TrialWins;
                        if (!extra && worker.Trial is { Opportunity: > 0 }) ++stats.PurchaseWins;
                        if (!extra && worker.Frontier!=null) ++stats.FrontWins;
                        race?.Observe(hit);
                        if (!extra && race!=null && _cache.Paid.Count>0)
                            _cache.Joins.Demand(this,hit,ceiling());
                        hit.Trace?.Mark(Stage.Accepted);
                        break;
                    }
                    if (_cache.Strikes != null) Retire(steps, _cache.Strikes.FailedLength(actual), stats);
                    if (_cache.Weak.Flag(hit,actual)) ++stats.DriftWarnings;
                }
                if (race!=null && !expired())
                {
                    var watch=Stopwatch.StartNew();
                    expanded+=TryConnections(_cache.Joins,round+batch,ceiling,
                        ()=>expired() || watch.Elapsed.TotalMilliseconds>=20,submit,stats);
                }
            }
            stats.GeometryPrefixes += expanded;
            stats.TourDepths = counts;
            return expanded;
        }

        // The cost of reaching the next effect depends on the curve still in the pot.
        // A projection is an estimate only. Never use it to prune or declare a hit.
        private double Fare(Point2 at, EffectGoal goal, Polyline? tail = null, float angle = 0)
        {
            var target = goal.Target.Position;
            var map = _cache.Prices;
            _cache.Paid.TryGetValue(goal, out var paid);
            int id = map?.Source(target) ?? 0;
            double From(Point2 p)
            {
                float estimate = paid?.Cost(p) ?? float.PositiveInfinity;
                if (float.IsFinite(estimate)) return estimate;
                float value = map?.Price(id, p) ?? float.PositiveInfinity;
                return float.IsFinite(value) ? value : 2 * Gap(p, target);
            }

            double price = From(at);
            if (tail == null) return price;
            price = Math.Min(price, From(at + tail.End));
            var direction = target - at;
            if (direction.Length <= 1e-5f) return price;
            FreeMotionAtlas.Support(tail, at, _home, tail.Length, direction / direction.Length, out var far);
            return TailQuote(at,tail,target,angle,From,Math.Min(price,From(far)));
        }

        internal double Estimate(EffectGoal[] order, Stop? start = null, int first = 0)
        {
            // A checkpoint commits to a specific state. Other orders can compare
            // all screened arrivals of their longest matching prefix.
            List<Stop>? arrivals = null;
            if (start == null && _cache.Race is {} race)
            {
                int code = 0;
                for (int i = 0; i < order.Length - 1; ++i)
                {
                    code = (code << 5) | _bits[order[i]];
                    if (!race.Prefixes.TryGetValue(code, out var prefix)) continue;
                    arrivals = prefix;
                    first = i + 1;
                }
            }
            var target = order[first];
            double price = arrivals != null
                ? arrivals.Min(p => p.Cost + Fare(p.At, target, p.Tail, p.Angle) + WeakBranches.Penalty(p))
                : (start?.Cost ?? 0) + Fare(start?.At ?? _request.Snapshot.Brew!.Position, target, start?.Tail, start?.Angle ?? _angle)
                    + WeakBranches.Penalty(start);
            for (int i = first + 1; i < order.Length; ++i)
                price += Fare(order[i-1].Target.Position, order[i]);
            return price;
        }

        private sealed partial class LegSearch
        {
            private readonly EffectTour _tour;
            private readonly BrewingSimulator _sim;
            private readonly Func<bool> _expired;
            private readonly double _limit, _weight;
            private readonly int _width, _seed;
            private readonly bool _stride, _frugal, _continuation, _scout, _bridge;
            internal readonly bool Ordinary;
            internal int FreeMoves, PairProbes, MotionChecks, MotionHits;
            private readonly Corridors? _corridor;
            internal int CorridorLegs, CorridorLinks, TailCycles, FragilePrefixes;
            internal int ExitOptions, DrawTransfers, SlideTransfers, StirTransfers;
            private readonly float _angle, _reserve;
            private readonly WorldSnapshot _world;
            private readonly Point2 _home;
            internal long Expanded;
            internal Trial? Trial;
            internal Stop? LastPurchase;
            internal Checkpoint? Interrupted;
            internal int OrderedKey, Reached, ScheduledOrder;
            internal bool Practice, Rollout;
            private readonly bool _finishFirst;
            internal int DeferredBatches, DeferredScreens;
            internal readonly List<((int, int), Stop)> Saved = new();

            internal LegSearch(EffectTour tour, Func<bool> expired, int pass, int seed, double limit, bool frugal, bool ordinary, bool continuation = false, bool scout = false, bool bridge = false, bool corridor = false, bool finishFirst=false)
            {
                _tour = tour; _expired = expired; _seed = seed;
                Ordinary = ordinary;
                _continuation = continuation;
                _scout = scout;
                _bridge = bridge;
                _corridor = corridor || continuation && seed % 5 == 2 ? tour._cache.Prices : null;
                _frugal = frugal && !ordinary;
                _stride = !ordinary && !frugal && seed % 4 == 3;
                _limit = limit; _angle = tour._angle;
                _reserve = frugal ? tour._reserve :
                    tour._request.SafeOnly ? Math.Max(tour._reserve, (seed % 4) * .035f) : 0;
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
                if (_corridor != null)
                {
                    _weight = 2.15 + .45 * (seed % 5);
                    _width = Math.Min(24, 10 + seed % 13);
                }
                _finishFirst=finishFirst;
                if (finishFirst) _width=Math.Min(_width,7+seed%5);
                _sim = new BrewingSimulator(_world.Map, _world.Physics, tour._token, tour._request.AllowVortex,
                    _world.SpatialIndex, false);
            }

            internal List<Stop> Follow(EffectGoal[] order, double[] floor, Checkpoint? resume=null, bool oneLeg=false)
            {
                ScheduledOrder=_tour.OrderKey(order);
                var brew = _tour._request.Snapshot.Brew!;
                var layer = new List<Stop> { new Stop(brew.Position, brew.Health, angle:brew.Angle) };
                var mask = 0;
                int begin = 0;
                if (_tour._cache.LongPaths!=null) _following=order;
                if (resume!=null)
                {
                    begin=Reached=resume.Next;
                    layer=new List<Stop>{resume.State};
                    for (int k=0;k<begin;k++) mask|=_tour._bits[order[k]];
                    resume.State.Trace?.Mark(Stage.Resumed);
                }
                else if (OrderedKey!=0)
                {
                    int code=0,prefix=0;
                    var book=_tour._cache.Race!;
                    book.Attempts.TryGetValue(OrderedKey,out int attempts);
                    int reuse=order.Length-1;
                    if (reuse>0 && attempts>0 && attempts%3==0) reuse-=1+attempts/3%reuse;
                    for (int k=0;k<reuse;++k)
                    {
                        int bit=_tour._bits[order[k]];
                        code=(code<<5)|bit;
                        prefix|=bit;
                        if (!book.Prefixes.TryGetValue(code,out var exact)) continue;
                        layer=new List<Stop>(exact);
                        mask=prefix;
                        begin=Reached=k+1;
                    }
                }
                else if (_scout)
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
                else if (_stride && order.Length>1)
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
                    if (resume!=null || OrderedKey!=0 || _scout || !Ordinary && (_frugal || _seed % 4 == 0)) shared = null;
                    if (shared != null && _seed % 3 == 1 && next != null)
                    {
                        layer = new List<Stop>(shared);
                        continue;
                    }
                    if (layer.Count>0)
                    {
                        if (_tour._cache.BadStarts is {} excluded && i == begin)
                            layer.RemoveAll(p => p.Step != null && excluded.Contains(p.Steps()));
                        if (layer.Count == 0) return layer;
                        if (layer.Count>1 && _seed%4!=0 && layer.Any(p=>p.Warnings>0))
                        {
                            var stable=layer.Where(p=>p.Warnings==0).ToList();
                            if (stable.Count!=0) layer=stable;
                        }
                        var starts=layer;
                        _leg=i;
                        _checkpoint=_landed=null;
                        layer=Leg(starts,order[i],next,floor[i+1]);
                        if (_landed!=null) Protected.Add(_landed);
                        if (_checkpoint!=null) Protected.Add(_checkpoint);
                    }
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
                        var passed = (_scout || _corridor != null || OrderedKey!=0) && start.SafeOnly ? new List<Stop>() : null;
                        var edge = passed == null ? null : _sim.WithSpoonFrames(30, 0);
                        // Leg already ranks viable tails against the next goal.
                        // Keep one such arrival through the expensive frame screen.
                        IEnumerable<Stop> probes=ScreenOrder(layer);
                        Stop? delayed=null;
                        if (_tour._cache.Race!=null && !_expired())
                        {
                            // A throw left completely untouched may instead be
                            // bought in a later batch, or omitted altogether.
                            // Keep the paid competitor through the same screen.
                            foreach (var at in layer)
                            {
                                if (at.Step?.Action!=RecipeAction.Collect || at.Tail==null) continue;
                                delayed=_tour.Uncommitted(at,query,order[0].Tier,_sim);
                                if (delayed==null) continue;
                                ++DeferredBatches;
                                probes=new[]{at,delayed}.Concat(probes).Distinct();
                                break;
                            }
                        }
                        if (_following!=null && layer.FirstOrDefault(s=>s.Trace?.HasLong==true) is {} paid)
                            probes=probes.Take(1).Append(paid).Concat(probes.Skip(1)).Distinct();
                        foreach (var s in probes.Take(passed == null ? 4 : 8))
                        {
                            var marker = s;
                            while (marker.Parent != null && marker.Step?.Action != RecipeAction.Collect) marker = marker.Parent;
                            var raw = marker.Steps();
                            if (_tour._cache.BadStarts?.Contains(raw) == true) continue;
                            var plan = new RecipePlan(start.Snapshot.Sequence, query.Target.Id, raw, "", order[0].Tier);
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
                            }
                            // Before sharing a cheap prefix across permutations,
                            // sample one of the final audit's bone stress cases.
                            // Ordinary lanes may still extend their own states.
                            if (start.SafeOnly && _tour._cache.Prices != null && plan.Steps.Count > 4 &&
                                _world.Physics.UseTriggerUpdates && _world.Physics.InstantRegeneration &&
                                replay.MinimumHealth < .14f)
                            {
                                if (_expired()) break;
                                float margin = Math.Min(.005f,.001f+.00016f*plan.IngredientCount);
                                var test = RecipeReplay.Run(query, plan, simulator:_sim.WithBoneMargin(30,.05f,margin),
                                    pulseDelta:(_,_)=>1f/30, pulseTiming:PulseTiming.AfterCooling, correctFinalPour:false);
                                if (!test.Success || test.MinimumHealth <= _tour._reserve)
                                {
                                    ++FragilePrefixes;
                                    continue;
                                }
                            }
                            if (s==delayed) ++DeferredScreens;
                            passed?.Add(s);
                            s.Trace?.Mark(Stage.Screened);
                            KeepHandoff(s,next);
                            Saved.Add(((mask,bit),s));
                            if (++saved >= (passed == null ? 2 : 4)) break;
                        }
                        // Extend only the states that passed the frame checks.
                        if (passed != null) layer = passed;
                    }
                    if (shared != null && next != null) layer.AddRange(shared);
                    if (resume==null && OrderedKey==0 && !Ordinary && !_frugal && next != null && _seed % 4 == 2 &&
                        _tour._cache.Ordinary.TryGetValue((mask,bit), out var cheap))
                        layer.AddRange(cheap);
                    if (layer.Count != 0) Reached = i + 1;
                    if (resume!=null && layer.Count!=0) resume.State.Trace?.Mark(Stage.Advanced);
                    // The next batch chooses the continuation of this screened state.
                    if (oneLeg && next != null) return new List<Stop>();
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
                bool crystal = m?.Profile.Definition.IsTeleportation == true;
                // Only crystals and queued leftovers need a materialized path.
                var path = m == null ? p.Tail! : crystal || stop > 0 ? m.Profile.AtGrind(grind) : null;
                bool partial = stop > 0 && stop < path!.Length - .002f;
                float hp;
                float travel;
                Point2 at;
                if (crystal)
                {
                    if (partial || path == null) return null;
                    travel = path.Length;
                    var flight = _sim.Teleport(p.At, path, p.Angle, p.Health);
                    at = p.At + path.End;
                    hp = flight.Health;
                    if (!flight.Success || flight.Minimum <= _reserve || !_sim.InitialPositionAllowed(at)) return null;
                }
                else
                {
                    var stroke = path == null ? m!.Profile.StrokeAtGrind(grind) :
                        partial ? new Polyline.StrokeView(path,stop) : new Polyline.StrokeView(path);
                    travel = partial ? stop : stroke.Length;
                    StirResult step;
                    if (m!=null && _tour._motion!=null)
                    {
                        MotionChecks++;
                        step=_tour._motion.Stir(_sim,p,m,stroke,grind,partial ? stop : 0,out bool reused);
                        if (reused) MotionHits++;
                    }
                    else step=RecipeReplay.Stir(_world.Physics,_sim,p.At,stroke,p.Angle,p.Health,null);
                    if (!step.Success || step.Minimum <= _reserve) return null;
                    at = step.EndPosition;
                    hp = step.Health;
                }
                var tail = partial ? Rest(path!,stop) : null;
                var action = new RecipeStep(m?.Item.Id ?? "", m?.Item.Name ?? "沿余路搅拌", m == null ? 0 : grind,
                    partial ? "搅到标记处，保留余路" : "冷锅搅到底", at, m == null ? RecipeAction.Stir : RecipeAction.Ingredient,
                    p.Angle, travel, !partial, isTeleportation:crystal);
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
                if (_continuation ? _seed%5 == 0 : _stride || _frugal || (Ordinary ? _seed % 3 == 0 : _seed % 3 != 2)) field = null;
                bool directed = (_continuation && _seed%4!=0 || Ordinary && _seed%3==0) &&
                    _tour._cache.Inward.ContainsKey(goal);
                if (_scout)
                {
                    directed = _tour._cache.Inward.ContainsKey(goal) && _seed % 3 != 2;
                    if (!directed) _tour._cache.Fields.TryGetValue(goal, out field);
                }
                if (directed) field = _tour._cache.Inward[goal];
                // Extra portal entries can displace useful cheap approaches.
                // Keep the original directed beam on some workers and give
                // transfers a separate arrival list on the exploratory lanes.
                bool transfers = directed && (rotate || (_continuation ? _seed % 2 == 0 : _seed % 5 == 0));
                var gates = _tour._gates.Where(g => _tour.Gap(g.ExitCenter, target) + 2 < _tour.Gap(g.EntryCenter, target))
                    .OrderBy(g => _tour.Gap(g.ExitCenter, target)).Take(5).ToArray();

                if (directed)
                    gates = _tour._gates.Where(g => field!.DistanceAt(g.ExitCenter,.35f)+1 <
                        field.DistanceAt(g.EntryCenter,.35f)+g.ColliderRadius*2).ToArray();

                var prices = _corridor;
                _tour._cache.Paid.TryGetValue(goal, out var paidMap);
                if (Trial == null ? _seed % 2 == 0 || _scout : Frontier==null && _seed % 4 == 1) paidMap = null;
                double weight = Trial != null && paidMap != null ? .95 + .13 * (_seed % 6) :
                    paidMap == null ? _weight : 1.5 + .4 * (_seed % 7);
                int destination = prices?.Source(target) ?? 0;
                if (prices != null && incoming.Count != 0)
                {
                    CorridorLegs++;
                    int source = prices.Source(incoming[0].At);
                    var ordered=Enumerable.Range(0,_tour._gates.Length)
                        .OrderBy(g=>prices.Through(source,destination,g)).Select(g=>_tour._gates[g]);
                    // The nearest effect can be on the opposite side of
                    // a wall from the actual landing. Reserve gate choices
                    // for the incoming bottle and the stroke it still owns.
                    if (_continuation && _seed%3!=0)
                    {
                        var nearby=_tour._gates.OrderBy(g=>
                        {
                            double fare=prices.Price(destination,g.ExitCenter);
                            return fare+2*incoming.Take(3).Min(p=>Math.Min(_tour.Gap(p.At,g.ColliderCenter),
                                _tour.Gap(p.At+(p.Tail?.End??default),g.ColliderCenter)));
                        });
                        gates=nearby.Take(5).Concat(ordered).Distinct().Take(10).ToArray();
                    }
                    else gates=ordered.Take(10).ToArray();
                    transfers = true;
                }

                double Distance(Point2 p)
                {
                    if (paidMap != null)
                    {
                        var fare = paidMap.Cost(p);
                        if (float.IsFinite(fare)) return fare;
                    }
                    if (prices != null)
                    {
                        float cost = prices.Price(destination,p);
                        if (float.IsFinite(cost)) return cost;
                    }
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
                double Rank(Stop p) => (escape ? .12 : 1) * p.Cost + weight * Distance(p.At) + (1 - p.Health) * 4;
                if (_bridge || prices != null || paidMap != null) escape = false;
                bool sweep = prices != null || _bridge || _scout || _continuation && _seed % 3 != 0;
                // Protect the original fast lanes. Additional lanes can keep
                // unspent geometry even if its bottle loses the position race.
                var carry=_tour._ordinary.Length!=0 && (prices!=null && _seed%3!=0 ||
                    incoming.Any(s=>s.Tail!=null) || _bridge && _seed%3==0)
                    ? new CarryPool(target,Distance,Math.Min(_width,8),_seed%3==0 ? null : _tour) : null;
                ObstaclePotential? onward = null;
                if (sweep && next != null && !_tour._cache.Inward.TryGetValue(next, out onward))
                    _tour._cache.Fields.TryGetValue(next, out onward);
                double Future(Stop p)
                {
                    if (next == null) return p.Cost;
                    if (prices != null)
                    {
                        var aim = next.Target.Position;
                        double reach = _tour.Fare(p.At, next, p.Tail, p.Angle);
                        if (reach > 0 && p.Tail is {} tail)
                        {
                            foreach(var gate in gates)
                            {
                                var area=_world.Motion.Field(gate);
                                if (area.CanEnter(p.At) && area.TrySuffix(tail,0,0,aim,out _,out _))
                                { reach=0; break; }
                            }
                        }
                        return p.Cost + reach + 4 * (1 - p.Health);
                    }
                    if (sweep) return p.Cost + 2.1 * TailDistance(p, next.Target.Position, onward) + 7 * (1 - p.Health);
                    var end = p.At + (p.Tail?.End ?? default);
                    return p.Cost + 1.65 * _tour.Gap(end, next.Target.Position) + (1 - p.Health) * (_frugal ? 3 : 9);
                }

                (int,int,int,int,int,int,int,int,int) HitCell(Stop s)
                {
                    var (x,y)=Cell(s.At,2);
                    var (u,v)=Cell(s.At+(s.Tail?.End ?? default),2);
                    var middle=s.Tail is {} path ? path.AtDistance(path.Length*.5f) : default;
                    var (a,b)=Cell(middle,2);
                    return (x,y,u,v,AngleBin(s.Angle),a,b,(int)Math.Round((s.Tail?.Length??0)*2),
                        next==null ? 0 : _tour.Supply(s));
                }
                double bestHit=double.PositiveInfinity;
                double paidCap=_limit;
                // The final shortlist returns three distinct cells by cost
                // plus a reserved long queue. Once three have been simulated,
                // a more expensive standalone purchase cannot enter it. No
                // such cut is valid when another goal may use the paid tail.
                var settled=next==null && _tour._cache.Race!=null ?
                    new HashSet<(int,int,int,int,int,int,int,int,int)>() : null;
                double worst=0;
                bool Collect(Stop? p)
                {
                    if (p == null || p.Cost + remaining - (p.Tail?.Length ?? 0) * _tour._rate > _limit + .00001) return false;
                    var d = p.At.DistanceTo(target);
                    if (d > outer - (goal.Tier == 3 ? .008f : .025f) ||
                        goal.Tier == 1 && p.Angle == _angle && d < inner + .025f) return false;
                    int before=hits.Count;
                    if (!CollectAt(p,goal,next,hits,d,rotate)) return false;
                    for (int i=before;i<hits.Count;i++)
                    {
                        bestHit=Math.Min(bestHit,hits[i].Cost);
                        if (settled is { Count: < 3 } && settled.Add(HitCell(hits[i])))
                        {
                            worst=Math.Max(worst,hits[i].Cost);
                            if (settled.Count==3) paidCap=Math.Min(_limit,worst);
                        }
                    }
                    return true;
                }

                void Contact(Stop p)
                {
                    if (Collect(p) && goal.Tier==1) return;
                    if (goal.Tier==1 && FirstPour(_world,goal,p.At,p.Angle,float.MaxValue,out var edge,out _) &&
                        Collect(Pour(p,edge))) return;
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
                    // With a fixed heading, a pulled stroke lies on the home ray
                    // plus a convex combination of differences of two path points.
                    // The path box diagonal bounds their length.
                    if (_tour._cache.Race != null &&
                        _tour.Gap(p.At, target) > (item?.Span ?? path.Length) + goal.Radius + _world.Physics.Offset.Length + .01f)
                        return;
                    // A direct first contact can leave the rest of the curve
                    // pointing away from a nearby second target. On selected
                    // lanes also price both sides of the water intersection
                    // against that target before choosing a stir and draw.
                    if (next!=null && _seed%3==1 && item?.Profile.Definition.IsTeleportation!=true &&
                        target.DistanceTo(next.Target.Position)<=2*_tour._reach+goal.Radius &&
                        (!_tour._request.RotatePathOnPour ||
                            Math.Abs(TierRules.DeltaAngle(p.Angle,_world.BaseAngle))<.0001f))
                    {
                        var aimNext=next.Target.Position;
                        double Quote(Point2 at,Point2 tail) =>
                            Math.Min(_tour.Gap(at,aimNext),_tour.Gap(at+tail,aimNext))+
                            .18*_tour.Gap(at+tail,aimNext);
                        float disk=goal.Tier==1 ? goal.Radius-ContactMargin : radius;
                        if (WaterEnvelope.PullThrough(path,p.At,_home,target,disk,.02f,Quote,
                            out var arc,out var pull) && Travel(p,item,stop:arc) is {} inlet)
                        {
                            var ray=_home-inlet.At;
                            if (pull>.01f && ray.Length>=pull)
                                Collect(Pour(inlet,inlet.At+ray*(pull/ray.Length)));
                        }
                    }
                    if (goal.Tier==1 && item?.Profile.Definition.IsTeleportation!=true &&
                        FirstStroke(_world,goal,p.At,p.Angle,path,path.Length,d=>
                        {
                            bool hit=Collect(Travel(p,item,stop:d));
                            // A different grind can give exactly the same
                            // first contact with an empty queue. Let the
                            // onward search compare both departures.
                            if (item!=null && next!=null && d<path.Length-.025f &&
                                d>=path.Length*item.Profile.Definition.UngroundFraction)
                                hit|=Collect(Travel(p,item,item.Profile.GrindAtArc(d)));
                            return hit;
                        })) return;
                    // A water ray can hit the next effect *part way* through a stroke.
                    // Solve the contact on the curve and keep the remaining paid motion.
                    if (_tour._cache.Race != null && goal.Tier == 1 && item?.Profile.Definition.IsTeleportation != true &&
                        WaterEnvelope.PullThrough(path, p.At, _home, target, goal.Radius - ContactMargin,
                            .02f, null, out var cut, out _) &&
                        Travel(p, item, stop:cut) is {} pivot &&
                        FirstPour(_world, goal, pivot.At, pivot.Angle, float.MaxValue, out var touch, out _))
                        Collect(Pour(pivot, touch));
                    if (sweep && item?.Profile.Definition.IsTeleportation!=true &&
                        (!_tour._request.RotatePathOnPour || Math.Abs(TierRules.DeltaAngle(p.Angle,_world.BaseAngle))<.00001f))
                    {
                        var aim=target;
                        var dist=delta.Length;
                        if (dist>radius) aim-=delta*(radius/dist);
                        bool covered=false;
                        if (FreeMotionAtlas.TryDraw(path,p.At,_home,path.Length,aim,out float at,out float draw)
                            && at>.01f && at<path.Length-.01f && draw>.01f &&
                            Travel(p,item,stop:at) is { Tail:not null } mid)
                        {
                            var toBase=_home-mid.At;
                            if (draw<=toBase.Length && Pour(mid,mid.At+toBase*(draw/toBase.Length)) is { Tail:not null } after)
                                covered=Collect(Travel(after,null));
                        }
                        if (!covered && item!=null && !_expired() &&
                            item.Profile.Water.Pair(p.At,_home,aim,out var a,out var f,out var b,out var g) &&
                            a>.01f && b-a>.01f && Travel(p,item,stop:a) is { Tail:not null } first &&
                            Pour(first,first.At+(_home-first.At)*f) is { Tail:not null } pulled &&
                            Travel(pulled,null,stop:b-a) is {} second &&
                            Pour(second,second.At+(_home-second.At)*g) is {} final)
                            Collect(final.Tail==null ? final : Travel(final,null));
                    }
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

                // A first ingredient can be a bad individual move but place
                // the next contour exactly on the collection ring. Project
                // backwards before the beam discards that intermediate state.
                // Only simulation can validate either stroke or the paid tail.
                void Pair(Stop p)
                {
                    if (p.Tail != null || p.Count + 2 > _tour._options.MaxIngredients) return;
                    var items = Ordinary ? _tour._ordinary : _tour._stock;
                    var gap = target - p.At;
                    if (gap.Length < radius) return;
                    if (goal.Tier==1 && prices!=null)
                    {
                        var edge=target-gap*(radius/gap.Length);
                        var bound=Math.Min(_limit,bestHit);
                        BridgeTo(p,edge,bound,next!=null,Collect);
                    }
                    int probes = 0, count = Math.Min(items.Length, 10 + _seed % 8);
                    for (int j = 0; j < count && !_expired(); j++)
                    {
                        var b = items[(j + _seed) % count];
                        if (!p.Available(b) || b.Reach + _tour._reach + radius < gap.Length && Ordinary) continue;
                        var delta = gap - b.Profile.EndAtGrind(_seed % 3 == 0 ? .5f : 1);
                        for (int i = 0; i < count; i++)
                        {
                            var a = items[i];
                            if (p.Cost + a.Item.BasePrice + b.Item.BasePrice > _limit + .000001) break;
                            if (!a.Profile.Full.Bounds.Expand(radius).Contains(delta) || !p.Available(a)) continue;
                            var grind = ReachabilitySearch.Project(a.Profile, delta);
                            if (a.Profile.EndAtGrind(grind).DistanceTo(delta) > radius) continue;
                            PairProbes++;
                            if (Travel(p, a, grind) is { } mid && mid.Available(b)) Split(mid, b);
                            if (++probes >= 5 || _expired()) return;
                        }
                    }
                }

                int followUps = 0, rimTrials=0, orbits=0;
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
                        carry?.Remember(p);
                        Split(p, null);
                        var end = Travel(p, null);
                        if (end == null) return;
                        p = end;
                        Contact(p);
                    }
                    if (_following!=null && p.Trace?.HasLong==true) Protect(p,Distance(p.At));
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
                    foreach (var gate in prices == null ? _tour._gates : gates)
                    {
                        var center = gate.ColliderCenter - p.At - _world.Physics.Offset.Rotate(p.Angle);
                        var reach = gate.ColliderRadius + _world.Physics.Radius - .1f;
                        if (!path.Bounds.Expand(reach).Contains(center)) continue;
                        if (ReachabilitySearch.InsideDisk(path, center, reach, .025f, path.Length, arc =>
                        {
                            var pivot = Travel(p, item, stop:arc);
                            if (pivot == null || _sim.TouchingVortex(pivot.At, pivot.Angle, 0) != gate) return false;
                            var through = prices == null ? _tour.Gap(gate.ExitCenter, target) < _tour.Gap(pivot.At, target) :
                                Distance(gate.ExitCenter)<Distance(pivot.At);
                            Steer(pivot, gate, prices?.Aim(destination,pivot.At,9) ?? target, through, Offer);
                            bends++;
                            return true;
                        })) break;
                    }
                }

                void Handoff(Stop p)
                {
                    carry?.Remember(p);
                    Contact(p);
                    if (sweep && _tour._request.AllowVortex && p == incoming[0])
                        CrossPortal(p, target, radius, next != null, _limit, Collect);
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
                    if (prices!=null && goal.Tier==1 && _tour._cache.Race!=null && p.Cost<bestHit)
                        TurnToRim(p,null,goal,Math.Min(_limit,bestHit),Collect);
                    if (rotate) AimStroke(p, null, target, goal.Target.Rotation, null, Collect);
                    Portals(p, null, fringe);
                    if ((Ordinary || sweep) && fringe.Count < 4) Adjust(p, null, fringe);
                    var end = Travel(p, null);
                    if (end != null) { Contact(end); fringe.Add(end); }
                }

                foreach (var p in incoming)
                {
                    Handoff(p);
                    if (paidMap != null && p.Tail != null)
                    {
                        float d = paidMap.Pull(_world, p.At, p.Angle, p.Health, p.Tail.End, out _);
                        var line = _home - p.At;
                        if (d > .1f && d < line.Length && Pour(p,p.At+line*(d/line.Length)) is {} turn)
                            Handoff(turn);
                    }
                    if (_tour._cache.Race != null && prices != null && prices.TryDraw(destination, p.At, out var via) &&
                        Pour(p, via) is {} drawn)
                        Handoff(drawn);
                    // Choose an exact radial intersection, not a nearby grid
                    // centre. The simulator rechecks walls, heading and tail.
                    if (prices!=null)
                    {
                        var water=_world.Motion;
                        foreach (var g in gates)
                        {
                            if (_expired()) break;
                            var q=water.Closest(p.At,g.ColliderCenter);
                            if(q.DistanceTo(g.ColliderCenter)>g.ColliderRadius+_world.Physics.Radius ||
                                !water.Field(g).CanEnter(q)) continue;
                            if(Pour(p,q) is {} entry) Handoff(entry);
                        }
                    }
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
                            (prices != null ? rimTrials >= 2 && Distance(g.ExitCenter) > Distance(p.At) + 3 :
                             directed ? field!.DistanceAt(g.ExitCenter,.35f)+1 > field.DistanceAt(p.At,.35f)
                                      : _tour.Gap(g.ExitCenter,target) + 3 > _tour.Gap(p.At,target))) continue;
                        if (canAim &&
                            AimStroke(p, m, g.ColliderCenter, p.Angle, g, s => { FinishMove(s, alternatives); return true; }))
                            turns++;
                        if (prices!=null && m==null && p.Trace!=null &&
                            g.ExitCenter.DistanceTo(target)<=path.Length+radius)
                        {
                            // Solve the two disks on the same arc parameter.
                            // If the cut is s, the landing after consuming the
                            // remaining queue is exit + end - path(s).
                            var need=g.ExitCenter+path.End-target;
                            ReachabilitySearch.InsideDisk(path,need,radius,.02f,path.Length,arc=>
                            {
                                if (_expired()) return true;
                                var cut=path.AtDistance(arc);
                                if (cut.DistanceTo(center)>reach ||
                                    goal.Tier==1 && p.Angle==_angle && cut.DistanceTo(need)<inner+.04f) return false;
                                var stage=Travel(p,null,stop:arc);
                                if (stage==null || _sim.TouchingVortex(stage.At,stage.Angle,0)!=g ||
                                    Teleport(stage,g) is not { } through) return false;
                                int before=hits.Count;
                                FinishMove(through,arrivals);
                                return hits.Count>before;
                            });
                        }
                        ReachabilitySearch.InsideDisk(path, center, reach, .02f, path.Length, arc =>
                        {
                            var start = Travel(p, m, stop:arc);
                            if (start == null || _sim.TouchingVortex(start.At, start.Angle, 0) != g) return false;
                            if (start.Tail!=null && carry!=null && (m==null || rimTrials<2))
                                carry.Remember(start);
                            if (prices != null && start.Tail!=null && rimTrials<2)
                            {
                                rimTrials++;
                                SpendTail(start,g,target,Distance,s => FinishMove(s,alternatives));
                            }
                            if (sweep && orbits < 2 && !_expired())
                            {
                                orbits++;
                                AimFromOrbit(start, g, target, radius, _limit, Collect);
                                Orbit(start,g,target,Distance,s=>FinishMove(s,alternatives));
                            }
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
                            if (sweep)
                                FollowExits(exit, Distance, hit => AfterGate(hit, alternatives));
                            else
                            {
                                if (exit.Tail != null) Split(exit, null);
                                var result = exit.Tail == null ? exit : Travel(exit, null);
                                if (result == null) return false;
                                Contact(result);
                                arrivals.Add(result);
                            }
                            return true;
                        });
                    }
                }

                // Couple the arrival and departure requirements. Never put
                // a nonempty tail into the ordinary successor generator.
                void Shoot(Stop anchor, int variant, List<Stop> arrivals)
                {
                    if (prices==null || _expired() || _tour._ordinary.Length==0) return;
                    double bound=Math.Min(_limit,bestHit);
                    if (anchor.Cost+_tour._ordinary[0].Item.BasePrice>=bound) return;
                    VortexDefinition? via=null;
                    double best=double.PositiveInfinity;
                    if (variant%4!=0)
                        foreach (var g in gates)
                        {
                            var start=anchor.At+(anchor.Tail?.End ?? default);
                            float approach=Math.Min(start.DistanceTo(g.ColliderCenter),
                                anchor.At.DistanceTo(g.ColliderCenter));
                            if (approach>18 || Distance(g.ExitCenter)>=Distance(anchor.At)) continue;
                            double score=approach+Distance(g.ExitCenter);
                            if (score>=best) continue;
                            best=score; via=g;
                        }
                    var origin=via?.ExitCenter ?? anchor.At;
                    var end=origin.DistanceTo(target)>18 ? prices.Aim(destination,origin,12+variant%9) : target;
                    var offset=end-origin;
                    if (end.DistanceTo(target)<.1f && offset.Length>aim && goal.Tier!=3)
                        end-=offset*(aim/offset.Length);
                    Propose(anchor,via,end,variant,bound,shot=>
                    {
                        int prior=arrivals.Count, before=hits.Count;
                        FinishMove(shot,arrivals);
                        if (arrivals.Count==prior && hits.Count==before) return false;
                        ShotLandings++;
                        if (hits.Count!=before) ShotContacts++;
                        shot.Trace?.Mark(Stage.Landed);
                        return true;
                    });
                }

                // A paid course is expanded outside the ordinary position
                // beam. Only replayed, empty-tail states rejoin that beam.
                void ExpandCourse(Stop? empty,int variant,List<Stop> arrivals)
                {
                    if (carry==null || _expired()) return;
                    var anchor=carry.Take(variant) ?? empty;
                    if (anchor==null) return;
                    if (anchor.Tail!=null && variant%3==1) Shoot(anchor,variant,arrivals);
                    var aim=target;
                    if (prices!=null && variant%4==2 && anchor.At.DistanceTo(target)>12)
                        aim=prices.Aim(destination,anchor.At,18);

                    var start=anchor;
                    if (anchor.Tail==null || variant%3!=1)
                    {
                        var laid=anchor.Tail!=null && variant%3==0 ?
                            Connect(anchor,aim-anchor.At,variant) : null;
                        // Reach beyond the collection ring when the next leg
                        // can use the forward component. Split still collects
                        // at the real crossing rather than at the proposed tip.
                        var end=aim;
                        if (next!=null && aim.DistanceTo(target)<.01f && variant%2!=0)
                        {
                            var axis=target-anchor.At;
                            if (axis.Length>.1f)
                            {
                                axis/=axis.Length;
                                end+=axis*Math.Clamp(Point2.Dot(next.Target.Position-target,axis),0,_tour._reach);
                            }
                        }
                        start=laid ?? LayCourse(anchor,end,variant) ?? anchor;
                    }
                    if (start.Tail==null) return;
                    int before=hits.Count, prior=arrivals.Count;
                    if (start!=anchor)
                    {
                        // Preserve a real landing independently of the steering proposal.
                        FinishMove(start,arrivals);
                        Portals(start,null,arrivals);
                    }
                    if (variant%2==0 && AlignCourse(start,aim) is {} turned)
                    {
                        if (start!=anchor) carry.Remember(start);
                        start=turned;
                        Split(start,null);
                    }
                    bool handledGate=false;
                    void Visit(Stop p)
                    {
                        Contact(p);
                        if (_following!=null && p.Trace?.HasLong==true && p!=anchor)
                        {
                            double left=Distance(p.At);
                            if (p.Tail is {} tail)
                                left=.65*left+.35*Math.Min(left,Distance(p.At+tail.End)+.08*tail.Length);
                            Protect(p,left);
                        }
                        if (p.Tail==null) { arrivals.Add(p); return; }
                        if (p!=start) carry.Remember(p);
                        if (p.At.DistanceTo(target)<radius+4) Split(p,null);
                        if (handledGate || !_tour._request.AllowVortex || _expired() ||
                            _sim.TouchingVortex(p.At,p.Angle,0) is not {} gate) return;
                        handledGate=true;
                        // Keep both the immediate portal and the pre-jump
                        // controls. A legal jump need not be the best exit.
                        if (Teleport(p,gate) is {} exit) FinishMove(exit,arrivals);
                        SpendTail(p,gate,target,Distance,s=>FinishMove(s,arrivals));
                        Stop? best=null;
                        double value=double.PositiveInfinity;
                        Steer(p,gate,target,true,s=>
                        {
                            Contact(s);
                            var score=Distance(s.At+(s.Tail?.End??default));
                            if (score<value) { value=score; best=s; }
                        },retain:true);
                        if (best!=null) FinishMove(best,arrivals);
                    }
                    if (_tour._request.AllowVortex && _sim.TouchingVortex(start.At,start.Angle,0)!=null)
                        Visit(start);
                    FollowCourse(start,aim,variant,Visit);
                    if (arrivals.Count>prior || hits.Count>before) start.Trace?.Mark(Stage.Landed);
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
                if (Trial != null) steps = Math.Min(_tour._options.MaxIngredients, steps + 8);
                if (_tour._cache.UseTravel && _seed % 3 != 2 && !_expired())
                    TryTravel(fringe, goal, Math.Min(_limit, paidCap), Contact);
                void Enqueue()
                {
                    var pool=Frontier!;
                    foreach (var p in fringe)
                        if (pool.Offer(p,Distance(p.At),_tour.Supply(p))) PriceAdds++;
                    fringe.Clear();
                }
                void Dequeue()
                {
                    var pool=Frontier!;
                    // Pop a small batch of states at unrelated purchase
                    // depths, retaining the rest for later search slices.
                    int width=Math.Min(_width,10);
                    while (fringe.Count<width && pool.Take(_limit) is {} node)
                    {
                        if (_tour._cache.BadStarts?.Contains(node.Steps())==true) continue;
                        fringe.Add(node);
                        PricePops++;
                    }
                }
                if (Frontier!=null)
                {
                    Enqueue();
                    steps=24+_seed%15;
                }
                int first = -1;
                // A rollout has to pay for every subsequent approach in
                // this same slice. Once there is a feasible continuation,
                // reserve deep alternatives for the dedicated leg workers.
                int stretch=_finishFirst ? (next==null ? 2 : _seed%2) :
                    Trial!=null ? 6 : _continuation ? 2+_seed%3 : _scout ? 0 : _seed%2;
                int startFits=RimFits;
                for (int depth = 0; depth < steps && (fringe.Count!=0 || carry is { Count: > 0 } ||
                    Frontier is { Empty:false }); depth++)
                {
                    if (_expired()) break;
                    if (hits.Count!=0 && first<0)
                    {
                        first=depth;
                        // A costly crystal can arrive many purchases before
                        // a cheap walk. Keep some workers on the walk if
                        // the next handoff still looks materially cheaper.
                        if (next!=null && !_scout && Trial==null && _seed%4==2 &&
                            _tour._ordinary.Length>0 && fringe.Count>0 && !_expired())
                        {
                            double unit=_tour._ordinary[0].Item.BasePrice;
                            double after=_tour.Fare(target,next);
                            double walk=fringe.Take(24).Min(s=>s.Cost+
                                _tour.Fare(s.At,goal,s.Tail,s.Angle)+after);
                            double room=hits.Min(Future)-walk;
                            if (room>2*unit) stretch=Math.Max(stretch,(int)Math.Min(6,room/unit));
                        }
                    }
                    if (first>=0 && depth>first+stretch)
                    {
                        if (next != null || prices == null || Frontier!=null ||
                            _finishFirst && bestHit<=_limit/1.12) break;
                        // Continue the last leg while a cheaper complete tour is possible.
                        if (carry is not { Count: > 0 } &&
                            fringe.All(s => s.Cost + _tour._stock[0].Item.BasePrice >= bestHit)) break;
                    }
                    if (_scout && hits.Count >= 3) break;
                    if (Frontier!=null) Dequeue();
                    var chosen = new HashSet<(int,int,int)>();
                    var arrivals = new List<Stop>();
                    moves.Clear();
                    bends = trims = turns = followUps = rimTrials = 0;
                    // A queue pays for several ingredients in a single turn.
                    // Let one fresh arrival compete through its next stroke
                    // without discounting its price in the result or bounds.
                    Stop? follow=null;
                    if (prices!=null)
                    {
                        double best=double.PositiveInfinity;
                        foreach (var a in fringe)
                        {
                            if (a.Trace==null || a.Count>a.Trace.Count+1 || a.Count>=_tour._options.MaxIngredients) continue;
                            double rank=Rank(a);
                            if (rank<best) { best=rank; follow=a; }
                        }
                    }
                    var ranked=fringe.OrderBy(Rank);
                    bool remember=Rollout && Trial is { Resumptions:<4 } && Trial.Start.Order.Length>=3 &&
                        _tour._options.MemoryMiB>=512;
                    if (carry!=null && (hits.Count==0 || depth==first))
                        ExpandCourse(ranked.FirstOrDefault(),_seed+depth,arrivals);
                    foreach (var p in follow==null ? ranked : Prioritize(ranked,follow))
                    {
                        // steps bounds this leg. Count is cumulative across
                        // all legs and is limited only by the whole-pot cap.
                        if (p.Count >= _tour._options.MaxIngredients) continue;
                        if (remember && p.Count>Trial!.Start.State.Count && p.Health>_reserve)
                        {
                            LastPurchase=p;
                            remember=false;
                        }
                        p.Trace?.Mark(Stage.Visited);
                        if (!chosen.Add(StateCell(p.At,Frontier==null ? .55f : 2.4f,p.Angle)))
                        { p.Trace?.Mark(Stage.SameCell); continue; }
                        if (chosen.Count > _width || _expired()) break;
                        p.Trace?.Mark(Stage.Expanded);
                        if (Frontier!=null && paidMap!=null && chosen.Count<=2)
                            Rays(p,paidMap,target,_seed+depth+chosen.Count,
                                Math.Min(_limit,bestHit),q=>FinishMove(q,arrivals));
                        if (transfers && chosen.Count == 1 && (_continuation || depth == 0))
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
                        if ((directed || prices!=null || paidMap!=null) && p.At.DistanceTo(_home)>2)
                        {
                            // Find the best bend along the whole radial segment.
                            // Only the simulator may authorize the actual pull.
                            var ray = _home-p.At;
                            float length=ray.Length;
                            var unit=ray/length;
                            float PullCost(Point2 at) => paidMap?.Cost(at) ?? prices?.Price(destination,at) ?? field!.DistanceAt(at,.55f);
                            var top=PullCost(p.At);
                            float best = _tour._cache.Race != null && prices != null && prices.TryDraw(destination, p.At, out var via)
                                ? via.DistanceTo(p.At) : 0;
                            if (paidMap != null)
                            {
                                var draw = paidMap.Pull(_world,p.At,p.Angle,p.Health,default,out var after);
                                if (draw > .1f) { best = draw; top = after; }
                            }
                            for (float r=1;r<length;r+=field?.CellSize ?? .55f)
                            {
                                float score=PullCost(p.At+unit*r);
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
                        else if (_continuation && depth > 0 && p.At.DistanceTo(_home) > 3)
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
                        if ((_continuation || _scout) && chosen.Count <= 2 && hits.Count < 3) Pair(p);
                        bool efficient = Ordinary && _seed % 3 == 2;
                        var guide = prices != null && chosen.Count <= 3 ?
                            prices.Aim(destination,p.At,5 + (_seed + depth) % 5) - p.At : default;
                        // Also try closing the collection ring from a cheaper
                        // sibling even if another state already hit the goal.
                        bool close=prices!=null && _tour._ordinary.Length>0 && chosen.Count<=4 && p.At.DistanceTo(target)<13 &&
                            p.Cost+2*_tour._ordinary[0].Item.BasePrice<=_limit &&
                            p.Cost+2*_tour._ordinary[0].Item.BasePrice<bestHit-.001;
                        if (prices != null && (chosen.Count == 1 && hits.Count == 0 || close) && !_expired())
                        {
                            int variant=_seed+depth;
                            if (chosen.Count==1 && (Trial!=null || variant%3==1))
                                Shoot(p,variant,alternatives);
                            bool direct=close && (chosen.Count>1 || hits.Count>0 || variant%2==0);
                            var window = direct ? target : prices.Aim(destination,p.At,10 + variant%7);
                            var delta=window-p.At;
                            Point2? entry=null;
                            bool precise=window.DistanceTo(target)<.1f;
                            if (!precise && variant%4!=0)
                            {
                                // Unfold a directed jump: the desired paid
                                // stroke is entry plus the displacement still
                                // needed from the exit, not the jump itself.
                                foreach (var g in gates)
                                {
                                    if (window.DistanceTo(g.ColliderCenter)>.01f ||
                                        Distance(g.ExitCenter)>=Distance(p.At)) continue;
                                    var rim=delta-_world.Physics.Offset.Rotate(p.Angle);
                                    float inset=Math.Min(.65f*rim.Length,.72f*(g.ColliderRadius+_world.Physics.Radius));
                                    entry=rim*(1-inset/Math.Max(.001f,rim.Length));
                                    var after=prices.Aim(destination,g.ExitCenter,Math.Max(3,11-entry.Value.Length));
                                    precise=after.DistanceTo(target)<.1f;
                                    delta=entry.Value+after-g.ExitCenter;
                                    break;
                                }
                            }
                            if (precise && goal.Tier!=3)
                            {
                                var last=delta-(entry??default);
                                delta-=last*(aim/Math.Max(aim,last.Length));
                            }
                            var paired=!precise && variant%7==6 ? null : MatchPair(p,delta,entry,variant,precise);
                            if ((paired ?? (chosen.Count==1 ? Connect(p,window-p.At,variant) : null)) is { } queue)
                            {
                                var begin = alternatives.Count;
                                // An entrance or collection can cut any link.
                                // Carry the whole remaining queue over the jump.
                                if (!direct || chosen.Count==1) Portals(queue,null,alternatives);
                                FinishMove(queue,alternatives);
                                if (chosen.Count==1 && transfers && !_expired()) Adjust(queue,null,alternatives);
                                for (int j=begin; j<alternatives.Count; ++j)
                                {
                                    var a=alternatives[j];
                                    queue.Trace!.Mark(Stage.Landed);
                                    if (Rank(a)<Rank(p)) queue.Trace.Mark(Stage.BetterRank);
                                    for (var s=a; s!=null && s!=queue; s=s.Parent)
                                        if (s.Step?.Action==RecipeAction.Vortex) { queue.Trace.Mark(Stage.Jumped); break; }
                                }
                            }
                        }
                        var advice = paidMap?.Guide(p.At, false);
                        if (advice != null && chosen.Count <= 3) guide = advice.Value.At - p.At;
                        double initialGap = efficient ? Distance(p.At) : 0;
                        foreach (var m in Ordinary ? _tour._ordinary : _tour._stock)
                        {
                            var price = p.Cost + m.Item.BasePrice;
                            if (price > _limit + .000001) break;
                            if (price>paidCap+.00001 && p.Trace?.HasLong!=true)
                            { ++SettledSkips; break; }
                            if (!p.Available(m)) continue;
                            Split(p, m);
                            if (sweep && chosen.Count<=3 && goal.Tier==1 && _tour._cache.Race!=null &&
                                RimFits-startFits<28 && price<bestHit-.0001 &&
                                p.At.DistanceTo(target)<=m.Reach+outer)
                                TurnToRim(p,m,goal,Math.Min(paidCap,bestHit),Collect);
                            if (rotate && turns < 3 && p.At.DistanceTo(target) <= m.Reach + .001f &&
                                AimStroke(p, m, target, goal.Target.Rotation, null, Collect)) turns++;
                            if (arrivals.Count < _width) Portals(p, m, arrivals);
                            void Add(float grind)
                            {
                                var end = p.At + m.Profile.EndAtGrind(grind);
                                var cell = StateCell(end,1.4f,p.Angle);
                                if (seen.TryGetValue(cell, out var old) && old <= price) return;
                                var distance = Distance(end);
                                var priority = (escape ? .02 : 1) * p.Cost + m.Item.BasePrice + weight * distance;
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
                                if (_stride && !_scout && prices == null)
                                    priority = distance * 6 + Math.Min(m.Item.BasePrice, 14) + 5 * (1 - p.Health);
                                moves.Add(new Move(p, m, grind, end, priority));
                            }
                            Add(1);
                            if (advice is { Herb: not null } a && a.Herb.Definition == m.Profile.Definition && a.Grind < .999f)
                                Add(a.Grind);
                            if (guide.Length > .5f && m.Item.BasePrice < 2 * guide.Length + 6)
                            {
                                var grind = ReachabilitySearch.Project(m.Profile, guide);
                                if (grind > .01f && grind < .99f) Add(grind);
                                if (chosen.Count==1)
                                {
                                    double best=Distance(p.At+m.Profile.Full.End);
                                    float bend=1;
                                    foreach (var t in m.Profile.Templates)
                                    {
                                        var trial=Distance(p.At+t.Path.End);
                                        if (trial>=best-.05) continue;
                                        bend=t.Grind;
                                        best=trial;
                                    }
                                    if (bend<.99f && Math.Abs(bend-grind)>.015f) Add(bend);
                                }
                            }
                            Add(_continuation ? ((_seed*7+depth*11)%17)/17f : (_seed % 4) * .21f);
                            if (_stride && m.Profile.Definition.IsTeleportation) Add((_seed % 11) * .05f);
                        }
                    }
                    moves.Sort((a,b) => a.Rank.CompareTo(b.Rank));
                    if (follow!=null && moves.Count>_width)
                    {
                        int at=moves.FindIndex(m=>m.Parent==follow);
                        if (at>=_width)
                        {
                            var move=moves[at];
                            moves.RemoveAt(at);
                            moves.Insert(1,move);
                        }
                    }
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
                    if (Frontier!=null) Enqueue();
                }

                if (Frontier!=null) PriceHits+=hits.Count;
                var diverse = new HashSet<(int,int,int,int,int,int,int,int,int)>();
                foreach (var hit in hits) hit.Trace?.Mark(Stage.Hit);
                var chosenHits = hits.OrderBy(Future).Where(s=>diverse.Add(HitCell(s)))
                    .Take(next == null ? 3 : _width).ToList();
                // Let one long route reach the next screen even when an
                // empty or shorter route occupies the same quantized cell.
                if (_following!=null && !chosenHits.Any(s=>s.Trace?.HasLong==true) &&
                    hits.Where(s=>s.Trace?.HasLong==true).OrderBy(Future).FirstOrDefault() is {} paidHit)
                    chosenHits.Add(paidHit);
                foreach (var hit in chosenHits)
                {
                    hit.Trace?.Mark(Stage.Kept);
                    if (next==null) hit.Trace?.Mark(Stage.Complete);
                }
                return chosenHits;
            }

            private static IEnumerable<Stop> Prioritize(IEnumerable<Stop> ranked, Stop follow)
            {
                bool first=true;
                foreach (var p in ranked)
                {
                    if (p!=follow) yield return p;
                    if (first) { first=false; yield return follow; }
                }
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
