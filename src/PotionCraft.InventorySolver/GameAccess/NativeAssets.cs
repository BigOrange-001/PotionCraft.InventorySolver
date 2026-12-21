using System;
using System.Collections.Generic;
using PotionCraft.ScriptableObjects.Ingredient;
using PotionCraft.ScriptableObjects.Salts;
using PotionCraft.ObjectBased.RecipeMap.RecipeMapItem.PotionEffectMapItem;
using UnityEngine;

namespace PotionCraftInventorySolver.GameAccess;

/// <summary>Borrowed runtime sprites only. Never exported, recolored, or destroyed by this mod.</summary>
internal sealed class NativeAssets
{
    private readonly Dictionary<string, Sprite> _icons = new Dictionary<string, Sprite>(StringComparer.Ordinal);

    public Sprite? Icon(string id) => _icons.TryGetValue(id, out var sprite) && sprite != null ? sprite : null;

    public void Remember(Ingredient ingredient)
    {
        if (ingredient.smallIcon != null) _icons[ingredient.name] = ingredient.smallIcon;
    }

    public void Remember(Salt salt)
    {
        if (salt.smallIcon != null) _icons[salt.name] = salt.smallIcon;
    }

    public void RememberBase(PotionCraft.ScriptableObjects.PotionBase potionBase)
    {
        var sprite = potionBase.smallIconSprite != null ? potionBase.smallIconSprite : potionBase.ladleIconSprite;
        if (sprite != null) _icons["base:" + potionBase.name] = sprite;
    }

    public void Remember(PotionEffectMapItem item)
    {
        if (item.Effect == null) return;
        var id = "effect:" + item.Effect.name;
        if (Icon(id) != null) return;
        // Unknown effects display a question mark on the map, so use the game's own effect-icon provider.
        var sprite = item.Effect.icon != null ? item.Effect.icon.GetSprite(applyScratches: false) : item.iconRenderer?.sprite;
        if (sprite != null) _icons[id] = sprite;
    }

    public void Clear() => _icons.Clear();
}
