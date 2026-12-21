using System;
using System.Collections.Generic;

namespace PotionCraftInventorySolver.Core.Planning;

// Six inline words cover 72 ingredient types and 31 uses of each. Initial stock is shared
// immutably. The rare overflow path remains exact; ordinary search branches allocate no array.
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
    public int this[int index] => _initial[index] - (index < 72 ? (int)((Word(index / 12) >> ((index % 12) * 5)) & 31) : 0) - (_overflow?[index] ?? 0);
    public PackedInventory Take(int index)
    {
        if (this[index] <= 0) throw new InvalidOperationException("Inventory underflow.");
        var next = this; var shift = (index % 12) * 5;
        if (index >= 72 || ((Word(index / 12) >> shift) & 31) == 31)
        {
            next._overflow = _overflow == null ? new int[Length] : (int[])_overflow.Clone(); next._overflow[index]++; return next;
        }
        var increment = 1UL << shift;
        switch (index / 12) { case 0: next._a += increment; break; case 1: next._b += increment; break; case 2: next._c += increment; break;
            case 3: next._d += increment; break; case 4: next._e += increment; break; default: next._f += increment; break; }
        return next;
    }
}
