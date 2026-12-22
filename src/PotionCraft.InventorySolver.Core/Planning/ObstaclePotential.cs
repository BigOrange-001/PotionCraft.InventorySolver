using System;
using System.Collections.Generic;
using System.Diagnostics;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed class MapObstacleGrid
{
    internal readonly float[] Costs;
    private MapObstacleGrid(Bounds2 bounds, int width, int height, float cellSize, float[] costs)
    {
        Bounds = bounds;
        Width = width;
        Height = height;
        CellSize = cellSize;
        Costs = costs;
    }

    public Bounds2 Bounds { get; }
    public int Width { get; }
    public int Height { get; }
    public float CellSize { get; }
    public int CellCount => Costs.Length;
    public Point2 Centre(int x, int y) => new Point2(Bounds.MinX + (x + 0.5f) * CellSize, Bounds.MinY + (y + 0.5f) * CellSize);

    public static MapObstacleGrid ForWorld(WorldSnapshot world) => ObstaclePotentialCache.GetOrBuildGrid(world);

    public static MapObstacleGrid Build(MapGeometry map, PhysicsSettings physics) => Build(map, physics, false);

    internal static MapObstacleGrid Build(MapGeometry map, PhysicsSettings physics, bool broadClearance)
    {
        var bounds = map.Bounds;
        var spanX = Math.Max(0.1f, bounds.MaxX - bounds.MinX);
        var spanY = Math.Max(0.1f, bounds.MaxY - bounds.MinY);
        var cell = broadClearance ? Math.Max(0.45f, (float)Math.Sqrt(spanX * spanY / 65000.0)) : MapFieldAtlas.Resolution;
        var width = Math.Max(1, (int)Math.Ceiling(spanX / cell));
        var height = Math.Max(1, (int)Math.Ceiling(spanY / cell));
        var costs = new float[width * height];
        for (var i = 0; i < costs.Length; i++) costs[i] = 1f;

        if (map.Forcefield.Count >= 3)
        {
            var xs = new List<float>(16);
            var n = map.Forcefield.Count;
            for (var y = 0; y < height; y++)
            {
                var py = bounds.MinY + (y + 0.5f) * cell;
                xs.Clear();
                for (var i = 0; i < n; i++)
                {
                    var a = map.Forcefield[i];
                    var b = map.Forcefield[(i + 1) % n];
                    if ((a.Y > py) != (b.Y > py))
                        xs.Add(a.X + (py - a.Y) * (b.X - a.X) / (b.Y - a.Y));
                }
                if (xs.Count == 0)
                {
                    var row = y * width;
                    for (var x = 0; x < width; x++) costs[row + x] = float.PositiveInfinity;
                    continue;
                }
                xs.Sort();
                var spanIdx = 0;
                var rowBase = y * width;
                for (var x = 0; x < width; x++)
                {
                    var px = bounds.MinX + (x + 0.5f) * cell;
                    while (spanIdx + 1 < xs.Count && px > xs[spanIdx + 1]) spanIdx += 2;
                    if (spanIdx + 1 >= xs.Count || px < xs[spanIdx]) costs[rowBase + x] = float.PositiveInfinity;
                }
            }
        }

        // Guidance is optimistic; only the exact simulator decides clearance. Do not
        // weld a physically passable narrow corridor shut with grid-cell inflation.
        var extent = broadClearance ? physics.Radius + physics.Offset.Length + physics.Clearance + cell * 0.55f : physics.Radius;

        if (!physics.InstantRegeneration)
        {
            foreach (var zone in map.Zones)
            {
                if (zone.Kind != ZoneKind.Heal) continue;
                var zb = zone.Bounds.Expand(extent);
                var minX = Math.Max(0, (int)Math.Floor((zb.MinX - bounds.MinX) / cell));
                var maxX = Math.Min(width - 1, (int)Math.Floor((zb.MaxX - bounds.MinX) / cell));
                var minY = Math.Max(0, (int)Math.Floor((zb.MinY - bounds.MinY) / cell));
                var maxY = Math.Min(height - 1, (int)Math.Floor((zb.MaxY - bounds.MinY) / cell));
                for (var y = minY; y <= maxY; y++)
                {
                    var cy = bounds.MinY + (y + 0.5f) * cell;
                    var row = y * width;
                    for (var x = minX; x <= maxX; x++)
                    {
                        var id = row + x;
                        if (costs[id] != 1f) continue;
                        var cx = bounds.MinX + (x + 0.5f) * cell;
                        if (zone.IntersectsCircle(new Point2(cx, cy), extent)) costs[id] = 0.85f;
                    }
                }
            }
        }

        var weakCost = physics.InstantRegeneration ? 4f : 2.5f;
        foreach (var zone in map.Zones)
        {
            if (zone.Kind == ZoneKind.Heal || zone.Kind == ZoneKind.Swamp) continue;
            var shapeCost = zone.Kind == ZoneKind.Excluded || zone.Kind == ZoneKind.ForcefieldEdge
                ? float.PositiveInfinity
                : zone.Kind == ZoneKind.Strong ? 30f : weakCost;

            var zb = zone.Bounds.Expand(extent);
            var minX = Math.Max(0, (int)Math.Floor((zb.MinX - bounds.MinX) / cell));
            var maxX = Math.Min(width - 1, (int)Math.Floor((zb.MaxX - bounds.MinX) / cell));
            var minY = Math.Max(0, (int)Math.Floor((zb.MinY - bounds.MinY) / cell));
            var maxY = Math.Min(height - 1, (int)Math.Floor((zb.MaxY - bounds.MinY) / cell));
            for (var y = minY; y <= maxY; y++)
            {
                var cy = bounds.MinY + (y + 0.5f) * cell;
                var row = y * width;
                for (var x = minX; x <= maxX; x++)
                {
                    var id = row + x;
                    if (costs[id] >= shapeCost) continue;
                    var cx = bounds.MinX + (x + 0.5f) * cell;
                    if (zone.IntersectsCircle(new Point2(cx, cy), extent)) costs[id] = shapeCost;
                }
            }
        }

        return new MapObstacleGrid(bounds, width, height, cell, costs);
    }
}

// A guidance grid, never a replacement for the continuous bottle/HP simulator.
public sealed class ObstaclePotential
{
    private readonly MapObstacleGrid _grid;
    private readonly int _winMinX, _winMinY, _winWidth, _winHeight;
    private readonly float[] _distance;
    // Physical distance along the same predecessor chain. Paying the danger
    // penalty every time a lane ranks a state can starve every later approach
    // to a narrow passage after the first, expensive crossing succeeds.
    private readonly float[] _motion;

    private ObstaclePotential(MapObstacleGrid grid, int winMinX, int winMinY, int winWidth, int winHeight)
    {
        _grid = grid;
        _winMinX = winMinX;
        _winMinY = winMinY;
        _winWidth = winWidth;
        _winHeight = winHeight;
        _distance = new float[winWidth * winHeight];
        _motion = new float[_distance.Length];
        Array.Fill(_motion,float.PositiveInfinity);
        for (var i = 0; i < _distance.Length; i++) _distance[i] = float.PositiveInfinity;
    }

    public float CellSize => _grid.CellSize;
    public double Milliseconds { get; private set; }
    public bool Complete { get; private set; }
    public int CellCount => _distance.Length;
    public int SeedCount { get; private set; }
    public Point2 Centre(int lx, int ly) => _grid.Centre(_winMinX + lx, _winMinY + ly);

    public static ObstaclePotential Build(MapGeometry map, PhysicsSettings physics, Point2 start, Point2 target, Point2 origin,
        SpatialHash index, bool avoidVortex, Action check, Func<bool>? timeUp = null, MapObstacleGrid? cachedGrid = null, Point2? crystalJump = null, float crystalCost = 0,
        bool discountPour = false)
    {
        var watch = Stopwatch.StartNew();
        check();
        var grid = cachedGrid ?? MapObstacleGrid.Build(map, physics);
        var cell = grid.CellSize;
        var radius = physics.Radius + physics.Offset.Length + physics.Clearance;
        var allowVortexPortals = !avoidVortex && map.Vortexes.Count > 0;

        var ray = target - origin;
        var k = float.PositiveInfinity;
        if (ray.X > 0) k = Math.Min(k, (map.Bounds.MaxX - origin.X) / ray.X);
        if (ray.X < 0) k = Math.Min(k, (map.Bounds.MinX - origin.X) / ray.X);
        if (ray.Y > 0) k = Math.Min(k, (map.Bounds.MaxY - origin.Y) / ray.Y);
        if (ray.Y < 0) k = Math.Min(k, (map.Bounds.MinY - origin.Y) / ray.Y);
        var rayEnd = float.IsInfinity(k) ? target : origin + ray * Math.Max(1, k - 0.001f);

        int minX, minY, maxX, maxY;
        if (allowVortexPortals)
        {
            minX = 0; minY = 0; maxX = grid.Width - 1; maxY = grid.Height - 1;
        }
        else
        {
            var envelope = Bounds2.Points(new[] { start, origin, target, rayEnd }).Expand(8);
            minX = Math.Max(0, (int)Math.Floor((envelope.MinX - grid.Bounds.MinX) / cell));
            maxX = Math.Min(grid.Width - 1, (int)Math.Floor((envelope.MaxX - grid.Bounds.MinX) / cell));
            minY = Math.Max(0, (int)Math.Floor((envelope.MinY - grid.Bounds.MinY) / cell));
            maxY = Math.Min(grid.Height - 1, (int)Math.Floor((envelope.MaxY - grid.Bounds.MinY) / cell));
        }

        var winWidth = Math.Max(1, maxX - minX + 1);
        var winHeight = Math.Max(1, maxY - minY + 1);
        var field = new ObstaclePotential(grid, minX, minY, winWidth, winHeight);

        var queue = new RadixDistanceQueue();
        void Seed(Point2 point)
        {
            var gx = (int)Math.Floor((point.X - grid.Bounds.MinX) / cell);
            var gy = (int)Math.Floor((point.Y - grid.Bounds.MinY) / cell);
            for (var dy = -1; dy <= 1; dy++) for (var dx = -1; dx <= 1; dx++)
            {
                var ax = gx + dx; var ay = gy + dy;
                if (ax < minX || ay < minY || ax > maxX || ay > maxY) continue;
                var gid = ay * grid.Width + ax;
                var lid = (ay - minY) * winWidth + (ax - minX);
                if (float.IsInfinity(grid.Costs[gid]) || field._distance[lid] == 0 || grid.Centre(ax, ay).DistanceTo(point) > cell * 0.85f) continue;
                field._distance[lid] = 0;
                field._motion[lid] = 0;
                queue.Push(lid, 0);
                field.SeedCount++;
            }
        }

        Seed(target);
        var nearby = new List<ZoneShape>(); var seen = new HashSet<int>(); var hits = new List<HitInterval>();
        var firstHit = 1f;
        index.Query(Bounds2.Segment(target, rayEnd).Expand(radius), nearby, seen);
        foreach (var zone in nearby)
        {
            if (zone.Kind == ZoneKind.Heal || zone.Kind == ZoneKind.Swamp || zone.Kind == ZoneKind.Weak) continue;
            hits.Clear(); zone.Intersections(target, rayEnd, radius, hits);
            foreach (var hit in hits) firstHit = Math.Min(firstHit, hit.Start);
        }
        var safeLength = target.DistanceTo(rayEnd) * firstHit;
        var direction = ray.Length > 0.00001f ? ray / ray.Length : new Point2(0, 0);
        for (var distance = 0f; distance < safeLength; distance += cell * 0.7f)
        {
            var point = target + direction * distance;
            if (!map.Contains(point)) break;
            Seed(point);
        }

        Dictionary<int, List<VortexDefinition>>? exitCellToVortexes = null;
        if (allowVortexPortals)
        {
            exitCellToVortexes = new Dictionary<int, List<VortexDefinition>>();
            foreach (var vortex in map.Vortexes)
            {
                var egx = (int)Math.Floor((vortex.ExitCenter.X - grid.Bounds.MinX) / cell);
                var egy = (int)Math.Floor((vortex.ExitCenter.Y - grid.Bounds.MinY) / cell);
                for (var dy = -1; dy <= 1; dy++) for (var dx = -1; dx <= 1; dx++)
                {
                    var ax = egx + dx; var ay = egy + dy;
                    if (ax < minX || ay < minY || ax > maxX || ay > maxY) continue;
                    var gid = ay * grid.Width + ax;
                    if (float.IsInfinity(grid.Costs[gid])) continue;
                    if (dx != 0 || dy != 0)
                    {
                        var centerLid = egy * grid.Width + egx;
                        if (egx >= minX && egx <= maxX && egy >= minY && egy <= maxY && !float.IsInfinity(grid.Costs[centerLid])) continue;
                        if (grid.Centre(ax, ay).DistanceTo(vortex.ExitCenter) > cell * 1.1f) continue;
                    }
                    var lid = (ay - minY) * winWidth + (ax - minX);
                    if (!exitCellToVortexes.TryGetValue(lid, out var list)) exitCellToVortexes[lid] = list = new List<VortexDefinition>(1);
                    list.Add(vortex);
                }
            }
        }

        var iterations = 0;
        var gridCosts = grid.Costs;
        var gridWidth = grid.Width;
        var dists = field._distance;

        while (queue.TryPop(out var current, out var distance))
        {
            if ((iterations++ & 63) == 0)
            {
                check();
                if (timeUp?.Invoke() == true) { field.Milliseconds = watch.Elapsed.TotalMilliseconds; return field; }
            }
            if (distance > dists[current]) continue;
            var lx = current % winWidth;
            var ly = current / winWidth;
            var ax = minX + lx;
            var ay = minY + ly;
            var curCost = gridCosts[ay * gridWidth + ax];

            for (var dy = -1; dy <= 1; dy++) for (var dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                var nlx = lx + dx; var nly = ly + dy;
                if (nlx < 0 || nly < 0 || nlx >= winWidth || nly >= winHeight) continue;
                var nax = minX + nlx; var nay = minY + nly;
                var nCost = gridCosts[nay * gridWidth + nax];
                if (float.IsInfinity(nCost)) continue;
                if (dx != 0 && dy != 0 && (float.IsInfinity(gridCosts[ay * gridWidth + nax]) || float.IsInfinity(gridCosts[nay * gridWidth + ax]))) continue;
                var next = nly * winWidth + nlx;
                float length = cell * (dx != 0 && dy != 0 ? 1.41421356f : 1f);
                float motion = length;
                if (discountPour)
                {
                    // Dijkstra expands backwards. A predecessor farther
                    // from home can pour the inward component for free.
                    // Retain a small radial cost and the full wall penalty.
                    var radial = grid.Centre(nax,nay)-origin;
                    var offset = new Point2(dx*cell,dy*cell);
                    if (Point2.Dot(radial,offset)>0)
                    {
                        float transverse = Math.Abs(Point2.Cross(radial,offset))/Math.Max(.0001f,radial.Length);
                        motion = .14f*motion + .86f*transverse;
                    }
                }
                float terrain = (curCost + nCost) * .5f;
                // Healing terrain discounts motion proportionally. Never
                // subtract a full-length discount from a shorter edge.
                var step = discountPour && terrain > 1 ? motion + length*(terrain-1) : motion*terrain;
                var value = distance + step;
                if (value >= dists[next]) continue;
                dists[next] = value;
                field._motion[next] = field._motion[current]+motion;
                queue.Push(next, value);
            }

            if(crystalJump.HasValue && crystalCost>0)
            {
                var previous=field.Centre(lx,ly)-crystalJump.Value;
                var px=(int)Math.Floor((previous.X-grid.Bounds.MinX)/cell)-minX;
                var py=(int)Math.Floor((previous.Y-grid.Bounds.MinY)/cell)-minY;
                if(px>=0&&py>=0&&px<winWidth&&py<winHeight)
                {
                    var gid=(py+minY)*gridWidth+px+minX;var lid=py*winWidth+px;var value=distance+crystalCost;
                    if(!float.IsInfinity(gridCosts[gid])&&value<dists[lid]){
                        dists[lid]=value;
                        field._motion[lid]=field._motion[current]+crystalJump.Value.Length;
                        queue.Push(lid,value);
                    }
                }
            }

            if (exitCellToVortexes != null && exitCellToVortexes.TryGetValue(current, out var portList))
            {
                foreach (var vortex in portList)
                {
                    var reach = vortex.ColliderRadius + radius;
                    var vMinX = Math.Max(minX, (int)Math.Floor((vortex.ColliderCenter.X - reach - grid.Bounds.MinX) / cell));
                    var vMaxX = Math.Min(maxX, (int)Math.Floor((vortex.ColliderCenter.X + reach - grid.Bounds.MinX) / cell));
                    var vMinY = Math.Max(minY, (int)Math.Floor((vortex.ColliderCenter.Y - reach - grid.Bounds.MinY) / cell));
                    var vMaxY = Math.Min(maxY, (int)Math.Floor((vortex.ColliderCenter.Y + reach - grid.Bounds.MinY) / cell));
                    var jumpVal = distance + 0.8f;
                    for (var vay = vMinY; vay <= vMaxY; vay++) for (var vax = vMinX; vax <= vMaxX; vax++)
                    {
                        var vgid = vay * gridWidth + vax;
                        if (float.IsInfinity(gridCosts[vgid])) continue;
                        if (grid.Centre(vax, vay).DistanceTo(vortex.ColliderCenter) > reach) continue;
                        var vlid = (vay - minY) * winWidth + (vax - minX);
                        if (jumpVal >= dists[vlid]) continue;
                        dists[vlid] = jumpVal;
                        field._motion[vlid] = field._motion[current]+.8f;
                        queue.Push(vlid, jumpVal);
                    }
                }
            }
        }

        field.Complete = true;
        field.Milliseconds = watch.Elapsed.TotalMilliseconds;
        return field;
    }

    public float DistanceAt(Point2 point) => DistanceAt(point,1);

    internal float DistanceAt(Point2 point,float risk)
    {
        if (!Complete) return float.PositiveInfinity;
        var cell = _grid.CellSize;
        var gx = (int)Math.Floor((point.X - _grid.Bounds.MinX) / cell) - _winMinX;
        var gy = (int)Math.Floor((point.Y - _grid.Bounds.MinY) / cell) - _winMinY;
        var best = float.PositiveInfinity;
        for (var dy = -1; dy <= 1; dy++) for (var dx = -1; dx <= 1; dx++)
        {
            var lx = gx + dx; var ly = gy + dy;
            if (lx >= 0 && ly >= 0 && lx < _winWidth && ly < _winHeight)
            {
                var id=ly*_winWidth+lx;
                var cost=_distance[id];
                if (risk<1 && float.IsFinite(cost))
                    cost=_motion[id]+(cost-_motion[id])*risk;
                best=Math.Min(best,cost+Centre(lx,ly).DistanceTo(point));
            }
        }
        return best;
    }

    // A short descending chain gives an obstacle-aware turning landmark. This only orders
    // actions: it never replaces the subsequent complete forward collision simulation.
    public Point2 TurningWaypoint(Point2 point, float lookAhead)
    {
        if (!Complete) return point;
        var cell = _grid.CellSize;
        var lx = Math.Max(0, Math.Min(_winWidth - 1, (int)((point.X - _grid.Bounds.MinX) / cell) - _winMinX));
        var ly = Math.Max(0, Math.Min(_winHeight - 1, (int)((point.Y - _grid.Bounds.MinY) / cell) - _winMinY));
        var result = point;
        var steps = Math.Max(1, (int)Math.Ceiling(lookAhead / cell));
        var gridWidth = _grid.Width;
        var gridCosts = _grid.Costs;
        for (var i = 0; i < steps; i++)
        {
            var bx = lx; var by = ly; var best = _distance[ly * _winWidth + lx];
            var ay = _winMinY + ly; var ax = _winMinX + lx;
            for (var dy = -1; dy <= 1; dy++) for (var dx = -1; dx <= 1; dx++)
            {
                var nlx = lx + dx; var nly = ly + dy;
                if (nlx < 0 || nly < 0 || nlx >= _winWidth || nly >= _winHeight) continue;
                var nax = _winMinX + nlx; var nay = _winMinY + nly;
                if (dx != 0 && dy != 0 && (float.IsInfinity(gridCosts[ay * gridWidth + nax]) || float.IsInfinity(gridCosts[nay * gridWidth + ax]))) continue;
                var value = _distance[nly * _winWidth + nlx];
                if (value < best) { best = value; bx = nlx; by = nly; }
            }
            if (lx == bx && ly == by) break;
            lx = bx; ly = by; result = Centre(lx, ly);
            if (best <= 0) break;
        }
        return result;
    }
}
