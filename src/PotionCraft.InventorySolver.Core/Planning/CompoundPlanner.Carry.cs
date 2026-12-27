using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        internal static bool SimilarBend(Stop a,Stop b)
        {
            if (a.Tail is not {} x || b.Tail is not {} y) return a.Tail==b.Tail;
            return Math.Abs(x.Length-y.Length)<.35f &&
                x.AtDistance(.5f*x.Length).DistanceTo(y.AtDistance(.5f*y.Length))<.25f;
        }

        // Protect different queues. Among duplicates remove the most
        // expensive before reducing the number of distinct shapes.
        internal static void KeepPrefix(List<Stop> pool,Stop point,int capacity)
        {
            pool.Add(point);
            pool.Sort((a,b)=>a.Cost.CompareTo(b.Cost));
            if (pool.Count<=capacity) return;
            int seen=0,remove=-1;
            for (int i=0;i<pool.Count;++i)
            {
                int kind=1<<GeometryClass(pool[i]);
                if ((seen&kind)!=0) remove=i;
                seen|=kind;
            }
            pool.RemoveAt(remove<0 ? capacity : remove);
        }

        // Price envelope for retaining paid tails. A draw at an intermediate
        // cut acts on the rest of the queue, not just on the current bottle.
        // Keep this optimistic estimate separate from admission/replay.
        internal double TailQuote(Point2 at, Polyline tail, Point2 goal, float angle,
            Func<Point2,double> distance, double bound)
        {
            if (tail.Length<4 || bound<=0) return bound;
            var tip=at+tail.End;
            int cuts=Math.Clamp((int)Math.Ceiling(tail.Length/4),2,9);
            double best=bound;
            for (int i=0;i<=cuts;++i)
            {
                var arc=tail.Length*i/cuts;
                var along=tail.AtDistance(arc);
                var start=at+along;
                var ray=_home-start;
                float length2=Point2.Dot(ray,ray);
                if (length2<.0001f) continue;
                var rest=tail.End-along;
                var fraction=Math.Clamp(Point2.Dot(goal-tip,ray)/length2,0,1);
                if (fraction<.0001f) continue;
                var end=start+ray*fraction;
                float turn=_request.RotatePathOnPour && angle!=_world.BaseAngle ?
                    BrewingSimulator.PourRotation(start,end,_home,angle,_world.BaseAngle,_world.PourDegreesPerUnit) : 0;
                var bend=turn==0 ? rest : rest.Rotate(turn);
                best=Math.Min(best,distance(end+bend));
            }
            // Preserve exploration of less optimistic states too. Access
            // through obstacles and turning at a vortex remain unproved.
            return .26*bound + .74*best;
        }

        // Keep paid paths separate from empty bottles. In particular, never
        // feed one to the ordinary move generator, which assumes an empty pot.
        internal sealed class CarryPool
        {
            private readonly List<(Stop State, double Score)> _pool = new();
            private readonly Point2 _goal;
            private readonly Func<Point2,double> _distance;
            private readonly int _capacity;
            private readonly EffectTour? _tour;
            internal CarryPool(Point2 goal, Func<Point2,double> distance, int capacity, EffectTour? tour = null)
            { _goal=goal; _distance=distance; _capacity=capacity; _tour=tour; }

            internal int Count => _pool.Count;
            internal void Remember(Stop p)
            {
                if (p.Tail is not { Length: > .08f } path) return;
                var middle = path.AtDistance(.5f*path.Length);
                // A tip, an interior bend and the current position can have
                // different access to water/portals. This is a ranking only.
                var best = Math.Min(_distance(p.At+middle),_distance(p.At+path.End));
                best = Math.Min(best, _distance(p.At)+.1*_goal.DistanceTo(p.At));
                if (_tour!=null) best=_tour.TailQuote(p.At,path,_goal,p.Angle,_distance,best);
                double score = p.Cost + 2.6*best + 4*(1-p.Health);
                if (_pool.Count==_capacity && score>=_pool[^1].Score) return;
                int index=0;
                for (int i=0;i<_pool.Count;i++)
                {
                    var other=_pool[i].State;
                    var rest=other.Tail!;
                    if (other==p) return;
                    if (other.At.DistanceTo(p.At)<.25f &&
                        Math.Abs(TierRules.DeltaAngle(other.Angle,p.Angle))<.75f &&
                        Math.Abs(other.Health-p.Health)<.05f && rest.End.DistanceTo(path.End)<.25f &&
                        SimilarBend(other,p))
                    {
                        if (_pool[i].Score<=score) return;
                        _pool.RemoveAt(i);
                        break;
                    }
                    if (_pool[i].Score<score) index++;
                }
                _pool.Insert(index,(p,score));
                if (_pool.Count>_capacity) _pool.RemoveAt(_capacity);
            }

            internal Stop? Take(int variant)
            {
                if (Count==0) return null;
                int i=variant%3==0 ? variant%Count : 0;
                var p=_pool[i].State;
                _pool.RemoveAt(i);
                return p;
            }
        }

        // Intersection of the home ray with the requested line of travel.
        // Parallel rays have no lateral steering authority.
        internal static float CoursePull(Point2 at, Point2 home, Point2 anchor, Point2 direction)
        {
            var inward=home-at;
            float cross=Point2.Cross(inward,direction);
            if (Math.Abs(cross)<1e-5f) return 0;
            return Math.Clamp(Point2.Cross(anchor-at,direction)/cross,0,1);
        }

        private sealed partial class LegSearch
        {
            // Look ahead with radial compensation. The virtual positions
            // only select ingredients; Queue and Travel reconstruct actual
            // movements from the unmodified bottle, including its old tail.
            private Stop? LayCourse(Stop from,Point2 aim,int variant)
            {
                if (from.Count>=_tour._options.MaxIngredients || _tour._ordinary.Length==0) return null;
                var direction=aim-from.At;
                if (direction.Length<.1f) return null;
                direction/=direction.Length;
                var at=from.At+(from.Tail?.End??default);
                var picks=new List<Material>();
                var grind=new List<float>();
                double cost=from.Cost;
                float gap=at.DistanceTo(aim);
                while (gap>.25f && from.Count+picks.Count<_tour._options.MaxIngredients && !_expired())
                {
                    Material? choice=null;
                    float ratio=0, amount=0;
                    Point2 landing=default;
                    foreach (var m in _tour._ordinary)
                    {
                        if (cost+m.Item.BasePrice>_limit) break;
                        if (m.Item.Count<=from.Count+picks.Count)
                        {
                            int left=m.Item.Count;
                            foreach (var pick in picks) if (pick==m) left--;
                            for (var s=from;s!=null && left>0;s=s.Parent)
                                if (s.Step?.Action==RecipeAction.Ingredient && s.Step.IngredientId==m.Item.Id) left--;
                            if (left<=0) continue;
                        }
                        foreach (var t in m.Profile.Templates)
                        {
                            var tip=at+t.Path.End;
                            var pull=CoursePull(tip,_home,from.At,direction);
                            var adjusted=tip+(_home-tip)*pull;
                            if (tip.DistanceTo(aim)<adjusted.DistanceTo(aim)) adjusted=tip;
                            var gain=gap-adjusted.DistanceTo(aim);
                            if (gain<.15f) continue;
                            var value=(float)(gain/(m.Item.BasePrice+.3*(variant%4)));
                            if (value<=ratio) continue;
                            ratio=value; choice=m; amount=t.Grind; landing=adjusted;
                        }
                    }
                    if (choice==null) break;
                    picks.Add(choice); grind.Add(amount);
                    cost+=choice.Item.BasePrice;
                    at=landing;
                    gap=at.DistanceTo(aim);
                    if (variant%3==0 && picks.Count>=2) break;
                }
                if (_expired() || picks.Count==0 || picks.Count==1 && from.Tail==null) return null;
                return Queue(from,picks.ToArray(),grind.ToArray(),new float[picks.Count]);
            }

            // A small whole-path rotation can align an interior bend with
            // a gate or effect. Price the rounded grains and rotate the real
            // remainder. A later opposite turn must be paid independently.
            private Stop? AlignCourse(Stop p,Point2 aim)
            {
                if (p.Tail==null || _tour._salts.Length==0) return null;
                var delta=aim-p.At;
                if (delta.Length<.5f) return null;
                double best=double.PositiveInfinity;
                InventoryEntry? salt=null;
                int grains=0;
                float original=float.PositiveInfinity;
                foreach (var v in p.Tail.Points)
                {
                    float gap=v.DistanceTo(delta);
                    original=Math.Min(gap,original);
                    if (Math.Abs(v.Length-delta.Length)>.6f) continue;
                    float angle=MathF.Atan2(Point2.Cross(v,delta),Point2.Dot(v,delta))*180/MathF.PI;
                    foreach (var s in _tour._salts)
                    {
                        float unit=Unit(s);
                        if (Math.Abs(unit)<1e-6f || unit*angle<=0) continue;
                        int n=(int)Math.Round(angle/unit);
                        if (n<1 || n>s.Count || n*s.BasePrice>_tour._ordinary[0].Item.BasePrice) continue;
                        double merit=v.Rotate(n*unit).DistanceTo(delta)+n*s.BasePrice*.18;
                        if (merit>=best) continue;
                        best=merit; grains=n; salt=s;
                    }
                }
                return salt!=null && best+.04<original ? Turn(p,salt,grains) : null;
            }

            // Follow a line by repeated partial stirring and radial corrections.
            // A single correction may increase the endpoint error. Each pass
            // consumes real arc, so this also works for very long queues.
            private void FollowCourse(Stop start,Point2 aim,int variant,Action<Stop> visit)
            {
                var direction=aim-start.At;
                if (direction.Length<.1f) return;
                direction/=direction.Length;
                var p=start;
                float slack=.18f+.14f*(variant%5);
                while (p.Tail is { Length: > .04f } path && !_expired())
                {
                    var delta=aim-p.At;
                    if (Point2.Dot(delta,direction)<-.5f) return;
                    float cut=path.Length;
                    // Take a cut as soon as water can remove a significant
                    // sideways deviation, or before passing the aim plane.
                    for (int i=1;i<path.Points.Count;i++)
                    {
                        var arc=path.ArcAt(i);
                        if (arc<.12f) continue;
                        var q=p.At+path.Points[i];
                        float side=Math.Abs(Point2.Cross(q-start.At,direction));
                        if (Point2.Dot(q-aim,direction)>=0 ||
                            side>=slack && CoursePull(q,_home,start.At,direction)>0)
                        { cut=arc; break; }
                    }
                    var moved=Travel(p,null,stop:cut);
                    if (moved==null)
                    {
                        // A bone wall may precede the desired bend. Stay on
                        // the surviving prefix and recompute from that point.
                        while (moved==null && cut>.18f && !_expired())
                            moved=Travel(p,null,stop:cut*=.5f);
                    }
                    if (moved==null || moved.Tail!=null && moved.Tail.Length>=path.Length-.01f) return;
                    visit(moved);
                    var ray=_home-moved.At;
                    float pull=CoursePull(moved.At,_home,start.At,direction);
                    if (pull*ray.Length>.035f)
                    {
                        Stop? adjusted=null;
                        for (float fraction=pull;fraction*ray.Length>.035f && !_expired();fraction*=.5f)
                        {
                            if (Point2.Dot(moved.At+ray*fraction-aim,direction)>.15f) continue;
                            adjusted=Pour(moved,moved.At+ray*fraction);
                            if (adjusted!=null) break;
                        }
                        if (adjusted!=null)
                        {
                            FreeMoves++;
                            adjusted.Trace?.Mark(Stage.Guided);
                            moved=adjusted;
                            visit(moved);
                        }
                    }
                    p=moved;
                }
            }
        }
    }
}
