using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

internal sealed partial class InventoryPanel
{
    private RectTransform _forecast = null!, _resultIcons = null!;
    private readonly Image[] _stripEffects = new Image[5];
    private Image _stripBase = null!, _stripIngredient = null!;
    private TMP_Text _stripInfo = null!, _stripStep = null!, _stripIndex = null!, _stripCommand = null!;
    private bool _stripExecute;
    private Button _stripPrev = null!, _stripNext = null!, _stripAction = null!, _stripGrind = null!;

    private void DrawResultIcons()
    {
        ClearChildren(_resultIcons);
        var keys = _plan == null
            ? _selection.Items.Select(g => "effect:" + g.Target.EffectId)
            : _plan.Steps.Where(s => s.Action == RecipeAction.Collect).Select(s => s.IngredientId);
        var ids = keys.Distinct().Take(5).ToArray();
        _resultIcons.gameObject.SetActive(ids.Length > 0);
        UguiControls.Size(_resultIcons, 36, ids.Length * 28);
        foreach (var id in ids) AddIcon(_resultIcons, id);
    }

    private RectTransform BuildStrip()
    {
        var root = UguiControls.Rect("TopStrip", _canvas);
        SolverChrome.Draw(root, SolverChrome.Face.Panel);
        UguiControls.Horizontal(root, 6).padding = new RectOffset(14, 14, 0, 0);
        Caption(root, "炼药求解器", 84);
        Image Sprite(string key, int size)
        {
            var rect = UguiControls.Rect(key, root);
            UguiControls.Size(rect, size, size);
            var image = UguiControls.Surface(rect, Color.white);
            image.preserveAspect = true;
            return image;
        }
        _stripBase = Sprite("Base", 35);
        for (var i = 0; i < 5; i++) _stripEffects[i] = Sprite("Goal" + i, 28);
        _stripInfo = Caption(root, "", 99);
        _stripInfo.color = RuntimeSkin.GoldAccent;
        _stripPrev = _ui.Button(root, "Previous", "<", () =>
        {
            var index = _progress.ActiveIndex < 0 ? _progress.Count : _progress.ActiveIndex;
            if (index > 0) ManualStep(index - 1, false);
        }, 25, 28);
        _stripIndex = Caption(root, "", 64);
        _stripIndex.color = RuntimeSkin.Success;
        _stripNext = _ui.Button(root, "Next", ">", () => ManualStep(_progress.ActiveIndex, true), 25, 28);
        _stripIngredient = Sprite("Ingredient", 29);
        _stripStep = Caption(root, "", -1, 32);
        _stripGrind = _ui.Button(root, "Grind", "磨到位", RequestExactGrind, 62, 29, 13);
        _stripAction = _ui.Button(root, "Action", "一键求解", () =>
        {
            if (_stripExecute) ExecuteOrStop();
            else SolveOrCancel();
        }, 100, 34, 15, true);
        _stripCommand = _stripAction.GetComponentInChildren<TMP_Text>(true);
        _ui.Button(root, "Expand", "展开", () => SetMode(PanelMode.Full), 60, 32);
        return root;
    }

    private void RenderStrip(SolverActionState actions)
    {
        if (_mode.Mode != PanelMode.Bookmark) return;
        void Set(Image icon, string? key)
        {
            icon.sprite = key == null ? null : ResolveIcon(key);
            icon.gameObject.SetActive(icon.sprite != null);
        }
        Set(_stripBase, "base:" + _snapshot.BaseId);
        var i = 0;
        foreach (var id in _selection.Slots(Collected).Take(5))
            Set(_stripEffects[i++], "effect:" + id);
        while (i < _stripEffects.Length) Set(_stripEffects[i++], null);
        var index = _progress.ActiveIndex;
        var step = _plan != null && index >= 0 && index < _plan.Steps.Count ? _plan.Steps[index] : null;
        var calculating = _solverStatus == SolverStatus.Calculating;
        var manual = !_autoBrewing && !calculating;
        _stripPrev.gameObject.SetActive(_plan != null);
        _stripNext.gameObject.SetActive(_plan != null);
        _stripPrev.interactable = manual && HasCheckedSteps && index != 0;
        _stripNext.interactable = manual && step != null;
        _stripGrind.gameObject.SetActive(manual && _layout.EnableExactGrindAssist && step?.Action == RecipeAction.Ingredient);
        _stripIndex.text = _plan == null ? "" : $"{(index < 0 ? _progress.Count : index + 1)} / {_progress.Count}";
        _stripInfo.text = _plan == null ? "" : (_plan.MaterialCost?.Complete == true ? RecipePricing.Number(_plan.MaterialCost.Total, UseV3) + (UseV3 ? " 分   " : " 金   ") : "") + _plan.IngredientCount + " 份";
        Set(_stripIngredient, step?.IngredientId);
        var amount = step?.Action == RecipeAction.Ingredient ? $"{step.GrindFraction * 100:0.###}%" :
            step?.Action == RecipeAction.Salt ? step.Amount + " 粒" : "";
        var notice = Time.unscaledTime < _noticeUntil ? (_bookmarkNotice.Length == 0 ? _notice : _bookmarkNotice) : "";
        _stripStep.text = notice.Length > 0 ? notice : calculating ? "正在搜索" :
            step == null ? _plan == null ? _solverDetail : "已完成" : step.Name + "  " + amount;
        _stripAction.gameObject.SetActive(_autoBrewing || actions.CanSolve || actions.CanExecute);
        _stripExecute = actions.StripExecutes;
        _stripCommand.text = actions.StripTitle;
    }
}
