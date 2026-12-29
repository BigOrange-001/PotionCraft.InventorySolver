using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

internal sealed partial class InventoryPanel
{
    // Stable positions across all bases, including targets that are absent on Oil or Wine.
    private static readonly string[] EffectKeys = (
        "Healing|Poison|Fire|Frost|Explosion|WildGrowth|Strength|" +
        "Dexterity|Swiftness|Lightning|Mana|StoneSkin|Sleep|Light|" +
        "Charm|Slowness|Rage|MagicalVision|Acid|Libido|Invisibility|" +
        "Levitation|Necromancy|PoisonProtection|LightningProtection|FireProtection|FrostProtection|Gluing|" +
        "Slipperiness|Stench|AcidProtection|AntiMagic|Shrinking|Enlargement|Rejuvenation|" +
        "Inspiration|Fragrance|Fear|Hallucinations|Luck|Curse").Split('|');

    private readonly EffectSelection _selection = new();
    private readonly MaterialSelection _selectionMaterials = new();
    private readonly Dictionary<string, WorkbenchTile> _effects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _effectNames = new(StringComparer.Ordinal);
    private readonly WorkbenchTile[] _slots = new WorkbenchTile[5];
    private readonly string[] _slotKeys = new string[5];
    private RectTransform _effectPage = null!, _stockPage = null!;
    private Button _effectTab = null!, _stockTab = null!;
    private TMP_Text _capacity = null!, _tileHint = null!;
    private WorkbenchTile? _hover;
    private IReadOnlyList<string> Collected => _snapshot.Brew?.CollectedEffects ?? Array.Empty<string>();
    private bool EditingAllowed => !_autoBrewing && _snapshot.IsReady;

    // Switching the actual base remains a game action in the map book.
    private readonly List<(string Key, SolverChrome Face, Image Icon, TMP_Text Label)> _bases = new();

    private void BuildBaseIndicator(Transform header)
    {
        Caption(header, "当前基底", 72).color = RuntimeSkin.Muted;
        foreach (var (id, title) in new[] { ("Water", "水"), ("Oil", "油"), ("Wine", "酒") })
        {
            var cell = UguiControls.Row(header, id, 36, 3);
            UguiControls.Size(cell, 36, 74);
            cell.GetComponent<HorizontalLayoutGroup>().childAlignment = TextAnchor.MiddleCenter;
            var frame = SolverChrome.Draw(cell, SolverChrome.Face.Field, false);
            var sprite = UguiControls.Rect("BaseIcon", cell);
            UguiControls.Size(sprite, 27, 27);
            var icon = UguiControls.Surface(sprite, Color.white);
            icon.preserveAspect = true;
            _bases.Add((id, frame, icon, Caption(cell, title, 22)));
        }
        UguiControls.Size(UguiControls.Rect("Spacer", header), 1, flexibleWidth: 1);
        DrawBaseIndicator("");
    }

    private void DrawBaseIndicator(string current)
    {
        foreach (var (key, face, icon, label) in _bases)
        {
            var active = key == current;
            face.Style = active ? SolverChrome.Face.Selected : SolverChrome.Face.Field;
            icon.sprite = ResolveIcon("base:" + key);
            icon.enabled = icon.sprite != null;
            icon.color = active ? Color.white : new Color(1, 1, 1, .42f);
            label.color = active ? RuntimeSkin.Success : RuntimeSkin.Muted;
        }
    }

    private void BuildSelector(RectTransform parent)
    {
        var tabs = UguiControls.Row(parent, "SelectionTabs", 37);
        _effectTab = _ui.Button(tabs, "Effects", "药效选择", () => SwitchPage(false), height: 37, fontSize: 17);
        _stockTab = _ui.Button(tabs, "Materials", "材料限制", () => SwitchPage(true), height: 37, fontSize: 17);
        _effectPage = UguiControls.Rect("Effects", parent);
        UguiControls.Size(_effectPage, 445);
        UguiControls.Vertical(_effectPage, 0, 6);
        var current = UguiControls.Row(_effectPage, "Selected", 48, 10);
        Caption(current, "已选药效", 75);
        for (var i = 0; i < _slots.Length; i++)
        {
            var index = i;
            void Decrease() => ChangeEffect(_slotKeys[index], false);
            var slot = _slots[i] = new WorkbenchTile(_ui, current, "Slot" + i, 37, Decrease, Decrease);
            BindHint(slot);
        }
        _capacity = Caption(current, "0 / 5", 66);
        _capacity.color = RuntimeSkin.Success;

        var grid = _ui.Scroll(_effectPage, "Grid");
        grid.GetComponent<VerticalLayoutGroup>().spacing = 5;
        RectTransform row = null!;
        for (var i = 0; i < EffectKeys.Length; i++)
        {
            if (i % 7 == 0) row = UguiControls.Row(grid, "Effects", 56, 6);
            var id = EffectKeys[i];
            var tile = new WorkbenchTile(_ui, row, id, 56, () => ChangeEffect(id, true), () => ChangeEffect(id, false));
            _effects.Add(id, tile);
            BindHint(tile);
        }
        _ui.Button(row, "Clear", "清空", () =>
        {
            if (!EditingAllowed) return;
            _followCustomer = false;
            _selection.Clear();
            ResetSelection();
        }, 56, 56, 14);
        _stockPage = UguiControls.Rect("Stock", parent);
        UguiControls.Size(_stockPage, 445);
        UguiControls.Vertical(_stockPage, 0, 5);
        BuildStockPage();
        _tileHint = _ui.Label(parent, "ItemHint", "", 14, 24);
        _tileHint.color = RuntimeSkin.Muted;
        _tileHint.alignment = TextAlignmentOptions.Center;
        UguiControls.FitText(_tileHint, 11, 14, false);
        SwitchPage(false);
    }

    private TMP_Text Caption(Transform parent, string value, float width, float height = 24)
    {
        var label = _ui.Label(parent, "Text", value, 15, height);
        UguiControls.Size(label.rectTransform, height, width, flexibleWidth: width < 0 ? 1 : 0);
        UguiControls.FitText(label, 11, 15, false);
        label.alignment = TextAlignmentOptions.Center;
        return label;
    }

    private void BindHint(WorkbenchTile tile)
    {
        tile.Input.Hover = on =>
        {
            if (on) _hover = tile;
            else if (_hover == tile) _hover = null;
            UpdateHint();
        };
    }

    private void UpdateHint() => _tileHint.text = _hover?.Hint ?? (_stockPage.gameObject.activeSelf
        ? ExactSkirts > 0 ? $"限定幻影裙 {ExactSkirts} 份和日月盐，可在设置中关闭" :
            "左键切换    右键单选    暗色禁用    红色禁用锁定    金色必用"
        : "左键加一级     右键减一级     每种最高三级");

    private void SwitchPage(bool stock)
    {
        _hover = null;
        _effectPage.gameObject.SetActive(!stock);
        _stockPage.gameObject.SetActive(stock);
        UguiControls.Select(_stockTab, stock);
        UguiControls.Select(_effectTab, !stock);
        if (stock) PaintStock();
        UpdateHint();
    }

    private void ChangeEffect(string id, bool add)
    {
        if (!EditingAllowed || string.IsNullOrEmpty(id)) return;
        var target = _targets.FirstOrDefault(t => t.EffectId == id);
        if (target == null) { ShowNotice("当前基底没有这个药效。"); return; }
        if (Collected.Contains(id)) { ShowNotice("本锅已经收取这个药效。"); return; }
        if (!_selection.Change(target, add, Collected))
        {
            if (add) ShowNotice(_selection.Tier(id) == 3 ? "这个药效已经是三级。" : "五格已满，右键可减一级。");
            return;
        }
        _followCustomer = false;
        ResetSelection();
    }

    private void DrawGoals()
    {
        var collected = Collected;
        var ids = _selection.Slots(collected).ToArray();
        _capacity.text = ids.Length + " / 5";
        for (var i = 0; i < _slots.Length; i++)
        {
            var id = _slotKeys[i] = i < ids.Length ? ids[i] : "";
            var fixedSlot = i < collected.Count;
            var name = id.Length == 0 ? "" : EffectName(id);
            _slots[i].Hint = id.Length == 0 ? "空位" : name + (fixedSlot ? " · 已收取" : " · 点击减一级");
            _slots[i].Paint(id.Length == 0 ? null : ResolveIcon("effect:" + id), name, id.Length > 0, fixedSlot);
        }
        foreach (var pair in _effects)
        {
            var id = pair.Key;
            var target = _targets.FirstOrDefault(t => t.EffectId == id);
            var locked = collected.Contains(id);
            var tier = locked ? collected.Count(e => e == id) : _selection.Tier(id);
            var name = target?.Name ?? EffectName(id);
            var tile = pair.Value;
            tile.Hint = name + (target == null ? " · 当前基底不可用" : locked ? " · 已收取" :
                target.Discovery == EffectDiscovery.Unknown ? " · 未发现" : "");
            tile.Paint(ResolveIcon("effect:" + id), name, target != null && !locked, tier > 0,
                tier == 0 ? "" : PlanSummary.Grade(tier));
        }
        UpdateHint();
    }

    private string EffectName(string id) => _effectNames.TryGetValue(id, out var name) ? name : id;

    private void FollowOrder(bool enabled)
    {
        if (_autoBrewing) return;
        _followCustomer = _respectOrder = enabled;
        if (enabled) FillCustomerGoals();
        ResetSelection();
    }

    private void FillCustomerGoals()
    {
        _selection.Clear();
        var order = _snapshot.Order;
        if (order == null || !RespectOrder) return;
        var primary = _targets.FirstOrDefault(t => order.DesiredEffectIds.Contains(t.EffectId) && !Collected.Contains(t.EffectId));
        if (primary == null) return;
        var active = order.Requirements.Where(r => r.Mandatory || _selectedBonuses.Contains(CustomerBonuses.Key(r))).ToArray();
        var extras = active.Where(r => r.Type == "QuestRequirementsAdditionalEffects").ToArray();
        var spare = 5 - Collected.Count - extras.Where(r => !Collected.Contains(r.ItemId)).Sum(r => Math.Max(1, r.Amount));
        var tier = active.FirstOrDefault(r => r.Type == "QuestRequirementPotionQuality")?.Amount ?? Math.Min(3, spare);
        var goals = new List<EffectGoal> { new(primary, Math.Max(1, Math.Min(3, tier))) };
        foreach (var extra in extras)
        {
            var side = _targets.FirstOrDefault(t => t.EffectId == extra.ItemId);
            if (side != null && !goals.Any(g => g.Target.Id == side.Id))
                goals.Add(new EffectGoal(side, Math.Max(1, Math.Min(3, extra.Amount))));
        }
        _selection.Replace(goals);
    }
}
