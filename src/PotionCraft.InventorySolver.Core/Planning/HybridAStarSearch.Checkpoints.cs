using System;
using System.Collections.Generic;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private readonly FrontierBudget _memory = new FrontierBudget();

    private bool Admit(Node node)
    {
        // Node + heap, bucket, inventory and step trail estimate. Charge the
        // pending polylines separately, as long queued paths vary significantly.
        if (node.Charged) return true;
        var bytes = 1536L + node.Steps.Count * 64L + (node.Actions?.Length ?? 0) * 32L;
        foreach (var segment in node.Pending) bytes += 128L + segment.Path.Points.Count * 12L;
        return node.Charged = _memory.Admit(bytes);
    }

    private void PrepareContinuation()
    {
        _diagnostics.CheckpointStates = 0;
        if (!_options.Checkpoint && !_memory.Full && _memory.Limit == _options.MemoryMiB * 1048576L) return;
        _memory.Reset(_options.MemoryMiB);
        // Preserve separate light/enhanced grammars and single-material families.
        // The original nodes include remaining actions, delayed teleports, stock,
        // potion health, rotation and the complete replayable prefix.
        int width = Math.Min(4096, _options.MemoryMiB * 8);
        _light = Checkpoint(_light, width);
        _heavy = Checkpoint(_heavy, width);
        SelectFrontier(_enhancedActions ? _heavy : _light, _enhancedActions);
    }

    private Frontier Checkpoint(Frontier previous, int width)
    {
        var next = new Frontier
        {
            Initialized = previous.Initialized, Weight = previous.Weight,
            FeasibleProbed = previous.FeasibleProbed, LandmarkProbed = previous.LandmarkProbed,
            FamilyRounds = previous.FamilyRounds, FamilyCursor = previous.FamilyCursor,
            Families = previous.Families, PopCursor = previous.PopCursor
        };
        // Save some capacity for new states and for the other grammar.
        var ceiling = Math.Min(_memory.Limit / 2, _memory.Used + _memory.Limit / 4);
        bool Keep(Node n)
        {
            if (n.Retired || n.Expanded || _memory.Used >= ceiling) return false;
            n.Charged = false;
            if (!Admit(n)) return false;
            if (n.Offered)
            {
                var key = new StateKey(n, _lowVariety && n.Cost >= 2);
                if (!next.Buckets.TryGetValue(key, out var bucket)) next.Buckets[key] = bucket = new List<Node>();
                bucket.Add(n);
            }
            ++_diagnostics.CheckpointStates;
            return true;
        }
        void Transfer(MinPriorityQueue<Node> source, MinPriorityQueue<Node> destination, int count)
        {
            while (count > 0 && _memory.Used < ceiling && source.TryPop(out var node, out var priority))
            {
                if (!Keep(node)) continue;
                destination.Push(node, priority, node.RawCost);
                --count;
            }
        }
        if (previous.Suspended is { } pending && Keep(pending)) next.Suspended = pending;
        Transfer(previous.Open, next.Open, width);
        Transfer(previous.Adjustments, next.Adjustments, Math.Max(1, width / 4));
        Transfer(previous.Overflow, next.Overflow, Math.Max(1, width / 8));
        foreach (var node in previous.Deferred)
        {
            if (next.Deferred.Count >= width / 4 || _memory.Used >= ceiling) break;
            if (Keep(node)) next.Deferred.Add(node);
        }
        if (next.Families != null)
            foreach (var family in next.Families)
                family.Search = Checkpoint(family.Search, Math.Max(4, width / next.Families.Count));
        // Only reseed an exhausted grammar. Complete candidates remain in the
        // engine and shared pool independently of the open/closed lists.
        if (!HasWork(next) && next.Deferred.Count == 0) next.Initialized = false;
        return next;
    }
}
