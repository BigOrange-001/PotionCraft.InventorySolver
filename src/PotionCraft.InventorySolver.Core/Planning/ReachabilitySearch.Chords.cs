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

    // A lower-cost or shorter route can be hidden behind a bend. Search
    // orientation and remaining contour together, paying only for actual salt.
    private void SearchChords(Prefix root)
    {
        if (_field == null || !_request.AllowRotationSalts || _order.ForbidsSalts || _options.MaxIngredients < 1) return;
        var salts = _world.Salts;
        var sun = _request.Snapshot.Inventory.FirstOrDefault(i => i.Id == salts.SunId && i.Count > 0);
        var moon = _request.Snapshot.Inventory.FirstOrDefault(i => i.Id == salts.MoonId && i.Count > 0);
        if (sun == null && moon == null) return;
        var pool = _lane.Shared.Pool!;
        var range = root.Position.DistanceTo(_target);
        var available = _materials.Where(m => !m.Path.Definition.IsTeleportation &&
            m.Path.Full.Length > range+.1f && CanAdd(root.Used,m,root.Cost) &&
            _order.TerminalMaterialsSatisfied(root.Used.Add(m.Id)) && WorthTrying(1,m.Price,pool))
            .OrderByDescending(m => m.Path.Full.Length).ToArray();
        if (available.Length == 0) return;
        int index = _lane.Index - _lane.Index / 6;
        var n = Math.Max(1,_lane.Count - _lane.Count / 6);
        var stopwatch = Stopwatch.StartNew();
        var seconds = Math.Min(_options.BudgetSeconds*.32,6);
        int work = Math.Min(available.Length, Math.Max(1,(available.Length+n-1)/n));
        for (int attempt=0; attempt<work && stopwatch.Elapsed.TotalSeconds < seconds; attempt++)
        {
            var id = index + attempt*n;
            Crawl(available[id % available.Length],seconds*(attempt+1)/work);
        }

        void Crawl(Material material, double until)
        {
            var path = material.Path.Full;
            var m = material.Path.Definition;
            var queue = new MinPriorityQueue<Stroke>();
            var visited = new Dictionary<(int,int,int,int),float>();
            var capacity = Math.Clamp(_options.MemoryMiB * 1024 / _lane.Count, 384, 60000);
            var segment = new List<Point2>();
            var search = new Joint(root.Position,0,0,root.Health,material.Price,
                new[] { new RecipeStep(m.Id,m.Name,1,"投料后先不搅拌",root.Position,expectedAngle:root.Angle,queueOnly:true) });
            var weight = (index % 3) switch { 0 => .002f, 1 => .015f, _ => .045f };
            var factor = index % 4 == 1 ? .64f : index % 4 == 2 ? .86f : .28f;
            var resolution = index % 3 == 2 ? 1.5f : 2.5f;
            var widths = new[] { .85f,1.45f,2.3f,3.75f,5.9f,8.4f };
            var strokeCost = new Dictionary<(int,int,int),float>();
            float Spent(float cursor, double cost) => cursor*factor + (float)cost*weight;
            void Expand(Joint from)
            {
                var remaining = path.Length - from.Cursor;
                var straight = _target - from.P;
                if (straight.Length > remaining+.04f) return;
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
                    if (gap > path.Length - arc + .045f || gap < .001f && !terminal) return;
                    var stroke = new Stroke(from,end,arc,spin,salt,grains);
                    if (!WorthTrying(1,stroke.Cost,pool)) return;
                    var guide = _field.DistanceAt(end);
                    var priority = Spent(arc,stroke.Cost) + Math.Min(guide,gap+18)*.9f + gap*.11f;
                    if (terminal) priority -= 6;
                    var key = ((int)(end.X*5),(int)(end.Y*5),(int)(arc*3));
                    if (strokeCost.TryGetValue(key,out var best) && priority >= best-.0001f) return;
                    if (queue.Count >= capacity) return;
                    strokeCost[key] = priority;
                    queue.Push(stroke,priority,stroke.Cost);
                }
                if (last > from.Cursor+.003f)
                    Suggest(path.AtDistance(last)-start,last,straight,true);
                var guide = _field.TurningWaypoint(from.P,3.5f);
                var unitGuide = guide - from.P;
                if (unitGuide.Length < .04f) unitGuide = straight;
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
                }
            }
            Expand(search);
            while (queue.TryPop(out var s,out _) && stopwatch.Elapsed.TotalSeconds < until)
            {
                Check();
                if (!WorthTrying(1,s.Cost,pool)) continue;
                var from = s.From;
                var before = Cell(s.End,s.Arc,1f);
                var spent = Spent(s.Arc,s.Cost);
                if (!_hasSwamp && visited.TryGetValue(before,out var old) && old <= spent) continue;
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
                var moved = RecipeReplay.Stir(_world.Physics,_sim,from.P,new Polyline(segment),angle,turn.Health,Check);
                if (!moved.Success || !_sim.InitialPositionAllowed(moved.EndPosition)) continue;
                var pos = moved.EndPosition;
                var key = Cell(pos,s.Arc,moved.Health);
                if (visited.TryGetValue(key,out old) && old <= spent) continue;
                visited[key] = spent;
                _stats.GeometryPrefixes++;
                var stir = new RecipeStep(m.Id,m.Name,0,"搅至转折点",pos,RecipeAction.Stir,angle,
                    s.Arc-from.Cursor,stirToEnd:false);
                var steps = s.Grains == 0 ? Append(from.Steps,stir) :
                    Append(from.Steps,new RecipeStep(s.Salt!.Id,s.Salt.Name,0,"旋转剩余路径",from.P,
                        RecipeAction.Salt,angle,amount:s.Grains),stir);
                if (pos.DistanceTo(_target) < .055f && Finish(steps,pos,angle)) Publish();
                if (visited.Count > capacity/2 || strokeCost.Count > capacity*3) break;
                if (pos.DistanceTo(_target) > .01f)
                    Expand(new Joint(pos,s.Arc,s.Spin,moved.Health,s.Cost,steps));
            }

            (int,int,int,int) Cell(Point2 p, float arc, float health) =>
                ((int)MathF.Floor(p.X*resolution),(int)MathF.Floor(p.Y*resolution),(int)arc,(int)(health*4));
        }
    }
}
