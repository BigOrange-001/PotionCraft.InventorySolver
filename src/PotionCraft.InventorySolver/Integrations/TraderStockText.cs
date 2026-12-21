using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PotionCraftInventorySolver.Integrations;

internal static class TraderStockText
{
    public const string Prefix = "仓库现有：";
    private static readonly Regex OwnLine = new Regex(@"(^|\r?\n)仓库现有：[^\r\n]*", RegexOptions.CultureInvariant);
    public static bool HasStockText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (var marker in new[] { "仓库现有", "背包现有", "库存现有", "仓库数量", "已拥有", "In inventory", "Owned:" })
            if (value!.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }
    public static string RefreshOwn(string? value, int count)
    {
        var clean = OwnLine.Replace(value ?? "", "").TrimEnd();
        return clean + (clean.Length == 0 ? "" : "\n") + Prefix + Math.Max(0, count).ToString(CultureInfo.InvariantCulture);
    }
}
