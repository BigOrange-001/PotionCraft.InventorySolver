using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Replay;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

internal sealed partial class InventoryPanel
{
    private static string RecipeFolder => Path.Combine(BepInEx.Paths.ConfigPath, "PotionCraft.InventorySolver", "Recipes");
    private Button _saveRecipe = null!, _renameRecipe = null!;
    private TMP_InputField _recipeName = null!;
    private RectTransform _nameRow = null!;
    private List<ReplayPreset> _catalog = null!;
    private Action<int> _previewRecipe = null!;
    private GameSnapshot? _recipeBaseline;
    private ReplayPreset? _renameTarget;
    private string? _pendingRecipe;
    internal bool EditingRecipe => _recipeName != null && _recipeName.isFocused;

    private void BuildRecipeSave(RectTransform steps, RectTransform forecast)
    {
        _saveRecipe = _ui.Button(forecast, "SaveRecipe", "保存配方", BeginSave, 92, 34, 14);
        _nameRow = UguiControls.Row(steps, "RecipeName", 36);
        _nameRow.gameObject.SetActive(false);
        var box = UguiControls.Rect("Name", _nameRow);
        UguiControls.Size(box, 34, flexibleWidth: 1);
        var image = SolverChrome.Draw(box, SolverChrome.Face.Field);
        var viewport = UguiControls.Rect("Viewport", box);
        UguiControls.Stretch(viewport, 5);
        viewport.gameObject.AddComponent<RectMask2D>();
        var text = _ui.Label(viewport, "Text", "", 15);
        UguiControls.Stretch(text.rectTransform);
        text.enableWordWrapping = false;
        _recipeName = box.gameObject.AddComponent<TMP_InputField>();
        _recipeName.targetGraphic = image;
        _recipeName.textViewport = viewport;
        _recipeName.textComponent = text;
        _recipeName.richText = false;
        _recipeName.lineType = TMP_InputField.LineType.SingleLine;
        _recipeName.characterLimit = 80;
        _ui.Button(_nameRow, "Confirm", "确定", ConfirmRecipe, 70, 34, 14, true);
        _ui.Button(_nameRow, "Cancel", "取消", CloseEditor, 70, 34, 14);
    }

    private void BeginSave()
    {
        if (_plan == null || _recipeBaseline == null || _mapWorld == null) return;
        try
        {
            // Freeze the selected alternative before subsequent search updates.
            var title = ReplayStore.Suggest(_recipeBaseline, _plan);
            var data = ReplayStore.Encode(title, _recipeBaseline, _plan,
                id => _mapWorld.Map.Vortexes.Single(v => v.Id == id).ExitCenter);
            _pendingRecipe = data;
            _renameTarget = null;
            EditName(title);
        }
        catch (Exception e) { ShowNotice("无法保存配方 · " + e.Message); }
    }

    private void BeginRename(ReplayPreset preset)
    {
        _renameTarget = preset;
        _pendingRecipe = null;
        EditName(preset.Title);
    }

    private void EditName(string title)
    {
        _nameRow.gameObject.SetActive(true);
        _recipeName.text = title;
        _recipeName.Select();
        _recipeName.ActivateInputField();
    }

    private void CloseEditor()
    {
        _recipeName.DeactivateInputField();
        _nameRow.gameObject.SetActive(false);
        _pendingRecipe = null;
        _renameTarget = null;
    }

    private void ConfirmRecipe()
    {
        var title = _recipeName.text.Trim();
        if (title.Length == 0) { ShowNotice("请输入配方名称"); return; }
        try
        {
            var rename = _renameTarget != null;
            var index = 0;
            if (_renameTarget != null)
            {
                index = _catalog.IndexOf(_renameTarget);
                _catalog[index] = ReplayStore.Rename(RecipeFolder, _renameTarget, title);
            }
            else if (_pendingRecipe != null)
            {
                var data = title.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ') +
                    _pendingRecipe.Substring(_pendingRecipe.IndexOf('\t'));
                _catalog.Insert(0, ReplayStore.Save(RecipeFolder, data));
            }
            else return;
            CloseEditor();
            _replayDropdown.Hide();
            _replayDropdown.ClearOptions();
            _replayDropdown.AddOptions(_catalog.Select(p => p.Label).ToList());
            _replayDropdown.SetValueWithoutNotify(index);
            _replayDropdown.RefreshShownValue();
            _previewRecipe(index);
            ShowNotice(rename ? "配方已重命名" : "已保存到「配方回放」");
        }
        catch (Exception e) { ShowNotice("保存失败 · " + e.Message); }
    }
}
