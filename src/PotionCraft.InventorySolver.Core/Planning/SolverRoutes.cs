using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

// This is not the playback catalogue. Only built-in solver outputs and a worker's
// own completed searches enter the library. No player files or game objects.
internal sealed partial class SolverRoutes
{
    private static readonly Dictionary<string, Lazy<Entry[]>> Maps =
        new[] { "Water", "Oil", "Wine" }.ToDictionary(m => m, m => new Lazy<Entry[]>(() => Load(m)));
    private readonly ConditionalWeakTable<WorldSnapshot, List<Entry>> _recent = new();

    internal static Entry[] BuiltIn(string map) =>
        Maps.TryGetValue(map, out var rows) ? rows.Value : Array.Empty<Entry>();

    internal static RecipeStep[]? Replay(SearchRequest request, RecipeStep[] steps)
    {
        var tier = request.Compound?.Goals[0].Tier ?? request.MaxTargetTier;
        var plan = new RecipePlan(request.Snapshot.Sequence, request.Target.Id, steps, "", tier);
        var trace = new List<RecipeStep>(steps.Length);
        var replay = RecipeReplay.Run(request, plan, trace:trace, correctFinalPour:false);
        if (!replay.Success || replay.Tier != tier || trace.Count != steps.Length) return null;
        // A measured stroke or pour can differ from the command by a few
        // ulps. Feeding that back into a long queued path can miss a vortex.
        // Rebind observations, while retaining the actual control inputs.
        for (int i = 0; i < steps.Length; ++i)
        {
            var s = steps[i];
            var live = trace[i];
            var marker = s.AdaptiveStir || s.Action == RecipeAction.VortexArc ? s.ExpectedPosition : live.ExpectedPosition;
            trace[i] = new RecipeStep(s.IngredientId, s.Name, s.GrindFraction, s.Instruction, marker, s.Action,
                live.ExpectedAngle, s.TravelDistance, s.StirToEnd, s.MinimumGrind, s.IsTeleportation, s.Amount,
                s.TargetHeat, live.ExpectedRemainingPathLength, positionTolerance:s.PositionTolerance,
                adaptiveStir:s.AdaptiveStir, queueOnly:s.QueueOnly);
        }
        return trace.ToArray();
    }

    private static Entry[] Load(string map, string resource = "SolverRoutes")
    {
        using var stream = typeof(SolverRoutes).Assembly.GetManifestResourceStream(resource + "." + map + ".tsv");
        if (stream == null) return Array.Empty<Entry>();
        using var reader = new StreamReader(stream);
        var items = new List<Entry>();
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            if (fields.Length == 4)
                items.Add(new Entry(fields[0], fields[1] == "full", fields[2].Split(','), fields[3]));
        }
        return items.ToArray();
    }

    // A SearchSession serializes jobs on its worker. Keep live vortex IDs only
    // for that exact world snapshot, and bound the number of stored plans.
    internal void Remember(SearchRequest request, RecipePlan plan)
    {
        if (plan.Steps.Count > 512 || !SearchRequest.IsFreshPot(request)) return;
        var list = _recent.GetOrCreateValue(request.World);
        var key = CompoundPlanner.EffectTour.Routes.Key(plan.Steps);
        var steps = plan.Steps.ToArray();
        var goals = steps.Where(s => s.Action == RecipeAction.Collect)
            .Select(s => s.IngredientId.Substring(7) + ":" + s.Amount).ToArray();
        list.RemoveAll(r => r.Id == key && r.Effects.SequenceEqual(goals) && r.Safe == request.SafeOnly);
        list.Insert(0, new Entry(key, request.SafeOnly, goals, null, steps));
        if (list.Count > 32) list.RemoveAt(list.Count - 1);
    }

    internal IEnumerable<Entry> Entries(SearchRequest request)
    {
        var map = request.Snapshot.BaseId;
        IEnumerable<Entry> rows = BuiltIn(map);
        if (request.Compound?.Goals.Any(g => g.Tier == 3) == true)
            rows = rows.Concat(StrongEntries(map));
        return _recent.TryGetValue(request.World, out var cached) ? cached.Concat(rows) : rows;
    }

    internal sealed class Entry
    {
        internal readonly string Id;
        internal readonly bool Safe;
        internal readonly string[] Effects;
        private readonly string? _encoded;
        private readonly RecipeStep[]? _learned;

        internal Entry(string id, bool safe, string[] effects, string? encoded, RecipeStep[]? learned = null)
        {
            Id = id;
            Safe = safe; // A scheduling hint only. Review again even for a full-check entry.
            Effects = effects;
            _encoded = encoded;
            _learned = learned;
        }

        // Discard other pickups and stop at the last requested one before
        // binding items or vortexes. A discarded suffix may need unavailable
        // materials. Replay still checks every action retained in the prefix.
        internal RecipeStep[]? Resolve(SearchRequest request, HashSet<string>? pickups = null)
        {
            int left = pickups?.Count ?? -1;
            bool Keep(string id, int amount) => pickups == null || pickups.Contains(id + ":" + amount);
            if (_learned != null)
            {
                if (pickups == null) return _learned;
                var prefix = new List<RecipeStep>();
                foreach (var s in _learned)
                {
                    if (s.Action == RecipeAction.Collect && !Keep(s.IngredientId, s.Amount)) continue;
                    prefix.Add(s);
                    if (s.Action == RecipeAction.Collect && --left == 0) return prefix.ToArray();
                }
                return null;
            }
            var rows = _encoded!.Split(';');
            var steps = new List<RecipeStep>(rows.Length);
            var inventory = request.Snapshot.Inventory.ToDictionary(i => i.Id);
            var gates = new Dictionary<string, string>();
            float F(string field) => float.Parse(field, CultureInfo.InvariantCulture);
            for (int i = 0; i < rows.Length; ++i)
            {
                var f = rows[i].Split(',');
                var action = (RecipeAction)Enum.Parse(typeof(RecipeAction), f[0]);
                var id = f[1];
                var grind = F(f[2]);
                var flags = f[7];
                var amount = int.Parse(f[8], CultureInfo.InvariantCulture);
                var travel = F(f[6]);
                string name, hint;
                switch (action)
                {
                    case RecipeAction.Ingredient:
                    case RecipeAction.Salt:
                        if (!inventory.TryGetValue(id, out var item) || !item.PriceKnown) return null;
                        name = item.Name;
                        hint = action == RecipeAction.Salt ? $"加入 {amount} 粒" :
                            $"研磨 {grind:P4}，" + (flags.Contains("Q") ? "暂不搅拌" : flags.Contains("E") ? "冷锅搅到底" : $"搅拌 {travel:0.####}");
                        break;
                    case RecipeAction.Collect:
                        if (!Keep(id, amount)) continue;
                        var target = request.Compound == null ? request.Target : request.Compound.Find(id)?.Target;
                        name = "收取 " + (target?.Name ?? id.Substring(7)) + " " + PlanSummary.Grade(amount);
                        hint = "确认等级后拉风箱，待冷却再继续";
                        break;
                    case RecipeAction.Teleport:
                        name = "晶体传送";
                        hint = "搅拌至传送完成";
                        break;
                    case RecipeAction.Stir:
                        name = "搅拌";
                        hint = flags.Contains("E") ? "冷锅搅到底" : $"搅拌 {travel:0.####}";
                        break;
                    case RecipeAction.Pour:
                        name = "倒基底液";
                        hint = $"回拉 {travel:0.####}";
                        break;
                    case RecipeAction.Vortex:
                    case RecipeAction.VortexArc:
                        if (!request.AllowVortex) return null;
                        if (!gates.TryGetValue(id, out var local))
                        {
                            // Unity's instance IDs change across map loads.
                            var pair = id.Split('/');
                            var exit = new Point2(F(pair[0]), F(pair[1]));
                            var matches = request.World.Map.Vortexes.Where(v => v.ExitCenter.DistanceTo(exit) < .05f).Take(2).ToArray();
                            if (matches.Length != 1) return null;
                            gates[id] = local = "vortex:" + matches[0].Id;
                        }
                        id = local;
                        name = action == RecipeAction.VortexArc ? "沿漩涡移动" : "漩涡传送";
                        hint = action == RecipeAction.VortexArc ? $"沿弧行进 {travel:0.####}" : $"加热至 {F(f[9]):0.####}";
                        break;
                    default: return null;
                }
                steps.Add(new RecipeStep(id, name, grind, hint, new Point2(F(f[3]), F(f[4])), action,
                    F(f[5]), travel, flags.Contains("E"), flags.Contains("M"), flags.Contains("T"), amount,
                    F(f[9]), f[10].Length == 0 ? null : F(f[10]), adaptiveStir:flags.Contains("A"), queueOnly:flags.Contains("Q")));
                if (action == RecipeAction.Collect && pickups != null && --left == 0) break;
            }
            return left > 0 ? null : steps.ToArray();
        }
    }
}
