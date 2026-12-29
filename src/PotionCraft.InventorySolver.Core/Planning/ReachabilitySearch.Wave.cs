using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Deferred edges have no authority to claim a location. Only a physical
    // traversal can close a cell. Other approaches to a failed corner stay open.
    internal readonly struct Edge
    {
        internal readonly Prefix Source;
        internal readonly Material? Ingredient;
        internal readonly Point2 End;
        internal readonly bool KeepTail;
        internal readonly Draw Water;
        internal readonly Turn Spin;
        internal readonly float Grind, Cut, Sweep, Carry;
        internal readonly VortexDefinition? Portal;
        internal Edge(Prefix source, Material? ingredient, float grind, Point2 end, VortexDefinition? portal, float cut, float sweep, bool keepTail, Turn spin=default, Draw water=default,float carry=0)
        { Carry=carry; Water=water; Spin=spin; KeepTail = keepTail; Cut = cut; Sweep = sweep; Source = source; Ingredient = ingredient; Grind = grind; End = end; Portal = portal; }
    }

    internal sealed class Wave
    {
        internal MinPriorityQueue<Edge> Open = new();
        internal readonly Dictionary<(int,int,int,int),float> Seen = new();
        internal bool Started;
        internal readonly Queue<(int,int,int,int)> History = new();
        internal float BestDistance = float.PositiveInfinity;
        internal int Expanded;
        internal int Variant;
        internal Random? Stream;
        internal bool Scout, Resumed;
        internal bool SweepContacts;
        internal int Generation;
        internal int ProductiveSlices;
        internal readonly List<Proposal> Proposals=new();
        internal long VerifyAt;
        internal void Credit() => ProductiveSlices=8;

        // Called only between segments, after this worker has stopped.
        // Reuse the largest backing array but drop references to old paths.
        internal Wave Restart()
        {
            Open.KeepBest(0);
            return new Wave {
                Open=Open, Scout=Scout, SweepContacts=Scout && !SweepContacts,
                Generation=Generation+1, // Keep a policy on the same stream when hardware concurrency
                // changes. An even increment preserves terrain parity; a
                // prime half-stride avoids the 3, 4 and 5 lane cycles.
                Variant=Variant+(Scout ? 2*13 : 1)
            };
        }
        internal int Exploration;
        private float _lastGuide=float.PositiveInfinity;
        private int _quietSlices;

        // Before the first goal, a worker with a blocked approach can
        // try another ranking. Even lanes retain their queues. An odd
        // lane still gaining ground gets more time before it is rotated.
        internal bool ChangeApproach(int lane,int workers)
        {
            if (workers<3 || lane%2==0 || !Started || Scout) return false;
            if (Open.Count==0) return true;
            bool progress=BestDistance+.15f<_lastGuide;
            if (progress)
            {
                _lastGuide=BestDistance;
                _quietSlices=0;
            }
            else _quietSlices++;
            // Keep one fast scout per four lanes. Other scouts must
            // first stall on their current contact and terrain policy.
            return lane%4==1 || _quietSlices>=1+(lane/4)%2;
        }
        private double _lastGold=double.PositiveInfinity;
        private int _lastCount=int.MaxValue, _stagnant;

        // Keep at least half the workers on their original searches. A
        // different subset may revisit the root after consecutive segments
        // with no improvement. A new ranking always gets a fresh heap.
        internal bool Stale(int lane,int workers,double gold,int pieces)
        {
            if (workers<6 || lane==0 || !Started || (!Scout && (lane%4>=2 || Open.Count==0))) return false;
            if (Proposals.Count>0) return false;
            if (Scout && Open.Count==0) return true;
            if (Scout && ProductiveSlices>0)
            {
                --ProductiveSlices;
                _stagnant=0;
                return false;
            }
            if (!Scout && (gold<_lastGold-1e-5 || pieces<_lastCount)) _stagnant=0;
            else _stagnant++;
            _lastGold=gold;
            _lastCount=pieces;
            // Give productive searches time to exploit a new route. Restart
            // stalled scouts in staggered order, preserving other approaches.
            int window=Scout ? (Generation==0 ? 6 : 4+lane%2) : 1+(lane/4)%3;
            return _stagnant>=window;
        }
    }

    private bool WorthTrying(int depth, double cost, SharedParetoPool pool)
    {
        // Pareto dominance needs BOTH no more ingredients and no higher cost.
        return cost <= _options.GoldLimit && cost + 1e-6 < pool.GoalGold(_goal, depth);
    }

    private Prefix? Pull(Prefix parent, Point2 end)
    {
        var distance = parent.Position.DistanceTo(end);
        if (distance < .0001f) return null;
        var result = _sim.Pour(parent.Position, end, _world.BasePosition, parent.Angle,
            _world.BaseAngle, _world.PourDegreesPerUnit, parent.Health, out var angle);
        if (!result.Success) return null;
        var step = new RecipeStep("base:" + _request.Snapshot.BaseId, "倒基底", 0, "倒到标记处停手",
            end, RecipeAction.Pour, angle, distance);
        var tail=parent.Tail;
        if (tail!=null && _request.RotatePathOnPour && Math.Abs(angle-parent.Angle)>1e-6f)
            tail=new Remainder(tail.Material,tail.Start,tail.Cursor,tail.Rotation+angle-parent.Angle);
        return new Prefix(end, Append(parent.Steps, step), parent.Used, parent.Cost, result.Health, angle, parent.Depth,tail);
    }

    private bool PublishWaveHit(SearchCandidate hit)
    {
        var pool=_lane.Shared.Pool!;
        var old=pool.GoalGold(_goal);
        if (!pool.Publish(_request,hit)) return false;
        if (!_refitting && hit.Plan.MaterialCost?.Added < old-.00001) _lane.Work?.Credit();
        return true;
    }

    private void Publish()
    {
        if (_hit == null) return;
        PublishWaveHit(_hit);
        _stats.GeometrySolved = true;
        _hit = null;
    }

    private void SearchWave(Prefix root)
    {
        var wave = _lane.Work ??= new Wave();
        var pool = _lane.Shared.Pool!;
        var extra=_order.ForbidsSalts ? null : _world.ExtraSalts;
        var eraser=extra==null ? null : _request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==extra.VoidId && i.Count>0);
        var cap = Math.Min(_options.MaxIngredients, SharedParetoPool.MaxCount);
        var floor = _reattach == null ? _lane.Shared.Floor : null;
        // Use a stride coprime to the independent opening, risk, price,
        // and vortex policy periods. Keep the policy fixed for this heap.
        var scout=wave.Scout;
        // The price policy includes queued turns, a terrain cost field
        // and vortex entrances. Vary its grid, direction and material mix
        // independently of the worker running the physical simulation.
        var lane = scout ? 1 : _lane.Index+11*wave.Exploration;
        // On a medium worker budget keep both the unrestricted price
        // search and a separate cheap-material search on distant targets.
        bool cheapPortfolio=lane==2 && _goal==3 && _lane.Count is >=5 and <8 &&
            _materials.Length>17 && _target.DistanceTo(root.Position)>=28 &&
            _request.Optimization==OptimizationMode.CostFirst && !_order.PrefersCount &&
            (!_request.RespectOrder || _request.Snapshot.Order==null) && _reattach==null;
        // Absolute price alone can select a portfolio whose contours
        // point away from this target. Compare achievable forward motion
        // per gold across the entire continuous grind interval.
        const int cheapCount=8;
        if (cheapPortfolio)
        {
            float Efficiency(Material m) => (float)(m.Track.Forward/Math.Max(.01,m.Price));
            var best=_materials.Max(Efficiency);
            cheapPortfolio=best>0 && _materials.Take(cheapCount).Max(Efficiency)>=best*.8f;
            if (cheapPortfolio) lane=1;
        }
        var soloCost = _lane.Count==1 && _lane.Shared.LimitedSteering &&
            _request.Optimization==OptimizationMode.CostFirst && !_order.PrefersCount;
        var costLane = soloCost || lane % 3 != 0;
        var variant=wave.Variant;
        float? openingSlack=scout && (wave.Generation>0 || _lane.Index%3==2) ?
            .73f + ((wave.Generation*7 + _lane.Index*3)%13)*.062f : null;
        var random=new Random(unchecked(5171+lane*19+variant*7207));
        bool fresh=variant!=0;
        float Sample(float a,float b) => a+(b-a)*(float)random.NextDouble();
        var tilt=fresh ? Sample(-32,32) : 0;
        var offsetX=fresh ? Sample(0,1) : 0;
        var offsetY=fresh ? Sample(0,1) : 0;
        var reachAhead=fresh ? Sample(2,8) : 3.5f+lane%4;
        var risk=fresh ? MathF.Pow(10,Sample(-1.8f,.1f)) :
            (lane%4) switch { 0=>.025f,1=>1f,2=>.18f,_=>.045f };
        bool economyOnly=costLane && lane%3==1 && _lane.Count>3;
        var priceWeight = (lane % 5) switch { 0 => .4f, 1 => .2f, 2 => .62f, 3 => .12f, _ => .33f };
        if (fresh && costLane)
        {
            economyOnly=true;
            priceWeight=!scout ? Sample(.15f,.62f) :
                _lane.Index%3==1 ? Sample(.32f,.55f) : Sample(.466f,.584f);
        }
        PassageField? passage=null;
        if (_lane.Count>=6 && _options.BudgetSeconds>=2 && _options.MemoryMiB>=512 &&
            !_hasSwamp && _world.Physics.InstantRegeneration && _world.Map.Zones.Count>0 &&
            _target.DistanceTo(_world.BasePosition)>15 && (lane%6==4 || lane%9==5))
        {
            lock (_lane.Shared.PassageGate)
            {
                Check();
                passage=_lane.Shared.Passages ??= new PassageField(_world,_target,
                    _request.AllowVortex,_materials,Check);
            }
            priceWeight=fresh ? Sample(.26f,.55f) : lane%4==0 ? .30f : .45f;
            economyOnly=true;
        }
        EconomyField? prices=null;
        var terrainPrices=passage==null && costLane && (fresh ? variant%2==1 : lane%6==4 || lane==7 || lane==14) &&
            _options.BudgetSeconds>=1 && _materials.Length>=3;
        if (terrainPrices)
        {
            lock (_lane.Shared.PriceGate)
            {
                Check();
                prices=_lane.Shared.TerrainPrices ??= new EconomyField(this,true);
            }
        }
        else if (passage==null && costLane && (lane%5==2 || lane%5==4) && _options.BudgetSeconds>=1 && _materials.Length>=3)
        {
            lock (_lane.Shared.FieldGate)
            {
                Check();
                prices=_lane.Shared.Prices ??= new EconomyField(this);
            }
        }
        var reverse=ReverseField();
        var vitality=_lane.Count==1 || lane%3==1 || lane%5==0 ? Recovery() : null;
        if (reverse!=null)
        {
            InvertSuffixes(reverse);
            if (_request.AllowVortex) Arrive(root);
        }
        var arcs = _lane.Count == 1 || lane % 5 != 0;
        var chained=(passage!=null || _lane.Count==1 || lane%3==1 || lane%5==3) && _request.AllowVortex;
        var inverseGates = chained && (lane % 3 == 1 || _lane.Count == 1) && _reattach == null;
        var controls = _request.AllowVortex && _world.Map.Vortexes.Count > 0 &&
            Math.Abs(TierRules.DeltaAngle(root.Angle,_world.BaseAngle)) < .00001f &&
            (_lane.Count == 1 || lane % 5 != 3);
        // With few ingredients, a paid turn can save a whole extra ingredient
        // even for an upright effect. Still price every grain on these lanes.
        var steerFreely=soloCost || (!costLane && (lane%6==3 || _lane.Count==1)) ||
            (_lane.Shared.LimitedSteering && costLane && (lane%6==2 || lane%6==4));
        var rotationWeight=costLane ? priceWeight : .001f;
        TurnChoices? turns=null;
        if (_request.AllowRotationSalts && !_order.ForbidsSalts &&
            (steerFreely || costLane && lane%5!=0 &&
            Math.Abs(TierRules.DeltaAngle(root.Angle,_request.Target.Rotation))>3))
        {
            var choices=new TurnChoices(_request,_goal);
            if (choices.Available) turns=choices;
        }
        var signatures = _order.MaxIngredientTypes.HasValue || _order.RequiredIngredients.Any() ||
            _request.RespectOrder && _request.Snapshot.Order != null;
        // Preserve distinct scarce inventories on selected lanes. Exhausting
        // a unique ingredient can close the next turn even at the same point.
        var scarce=lane%4==0 ? _materials.Where(m=>m.Limit<=Math.Min(6,cap)).ToArray() : Array.Empty<Material>();
        if (scarce.Length>0) signatures=true;
        var scale = (lane % 4) switch { 0 => 2f, 1 => 3.5f, 2 => 5f, _ => 1.4f };
        if (fresh) scale=!scout ? Sample(1.25f,6.3f) :
            wave.Generation>0 ? Sample(1.15f,3f) : _lane.Index%3==1 ? Sample(1f,2.1f) : Sample(1.24f,1.9f);
        var share = _options.MemoryMiB * 1048576L / _lane.Count / (_options.EnableHybridAStar ? 2 : 1);
        var capacity = (int)Math.Max(128, share / 320);
        // Distant cost lanes produce many more speculative edges than they
        // can traverse. Bound the speculative beam separately from settled
        // history. Keep broad workers for approaches requiring long detours.
        bool distantCost = _goal==3 && _request.Optimization==OptimizationMode.CostFirst &&
            !_order.PrefersCount && _lane.Count>=6 && _target.DistanceTo(root.Position)>=28;
        int openLimit = distantCost ? Math.Min(capacity, _lane.Index%4==0 || _lane.Index==7 ? 131072 : 32768) : capacity;
        // Large inventories can crowd the frontier with expensive first
        // moves. A subset of price workers treats the cheapest available
        // ingredients as its own portfolio. All other workers stay unrestricted.
        var frugal=(_lane.Count>=8 || _goal<3 || cheapPortfolio) && _materials.Length>17 && !signatures && lane%6==1;
        if (fresh) frugal=costLane && !signatures && (scout || variant%3!=0);
        if (passage!=null && !signatures && lane%3==1) frugal=true;
        Prefix? resume=null;
        if (!wave.Started && scout && wave.Generation%5!=0)
        {
            resume=ResumeQueue(root,_lane.Index+wave.Generation*7);
            wave.Resumed=resume!=null;
        }
        if (wave.Resumed && (_lane.Index+wave.Generation)%3!=0)
            rotationWeight*=1.5f+((_lane.Index+wave.Generation)%5)*.48f;
        int PortfolioSize()
        {
            if (!fresh) return cheapPortfolio ? cheapCount : 8+lane/6*3;
            if (!scout) return random.Next(8,25);
            if (wave.Resumed) return random.Next(5,13);
            return random.Next(_lane.Index%3==1 ? 12 : 14,20);
        }
        var shortlist=frugal ? _materials.Take(PortfolioSize()).ToArray() : _materials;
        if (distantCost && frugal && scout && wave.Generation%3==1 && shortlist.Length<_materials.Length)
        {
            // Rotate only the scoring direction. Keep cheap stepping stones,
            // then add complementary curves by projected travel per gold.
            // The expansion loop below relies on nondecreasing prices.
            float turn=((wave.Generation/3+_lane.Index)%5-2)*26f;
            var heading=_axis.Rotate(turn);
            double Gain(Material m)
            {
                var full=m.Path.Full;
                var projection=Point2.Dot(full.End,heading);
                if(!m.Path.Definition.IsTeleportation)
                    foreach(var p in full.Points)
                        projection=Math.Max(projection,Point2.Dot(p,heading));
                return projection/Math.Max(.01,m.Price);
            }
            int keep=shortlist.Length/2;
            shortlist=_materials.Take(keep).Concat(_materials.Skip(keep).OrderByDescending(Gain)
                .Take(shortlist.Length-keep)).OrderBy(m=>m.Price).ToArray();
            _stats.PortfolioWaves++;
        }
        // Recreate the policy above, but continue sampling the contours
        // from the same random stream after a checkpoint.
        if (scout) random=wave.Stream??=random;
        var shortest = (float)_materials.Min(m => m.Price);
        var maxReach = _materials.Max(m => m.Path.Full.Length);
        var mapOrigin = _world.BasePosition;
        var axis = _axis;
        var stats = _stats;
        stats.CheckpointStates = wave.Open.Count;
        bool Competitive(int depth,double paid) => WorthTrying(economyOnly ? cap : depth,paid,pool);
        float Spent(double price, int depth) => costLane ? (float)price * priceWeight + depth * .12f :
            depth * (lane % 2 == 0 ? 2.6f : 4.2f) + (float)price * .001f;
        float Guide(Point2 end)
        {
            var gap = RayGap(end);
            if (passage!=null)
            {
                var estimate=passage.At(end);
                if (float.IsFinite(estimate)) return .57f*estimate+.036f*gap;
                return 45+gap;
            }
            var d = _field?.DistanceAt(end,risk) ?? gap;
            if (prices!=null)
            {
                var budget=prices.At(end);
                if (float.IsFinite(budget))
                {
                    if (terrainPrices) return .56f*budget+.03f*gap;
                    var distance=Math.Min(d,gap+12);
                    var terrain=(lane%4) switch {0 => .08f, 2=>.35f, _=>.65f};
                    return .59f*budget*(1-terrain) + terrain*distance + .03f*gap;
                }
            }
            if (float.IsInfinity(d)) return gap + 100;
            if (lane == 0) return gap * .96f + Math.Min(5, d) * .04f;
            return d + gap * (lane % 3 == 2 ? .08f : .006f);
        }
        (int,int,int,int) Cell(Point2 point, float health, IngredientUsage used, Remainder? tail = null, float angle = 0, float carry = 0)
        {
            int family = signatures ? StringComparer.Ordinal.GetHashCode(_order.StateSignature(used)) : 0;
            foreach (var scarceItem in scarce)
            {
                used.TryGetValue(scarceItem.Id,out var taken);
                family=unchecked(family*31+taken);
            }
            if (turns!=null) family=HashCode.Combine(family,(int)Math.Round(TierRules.DeltaAngle(angle,_request.Target.Rotation)/7));
            if (carry!=0) family=HashCode.Combine(family,(int)Math.Round(carry/5));
            if (tail != null) family ^= HashCode.Combine(tail.Material.Id,(int)(tail.Cursor*1.8f),(int)Math.Round(tail.Rotation/4));
            return ((int)MathF.Floor(point.X * scale+offsetX), (int)MathF.Floor(point.Y * scale+offsetY),
                (int)(health * 3), family);
        }
        void Offer(Prefix node, Material? m, float grind, Point2 end, VortexDefinition? portal = null, float cut = 0, float sweep = 0, bool keep = false, Turn spin=default, Draw water=default,float carry=0)
        {
            var depth = node.Depth + (m == null ? 0 : 1);
            var paid = node.Cost + (m?.Price ?? 0) + spin.Price;
            var angle=node.Angle+spin.Degrees;
            if (turns!=null && m==null && cut==0 && portal==null)
            {
                angle+=BrewingSimulator.PourRotation(node.Position,end,_world.BasePosition,angle,
                    _world.BaseAngle,_world.PourDegreesPerUnit);
            }
            if (!Competitive(depth,paid)) return;
            var spent = Spent(paid, depth) + (turns?.Due(angle) ?? 0)*rotationWeight;
            var queued=carry!=0 ? carry : spin.Degrees;
            if (!keep && node.Tail == null && !signatures && !_hasSwamp && wave.Seen.TryGetValue(Cell(end, 1, node.Used,angle:angle,carry:queued), out var old) && old <= spent) return;
            var score = spent + Guide(end) + (sweep > 0 ? .04f + sweep * .012f : 0);
            if (vitality!=null)
            {
                var hp=vitality.Estimate(node.Position,end,node.Health);
                var left=vitality.Distance(end,hp);
                if (float.IsFinite(left))
                    score=spent+(score-spent)*.23f+left*.77f+(1-hp)*.27f;
                else score+=3;
            }
            if ((keep || node.Tail != null && cut <= 0) && (m ?? node.Tail?.Material) is { } pending)
            {
                var path = pending.Path.Full;
                var cursor = cut > 0 ? cut : node.Tail!.Cursor;
                var residual = path.End - path.AtDistance(cursor);
                var turn=(node.Tail?.Rotation ?? queued)+(_request.RotatePathOnPour ? angle-node.Angle : 0);
                var predicted=end+(Math.Abs(turn)<1e-6f ? residual : residual.Rotate(turn));
                // The unused tail has already been paid for. Estimate its most
                // useful displacement without treating that estimate as a hit.
                score = Math.Min(score, spent + Guide(predicted) + .22f);
                if (chained && (portal!=null || node.Tail!=null) && path.Length-cursor>.8f)
                {
                    var moving=node.Tail?.Oriented ?? pending.Oriented(queued);
                    var at=end-moving.AtDistance(cursor);
                    var step=Math.Max(.52f,(moving.Length-cursor)/12);
                    for (var arc=cursor+step;arc<moving.Length;arc+=step)
                    {
                        var point=at+moving.AtDistance(arc);
                        score=Math.Min(score,spent+Guide(point)+.28f);
                        var next=_sim.TouchingVortex(point,angle,-.04f);
                        if (next!=null && next!=portal)
                            score=Math.Min(score,spent+Guide(next.ExitCenter)+.42f);
                    }
                }
                if (scout && wave.Generation>0 && wave.SweepContacts && _request.AllowVortex &&
                    _sim.TouchingVortex(end,angle,-.02f) is { } contact)
                {
                    float free=PortalPotential(path,cursor,end,contact,turn);
                    if (float.IsFinite(free)) score=Math.Min(score,.42f*score+.58f*(spent+free));
                }
                score += (wave.Resumed ? .009f : wave.Generation>0 ? .021f : .045f)*node.Steps.Length;
            }
            if (_request.AllowVortex && portal == null && _sim.TouchingVortex(end, node.Angle, -.008f) is { } v)
                score = Math.Min(score, spent + Guide(v.ExitCenter) + .12f);
            if (wave.Open.Count >= openLimit)
            {
                stats.MemoryLimited = true;
                if (!wave.Open.TryPeek(out _,out var best) || score>best+4f) return;
                wave.Open.KeepBest(openLimit/2);
                Check();
            }
            wave.Open.Push(new Edge(node, m, grind, end, portal, cut, sweep,keep,spin,water,carry), score, paid);
        }
        void Expand(Prefix node)
        {
            var p = node.Position;
            var spent = Spent(node.Cost, node.Depth) + (turns?.Due(node.Angle) ?? 0)*rotationWeight;
            var carry=turns!=null ? QueuedHeading(node) : 0;
            var key = Cell(p, node.Health, node.Used, node.Tail,node.Angle,carry);
            if (wave.Seen.TryGetValue(key, out var prior) && prior <= spent + .0001f) return;
            if (!wave.Seen.ContainsKey(key))
            {
                // Retain the best open edges even after a long run fills its
                // transposition table. Only bounded history is evicted.
                if (wave.History.Count>=capacity)
                {
                    stats.MemoryLimited=true;
                    wave.Seen.Remove(wave.History.Dequeue());
                }
                wave.History.Enqueue(key);
            }
            wave.Seen[key] = spent;
            if (node.Tail==null) _lane.Shared.Samples?.Record(node);
            stats.GeometryPrefixes++;
            wave.Expanded++;
            wave.BestDistance = Math.Min(wave.BestDistance, Guide(p));
            stats.GeometryDepth = Math.Max(stats.GeometryDepth, node.Depth);
            if (node.Depth > 0 && _order.TerminalMaterialsSatisfied(node.Used) && Finish(node.Steps, p, node.Angle))
                Publish();
            if (_request.AllowVortex && (chained || _lane.Count==1)) Arrive(node);
            if ((!scout || wave.Expanded%48==0) && _reattach==null && (lane%5==0 || lane%6==4 || _lane.Count==1) && node.Depth>0 &&
                (node.Depth<=3 || wave.Expanded%5==0) && node.Steps[^1].Action!=RecipeAction.Pour)
                FitNearby(node);
            // Only fixed-prefix continuations are bounded. Finish, local
            // refits and reverse joins above may still alter earlier strokes.
            if (floor != null)
            {
                var paidTail = node.Tail is { } tail ? Math.Max(0, tail.Material.Path.MaxTravel - tail.Cursor) : 0;
                var lower = floor.From(p, paidTail);
                double minimum = node.Cost + lower.Gold + floor.RotationCost(node.Angle);
                if (node.Depth + lower.Pieces > cap ||
                    minimum > _options.GoldLimit + .0001 ||
                    minimum > pool.GoalGold(_goal, economyOnly ? cap : node.Depth + lower.Pieces) + .0001)
                {
                    stats.BoundPrunes++;
                    return;
                }
            }
            // Explore the full contact disk on alternating workers. Physical replay
            // and cadence screening, not this proposal margin, decide safety.
            bool edgeWorker=lane%2!=0 || _lane.Count==1;
            if (_request.AllowVortex && _sim.TouchingVortex(p, node.Angle, edgeWorker ? 0 : -.008f) is { } v)
            {
                Offer(node, null, 0, v.ExitCenter, v);
                if (arcs && (node.Steps.Length == 0 || node.Steps[^1].Action != RecipeAction.VortexArc))
                {
                    if (scout && node.Tail!=null && !_hasSwamp && _request.AllowRotationSalts && node.Depth>=3 &&
                        node.Cost+shortest*3>pool.GoalGold(_goal))
                        LinkPaidTail(node,v);
                    if (lane % 3 != 2 && (node.Tail != null || RayGap(p)<5)) SweepFinish(node,v);
                    if ((!scout || wave.Expanded%48==0) && (_lane.Count==1 || lane%4==1 || lane%7==2) && node.Depth<cap &&
                        (node.Depth<=3 || wave.Expanded%3==0) &&
                        Competitive(node.Depth+1,node.Cost+shortest))
                        SweepNext(node,v,shortlist);
                    if (scout && wave.Generation>0 && wave.SweepContacts)
                    {
                        var theta0=(float)random.NextDouble()*.39f;
                        for (float a=theta0;a<5.5f;a+=.53f)
                            if (PredictArc(p,v,a,out var ep,out var arclen))
                                Offer(node,null,0,ep,v,0,arclen);
                    }
                    foreach (var theta in BendAngles)
                        if (PredictArc(p, v, theta, out var end, out var travel))
                            Offer(node,null,0,end,v,0,travel);
                }
            }
            var aim = terrainPrices ? prices!.Waypoint(p,reachAhead,_target) :
                _field?.TurningWaypoint(p,reachAhead) ?? _target;
            if (passage!=null) aim=passage.Aim(p,node.Health,reachAhead,aim);
            if (vitality!=null) aim=vitality.Waypoint(p,node.Health,reachAhead,aim);
            if (fresh && RayGap(p)>6f)
                aim=p+(aim-p).Rotate(tilt);
            var radial = mapOrigin - p;
            var length = radial.Length;
            var direction = radial / Math.Max(length, .00001f);
            var canPull = length > .1f && (node.Steps.Length == 0 || node.Steps[^1].Action != RecipeAction.Pour);
            if (inverseGates && (!scout || wave.Expanded%32==0) && node.Tail != null && _sim.TouchingVortex(p,node.Angle,edgeWorker ? 0 : -.02f) is { } activeGate &&
                (node.Steps[^1].Action == RecipeAction.Ingredient || wave.Expanded % 5 == 0))
            {
                TryDepartures(node,activeGate,aim,stop =>
                {
                    var rest = stop.Tail!;
                    var trail = rest.Oriented;
                    var shift = stop.Position - trail.AtDistance(rest.Cursor);
                    if (RayGap(stop.Position) <= trail.Length - rest.Cursor + .06f) CloseTail(stop,rest);
                    Offer(stop,null,0,shift+trail.End,cut:trail.Length);
                    var g = Project(rest.Material.Path,(aim-shift).Rotate(-rest.Rotation));
                    var s = rest.Material.Path.AtGrind(g).Length;
                    if (s>rest.Cursor+.02f && s<trail.Length-.025f) Offer(stop,null,0,shift+trail.AtDistance(s),cut:s);
                });
            }
            if (canPull)
            {
                // A radial segment may project onto a corner or cross a portal, even
                // when neither endpoint of the original ingredient lies in it.
                void Water(float d)
                {
                    if (d > .05f && d < length) Offer(node, null, 0, p + direction * d);
                }
                Water(Point2.Dot(aim - p, direction));
                Water(.33f + .15f * (lane % 4)); Water(1.17f); Water(2.3f); Water(4.2f);
                if (_request.AllowVortex)
                    foreach (var portal in _world.Map.Vortexes)
                    {
                        var delta = portal.EntryCenter - p;
                        var side = Point2.Cross(delta,direction);
                        var radius = portal.ColliderRadius + _world.Physics.Radius - .035f;
                        if (Math.Abs(side) >= radius) continue;
                        var nearest = Point2.Dot(delta,direction);
                        Water(nearest);
                        if (!controls) continue;
                        var half = MathF.Sqrt(radius*radius-side*side);
                        // Entry and exit of the radial segment through the disk
                        // give very different free displacements on the next sweep.
                        Water(nearest - half);
                        Water(nearest + half);
                    }
            }
            if (node.Tail != null)
            {
                if (reverse!=null && node.Depth<cap &&
                    (node.Steps[^1].Action==RecipeAction.Vortex || wave.Expanded%7==0))
                    Bridge(node,reverse,shortlist);
                ContinueTail(node, node.Tail, aim, (cursor,end,keep) => Offer(node,null,0,end,cut:cursor,keep:keep));
                if (chained && node.Depth<cap && Competitive(node.Depth+1,node.Cost+shortest) &&
                    !wave.Seen.ContainsKey(Cell(p,node.Health,node.Used,angle:node.Angle)) &&
                    SettleTail(node) is { } settled) Expand(settled);
                if (extra!=null && eraser!=null && node.Depth<cap &&
                    EraseTail(node,extra,eraser) is { } erased && Competitive(node.Depth+1,erased.Cost+shortest))
                    Expand(erased);
                return;
            }
            if (node.Depth >= cap || !Competitive(node.Depth+1,node.Cost+shortest)) return;
            if (reverse!=null && (!scout || wave.Expanded%32==0) && node.Depth+2<=cap &&
                (node.Depth<=1 || wave.Expanded%3==0)) Bridge(node,reverse,shortlist);
            var deltaTarget = _target - p;
            var x = Point2.Dot(axis, deltaTarget);
            var y = Point2.Cross(axis, deltaTarget);
            var near = RayGap(p) <= (scout ? Math.Min(9f,maxReach) : maxReach) + .1f;
            // Different heuristics need access to low-cost openings even when
            // they did not own the corresponding initial pair-intersection job.
            var sharedStart = wave.Exploration>0 || fresh || frugal || turns!=null || _lane.Count > 2 && _materials.Length >= 8 &&
                (lane%5==0 || (_target-root.Position).Length<24 && lane%3!=0);
            // The final two trajectories give continuous freedom even after
            // a long prefix. Do this before merging their intermediate cells.
            if (near && (!scout || wave.Expanded%32==0) && node.Depth>0 && node.Depth+2<=cap &&
                (_lane.Count==1 || lane%6==1 || lane%7==2 && wave.Expanded%4==0) &&
                Competitive(node.Depth+2,node.Cost+2*shortest))
                PairFinish(node,shortlist,x,y,shortest);
            foreach (var m in node.Depth == 0 && !sharedStart ? _openings : shortlist)
            {
                Check();
                if (!frugal && sharedStart && node.Depth == 0 && m.Price > shortest * (costLane ? 2.4 : 3.6) &&
                    Array.IndexOf(_openings,m) < 0) continue;
                if (!Competitive(node.Depth+1,node.Cost+m.Price)) break;
                if (!CanAdd(node.Used,m,node.Cost)) continue;
                if (near && node.Depth > 0 && m.Track.Overlaps(PourRayTrack.Zero,x,y,_joinMargin) &&
                    _order.TerminalMaterialsSatisfied(node.Used.Add(m.Id)) && Join(node,m,null,x,y)) Publish();
                if (node.Depth > 0 && (!scout || wave.Expanded%128==0) && (near || _request.AllowVortex && node.Depth < 3) &&
                    (node.Depth < 2 || lane % 2 == 0) && _order.TerminalMaterialsSatisfied(node.Used.Add(m.Id)) &&
                    ControlFinish(node, m, node.Depth == 1 && lane % 3 == 1)) Publish();
                if (near && node.Depth > 0 && node.Depth <= 3 && lane % 4 == 2 &&
                    m.Price <= shortest*2.3 && (node.Position-_target).Length < 10)
                    TurnInPlace(node,m,false);
                if (carry!=0 && !m.Path.Definition.IsTeleportation && (m.Price<shortest*3 || lane%2==1))
                {
                    if (chained && m.Price<=shortest*2.6)
                    {
                        var path=m.Path.Full;
                        var offset=_world.Physics.Offset.Rotate(node.Angle);
                        foreach (var candidate in _world.Map.Vortexes)
                        {
                            var radius=candidate.ColliderRadius+_world.Physics.Radius-.037f;
                            var delta=candidate.ColliderCenter-p-offset;
                            if (delta.Length>path.Length+radius) continue;
                            var center=delta.Rotate(-carry);
                            if (!path.Bounds.Expand(radius).Contains(center)) continue;
                            // Capture only the few gates that overlap the stroke.
                            var gate=candidate;
                            InsideDisk(path,center,radius,.017f,path.Length-.028f,t=>
                            {
                                Offer(node,m,1,gate.ExitCenter,gate,t,keep:true,carry:carry);
                                if (arcs) Offer(node,m,1,p+path.AtDistance(t).Rotate(carry),cut:t,keep:true,carry:carry);
                                return false;
                            });
                        }
                    }
                    foreach (var sample in m.Path.Templates)
                        Offer(node,m,sample.Grind,p+sample.Path.End.Rotate(carry),carry:carry);
                    if (wave.Generation>0 && scout)
                    {
                        float partial=(float)random.NextDouble();
                        Offer(node,m,partial,p+m.Path.EndAtGrind(partial).Rotate(carry),carry:carry);
                    }
                    var aligned=Project(m.Path,(aim-p).Rotate(-carry));
                    if (aligned>.001f && aligned<.999f)
                        Offer(node,m,aligned,p+m.Path.EndAtGrind(aligned).Rotate(carry),carry:carry);
                    if (near && _order.TerminalMaterialsSatisfied(node.Used.Add(m.Id)) &&
                        WorthTrying(node.Depth+1,node.Cost+m.Price,pool)) CloseQueue(node,m,carry);
                }
                if (turns!=null && (!scout || node.Depth==0 || turns.Due(node.Angle)>1) && (steerFreely || node.Depth==0 || m.Price<shortest*3.4 || m.Path.Definition.IsTeleportation))
                {
                    var heading=lane%2==1 ? aim : _target;
                    turns.Suggest(node,m,heading,lane%4!=2,(grind,stop,spin)=>Offer(node,m,grind,stop,spin:spin),
                        steerFreely,node.Depth==0 ? openingSlack : null);
                    if (steerFreely && near && node.Depth>0 && deltaTarget.Length<=m.Path.Full.Length &&
                        _order.TerminalMaterialsSatisfied(node.Used.Add(m.Id))) AimStroke(node,m,deltaTarget);
                }
                if ((_lane.Count==1 || lane%4==1 || lane%7==0) &&
                    (node.Depth<2 || m.Price<shortest*2.4 && lane%4==1) && node.Angle==_world.BaseAngle)
                {
                    var toward=lane%2==0 ? _target : aim;
                    WaterChoices(node,m,toward,(arc,end,hold,draw)=>Offer(node,m,1,end,cut:arc,keep:hold,water:draw));
                }
                if (fresh && (frugal || m.Price<=shortest*2.8))
                {
                    // Move the whole downstream stroke by varying the grind
                    // of its predecessor, including between fixed templates.
                    var u=(float)random.NextDouble();
                    Offer(node,m,u,p+m.Path.EndAtGrind(u));
                }
                foreach (var template in m.Path.Templates)
                    Offer(node, m, template.Grind, p + template.Path.End);
                if (eraser!=null && !m.Path.Definition.IsTeleportation && lane%3==1)
                {
                    var path=m.Path.Full;
                    var limit=path.Length*m.Path.Definition.UngroundFraction;
                    foreach (var k in m.WaterCuts)
                    {
                        var arc=path.ArcAt(k);
                        if (arc>=limit-.006f) break;
                        if (arc>.05f) Offer(node,m,1,p+path.Points[k],cut:arc,keep:true);
                    }
                }
                var g = Project(m.Path, aim - p);
                if (g > .001f && g < .999f) Offer(node, m, g, p + m.Path.EndAtGrind(g));
                if (_request.AllowVortex)
                {
                    var bounds = m.Path.Full.Bounds.Translate(p);
                    foreach (var candidate in _world.Map.Vortexes)
                    {
                        if (!bounds.Overlaps(candidate.ColliderBounds.Expand(_world.Physics.Radius))) continue;
                        if (!m.Path.Definition.IsTeleportation && (node.Depth == 0 || lane % 3 != 2))
                        {
                            var portal = candidate;
                            var path = m.Path.Full;
                            var margin = portal.ColliderRadius + _world.Physics.Radius - (edgeWorker ? .0002f : .025f);
                            var next = .03f;
                            if (chained && (lane%2==1 || inverseGates || _lane.Count==1))
                            {
                                // Enter just inside the first/last contact, even
                                // if an entire crossing lies between two samples.
                                var center=portal.ColliderCenter-p-_world.Physics.Offset.Rotate(node.Angle);
                                if (inverseGates)
                                {
                                    // Project both an ideal jump and a local steering
                                    // endpoint onto the continuously reachable cuts.
                                    var ideal = path.End + portal.ExitCenter - _target;
                                    var local = path.End + portal.EntryCenter - aim;
                                    float jumpCut=-1, steerCut=-1, bestJump=float.PositiveInfinity, bestTurn=float.PositiveInfinity;
                                    DepartureWindows(path,.015f,center,margin,ideal,(lo,cut,hi) =>
                                    {
                                        if (cut>=path.Length-.02f) return;
                                        var at = path.AtDistance(cut);
                                        var d = ideal.DistanceTo(at);
                                        if (d<bestJump) { bestJump=d; jumpCut=cut; }
                                        var a=path.AtDistance(lo);
                                        var span=path.AtDistance(hi)-a;
                                        var u=Math.Clamp(Point2.Dot(local-a,span)/Math.Max(.0000001f,Point2.Dot(span,span)),0,1);
                                        d=local.DistanceTo(a+span*u);
                                        if (d<bestTurn) { bestTurn=d; steerCut=lo+(hi-lo)*u; }
                                    });
                                    if (jumpCut>0) Offer(node,m,1,portal.ExitCenter,portal,jumpCut,keep:true);
                                    if (steerCut>0 && steerCut<path.Length-.02f)
                                        Offer(node,m,1,p+path.AtDistance(steerCut),cut:steerCut,keep:true);
                                }
                                InsideDisk(path,center,margin,.012f,path.Length-.015f,cut =>
                                {
                                    Offer(node,m,1,portal.ExitCenter,portal,cut,keep:true);
                                    if (arcs) Offer(node,m,1,p+path.AtDistance(cut),cut:cut,keep:true);
                                    return false;
                                });
                            }
                            for (int i=1; i<path.Points.Count-1; i++)
                            {
                                var cut = path.ArcAt(i);
                                if (cut < next) continue;
                                var entry = p + path.Points[i];
                                if (entry.DistanceTo(portal.ColliderCenter) > margin) continue;
                                var link=chained && (node.Depth==0 || m.Price <= shortest*2.2);
                                next = cut + (link ? .32f : node.Depth == 0 ? .52f : 1.45f);
                                var tail = path.End - path.Points[i];
                                if (tail.Length < .05f) continue;
                                // Take the jump and retain the suffix in one edge.
                                // A bad entry point may lead to an excellent exit.
                                if (link)
                                {
                                    Offer(node,m,1,portal.ExitCenter,portal,cut,keep:true);
                                    if (arcs) Offer(node,m,1,entry,cut:cut,keep:true);
                                }
                                else
                                {
                                    if (controls) Offer(node,m,1,entry,cut:cut,keep:true);
                                    Offer(node,m,1,portal.ExitCenter+tail,portal,cut);
                                }
                                if (!arcs) continue;
                                foreach (var theta in BendAngles)
                                    if (PredictArc(entry,portal,theta,out var stop,out var travel))
                                        Offer(node,m,1,stop+tail,portal,cut,travel);
                            }
                        }
                        g = Project(m.Path, candidate.EntryCenter - p);
                        if (g > .001f && g < .999f) Offer(node, m, g, p + m.Path.EndAtGrind(g));
                    }
                }
            }
        }

        if (!wave.Started)
        {
            // Re-open the source only if a previous slice ended during expansion.
            wave.Seen.Clear(); wave.History.Clear();
            Expand(resume ?? root);
            if (_lane.Shared.UseTravel && _lane.Index % 3 != 2 && _reattach == null &&
                (resume ?? root) is { Tail:null } start && start.Position.DistanceTo(_target) >= 10)
            {
                var stock = _materials.Where(m => !m.Path.Definition.IsTeleportation).ToDictionary(m => m.Id);
                double Price(string id) => stock.TryGetValue(id, out var m) ? m.Price : double.PositiveInfinity;
                int landed = 0;
                foreach (var move in TravelPrograms.Shared.Value.Near(_target - start.Position, cap - start.Depth,
                             _options.GoldLimit - start.Cost, _lane.Index, Price))
                {
                    Check();
                    stats.TravelTrials++;
                    Prefix? node = start;
                    for (int i = 0; i < move.Steps.Length && node != null; i++)
                    {
                        var step = move.Steps[_lane.Index % 2 == 0 ? i : move.Steps.Length - 1 - i];
                        var m = stock[step.Id];
                        node = CanAdd(node.Used, m, node.Cost) && Competitive(node.Depth + 1, node.Cost + m.Price)
                            ? Advance(node, m, step.Grind) : null;
                    }
                    if (node == null || node.Position.DistanceTo(_target) >= start.Position.DistanceTo(_target) - 1) continue;
                    stats.TravelArrivals++;
                    Expand(node);
                    if (++landed >= 2) break;
                }
            }
            wave.Started = true;
        }
        while (wave.Open.TryPeek(out var edge, out _))
        {
            Check();
            if (wave.Proposals.Count>0 && System.Diagnostics.Stopwatch.GetTimestamp()>=wave.VerifyAt) VerifyNext(wave);
            stats.FrontierBytes = Math.Max(stats.FrontierBytes, wave.Open.Count * 200L + wave.Seen.Count * 96L);
            var src = edge.Source;
            var depth = src.Depth + (edge.Ingredient == null ? 0 : 1);
            var paid = src.Cost + (edge.Ingredient?.Price ?? 0)+edge.Spin.Price;
            if (Competitive(depth,paid) &&
                (turns!=null || edge.KeepTail || src.Tail != null || signatures || _hasSwamp || !wave.Seen.TryGetValue(Cell(edge.End,1,src.Used), out var old) || old > Spent(paid,depth)))
            {
                var child = edge.Water.Distance>0 ? WaterStroke(edge) :
                    edge.Carry!=0 ? ExtendQueue(edge) :
                    edge.Spin.Salt!=null ? TurnAndAdvance(edge) :
                    edge.Portal != null ? Bend(edge, edge.Portal) :
                    edge.Cut > 0 ? AdvanceTail(edge) :
                    edge.Ingredient != null ? Advance(src, edge.Ingredient, edge.Grind) : Pull(src, edge.End);
                wave.Open.TryPop(out _, out _);
                if (child != null) Expand(child);
            }
            else wave.Open.TryPop(out _, out _);
        }
        while (wave.Proposals.Count>0) { Check(); VerifyNext(wave); }
    }
}
