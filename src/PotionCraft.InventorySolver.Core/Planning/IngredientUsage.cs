using System;
using System.Collections;
using System.Collections.Generic;

namespace PotionCraftInventorySolver.Core.Planning;

// Inventory IDs/base counts are shared; a child only copies the compact value vector.
// No Dictionary/entry-array clone is allocated when another ingredient is consumed.
internal sealed class IngredientUsage : IReadOnlyDictionary<string,int>
{
    private readonly string[] _ids;private readonly int[] _initial;private readonly Dictionary<string,int> _slots;
    private readonly PackedInventory _added;
    public IngredientUsage(IReadOnlyDictionary<string,int> initial,string[] ids)
    {
        var all=new List<string>(ids);foreach(var e in initial)if(!all.Contains(e.Key))all.Add(e.Key);
        _ids=all.ToArray();_initial=new int[_ids.Length];_slots=new Dictionary<string,int>(StringComparer.Ordinal);
        for(var i=0;i<_ids.Length;i++){_slots[_ids[i]]=i;if(initial.TryGetValue(_ids[i],out var n)){_initial[i]=n;if(n>0)Count++;}}
        var reserve=new int[_ids.Length];Array.Fill(reserve,SharedParetoPool.MaxCount);_added=new PackedInventory(reserve);
    }
    private IngredientUsage(IngredientUsage source,int slot)
    {
        _ids=source._ids;_initial=source._initial;_slots=source._slots;_added=source._added.Take(slot);
        Count=source.Count+(source.Value(slot)==0?1:0);
        AddedKinds=source.AddedKinds+(source._added[slot]==SharedParetoPool.MaxCount?1:0);
    }
    // Order checks include materials already in the cauldron. Ranking
    // compares only the additions made by the proposed route.
    internal int AddedKinds { get; }
    public IngredientUsage Add(string id)=>new IngredientUsage(this,_slots[id]);
    private int Value(int slot)=>_initial[slot]+SharedParetoPool.MaxCount-_added[slot];
    public int Count{get;}
    public bool ContainsKey(string key)=>TryGetValue(key,out _);
    public bool TryGetValue(string key,out int value){if(_slots.TryGetValue(key,out var i)){value=Value(i);return value>0;}value=0;return false;}
    public int this[string key]=>TryGetValue(key,out var v)?v:throw new KeyNotFoundException(key);
    public IEnumerable<string> Keys{get{foreach(var e in this)yield return e.Key;}}
    public IEnumerable<int> Values{get{foreach(var e in this)yield return e.Value;}}
    public Enumerator GetEnumerator()=>new Enumerator(this);
    IEnumerator<KeyValuePair<string,int>> IEnumerable<KeyValuePair<string,int>>.GetEnumerator()=>GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator()=>GetEnumerator();
    public struct Enumerator : IEnumerator<KeyValuePair<string,int>>
    {
        private readonly IngredientUsage _owner;private int _slot;
        internal Enumerator(IngredientUsage owner){_owner=owner;_slot=-1;Current=default;}
        public KeyValuePair<string,int> Current{get;private set;}
        object IEnumerator.Current=>Current;
        public bool MoveNext(){while(++_slot<_owner._ids.Length){var value=_owner.Value(_slot);if(value>0){Current=new KeyValuePair<string,int>(_owner._ids[_slot],value);return true;}}return false;}
        public void Dispose(){}public void Reset(){_slot=-1;}
    }
}
