using System.Reflection;
using System.Runtime.CompilerServices;
using PathSystem;
using PotionCraft.ObjectBased.RecipeMap.Path;
using PotionCraft.Utils.BezierCurves;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Snapshotting;
using UnityEngine;

// Detached managed sampler. Never construct a MonoBehaviour, load a scene, or access a save.
static FieldInfo Field(string name) => typeof(EvenlySpacedPointsPath)
    .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(name);
static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

const float start = .178f, spacing = .05f;
const string id = "TestPack.CurvedHerb";
var path = (IngredientPath)RuntimeHelpers.GetUninitializedObject(typeof(IngredientPath));
string[] parts = ["Common", "Main", "Grinded"];
foreach (var part in parts)
    Field("cached" + part + "Points").SetValue(path, new Dictionary<string, EvenlySpacedPoints>());
path.grindedPathStartsFrom = start;
path.path = [new CubicBezierCurve(new(0, 0), new(15, 8), new(-13, 6), new(4, -3))];
var fields = parts.Select(part => Field("evenlySpacedPoints" + part)).ToArray();
object?[] Preview() => fields.Select(f => f.GetValue(path)).ToArray();

var (empty, _) = NativeIngredientPath.Capture(path, spacing, id);
Check(empty != null && Preview().All(p => p == null), "sampling initialized an absent preview");
path.CalculateEvenlySpacedPoints(start, spacing * 2, true, false);
var before = Preview();
var (full, caches) = NativeIngredientPath.Capture(path, spacing, id);
Check(full != null && full[^1].DistanceTo(new(4, -3)) < 1e-5f && caches.Length == 0, "lost unground tail");
Check(before.SequenceEqual(Preview()), "physics sampling replaced the graphics preview");
var curve = new CubicSegment(default, new(15, 8), new(-13, 6), new(4, -3));
var definition = new IngredientDefinition(id, id, [curve], spacing, start, full);
var profile = IngredientPathProfile.For(definition, 1);
for (int i = 0; i <= 1000; ++i)
{
    var grind = i / 1000f;
    var actual = NativeIngredientPath.Sample(path, start + grind * (1 - start), spacing, fullPath: false);
    var point = actual.points[^1];
    var expected = profile.AtGrind(grind);
    Check(PathGeometry.Grind(profile.Full, start, grind).Signature == expected.Signature,
        $"standalone and cached sampling disagree at {grind}");
    Check(expected.End.DistanceTo(new(point.x, point.y)) < 1e-5f &&
        Math.Abs(expected.Length - actual.Length) < 1e-5f, $"native grind mismatch at {grind}");
    Check(profile.EndAtGrind(grind).DistanceTo(expected.End) < 1e-5f &&
        Math.Abs(profile.GrindAtArc(actual.Length) - grind) < 1e-5f, $"inverse grind mismatch at {grind}");
}
Check(before.SequenceEqual(Preview()) && NativeIngredientPath.Cache(path)!.Count == 0, "probe changed live path");

path.CalculateEvenlySpacedPoints(start, spacing, true, true);
before = Preview();
var (fallback, hot) = NativeIngredientPath.Capture(path, spacing, id);
Check(fallback == null && hot.Length == 1 && hot[0].Path.Points.SequenceEqual(full!), "native cache not preserved");
Check(before.SequenceEqual(Preview()), "cache hit changed the preview");
Console.WriteLine("PASS native ingredient sampling, preview restoration and 1001 grind positions.");
