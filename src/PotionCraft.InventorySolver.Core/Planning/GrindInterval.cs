using System;
using System.Globalization;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed class GrindInterval
{
    public GrindInterval(float minimum, float maximum)
    {
        if (float.IsNaN(minimum) || float.IsNaN(maximum) || minimum < 0 || maximum > 1 || minimum > maximum) throw new ArgumentOutOfRangeException(nameof(minimum));
        Minimum = minimum; Maximum = maximum;
    }
    public float Minimum { get; }
    public float Maximum { get; }
    public float Width => Maximum - Minimum;
    public bool IncludesHardStop => Minimum == 0 || Maximum == 1;
    public bool IsNarrow => !IncludesHardStop && Width < 0.01f - 0.000001f;
    public bool PreferFullyGround => Maximum == 1 && Minimum >= 0.98f;
    public bool PreferUnground => Minimum == 0 && Maximum <= 0.02f;
    public string Describe()
    {
        string P(float value) => (value * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";
        if (PreferFullyGround) return "完全研磨（100%）";
        if (PreferUnground) return "直接投入（不研磨）";
        var text = Maximum >= 1 ? "至少研磨 " + P(Minimum) + "（≥ " + P(Minimum) + "）" : Minimum <= 0 ?
            "最多研磨 " + P(Maximum) + "（≤ " + P(Maximum) + "）" : "研磨 " + P(Minimum) + " ~ " + P(Maximum);
        return IsNarrow ? text + " · 极窄容错" : text;
    }
    public string DescribeShort()
    {
        string P(float value) => (value * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";
        if (PreferFullyGround) return "完全研磨 100%";
        if (PreferUnground) return "直接投入";
        var text = Maximum >= 1 ? "≥" + P(Minimum) : Minimum <= 0 ? "≤" + P(Maximum) : P(Minimum) + "~" + P(Maximum);
        return IsNarrow ? text + "（极窄）" : text;
    }
}

// One joint Cartesian product, not independent single-step experiments. The envelope bounds
// all terminal positions for that product; Unity re-evaluates both full curve ranges before publish.
public sealed class GrindCertificate
{
    public GrindCertificate(float distanceMinimum, float distanceMaximum, float angleMinimum, float angleMaximum,
        float bottleneckWidth, float conservativeHealth, bool envelopeProved, float? operationalWidth = null)
    {
        DistanceMinimum = distanceMinimum; DistanceMaximum = distanceMaximum; AngleMinimum = angleMinimum; AngleMaximum = angleMaximum;
        BottleneckWidth = bottleneckWidth; ConservativeHealth = conservativeHealth; EnvelopeProved = envelopeProved;
        OperationalWidth = operationalWidth ?? bottleneckWidth;
    }
    public float DistanceMinimum { get; }
    public float DistanceMaximum { get; }
    public float AngleMinimum { get; }
    public float AngleMaximum { get; }
    public float BottleneckWidth { get; }
    public float ConservativeHealth { get; }
    public bool EnvelopeProved { get; }
    public float OperationalWidth { get; }
    public bool HasNarrowStep => OperationalWidth < 0.01f - 0.000001f;
    // A total scalar order: accepting one extra ingredient for a much wider range is allowed;
    // needle solutions remain available as diagnostics when this finite search found no wider one.
    public float DifficultyPenalty => HasNarrowStep ? 100 : OperationalWidth < 0.03f ? (0.03f - OperationalWidth) * 40 : 0;
    internal GrindCertificate ForSteps(System.Collections.Generic.IReadOnlyList<RecipeStep> steps)
    {
        var width = 1f; var found = false;
        foreach (var step in steps) if (step.GrindInterval is { } interval)
        { found = true; if (!interval.IncludesHardStop) width = Math.Min(width, interval.Width); }
        return new GrindCertificate(DistanceMinimum, DistanceMaximum, AngleMinimum, AngleMaximum, BottleneckWidth,
            ConservativeHealth, EnvelopeProved, found ? width : OperationalWidth);
    }
}
