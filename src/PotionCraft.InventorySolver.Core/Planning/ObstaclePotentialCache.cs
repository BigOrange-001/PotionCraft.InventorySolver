using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace PotionCraftInventorySolver.Core.Planning;

// Only derived immutable geometry is shared. Inventory, live state and search frontiers are
// never cached here. Buying/returning herbs can invalidate a job without changing its map.
internal static class ObstaclePotentialCache
{
    internal readonly struct Key : IEquatable<Key>
    {
        private readonly float _sx, _sy, _tx, _ty;
        private readonly bool _allowVortex, _broadClearance;
        private readonly int _inventory;
        public Key(SearchRequest request, bool allowVortex, bool broadClearance)
        {
            _sx = request.Snapshot.Brew!.Position.X; _sy = request.Snapshot.Brew.Position.Y;
            _tx = request.Target.Position.X; _ty = request.Target.Position.Y;
            _allowVortex = allowVortex;
            _broadClearance = broadClearance;
            _inventory=(int)request.Optimization;foreach(var item in request.Snapshot.Inventory)if(item.IsIngredient)_inventory=unchecked(_inventory*31+HashCode.Combine(item.Id,item.Count,item.BasePrice));
        }
        public bool Equals(Key other) => _sx == other._sx && _sy == other._sy && _tx == other._tx && _ty == other._ty &&
            _allowVortex == other._allowVortex && _broadClearance == other._broadClearance && _inventory == other._inventory;
        public override bool Equals(object? obj) => obj is Key key && Equals(key);
        public override int GetHashCode() => HashCode.Combine(_sx, _sy, _tx, _ty, _allowVortex, _inventory, _broadClearance);
    }
    private sealed class Entries
    {
        public readonly Dictionary<Key, ObstaclePotential> Values = new Dictionary<Key, ObstaclePotential>();
        public readonly Queue<Key> Order = new Queue<Key>();
    }
    private static readonly ConditionalWeakTable<WorldSnapshot, Entries> Worlds = new ConditionalWeakTable<WorldSnapshot, Entries>();
    private static readonly ConditionalWeakTable<WorldSnapshot, MapObstacleGrid> Grids = new ConditionalWeakTable<WorldSnapshot, MapObstacleGrid>();
    private static readonly ConditionalWeakTable<WorldSnapshot, MapObstacleGrid> ClearanceGrids = new ConditionalWeakTable<WorldSnapshot, MapObstacleGrid>();

    public static MapObstacleGrid GetOrBuildGrid(WorldSnapshot world, bool broadClearance = false) =>
        broadClearance ? ClearanceGrids.GetValue(world, w => MapObstacleGrid.Build(w.Map, w.Physics, true)) :
            Grids.GetValue(world, w => MapObstacleGrid.Build(w.Map, w.Physics));

    public static ObstaclePotential? Find(SearchRequest request, bool allowVortex = false, bool broadClearance = false)
    {
        if (!Worlds.TryGetValue(request.World, out var entries)) return null;
        lock (entries) return entries.Values.TryGetValue(new Key(request, allowVortex, broadClearance), out var field) ? field : null;
    }

    public static void Store(SearchRequest request, ObstaclePotential field, bool allowVortex = false, bool broadClearance = false)
    {
        if (!field.Complete) return;
        var entries = Worlds.GetValue(request.World, _ => new Entries());
        var key = new Key(request, allowVortex, broadClearance);
        lock (entries)
        {
            if (entries.Values.ContainsKey(key)) return;
            while (entries.Values.Count >= 16) entries.Values.Remove(entries.Order.Dequeue());
            entries.Values.Add(key, field); entries.Order.Enqueue(key);
        }
    }
}
