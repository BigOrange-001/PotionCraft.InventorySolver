using System;
using System.Globalization;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.GameAccess;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

internal sealed class CompactHud
{
    private readonly NativeAssets _assets;
    private readonly RuntimeSkin _skin;
    private readonly TMP_Text _number;
    private readonly TMP_Text _title;
    private readonly TMP_Text _instruction;
    private readonly TMP_Text _forecast;
    private readonly Image _icon;
    private readonly SolverActions _actions;
    private readonly Button _next;
    private readonly Button _grind;
    private readonly RectTransform _track;
    private readonly RectTransform _targetFill;
    private readonly RectTransform _liveFill;

    public CompactHud(UguiControls ui, RuntimeSkin skin, NativeAssets assets, Transform parent,
        Action showFull, Action fold, Action next, Action grind, Action brew, Action solve)
    {
        _assets = assets;
        _skin = skin;
        Root = UguiControls.Rect("CompactHUD", parent);
        SolverChrome.Draw(Root, SolverChrome.Face.Panel);
        UguiControls.Vertical(Root, 12, 6);
        var head = UguiControls.Row(Root, "Summary", 38);
        var crest = UguiControls.Rect("Flask", head); UguiControls.Size(crest, 22, 22);
        SolverChrome.Draw(crest, SolverChrome.Face.Flask, false);
        _forecast = ui.Label(head, "Forecast", "", 15, 30, skin.TitleFont);
        UguiControls.Size(_forecast.rectTransform, 30, flexibleWidth: 1);
        UguiControls.FitText(_forecast, 12, 15);
        _forecast.maxVisibleLines = 2;
        _actions = new SolverActions(ui, head, solve, brew);
        UguiControls.Rule(head);

        var row = UguiControls.Row(Root, "Execution", 52);
        _number = ui.Label(row, "StepNumber", "", 16, 34, skin.NumberFont);
        _number.alignment = TextAlignmentOptions.Center;
        UguiControls.Size(_number.rectTransform, 34, 46); UguiControls.FitText(_number, 12, 16, false);
        var icon = UguiControls.Rect("IngredientIcon", row); UguiControls.Size(icon, 32, 32);
        _icon = icon.gameObject.AddComponent<Image>();
        _icon.preserveAspect = true; _icon.raycastTarget = false;
        var body = UguiControls.Rect("CurrentStep", row);
        UguiControls.Size(body, 52, flexibleWidth: 1);
        UguiControls.Vertical(body, 0, 1);
        _title = ui.Label(body, "Grind", "", 16, 23, skin.TitleFont);
        UguiControls.FitText(_title, 12, 16, false);
        _instruction = ui.Label(body, "Instruction", "", 14, 21);
        UguiControls.FitText(_instruction, 11.5f, 14, false);
        ui.GrindBar(body, 6, out _targetFill, out _liveFill);
        _track = (RectTransform)_targetFill.parent;
        _grind = ui.Button(row, "StepGrind", "磨到位", grind, 58, 34, 14);
        _next = ui.Button(row, "NextStep", "下一步", next, 62, 34, 14);
        ui.Button(row, "FullPanel", "完整", showFull, 58, 34, 14);
        ui.Button(row, "Fold", "收起", fold, 58, 34, 14);
    }

    public RectTransform Root { get; }

    public void Render(GameSnapshot snapshot, EffectTarget? target, RecipePlan? plan, StepProgress progress,
        bool manualPending, bool grindEnabled, string brewPhase, SolverActionState actions, bool calculating, string notice, int lockHz)
    {
        var running = brewPhase.Length > 0;
        var active = progress.ActiveIndex;
        var step = plan != null && active >= 0 && active < plan.Steps.Count ? plan.Steps[active] : null;
        var brew = snapshot.Brew;
        _grind.gameObject.SetActive(!running && !calculating && grindEnabled && step?.Action == RecipeAction.Ingredient);
        _actions.Render(actions);
        _forecast.text = calculating && !actions.CanExecute ? "正在搜索  ·  " + (target?.Name ?? "当前目标") : plan == null ? "炼药求解器" :
            (plan.IsFallback ? "保底 " : running ? "自动 · " : "预计 ") + (target?.Name ?? plan.TargetId) + " " +
            PlanSummary.Grade(plan.PredictedTier) + $"   ·   用料 {plan.IngredientCount} 份   ·   操作 {plan.Steps.Count} 步   ·   " +
            PlanForecast.Cost(plan).Replace("成本：", "").Replace("金币", "金");
        _forecast.color = plan?.IsFallback == true ? RuntimeSkin.GoldAccent : RuntimeSkin.Success;
        if (notice.Length != 0) { _forecast.text = notice; _forecast.color = RuntimeSkin.Ink; }
        _next.interactable = !running && !calculating && step != null;
        var iconId = step?.IngredientId ?? (target != null ? "effect:" + target.EffectId : "");
        _icon.sprite = ResolveIcon(iconId);
        _icon.enabled = _icon.sprite != null;
        _targetFill.anchorMin = new Vector2(step?.GrindInterval?.Minimum ?? 0, 0);
        _targetFill.anchorMax = new Vector2(step?.GrindInterval?.Maximum ?? (step != null ? Mathf.Clamp01(step.GrindFraction) : 0), 1);
        var needle = step?.GrindInterval?.Width <= 0.00001f;
        _targetFill.offsetMin = new Vector2(needle ? -1.5f : 1, 1); _targetFill.offsetMax = new Vector2(needle ? 1.5f : -1, -1);
        var live = step != null && brew?.MortarIngredientId == step.IngredientId ? Mathf.Clamp01(brew.MortarGrind) : 0;
        _liveFill.gameObject.SetActive(step != null && brew?.MortarIngredientId == step.IngredientId);
        _liveFill.anchorMin = new Vector2(Mathf.Clamp01(live - 0.003f), 0);
        _liveFill.anchorMax = new Vector2(Mathf.Clamp01(live + 0.003f), 1);
        if (step == null)
        {
            var done = plan != null && plan.Steps.Count > 0;
            _number.text = done ? progress.Count + "/" + progress.Count : "—";
            _title.color = RuntimeSkin.Ink;
            _title.text = done ? "全部步骤已勾选" : "目标：" + (target?.Name ?? "未选择");
            _instruction.text = done ? "可打开完整面板复核步骤与药效。" : "尚无配方，打开完整面板查看目标。";
            _track.gameObject.SetActive(false);
            return;
        }
        _number.text = (active + 1) + "/" + progress.Count;
        var actual = brew?.MortarIngredientId == step.IngredientId ? brew.MortarGrind.ToString("P1", CultureInfo.InvariantCulture) : "—";
        _title.text = step.Action == RecipeAction.Ingredient
            ? step.Name + " " + (step.GrindInterval?.DescribeShort() ?? ((step.MinimumGrind ? "至少研磨 " : "研磨 ") + step.GrindFraction.ToString("P1", CultureInfo.InvariantCulture))) + " · 研钵 " + actual
            : step.Name;
        if (lockHz > 0) _title.text = $"危险 · 锁 {lockHz} 帧   " + _title.text;
        _title.text = UguiControls.FontSafe(_title, _title.text);
        _title.color = lockHz > 0 || step.GrindInterval?.IsNarrow == true ? RuntimeSkin.Danger : RuntimeSkin.Ink;
        _track.gameObject.SetActive(step.Action == RecipeAction.Ingredient);

        string error;
        if (brew == null) error = "等待药瓶数据";
        else if (step.Action == RecipeAction.Salt)
            error = "角差 " + Mathf.Abs(TierRules.DeltaAngle(brew.Angle, step.ExpectedAngle)).ToString("F1", CultureInfo.InvariantCulture) + "°";
        else if (step.Action == RecipeAction.Vortex)
            error = "当前热度 " + brew.Heat.ToString("P0", CultureInfo.InvariantCulture) + " / 目标 " + step.TargetHeat.ToString("P0", CultureInfo.InvariantCulture);
        else if (step.ExpectedPosition.HasValue)
            error = "距 " + brew.Position.DistanceTo(step.ExpectedPosition.Value).ToString("F2", CultureInfo.InvariantCulture) +
                " / " + Mathf.Abs(TierRules.DeltaAngle(brew.Angle, step.ExpectedAngle)).ToString("F0", CultureInfo.InvariantCulture) + "°";
        else error = "按步骤操作";

        var actionText = step.Action switch
        {
            RecipeAction.Ingredient when step.QueueOnly => "先加入，暂不搅拌",
            RecipeAction.Ingredient when step.IsTeleportation => "等待晶体传送",
            RecipeAction.Ingredient when step.StirToEnd => "冷锅搅到底",
            RecipeAction.Ingredient or RecipeAction.Stir => "慢搅至停点",
            RecipeAction.Teleport => "轻搅触发传送",
            RecipeAction.Pour => "慢倒至停点",
            RecipeAction.Salt => "加盐调角",
            RecipeAction.Vortex => "加热进漩涡，等冷却",
            RecipeAction.VortexArc => "沿漩涡转至标记处",
            RecipeAction.VortexPulse => "短暂加热，等冷却",
            _ => "确认等级后拉风箱"
        };
        _instruction.text = running ? brewPhase + " · " + error + " · F10 停止" :
            (manualPending ? "手动待办 · " : "") + actionText + " · " + error;
    }

    private Sprite? ResolveIcon(string id)
    {
        var icon = _assets.Icon(id);
        if (icon != null) return icon;
        if (id == "SaltSun") return _skin.SunSaltIcon;
        if (id == "SaltMoon") return _skin.MoonSaltIcon;
        if (id == "base:Water") return _skin.BaseWaterDecor;
        if (id == "base:Oil") return _skin.BaseOilDecor;
        if (id == "base:Wine") return _skin.BaseWineDecor;
        return null;
    }
}
