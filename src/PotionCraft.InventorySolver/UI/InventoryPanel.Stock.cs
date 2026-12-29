using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraft.ScriptableObjects;
using PotionCraft.ScriptableObjects.Ingredient;
using PotionCraft.ScriptableObjects.Salts;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

internal sealed partial class InventoryPanel
{
    private enum Group { Herb, Mineral, Salt }
    private enum Bulk { Inventory, All, None, Invert }
    private sealed class StockItem
    {
        internal readonly string Name;
        internal readonly Group Kind;
        internal readonly WorkbenchTile Tile;
        internal StockItem(string name, Group kind, WorkbenchTile tile)
        { Name = name; Kind = kind; Tile = tile; }
    }

    private readonly Dictionary<string, StockItem> _items = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly Dictionary<Group, (TMP_Text Count, Button Toggle)> _groups = new();
    private RectTransform _stockGrid = null!;
    private CanvasGroup _stockCommands = null!;
    private (int, int, int) _catalogSize;
    private static readonly string[] PreferredOrder = (
        "Waterbloom|Firebell|Terraria|Windbloom|Lifeleaf|Goodberry|StinkMushroom|MadMushroom|WitchMushroom|Tangleweed|" +
        "Icefruit|SulphurShelf|Lavaroot|Poopshroom|DryadsSaddle|GoblinMushroom|Weirdshroom|DruidsRosemary|Marshroom|MossShroom|" +
        "HairyBanana|Bloodthorn|TerrorBud|ThunderThistle|Flameweed|Thornstick|DreamBeet|GraspingRoot|Goldthorn|HealersHeather|" +
        "Coldleaf|KrakenMushroom|Featherbloom|ShadowChanterelle|EvergreenFern|Mudshroom|FoggyParasol|Fluffbloom|Whirlweed|Watercap|" +
        "MagmaMorel|DragonPepper|Boombloom|LustMushroom|GraveTruffle|Spellbloom|PhantomSkirt|Mageberry|RainbowCap|" +
        "Sun Salt|Moon Salt|Life Salt|Void Salt|Philosopher's Salt").Split('|');

    internal GameSnapshot FilterForSearch(GameSnapshot snapshot) => RecipePricing.ForSearch(_selectionMaterials.Filter(snapshot), UseV3);

    private void BuildStockPage()
    {
        var actions = UguiControls.Row(_stockPage, "InventoryCommands", 32, 6);
        _stockCommands = actions.gameObject.AddComponent<CanvasGroup>();
        _ui.Button(actions, "ReadStock", "读取库存", () => SetGroup(Bulk.Inventory), primary: true);
        _ui.Button(actions, "Allow", "全部允许", () => SetGroup(Bulk.All));
        _ui.Button(actions, "Exclude", "全部禁用", () => SetGroup(Bulk.None));
        _ui.Button(actions, "Invert", "反选", () => SetGroup(Bulk.Invert));
        _stockGrid = _ui.Scroll(_stockPage, "MaterialsGrid");
        _stockGrid.GetComponent<VerticalLayoutGroup>().spacing = 4;
    }

    private bool SyncCatalog()
    {
        if (Ingredient.allIngredients == null || Salt.allSalts == null || PotionEffect.allPotionEffects == null) return false;
        var size = (Ingredient.allIngredients.Count, Salt.allSalts.Count, PotionEffect.allPotionEffects.Count);
        if (_catalogSize == size && _items.Count > 0) return false;
        _assets.PopulateCatalog();
        _effectNames.Clear();
        foreach (var effect in PotionEffect.allPotionEffects)
        {
            if (effect == null) continue;
            try { _effectNames[effect.name] = effect.GetLocalizedTitle(); }
            catch (Exception) { _effectNames[effect.name] = effect.name; }
        }

        _hover = null;
        ClearChildren(_stockGrid);
        _items.Clear();
        _groups.Clear();
        _catalogCosts.Clear();
        var catalog = new Dictionary<string, (string Name, Group Kind)>(StringComparer.Ordinal);
        void Add(InventoryItem item, Group group)
        {
            if (item == null || string.IsNullOrEmpty(item.name)) return;
            string name;
            try { name = item.GetLocalizedTitleText(); }
            catch (Exception) { name = item.name; }
            catalog[item.name] = (name, group);
            // Use the entire catalog so saved routes remain priced even with zero stock.
            try
            {
                var price = item.GetPrice();
                if (price >= 0 && !float.IsInfinity(price))
                    _catalogCosts[item.name] = RecipePricing.UnitCost(item.name, price, true);
            }
            catch (Exception) { _catalogCosts.Remove(item.name); }
        }
        foreach (var item in Ingredient.allIngredients)
            if (item != null) Add(item, item.isTeleportationIngredient ? Group.Mineral : Group.Herb);
        foreach (var salt in Salt.allSalts) Add(salt, Group.Salt);

        foreach (var kind in new[] { Group.Herb, Group.Mineral, Group.Salt })
        {
            var header = UguiControls.Row(_stockGrid, kind.ToString(), 24);
            var title = kind == Group.Herb ? "普通药材" : kind == Group.Salt ? "盐" : "矿石";
            var count = Caption(header, title, -1);
            count.alignment = TextAlignmentOptions.MidlineLeft;
            var toggle = _ui.Button(header, "Toggle", "全选", () =>
                SetGroup(AllOn(kind) ? Bulk.None : Bulk.All, kind), 58, 24, 13);
            _groups[kind] = (count, toggle);
            RectTransform row = null!;
            var i = 0;
            foreach (var key in catalog.Keys.Where(k => catalog[k].Kind == kind)
                .OrderBy(k => { var rank = Array.IndexOf(PreferredOrder, k); return rank < 0 ? int.MaxValue : rank; })
                .ThenBy(k => k, StringComparer.Ordinal))
            {
                if (i++ % 10 == 0) row = UguiControls.Row(_stockGrid, "Items", 39, 4);
                if (_knownItems.Add(key) && kind == Group.Mineral && !_layout.AllowMinerals)
                    _selectionMaterials.Set(key, false);
                var tile = new WorkbenchTile(_ui, row, key, 39, () => ToggleMaterial(key, false),
                    () => ToggleMaterial(key, true), material: true);
                _items.Add(key, new StockItem(catalog[key].Name, kind, tile));
                BindHint(tile);
            }
        }
        _catalogSize = size;
        return true;
    }

    private bool Enabled(string id) => _selectionMaterials.Enabled(id, _items[id].Kind == Group.Salt);
    private int Stock(string id) => _counts.TryGetValue(id, out var count) ? count : 0;
    private bool Editable(string id) => ExactSkirts == 0 && Stock(id) > 0 && !_selectionMaterials.Required(id) &&
        !_selectionMaterials.Banned(id, _items[id].Kind == Group.Salt);
    private bool AllOn(Group group) => _items.Keys.Where(k => _items[k].Kind == group && Editable(k)).All(Enabled);

    private void ToggleMaterial(string id, bool solo)
    {
        if (!EditingAllowed) return;
        if (!Editable(id)) { ShowNotice(_items[id].Tile.Hint); return; }
        if (solo)
        {
            foreach (var key in _items.Keys)
                if (Editable(key)) _selectionMaterials.Set(key, key == id);
        }
        else _selectionMaterials.Set(id, !Enabled(id));
        ResetSelection();
    }

    private void SetGroup(Bulk mode, Group? group = null)
    {
        if (!EditingAllowed || ExactSkirts > 0) return;
        foreach (var key in _items.Keys)
        {
            if (group != null && _items[key].Kind != group) continue;
            if (mode != Bulk.Inventory && mode != Bulk.All && mode != Bulk.None && Stock(key) == 0) continue;
            if (_selectionMaterials.Required(key) || _selectionMaterials.Banned(key, _items[key].Kind == Group.Salt)) continue;
            _selectionMaterials.Set(key, mode switch
            {
                Bulk.Inventory => Stock(key) > 0,
                Bulk.All => true,
                Bulk.Invert => !Enabled(key),
                _ => false
            });
        }
        ResetSelection();
        if (mode == Bulk.Inventory) ShowNotice("已按当前背包选择有库存的材料。");
    }

    private void PaintStock()
    {
        if (!_stockPage.gameObject.activeSelf) return;
        _stockCommands.interactable = ExactSkirts == 0;
        foreach (var pair in _items)
        {
            var id = pair.Key;
            var item = pair.Value;
            var amount = Stock(id);
            var banned = _selectionMaterials.Banned(id, item.Kind == Group.Salt);
            var required = _selectionMaterials.Required(id);
            var status = banned ? "顾客禁用" : ExactSkirts > 0 && !Enabled(id) ? "幻影裙模式禁用" :
                required ? "顾客指定" : amount == 0 ? "缺货" : Enabled(id) ? "允许使用" : "已禁用";
            item.Tile.Hint = $"{item.Name} · 库存 {amount} · {status}";
            if (item.Kind == Group.Salt && id != "Sun Salt" && id != "Moon Salt")
                item.Tile.Hint += " · 当前求解仅支持旋转盐";
            item.Tile.Paint(ResolveIcon(id), item.Name, amount > 0 && Enabled(id), false,
                banned ? "禁" : required ? "必" : amount.ToString(), banned, required);
        }
        foreach (var pair in _groups)
        {
            var kind = pair.Key;
            var ids = _items.Keys.Where(k => _items[k].Kind == kind).ToArray();
            var title = kind == Group.Herb ? "普通药材" : kind == Group.Salt ? "盐" : "矿石";
            pair.Value.Count.text = $"{title}   {ids.Count(k => Enabled(k) && Stock(k) > 0)} / {ids.Length}";
            var button = pair.Value.Toggle;
            button.interactable = ids.Any(Editable);
            button.GetComponentInChildren<TMP_Text>(true).text = AllOn(kind) ? "全禁" : "全选";
        }
        UpdateHint();
    }
}
