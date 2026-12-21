using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PotionCraftInventorySolver.Integrations;

internal static class MaterialCostText
{
    public const string Prefix = "材料成本：";
    private static readonly Regex OwnLine = new Regex(@"(^|\r?\n)材料成本：[^\r\n]*", RegexOptions.CultureInvariant);
    public static string RefreshOwn(string? value, double cost)
    {
        var clean = OwnLine.Replace(value ?? "", "").TrimEnd();
        return clean + (clean.Length == 0 ? "" : "\n") + Prefix + Math.Max(0, cost).ToString("0.##", CultureInfo.InvariantCulture) + " 金币";
    }
}
