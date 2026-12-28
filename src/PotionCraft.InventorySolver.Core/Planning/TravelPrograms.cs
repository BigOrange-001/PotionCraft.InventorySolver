using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

// The vector is a lookup key in open space. Only simulated strokes from the
// current state may produce search nodes. No saved position or health is used.
internal sealed class TravelPrograms
{
    internal sealed class Program
    {
        internal readonly Point2 Delta;
        internal readonly (string Id, float Grind)[] Steps;
        internal Program(Point2 delta, (string, float)[] steps) { Delta = delta; Steps = steps; }
    }

    internal static readonly Lazy<TravelPrograms> Shared = new(() => new TravelPrograms());
    private readonly List<Program>[] _bins = Enumerable.Range(0, 72).Select(_ => new List<Program>()).ToArray();
    internal IEnumerable<Program> All => _bins.SelectMany(x => x);

    private static int Heading(Point2 point) => ((int)Math.Round(Math.Atan2(point.Y, point.X) * 36 / Math.PI) + 72) % 72;

    private TravelPrograms()
    {
        using var stream = typeof(TravelPrograms).Assembly.GetManifestResourceStream("Travel.Displacements.tsv");
        if (stream == null) return;
        using var reader = new StreamReader(stream);
        var ids = new Dictionary<string, string>();
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            var end = new Point2(float.Parse(fields[0], CultureInfo.InvariantCulture),
                                 float.Parse(fields[1], CultureInfo.InvariantCulture));
            var steps = fields[2].Split(',').Select(s =>
            {
                int i = s.LastIndexOf(':');
                var key = s.Substring(0, i);
                if (!ids.TryGetValue(key, out var id)) ids[key] = id = key;
                return (id, int.Parse(s.Substring(i + 1), CultureInfo.InvariantCulture) / 16f);
            }).ToArray();
            _bins[Heading(end)].Add(new Program(end, steps));
        }
    }

    // Include partial approaches. They can end before a dangerous crossing
    // or leave the final ingredient free for a continuous fit.
    internal IEnumerable<Program> Near(Point2 delta, int room, double limit, int variant, Func<string, double> price)
    {
        var heading = Heading(delta);
        var range = delta.Length;
        if (range < 9 || room < 2) yield break;
        var aim = delta * Math.Min(1, 55 / range);
        var best = new List<(double Score, Program Move)>();
        var weight = 2.3 + .65 * (variant % 4);
        for (int j = -1; j <= 1; ++j)
        foreach (var p in _bins[(heading + 72 + j) % 72])
        {
            if (p.Steps.Length > room || p.Delta.Length > range + 2.5f ||
                p.Delta.Length < Math.Min(28, range * .52f)) continue;
            double paid = 0;
            foreach (var step in p.Steps)
            {
                paid += price(step.Id);
                if (paid > limit) break;
            }
            if (!double.IsFinite(paid) || paid > limit) continue;
            best.Add((paid + weight * aim.DistanceTo(p.Delta), p));
        }
        best.Sort((a, b) => a.Score.CompareTo(b.Score));
        for (int i = 0; i < Math.Min(8, best.Count); ++i)
            yield return best[i].Move;
    }
}
