using System;
using System.Collections.Generic;
using System.Linq;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    // Reserve part of the same slice, never increase the caller's budget to hide validation.
    private double SearchDeadline(double deadline) => Math.Max(_sliceStart, deadline - Math.Min(0.12, _options.BudgetSeconds * 0.08));
    private void CertifyCandidates()
    {
        if (_candidates.Count == 0) return;
        var proofStarted = _watch.Elapsed.TotalSeconds;
        var highestTier = 0; foreach (var candidate in _candidates) highestTier = Math.Max(highestTier, candidate.Plan.PredictedTier);
        var gradeProved = new bool[4];
        var invalid = new HashSet<SearchCandidate>();
        var profiles = new Dictionary<string, IngredientPathProfile>(StringComparer.Ordinal);
        foreach (var p in _profiles) profiles[p.Definition.Id] = p;
        foreach (var c in _candidates.OrderByDescending(c => c.Plan.PredictedTier).ThenByDescending(c => DirectExecution(c.Plan)))
        {
            if (_certified.TryGetValue(c, out var existing))
            { gradeProved[c.Plan.PredictedTier] |= existing.Plan.GrindCertificate?.HasNarrowStep == false; continue; }
            // Keep all native-verification alternatives, but spend wide-box validation on
            // the best grade and one usable fallback per lower grade. The remaining lower
            // alternatives publish exact, natively verified points instead of redundant boxes.
            if (c.Plan.PredictedTier < highestTier && gradeProved[c.Plan.PredictedTier]) continue;
            // Proof is atomic for a candidate. Cancellation and semantic revisions remain
            // observable inside every interval expansion, including outside the A* loop.
            try
            {
                void ProofCheck() { Check(); if (_watch.Elapsed.TotalSeconds >= _sliceEnd) throw new BudgetEndedException(); }
                var proof = GrindRobustness.Certify(c, _request, ProofCheck, profiles);
                if (!GrindRobustness.VerifyBoundaryProduct(proof, _request, ProofCheck, profiles, _spatial))
                { proof = GrindRobustness.Exact(c, _request); _diagnostics.RejectedIntervals++; }
                if (!RecipeReplay.Run(_request, proof.Plan, null, profiles,
                    new Simulation.BrewingSimulator(_request.World.Map, _request.World.Physics, allowVortex: _request.AllowVortex, spatialIndex: _spatial)).Success)
                {
                    invalid.Add(c); _diagnostics.RejectedReplays++;
                    continue;
                }
                proof = GrindRobustness.NormalizeExecution(proof, _request, profiles);
                _certified[c] = proof;
                gradeProved[c.Plan.PredictedTier] |= proof.Plan.GrindCertificate?.HasNarrowStep == false;
            }
            catch (BudgetEndedException) { _diagnostics.DeferredProofs++; break; }
        }
        _candidates.RemoveAll(c => invalid.Contains(c));
        var retained = new HashSet<SearchCandidate>(_candidates);
        var expired = new List<SearchCandidate>();
        foreach (var item in _certified) if (!retained.Contains(item.Key)) expired.Add(item.Key);
        foreach (var key in expired) _certified.Remove(key);
        _diagnostics.ValidationMilliseconds += (_watch.Elapsed.TotalSeconds - proofStarted) * 1000;
    }
}
