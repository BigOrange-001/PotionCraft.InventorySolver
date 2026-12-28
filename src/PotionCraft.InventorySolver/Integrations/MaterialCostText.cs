using System;
using PotionCraftInventorySolver.Core.Planning;
using System.Text.RegularExpressions;

namespace PotionCraftInventorySolver.Integrations;

internal static class MaterialCostText
{
    public const string Prefix = "材料成本：";
    private static readonly Regex OwnLine = new Regex(@"(^|\r?\n)材料成本：[^\r\n]*", RegexOptions.CultureInvariant);
    public static string RefreshOwn(string? value, double cost, bool useV3 = false)
    {
        var clean = OwnLine.Replace(value ?? "", "").TrimEnd();
        return clean + (clean.Length == 0 ? "" : "\n") + Prefix + (useV3 ? "V3 " : "") +
            RecipePricing.Number(Math.Max(0, cost), useV3) + " " + RecipePricing.Unit(useV3);
    }
}
