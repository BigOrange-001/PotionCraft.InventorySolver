using System;
using PotionCraftInventorySolver.Core.Planning;

namespace PotionCraftInventorySolver.Core.Presentation;

public static class PanelStatus
{
    // Complete text for the single wrapped status viewport. No ellipsis, character budget
    // or duplicate copy in the recipe list; long explanations remain scrollable in UGUI.
    public static string Format(SolverStatus status, string detail)
    {
        var title = status switch
        {
            SolverStatus.Calculating => "计算中",
            SolverStatus.Tier3PlanReady => "三级方案已就绪 · 待执行",
            SolverStatus.OrderPlanReady => "订单等级方案已就绪",
            SolverStatus.Tier3Reached => "三级达成",
            SolverStatus.BudgetExhaustedFallback => "已找到保底方案 · 可继续搜索",
            SolverStatus.BudgetExhausted => "本轮预算耗尽 · 尚无方案",
            SolverStatus.KnownImpossible => "已知无解（已证明的约束范围）",
            SolverStatus.Stale => "状态已变化 · 需重新计算",
            SolverStatus.Unavailable => "数据不可用",
            SolverStatus.Unsupported => "当前动作边界",
            SolverStatus.Cancelled => "搜索已取消",
            _ => "尚未计算"
        };
        if (detail.Length == 0) return title;
        return detail.StartsWith(title, StringComparison.Ordinal) ? detail : title + " · " + detail;
    }
}
