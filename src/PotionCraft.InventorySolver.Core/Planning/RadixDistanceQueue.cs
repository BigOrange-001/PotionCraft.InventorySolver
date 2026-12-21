using System;
using System.Collections.Generic;

namespace PotionCraftInventorySolver.Core.Planning;

// Monotone nonnegative float radix heap for Dijkstra. No per-entry heap objects.
internal sealed class RadixDistanceQueue
{
    private readonly List<(int Id,float Value)>[] _buckets=new List<(int,float)>[33];
    private uint _last;private int _count;
    public RadixDistanceQueue(){for(var i=0;i<33;i++)_buckets[i]=new List<(int,float)>();}
    private static uint Bits(float value)=>(uint)BitConverter.SingleToInt32Bits(value);
    private static int Bucket(uint value){var n=0;while(value!=0){n++;value>>=1;}return n;}
    public void Push(int id,float value){if(float.IsInfinity(value)||float.IsNaN(value))return;_buckets[Bucket(Bits(value)^_last)].Add((id,value));_count++;}
    public bool TryPop(out int id,out float value)
    {
        if(_count==0){id=0;value=0;return false;}
        if(_buckets[0].Count==0)
        {
            var i=1;while(_buckets[i].Count==0)i++;
            var bucket=_buckets[i];var next=uint.MaxValue;
            for(var j=0;j<bucket.Count;j++)next=Math.Min(next,Bits(bucket[j].Value));
            _last=next;
            for(var j=0;j<bucket.Count;j++){var e=bucket[j];_buckets[Bucket(Bits(e.Value)^_last)].Add(e);}
            bucket.Clear();
        }
        var list=_buckets[0];var last=list.Count-1;var item=list[last];list.RemoveAt(last);_count--;id=item.Id;value=item.Value;return true;
    }
}
