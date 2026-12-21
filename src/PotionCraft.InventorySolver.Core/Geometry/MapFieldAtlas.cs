using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Geometry;

public enum MapChannel { Strong, Forbidden, Weak, Swamp, Heal, Vortex }

// Samples are exact shape distances. Lookup returns a Lipschitz lower bound, never
// an interpolated overestimate that could skip a thin collider between grid nodes.
public sealed class MapFieldAtlas
{
    public const float Resolution=.20f;
    private readonly float[][] _samples=new float[6][];
    private readonly ShapeBvh[] _trees=new ShapeBvh[6];
    public MapFieldAtlas(MapGeometry map)
    {
        var watch=Stopwatch.StartNew();Bounds=map.Bounds;
        Width=(int)Math.Ceiling((Bounds.MaxX-Bounds.MinX)/Resolution)+1;
        Height=(int)Math.Ceiling((Bounds.MaxY-Bounds.MinY)/Resolution)+1;
        var groups=new List<ZoneShape>[6];for(var i=0;i<6;i++)groups[i]=new List<ZoneShape>();
        foreach(var zone in map.Zones) groups[(int)Channel(zone.Kind)].Add(zone);
        foreach(var vortex in map.Vortexes)groups[5].Add(ZoneShape.Circle(ZoneKind.Excluded,vortex.ColliderCenter,vortex.ColliderRadius));
        for(var i=0;i<6;i++){_trees[i]=new ShapeBvh(groups[i].ToArray());_samples[i]=new float[Width*Height];}
        Parallel.For(0,Height,new ParallelOptions{MaxDegreeOfParallelism=Math.Max(1,Math.Min(4,Environment.ProcessorCount/2))},y=>
        {
            for(var x=0;x<Width;x++)
            {
                var p=new Point2(Bounds.MinX+x*Resolution,Bounds.MinY+y*Resolution);var id=y*Width+x;
                for(var c=0;c<6;c++)_samples[c][id]=_trees[c].SignedDistance(p,out _);
            }
        });
        BuildMilliseconds=watch.Elapsed.TotalMilliseconds;
    }
    public Bounds2 Bounds{get;}
    public int Width{get;}
    public int Height{get;}
    public double BuildMilliseconds{get;}
    public static MapChannel Channel(ZoneKind kind)=>kind switch
    {ZoneKind.Strong=>MapChannel.Strong,ZoneKind.Weak=>MapChannel.Weak,ZoneKind.Swamp=>MapChannel.Swamp,ZoneKind.Heal=>MapChannel.Heal,_=>MapChannel.Forbidden};
    public float ExactDistance(Point2 p,MapChannel channel)=>_trees[(int)channel].SignedDistance(p,out _);
    public float LowerBound(Point2 p,MapChannel channel)
    {
        if(!Bounds.Contains(p))return float.NegativeInfinity;
        var x=Math.Max(0,Math.Min(Width-1,(int)Math.Round((p.X-Bounds.MinX)/Resolution)));
        var y=Math.Max(0,Math.Min(Height-1,(int)Math.Round((p.Y-Bounds.MinY)/Resolution)));
        var node=new Point2(Bounds.MinX+x*Resolution,Bounds.MinY+y*Resolution);
        return _samples[(int)channel][y*Width+x]-p.DistanceTo(node);
    }
    public float SafeRadius(Point2 p,bool includeVortex=true)
    {
        var best=float.PositiveInfinity;
        for(var c=0;c<(includeVortex?6:5);c++)best=Math.Min(best,LowerBound(p,(MapChannel)c));
        return best;
    }
    public bool ClearSegment(Point2 a,float length,float radius,bool includeVortex=true)=>SafeRadius(a,includeVortex)>radius+length;
}
