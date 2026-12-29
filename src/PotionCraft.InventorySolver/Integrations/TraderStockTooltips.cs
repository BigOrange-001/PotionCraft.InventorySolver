using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using PotionCraft.ManagersSystem;
using PotionCraft.ObjectBased.InteractiveItem.InventoryObject;
using PotionCraft.ScriptableObjects;
using PotionCraftInventorySolver.Snapshotting;
using PotionCraftInventorySolver.GameAccess;
using TooltipSystem;
using PotionCraftInventorySolver.Core.Planning;
using NativePotion = PotionCraft.ScriptableObjects.Potion.Potion;

namespace PotionCraftInventorySolver.Integrations;

internal sealed class TraderStockTooltips : IDisposable
{
    private Harmony? _harmony;
    private bool _installed, _attempted;
    private static TraderStockTooltips? _current;
    private readonly Func<bool> _visible, _enabled, _useV3;
    private readonly Action<string> _warning;
    private PropertyInfo? _item, _panel;
    private FieldInfo[] _fields = Array.Empty<FieldInfo>();
    private string _lastWarning = "";
    public TraderStockTooltips(Func<bool> visible, Func<bool> enabled, Func<bool> useV3, Action<string> warning)
    {
        _visible = visible; _enabled = enabled; _useV3 = useV3; _warning = warning;
    }
    public bool Install()
    {
        if (_attempted) return _installed;
        if (!GameUiState.InLoadedGame) return false;
        _attempted = true;
        try
        {
            _item = AccessTools.Property(typeof(InventoryObject), "InventoryItem");
            _panel = AccessTools.Property(typeof(InventoryObject), "ItemsPanel");
            _fields = typeof(TooltipContent).GetFields(BindingFlags.Public | BindingFlags.Instance);
            if (_item == null || _panel == null) throw new MissingMemberException("InventoryObject tooltip context is unavailable.");
            var method = AccessTools.Method(typeof(InventoryObject), nameof(InventoryObject.GetTooltipContent), Type.EmptyTypes);
            if (method == null) throw new MissingMethodException("InventoryObject.GetTooltipContent");
            _harmony = new Harmony(Plugin.PluginGuid + ".traderstock");
            _current = this;
            _harmony.Patch(method, postfix: new HarmonyMethod(AccessTools.Method(typeof(TraderStockTooltips), nameof(Postfix))) { priority = Priority.Last });
            // Install only after the same input/loaded-game guard as the stock hook.
            // PotionItem and InventoryObject forward to the first method; recipe icons,
            // bookmarks and brewing buttons forward to the second one.
            foreach (var name in new[] { nameof(NativePotion.GetTooltipContent), nameof(NativePotion.GetTooltipContentForRecipeBookBrewing) })
            {
                var tooltip = AccessTools.DeclaredMethod(typeof(NativePotion), name);
                if (tooltip == null) throw new MissingMethodException("Potion." + name);
                _harmony.Patch(tooltip, postfix: new HarmonyMethod(AccessTools.Method(typeof(TraderStockTooltips), nameof(PotionPostfix))) { priority = Priority.Last });
            }
            _installed = true; return true;
        }
        catch (Exception ex) { _current = null; Warn("Merchant tooltip integration unavailable: " + ex); return false; }
    }
    private static void PotionPostfix(NativePotion __instance, int amount, ref TooltipContent __result)
    {
        var current = _current; if (current == null) return;
        try
        {
            if (!current._visible() || __instance == null || __result == null || !GameUiState.InLoadedGame) return;
            var components = __instance.GetUsedComponents()?.GetSummaryComponents();
            if (components == null) return;
            var entries = components.Where(c => c.Amount > 0 && c.Component is InventoryItem)
                .Select(c => InventoryPricing.Capture((InventoryItem)c.Component, c.Amount))
                .Where(e => e.IsIngredient || e.Category == "Salt").ToArray();
            if (entries.Length == 0 || entries.Any(e => !e.PriceKnown)) return;
            var v3 = current._useV3();
            var cost = entries.Sum(e => RecipePricing.UnitCost(e.Id, e.BasePrice, v3) * e.Count) * Math.Max(1, amount);
            var clone = new TooltipContent(); foreach (var field in current._fields) field.SetValue(clone, field.GetValue(__result));
            var ownField = current._fields.FirstOrDefault(f => f.FieldType == typeof(string) &&
                (f.GetValue(clone) as string)?.Contains(MaterialCostText.Prefix) == true);
            if (ownField != null) ownField.SetValue(clone, MaterialCostText.RefreshOwn(ownField.GetValue(clone) as string, cost, v3));
            else clone.description1 = MaterialCostText.RefreshOwn(clone.description1, cost, v3);
            __result = clone;
        }
        catch (Exception ex) { current.Warn("Potion cost tooltip skipped: " + ex.GetBaseException().Message); }
    }
    private static void Postfix(InventoryObject __instance, ref TooltipContent __result)
    {
        var current = _current; if (current == null) return;
        try
        {
            if (!current._visible() || !current._enabled() || __result == null || __instance == null || !GameUiState.InLoadedGame ||
                Managers.Player == null || Managers.Player.Inventory == null || Managers.Trade == null) return;
            var panel = current._panel!.GetValue(__instance);
            if (panel == null) return;
            if (!ReferenceEquals(panel, Managers.Trade.InventoryPanel) && !ReferenceEquals(panel, Managers.Trade.TraderTradingPanel)) return;
            if (!(current._item!.GetValue(__instance) is InventoryItem item) || item == null) return;
            var count = Managers.Player.Inventory.GetItemCount(item);
            // Clone public content fields so a shared/cached tooltip owned by another mod is
            // never mutated. Existing decorators, icons, sections and shelf layout are preserved.
            var original = __result;
            var existing = current._fields.Where(f => f.FieldType == typeof(string)).Select(f => (Field: f, Text: f.GetValue(original) as string)).ToArray();
            var ours = existing.FirstOrDefault(p => p.Text?.Contains(TraderStockText.Prefix) == true);
            if (ours.Field == null && existing.Any(p => TraderStockText.HasStockText(p.Text))) return;
            var clone = new TooltipContent(); foreach (var field in current._fields) field.SetValue(clone, field.GetValue(__result));
            if (ours.Field != null) ours.Field.SetValue(clone, TraderStockText.RefreshOwn(ours.Text, count));
            else clone.description1 = TraderStockText.RefreshOwn(clone.description1, count);
            __result = clone;
        }
        catch (Exception ex) { current.Warn("Merchant tooltip enrichment skipped: " + ex.GetBaseException().Message); }
    }
    private void Warn(string message) { if (_lastWarning == message) return; _lastWarning = message; _warning(message); }
    public void Dispose()
    {
        if (ReferenceEquals(_current, this)) _current = null;
        if (!_installed || _harmony == null) return;
        _installed = false;
        // No failed-install cleanup, and no native method rewriting while PlayerInput
        // is absent during shutdown. A neutral postfix expires with the process.
        if (!RuntimeReadiness.InputReady) return;
        try { _harmony.UnpatchSelf(); } catch (Exception ex) { Warn("Tooltip patch cleanup: " + ex); }
    }
}
