using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraft.ManagersSystem;
using PotionCraft.ManagersSystem.RecipeMap;
using PotionCraft.ObjectBased.RecipeMap.RecipeMapItem.Zones;
using PotionCraft.Settings;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using UnityEngine;

namespace PotionCraftInventorySolver.Integrations;

// Independent pre-action prediction for a cold single-path probe. Never reads
// execution checkpoints and never feeds a correction back into the controls.
internal static class ProbeSwampForecast
{
    internal static void Log(SearchRequest request, RecipePlan plan, Action<string> log)
    {
        var first = plan.Steps[0];
        if (request.Snapshot.BaseId != "Oil" || first.Action != RecipeAction.Ingredient ||
            first.QueueOnly || first.IsTeleportation || request.PendingSegments.Count != 0 ||
            plan.Steps.Skip(1).Any(s => s.Action != RecipeAction.Pour && s.Action != RecipeAction.Salt &&
                                        s.Action != RecipeAction.Collect)) return;
        var world = request.World;
        var start = request.Snapshot.Brew!;
        var definition = world.Ingredients.First(i => i.Id == first.IngredientId);
        var path = IngredientPathProfile.For(definition, 1).AtGrind(first.GrindFraction);
        var limit = first.StirToEnd ? path.Length : first.TravelDistance;
        var angle = start.Angle;
        var pos = start.Position;
        var offset = world.Physics.Offset.Rotate(angle);
        var map = Managers.RecipeMap;
        var root = map.currentMap.referencesContainer.transform;
        var scale = root.InverseTransformVector(map.path.thisTransform.TransformVector(Vector3.right)).magnitude;
        var settings = Settings<RecipeMapManagerIndicatorSettings>.Asset;
        var tick = settings.indicatorSpeed * Mathf.Clamp01(settings.indicatorSpeedCoalsHeatDependence.Evaluate(0))
            * Time.fixedDeltaTime * scale;
        var deletion = settings.indicatorInSwampPathDeletion;
        var ratio = ProbeInput.StirSpeed(1, true, settings.indicatorInSwampSpeed, deletion);
        if (!(tick > 0 && limit > 0 && limit / (tick * Math.Min(1,ratio)) < 4096)) return;
        var filter = new ContactFilter2D { useTriggers = true };
        var hits = new Collider2D[128];
        var previous = new HashSet<int>();
        var current = new HashSet<int>();
        var radius = root.TransformVector(Vector3.right * world.Physics.Radius).magnitude;
        var active = false;
        var switches = new List<string>();
        var cursor = 0f;
        var prior = path.Points[0];
        var simulator = new BrewingSimulator(world.Map, world.Physics, allowVortex:true, useAtlas:false);
        var health = start.Health;
        while (cursor < limit)
        {
            var center = pos + offset;
            var n = Physics2D.OverlapCircle(root.TransformPoint(new Vector3(center.X,center.Y,0)), radius, filter, hits);
            if (n >= hits.Length) throw new InvalidOperationException("Swamp probe contact buffer full");
            current.Clear();
            for (var i = 0; i < n; i++)
            {
                if (hits[i].TryGetComponent<SwampZonePart>(out var zone) && zone.transform.IsChildOf(root))
                    current.Add(hits[i].GetInstanceID());
            }
            // Native ZonePart turns on in OnTriggerStay2D and off in OnTriggerExit2D.
            var inside = current.Overlaps(previous);
            (previous,current) = (current,previous);
            if (inside != active) switches.Add(FormattableString.Invariant($"{inside}@{cursor:R}"));
            active = inside;
            var next = Math.Min(limit, cursor + tick * (inside ? ratio : 1));
            if (!(next > cursor)) return;
            var point = path.AtDistance(next);
            var end = pos + (point - prior) * (inside ? 1 - deletion : 1);
            var motion = simulator.Move(pos, end, angle, health);
            if (!motion.Success) { log("[PhysicsForecast] blocked " + motion.Reason); return; }
            health = motion.Health;
            pos = end; prior = point; cursor = next;
        }
        log(FormattableString.Invariant($"[PhysicsForecast] tick={tick:R} radius={radius:R} switches={string.Join(",",switches)} stir={pos.X:R},{pos.Y:R}"));
        foreach (var s in plan.Steps.Skip(1))
        {
            if (s.Action == RecipeAction.Pour)
            {
                var delta = world.BasePosition - pos;
                if (delta.Length < s.TravelDistance || delta.Length == 0) return;
                var end = pos + delta * (s.TravelDistance / delta.Length);
                var move = simulator.Pour(pos, end, world.BasePosition, angle, world.BaseAngle,
                    world.PourDegreesPerUnit, health, out var after, 0);
                if (!move.Success) return;
                pos = end; angle = after; health = move.Health;
            }
            else if (s.Action == RecipeAction.Salt)
            {
                var delta = s.Amount * (s.IngredientId == world.Salts.SunId ? world.Salts.SunDeltaDegrees : world.Salts.MoonDeltaDegrees);
                var move = simulator.RotateInPlace(pos, angle, delta, health);
                if (!move.Success) return;
                angle += delta; health = move.Health;
            }
        }
        var distance = request.Target.Position.DistanceTo(pos);
        var deltaAngle = Math.Abs(TierRules.DeltaAngle(angle,request.Target.Rotation));
        var curves = Settings<RecipeMapManagerPotionEffectsSettings>.Asset;
        var power = Mathf.Clamp01(curves.effectPowerDistanceDependence.Evaluate(distance) +
            curves.effectPowerAngleDistanceDependence.Evaluate(deltaAngle));
        var tier = (pos + world.Physics.Offset.Rotate(angle)).DistanceTo(request.Target.Position) > request.ContactRadius
            ? 0 : power == 1 ? 3 : power >= curves.middleEffectPowerPosition ? 2 : 1;
        log(FormattableString.Invariant($"[PhysicsForecast] end={pos.X:R},{pos.Y:R} angle={angle:R} hp={health:R} tier={tier} originalTier={plan.PredictedTier}"));
    }
}
