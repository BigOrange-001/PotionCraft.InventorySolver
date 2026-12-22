using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    private HealthField? Recovery()
    {
        if (_world.Physics.InstantRegeneration || _options.BudgetSeconds<1 || _options.MemoryMiB<128 ||
            _world.Map.Zones.Count==0) return null;
        var shared=_lane.Shared;
        lock (shared.HealthGate)
        {
            Check();
            return shared.Recovery ??= new HealthField(_world,_request.Snapshot.Brew!.Position,_target,Check);
        }
    }

    // A distance field indexed by both position and remaining health. An
    // edge is evaluated backwards: how much health must the bottle have
    // before taking it? A shorter route needing more health does not evict
    // a longer, safer one. This only guides proposals; final replay uses
    // native movement and unquantized health.
    internal sealed class HealthField
    {
        private const int Levels=80;
        private readonly Point2 _origin;
        private readonly int _w,_h;
        private readonly float _step;
        private readonly float[] _rate,_dist;
        private readonly int[] _next;

        internal HealthField(WorldSnapshot world,Point2 start,Point2 goal,Action check)
        {
            const float margin=11;
            _origin=new Point2(Math.Min(start.X,goal.X)-margin,Math.Min(start.Y,goal.Y)-margin);
            var dx=Math.Abs(goal.X-start.X)+margin*2;
            var dy=Math.Abs(goal.Y-start.Y)+margin*2;
            _step=Math.Max(.5f,Math.Max(dx,dy)/120f);
            _w=(int)MathF.Ceiling(dx/_step)+1;
            _h=(int)MathF.Ceiling(dy/_step)+1;
            _rate=new float[_w*_h];
            _dist=new float[_rate.Length*Levels];
            _next=new int[_dist.Length];
            Array.Fill(_dist,float.PositiveInfinity);
            Array.Fill(_next,-1);
            var physics=world.Physics;
            var list=new List<ZoneShape>();
            var seen=new HashSet<int>();
            var index=world.SpatialIndex;
            for (int i=0;i<_rate.Length;i++)
            {
                if ((i&255)==0) check();
                var p=Center(i);
                var r=physics.Radius+physics.BoxSkin;
                index.Query(Bounds2.Segment(p,p).Expand(r),list,seen);
                bool hard=false,heal=false,strong=false,weak=false;
                foreach (var z in list)
                {
                    if (!z.IntersectsCircle(p,physics.Radius)) continue;
                    switch (z.Kind)
                    {
                        case ZoneKind.Excluded: case ZoneKind.ForcefieldEdge: hard=true; break;
                        case ZoneKind.Strong: strong=true; break;
                        case ZoneKind.Weak: weak=true; break;
                        case ZoneKind.Heal: heal=true; break;
                    }
                }
                _rate[i]=hard ? float.NegativeInfinity : (heal ? physics.Heal : 0)+
                    (strong ? physics.Strong : weak ? physics.Weak : heal ? 0 : physics.Regeneration);
            }
            var open=new RadixDistanceQueue();
            void Reach(int cell,int demand,int next,float distance)
            {
                var at=cell*Levels+demand;
                if (distance>=_dist[at]-.0001f) return;
                // More health can always take the same continuation.
                for (int k=at;k<(cell+1)*Levels && distance<_dist[k];k++)
                {
                    _dist[k]=distance;
                    _next[k]=next;
                }
                open.Push(at,distance);
            }
            Reach(Cell(goal),1,-1,0);
            int visits=0;
            while (open.TryPop(out int state,out float distance))
            {
                if ((visits++&2047)==0) check();
                if (_dist[state]<distance) continue;
                int cell=state/Levels;
                int level=state%Levels;
                if (level>0 && _dist[state-1]<=distance) continue;
                int x=cell%_w,y=cell/_w;
                for (int j=-1;j<=1;j++)
                for (int i=-1;i<=1;i++)
                {
                    if (i==0 && j==0 || (uint)(x+i)>=_w || (uint)(y+j)>=_h) continue;
                    int from=cell+j*_w+i;
                    float length=_step*(i*j==0 ? 1 : 1.41421356f);
                    float change=(_rate[cell]+_rate[from])*(.5f*length);
                    if (!float.IsFinite(change)) continue;
                    int need=Math.Max(0,level-(int)MathF.Round(change*Levels));
                    if (need>=Levels) continue;
                    Reach(from,need,state,distance+length*(1+Math.Max(0,-change)*.16f));
                }
            }
        }

        private Point2 Center(int cell) => _origin+new Point2(cell%_w,cell/_w)*_step;
        private int Cell(Point2 p)
        {
            var a=(p-_origin)/_step;
            int x=(int)MathF.Round(a.X),y=(int)MathF.Round(a.Y);
            return (uint)x>=_w || (uint)y>=_h ? -1 : y*_w+x;
        }
        private int State(Point2 p,float health) =>
            Cell(p)*Levels+Math.Clamp((int)(health*Levels)-1,0,Levels-1);

        internal float Distance(Point2 p,float health)
        {
            var state=State(p,health);
            return state<0 ? float.PositiveInfinity : _dist[state];
        }

        internal Point2 Waypoint(Point2 p,float health,float ahead,Point2 fallback)
        {
            var state=State(p,health);
            if (state<0 || !float.IsFinite(_dist[state])) return fallback;
            var limit=_dist[state]-ahead;
            while (_dist[state]>limit && _next[state]>=0) state=_next[state];
            return Center(state/Levels);
        }

        // Three short quadrature probes estimate the incoming health for
        // ordering. Neither an impossible estimate nor a missed island is a veto.
        internal float Estimate(Point2 from,Point2 to,float hp)
        {
            var step=(to-from)/3f;
            var d=step.Length;
            for (int j=0;j<3;j++)
            {
                int cell=Cell(from+step*(j+.5f));
                if (cell>=0) hp=Math.Clamp(hp+d*_rate[cell],0,1);
            }
            return hp;
        }
    }
}
