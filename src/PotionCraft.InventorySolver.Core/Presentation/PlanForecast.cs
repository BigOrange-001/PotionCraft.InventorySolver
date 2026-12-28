using PotionCraftInventorySolver.Core.Planning;

namespace PotionCraftInventorySolver.Core.Presentation;

public static class PlanForecast
{
    public static string Grade(RecipePlan plan, string effectName) => (plan.IsFallback ? "保底方案：" : "预计成品：") +
        effectName + " " + PlanSummary.Grade(plan.PredictedTier) + " 级";
    public static string Cost(RecipePlan plan, bool useV3 = false)
    {
        var cost = plan.MaterialCost;
        var label = useV3 ? "V3 " : "成本 ";
        return cost == null ? label + "—" : label + (cost.Complete ? "" : "暂估 ") +
            RecipePricing.Number(cost.Total, useV3) + " " + RecipePricing.Unit(useV3);
    }
    public static string Detail(RecipePlan plan, bool useV3 = false) => plan.MaterialCost == null ? "" :
        "已耗 " + RecipePricing.Number(plan.MaterialCost.AlreadyUsed, useV3) +
        " + 新增 " + RecipePricing.Number(plan.MaterialCost.Added, useV3) + " " + RecipePricing.Unit(useV3);
}
