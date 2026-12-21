using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    // A material may be aimed by an interior prefix, rather than its endpoint.
    // Use the target radius to invert that prefix and test real integer salt amounts.
    private void ProbeRotatedPrefixClosure(Node root)
    {
        if (!CanUseRotationSalts() || root.Pending.Count != 0 || _sunStock + _moonStock == 0) return;
        var from = root.Position;
        var aim = _request.Target.Position - from;
        var wanted = aim.Length;
        if (wanted <= .001f) return;
        var oldDeadline = _passDeadlineSeconds;
        _passDeadlineSeconds = Math.Min(oldDeadline, _watch.Elapsed.TotalSeconds + Math.Min(.25, _options.BudgetSeconds * .14));
        try
        {
            foreach (var index in Enumerable.Range(0, _profiles.Length).OrderBy(i => _prices.Price(_profiles[i].Definition.Id)))
            {
                CheckBudget();
                var material = _profiles[index];
                if (material.Definition.IsTeleportation || MaximumReach(material) < wanted - _request.ContactRadius) continue;
                var path = material.Full;
                var angles = new List<float>(10);
                for (var i = 1; i < path.Points.Count; i++)
                {
                    var a = path.Points[i - 1];
                    var d = path.Points[i] - a;
                    var square = Point2.Dot(d, d);
                    if (square < 1e-10f) continue;
                    var projection = -Point2.Dot(a, d) / square;
                    var closest = a + d * projection;
                    var discriminant = (wanted * wanted - Point2.Dot(closest, closest)) / square;
                    if (discriminant < 0) continue;
                    var span = MathF.Sqrt(discriminant);
                    Include(projection - span); Include(projection + span);
                    void Include(float t)
                    {
                        if (t < 0 || t > 1) return;
                        var p = a + d * t;
                        var angle = MathF.Atan2(Point2.Cross(p, aim), Point2.Dot(p, aim)) * 180 / MathF.PI;
                        if (!angles.Any(x => Math.Abs(TierRules.DeltaAngle(x, angle)) < .05f)) angles.Add(angle);
                    }
                }
                if (angles.Count == 0) continue;
                var queued = QueueIngredient(root, index, material, 1);
                if (queued == null) continue;
                var salt = _request.World.Salts;
                TrySalt(salt.SunId, salt.SunName, salt.SunDeltaDegrees, _sunStock);
                TrySalt(salt.MoonId, salt.MoonName, salt.MoonDeltaDegrees, _moonStock);

                void TrySalt(string id, string name, float delta, int available)
                {
                    if (available <= 0 || Math.Abs(delta) < 1e-5f) return;
                    var amounts = new HashSet<int>();
                    foreach (var angle in angles)
                    {
                        var positive = (angle % 360 + 360) % 360;
                        var direction = delta > 0 || positive == 0 ? positive : positive - 360;
                        var nominal = (int)MathF.Round(direction / delta);
                        for (var amount = nominal - 1; amount <= nominal + 1; amount++)
                        {
                            if (amount <= 0 || amount > available || !amounts.Add(amount)) continue;
                            CheckBudget();
                            var rotated = RotateQueued(queued, id, name, amount, delta);
                            if (rotated == null) continue;
                            FlushAllPending(rotated);
                        }
                    }
                }
            }
        }
        catch (BudgetEndedException) { }
        finally { _passDeadlineSeconds = oldDeadline; }
    }
}
