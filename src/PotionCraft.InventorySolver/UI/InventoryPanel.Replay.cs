using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Replay;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

internal sealed partial class InventoryPanel
{
    private readonly Button _replayTab;
    private RectTransform _replayList = null!;
    private TMP_Dropdown _replayDropdown = null!;
    private Button _loadReplay = null!;
    internal Action<ReplayPreset>? ReplayRequested;

    private void BuildReplayList(RectTransform parent, Action<string> log)
    {
        _catalog = ReplayStore.Load(RecipeFolder, log);
        var catalog = _catalog;
        _replayList = _ui.Scroll(parent, "ReplayList");
        var picker = UguiControls.Row(_replayList, "Preset", 36);
        TMP_Text effects = null!, materials = null!;
        void Preview(int index)
        {
            if (index < 0 || index >= catalog.Count) return;
            var preset = catalog[index];
            _renameRecipe.interactable = preset.FilePath != null;
            effects.text = preset.Effects;
            materials.text = $"共 {preset.Count} 步　·　按投料顺序\n{preset.Ingredients}";
        }
        _replayDropdown = _ui.Dropdown(picker, Preview);
        _replayDropdown.name = "ReplayDropdown";
        UguiControls.Size((RectTransform)_replayDropdown.transform, 34, flexibleWidth: 1);
        foreach (var text in new[] { _replayDropdown.captionText, _replayDropdown.itemText })
        {
            text.rectTransform.offsetMin = new Vector2(8, 0);
            UguiControls.FitText(text, 11, 15, false);
        }
        effects = _ui.Label(_replayList, "Effects", "", 16, 36, _skin.TitleFont);
        materials = _ui.Label(_replayList, "Requirements", "", 14, 84);
        _ui.Label(_replayList, "Hint", "接续配方需还原起始状态，其他配方请用对应基底的空锅。载入后可查看时间线，点击「自动执行」才会消耗材料。", 14, 52).color = RuntimeSkin.Muted;
        var buttons = UguiControls.Row(_replayList, "ReplayActions", 36);
        _renameRecipe = _ui.Button(buttons, "Rename", "重命名", () => BeginRename(catalog[_replayDropdown.value]), 104, 36);
        _loadReplay = _ui.Button(buttons, "Load", "载入回放", () =>
            ReplayRequested?.Invoke(catalog[_replayDropdown.value]), height: 36, primary: true);
        _previewRecipe = Preview;
        _replayDropdown.ClearOptions();
        _replayDropdown.AddOptions(catalog.Select(p => p.Label).ToList());
        if (catalog.Count > 0) Preview(0);
        else effects.text = "暂无回放";
    }

    internal void SelectReplayGoals(EffectGoal[] goals)
    {
        _followCustomer = false;
        _respectOrder.isOn = false;
        _allowVortex.SetIsOnWithoutNotify(true);
        _selectedBonuses.Clear();
        _goals.Clear();
        if (goals.Length > 1) _goals.AddRange(goals);
        _selectedId = goals[0].Target.Id;
        _dropdown.SetValueWithoutNotify(_targets.ToList().FindIndex(t => t.Id == _selectedId));
        _dropdown.RefreshShownValue();
        _maxTargetTier = goals[0].Tier;
        var label = _tierCapButton.GetComponentInChildren<TMP_Text>(true);
        if (label != null) label.text = TargetTierPolicy.Label(_maxTargetTier);
        DrawGoals();
        ResetSelection();
    }
}
