using System;
using HarmonyLib;
using System.Reflection;
using PotionCraft.ManagersSystem.Cursor;
using PotionCraft.ObjectBased.Bellows;
using PotionCraft.ObjectBased.FlexibleIngredient;
using PotionCraft.ObjectBased.InteractiveItem;
using PotionCraft.ObjectBased.InteractiveItem.InventoryObject;
using PotionCraft.ObjectBased.Ladle;
using PotionCraft.ObjectBased.Pestle;
using PotionCraft.ObjectBased.Salt;
using PotionCraft.ObjectBased.Spoon;
using PotionCraft.ObjectBased.Stack;
using PotionCraft.ObjectBased.Stack.StackItem;
using PotionCraft.ScriptableObjects.Ingredient;
using PotionCraft.ScriptableObjects.Salts;

namespace PotionCraftInventorySolver.Integrations;

// Listen only while the player has explicitly started a brew. CursorManager
// sends these events after resolving an interactable target. A map pan can
// populate grabbedInteractiveItem without using any brewing tool.
internal sealed class BrewTakeover : IDisposable
{
    private static readonly PropertyInfo? SlotItem = AccessTools.Property(typeof(InventoryObject), "InventoryItem");
    private readonly CursorManager _cursor;
    private bool _interacted;

    public BrewTakeover(CursorManager cursor)
    {
        _cursor = cursor;
        _cursor.onInteractPrimary.AddListener(OnPrimary);
        _cursor.onInteractSecondary.AddListener(OnSecondary);
    }

    private static bool IsMaterial(InteractiveItem item) =>
        item is Stack or StackItem or SaltItem or FlexibleIngredientItem ||
        item is InventoryObject slot && SlotItem?.GetValue(slot) is Ingredient or Salt;

    private static bool IsBrewInput(InteractiveItem item) =>
        item is Pestle or Spoon or Ladle or Bellows || IsMaterial(item);

    // Also catch a quick take/throw whose press and release fall between ticks.
    private void OnPrimary(InteractiveItem item)
    {
        if (item != null && IsBrewInput(item)) _interacted = true;
    }

    private void OnSecondary(InteractiveItem item)
    {
        if (item != null && item.secondaryCursorEventsHandler != null && IsMaterial(item)) _interacted = true;
    }

    public bool Taken => _interacted || _cursor == null ||
        (_cursor.grabbedInteractiveItem != null && IsBrewInput(_cursor.grabbedInteractiveItem));

    public void Dispose()
    {
        if (_cursor == null) return;
        _cursor.onInteractPrimary.RemoveListener(OnPrimary);
        _cursor.onInteractSecondary.RemoveListener(OnSecondary);
    }
}
