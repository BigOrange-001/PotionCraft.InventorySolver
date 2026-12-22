using System;
using System.Collections.Generic;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Simulation;

public readonly struct CurveKey
{
    public CurveKey(float time, float value, float incoming = 0, float outgoing = 0, float inWeight = 1f / 3, float outWeight = 1f / 3, int weighted = 0)
    { Time = time; Value = value; InTangent = incoming; OutTangent = outgoing; InWeight = inWeight; OutWeight = outWeight; Weighted = weighted; }
    public float Time { get; }
    public float Value { get; }
    public float InTangent { get; }
    public float OutTangent { get; }
    public float InWeight { get; }
    public float OutWeight { get; }
    public int Weighted { get; }
}

public sealed class CurveModel
{
    private readonly CurveKey[] _keys;
    public CurveModel(IEnumerable<CurveKey> keys, int preWrap = 8, int postWrap = 8)
    { _keys = keys.OrderBy(k => k.Time).ToArray(); PreWrap = preWrap; PostWrap = postWrap; }
    public int PreWrap { get; }
    public int PostWrap { get; }
    public IReadOnlyList<float> CriticalTimes(float minimum, float maximum)
    {
        var result = new List<float> { minimum, maximum };
        for (var i = 1; i < _keys.Length; i++)
        {
            var left = _keys[i - 1]; var right = _keys[i]; var dt = right.Time - left.Time;
            if (dt <= 0 || right.Time < minimum || left.Time > maximum) continue;
            void Include(float time) { if (time >= minimum && time <= maximum) result.Add(time); }
            Include(left.Time); Include(right.Time);
            if (float.IsInfinity(left.OutTangent) || float.IsInfinity(right.InTangent))
            { Include(Math.Max(left.Time, right.Time - dt * 0.000001f)); continue; }
            var w0 = (left.Weighted & 2) != 0 ? left.OutWeight : 1f / 3;
            var w1 = (right.Weighted & 1) != 0 ? right.InWeight : 1f / 3;
            var p0 = left.Value; var p1 = p0 + left.OutTangent * dt * w0;
            var p3 = right.Value; var p2 = p3 - right.InTangent * dt * w1;
            var a = -p0 + 3 * p1 - 3 * p2 + p3; var b = 2 * (p0 - 2 * p1 + p2); var c = p1 - p0;
            void Root(double u)
            {
                if (u <= 0 || u >= 1) return;
                var s = 1 - u;
                Include(left.Time + dt * (float)(3 * s * s * u * w0 + 3 * s * u * u * (1 - w1) + u * u * u));
            }
            if (Math.Abs(a) < 1e-10) { if (Math.Abs(b) > 1e-10) Root(-c / b); }
            else
            {
                var discriminant = (double)b * b - 4d * a * c;
                if (discriminant >= 0) { var d = Math.Sqrt(discriminant); Root((-b + d) / (2 * a)); Root((-b - d) / (2 * a)); }
            }
        }
        return result;
    }
    public (float Minimum, float Maximum) ValueRange(float minimum, float maximum)
    {
        var lo = float.PositiveInfinity; var hi = float.NegativeInfinity;
        foreach (var time in CriticalTimes(minimum, maximum)) { var value = Evaluate(time); lo = Math.Min(lo, value); hi = Math.Max(hi, value); }
        return (lo, hi);
    }
    public float Evaluate(float t)
    {
        if (_keys.Length == 0) return 0;
        if (_keys.Length == 1) return _keys[0].Value;
        var first = _keys[0].Time; var last = _keys[_keys.Length - 1].Time;
        if (t < first || t > last)
        {
            var wrap = t < first ? PreWrap : PostWrap; var length = last - first;
            if (length > 0 && (wrap == 2 || wrap == 4))
            {
                var period = wrap == 4 ? length * 2 : length;
                var p = ((t - first) % period + period) % period;
                t = first + (wrap == 4 && p > length ? period - p : p);
            }
            else return t < first ? _keys[0].Value : _keys[_keys.Length - 1].Value;
        }
        for (var i = 1; i < _keys.Length; i++)
        {
            var right = _keys[i]; if (t > right.Time) continue;
            var left = _keys[i - 1]; var dt = right.Time - left.Time;
            if (dt <= 0) return right.Value;
            if (t >= right.Time) return right.Value;
            if (float.IsInfinity(left.OutTangent) || float.IsInfinity(right.InTangent)) return left.Value;
            // A flat segment must stay exactly flat. Summing rounded
            // Hermite basis weights can otherwise lose a whole grade.
            if (left.Value==right.Value && left.OutTangent==0 && right.InTangent==0)
                return left.Value;
            var x = (t - left.Time) / dt;
            if ((left.Weighted & 2) == 0 && (right.Weighted & 1) == 0)
            {
                var x2 = x * x; var x3 = x2 * x;
                return (2 * x3 - 3 * x2 + 1) * left.Value + (x3 - 2 * x2 + x) * dt * left.OutTangent +
                    (-2 * x3 + 3 * x2) * right.Value + (x3 - x2) * dt * right.InTangent;
            }
            var w0 = (left.Weighted & 2) != 0 ? left.OutWeight : 1f / 3;
            var w1 = (right.Weighted & 1) != 0 ? right.InWeight : 1f / 3;
            // Weighted tangent curves are parametric cubics; invert their time component.
            double lo = 0, hi = 1, u = x;
            for (var n = 0; n < 28; n++)
            {
                var s = 1 - u; var bx = 3 * s * s * u * w0 + 3 * s * u * u * (1 - w1) + u * u * u;
                if (bx < x) lo = u; else hi = u;
                u = (lo + hi) * 0.5;
            }
            var one = 1 - u;
            return (float)(one * one * one * left.Value + 3 * one * one * u * (left.Value + left.OutTangent * dt * w0) +
                3 * one * u * u * (right.Value - right.InTangent * dt * w1) + u * u * u * right.Value);
        }
        return _keys[_keys.Length - 1].Value;
    }
}

public sealed class TierRules
{
    public TierRules(CurveModel distance, CurveModel angle, float middle) { Distance = distance; Angle = angle; Middle = middle; }
    public CurveModel Distance { get; }
    public CurveModel Angle { get; }
    public float Middle { get; }
    public static float DeltaAngle(float a, float b)
    { var difference = ((b - a) % 360 + 360) % 360; return difference > 180 ? difference - 360 : difference; }
    public float RawPower(float distance, float angle) => Distance.Evaluate(distance) + Angle.Evaluate(Math.Abs(angle));
    public int Tier(float distance, float angle, float contactRadius)
    {
        if (distance > contactRadius) return 0;
        var power = Math.Max(0, Math.Min(1, RawPower(distance, angle)));
        return power < Middle ? 1 : power == 1 ? 3 : 2;
    }
}
