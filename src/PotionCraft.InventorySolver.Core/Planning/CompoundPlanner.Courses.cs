using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // Continue a best-first search across purchases, with no leg
        // boundary. A single stroke may satisfy several outstanding
        // constraints and cross a portal before another purchase is due.
        internal sealed class Courses
        {
            private readonly List<Course> _streams=new();
            private readonly List<Stop[]> _routes=new();
            private int _turn;
            internal void Add(Stop[] path)
            {
                _routes.Insert(0,path);
                if (_routes.Count>5) _routes.RemoveAt(5);
            }

            // Each stream has a single owner for the duration of the wave.
            // One always starts independently. Other streams may also
            // branch before an actual throw, including from a loaded pot.
            internal Course[] Take(EffectTour tour,EffectGoal[] goals,int count,double limit)
            {
                if (count==0) return Array.Empty<Course>();
                ++_turn;
                while (_streams.Count<count) _streams.Add(new Course(_streams.Count));
                var start=tour._request.Snapshot.Brew!;
                for (int k=0;k<count;k++)
                {
                    var stream=_streams[k];
                    if (stream.Restart)
                    {
                        stream.Reset();
                        stream.Push(tour,new Stop(start.Position,start.Health,angle:start.Angle),
                            (1<<goals.Length)-1,tour.Fare(start.Position,goals[k%goals.Length]));
                    }
                    if (_routes.Count==0 || k==0 && (count>1 || _turn%3!=0)) continue;
                    var path=_routes[(_turn+k)%_routes.Count];
                    var cuts=new List<(Stop p,int mask)>();
                    int mask=(1<<goals.Length)-1;
                    for (int i=1;i<path.Length;i++)
                    {
                        var s=path[i].Step!;
                        if (s.Action==RecipeAction.Collect)
                        {
                            var goal=tour._request.Compound!.Find(s.IngredientId);
                            int bit=Array.IndexOf(goals,goal);
                            if (bit<0) break;
                            mask &= ~(1<<bit);
                        }
                        else if (s.Action==RecipeAction.Ingredient && path[i-1].Count>0 &&
                            path[i-1].Cost+tour._ordinary[0].Item.BasePrice<limit+.001)
                            cuts.Add((path[i-1],mask));
                    }
                    if (cuts.Count==0) continue;
                    int back=1+((_turn+k*5)%Math.Min(cuts.Count,12));
                    if (k%3==2 || _turn%7==0) back=1+(_turn*7+k)%cuts.Count;
                    var cut=cuts[^back];
                    if (cut.mask!=0) stream.Push(tour,cut.p,cut.mask,0);
                }
                return _streams.Take(count).ToArray();
            }
        }

        internal sealed class Course
        {
            private readonly struct Node
            {
                internal readonly Stop Pot;
                internal readonly int Left;
                internal readonly (int,int,int,int,int,int,int) Key;
                internal Node(Stop pot,int left,(int,int,int,int,int,int,int) key)
                { Pot=pot; Left=left; Key=key; }
            }
            private readonly MinPriorityQueue<Node> _best=new(),_far=new();
            private readonly Dictionary<(int,int,int,int,int,int,int),(double cost,Stop? head)> _seen=new();
            private readonly int _id;
            private int _pops;
            internal int Phase { get; private set; }
            internal Course(int id) { _id=id; Phase=id; }
            internal bool Restart => _best.Count+_far.Count==0 || _seen.Count>=2600 || _pops>=820;
            internal void Reset()
            {
                _seen.Clear();
                while (_best.TryPop(out _,out _)) { }
                while (_far.TryPop(out _,out _)) { }
                if (_pops>0) Phase+=7;
                _pops=0;
            }

            internal void Push(EffectTour tour,Stop p,int left,double quote)
            {
                if (!double.IsFinite(quote) || _seen.Count>=3000) return;
                float scale=1.35f+Phase%4*.48f;
                int Cell(float x)=>(int)Math.Round(scale*x);
                int tail=p.Tail==null ? 0 : HashCode.Combine(Cell(p.Tail.End.X),Cell(p.Tail.End.Y),
                    Cell(p.Tail.Length),GeometryClass(p));
                var key=(left,Cell(p.At.X),Cell(p.At.Y),Cell(p.Angle/9),tail,
                    tour.Supply(p),Math.Min(2,(int)(p.Health*3)));
                if (_seen.TryGetValue(key,out var old) && old.cost<=p.Cost+.001) return;
                _seen[key]=(p.Cost,p);
                var node=new Node(p,left,key);
                double h=quote+3*(1-p.Health);
                _best.Push(node,(float)(p.Cost+h*(1.12+.12*(Phase%4))),p.Cost);
                _far.Push(node,(float)(.36*p.Cost+h),p.Cost);
            }

            internal Stop? Pop(double limit,out int left)
            {
                var heap=(++_pops+_id)%4==0 ? _best : _far;
                while (_best.Count+_far.Count>0)
                {
                    if (!heap.TryPop(out var node,out _))
                    {
                        heap=heap==_best ? _far : _best;
                        continue;
                    }
                    if (_seen[node.Key].head!=node.Pot) continue;
                    _seen[node.Key]=(node.Pot.Cost,null);
                    if (node.Pot.Cost>limit+.001) continue;
                    left=node.Left;
                    return node.Pot;
                }
                left=0;
                return null;
            }
        }

        private sealed partial class LegSearch
        {
            internal int CoursePops,CoursePurchases,CourseFree,CourseContacts;

            internal List<Stop> Sail(Course course,EffectGoal[] goals)
            {
                var done=new List<Stop>();
                bool fixedOrder=_tour._request.Compound!.FixedOrder;
                int n=goals.Length;
                var remaining=new double[1<<n,n];
                var ids=goals.Select(g=>_corridor?.Source(g.Target.Position) ?? 0).ToArray();
                int phase=course.Phase;
                double best=_limit;
                // Directed set-to-go estimate. It is used for queue order
                // only. Costs of observed pickup-to-pickup edges play no role.
                double Price(Point2 at,int j)
                {
                    var goal=goals[j];
                    float h=float.PositiveInfinity;
                    if (phase%3!=1 && _tour._cache.Paid.TryGetValue(goal,out var paid))
                        h=paid.Cost(at);
                    if (!float.IsFinite(h) && _corridor!=null) h=_corridor.Price(ids[j],at);
                    var target=goal.Target.Position;
                    if (!float.IsFinite(h)) h=2*_tour.Gap(at,target);
                    return h+.25*Math.Min(9,at.DistanceTo(target));
                }
                for (int mask=1;mask<1<<n;mask++)
                    for (int i=0;i<n;i++)
                    {
                        double b=double.PositiveInfinity;
                        for (int j=0;j<n;j++)
                        {
                            int bit=1<<j;
                            if ((mask&bit)==0) continue;
                            b=Math.Min(b,Price(goals[i].Target.Position,j)+remaining[mask^bit,j]);
                            if (fixedOrder) break;
                        }
                        remaining[mask,i]=b;
                    }

                double Quote(Point2 at,int mask,out int target)
                {
                    target=0;
                    double b=double.PositiveInfinity;
                    for (int i=0;i<n;++i)
                    {
                        int bit=1<<i;
                        if ((mask&bit)==0) continue;
                        double h=Price(at,i)+remaining[mask^bit,i];
                        if (h<b) { target=i; b=h; }
                        if (fixedOrder) break;
                    }
                    return b;
                }
                bool Finished(Stop p,int left)
                {
                    if (left!=0) return false;
                    if (p.Cost<=best+.001)
                    {
                        done.Add(p);
                        best=p.Cost;
                    }
                    return true;
                }
                int fuel=0;
                var radii=new float[n];
                for (int i=0;i<n;i++)
                {
                    var g=goals[i];
                    float r=AimRadius(_world,g,g.Target.Rotation,out var outer);
                    radii[i]=g.Tier==1 ? g.Radius-ContactMargin : g.Tier==2 ? r : outer*.55f;
                }
                bool Hit(Stop? at,int left,int i,int depth)
                {
                    if (at==null || fuel<=0) return false;
                    var g=goals[i];
                    float d=at.At.DistanceTo(g.Target.Position);
                    if (d>g.Radius+_world.Physics.Offset.Length) return false;
                    var marked=new List<Stop>(1);
                    if (!CollectAt(at,g,null,marked,d,g.Tier>1)) return false;
                    ++CourseContacts;
                    Arrive(marked[0],left^(1<<i),depth+1);
                    return true;
                }
                bool PullIn(Stop p,int left,int i,int depth)
                {
                    var g=goals[i];
                    if (g.Tier==1)
                        return FirstPour(_world,g,p.At,p.Angle,float.MaxValue,out var at,out _) &&
                            Hit(Pour(p,at),left,i,depth);
                    var ray=_home-p.At;
                    if (ray.Length<.02f) return false;
                    var u=ray/ray.Length;
                    var v=g.Target.Position-p.At;
                    var h=Point2.Cross(u,v);
                    float inside=radii[i]*radii[i]-h*h;
                    if (inside<0) return false;
                    var d=Point2.Dot(u,v)-MathF.Sqrt(inside);
                    return d>=.01f && d<=ray.Length && Hit(Pour(p,p.At+u*d),left,i,depth);
                }
                void Arrive(Stop? p,int left,int depth)
                {
                    if (p==null || p.Cost>best+.001 || Finished(p,left) || _expired()) return;
                    if (p.Tail==null && p.Count<_tour._options.MaxIngredients &&
                        p.Cost+_tour._ordinary[0].Item.BasePrice<best+.001)
                        course.Push(_tour,p,left,Quote(p.At,left,out _));
                    if (depth>=7 || --fuel<0) return;
                    ++CourseFree;
                    for (int i=0;i<n;i++)
                    {
                        int bit=1<<i;
                        if ((left&bit)==0) continue;
                        if (!Hit(p,left,i,depth)) PullIn(p,left,i,depth);
                        if (fixedOrder) break;
                    }
                    if (_sim.TouchingVortex(p.At,p.Angle,0) is {} gate &&
                        p.Step?.Action!=RecipeAction.Vortex && _tour._request.AllowVortex)
                        Arrive(Teleport(p,gate),left,depth+1);
                    if (p.Tail!=null && fuel>0)
                        Stroke(p,left,null,1,depth);
                }

                void Stroke(Stop p,int left,Material? herb,float grind,int depth)
                {
                    if (_expired() || fuel<0) return;
                    var path=herb==null ? p.Tail! : herb.Profile.AtGrind(grind);
                    // Probe early events even when the end of this stir
                    // would collide. Travel and Pour use the real controls.
                    for (int i=0;i<n && fuel>0;i++)
                    {
                        int bit=1<<i;
                        if ((left&bit)==0) continue;
                        var g=goals[i];
                        bool Contact(float arc)
                        {
                            if (arc<.01f || fuel<=0) return false;
                            bool ok=Hit(Travel(p,herb,grind,arc),left,i,depth);
                            // Compete with the same contact obtained by a
                            // shorter grind. No ingredient is refunded.
                            if (herb!=null && (left^bit)!=0 && arc<path.Length-.05f &&
                                arc>=herb.Profile.PrefixAt(0).Length)
                                ok|=Hit(Travel(p,herb,herb.Profile.GrindAtArc(arc)),left,i,depth);
                            return ok;
                        }
                        bool direct=g.Tier==1 && FirstStroke(_world,g,p.At,p.Angle,path,path.Length,Contact);
                        if (g.Tier>1 && radii[i]>.001f)
                            direct=ReachabilitySearch.InsideDisk(path,g.Target.Position-p.At,radii[i],
                                .015f,path.Length,Contact);
                        if (!direct && WaterEnvelope.PullThrough(path,p.At,_home,g.Target.Position,
                            radii[i],.018f,null,out float cut,out _) &&
                            Travel(p,herb,grind,cut) is {} pivot)
                            PullIn(pivot,left,i,depth);
                        if (!direct && g.Tier>1 && grind>=.9999f &&
                            Math.Abs(TierRules.DeltaAngle(p.Angle,g.Target.Rotation))>2 &&
                            _tour.Gap(p.At,g.Target.Position)<path.Length+g.Radius)
                            AimStroke(p,herb,g.Target.Position,g.Target.Rotation,null,q=>Hit(q,left,i,depth));
                        if (fixedOrder) break;
                    }
                    if (_tour._request.AllowVortex && fuel>0 && depth<5)
                    {
                        var start=p.At+_world.Physics.Offset.Rotate(p.Angle);
                        foreach (var gate in _tour._gates)
                        {
                            float r=gate.ColliderRadius+_world.Physics.Radius-.125f;
                            var v=gate.ColliderCenter-start;
                            if (!path.Bounds.Expand(r).Contains(v) || v.Length<=r) continue;
                            ReachabilitySearch.InsideDisk(path,v,r,.018f,path.Length,d=>
                            {
                                if (_expired() || fuel<=0) return true;
                                var inlet=Travel(p,herb,grind,d);
                                if (inlet==null || _sim.TouchingVortex(inlet.At,inlet.Angle,0)!=gate) return false;
                                var jump=Teleport(inlet,gate);
                                if (jump==null) return false;
                                Arrive(jump,left,depth+1);
                                return true;
                            });
                        }
                    }
                    Arrive(Travel(p,herb,grind),left,depth+1);
                }

                var choices=new List<(double rank,Material herb,float grind,Point2 draw)>();
                while (!_expired() && CoursePops<210 && !course.Restart &&
                    course.Pop(best,out int left) is {} p)
                {
                    ++CoursePops;
                    fuel=24;
                    Arrive(p,left,0);
                    if (p.Tail!=null || p.Count>=_tour._options.MaxIngredients ||
                        p.Cost+_tour._ordinary[0].Item.BasePrice>=best+.001) continue;
                    Quote(p.At,left,out int next);
                    var goal=goals[next];
                    Point2 dest=goal.Target.Position;
                    var guide=_corridor?.Aim(ids[next],p.At,6) ?? dest;
                    if (_corridor!=null && _corridor.TryDraw(ids[next],p.At,out var draw))
                        Arrive(Pour(p,draw),left,1);
                    choices.Clear();
                    foreach (var herb in _tour._ordinary)
                    {
                        if (p.Cost+herb.Item.BasePrice>best+.001) break;
                        if (!p.Available(herb)) continue;
                        var curve=herb.Profile.Full;
                        void Consider(float grind,Point2 tip,Point2 from)
                        {
                            var end=from+tip;
                            double h=Quote(end,left,out _);
                            double cost=herb.Item.BasePrice;
                            double rank=cost+h*(1.15+.23*(phase%4))+.27*Math.Min(10,end.DistanceTo(guide));
                            if (end.DistanceTo(dest)<goal.Radius) rank-=4;
                            if (_tour.Gap(end,dest)<radii[next]) rank-=2.7;
                            choices.Add((rank,herb,grind,from));
                        }
                        Consider(1,curve.End,p.At);
                        var pull=_tour.ClosestPour(p.At,(phase%2==0 ? dest : guide)-curve.End);
                        if (pull.DistanceTo(p.At)>.15f) Consider(1,curve.End,pull);
                        // A loop can be valuable before its tip. Sample
                        // displacement and the aim, never price by arc length.
                        if (curve.Length<.1f || herb.Item.BasePrice>24 && phase%3!=2) continue;
                        float arc=herb.Profile.PrefixAt(0).Length;
                        float max=float.NegativeInfinity,chosen=0;
                        var direction=guide-p.At;
                        var goalDelta=dest-p.At;
                        if (direction.Length<.1f) direction=goalDelta;
                        direction/=Math.Max(.001f,direction.Length);
                        for (int j=0;j<curve.Points.Count;j+=4)
                        {
                            float d=curve.ArcAt(j);
                            if (d<arc) continue;
                            var tip=curve.Points[j];
                            float value=Point2.Dot(direction,tip)-.48f*tip.DistanceTo(goalDelta);
                            if (value>max) { chosen=d; max=value; }
                        }
                        if (chosen>0 && chosen<curve.Length-.16f)
                            Consider(herb.Profile.GrindAtArc(chosen),curve.AtDistance(chosen),p.At);
                    }
                    choices.Sort((a,b)=>a.rank.CompareTo(b.rank));
                    int width=phase%4==0 ? 14 : 9;
                    int tried=0;
                    foreach (var option in choices)
                    {
                        if (_expired() || tried>=width) break;
                        var from=p.At.DistanceTo(option.draw)<.01f ? p : Pour(p,option.draw);
                        if (from==null) continue;
                        ++tried;
                        ++CoursePurchases;
                        fuel=16;
                        Stroke(from,left,option.herb,option.grind,0);
                        if (tried<=3 && option.grind==1 && phase%2==1 &&
                            _tour.Gap(from.At,dest)<option.herb.Span+goal.Radius)
                            DrawStroke(from,option.herb,dest,radii[next],wet=>Arrive(wet,left,1));
                        if (done.Count>2) break;
                    }
                    if (done.Count>2) break;
                }
                return done;
            }
        }
    }
}
