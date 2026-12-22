using System;
using System.Collections.Generic;

namespace PotionCraftInventorySolver.Core.Planning;

// Stable binary heap, compatible with netstandard2.1/Unity Mono. No third-party library.
internal sealed class MinPriorityQueue<T>
{
    private readonly List<(T Value, float Priority, double Currency, long Sequence)> _heap = new List<(T, float, double, long)>();
    private long _sequence;
    public int Count => _heap.Count;
    public bool TryPeek(out T value, out float priority)
    {
        if (_heap.Count == 0) { value = default!; priority = 0; return false; }
        value = _heap[0].Value; priority = _heap[0].Priority; return true;
    }
    public void Push(T value, float priority, double currency = 0)
    {
        var item = (Value: value, Priority: priority, Currency: currency, Sequence: _sequence++);
        var i = _heap.Count; _heap.Add(item);
        while (i > 0)
        {
            var parent = (i - 1) / 2;
            if (!Before(item, _heap[parent])) break;
            _heap[i] = _heap[parent]; i = parent;
        }
        _heap[i] = item;
    }
    public bool TryPop(out T value, out float priority)
    {
        if (_heap.Count == 0) { value = default!; priority = 0; return false; }
        var first = _heap[0]; var last = _heap[^1]; _heap.RemoveAt(_heap.Count - 1);
        if (_heap.Count > 0)
        {
            var i = 0;
            while (i * 2 + 1 < _heap.Count)
            {
                var child = i * 2 + 1;
                if (child + 1 < _heap.Count && Before(_heap[child + 1], _heap[child])) child++;
                if (!Before(_heap[child], last)) break;
                _heap[i] = _heap[child]; i = child;
            }
            _heap[i] = last;
        }
        value = first.Value; priority = first.Priority; return true;
    }
    public void Rebuild(Func<T, float> priority, Predicate<T>? keep = null)
    {
        var count = 0;
        for (var i = 0; i < _heap.Count; i++)
        {
            var item = _heap[i];
            if (keep == null || keep(item.Value)) _heap[count++] = (item.Value, priority(item.Value), item.Currency, item.Sequence);
        }
        if (count < _heap.Count) _heap.RemoveRange(count, _heap.Count - count);
        Heapify(count);
    }

    // Use the original edge scores. Re-running the geometry heuristic would
    // lose tail and vortex discounts and could overrun a short search slice.
    public void KeepBest(int count)
    {
        if (count<0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count>=_heap.Count) return;
        if (count==0) { _heap.Clear(); return; }
        int lo=0, hi=_heap.Count-1;
        while (lo<hi)
        {
            var pivot=_heap[lo+(hi-lo)/2];
            int a=lo,b=hi;
            while (a<=b)
            {
                while (a<=hi && Before(_heap[a],pivot)) a++;
                while (b>=lo && Before(pivot,_heap[b])) b--;
                if (a>b) break;
                var swap=_heap[a]; _heap[a]=_heap[b]; _heap[b]=swap;
                a++; b--;
            }
            if (count<=b+1) hi=b;
            else if (count>=a) lo=a;
            else break;
        }
        _heap.RemoveRange(count,_heap.Count-count);
        Heapify(count);
    }

    private void Heapify(int count)
    {
        for (var i = count / 2 - 1; i >= 0; i--)
        {
            var item = _heap[i]; var parent = i;
            while (parent * 2 + 1 < count)
            {
                var child = parent * 2 + 1;
                if (child + 1 < count && Before(_heap[child + 1], _heap[child])) child++;
                if (!Before(_heap[child], item)) break;
                _heap[parent] = _heap[child]; parent = child;
            }
            _heap[parent] = item;
        }
    }
    private static bool Before((T Value, float Priority, double Currency, long Sequence) a, (T Value, float Priority, double Currency, long Sequence) b) =>
        a.Priority < b.Priority || a.Priority == b.Priority && (a.Currency < b.Currency || a.Currency == b.Currency && a.Sequence < b.Sequence);
}
