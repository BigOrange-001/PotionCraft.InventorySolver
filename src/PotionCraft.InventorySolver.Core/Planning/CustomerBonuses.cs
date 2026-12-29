using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static class CustomerBonuses
{
    public static string Key(RequirementSnapshot r) => r.Type + ":" + r.ItemId + ":" + r.Amount;
    public static bool Supported(RequirementSnapshot r) => r.Recognized &&
        (r.Type == "QuestRequirementNoParticularIngredient" || r.Type == "QuestRequirementNeedOneParticularIngredient" ||
         r.Type == "QuestRequirementMainIngredient" || r.Type == "QuestRequirementMaxIngredients" ||
         r.Type == "QuestRequirementNoRepeatIngredients" || r.Type == "QuestRequirementMaxIngredientCount" || r.Type == "QuestRequirementOnlyParticularBase" ||
         r.Type == "QuestRequirementNoParticularBase" || r.Type == "QuestRequirementNoSalts" ||
         r.Type == "QuestRequirementsAdditionalEffects" || r.Type == "QuestRequirementPotionQuality");
    public static IReadOnlyList<string> Defaults(CustomerOrder? order) => Frozen.Copy(order == null ?
        Array.Empty<string>() : order.Requirements.Where(r => !r.Mandatory && Supported(r)).Select(Key));
    public static SearchRequest Apply(SearchRequest request)
    {
        var state = request.PricingSnapshot; var order = state.Order;
        if (!request.RespectOrder || order == null || request.SelectedBonuses.Count == 0) return request;
        var keys = new HashSet<string>(request.SelectedBonuses, StringComparer.Ordinal);
        if (!order.Requirements.Any(r => !r.Mandatory && Supported(r) && keys.Contains(Key(r)))) return request;
        var effective = new CustomerOrder(order.Id, order.DesiredEffectIds, order.Requirements.Select(r =>
            new RequirementSnapshot(r.Type, r.Label, r.Mandatory || Supported(r) && keys.Contains(Key(r)), r.Recognized, r.ItemId, r.Amount)));
        var snapshot = new GameSnapshot(state.Sequence, state.Availability, state.Message, state.BaseId, state.BaseName,
            effective, state.Brew, state.Inventory, state.Targets);
        return new SearchRequest(request.World, snapshot, request.Target, request.ContactRadius, request.RemainingPath,
            request.RotatePathOnPour, request.RespectOrder, request.Revision + "/bonus", request.AllowRotationSalts,
            request.AllowVortex, request.PendingSegments, request.Optimization, maxTargetTier: request.MaxTargetTier, compound: request.Compound,
            safeOnly: request.SafeOnly, rainbowCap: request.RainbowCap, exactSkirts: request.ExactSkirts);
    }
}
