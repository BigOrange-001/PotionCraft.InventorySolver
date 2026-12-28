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
    private enum RecipeTab { Timeline, Materials, Routes, Replay }
    private readonly Button _timelineTab, _materialsTab, _routesTab;
    private readonly RectTransform _materials, _timeProgress;
    private readonly BudgetSlider _timeSlider, _memorySlider;
    private readonly Toggle _segmented;
    public SearchBudget Budget => _layout.Budget;

    private Toggle Option(Transform parent, string title, bool value, Action<bool> changed) =>
        Option(parent, title, value, changed, out _);

    private Toggle Option(Transform parent, string title, bool value, Action<bool> changed, out TextMeshProUGUI label)
    {
        var toggle = _ui.Checkbox(parent, title, changed, 18);
        toggle.SetIsOnWithoutNotify(value);
        label = _ui.Label(parent, "Option", title, 14, 22);
        UguiControls.Size(label.rectTransform, 22, flexibleWidth: 1);
        UguiControls.FitText(label, 12, 14, false);
        UguiControls.ClickLabel(label, toggle);
        return toggle;
    }

    private BudgetSlider BudgetControl(RectTransform parent, string title, int minimum, int maximum, int step,
        int value, Func<int, string> format, Action<int> save)
    {
        var row = UguiControls.Row(parent, title, 26, 4);
        var caption = _ui.Label(row, "Caption", title, 14, 24);
        UguiControls.Size(caption.rectTransform, 24, 62);
        var field = UguiControls.Rect("Slider", row);
        UguiControls.Size(field, 24, flexibleWidth: 1);
        UguiControls.Surface(field, Color.clear, true);
        var slider = field.gameObject.AddComponent<BudgetSlider>();
        slider.navigation = new Navigation { mode = Navigation.Mode.None };
        slider.minValue = minimum; slider.maxValue = maximum; slider.wholeNumbers = true;
        var track = UguiControls.Rect("Track", field);
        UguiControls.Stretch(track); track.offsetMin = new Vector2(6, 9); track.offsetMax = new Vector2(-6, -9);
        UguiControls.Surface(track, new Color32(201, 177, 134, 255));
        var fill = UguiControls.Rect("Fill", track); UguiControls.Stretch(fill);
        UguiControls.Surface(fill, RuntimeSkin.Success);
        var rail = UguiControls.Rect("Rail", field); UguiControls.Stretch(rail);
        rail.offsetMin = new Vector2(6, 3); rail.offsetMax = new Vector2(-6, -3);
        var thumb = UguiControls.Rect("Thumb", rail); thumb.sizeDelta = new Vector2(12, 0);
        slider.targetGraphic = SolverChrome.Draw(thumb, SolverChrome.Face.Primary);
        slider.fillRect = fill; slider.handleRect = thumb;
        slider.SetValueWithoutNotify((float)value / step);
        int Read() => Mathf.RoundToInt(slider.value) * step;
        var current = _ui.Label(row, "Value", format(Read()), 14, 24, _skin.NumberFont);
        current.color = RuntimeSkin.Success; current.alignment = TextAlignmentOptions.Center;
        UguiControls.Size(current.rectTransform, 24, 84);
        UguiControls.FitText(current, 12, 14, false);
        var dirty = false;
        slider.onValueChanged.AddListener(_ => { dirty = true; current.text = format(Read()); });
        slider.Commit = () => { if (dirty) { dirty = false; save(Read()); } };
        void Adjust(int delta)
        {
            if (!slider.IsInteractable()) return;
            slider.value += delta;
            slider.Commit?.Invoke();
        }
        slider.Down = _ui.Button(row, "Down", "-", () => Adjust(-1), 22, 22);
        slider.Up = _ui.Button(row, "Up", "+", () => Adjust(1), 22, 22);
        return slider;
    }

    public void SetSearchProgress(double fraction) =>
        _timeProgress.anchorMax = new Vector2(Mathf.Clamp01((float)fraction), 1);

    private void ExecuteOrStop() => AutoBrewRequested?.Invoke();

    private void SolveOrCancel()
    {
        if (_autoBrewing) return;
        if (_solverStatus == SolverStatus.Calculating) { CancelRequested?.Invoke(); return; }
        if (!_snapshot.IsReady) return;
        _noticeUntil = 0;
        SolveRequested?.Invoke();
    }

    private void ToggleSettings()
    {
        _settings.gameObject.SetActive(!_settings.gameObject.activeSelf);
    }

    private void OpenTab(RecipeTab tab)
    {
        if (tab == RecipeTab.Routes && !_routesTab.interactable) tab = RecipeTab.Timeline;
        _steps.parent.parent.gameObject.SetActive(tab == RecipeTab.Timeline);
        _materials.parent.parent.gameObject.SetActive(tab == RecipeTab.Materials);
        _choiceBar.parent.parent.gameObject.SetActive(tab == RecipeTab.Routes);
        _forecast.gameObject.SetActive(tab != RecipeTab.Replay);
        _replayTools.gameObject.SetActive(tab == RecipeTab.Replay);
        if (tab == RecipeTab.Replay) RefreshReplayIcons();
        _replayList.parent.parent.gameObject.SetActive(tab == RecipeTab.Replay);
        UguiControls.Select(_replayTab, tab == RecipeTab.Replay);
        UguiControls.Select(_timelineTab, tab == RecipeTab.Timeline);
        UguiControls.Select(_materialsTab, tab == RecipeTab.Materials);
        UguiControls.Select(_routesTab, tab == RecipeTab.Routes);
        if (tab == RecipeTab.Timeline) _visibleStep = -2;
        RefreshActions();
    }

    private void RenderMaterials()
    {
        ClearChildren(_materials);
        _materials.GetComponentInParent<ScrollRect>(true)?.StopMovement();
        _materials.anchoredPosition = Vector2.zero;
        if (_plan == null) return;
        var groups = _plan.Steps.Select((step, i) => (step, i))
            .Where(x => x.step.Action == RecipeAction.Ingredient || x.step.Action == RecipeAction.Salt)
            .GroupBy(x => x.step.IngredientId).ToList();
        if (groups.Count == 0) _ui.Label(_materials, "Empty", "本段无需新增材料。", 15);
        foreach (var group in groups)
        {
            var item = group.First().step;
            var row = UguiControls.Row(_materials, "Material", 40, 8);
            row.GetComponent<HorizontalLayoutGroup>().padding = new RectOffset(10, 10, 0, 0);
            UguiControls.Surface(row, RuntimeSkin.CardIdle);
            AddIcon(row, item.IngredientId);
            var name = _ui.Label(row, "Name", item.Name, 15, 32, _skin.TitleFont);
            UguiControls.Size(name.rectTransform, 32, flexibleWidth: 1); UguiControls.FitText(name, 12, 15);
            var numbers = _ui.Label(row, "Count", "", 14, 32);
            UguiControls.Size(numbers.rectTransform, 32, 262); UguiControls.FitText(numbers, 12, 14, false);
            numbers.alignment = TextAlignmentOptions.MidlineRight;
            var salt = item.Action == RecipeAction.Salt;
            var unit = salt ? " 粒" : " 份";
            var total = group.Sum(x => salt ? x.step.Amount : 1);
            _stepUpdates.Add(_ =>
            {
                var stock = _snapshot.Inventory.FirstOrDefault(entry => entry.Id == item.IngredientId);
                if (stock != null) name.text = stock.Name;
                var pending = group.Where(x => !_progress.IsCompleted(x.i)).Sum(x => salt ? x.step.Amount : 1);
                numbers.text = $"计划 {total}{unit}    待用 {pending}    库存 {stock?.Count ?? 0}";
                numbers.color = pending > (stock?.Count ?? 0) ? RuntimeSkin.Danger : RuntimeSkin.Success;
            });
        }
    }
}
