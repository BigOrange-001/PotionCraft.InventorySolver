using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Model;

public readonly struct Point2
{
    public Point2(float x, float y) { X = x; Y = y; }
    public float X { get; }
    public float Y { get; }
    public float Length => (float)Math.Sqrt(X * X + Y * Y);
    public static Point2 operator +(Point2 a, Point2 b) => new Point2(a.X + b.X, a.Y + b.Y);
    public static Point2 operator -(Point2 a, Point2 b) => new Point2(a.X - b.X, a.Y - b.Y);
    public static Point2 operator *(Point2 a, float n) => new Point2(a.X * n, a.Y * n);
    public static Point2 operator /(Point2 a, float n) => new Point2(a.X / n, a.Y / n);
    public static float Dot(Point2 a, Point2 b) => a.X * b.X + a.Y * b.Y;
    public static float Cross(Point2 a, Point2 b) => a.X * b.Y - a.Y * b.X;
    public Point2 Rotate(float degrees)
    {
        var radians = degrees * Math.PI / 180;
        return new Point2((float)(X * Math.Cos(radians) - Y * Math.Sin(radians)), (float)(X * Math.Sin(radians) + Y * Math.Cos(radians)));
    }
    public float DistanceTo(Point2 other)
    {
        var dx = X - other.X;
        var dy = Y - other.Y;
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }
}

internal static class Frozen
{
    public static ReadOnlyCollection<T> Copy<T>(IEnumerable<T> values) => Array.AsReadOnly(values.ToArray());
}

public sealed class InventoryEntry
{
    public InventoryEntry(string id, string name, string category, int count, bool isIngredient,
        double basePrice = 1, double rarityWeight = 1, bool priceKnown = false)
    {
        Id = id; Name = name; Category = category; Count = count; IsIngredient = isIngredient;
        BasePrice = double.IsNaN(basePrice) || double.IsInfinity(basePrice) || basePrice < 0 ? 0 : basePrice;
        GoldPrice = BasePrice;
        RarityWeight = Math.Max(1, Math.Min(1.25, double.IsNaN(rarityWeight) ? 1 : rarityWeight));
        PriceKnown = priceKnown && !double.IsNaN(basePrice) && !double.IsInfinity(basePrice) && basePrice >= 0;
    }
    public string Id { get; }
    public string Name { get; }
    public string Category { get; }
    public int Count { get; }
    public bool IsIngredient { get; }
    // Search prices may be reweighted. Keep the native value for portable recipe saves.
    internal double GoldPrice { get; }
    private InventoryEntry(InventoryEntry item, double price)
        : this(item.Id, item.Name, item.Category, item.Count, item.IsIngredient, price, item.RarityWeight, item.PriceKnown)
    { GoldPrice = item.GoldPrice; }
    internal InventoryEntry WithPrice(double price) => price == BasePrice ? this : new InventoryEntry(this, price);
    public double BasePrice { get; }
    public double RarityWeight { get; }
    public bool PriceKnown { get; }
}

public enum EffectDiscovery { Known, Unknown, Collected }

public sealed class EffectTarget
{
    public EffectTarget(string id, string effectId, string name, Point2 position, float rotation, EffectDiscovery discovery)
    {
        Id = id; EffectId = effectId; Name = name; Position = position; Rotation = rotation; Discovery = discovery;
    }
    public string Id { get; }
    public string EffectId { get; }
    public string Name { get; }
    public Point2 Position { get; }
    public float Rotation { get; }
    public EffectDiscovery Discovery { get; }
}

public sealed class RequirementSnapshot
{
    public RequirementSnapshot(string type, string label, bool mandatory, bool recognized, string itemId, int amount)
    {
        Type = type; Label = label; Mandatory = mandatory; Recognized = recognized; ItemId = itemId; Amount = amount;
    }
    public string Type { get; }
    public string Label { get; }
    public bool Mandatory { get; }
    public bool Recognized { get; }
    public string ItemId { get; }
    public int Amount { get; }
}

public sealed class CustomerOrder
{
    public CustomerOrder(string id, IEnumerable<string> desiredEffectIds, IEnumerable<RequirementSnapshot> requirements)
    {
        Id = id; DesiredEffectIds = Frozen.Copy(desiredEffectIds); Requirements = Frozen.Copy(requirements);
    }
    public string Id { get; }
    public IReadOnlyList<string> DesiredEffectIds { get; }
    public IReadOnlyList<RequirementSnapshot> Requirements { get; }
}

// Main-thread observations only; no Unity object or input command crosses this boundary.
public sealed class BrewMotion
{
    public BrewMotion(float remainingPathLength, bool stirring = false, bool pouring = false,
        bool teleporting = false, bool inVortex = false, int pendingCrystals = 0, float crystalTail = 0)
    {
        RemainingPathLength = remainingPathLength; Stirring = stirring; Pouring = pouring;
        Teleporting = teleporting; InVortex = inVortex;
        PendingCrystals = pendingCrystals; CrystalTail = crystalTail;
    }
    public float RemainingPathLength { get; }
    public bool Stirring { get; }
    public bool Pouring { get; }
    public bool Teleporting { get; }
    public bool InVortex { get; }
    public int PendingCrystals { get; }
    // Length reserved for the first armed crystal and everything queued after it.
    public float CrystalTail { get; }
}

public sealed class BrewSnapshot
{
    public BrewSnapshot(Point2 position, float angle, float health, float heat, int remainingPathCount,
        string touchingEffectId, int liveTier, string mortarIngredientId, float mortarGrind,
        IEnumerable<InventoryEntry> usedComponents, IEnumerable<string> collectedEffects, BrewMotion? motion = null)
    {
        Position = position; Angle = angle; Health = health; Heat = heat; RemainingPathCount = remainingPathCount;
        TouchingEffectId = touchingEffectId; LiveTier = liveTier; MortarIngredientId = mortarIngredientId;
        MortarGrind = mortarGrind; UsedComponents = Frozen.Copy(usedComponents); CollectedEffects = Frozen.Copy(collectedEffects);
        Motion = motion;
    }
    public Point2 Position { get; }
    public float Angle { get; }
    public float Health { get; }
    public float Heat { get; }
    public int RemainingPathCount { get; }
    public string TouchingEffectId { get; }
    public int LiveTier { get; }
    public string MortarIngredientId { get; }
    public float MortarGrind { get; }
    public IReadOnlyList<InventoryEntry> UsedComponents { get; }
    public IReadOnlyList<string> CollectedEffects { get; }
    public BrewMotion? Motion { get; }
}

public enum SnapshotAvailability { WaitingForGame, Ready, UnsupportedInterface, ReadFailed }

public sealed class GameSnapshot
{
    public GameSnapshot(long sequence, SnapshotAvailability availability, string message, string baseId, string baseName,
        CustomerOrder? order, BrewSnapshot? brew, IEnumerable<InventoryEntry> inventory, IEnumerable<EffectTarget> targets)
    {
        Sequence = sequence; CapturedAtUtc = DateTimeOffset.UtcNow; Availability = availability; Message = message;
        BaseId = baseId; BaseName = baseName; Order = order; Brew = brew;
        Inventory = Frozen.Copy(inventory); Targets = Frozen.Copy(targets);
    }
    public long Sequence { get; }
    public DateTimeOffset CapturedAtUtc { get; }
    public SnapshotAvailability Availability { get; }
    public bool IsReady => Availability == SnapshotAvailability.Ready;
    public string Message { get; }
    public string BaseId { get; }
    public string BaseName { get; }
    public CustomerOrder? Order { get; }
    public BrewSnapshot? Brew { get; }
    public IReadOnlyList<InventoryEntry> Inventory { get; }
    public IReadOnlyList<EffectTarget> Targets { get; }

    public static GameSnapshot Waiting(long sequence, string message, SnapshotAvailability state = SnapshotAvailability.WaitingForGame) =>
        new GameSnapshot(sequence, state, message, "", "", null, null, Array.Empty<InventoryEntry>(), Array.Empty<EffectTarget>());
}
