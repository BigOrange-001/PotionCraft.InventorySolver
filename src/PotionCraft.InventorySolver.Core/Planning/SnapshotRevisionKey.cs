using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static class SnapshotRevisionKey
{
    public static string Create(GameSnapshot state, string target, bool respect, long mapVersion, Polyline remaining, bool rotate) =>
        Create(state, target, respect, mapVersion, remaining, rotate, true);

    public static string Create(GameSnapshot state, string target, bool respect, long mapVersion, Polyline remaining, bool rotate,
        bool allowRotationSalts, bool allowVortex = SearchPolicy.AllowVortexByDefault, IEnumerable<PendingSegment>? pendingSegments = null, OptimizationMode optimization = OptimizationMode.CostFirst,
        IEnumerable<string>? selectedBonuses = null, int maxTargetTier = 3, bool safeOnly = SearchPolicy.SafeOnlyByDefault)
    {
        var b = new StringBuilder();
        void Add(object? value) { b.Append(Convert.ToString(value, CultureInfo.InvariantCulture)); b.Append('|'); }
        void Number(float value, float scale) => Add(Math.Round(value * scale));
        Add(state.IsReady); Add(state.BaseId); Add(mapVersion); Add(target); Add(respect); Add(rotate);
        Add(allowRotationSalts); Add(allowVortex); Add(safeOnly);
        Add(optimization); Add(TargetTierPolicy.NormalizeCap(maxTargetTier));
        if (respect && selectedBonuses != null)
            foreach (var bonus in selectedBonuses.Distinct().OrderBy(k => k, StringComparer.Ordinal)) { Add("bonus"); Add(bonus); }
        var selected = state.Targets.FirstOrDefault(t => t.Id == target);
        if (selected != null) { Number(selected.Position.X, 1000); Number(selected.Position.Y, 1000); Number(selected.Rotation, 50); Add(selected.Discovery == EffectDiscovery.Collected); }
        var brew = state.Brew;
        if (brew != null)
        {
            Number(brew.Position.X, 1000); Number(brew.Position.Y, 1000); Number(brew.Angle, 50); Number(brew.Health, 1000); Number(brew.Heat, 1000);
            Add(brew.MortarIngredientId); Number(brew.MortarGrind, 1000);
            foreach (var i in brew.UsedComponents.OrderBy(i => i.Id, StringComparer.Ordinal)) { Add(i.Id); Add(i.Count); Add(i.BasePrice); Add(i.PriceKnown); }
            foreach (var id in brew.CollectedEffects) Add(id);
        }
        foreach (var i in state.Inventory.OrderBy(i => i.Id, StringComparer.Ordinal)) { Add(i.Id); Add(i.Count); Add(i.BasePrice); Add(i.RarityWeight); Add(i.PriceKnown); }
        if (respect && state.Order != null)
        {
            Add(state.Order.Id); foreach (var id in state.Order.DesiredEffectIds) Add(id);
            foreach (var r in state.Order.Requirements) { Add(r.Type); Add(r.ItemId); Add(r.Amount); Add(r.Mandatory); Add(r.Recognized); }
        }
        if (pendingSegments != null)
        {
            foreach (var seg in pendingSegments)
            {
                Add(seg.IsTeleportation);
                foreach (var p in seg.Path.Points) { Number(p.X, 1000); Number(p.Y, 1000); }
            }
        }
        else foreach (var p in remaining.Points) { Number(p.X, 1000); Number(p.Y, 1000); }
        return b.ToString();
    }
}
