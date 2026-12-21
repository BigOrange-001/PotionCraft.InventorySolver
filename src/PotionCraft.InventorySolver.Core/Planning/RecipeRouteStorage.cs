using System;
using System.IO;
using System.Linq;
using System.Text;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class RecipeRouteLibrary
{
    private const string FileSignature = "PotionCraft.InventorySolver.Routes";
    private const int FileVersion = 1;
    private const int MaximumFileRoutes = 131072;

    // Snapshot file order without lookup, dominance filtering, or adaptive route joining.
    public sealed class StoredRoute
    {
        internal StoredRoute(string baseId, string effect, int tier, bool rotate, RecipeStep[] steps)
        { BaseId = baseId; Effect = effect; Tier = tier; Rotate = rotate; Steps = Array.AsReadOnly(steps); }
        public string BaseId { get; }
        public string Effect { get; }
        public int Tier { get; }
        public bool Rotate { get; }
        public System.Collections.Generic.IReadOnlyList<RecipeStep> Steps { get; }
    }

    public StoredRoute[] SnapshotRoutes()
    {
        lock (_sync) return _targets.Values.SelectMany(t => t.Routes)
            .Select(r => new StoredRoute(r.BaseId, r.Effect, r.Tier, r.RotateOnPour, r.Steps)).ToArray();
    }

    public RecipeRouteLibrary SelectRows(Func<int, bool> keep)
    {
        var result = new RecipeRouteLibrary();
        Route[] rows;
        lock (_sync) rows = _targets.Values.SelectMany(t => t.Routes).ToArray();
        for (int i = 0; i < rows.Length; ++i)
            if (keep(i) && !result.Insert(rows[i])) throw new InvalidDataException("Route subset lost a row.");
        return result;
    }

    public void Write(Stream stream)
    {
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        Route[] routes;
        lock (_sync) routes = _targets.Values.SelectMany(t => t.Routes).ToArray();
        writer.Write(FileSignature);
        writer.Write(FileVersion);
        writer.Write(routes.Length);
        foreach (var route in routes)
        {
            writer.Write(route.BaseId); writer.Write(route.Effect);
            WritePoint(writer, route.Start); writer.Write(route.Angle);
            writer.Write(route.Tier); writer.Write(route.RotateOnPour);
            writer.Write(route.Cost); writer.Write(route.Minimum);
            writer.Write(route.Steps.Length);
            foreach (var step in route.Steps)
            {
                writer.Write((byte)step.Action); writer.Write(step.IngredientId);
                writer.Write(step.Name); writer.Write(step.Instruction);
                WritePoint(writer, step.ExpectedPosition!.Value); writer.Write(step.ExpectedAngle);
                writer.Write(step.GrindFraction); writer.Write(step.TravelDistance);
                writer.Write(step.StirToEnd); writer.Write(step.MinimumGrind);
                writer.Write(step.IsTeleportation); writer.Write(step.Amount); writer.Write(step.TargetHeat);
                writer.Write(step.ExpectedRemainingPathLength ?? 0);
                writer.Write(step.PositionTolerance); writer.Write(step.AdaptiveStir); writer.Write(step.QueueOnly);
            }
        }
    }

    public static RecipeRouteLibrary Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadString() != FileSignature || reader.ReadInt32() != FileVersion)
            throw new InvalidDataException("Unrecognized recipe route file.");
        var count = reader.ReadInt32();
        if (count < 0 || count > MaximumFileRoutes) throw new InvalidDataException("Invalid recipe route count.");
        var routes = new RecipeRouteLibrary();
        for (var i = 0; i < count; i++)
        {
            var baseId = reader.ReadString();
            var effect = reader.ReadString();
            var start = ReadPoint(reader);
            var angle = ReadFinite(reader);
            var tier = reader.ReadInt32();
            var rotate = reader.ReadBoolean();
            var cost = reader.ReadDouble();
            var minimum = ReadFinite(reader);
            var stepCount = reader.ReadInt32();
            if (tier < 1 || tier > 3 || stepCount < 1 || stepCount > MaximumSteps ||
                double.IsNaN(cost) || double.IsInfinity(cost) || cost < 0 || minimum <= 0 || minimum > 1.0001f)
                throw new InvalidDataException("Invalid recipe route header.");
            var steps = new RecipeStep[stepCount];
            for (var s = 0; s < stepCount; s++)
            {
                var action = (RecipeAction)reader.ReadByte();
                var id = reader.ReadString();
                var name = reader.ReadString();
                var instruction = reader.ReadString();
                var position = ReadPoint(reader);
                var expectedAngle = ReadFinite(reader);
                var grind = ReadFinite(reader);
                var travel = ReadFinite(reader);
                var stirToEnd = reader.ReadBoolean();
                var minimumGrind = reader.ReadBoolean();
                var teleportation = reader.ReadBoolean();
                var amount = reader.ReadInt32();
                var heat = ReadFinite(reader);
                var remaining = ReadFinite(reader);
                var tolerance = ReadFinite(reader);
                var adaptive = reader.ReadBoolean();
                var queued = reader.ReadBoolean();
                if (action > RecipeAction.VortexPulse || (action == RecipeAction.Collect) != (s == stepCount - 1) ||
                    grind < 0 || grind > 1 || travel < 0 || remaining < 0 || heat < 0 || heat > 1 ||
                    action == RecipeAction.Salt && (amount < 1 || amount > 1000000))
                    throw new InvalidDataException("Invalid action in recipe route.");
                steps[s] = new RecipeStep(id, name, grind, instruction, position, action, expectedAngle, travel, stirToEnd,
                    minimumGrind, teleportation, amount, heat, remaining, positionTolerance: tolerance, adaptiveStir: adaptive, queueOnly: queued);
            }
            routes.Insert(new Route(baseId, effect, start, angle, tier, rotate, cost, minimum, steps));
        }
        return routes;
    }

    public void Import(Stream stream)
    {
        var loaded = Read(stream);
        foreach (var target in loaded._targets.Values)
            foreach (var route in target.Routes) Insert(route);
    }

    private static void WritePoint(BinaryWriter writer, Point2 point) { writer.Write(point.X); writer.Write(point.Y); }
    private static Point2 ReadPoint(BinaryReader reader) => new Point2(ReadFinite(reader), ReadFinite(reader));
    private static float ReadFinite(BinaryReader reader)
    {
        var value = reader.ReadSingle();
        return float.IsNaN(value) || float.IsInfinity(value) ? throw new InvalidDataException("Invalid recipe coordinate.") : value;
    }
}
