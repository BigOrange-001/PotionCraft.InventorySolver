using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

namespace PotionCraftInventorySolver.Replay;

internal static class ReplayStore
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static string F(float n) => n.ToString("R", Inv);
    private static string Clean(string s) => s.Replace('\t',' ').Replace('\n',' ').Replace('\r',' ').Trim();
    private static string Effect(GameSnapshot snapshot, RecipeStep s) =>
        snapshot.Targets.FirstOrDefault(t => "effect:" + t.EffectId == s.IngredientId)?.Name ?? s.IngredientId.Substring(7);
    private static string Grade(int tier) => tier == 3 ? "Ⅲ" : tier == 2 ? "Ⅱ" : "Ⅰ";

    // A resumed multi-effect plan may only have one secondary pickup left.
    // PredictedTier still describes the primary, which is already in the pot.
    private static int PickupTier(RecipePlan plan, RecipeStep step, int count)
    {
        var primary = plan.TargetId.Substring(plan.TargetId.LastIndexOf('/') + 1);
        return count == 1 && step.IngredientId == "effect:" + primary ? plan.PredictedTier : step.Amount;
    }

    internal static string Suggest(GameSnapshot snapshot, RecipePlan plan)
    {
        var goals = plan.Steps.Where(s => s.Action == RecipeAction.Collect).ToArray();
        return goals.Length == 1 ? Effect(snapshot, goals[0]) + " " + Grade(PickupTier(plan, goals[0], 1)) + " 药剂"
            : goals.Length + "效 · " + string.Join("、", goals.Select(s => Effect(snapshot, s)));
    }

    internal static string StartKey(GameSnapshot snap)
    {
        var b = snap.Brew;
        if (b == null || (b.Position.Length <= .01f && b.CollectedEffects.Count == 0 &&
            !b.UsedComponents.Any(i => i.IsIngredient) && !(b.Motion?.RemainingPathLength > .001f) &&
            string.IsNullOrEmpty(b.MortarIngredientId) && Math.Abs(b.Angle) < .01f)) return "";
        return FormattableString.Invariant($"{b.Position.X:F3},{b.Position.Y:F3},{b.Angle:F2},{b.Motion?.RemainingPathLength:F3},{b.MortarIngredientId},{b.MortarGrind:F4}/") +
            string.Join(",", b.CollectedEffects) + "/" + string.Join(",", b.UsedComponents.Select(i => i.Id + "=" + i.Count));
    }

    internal static string Encode(string title, GameSnapshot snap, RecipePlan plan, Func<string,Point2> exit)
    {
        var goals = plan.Steps.Where(s => s.Action == RecipeAction.Collect).ToArray();
        if (goals.Length == 0) throw new InvalidDataException("当前方案没有收效步骤");
        int Tier(RecipeStep s) => PickupTier(plan, s, goals.Length);
        var grade = string.Join("+", goals.Select(s => Grade(Tier(s))));
        // TSV column 6 is always gold, including when the active plan was ranked in V3 points.
        var gold = RecipePricing.ForSearch(snap, false);
        var cost = ReferenceEquals(gold, snap) && plan.MaterialCost != null
            ? plan.MaterialCost : new MaterialCostLedger(gold).Estimate(plan.Steps);
        var conditions = plan.SaltGrains == 0 ? "无盐" : $"盐{plan.SaltGrains}粒";
        if (plan.UsesVortex) conditions += " · 漩涡";
        var start = StartKey(snap);
        if (start.Length > 0) conditions += " · 接续";
        var rows = new List<string> { string.Join("\t", Clean(title), snap.BaseId, Clean(snap.BaseName),
            grade, conditions, cost.Complete ? cost.Total.ToString("0.#", Inv) : "?", F(plan.MinimumHealth), start) };
        foreach (var s in plan.Steps)
        {
            var id = s.IngredientId;
            if (id.StartsWith("vortex:", StringComparison.Ordinal))
            {
                var v = exit(id.Substring(7));
                id = "vortex:" + F(v.X) + "," + F(v.Y);
            }
            var collect = s.Action == RecipeAction.Collect;
            var name = collect ? "收取 " + Effect(snap,s) + " " + Grade(Tier(s)) : s.Name;
            var pos = s.ExpectedPosition;
            rows.Add(string.Join("\t", s.Action.ToString(), id, F(s.GrindFraction), pos.HasValue ? F(pos.Value.X) : "",
                pos.HasValue ? F(pos.Value.Y) : "", F(s.ExpectedAngle), F(s.TravelDistance), s.StirToEnd.ToString(),
                s.MinimumGrind.ToString(), s.IsTeleportation.ToString(), (collect ? Tier(s) : s.Amount).ToString(Inv),
                F(s.TargetHeat), s.ExpectedRemainingPathLength?.ToString("R", Inv) ?? "None", s.AdaptiveStir.ToString(),
                s.QueueOnly.ToString(), Clean(name), Clean(s.Instruction), F(s.PositionTolerance),
                s.GrindInterval?.Minimum.ToString("R", Inv) ?? "", s.GrindInterval?.Maximum.ToString("R", Inv) ?? ""));
        }
        return string.Join("\n", rows);
    }

    internal static ReplayPreset Save(string folder, string data, string? existing = null)
    {
        var preset = new ReplayPreset(new StringReader(data));
        preset.Resolve(_ => "check");
        Directory.CreateDirectory(folder);
        var path = existing ?? Path.Combine(folder, DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", Inv) + "-" + Guid.NewGuid().ToString("N") + ".tsv");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, data);
            if (existing == null) File.Move(temp, path);
            else File.Replace(temp, path, null);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        preset.FilePath = path;
        return preset;
    }

    internal static ReplayPreset Rename(string folder, ReplayPreset preset, string name)
    {
        var path = preset.FilePath ?? throw new InvalidOperationException("内置配方不能重命名");
        var text = File.ReadAllText(path);
        return Save(folder, Clean(name) + text.Substring(text.IndexOf('\t')), path);
    }

    internal static List<ReplayPreset> Load(string folder, Action<string> warn)
    {
        var result = new List<ReplayPreset>();
        try
        {
            if (Directory.Exists(folder))
            foreach (var path in Directory.GetFiles(folder, "*.tsv").OrderByDescending(x => x, StringComparer.Ordinal))
            {
                try
                {
                    using var reader = File.OpenText(path);
                    var item = new ReplayPreset(reader) { FilePath = path };
                    item.Resolve(_ => "check");
                    result.Add(item);
                }
                catch (Exception ex) { warn(path + " " + ex.Message); }
            }
        }
        catch (Exception ex) { warn(ex.Message); }
        result.AddRange(ReplayPreset.Catalog());
        return result;
    }
}
