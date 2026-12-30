using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Replay;
using PotionCraftInventorySolver.Snapshotting;

namespace PotionCraftInventorySolver.Planning;

internal sealed partial class SolverController
{
    private void LoadReplay(ReplayPreset preset)
    {
        var panel = _panel;
        if (panel == null) return;
        try
        {
            if (AutoBrewActive || _session.IsRunning || _searching)
                throw new InvalidOperationException("请先停止自动执行或搜索");
            var snap = _reader.Capture();
            var brew = snap.Brew;
            if (preset.StartKey.Length > 0 && ReplayStore.StartKey(snap) != preset.StartKey)
                throw new InvalidOperationException("接续配方需要还原保存时的锅内状态");
            if (!snap.IsReady || snap.BaseId != preset.BaseId || brew == null || (preset.StartKey.Length == 0 && (brew.UsedComponents.Any(i => i.IsIngredient)
                || brew.CollectedEffects.Count != 0 || !string.IsNullOrEmpty(brew.MortarIngredientId)
                || brew.Position.Length > .01f || brew.Motion?.RemainingPathLength > .001f)))
                throw new InvalidOperationException("请准备对应基底的空锅，并清空研钵");
            var world = _map.World ?? throw new InvalidOperationException("地图正在载入，请稍后再试");
            var steps = preset.Resolve(exit => world.Map.Vortexes.SingleOrDefault(v => (v.ExitCenter - exit).Length < .05f)?.Id
                ?? throw new InvalidOperationException("当前地图找不到回放所需的漩涡"));
            var goals = steps.Where(s => s.Action == RecipeAction.Collect).Select(s =>
                new EffectGoal(snap.Targets.FirstOrDefault(t => "effect:" + t.EffectId == s.IngredientId)
                    ?? throw new InvalidOperationException("当前地图缺少 " + s.Name), s.Amount)).ToArray();
            var missing = steps.Where(s => s.Action is RecipeAction.Ingredient or RecipeAction.Salt)
                .GroupBy(s => s.IngredientId)
                .Where(g => snap.Inventory.Where(i => i.Id == g.Key).Sum(i => i.Count) < g.Sum(s => s.Amount))
                .Select(g => g.First().Name).ToArray();
            if (missing.Length > 0) throw new InvalidOperationException("缺少 " + string.Join("、", missing));
            panel.SetSnapshot(snap);
            var available = panel.FilterForSearch(snap).Inventory;
            var blocked = steps.Where(s => s.Action is RecipeAction.Ingredient or RecipeAction.Salt)
                .Where(s => !available.Any(i => i.Id == s.IngredientId)).Select(s => s.Name).Distinct().ToArray();
            if (blocked.Length > 0)
                throw new InvalidOperationException("材料限制已禁用 " + string.Join("、", blocked));
            if (goals.Length == 0) throw new InvalidOperationException("配方没有收效步骤");
            // Validate against the current filters before replacing the visible goals or plan.
            if (!TryPanelRequest(snap, goals[0].Target, panel, out var request, out var reason, false, goals) || request == null)
                throw new InvalidOperationException(reason);
            var tier = goals[0].Tier;
            if (!request.AcceptsSkirts(steps))
                throw new InvalidOperationException($"该配方不符合整锅使用 {request.ExactSkirts} 份幻影裙的要求");
            RecipePlan MakePlan() => new RecipePlan(snap.Sequence, request.Target.Id, steps, preset.Title, tier, preset.MinimumHealth,
                saltGrains: steps.Where(s => s.Action == RecipeAction.Salt).Sum(s => s.Amount),
                usesVortex: steps.Any(s => s.Action is RecipeAction.Vortex or RecipeAction.VortexArc or RecipeAction.VortexPulse),
                goalTier: tier, materialCost: new MaterialCostLedger(request.PricingSnapshot).Estimate(steps),
                rankBySalt: request.ExactSkirts > 0);
            var plan = MakePlan();
            var trace = steps.Any(s => s.Action == RecipeAction.VortexArc)
                ? new System.Collections.Generic.List<RecipeStep>(steps.Length) : null;
            var replay = RecipeReplay.Run(request, plan, trace: trace, correctFinalPour: false);
            if (!replay.Success || replay.Tier != tier || !(replay.MinimumHealth > 0))
                throw new InvalidOperationException("当前地图回放复核失败 " + replay.Failure);
            if (request.SafeOnly && replay.MinimumHealth < .008f)
                throw new InvalidOperationException("回放最低生命不足 0.8%，不符合「仅安全路线」。");
            if (trace != null)
            {
                // Presets store the original controller inputs. Recover the
                // nominal stop from the current map, preserving grind ranges.
                var bound = RecipeReplay.BindCommands(steps, trace);
                for (var i = 0; i < steps.Length; ++i)
                    if (steps[i].Action == RecipeAction.VortexArc) steps[i] = bound[i];
                plan = MakePlan();
            }
            var candidate = new SearchCandidate(plan, replay.Position, replay.Angle, 1f);
            var choices = PlanAlternative.Select(new[] { candidate }, request.SafeOnly);
            if (choices.Count == 0) throw new InvalidOperationException("当前设置未通过回放复核");
            panel.SelectReplayGoals(goals);
            _choices = choices;
            _published = request;
            _preview = null;
            _publishedTechDetail = panel.UseV3 ? preset.Title : preset.Label;
            _bonusNotice = "回放 · " + preset.Title + " · ";
            try { ShowChoice(panel, request, 0); }
            finally { _bonusNotice = ""; }
            _log($"[Replay] loaded {preset.Title} steps={steps.Length} minimum={replay.MinimumHealth}");
        }
        catch (Exception e)
        {
            panel.ShowNotice(e.Message);
            _log("[Replay] " + e);
        }
    }
}
