using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal static partial class SkirtGeometryFloor
{
    private sealed class Envelope
    {
        private readonly Shape _shape;
        private readonly int _count;
        private readonly double _swamp;
        private readonly SpanBound[] _blocks;
        private readonly double _radial;
        private readonly double[][] _gates,_goals,_departure;
        private readonly bool[] _met;
        private readonly uint[] _open,_bins;
        private readonly double _scale;
        private readonly int[] _queue;
        private readonly double[] _at,_end,_best;
        private int _remaining,_queued;

        internal Envelope(SearchRequest request,int tier,Shape shape)
        {
            _shape=shape;
            _count=request.ExactSkirts;
            var world=request.World;
            _swamp=world.Map.Zones.Any(z=>z.Kind==ZoneKind.Swamp) ? world.Physics.SwampPathDeletion : 0;
            _blocks=new SpanBound[((shape.Edges+Block-1)/Block)*Directions];
            var origin=world.BasePosition;
            // Outward margin for path cuts, map arithmetic and the optional
            // final-pour correction at each of the five possible pickups.
            double pad=.04+.04*_count+.025*(request.Compound?.Goals.Count??1);
            double[] Disk(Point2 center,double radius,bool depart)
            {
                var p=center-origin;
                var row=new double[Directions];
                for (int j=0;j<Directions;j++)
                {
                    double d=p.X*X[j]+p.Y*Y[j];
                    row[j]=depart ? Math.Max(0,d+radius) : d-radius;
                }
                return row;
            }
            double radial=0;
            double[] Goal(Point2 p,double reach,int grade)
            {
                reach+=world.Physics.Offset.Length;
                var rules=world.Tiers;
                if (grade==3 && rules.Angle.PreWrap is not (2 or 4) && rules.Angle.PostWrap is not (2 or 4) &&
                    rules.Distance.PreWrap is not (2 or 4) && rules.Distance.PostWrap is not (2 or 4))
                {
                    float best=rules.Angle.ValueRange(0,180).Maximum;
                    float lo=0,hi=(float)reach;
                    for (int i=0;i<15;i++)
                    {
                        float mid=(lo+hi)*.5f;
                        if (rules.Distance.ValueRange(mid,(float)reach).Maximum+best>=.99999f) lo=mid;
                        else hi=mid;
                    }
                    reach=Math.Min(reach,hi+.02);
                }
                if (request.Compound==null) radial=p.DistanceTo(origin)-reach-pad;
                return Disk(p,reach+pad,false);
            }
            _goals=request.Compound==null ? new[]{Goal(request.Target.Position,request.ContactRadius,tier)}
                : request.Compound.Goals.Select(g=>Goal(g.Target.Position,g.Radius,g.Tier)).ToArray();
            _radial=radial;
            _met=new bool[_goals.Length];
            int gates=request.AllowVortex ? world.Map.Vortexes.Count : 0;
            _gates=new double[gates][];
            _departure=new double[gates*2][];
            _open=new uint[(gates+31)/32];
            _bins=new uint[_open.Length*4*64];
            _queue=new int[gates];
            double maximum=1;
            for (int i=0;i<gates;i++)
            {
                var v=world.Map.Vortexes[i];
                double r=world.Physics.Offset.Length+world.Physics.Radius+v.ColliderRadius+
                    v.EntryCenter.DistanceTo(v.ColliderCenter)+pad;
                _gates[i]=Disk(v.EntryCenter,r,false);
                for (int j=0;j<4;j++) maximum=Math.Max(maximum,_gates[i][j]);
                _departure[2*i]=Disk(v.EntryCenter,r,true);
                _departure[2*i+1]=Disk(v.ExitCenter,pad,true);
            }
            // Axis thresholds are quantized only for the broad phase.
            // Check every surviving disk with all unrounded projections.
            _scale=63/maximum;
            for (int i=0;i<gates;i++)
                for (int j=0;j<4;j++)
                    _bins[(i>>5)*256+j*64+Bin(_gates[i][j])]|=1u<<(i&31);
            for (int i=0;i<_bins.Length;i+=64)
                for (int j=1;j<64;j++) _bins[i+j]|=_bins[i+j-1];
            _at=new double[Directions];
            _end=new double[(2*gates+1)*Directions];
            _best=new double[_end.Length];
        }

        private int Bin(double x)=>x<=0 ? 0 : x*_scale>=63 ? 63 : (int)(x*_scale);

        // Index of the least significant set bit on runtimes without
        // System.Numerics.BitOperations.
        private static readonly int[] Index={0,1,28,2,29,14,24,3,30,22,20,15,25,17,4,8,
            31,27,13,23,21,19,16,7,26,12,18,6,11,5,10,9};

        // Every direction is only a necessary inequality. A failed
        // inequality separates the entire disk from the reachable set.
        private bool Contact(double[] lower)
        {
            for (int j=0;j<Directions;j++) if (lower[j]>_at[j]) return false;
            return true;
        }

        private bool Visit()
        {
            for (int i=0;i<_goals.Length;i++)
                if (!_met[i] && Contact(_goals[i]))
                {
                    _met[i]=true;
                    if (--_remaining==0) return true;
                }
            if (_queued==_gates.Length) return false;
            int a=Bin(_at[0]),b=64+Bin(_at[1]),c=128+Bin(_at[2]),d=192+Bin(_at[3]);
            for (int w=0;w<_open.Length;w++)
            {
                int offset=w*256;
                var bits=_open[w]&_bins[offset+a]&_bins[offset+b]&_bins[offset+c]&_bins[offset+d];
                while (bits!=0)
                {
                    uint bit=bits & unchecked(0u-bits);
                    bits^=bit;
                    int i=w*32+Index[unchecked(bit*0x077CB531u)>>27];
                    if (!Contact(_gates[i])) continue;
                    _open[w]^=bit;
                    _queue[_queued++]=i;
                }
            }
            return false;
        }

        internal int VariationFloor(SearchRequest request,Shape shape,double alignment,double step)
        {
            if (_gates.Length!=0 || !(_radial>0)) return 0;
            var scores=VariationCache.GetValue(request.World,_=>new Variation(shape,_swamp));
            return scores.Grains(_radial,_count,alignment,step,request.World.PourDegreesPerUnit);
        }

        internal bool Reachable(double degrees,double bias)
        {
            var blocks=_blocks;
            Project(_shape,degrees,bias,_swamp,blocks);
            _remaining=_goals.Length;
            Array.Clear(_met,0,_met.Length);
            Array.Fill(_end,-1d);
            Array.Clear(_end,0,Directions);
            for (int piece=0;piece<_count;piece++)
            {
                // The first state is the base. Other states are grouped
                // by the last portal's entry or exit, never by visit count.
                Array.Copy(_end,_best,_end.Length);
                for (int b=0;b<blocks.Length;b+=Directions)
                {
                    _queued=0;
                    Array.Fill(_open,uint.MaxValue);
                    for (int i=0;i<_end.Length;i+=Directions)
                    {
                        if (_end[i]<0) continue;
                        for (int j=0;j<Directions;j++)
                        {
                            var segment=blocks[b+j];
                            double from=_end[i+j];
                            _at[j]=Math.Max(from+segment.Prefix,segment.Anywhere);
                            _end[i+j]=Math.Max(from+segment.Total,segment.Suffix);
                            _best[i+j]=Math.Max(_best[i+j],_at[j]);
                        }
                        if (Visit()) return true;
                    }
                    // Contact anywhere permits an arbitrary point of the
                    // entire entry disk or the exit, followed by any suffix
                    // of this block. Resolve the closure before advancing:
                    // arcs, pulses, repeated entries and free pours may chain.
                    for (int q=0;q<_queued;q++)
                    for (int side=0;side<2;side++)
                    {
                        int id=_queue[q]*2+side, row=(id+1)*Directions;
                        var start=_departure[id];
                        for (int j=0;j<Directions;j++)
                        {
                            _at[j]=start[j]+blocks[b+j].Anywhere;
                            _end[row+j]=Math.Max(_end[row+j],start[j]+blocks[b+j].Suffix);
                            _best[row+j]=Math.Max(_best[row+j],_at[j]);
                        }
                        if (Visit()) return true;
                    }
                }
                // Any native grind prefix may precede a new skirt, even
                // where that prefix is shorter than the unground portion.
                Array.Copy(_best,_end,_end.Length);
            }
            return false;
        }
    }
}
