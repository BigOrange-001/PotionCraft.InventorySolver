using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

// Generate material programs from native curves only. No recipe files, target
// effects or external records enter the displacement search.
internal static class TravelBuilder
{
    private sealed record Move(string Id, int Tick, double Price, Polyline Path);
    private sealed record Link(Link? Before, Move? Last, Point2 End, double Price, int Count)
    {
        internal IEnumerable<Move> Moves()
        {
            for (var p = this; p?.Last != null; p = p.Before) yield return p.Last;
        }
    }
    private static IEnumerable<Move> Ingredients(SearchRequest source)
    {
        var entries = source.Snapshot.Inventory.ToDictionary(i => i.Id);
        foreach (var d in source.World.Ingredients.Where(d => !d.IsTeleportation).OrderBy(d => d.Id, StringComparer.Ordinal))
        {
            var profile = IngredientPathProfile.For(d, 100);
            for (int i = 0; i <= 16; ++i)
                yield return new Move(d.Id, i, entries[d.Id].BasePrice, profile.AtGrind(i / 16f));
        }
    }
    private static List<Link> Sector(Move[] actions, int sector)
    {
        var axis = new Point2(1, 0).Rotate(sector * 5);
        float Forward(Point2 p) => Point2.Dot(axis, p);
        float Across(Point2 p) => Point2.Cross(axis, p);
        var ranked = actions.Where(m => Forward(m.Path.End) > 1)
            .OrderBy(m => m.Price / Forward(m.Path.End)).ToArray();
        var floor = ranked[0].Price / Forward(ranked[0].Path.End);
        var moves = ranked.GroupBy(m => m.Id).Take(16).SelectMany(g =>
            g.GroupBy(m => (int)Math.Round(Across(m.Path.End) * 1.5)).Select(bin => bin.First()).Take(5)).ToArray();
        var picks = new List<Link>();
        // Solve in the requested frame. A bend in the cheap first ingredient
        // may be paid back several purchases later. Keep lateral errors alive.
        var front = new[] { new Link(null, null, new Point2(), 0, 0) };
        for (int depth = 1; depth <= 14 && front.Length > 0; depth++)
        {
            var cells = new Dictionary<(int, int), Link>();
            foreach (var head in front)
            foreach (var m in moves)
            {
                var at = head.End + m.Path.End;
                float x = Forward(at), y = Across(at);
                var cost = head.Price + m.Price;
                if (x > 64 || Math.Abs(y) > 12 || cost > 1.55 * floor * x + 8) continue;
                var key = ((int)Math.Round(x * 2), (int)Math.Round(y * 2));
                if (cells.TryGetValue(key, out var prev) && prev.Price - floor * Forward(prev.End) <= cost - floor * x) continue;
                cells[key] = new Link(head, m, at, cost, depth);
            }
            front = cells.Values.ToArray();
            if (depth > 1)
                picks.AddRange(front.Where(p => p.End.Length >= 10 && Math.Abs(Across(p.End)) < 2.9 &&
                    p.Price <= 1.42 * floor * Forward(p.End)));
        }
        var result = new List<Link>();
        for (int length = 10; length <= 60; length += 2)
        {
            var goal = axis * length;
            var near = picks.Where(p => p.End.DistanceTo(goal) <= Math.Max(1.7, length * .055))
                .OrderBy(p => p.Price + 2.1 * floor * p.End.DistanceTo(goal)).ToList();
            var families = new HashSet<string>();
            foreach (var p in near)
            {
                var signature = string.Join("/", p.Moves().Select(m => m.Id).Order(StringComparer.Ordinal));
                if (!families.Add(signature)) continue;
                result.Add(p);
                if (families.Count == 7) break;
            }
        }
        return result;
    }

    // A free-space displacement is a proposal only. Require a witness for
    // the entire ordered program on at least one real map, with no reset.
    private sealed class Field
    {
        private readonly WorldSnapshot _world;
        private readonly BrewingSimulator _sim;
        private readonly Point2[] _starts;
        internal Field(SearchRequest request)
        {
            _world = request.World;
            _sim = new BrewingSimulator(_world.Map, _world.Physics, allowVortex:true, useAtlas:false);
            _starts = new[] { _world.BasePosition }.Concat(request.Snapshot.Targets.Select(t => t.Position)).ToArray();
        }
        internal bool CanTravel(Move[] moves, Point2 displacement)
        {
            foreach (var from in _starts)
            {
                if (!_sim.InitialPositionAllowed(from + displacement)) continue;
                var at = from;
                float hp = 1;
                bool alive = true;
                foreach (var move in moves)
                {
                    var stroke = RecipeReplay.Stir(_world.Physics, _sim, at, move.Path, _world.BaseAngle, hp, null);
                    if (!stroke.Success || stroke.Minimum < .015f) { alive = false; break; }
                    at = stroke.EndPosition;
                    hp = stroke.Health;
                }
                if (alive && (at - from).DistanceTo(displacement) < .03f) return true;
            }
            return false;
        }
    }

    private static SearchRequest[] Bases(string directory) =>
        new[] { "Water", "Oil", "Wine" }.Select(map =>
            WorldData.Load(directory, map, "Healing", 3, "full", OptimizationMode.CostFirst, true)).ToArray();

    internal static void Verify(string directory)
    {
        var bases = Bases(directory);
        var actions = Ingredients(bases[0]).ToDictionary(m => (m.Id, m.Tick));
        var programs = TravelPrograms.Shared.Value.All.ToArray();
        if (programs.Length == 0) throw new InvalidDataException("Missing travel programs.");
        using var fields = new ThreadLocal<Field[]>(() => bases.Select(b => new Field(b)).ToArray());
        Parallel.ForEach(programs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, program =>
        {
            var steps = program.Steps.Select(s => actions[(s.Id, (int)Math.Round(s.Grind * 16))]).ToArray();
            var end = steps.Aggregate(new Point2(), (p, m) => p + m.Path.End);
            if (steps.Length < 2 || end.Length < 10 || end.DistanceTo(program.Delta) > .0001f ||
                !fields.Value!.Any(f => f.CanTravel(steps, end)))
                throw new InvalidDataException("Invalid displacement or no surviving map translation.");
        });
        Console.WriteLine($"PASS {programs.Length} long programs, verified endpoints and physical strokes");
    }

    internal static void Run(string directory, string output)
    {
        var bases = Bases(directory);
        var moves = Ingredients(bases[0]).ToArray();
        var programs = new string[72][];
        using var fields = new ThreadLocal<Field[]>(() => bases.Select(b => new Field(b)).ToArray());
        Parallel.For(0, 72, new ParallelOptions { MaxDegreeOfParallelism = 6 }, sector =>
        {
            var rows = new List<string>();
            foreach (var link in Sector(moves, sector).DistinctBy(l => (l.End, l.Price)))
            {
                var parts = link.Moves().Reverse().ToArray();
                if (!fields.Value!.Any(f => f.CanTravel(parts, link.End)))
                {
                    Array.Reverse(parts);
                    if (!fields.Value!.Any(f => f.CanTravel(parts, link.End))) continue;
                }
                var displacement = parts.Aggregate(new Point2(), (end, m) => end + m.Path.End);
                var steps = string.Join(",", parts.Select(m => m.Id + ":" + m.Tick));
                rows.Add(FormattableString.Invariant($"{displacement.X:R}\t{displacement.Y:R}\t{steps}"));
            }
            programs[sector] = rows.ToArray();
            Console.WriteLine($"{sector} {rows.Count}");
        });
        var all = programs.SelectMany(a => a).Distinct().ToArray();
        File.WriteAllLines(output, all);
        Console.WriteLine($"Travel programs {all.Length}");
    }
}
