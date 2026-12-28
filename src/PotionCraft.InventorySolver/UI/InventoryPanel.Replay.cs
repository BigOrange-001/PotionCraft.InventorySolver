using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Replay;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

internal sealed partial class InventoryPanel
{
    private readonly Button _replayTab;
    private TMP_Text _priceHeader = null!;
    private readonly Dictionary<string, double> _catalogCosts = new(StringComparer.Ordinal);
    private readonly List<TMP_Text> _replayPrices = new();

    private void RefreshReplayPrices()
    {
        _priceHeader.text = UseV3 ? "V3 积分" : "总价（金）";
        for (var i = 0; i < _replayPrices.Count; i++)
            _replayPrices[i].text = UseV3 ? _catalog[i].V3Points(_catalogCosts) : _catalog[i].Price;
    }

    private RectTransform _replayList = null!, _replayTools = null!;
    private Button _loadReplay = null!;
    private ReplayPreset? _selectedReplay;
    private readonly List<(Image Image, TMP_Text Fallback, string Id)> _replayImages = new();
    private readonly List<SolverChrome> _replayRows = new();
    internal Action<ReplayPreset>? ReplayRequested;

    private void BuildReplayList(RectTransform parent, Action<string> log)
    {
        _catalog = ReplayStore.Load(RecipeFolder, log);
        _replayTools = UguiControls.Row(parent, "ReplayColumns", 31, 4);
        Caption(_replayTools, "基底", 52);
        Caption(_replayTools, "药效", 207);
        _priceHeader = Caption(_replayTools, "", 92);
        Caption(_replayTools, "用料（份）", 82);
        _renameRecipe = _ui.Button(_replayTools, "Rename", "重命名", () =>
        {
            if (_selectedReplay?.FilePath != null) BeginRename(_selectedReplay);
        }, 64, 28, 13);
        _loadReplay = _ui.Button(_replayTools, "Load", "载入", LoadSelected, 62, 28, 14, true);
        _replayList = _ui.Scroll(parent, "ReplayList");
        _replayList.GetComponent<VerticalLayoutGroup>().spacing = 2;
        RebuildReplayRows(0);
    }

    private void LoadSelected()
    {
        if (_selectedReplay != null && _loadReplay.IsInteractable()) ReplayRequested?.Invoke(_selectedReplay);
    }

    private void SelectRow(int index)
    {
        _selectedReplay = index < _catalog.Count ? _catalog[index] : null;
        _renameRecipe.interactable = _selectedReplay?.FilePath != null;
        for (var i = 0; i < _replayRows.Count; i++)
            _replayRows[i].Style = i == index ? SolverChrome.Face.Selected : SolverChrome.Face.Field;
    }

    private void RebuildReplayRows(int index)
    {
        ClearChildren(_replayList);
        _replayList.anchoredPosition = Vector2.zero;
        _replayRows.Clear();
        _replayImages.Clear();
        _replayPrices.Clear();
        for (var i = 0; i < _catalog.Count; i++)
        {
            var item = _catalog[i];
            var slot = i;
            var row = UguiControls.Row(_replayList, "Recipe" + i, 40, 4);
            var face = SolverChrome.Draw(row, SolverChrome.Face.Field);
            _replayRows.Add(face);
            var input = row.gameObject.AddComponent<TileInput>();
            input.targetGraphic = face;
            input.navigation = new Navigation { mode = Navigation.Mode.None };
            input.onClick.AddListener(() =>
            {
                SelectRow(slot);
                LoadSelected();
            });
            input.Secondary = () => { SelectRow(slot); ShowNotice(item.Title + " · " + item.Ingredients); };
            var baseBox = UguiControls.Rect("Base", row);
            UguiControls.Size(baseBox, 38, 52);
            var baseImage = IconBox(baseBox, "base:" + item.BaseId);
            baseImage.rectTransform.anchoredPosition = new Vector2(6, 0);
            var divider = UguiControls.Rect("Separator", row);
            UguiControls.Size(divider, 25, 1);
            UguiControls.Surface(divider, RuntimeSkin.Line);
            var effects = UguiControls.Rect("Effects", row);
            UguiControls.Size(effects, 36, 202);
            UguiControls.Horizontal(effects, 5);
            foreach (var key in item.Slots)
            {
                var box = UguiControls.Rect("Effect", effects);
                UguiControls.Size(box, 32, 32);
                IconBox(box, key);
            }
            var price = Caption(row, "", 92);
            price.color = RuntimeSkin.Success;
            _replayPrices.Add(price);
            Caption(row, item.IngredientCount.ToString(), 82);
            var hint = Caption(row, item.StartKey.Length == 0 ? ">" : "接续  >", -1);
            hint.color = RuntimeSkin.Muted;
        }
        if (_catalog.Count == 0) _ui.Label(_replayList, "Empty", "暂无回放", 15);
        SelectRow(index);
        RefreshReplayPrices();
        RefreshReplayIcons();
    }

    private Image IconBox(RectTransform box, string id)
    {
        var image = UguiControls.Surface(UguiControls.Rect("Sprite", box), Color.white);
        UguiControls.Stretch(image.rectTransform, 1);
        image.preserveAspect = true;
        var name = _ui.Label(box, "Fallback", "", 12);
        name.alignment = TextAlignmentOptions.Center;
        UguiControls.FitText(name, 9, 12);
        UguiControls.Stretch(name.rectTransform);
        _replayImages.Add((image, name, id));
        return image;
    }

    private void RefreshReplayIcons()
    {
        foreach (var (image, fallback, id) in _replayImages)
        {
            image.sprite = ResolveIcon(id);
            image.enabled = image.sprite != null;
            fallback.text = image.enabled ? "" : id switch
            {
                "base:Oil" => "油", "base:Wine" => "酒", "base:Water" => "水",
                _ => EffectName(id.Substring(id.IndexOf(':') + 1))
            };
        }
    }

    internal void SelectReplayGoals(EffectGoal[] goals)
    {
        _followCustomer = false;
        _selection.Replace(goals);
        ResetSelection();
    }
}
