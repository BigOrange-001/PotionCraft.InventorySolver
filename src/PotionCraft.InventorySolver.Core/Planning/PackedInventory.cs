using System;
using System.Collections.Generic;

namespace PotionCraftInventorySolver.Core.Planning;

// Keep the same six words per search node. A large modded inventory usually consumes
// only a few of each material; pack 126 x 3 bits instead of 72 x 5 in that case.
// Repeated uses beyond the inline count and extra slots still have exact overflow.
public struct PackedInventory
{
    private readonly int[] _initial;
    private ulong _a, _b, _c, _d, _e, _f;
    private int[]? _overflow;
    public PackedInventory(IReadOnlyList<int> initial)
    {
        _initial = new int[initial.Count];
        for (var i = 0; i < initial.Count; i++) { if (initial[i] < 0) throw new ArgumentOutOfRangeException(nameof(initial)); _initial[i] = initial[i]; }
        _a = _b = _c = _d = _e = _f = 0; _overflow = null;
    }
    public int Length => _initial?.Length ?? 0;
    private ulong Word(int word) => word switch { 0 => _a, 1 => _b, 2 => _c, 3 => _d, 4 => _e, _ => _f };
    private (int Word, int Shift, ulong Mask) Slot(int index) => _initial.Length <= 72
        ? (index / 12, (index % 12) * 5, 31UL)
        : (index / 21, (index % 21) * 3, 7UL);
    public int this[int index]
    {
        get
        {
            var (word, shift, mask) = Slot(index);
            var used = word < 6 ? (int)((Word(word) >> shift) & mask) : 0;
            return _initial[index] - used - (_overflow?[index] ?? 0);
        }
    }
    public PackedInventory Take(int index)
    {
        if (this[index] <= 0) throw new InvalidOperationException("Inventory underflow.");
        var next = this;
        var (word, shift, mask) = Slot(index);
        if (word >= 6 || ((Word(word) >> shift) & mask) == mask)
        {
            next._overflow = _overflow == null ? new int[Length] : (int[])_overflow.Clone(); next._overflow[index]++; return next;
        }
        var increment = 1UL << shift;
        switch (word) { case 0: next._a += increment; break; case 1: next._b += increment; break; case 2: next._c += increment; break;
            case 3: next._d += increment; break; case 4: next._e += increment; break; default: next._f += increment; break; }
        return next;
    }
}
