using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

namespace PotionCraftInventorySolver.Core.Presentation;

// The live pot owns collected slots. They must not be counted again when a plan
// advances, nor be removable by editing the next search.
public sealed class EffectSelection
{
    private readonly List<EffectGoal> _items = new();
    public IReadOnlyList<EffectGoal> Items => _items;
    public int Tier(string id) => _items.FirstOrDefault(g => g.Target.EffectId == id)?.Tier ?? 0;
    public void Clear() => _items.Clear();
    public void Replace(IEnumerable<EffectGoal> goals)
    {
        var copy = goals.ToArray();
        Clear();
        _items.AddRange(copy);
    }

    public IEnumerable<string> Slots(IReadOnlyList<string> collected)
    {
        foreach (var id in collected) yield return id;
        foreach (var goal in _items)
            if (!collected.Contains(goal.Target.EffectId))
                for (var i = 0; i < goal.Tier; i++) yield return goal.Target.EffectId;
    }

    public bool Change(EffectTarget target, bool add, IReadOnlyList<string> collected)
    {
        if (collected.Contains(target.EffectId)) return false;
        var i = _items.FindIndex(g => g.Target.EffectId == target.EffectId);
        var tier = (i < 0 ? 0 : _items[i].Tier) + (add ? 1 : -1);
        if (tier < 0 || tier > 3 || add && Slots(collected).Count() >= TargetTierPolicy.MaxTotalSlots) return false;
        if (tier == 0) _items.RemoveAt(i);
        else if (i < 0) _items.Add(new EffectGoal(target, tier));
        else _items[i] = new EffectGoal(target, tier);
        return true;
    }
}

// The user's choices are independent of the overlay supplied by an order.
// Filtering creates a new inventory; it never touches the pot, live counts or map.
public sealed class MaterialSelection
{
    private readonly HashSet<string> _excluded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _required = new(StringComparer.Ordinal);
    private readonly HashSet<string> _banned = new(StringComparer.Ordinal);
    public bool NoSalts { get; private set; }
    public bool SkirtsOnly { get; set; }
    public bool Required(string id) => _required.Contains(id);
    public bool Banned(string id, bool salt) => salt && NoSalts || _banned.Contains(id);
    public bool Enabled(string id, bool salt) => !Banned(id, salt) && (SkirtsOnly
        ? (salt ? id is "Sun Salt" or "Moon Salt" : id == SearchPolicy.PhantomSkirtId)
        : Required(id) || !_excluded.Contains(id));
    public void Set(string id, bool enabled)
    {
        if (enabled) _excluded.Remove(id);
        else _excluded.Add(id);
    }

    public void ApplyOrder(CustomerOrder? order, bool respect, ICollection<string> selected)
    {
        _required.Clear();
        _banned.Clear();
        NoSalts = false;
        if (order == null || !respect) return;
        foreach (var r in order.Requirements)
        {
            if (!r.Mandatory && (!CustomerBonuses.Supported(r) || !selected.Contains(CustomerBonuses.Key(r)))) continue;
            switch (r.Type)
            {
                case "QuestRequirementNoSalts": NoSalts = true; break;
                case "QuestRequirementNoParticularIngredient": _banned.Add(r.ItemId); break;
                case "QuestRequirementMainIngredient":
                case "QuestRequirementNeedOneParticularIngredient": _required.Add(r.ItemId); break;
            }
        }
    }

    public GameSnapshot Filter(GameSnapshot source)
    {
        if (!SkirtsOnly && _excluded.Count == 0 && _banned.Count == 0 && !NoSalts) return source;
        return new GameSnapshot(source.Sequence, source.Availability, source.Message, source.BaseId, source.BaseName,
            source.Order, source.Brew, source.Inventory.Where(i => Enabled(i.Id, i.Category == "Salt")), source.Targets);
    }
}
