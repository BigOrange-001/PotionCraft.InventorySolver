using System.Globalization;
using PotionCraftInventorySolver.Core.Planning;

namespace PotionCraftInventorySolver.Core.Presentation;

public static class PlanForecast
{
    public static string Grade(RecipePlan plan, string effectName) => (plan.IsFallback ? "保底方案：" : "预计成品：") +
        effectName + " " + PlanSummary.Grade(plan.PredictedTier) + " 级";
    public static string Cost(RecipePlan plan) => plan.MaterialCost == null ? "成本：—" :
        "成本：" + (plan.MaterialCost.Complete ? "约 " : "暂估 ") + plan.MaterialCost.Total.ToString("0.#", CultureInfo.InvariantCulture) + " 金币";
    public static string Detail(RecipePlan plan) => plan.MaterialCost == null ? "" :
        "已耗 " + plan.MaterialCost.AlreadyUsed.ToString("0.#", CultureInfo.InvariantCulture) +
        " + 新增 " + plan.MaterialCost.Added.ToString("0.#", CultureInfo.InvariantCulture) + " 金币";
}
