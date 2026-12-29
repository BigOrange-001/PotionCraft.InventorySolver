using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    private sealed class Joint
    {
        internal readonly float Cursor, Spin, Health;
        internal readonly Point2 P;
        internal readonly double Cost;
        internal readonly RecipeStep[] Steps;
        internal Point2[]? Offsets;
        internal float Spread;
        internal Joint(Point2 p, float cursor, float spin, float health, double cost, RecipeStep[] steps)
        { P = p; Cursor = cursor; Spin = spin; Health = health; Cost = cost; Steps = steps; }
    }
    private readonly struct Stroke
    {
        internal readonly Joint From;
        internal readonly Point2 End;
        internal readonly float Arc, Spin;
        internal readonly InventoryEntry? Salt;
        internal readonly int Grains;
        internal readonly double Cost;
        internal Stroke(Joint source, Point2 end, float arc, float spin, InventoryEntry? salt, int grains)
        {
            From = source; End = end; Arc = arc; Spin = spin; Salt = salt; Grains = grains;
            Cost = source.Cost + (salt?.BasePrice ?? 0) * grains;
        }
    }

    // Retain broad, inexpensive turns after finding a one-item recipe.
    // Only a subset of lanes continue this objective. Other workers can
    // still use an expensive turn to establish feasibility quickly.
    private void ReduceSteering()
    {
        var shared=_lane.Shared;
        var incumbent=shared.Pool!.At(1)?.Plan;
        if (incumbent==null || incumbent.PredictedTier!=3 || incumbent.SaltGrains<=1 ||
            shared.Field==null || _materials.Length==0) return;
        _field=shared.Field;
        var brew=_request.Snapshot.Brew!;
        var stock=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var root=new Prefix(brew.Position,Array.Empty<RecipeStep>(),stock,0,brew.Health,brew.Angle);
        SearchChords(root,retry:1+_lane.Discount++,allowance:Math.Min(.58,_options.BudgetSeconds*.115),discount:true);
    }

    // A lower-cost or shorter route can be hidden behind a bend. Search
    // orientation and remaining contour together, paying only for actual salt.
    private void SearchChords(Prefix root, bool replacing=false,int retry=0,double allowance=double.PositiveInfinity,bool discount=false,bool relay=false)
    {
        if (_field == null || !_request.AllowRotationSalts || _order.ForbidsSalts || _options.MaxIngredients < 1) return;
        var salts = _world.Salts;
        var extra=_world.ExtraSalts;
        var life=extra==null ? null : _request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==extra.LifeId && i.Count>0);
        var sun = _request.Snapshot.Inventory.FirstOrDefault(i => i.Id == salts.SunId && i.Count > 0);
        var moon = _request.Snapshot.Inventory.FirstOrDefault(i => i.Id == salts.MoonId && i.Count > 0);
        if (sun == null && moon == null) return;
        var pool = _lane.Shared.Pool!;
        var range = root.Position.DistanceTo(_target);
        var singleReach = _goal==3 ? range+.1f : Math.Max(0,range-SteeringSlack(0));
        bool portals=_request.AllowVortex && _world.Map.Vortexes.Count>0;
        var vitality=Recovery();
        bool retrySingle=retry>0 && (_lane.Index/6+retry)%3!=0 &&
            _materials.Any(m=>!m.Path.Definition.IsTeleportation && m.Path.Full.Length>singleReach);
        bool pair=!discount && !replacing && _options.MaxIngredients>=2 && _lane.Count>2 && !retrySingle && (_lane.Index%5==2 || retry>0) && range>=12;
        var available = _materials.Where(m => !m.Path.Definition.IsTeleportation &&
            (m.Path.Full.Length > singleReach || portals && m.Path.Full.Length > range*.65f || pair || _request.RemainingSkirts>1)
            && CanAdd(root.Used,m,root.Cost) &&
            _order.TerminalMaterialsSatisfied(root.Used.Add(m.Id)) && WorthTrying(root.Depth+1,root.Cost+m.Price,pool))
            .OrderByDescending(m => m.Path.Full.Length).ToArray();
        if (available.Length == 0) return;
        int index = _lane.Index - _lane.Index / 6 + retry*7;
        var n = Math.Max(1,_lane.Count - _lane.Count / 6);
        var stopwatch = Stopwatch.StartNew();
        var seconds = Math.Min(allowance, Math.Min(_options.BudgetSeconds*(retry>0 ? .52 : .32),6));
        int work = discount || pair || replacing ? 1 : Math.Min(available.Length, Math.Max(1,(available.Length+n-1)/n));
        for (int attempt=0; attempt<work && stopwatch.Elapsed.TotalSeconds < seconds; attempt++)
        {
            var id = index + attempt*n;
            Material first=available[replacing ? _lane.Index%3==1 && available.Length>1 ? 1 : 0 : id % available.Length];
            if (retrySingle) first=available[(_lane.Index/6+retry/3)%Math.Min(available.Length,3)];
            if (discount)
            {
                var prior=pool.At(1)?.Plan.Steps.FirstOrDefault(x=>x.Action==RecipeAction.Ingredient)?.IngredientId;
                Material? known=available.FirstOrDefault(m=>m.Id==prior);
                var sorted=available.OrderBy(m=>m.Price+.75*Math.Max(0,range-m.Path.Full.Length)).ToArray();
                int choose=(_lane.Index/4+retry*3)%sorted.Length;
                first=known!=null && (retry+index)%3==1 ? known : sorted[choose];
            }
            Material? second=null,third=null;
            if (pair)
            {
                var k=_lane.Index/5+retry;
                first=available[(k%2)%available.Length];
                var used=root.Used.Add(first.Id);
                var choices=available.Where(m=>CanAdd(used,m,first.Price) &&
                    _order.TerminalMaterialsSatisfied(used.Add(m.Id)) &&
                    m.Path.Full.Length+first.Path.Full.Length>range-SteeringSlack(0)).ToArray();
                if (choices.Length>0)
                    second=choices[retry==0 ? (k/2)%choices.Length : retry%3==1 ? 0 : k%Math.Min(4,choices.Length)];
                if (second!=null && retry>0 && range>=30 && (_lane.Index+retry)%3==0 &&
                    root.Depth+3<=_options.MaxIngredients && double.IsPositiveInfinity(pool.GoalGold(_goal,2)))
                {
                    used=used.Add(second.Id);
                    third=available.FirstOrDefault(m=>CanAdd(used,m,first.Price+second.Price) &&
                        _order.TerminalMaterialsSatisfied(used.Add(m.Id)));
                }
            }
            var chain=new List<Material>{first};
            if (second!=null) chain.Add(second);
            if (third!=null) chain.Add(third);
            if (_request.ExactSkirts>0)
            {
                int required=_request.RemainingSkirts-root.Depth;
                if (required<1 || required>_options.MaxIngredients-root.Depth) return;
                chain=Enumerable.Repeat(first,required).ToList();
            }
            Crawl(chain,seconds*(attempt+1)/work);
        }

        void Crawl(List<Material> chain,double until)
        {
            int count=root.Depth+chain.Count;
            var path=chain.Count==1 ? chain[0].Path.Full : Polyline.JoinQueued(chain.Select(m=>m.Path.Full).ToArray());
            var cost=root.Cost+chain.Sum(m=>m.Price);
            if (!WorthTrying(count,cost,pool)) return;
            var queue = new MinPriorityQueue<Stroke>();
            var visited = new Dictionary<(int,int,int,int),float>();
            var capacity = Math.Clamp(_options.MemoryMiB * 1024 / _lane.Count, 384, 60000);
            var segment = new List<Point2>();
            RecipeStep Enqueue(Material part) => new(part.Id,part.Path.Definition.Name,1,
                "投料后先不搅拌",root.Position,expectedAngle:root.Angle,queueOnly:true);
            var opening=chain.Select(Enqueue).ToArray();
            var usage=root.Used;
            foreach (var part in chain) usage=usage.Add(part.Id);
            var search = new Joint(root.Position,0,0,root.Health,cost,Append(root.Steps,opening));
            bool heal=vitality!=null && (retrySingle ? (retry+_lane.Index/6)%2==1 : index%3!=1);
            // In a narrow crossing one overly optimistic contact sample can
            // close every cell beyond the wall. For selected searches propagate
            // the lowest surviving health, before inserting into visited.
            // Keep the other lanes independent: the worst phases of successive
            // strokes need not coincide. Finish still replays every schedule.
            bool conservative=_request.SafeOnly && _world.Physics.UseTriggerUpdates && _world.Physics.FixedDeltaTime>0 &&
                (retry>0 ? (index+_lane.Index/6)%4!=0 : index%4!=1);
            var probes=conservative ? new[]
            {
                _sim.WithRenderCadence(30,0),_sim.WithRenderCadence(30,.54f),
                _sim.WithSpoonFrames(30,.35f)
            } : Array.Empty<BrewingSimulator>();
            bool trackMud=_hasSwamp && conservative && !replacing && pair &&
                (retry==0 ? index%2==0 : (retry+_lane.Index/6)%4!=0);
            var phases=trackMud ? new[]
            {
                _sim.WithSpoonFrames(30,.1f),_sim.WithSpoonFrames(144,.63f),
                _sim.WithSpoonFrames((retry&1)==0 ? 360 : 60,.31f)
            } : Array.Empty<BrewingSimulator>();
            float spreadLimit=.023f+.006f*((index+retry)%4);
            float reserve=RequiredReserve;
            StirResult Cross(Point2 at,Polyline curve,float angle,float health)
            {
                var main=conservative ? _sim : _routing;
                int contacts=main.StrongIntervals,swamp=main.SwampFrames;
                var movement=RecipeReplay.Stir(_world.Physics,main,at,curve,angle,health,Check);
                if (!conservative || !movement.Success || main.SwampFrames!=swamp) return movement;
                var remaining=movement.Health;
                var minimum=movement.Minimum;
                if (contacts!=main.StrongIntervals || !_world.Physics.InstantRegeneration && minimum<.5f)
                {
                    foreach (var probe in probes)
                    {
                        if (minimum<=reserve) break;
                        var trial=RecipeReplay.Stir(_world.Physics,probe,at,curve,angle,health,Check);
                        if (!trial.Success) return trial;
                        remaining=Math.Min(remaining,trial.Health);
                        minimum=Math.Min(minimum,trial.Minimum);
                    }
                }
                return new StirResult(minimum>reserve,movement.EndPosition,remaining,minimum);
            }
            bool byCount=_request.Optimization==OptimizationMode.CountFirst || _order.PrefersCount;
            // Preserve the fast direct jump on broad lanes. Price searches
            // also need a lane that can spend water instead of rotation salt.
            bool priceDraw=!byCount && (discount || _lane.Count==1 || _lane.Index%6==2);
            // An already-paid contour has a fixed amount of arc left. Even
            // unlimited rotation cannot exceed that length between free moves.
            var reach=byCount && chain.Count==1 && !replacing && !relay && _reattach==null &&
                !chain[0].Path.HasCacheDifference ? _lane.Shared.Floor : null;
            bool preserveArc=byCount && !discount && index%3==0;
            bool guided = heal || pair || replacing && index%2==0 || index%4==0;
            var weight = guided ? .00015f : (index % 3) switch { 0 => .002f, 1 => .015f, _ => .045f };
            var factor = retry>0 ? .03f+retry%4*.075f : guided ? .115f : index % 4 == 1 ? .64f : index % 4 == 2 ? .86f : .28f;
            var resolution = retry>0 ? 1.2f+(retry+index%2)%4*.6f : index % 3 == 2 ? 1.5f : 2.5f;
            if (preserveArc)
            {
                // Most greedy searches reach the right side of the map
                // with too little paid motion left to finish. Keep one
                // search sensitive to arc lost on tight bends and detours.
                factor=index%2==0 ? .68f : .86f;
                weight=.0002f;
            }
            if (discount)
            {
                weight=(retry+index)%3==0 ? .09f : (retry+index)%3==1 ? .22f : .42f;
                factor=.079f;
            }
            int Heading(float degrees)
            {
                if (!discount) return 0;
                return (int)Math.Floor((TierRules.DeltaAngle(0,degrees)+180)/12);
            }
            var widths = new[] { .85f,1.45f,2.3f,3.75f,5.9f,8.4f };
            if (trackMud && retry>1)
            {
                var scale=.91f+.18f*(float)new Random(709*retry+index).NextDouble();
                for (int j=0;j<widths.Length;j++) widths[j]*=scale;
            }
            var strokeCost = new Dictionary<(int,int,int,int),float>();
            float Spent(float cursor, double cost) => cursor*factor + (float)cost*weight;
            void Expand(Joint from,bool allowJump=true)
            {
                var remaining = path.Length - from.Cursor;
                var straight = _target - from.P;
                if (straight.Length > remaining+SteeringSlack(.04f) && !portals) return;
                if (reach!=null && straight.Length>remaining+_request.ContactRadius &&
                    reach.From(from.P,remaining).Pieces>0)
                {
                    _stats.BoundPrunes++;
                    return;
                }
                if (portals && allowJump && _sim.TouchingVortex(from.P,root.Angle+from.Spin,-.018f) is { } v)
                {
                    var parent=new Prefix(from.P,from.Steps,usage,from.Cost,from.Health,root.Angle+from.Spin,count);
                    // A pre-rotated queue can turn back repeatedly in the
                    // same gate. Every stir still starts at the paid cursor.
                    if ((byCount || priceDraw) && _request.RotatePathOnPour &&
                        remaining>.3f && Math.Abs(from.Spin)>.5f)
                    {
                        var at = path.AtDistance(from.Cursor);
                        var tangent = (path.AtDistance(TangentCut(path,from.Cursor,straight.Length))-at).Rotate(from.Spin);
                        var turn = MathF.Atan2(Point2.Cross(tangent,straight),Point2.Dot(tangent,straight))*180f/MathF.PI;
                        var back = TierRules.DeltaAngle(parent.Angle,_world.BaseAngle);
                        if (turn*back>0 && Math.Abs(turn)>.3f)
                        {
                            var desired=Math.Sign(turn)*Math.Min(Math.Abs(turn),Math.Abs(back));
                            if (DrawInGate(parent,v,desired) is { } draw)
                            {
                                var realTurn=TierRules.DeltaAngle(parent.Angle,draw.Angle);
                                var landing=Cell(draw.Position,from.Cursor,draw.Health,from.Spin+realTurn);
                                var paid=Spent(from.Cursor,draw.Cost);
                                if (!visited.TryGetValue(landing,out var oldScore) || paid<oldScore)
                                {
                                    visited[landing]=paid;
                                    Expand(new Joint(draw.Position,from.Cursor,from.Spin+realTurn,draw.Health,draw.Cost,draw.Steps),false);
                                }
                            }
                        }
                    }
                    // Turning on the rim can save paid length without
                    // teleporting. Aim the radial at the outgoing tangent.
                    // Keep the unspent contour, spin and inventory intact.
                    if (preserveArc && remaining>.12f)
                    {
                        var radial=from.P-v.EntryCenter;
                        var toward=_target-v.EntryCenter;
                        var theta=MathF.Atan2(Point2.Cross(toward,radial),Point2.Dot(toward,radial));
                        if (theta<0) theta+=2*MathF.PI;
                        if (PredictArc(from.P,v,theta,out var aligned,out var distance) &&
                            aligned.DistanceTo(_target)+.25f<straight.Length)
                        {
                            var key=Cell(aligned,from.Cursor,from.Health,from.Spin);
                            float paid=Spent(from.Cursor,from.Cost);
                            if ((!visited.TryGetValue(key,out var best) || paid<best) &&
                                Bend(new Edge(parent,null,0,aligned,v,0,distance,false),v) is { } bent)
                            {
                                var stop=Cell(bent.Position,from.Cursor,bent.Health,from.Spin);
                                if (!visited.TryGetValue(stop,out best) || paid<best)
                                {
                                    visited[stop]=paid;
                                    Expand(new Joint(bent.Position,from.Cursor,from.Spin,bent.Health,bent.Cost,bent.Steps),false);
                                }
                            }
                        }
                    }
                    var exit=ThroughPortal(parent,v);
                    if (exit!=null)
                    {
                        var key=Cell(exit.Position,from.Cursor,exit.Health,exit.Angle-root.Angle);
                        var score=Spent(from.Cursor,exit.Cost);
                        if (!visited.TryGetValue(key,out var price) || score<price)
                        {
                            visited[key]=score;
                            if (Finish(exit.Steps,exit.Position,exit.Angle)) Publish();
                            var change=TierRules.DeltaAngle(parent.Angle,exit.Angle);
                            if (_request.RotatePathOnPour || Math.Abs(change)<.00001f)
                                Expand(new Joint(exit.Position,from.Cursor,from.Spin+change,exit.Health,exit.Cost,exit.Steps),false);
                        }
                    }
                }
                var start = path.AtDistance(from.Cursor);
                var last = CircleCrossing(path,from.Cursor,start,straight.Length);
                void Suggest(Point2 chord, float arc, Point2 heading, bool terminal = false)
                {
                    var degrees = MathF.Atan2(Point2.Cross(chord,heading),Point2.Dot(chord,heading))*180f/MathF.PI;
                    var diff = TierRules.DeltaAngle(from.Spin,degrees);
                    var left = diff*salts.SunDeltaDegrees > 0;
                    var salt = left ? sun : moon;
                    var unit = left ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees;
                    if (Math.Abs(unit) < .00001f) return;
                    var grains = (int)Math.Round(diff/unit);
                    if (grains < 0 || grains > (salt?.Count ?? 0)) return;
                    var spin = from.Spin + unit * grains;
                    var end = from.P + chord.Rotate(spin);
                    var gap = end.DistanceTo(_target);
                    if (!portals && gap > path.Length - arc + SteeringSlack(.045f) || gap < .001f && !terminal) return;
                    var stroke = new Stroke(from,end,arc,spin,salt,grains);
                    if (!WorthTrying(count,stroke.Cost,pool)) return;
                    var risk=guided ? (index%3==0 ? 1f : .085f) : .32f;
                    var guide = _field.DistanceAt(end,risk);
                    if (portals && _sim.TouchingVortex(end,root.Angle+spin,-.035f) is { } entrance)
                    {
                        var exitDistance=_field.DistanceAt(entrance.ExitCenter,risk);
                        guide=Math.Min(guide,exitDistance+.06f);
                    }
                    var priority = Spent(arc,stroke.Cost) + Math.Min(guide,gap+18)*.9f + gap*.11f;
                    if (guided) priority=Spent(arc,stroke.Cost)+guide+gap*.015f;
                    int band=0;
                    if (heal)
                    {
                        float hp=vitality!.Estimate(from.P,end,from.Health);
                        band=(int)(hp*5);
                        var distance=vitality.Distance(end,hp);
                        if (float.IsFinite(distance))
                            priority=Spent(arc,stroke.Cost)+distance+.05f*gap+.8f*(1-hp);
                        else priority+=5;
                    }
                    if (!float.IsFinite(priority)) return;
                    if (terminal) priority -= 6;
                    if (trackMud) priority+=from.Spread*55;
                    var key = ((int)(end.X*5),(int)(end.Y*5),(int)(arc*3),band+Heading(spin)*8);
                    if (strokeCost.TryGetValue(key,out var best) && priority >= best-.0001f) return;
                    if (queue.Count >= capacity) queue.KeepBest(capacity/2);
                    strokeCost[key] = priority;
                    queue.Push(stroke,priority,stroke.Cost);
                }
                if (last > from.Cursor+.003f)
                    Suggest(path.AtDistance(last)-start,last,straight,true);
                if (_goal<3 && straight.Length>.05f)
                {
                    // A shorter stroke can hit the requested tier before the
                    // centre, saving a turn around the next bend of the path.
                    var inset = _request.ContactRadius * (_goal==1 ? .8f : .15f);
                    if (straight.Length > inset)
                    {
                        var near=CircleCrossing(path,from.Cursor,start,straight.Length-inset);
                        if (near>from.Cursor+.003f) Suggest(path.AtDistance(near)-start,near,straight,true);
                    }
                }
                var extension=Point2.Dot(from.P-_target,_axis);
                if (extension>.02f)
                {
                    var onRay=_target+_axis*extension;
                    var toRay=onRay-from.P;
                    if (toRay.Length>.02f)
                    {
                        var finish=CircleCrossing(path,from.Cursor,start,toRay.Length);
                        if (finish>from.Cursor+.005f) Suggest(path.AtDistance(finish)-start,finish,toRay,true);
                    }
                }
                var guide = _field.TurningWaypoint(from.P,guided ? 2.2f : 3.5f);
                if (heal) guide=vitality!.Waypoint(from.P,from.Health,1.8f+index%3*.65f,guide);
                var unitGuide = guide - from.P;
                if (unitGuide.Length < .04f) unitGuide = straight;
                if (portals && index%3!=0)
                {
                    // Aim at an actual reachable entry, preserving as much
                    // of the paid path after the jump as possible.
                    foreach (var near in _world.Map.Vortexes)
                    {
                        var aim=near.ColliderCenter-from.P;
                        var desired=aim.Length-near.ColliderRadius-_world.Physics.Radius+.11f;
                        if (desired<.06f || desired>Math.Min(remaining,6.5f) ||
                            _field.DistanceAt(near.ExitCenter)>_field.DistanceAt(from.P)+2) continue;
                        var crossing=CircleCrossing(path,from.Cursor,start,desired);
                        if (crossing>from.Cursor+.02f) Suggest(path.AtDistance(crossing)-start,crossing,aim);
                    }
                }
                if (byCount)
                {
                    var next = TangentCut(path,from.Cursor,straight.Length);
                    if (next > from.Cursor+.02f && next < path.Length-.002f)
                    {
                        var chord = path.AtDistance(next)-start;
                        Suggest(chord,next,straight);
                        Suggest(chord,next,unitGuide);
                        if (preserveArc)
                        {
                            Suggest(chord,next,unitGuide.Rotate(22));
                            Suggest(chord,next,unitGuide.Rotate(-22));
                        }
                    }
                }
                foreach (var size in widths)
                {
                    var next = from.Cursor+size;
                    if (next >= path.Length) break;
                    var delta = path.AtDistance(next)-start;
                    if (delta.Length < .6f * size) continue;
                    Suggest(delta,next,straight);
                    Suggest(delta,next,unitGuide);
                    Suggest(delta,next,unitGuide.Rotate(31));
                    Suggest(delta,next,unitGuide.Rotate(-31));
                    Suggest(delta,next,unitGuide.Rotate(63));
                    Suggest(delta,next,unitGuide.Rotate(-63));
                    Suggest(delta,next,delta.Rotate(from.Spin));
                    if (discount)
                    {
                        var step=(retry%3) switch { 0=>4.32f, 1=>10.8f, _=>19.44f };
                        Suggest(delta,next,delta.Rotate(from.Spin+step));
                        Suggest(delta,next,delta.Rotate(from.Spin-step));
                        Suggest(delta,next,delta.Rotate(TierRules.DeltaAngle(root.Angle,_request.Target.Rotation)));
                    }
                }
            }
            bool bridge=pair && !replacing && range>32 && root.Depth+3<=_options.MaxIngredients &&
                double.IsPositiveInfinity(pool.GoalGold(_goal,chain.Count+1)) &&
                _materials.Any(m=>m.Path.Definition.IsTeleportation);
            var ledges=new Dictionary<(int,int,int),Joint>();
            double limit=bridge ? until*.56 : until;
            Expand(search);
            while (queue.TryPop(out var s,out _) && stopwatch.Elapsed.TotalSeconds < limit)
            {
                Check();
                if (!WorthTrying(count,s.Cost,pool)) continue;
                var from = s.From;
                var before = Cell(s.End,s.Arc,1f,s.Spin);
                var spent = Spent(s.Arc,s.Cost);
                if (!conservative && !_hasSwamp && !heal && visited.TryGetValue(before,out var old) && old <= spent) continue;
                // Rebuild just this chord. Final verification reconstructs the
                // entire rotated tail and rechecks salt inventory and grade.
                segment.Clear();
                var start = path.AtDistance(from.Cursor);
                segment.Add(default);
                for (var i=1; i<path.Points.Count && path.ArcAt(i)<s.Arc; i++)
                    if (path.ArcAt(i)>from.Cursor) segment.Add((path.Points[i]-start).Rotate(s.Spin));
                segment.Add(s.End-from.P);
                var angle = root.Angle+s.Spin;
                var turn = _sim.RotateInPlace(from.P,root.Angle+from.Spin,s.Spin-from.Spin,from.Health);
                if (!turn.Success) continue;
                var contour=new Polyline(segment);
                int framesBefore=_sim.SwampFrames;
                var moved = Cross(from.P,contour,angle,turn.Health);
                RecipeStep? recovery=null;
                double total=s.Cost;
                if (life!=null && extra!=null && turn.Health<.99f &&
                    (!moved.Success || moved.Minimum<.045f))
                {
                    var full=Cross(from.P,contour,angle,1);
                    if (full.Success && full.Minimum>.015f)
                    {
                        var target=Math.Min(1,1-full.Minimum+.065f);
                        int grains=(int)MathF.Ceiling((target-turn.Health)/extra.Healing);
                        var bill=total+grains*life.BasePrice;
                        if (grains>0 && grains<=life.Count && WorthTrying(count,bill,pool))
                        {
                            var hp=extra.Refill(turn.Health,grains);
                            var trial=Cross(from.P,contour,angle,hp);
                            if (trial.Success && (!moved.Success || trial.Minimum>moved.Minimum))
                            {
                                moved=trial;
                                recovery=new RecipeStep(life.Id,life.Name,0,"加入生命盐",from.P,RecipeAction.Salt,
                                    angle,amount:grains);
                                total=bill;
                                spent=Spent(s.Arc,total);
                            }
                        }
                    }
                }
                if (!moved.Success || !_sim.InitialPositionAllowed(moved.EndPosition)) continue;
                var pos = moved.EndPosition;
                var key = Cell(pos,s.Arc,moved.Health,s.Spin);
                if (visited.TryGetValue(key,out old) && old <= spent) continue;
                Point2[]? offsets=null;
                float spread=0;
                if (trackMud && (_sim.SwampFrames!=framesBefore || from.Offsets!=null))
                {
                    // The same stir cursor is consumed at every render rate,
                    // but swamp deletion changes the indicator displacement.
                    // Carry alternate positions across subsequent pivots.
                    // A teleport resets this displacement. Full independent
                    // replays still decide whether an entire plan is robust.
                    offsets=new Point2[phases.Length];
                    for (int z=0;z<phases.Length;z++)
                    {
                        var at=from.P+(from.Offsets?[z] ?? default);
                        var motion=RecipeReplay.Stir(_world.Physics,phases[z],at,contour,angle,turn.Health,Check);
                        if (!motion.Success) { spread=float.PositiveInfinity; break; }
                        offsets[z]=motion.EndPosition-pos;
                        spread=Math.Max(spread,offsets[z].Length);
                        if (spread>spreadLimit) break;
                    }
                    _stats.MudProbes++;
                    if (spread>spreadLimit) { _stats.MudSkips++; continue; }
                    spent+=spread*55;
                    if (visited.TryGetValue(key,out old) && old<=spent) continue;
                }
                visited[key] = spent;
                _stats.GeometryPrefixes++;
                var cursor=from.Cursor;
                int item=0;
                while (item+1<chain.Count && cursor>=chain[item].Path.Full.Length)
                    cursor-=chain[item++].Path.Full.Length;
                var current=chain[item].Path.Definition;
                var stir = new RecipeStep(current.Id,current.Name,0,"搅至转折点",pos,RecipeAction.Stir,angle,
                    s.Arc-from.Cursor,stirToEnd:false);
                var dose=s.Grains==0 ? null : new RecipeStep(s.Salt!.Id,s.Salt.Name,0,"旋转剩余路径",
                    from.P,RecipeAction.Salt,angle,amount:s.Grains);
                var steps=dose==null ? (recovery==null ? Append(from.Steps,stir) : Append(from.Steps,recovery,stir))
                    : recovery==null ? Append(from.Steps,dose,stir) : Append(from.Steps,dose,recovery,stir);
                _stats.ChordMoves++;
                if (discount) _stats.PriceStrokes++;
                var gap=RayGap(pos);
                if (!replacing && count==1) _stats.OneGap=Math.Min(_stats.OneGap ?? float.MaxValue,gap);
                else if (!replacing) _stats.PairGap=Math.Min(_stats.PairGap ?? float.MaxValue,gap);
                if (gap < SteeringSlack(.055f))
                {
                    _stats.ChordFinishes++;
                    if (discount) _stats.PriceStops++;
                    if (Finish(steps,pos,angle))
                    {
                        if (relay && _hit!=null)
                        {
                            if (pool.Publish(_request,_hit)) _stats.RelayWins++;
                            _hit=null;
                        }
                        else if (discount && _hit!=null)
                        {
                            if (pool.Publish(_request,_hit)) _stats.PriceWins++;
                            _hit=null;
                        }
                        else Publish();
                    }
                    else if (chain.Count>1) TryIndependent(root,chain,steps);
                }
                if (visited.Count > capacity/2) break;
                if (strokeCost.Count > capacity*3) strokeCost.Clear();
                var pivot=new Joint(pos,s.Arc,s.Spin,moved.Health,total,steps) { Offsets=offsets, Spread=spread };
                if (bridge && gap<range-10 && gap>4 && (!_request.SafeOnly || pivot.Health>.22f))
                {
                    var bin=((int)Math.Floor(pos.X),(int)Math.Floor(pos.Y),item);
                    if (!ledges.TryGetValue(bin,out var previous) || gap<RayGap(previous.P))
                        ledges[bin]=pivot;
                }
                if (pos.DistanceTo(_target) > .01f) Expand(pivot);
            }
            if (bridge && ledges.Count>0 && double.IsPositiveInfinity(pool.GoalGold(_goal,chain.Count+1)))
            {
                var jump=CrossBarrier(root,chain,ledges.Values,index);
                var time=until-stopwatch.Elapsed.TotalSeconds;
                if (jump!=null && time>.02)
                {
                    _stats.BarrierStarts++;
                    _stats.BarrierGap=Math.Min(_stats.BarrierGap ?? float.MaxValue,RayGap(jump.Position));
                    SearchChords(jump,true,retry,time);
                }
            }

            (int,int,int,int) Cell(Point2 p, float arc, float health,float heading) =>
                ((int)MathF.Floor(p.X*resolution),(int)MathF.Floor(p.Y*resolution),(int)arc,(int)(health*(conservative ? 10 : 4))+Heading(heading)*16);
        }
    }
}
