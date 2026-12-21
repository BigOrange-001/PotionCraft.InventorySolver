namespace PotionCraftInventorySolver.Core.Model;

public static class CustomerRequirementMapper
{
    public static RequirementSnapshot Map(string type, bool mandatory, string item, int amount, string name)
    {
        if (type == "QuestRequirementNoDuplicateIngredients" || type == "QuestRequirementUniqueIngredients")
            type = "QuestRequirementNoRepeatIngredients";
        if (type == "QuestRequirementAdditionalEffects") type = "QuestRequirementsAdditionalEffects";
        string basis = item switch { "Water" => "水", "Oil" => "油", "Wine" => "酒", _ => item };
        string? label = type switch
        {
            "QuestRequirementNoParticularIngredient" when item.Length > 0 => "禁用" + name,
            "QuestRequirementNeedOneParticularIngredient" when item.Length > 0 => "须含" + name,
            "QuestRequirementMainIngredient" when item.Length > 0 => name + "占至少一半",
            "QuestRequirementMaxIngredients" when amount > 0 => amount == 1 ? "只用一种材料" : $"最多{amount}种材料",
            "QuestRequirementMaxIngredientCount" when amount > 0 => $"最多{amount}件材料",
            "QuestRequirementNoRepeatIngredients" => "每种材料限一件",
            "QuestRequirementOnlyParticularBase" when item.Length > 0 => "仅用" + basis + "基底",
            "QuestRequirementNoParticularBase" when item.Length > 0 => "禁用" + basis + "基底",
            "QuestRequirementNoSalts" => "禁用盐",
            "QuestRequirementPotionQuality" when amount >= 1 && amount <= 3 => $"指定{amount}级",
            "QuestRequirementsAdditionalEffects" => item.Length == 0 ? "自动顺路补一个兼容副效" : "额外药效 " + item,
            _ => null
        };
        return new RequirementSnapshot(type, label ?? "未识别条件 " + type, mandatory, label != null, item, amount);
    }
}
