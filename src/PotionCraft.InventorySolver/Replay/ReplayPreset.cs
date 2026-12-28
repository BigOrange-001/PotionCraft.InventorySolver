using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

namespace PotionCraftInventorySolver.Replay;

// Only the playback tab reads these resources. Search never receives recorded steps.
internal sealed class ReplayPreset
{
    internal readonly string Title, BaseId, Label, Effects, Ingredients;
    internal readonly float MinimumHealth;
    internal string? FilePath { get; set; }
    internal readonly string StartKey;
    private readonly string[][] _rows;
    internal int Count => _rows.Length;
    internal readonly string Price;
    internal readonly int IngredientCount;
    internal readonly string[] Slots;

    internal static ReplayPreset[] Catalog()
    {
        var assembly = typeof(ReplayPreset).Assembly;
        return assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("Replay.", StringComparison.Ordinal) && n.EndsWith(".tsv", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal).Select(n =>
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(n)!);
                return new ReplayPreset(reader);
            }).ToArray();
    }

    private static float Number(string s) => float.Parse(s, CultureInfo.InvariantCulture);
    internal ReplayPreset(TextReader reader)
    {
        var h = (reader.ReadLine() ?? "").Split('\t');
        if (h.Length is not (7 or 8)) throw new InvalidDataException("回放标题格式不正确");
        StartKey = h.Length == 8 ? h[7] : "";
        Title = h[0]; BaseId = h[1]; MinimumHealth = Number(h[6]);
        Label = $"{Title} · {h[3]} · {h[2]} · {h[4]} · {h[5]}金";
        var lines = new List<string[]>();
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var row = line.Split('\t');
            if (row.Length is not (16 or 20)) throw new InvalidDataException(Title + " 回放步骤格式不正确");
            lines.Add(row);
        }
        _rows = lines.ToArray();
        Price = h[5];
        IngredientCount = _rows.Count(r => r[0] == "Ingredient");
        Slots = _rows.Where(r => r[0] == "Collect").SelectMany(r =>
        {
            var tier = int.Parse(r[10], CultureInfo.InvariantCulture);
            if (tier < 1 || tier > 3) throw new InvalidDataException("药效等级无效");
            return Enumerable.Repeat(r[1], tier);
        }).ToArray();
        if (Slots.Length > 5) throw new InvalidDataException("药效总等级超过五级");
        Effects = string.Join(" → ", _rows.Where(r => r[0] == "Collect").Select(r => r[15].Replace("收取 ", "")));
        Ingredients = string.Join("、", _rows.Where(r => r[0] is "Ingredient" or "Salt").Select(r => r[15].Split('　')[0]));
    }

    // Store the exit coordinates instead of Unity instance IDs, which change on reload.
    internal RecipeStep[] Resolve(Func<Point2, string> vortexId) => _rows.Select(r =>
    {
        var id = r[1];
        if (id.StartsWith("vortex:", StringComparison.Ordinal))
        {
            var xy = id.Substring(7).Split(',');
            id = "vortex:" + vortexId(new Point2(Number(xy[0]), Number(xy[1])));
        }
        var action = (RecipeAction)Enum.Parse(typeof(RecipeAction), r[0]);
        var name = r.Length == 16 && action == RecipeAction.Ingredient ? r[15].Split('　')[0] : r[15];
        return new RecipeStep(id, name, Number(r[2]), r.Length == 20 ? r[16] : r[15], r[3] == "" ? (Point2?)null : new Point2(Number(r[3]), Number(r[4])), action,
            Number(r[5]), Number(r[6]), bool.Parse(r[7]), bool.Parse(r[8]), bool.Parse(r[9]),
            int.Parse(r[10], CultureInfo.InvariantCulture), Number(r[11]), r[12] == "None" ? null : Number(r[12]),
            grindInterval: r.Length == 20 && r[18] != "" ? new GrindInterval(Number(r[18]), Number(r[19])) : null,
            positionTolerance: r.Length == 20 ? Number(r[17]) : .02f,
            adaptiveStir: bool.Parse(r[13]), queueOnly: bool.Parse(r[14]));
    }).ToArray();
}
