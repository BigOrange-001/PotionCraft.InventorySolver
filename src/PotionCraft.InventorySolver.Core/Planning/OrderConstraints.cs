using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed class OrderConstraints
{
    private readonly List<RequirementSnapshot> _requirements;
    public OrderConstraints(CustomerOrder? order, bool respect)
    {
        _requirements = respect && order != null ? order.Requirements.Where(r => r.Mandatory).ToList() : new List<RequirementSnapshot>();
        // A kind limit constrains feasibility; it must not silently turn an explicit
        // CostFirst query into CountFirst. A total-piece limit still suggests count mode.
        MaxPieces = _requirements.Where(r => r.Type == "QuestRequirementMaxIngredientCount").Select(r => (int?)r.Amount).Min();
        PrefersCount = MaxPieces.HasValue;
        MaxIngredientTypes = _requirements.Where(r => r.Type == "QuestRequirementMaxIngredients").Select(r => (int?)r.Amount).Min();
        NoRepeats = _requirements.Any(r => r.Type == "QuestRequirementNoRepeatIngredients");
        RequiredIngredients = _requirements.Where(r => r.Type == "QuestRequirementNeedOneParticularIngredient" ||
            r.Type == "QuestRequirementMainIngredient").Select(r => r.ItemId).Distinct().ToArray();
    }
    public bool PrefersCount { get; }
    public bool RequiresExtra => _requirements.Any(r => r.Type == "QuestRequirementsAdditionalEffects");
    public bool Forbidden(string id) => _requirements.Any(r => r.Type == "QuestRequirementNoParticularIngredient" && r.ItemId == id);
    public bool ForbidsSalts => _requirements.Any(r => r.Type == "QuestRequirementNoSalts");
    public string StateSignature(IReadOnlyDictionary<string, int> used)
    {
        if (_requirements.Count == 0) return string.Empty;
        var parts = _requirements.Where(r => r.Type == "QuestRequirementNeedOneParticularIngredient" || r.Type == "QuestRequirementMainIngredient")
            .Select(r => r.ItemId + ":" + (used.TryGetValue(r.ItemId, out var count) ? count : 0));
        var key = string.Join(";", parts);
        if (_requirements.Any(r => r.Type == "QuestRequirementMainIngredient" || r.Type == "QuestRequirementMaxIngredientCount")) key += "/total=" + used.Sum(p => p.Value);
        if (NoRepeats || MaxIngredientTypes.HasValue) key += "/kinds=" + string.Join(",", used.Where(p => p.Value > 0).Select(p => p.Key).OrderBy(id => id, StringComparer.Ordinal));
        return key;
    }
    public int? MandatoryTier => _requirements.FirstOrDefault(r => r.Type == "QuestRequirementPotionQuality")?.Amount;
    public int? MaxIngredientTypes { get; }
    private int? MaxPieces { get; }
    private bool NoRepeats { get; }
    public int RequiredTier => MandatoryTier ?? 3;
    public bool TierSatisfiesMandatory(int tier) => !MandatoryTier.HasValue || tier == MandatoryTier.Value;
    public IEnumerable<string> RequiredIngredients { get; }
    public string? UnsupportedReason => _requirements.FirstOrDefault(r => !r.Recognized)?.Label;

    public string? InitialViolation(GameSnapshot state, EffectTarget target, bool respectOrder)
    {
        if (respectOrder && state.Order != null && state.Order.DesiredEffectIds.Count > 0 && !state.Order.DesiredEffectIds.Contains(target.EffectId))
            return $"顾客不接受「{target.Name}」。自行配药请点击「取消筛选」。";
        var used = state.Brew!.UsedComponents;
        if (_requirements.Where(r => r.Type == "QuestRequirementPotionQuality").Select(r => r.Amount).Distinct().Count() > 1)
            return "必须条件要求多个互相冲突的精确等级。";
        foreach (var r in _requirements)
        {
            if (r.Type == "QuestRequirementPotionQuality" && state.Order != null &&
                state.Brew.CollectedEffects.Where(id => state.Order.DesiredEffectIds.Contains(id)).GroupBy(id => id).Any(g => g.Count() > r.Amount))
                return "本锅已收集的顾客药效等级高于指定等级，无法还原。";
            if (r.Type == "QuestRequirementNoParticularIngredient" && used.Any(i => i.Id == r.ItemId && i.Count > 0)) return "当前锅已使用禁用材料：" + r.ItemId;
            if (r.Type == "QuestRequirementNoSalts" && used.Any(i => i.Category == "Salt" && i.Count > 0)) return "当前锅已使用盐，违反必须条件。";
            if (r.Type == "QuestRequirementOnlyParticularBase" && state.BaseId != r.ItemId) return "当前基底不符合顾客要求。";
            if (r.Type == "QuestRequirementNoParticularBase" && state.BaseId == r.ItemId) return "当前基底被顾客禁止。";
            if (NoRepeats && used.Any(i => i.IsIngredient && i.Count > 1)) return "当前锅已重复使用材料。";
            if (r.Type == "QuestRequirementMaxIngredients" && used.Count(i => i.IsIngredient && i.Count > 0) > r.Amount) return "当前锅已有材料种类超限。";
            if (r.Type == "QuestRequirementMaxIngredientCount" && used.Where(i => i.IsIngredient).Sum(i => i.Count) > r.Amount) return "当前锅已有材料件数超限。";
        }
        return null;
    }

    public bool MayAdd(IReadOnlyDictionary<string, int> used, string id)
    {
        if (Forbidden(id)) return false;
        bool Present(string key) => used.TryGetValue(key, out var n) && n > 0;
        if (NoRepeats && Present(id)) return false;
        if (!MaxIngredientTypes.HasValue && !MaxPieces.HasValue) return true;
        // Reserve room for required kinds still absent after this addition.
        var missing = RequiredIngredients.Count(key => key != id && !Present(key));
        if (MaxIngredientTypes.HasValue && used.Count(p => p.Value > 0) + (Present(id) ? 0 : 1) + missing > MaxIngredientTypes.Value) return false;
        if (!MaxPieces.HasValue) return true;
        var total = used.Sum(p => p.Value) + 1;
        if (total + missing > MaxPieces.Value) return false;
        foreach (var rule in _requirements)
        {
            if (rule.Type != "QuestRequirementMainIngredient") continue;
            used.TryGetValue(rule.ItemId, out var count);
            if (id == rule.ItemId) count++;
            // Even filling every remaining slot with this ingredient must reach half.
            if (count + (MaxPieces.Value - total) < total - count) return false;
        }
        return true;
    }

    internal string? SkirtViolation(int count)
    {
        if (Forbidden(SearchPolicy.PhantomSkirtId) || RequiredIngredients.Any(id => id != SearchPolicy.PhantomSkirtId) ||
            MaxIngredientTypes < 1 || MaxPieces < count || NoRepeats && count > 1)
            return $"顾客用料要求与使用 {count} 份幻影裙冲突。";
        return null;
    }

    public bool Accepts(SearchRequest request, IEnumerable<RecipeStep> steps, int tier)
    {
        if (!request.AcceptsSkirts(steps)) return false;
        if (request.Compound != null && (request.Compound.Goals.Count == 0 ||
            request.Compound.Goals[0].Tier != tier || !request.Compound.Matches(request, steps))) return false;
        if (RequiresExtra && request.Compound == null) return false;
        if (UnsupportedReason != null || !TierSatisfiesMandatory(tier) ||
            InitialViolation(request.Snapshot, request.Target, request.RespectOrder) != null) return false;
        if (_requirements.Count == 0) return true;
        var used = request.Snapshot.Brew!.UsedComponents.Where(i => i.IsIngredient).ToDictionary(i => i.Id, i => i.Count);
        foreach (var step in steps)
        {
            if (step.Action == RecipeAction.Salt && ForbidsSalts) return false;
            if (step.Action != RecipeAction.Ingredient) continue;
            if (!MayAdd(used, step.IngredientId)) return false;
            used.TryGetValue(step.IngredientId, out var n);
            used[step.IngredientId] = n + 1;
        }
        return TerminalMaterialsSatisfied(used);
    }

    public bool TerminalMaterialsSatisfied(IReadOnlyDictionary<string, int> used)
    {
        var total = used.Sum(p => p.Value);
        if (total > MaxPieces || used.Count(p => p.Value > 0) > MaxIngredientTypes ||
            used.Any(p => p.Value > 0 && (Forbidden(p.Key) || NoRepeats && p.Value > 1))) return false;
        foreach (var r in _requirements)
        {
            used.TryGetValue(r.ItemId, out var count);
            if (r.Type == "QuestRequirementNeedOneParticularIngredient" && count < 1) return false;
            if (r.Type == "QuestRequirementMainIngredient" && (count < 1 || count * 2 < total)) return false;
        }
        return true;
    }
}
