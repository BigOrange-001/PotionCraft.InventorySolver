using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    private sealed partial class SkirtTour
    {
        // In slow-regenerating bases two arrivals at one cell can have
        // very different futures. The grid picks a sequence of waypoints,
        // preserving detours that restore health. No grid move is a step
        // in the result: turn, stir and pour all use the real simulator.
        private sealed class Crossing
        {
            internal int Cell;
            internal float Health,Cost;
            internal Crossing? Prior;
        }

        // The route grid keeps whichever terrain is most dangerous. Healing
        // rings can overlap weak bones, so preserve that channel separately.
        private HashSet<int>? _healing;
        private HashSet<int> Healing(MapObstacleGrid grid)
        {
            if (_healing!=null) return _healing;
            _healing=new HashSet<int>();
            foreach (var zone in _world.Map.Zones)
            {
                if (zone.Kind!=ZoneKind.Heal) continue;
                float extent=_world.Physics.Radius;
                var bounds=zone.Bounds.Expand(extent);
                int left=(int)Math.Floor((bounds.MinX-grid.Bounds.MinX)/grid.CellSize);
                int right=(int)Math.Floor((bounds.MaxX-grid.Bounds.MinX)/grid.CellSize);
                int bottom=(int)Math.Floor((bounds.MinY-grid.Bounds.MinY)/grid.CellSize);
                int top=(int)Math.Floor((bounds.MaxY-grid.Bounds.MinY)/grid.CellSize);
                for (int i=Math.Max(0,left);i<=Math.Min(right,grid.Width-1);i++)
                for (int j=Math.Max(0,bottom);j<=Math.Min(top,grid.Height-1);j++)
                    if (zone.IntersectsCircle(grid.Centre(i,j),extent)) _healing.Add(i+j*grid.Width);
            }
            return _healing;
        }

        // Wine recovers over travelled distance even in an ordinary clear
        // patch. A short outward stir and a draw back can refill the bottle
        // before trying to cross the next belt of weak bones.
        private Step Rest(Step p)
        {
            if (p.Action is not {Action:RecipeAction.Collect} s ||
                _request.Compound?.Find(s.IngredientId) is not {} prior) return p;
            var center=prior.Target.Position;
            var ray=center-_origin;
            ray/=Math.Max(.001f,ray.Length);
            while (p.Health<.94f && !_expired())
            {
                if (p.Tail.Length<.005f && p.Count<_request.RemainingSkirts) p=Throw(p,1);
                Step? best=null;
                float gain=.0005f;
                void Offer(Step? q)
                {
                    if (q==null) return;
                    float value=q.Health-p.Health-.000015f*(q.Grains-p.Grains);
                    if (value<=gain) return;
                    best=q;gain=value;
                }
                foreach (float offset in new[]{-.95f,.85f,0,1.28f})
                {
                    var to=center+ray*offset;
                    float draw=DrawDistance(p.At,to,_origin);
                    if (draw>.10f) Offer(Draw(p,draw));
                    if (p.Tail.Length<.005f) continue;
                    var dir=to-p.At;
                    float arc=Cut(p.Tail,dir.Length);
                    if (arc>.01f && arc<dir.Length+.28f &&
                        Turn(p,Dose(Angle(p.Tail.AtDistance(arc),dir))) is {} turn)
                        Offer(Stir(turn,arc));
                }
                if (p.Tail.Length>.005f)
                {
                    float n=Math.Min(p.Tail.Length,.63f);
                    if (Turn(p,Dose(Angle(p.Tail.AtDistance(n),center-p.At))) is {} pivot)
                        Offer(Stir(pivot,n));
                }
                if (best==null || best.Health<=p.Health+.0005f) break;
                p=best;
            }
            return p;
        }

        private List<Point2>? RecoveryCourse(Step start,Guide guide,bool last)
        {
            var grid=MapObstacleGrid.ForWorld(_world);
            var home=_world.BasePosition;
            var point=guide.Target;
            var physics=_world.Physics;
            var healing=Healing(grid);
            int stride=2+_pass%2;
            var side=grid.Width;
            int x=(int)Math.Floor((start.At.X-grid.Bounds.MinX)/grid.CellSize);
            int y=(int)Math.Floor((start.At.Y-grid.Bounds.MinY)/grid.CellSize);
            if ((uint)x>=grid.Width || (uint)y>=grid.Height) return null;
            Point2 At(int index)=>grid.Centre(index%side,index/side);
            var queue=new MinPriorityQueue<Crossing>();
            var best=new Dictionary<int,float>();
            float preference=.76f+.22f*(float)_rng.NextDouble();
            var floor=_reserve+.04f;
            void Add(int cell,float health,float cost,Crossing? prior)
            {
                if (health<floor || cost>Remaining(start)*1.7f+5) return;
                var at=At(cell);
                var gap=guide.Gap(at,point);
                float rank=cost+.22f*at.DistanceTo(point)+preference*gap;
                queue.Push(new Crossing {Cell=cell,Health=health,Cost=cost,Prior=prior},
                    rank+(1-health)*(.3f+_pass%4));
            }
            Add(y*side+x,start.Health,0,null);
            int visited=0;
            Crossing? closest=null;
            while (visited++<48000 && queue.TryPop(out var current,out _))
            {
                if ((visited&255)==0 && _expired()) return null;
                if (best.TryGetValue(current.Cell,out var old) && old>=current.Health-.045f) continue;
                best[current.Cell]=current.Health;
                var at=At(current.Cell);
                if (at.DistanceTo(point)<guide.Radius-.15f)
                {
                    if (closest==null || current.Health>closest.Health) closest=current;
                    if (last || current.Health>.42f) break;
                }
                int cx=current.Cell%side,cy=current.Cell/side;
                for (int dx=-1;dx<=1;dx++)
                for (int dy=-1;dy<=1;dy++)
                {
                    if (dx==0 && dy==0 || (uint)(cx+dx*stride)>=side || (uint)(cy+dy*stride)>=grid.Height) continue;
                    float hp=current.Health;
                    float travel=grid.CellSize*(dx*dy==0 ? 1 : 1.41421356f);
                    int index=current.Cell;
                    float risk=0;
                    for (int i=0;i<stride;i++)
                    {
                        index+=dx+side*dy;
                        var tile=grid.Costs[index];
                        if (float.IsInfinity(tile)) { hp=0; break; }
                        float change=tile<1 ? physics.Heal : tile==1 ? physics.Regeneration :
                            tile<20 ? physics.Weak : physics.Strong;
                        if (tile>=1 && healing.Contains(index)) change+=physics.Heal;
                        if (change<0) risk-=change*travel;
                        hp=Math.Min(1,hp+change*travel);
                        if (hp<floor) break;
                    }
                    if (hp<floor || best.TryGetValue(index,out var seen) && hp<=seen+.045f) continue;
                    var to=At(index);
                    var gap=ReachabilityFloor.Gap(at-home,to-home);
                    var price=gap*.76f+travel*stride*.24f+risk*(1+_pass%3);
                    Add(index,hp,current.Cost+price,current);
                }
            }
            if (closest==null) return null;
            var course=new List<Point2>();
            for (var p=closest;p.Prior!=null;p=p.Prior) course.Add(At(p.Cell));
            course.Reverse();
            return course;
        }

        private void FollowCourse(Step p,Guide guide,bool last,Action<Step> offer,Func<bool> stop)
        {
            var marks=RecoveryCourse(p,guide,last);
            if (marks==null || marks.Count==0) return;
            int cursor=0;
            int span=3+2*(_pass%4);
            while (cursor<marks.Count && !stop() && !_expired())
            {
                if (p.Tail.Length<.005f && p.Count<_request.RemainingSkirts) p=Throw(p,1);
                int end=Math.Min(marks.Count-1,cursor+span);
                Step? best=null;
                float loss=float.PositiveInfinity;
                int next=cursor;
                for (int i=end;i>=cursor;i--)
                {
                    var target=marks[i];
                    float draw=DrawDistance(p.At,target,_origin);
                    var q=p;
                    if (draw>.15f && Draw(p,draw) is {} wet) q=wet;
                    float length=q.At.DistanceTo(target);
                    if (length>.12f)
                    {
                        if (q.Tail.Length<.005f) continue;
                        float arc=Cut(q.Tail,length);
                        if (arc>length+.38f && i>cursor) continue;
                        bool shortStep=arc<=.005f || arc>length+.38f;
                        if (shortStep) arc=Math.Min(Math.Min(q.Tail.Length,length),Span(q.Tail));
                        int dose=Dose(Angle(q.Tail.AtDistance(arc),target-q.At));
                        if (Turn(q,dose) is not {} rotated || Stir(rotated,arc) is not {} moved) continue;
                        q=moved;
                    }
                    if (q==p) continue;
                    float score=(end-i)*.22f+q.At.DistanceTo(target)+Math.Max(0,.7f-q.Health)*4f+(q.Grains-p.Grains)*.00045f;
                    if (score>=loss) continue;
                    loss=score;
                    best=q;
                    next=q.At.DistanceTo(target)<.18f ? i+1 : i;
                }
                if (best==null) return;
                if (next==cursor && best.At.DistanceTo(marks[cursor])>=p.At.DistanceTo(marks[cursor])-.002f)
                {
                    if (best.Tail.Length>.005f) return;
                }
                cursor=next;
                p=best;
                offer(p);
            }
        }
    }
}
