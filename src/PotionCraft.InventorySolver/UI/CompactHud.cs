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
    private readonly Toggle _completed;
    private readonly Button _next;
    private readonly Button _grind;
    private readonly Button _brew;
    private readonly TMP_Text _brewLabel;
    private readonly RectTransform _track;
    private readonly RectTransform _targetFill;
    private readonly RectTransform _liveFill;

    public CompactHud(UguiControls ui, RuntimeSkin skin, NativeAssets assets, Transform parent,
        Action showFull, Action fold, Action next, Action<bool> completed, Action grind, Action brew)
    {
        _assets = assets;
        _skin = skin;
        Root = UguiControls.Rect("CompactHUD", parent);
        ui.ParchmentFrame(Root, 9, true);
        var row = UguiControls.Horizontal(Root, 5);
        row.padding = new RectOffset(10, 10, 7, 7);

        var badge = UguiControls.Rect("StepBadge", Root);
        UguiControls.Size(badge, 40, 42);
        ui.PlateSurface(badge, new Color32(236, 217, 174, 240));
        _number = ui.Label(badge, "StepNumber", "—", 15, fontOverride: skin.NumberFont);
        _number.alignment = TextAlignmentOptions.Center;
        UguiControls.Stretch(_number.rectTransform, 2);
        UguiControls.FitText(_number, 11, 15, false);

        var iconRect = UguiControls.Rect("IngredientIcon", Root);
        UguiControls.Size(iconRect, 30, 30);
        _icon = iconRect.gameObject.AddComponent<Image>();
        _icon.preserveAspect = true; _icon.raycastTarget = false;

        var body = UguiControls.Rect("CurrentStep", Root);
        UguiControls.Size(body, 58, flexibleWidth: 1);
        UguiControls.Vertical(body, 0, 0);
        _forecast = ui.Label(body, "FixedForecast", "", 12.5f, 16, skin.TitleFont);
        UguiControls.FitText(_forecast, 11, 12.5f, false);
        _title = ui.Label(body, "Grind", "尚无配方", 14.5f, 18, skin.TitleFont);
        UguiControls.FitText(_title, 12, 14.5f, false);
        _instruction = ui.Label(body, "Instruction", "打开完整面板选择目标。", 13.5f, 18);
        UguiControls.FitText(_instruction, 11.5f, 13.5f);
        _instruction.maxVisibleLines = 1;

        ui.GrindBar(body, 6, out _targetFill, out _liveFill);
        _track = (RectTransform)_targetFill.parent;

        _completed = ui.Checkbox(Root, "CompleteStep", completed, 22);
        _grind = ui.Button(Root, "StepGrind", "磨到位", grind, 48, 32, 12.5f);
        _grind.gameObject.SetActive(false);
        _next = ui.Button(Root, "NextStep", "下一步", next, 54, 32, 14);
        _brew = ui.Button(Root, "AutoBrew", "自动炼药", brew, 70, 32, 14);
        _brewLabel = _brew.GetComponentInChildren<TMP_Text>();
        ui.Button(Root, "FullPanel", "完整", showFull, 48, 32, 14);
        ui.IconButton(Root, "Fold", skin.MinimizeIdle, skin.MinimizeHover, "—", fold, 26, 26);
    }

    public RectTransform Root { get; }

    public void Render(GameSnapshot snapshot, EffectTarget? target, RecipePlan? plan, StepProgress progress,
        bool manualPending, bool grindEnabled, string brewPhase, string notice)
    {
        var running = brewPhase.Length > 0;
        var active = progress.ActiveIndex;
        var step = plan != null && active >= 0 && active < plan.Steps.Count ? plan.Steps[active] : null;
        var brew = snapshot.Brew;
        _grind.gameObject.SetActive(!running && grindEnabled && step?.Action == RecipeAction.Ingredient);
        _brew.interactable = running || step != null;
        _brewLabel.text = running ? "停止" : "自动炼药";
        _brewLabel.color = running ? RuntimeSkin.Danger : RuntimeSkin.Ink;
        _forecast.gameObject.SetActive(plan != null || notice.Length != 0);
        if (plan != null)
        {
            _forecast.text = (plan.IsFallback ? "保底 " : running ? "自动 · " : "预计 ") + (target?.Name ?? plan.TargetId) + " " + PlanSummary.Grade(plan.PredictedTier) +
                $" · {plan.IngredientCount}件 · " + PlanForecast.Cost(plan).Replace("成本：", "").Replace("金币", "金");
            _forecast.color = plan.IsFallback ? RuntimeSkin.GoldAccent : RuntimeSkin.Success;
        }
        if (notice.Length != 0)
        {
            _forecast.text = notice;
            _forecast.color = RuntimeSkin.Ink;
        }
        _next.interactable = !running && step != null;
        _completed.interactable = !running && step != null;
        _completed.SetIsOnWithoutNotify(step != null && progress.IsCompleted(active));
        var iconId = step?.IngredientId ?? (target != null ? "effect:" + target.EffectId : "");
        _icon.sprite = ResolveIcon(iconId);
        _icon.color = _icon.sprite != null ? Color.white : RuntimeSkin.Muted;
        _targetFill.anchorMin = new Vector2(step?.GrindInterval?.Minimum ?? 0, 0);
        _targetFill.anchorMax = new Vector2(step?.GrindInterval?.Maximum ?? (step != null ? Mathf.Clamp01(step.GrindFraction) : 0), 1);
        var needle = step?.GrindInterval?.Width <= 0.00001f;
        _targetFill.offsetMin = new Vector2(needle ? -1.5f : 1, 1); _targetFill.offsetMax = new Vector2(needle ? 1.5f : -1, -1);
        var live = step != null && brew?.MortarIngredientId == step.IngredientId ? Mathf.Clamp01(brew.MortarGrind) : 0;
        _liveFill.anchorMin = new Vector2(Mathf.Clamp01(live - 0.003f), 0);
        _liveFill.anchorMax = new Vector2(Mathf.Clamp01(live + 0.003f), 1);
        if (step == null)
        {
            var done = plan != null && plan.Steps.Count > 0;
            _number.text = done ? progress.Count + "/" + progress.Count : "—";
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
        _title.text = UguiControls.FontSafe(_title, _title.text);
        _title.color = step.GrindInterval?.IsNarrow == true ? RuntimeSkin.Danger : RuntimeSkin.Ink;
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
