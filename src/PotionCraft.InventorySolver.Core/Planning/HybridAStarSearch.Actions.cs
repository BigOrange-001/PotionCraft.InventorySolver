using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private sealed class Frontier
    {
        public readonly MinPriorityQueue<Node> Open = new MinPriorityQueue<Node>();
        public readonly Dictionary<StateKey, List<Node>> Buckets = new Dictionary<StateKey, List<Node>>();
        public readonly List<Node> Deferred = new List<Node>();
        public readonly MinPriorityQueue<Node> Overflow = new MinPriorityQueue<Node>();
        public readonly MinPriorityQueue<Node> Adjustments = new MinPriorityQueue<Node>();
        public int PopCursor;
        public int RestoredSlice = -1;
        public long LastCompaction;
        public Node? Suspended;
        public bool Initialized;
        public bool LandmarkProbed;
        public bool FeasibleProbed;
        public float Weight = SearchPolicy.InitialWeight;
        public List<FamilyFrontier>? Families;
        public int FamilyCursor;
        public int FamilyRounds;
        public bool FamilyProbed;
    }
    private readonly struct ActionChoice
    {
        public ActionChoice(int index, float grind, int kind, float stepCost, float remainingH, float tieBias, double currencyCost)
        { Index = index; Grind = grind; Kind = kind; StepCost = stepCost; RemainingH = remainingH; TieBias = tieBias; CurrencyCost = currencyCost; }
        public readonly int Index, Kind;
        public readonly double CurrencyCost;
        public readonly float Grind, StepCost, RemainingH, TieBias;
        public float Score(float weight) => StepCost + weight * RemainingH + TieBias;
    }
    private readonly List<Node> _actionResults = new List<Node>();
    private readonly List<ActionChoice> _actionScratch = new List<ActionChoice>();
    private float ContinuationPriority(Node node)
    {
        if (node.Actions == null || node.ActionCursor >= node.Actions.Length) return Priority(node);
        var next = node.Actions[node.ActionCursor];
        return Math.Max(Priority(node), node.G + next.StepCost + _weight * next.RemainingH);
    }
    private static int CompareActions(ActionChoice a, ActionChoice b, float weight)
    {
        var result = a.Score(weight).CompareTo(b.Score(weight));
        if (result == 0) result = a.CurrencyCost.CompareTo(b.CurrencyCost);
        if (result == 0) result = a.Kind.CompareTo(b.Kind);
        if (result == 0) result = a.Index.CompareTo(b.Index);
        return result != 0 ? result : b.Grind.CompareTo(a.Grind);
    }
    private void ResortOpenActions()
    {
        var w = _weight;
        var comparer = Comparer<ActionChoice>.Create((a, b) => CompareActions(a, b, w));
        foreach (var bucket in _buckets.Values)
            foreach (var n in bucket)
                if (!n.Retired && !n.Expanded && n.Actions != null && n.ActionCursor < n.Actions.Length)
                    Array.Sort(n.Actions, n.ActionCursor, n.Actions.Length - n.ActionCursor, comparer);
    }
    private ActionChoice[] RankActions(Node node)
    {
        _actionScratch.Clear(); var origin = node.Position;
        foreach (var pending in node.Pending) origin += pending.Path.End;
        var waypoint = _potential?.TurningWaypoint(origin, 4) ?? _request.Target.Position;
        var direction = waypoint - origin; var length = direction.Length;
        if (length > 0.0001f) direction /= length;
        var curDist = GuidanceDistance(origin);
        var checkMidVortex = _vortexActive && _request.World.Map.Vortexes.Count > 0;
        for (var i = 0; i < _profiles.Length; i++)
        {
            var profile = _profiles[i];
            if (_ordinaryProbe && profile.Definition.IsTeleportation) continue;
            if (node.Family >= 0 && node.Family != i) continue;
            if (node.Stock[i] == 0 || node.RawCost + _prices.Price(profile.Definition.Id) > _options.GoldLimit + .000001 ||
                !_constraints.MayAdd(node.Used, profile.Definition.Id)) continue;
            var stepCost = ActionStepCost(profile.Definition.Id);
            if (ExpandGrammarNow(node) && CanUseRotationSalts() && (_sunStock > node.SunUsed || _moonStock > node.MoonUsed))
                _actionScratch.Add(new ActionChoice(i, 1, 3, stepCost,
                    QueueRemainingH(node,profile), 0.12f, _prices.Price(profile.Definition.Id)));
            if (profile.Definition.IsTeleportation)
            {
                var bestRemH = float.PositiveInfinity;
                var bestPostDist = float.PositiveInfinity;
                var bestJumpLen = 0f;
                foreach (var t in profile.Templates)
                {
                    var land = origin + t.Path.End;
                    bestRemH = Math.Min(bestRemH, EstimateDistanceH(land, node.Stock, node.VortexCount, decrementIndex: i));
                    var pd = GuidanceDistance(land);
                    if (pd < bestPostDist) { bestPostDist = pd; bestJumpLen = t.Path.End.Length; }
                }
                var flowDrop = float.IsInfinity(curDist) || float.IsInfinity(bestPostDist) ? 0f : curDist - bestPostDist;
                var wallJumpBonus = flowDrop > bestJumpLen * 1.35f
                    ? Math.Min(12f, flowDrop * _costPerDistance * 1.5f)
                    : 0f;
                _actionScratch.Add(new ActionChoice(i, 1, 2, stepCost, bestRemH, -0.05f - wallJumpBonus, _prices.Price(profile.Definition.Id)));
                continue;
            }
            var bestScore = float.PositiveInfinity;
            var bestRemHNorm = float.PositiveInfinity;
            var bestTieNorm = 0f;
            foreach (var template in profile.Templates)
            {
                var end = template.Path.End;
                var endH = EstimateDistanceH(origin + end, node.Stock, node.VortexCount, decrementIndex: i);
                var remH = endH;
                if (checkMidVortex && _potential != null)
                {
                    // Constant number of field samples; no per-template scan of all vortices.
                    var half=template.Path.Points[template.Path.Points.Count/2];
                    remH=Math.Min(remH,GuidanceDistance(origin+half)*_costPerDistance+.1f);
                }

                var tieBias = -Point2.Dot(end, direction) * 0.035f;
                if (checkMidVortex && remH < endH)
                    tieBias = template.Grind == 1 || template.Grind == 0 ? -0.05f : 0;
                var choice = new ActionChoice(i, template.Grind, 0, stepCost, remH, tieBias, _prices.Price(profile.Definition.Id));
                var score = choice.Score(_weight);
                if (score < bestScore) { bestScore = score; bestRemHNorm = remH; bestTieNorm = tieBias; }
                _actionScratch.Add(choice);
            }
            var near = false;
            foreach (var template in profile.Templates) if (EndpointError(origin + template.Path.End) < 1.8f) { near = true; break; }
            // Try the best cached geometry before polishing that same branch. Giving polish
            // an artificial negative score delayed an already executable low-tier fallback.
            if (near) _actionScratch.Add(new ActionChoice(i, 0, 1, stepCost, bestRemHNorm, bestTieNorm, _prices.Price(profile.Definition.Id)));
        }
        // Split only the first decision. Every follow-up ingredient remains
        // available, including a different family after a poor initial turn.
        if (node.Cost == 0 && _options.OpeningGroups > 1)
        {
            var write = 0;
            for (var i = _options.OpeningIndex; i < _actionScratch.Count; i += _options.OpeningGroups)
                _actionScratch[write++] = _actionScratch[i];
            _actionScratch.RemoveRange(write, _actionScratch.Count - write);
        }
        var w = _weight;
        _actionScratch.Sort((a, b) => CompareActions(a, b, w));
        return _actionScratch.ToArray();
    }
    private float ActionStepCost(string id)
    {
        var raw = _prices.Price(id);
        if (_optimization == OptimizationMode.CountFirst) return 1f;
        var prot = _prices.ProtectedPrice(id);
        return (float)((raw + (prot - raw) * 0.01) / _priceScale);
    }

    // A short greedy best-first rollout seeds long ordinary routes before broad queue expansion.
    // Every attempted action uses the same inventory/HP/full-curve simulator and is offered
    // to the real frontier; this is guidance, never a geometric shortcut or an early success exit.
    private void ProbeLandmarkRoute(Node root)
    {
        if (_frontier.LandmarkProbed) return;
        _frontier.LandmarkProbed = true;
        if (root.Pending.Count > 0 ||
            root.Position.DistanceTo(_request.Target.Position) < _distancePerIngredient * 1.5f) return;
        var probeDeadline = Math.Min(_passDeadlineSeconds, _watch.Elapsed.TotalSeconds + 0.03);
        var node = root;
        for (var depth = 0; depth < Math.Min(8, _options.MaxIngredients) && node.Cost < _options.MaxIngredients &&
            !HasGoalCandidate() && _watch.Elapsed.TotalSeconds < probeDeadline; depth++)
        {
            CheckBudget(); Node? best = null; var score = float.PositiveInfinity;
            var actions = RankActions(node);
            foreach (var action in actions)
            {
                if (_watch.Elapsed.TotalSeconds >= probeDeadline) break;
                if (action.Kind == 2) continue;
                _actionResults.Clear();
                try
                {
                    var profile = _profiles[action.Index];
                    if (action.Kind == 1) PolishLastMaterials(node, action.Index, profile, _actionResults);
                    else
                    {
                        var moved = ExpandNormalAt(node, action.Index, profile, action.Grind, _actionResults);
                        if (moved != null) _actionResults.Add(moved);
                    }
                    foreach (var child in _actionResults)
                    {
                        var value = Priority(child);
                        if (value < score) { best = child; score = value; }
                    }
                }
                finally { foreach (var child in _actionResults) Offer(child); _actionResults.Clear(); }
                if (best != null || HasGoalCandidate()) break;
            }
            if (best == null || best.Position.DistanceTo(node.Position) < 0.0001f) break;
            node = best; _diagnostics.LandmarkSteps++;
        }
    }
}
