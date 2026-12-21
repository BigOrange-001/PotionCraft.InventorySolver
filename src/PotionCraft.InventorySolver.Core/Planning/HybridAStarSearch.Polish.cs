using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

using Profile = PotionCraftInventorySolver.Core.Planning.IngredientPathProfile;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private float EndpointError(Point2 position) => Math.Min(position.DistanceTo(_request.Target.Position),
        NearestPourPoint(position).DistanceTo(_request.Target.Position));

    // Piecewise coarse bracketing followed by golden-section minimization. The objective is
    // cheap arc lookup; only final trials enter the full forward bottle/HP simulator.
    private static float MinimizeGrind(Profile profile, Func<float, float> objective, float seed)
    {
        var samples = profile.Templates.Select(t => t.Grind).Concat(new[] { seed }).Distinct().OrderBy(g => g).ToArray();
        var best = seed; var value = objective(seed); var index = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var error = objective(samples[i]);
            if (error < value) { value = error; best = samples[i]; index = i; }
        }
        index = Array.IndexOf(samples, best); if (index < 0) index = 0;
        var lo = samples[Math.Max(0, index - 1)]; var hi = samples[Math.Min(samples.Length - 1, index + 1)];
        const float ratio = 0.61803398875f;
        var left = hi - (hi - lo) * ratio; var right = lo + (hi - lo) * ratio;
        var lv = objective(left); var rv = objective(right);
        for (var iteration = 0; iteration < 14; iteration++)
        {
            if (lv <= rv) { hi = right; right = left; rv = lv; left = hi - (hi - lo) * ratio; lv = objective(left); }
            else { lo = left; left = right; lv = rv; right = lo + (hi - lo) * ratio; rv = objective(right); }
        }
        var refined = lv <= rv ? left : right;
        return objective(refined) < value ? refined : best;
    }

    private void PolishLastMaterials(Node source, int index, Profile profile, List<Node> next)
    {
        if (profile.HasCacheDifference || source.Pending.Count > 1 ||
            source.Pending.Count == 1 && source.Pending[0].IsTeleportation) return;
        var origin = source.Pending.Count == 1 ? source.Position + source.Pending[0].Path.End : source.Position;
        var stopAt = Math.Min(_passDeadlineSeconds, _watch.Elapsed.TotalSeconds + 0.004);
        var near = profile.Templates.Min(t => EndpointError(origin + t.Path.End)) < 1.8f;
        if (near)
        {
            _diagnostics.PolishRuns++;
            var grind = MinimizeGrind(profile, g => EndpointError(origin + profile.EndAtGrind(g)), 0.5f);
            var rounded = (float)Math.Round(grind * 1000) / 1000;
            foreach (var offset in new[] { 0f, -0.001f, 0.001f })
            {
                CheckBudget();
                if (_watch.Elapsed.TotalSeconds > stopAt) break;
                var g = Math.Max(0, Math.Min(1, rounded + offset));
                if (profile.Templates.Any(t => Math.Abs(t.Grind - g) < 0.00001f)) continue;
                var trial = ExpandNormalAt(source, index, profile, g);
                if (trial != null) next.Add(trial);
            }
        }

        var anchor = source.LastMaterialSource; var previousIndex = source.LastMaterialIndex;
        if (anchor == null || previousIndex < 0 || _watch.Elapsed.TotalSeconds >= stopAt ||
            source.Steps.Count == 0 || !source.Steps[^1].StirToEnd) return;
        var previous = _profiles[previousIndex];
        if (previous.HasCacheDifference || previous.Definition.IsTeleportation || anchor.Pending.Count > 0) return;
        var a = previous.Full.Bounds; var b = profile.Full.Bounds;
        var pairBounds = new Bounds2(a.MinX + b.MinX, a.MinY + b.MinY, a.MaxX + b.MaxX, a.MaxY + b.MaxY).Translate(anchor.Position);
        if (!BoundsNearGoal(pairBounds.Expand(0.5f))) return;
        _diagnostics.PolishRuns++;
        var first = source.LastGrind; var second = 0.5f;
        for (var iteration = 0; iteration < 3; iteration++)
        {
            first = MinimizeGrind(previous, g => EndpointError(anchor.Position + previous.EndAtGrind(g) + profile.EndAtGrind(second)), first);
            second = MinimizeGrind(profile, g => EndpointError(anchor.Position + previous.EndAtGrind(first) + profile.EndAtGrind(g)), second);
        }
        first = (float)Math.Round(first * 1000) / 1000; second = (float)Math.Round(second * 1000) / 1000;
        if (EndpointError(anchor.Position + previous.EndAtGrind(first) + profile.EndAtGrind(second)) > _request.ContactRadius + 0.05f) return;
        CheckBudget();
        if (_watch.Elapsed.TotalSeconds >= stopAt) return;
        // No collision or inventory shortcut: replay both modified ingredients from the
        // original anchor, including the complete first path and any residual path.
        var firstTrial = ExpandNormalAt(anchor, previousIndex, previous, first);
        if (firstTrial == null || firstTrial.Cost + 1 > _options.MaxIngredients) return;
        var secondTrial = ExpandNormalAt(firstTrial, index, profile, second);
        if (secondTrial != null) next.Add(secondTrial);
    }

    private void PolishCrystalPair(Node source, int index, Profile profile, List<Node> next)
    {
        var anchor = source.LastMaterialSource; var previousIndex = source.LastMaterialIndex;
        if (anchor == null || previousIndex < 0 || source.Pending.Count > 0 || anchor.Pending.Count > 0 ||
            profile.HasCacheDifference || !_profiles[previousIndex].Definition.IsTeleportation) return;
        var previous = _profiles[previousIndex];
        if (previous.HasCacheDifference) return;
        var a = previous.Full.Bounds; var b = profile.Full.Bounds;
        var bounds = new Bounds2(a.MinX + b.MinX, a.MinY + b.MinY, a.MaxX + b.MaxX, a.MaxY + b.MaxY).Translate(anchor.Position);
        if (!BoundsNearGoal(bounds)) return;
        CheckBudget(); _diagnostics.PolishRuns++;
        var first = source.LastGrind; var second = .5f;
        for (var iteration = 0; iteration < 3; iteration++)
        {
            first = MinimizeGrind(previous, g => EndpointError(anchor.Position + previous.EndAtGrind(g) + profile.EndAtGrind(second)), first);
            second = MinimizeGrind(profile, g => EndpointError(anchor.Position + previous.EndAtGrind(first) + profile.EndAtGrind(g)), second);
        }
        if (EndpointError(anchor.Position + previous.EndAtGrind(first) + profile.EndAtGrind(second)) > .05f) return;
        var firstTrials = new List<Node>();
        TryCrystalGrind(anchor, previousIndex, previous, first, firstTrials, keepForExpansion: true);
        foreach (var trial in firstTrials)
        {
            if (trial.Cost + 1 > _options.MaxIngredients || trial.VortexCount != anchor.VortexCount) continue;
            TryCrystalGrind(trial, index, profile, second, next, keepForExpansion: true);
        }
    }
}
