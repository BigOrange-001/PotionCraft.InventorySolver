using System;
using System.Collections;
using System.Collections.Generic;

namespace PotionCraftInventorySolver.Core.Planning;

// A copied search state shares its immutable prefix; only a new action allocates an entry.
// Materialisation is reserved for candidates that survive the cheap quality filter.
internal struct StepTrail : IEnumerable<RecipeStep>
{
    private sealed class Entry
    {
        internal Entry(Entry? previous, RecipeStep step) { Previous = previous; Step = step; }
        internal readonly Entry? Previous;
        internal readonly RecipeStep Step;
    }
    private Entry? _last;
    public int Count { get; private set; }
    public void Add(RecipeStep step) { _last = new Entry(_last, step); Count++; }
    public RecipeStep this[int index]
    {
        get
        {
            if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
            var entry = _last!;
            for (var i = Count - 1; i > index; i--) entry = entry.Previous!;
            return entry.Step;
        }
    }
    public RecipeStep[] ToArray()
    {
        var result = new RecipeStep[Count]; var entry = _last;
        for (var i = Count - 1; i >= 0; i--) { result[i] = entry!.Step; entry = entry.Previous; }
        return result;
    }
    public Enumerator GetEnumerator() => new Enumerator(this);
    IEnumerator<RecipeStep> IEnumerable<RecipeStep>.GetEnumerator()=>GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public struct Enumerator : IEnumerator<RecipeStep>
    {
        private readonly StepTrail _owner;private int _index;
        internal Enumerator(StepTrail owner){_owner=owner;_index=-1;}
        public RecipeStep Current=>_owner[_index];object IEnumerator.Current=>Current;
        public bool MoveNext()=>++_index<_owner.Count;public void Dispose(){}public void Reset(){_index=-1;}
    }
}
