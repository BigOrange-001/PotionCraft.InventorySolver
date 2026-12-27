using System;
using System.Collections.Generic;
using System.Threading;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // A queue can fork at a gate and later be shared across orders.
        // Count a proposal once per milestone, not once per descendant.
        internal enum Stage
        {
            Built, Landed, BetterRank, Jumped, Visited, SameCell, Expanded,
            Extended, LongQueue, Guided, Cycled, Hit,
            Kept, Screened, Saved, Complete, Tried, Replayed, Accepted,
            Reserved, Resumed, Advanced, Reordered
        }

        internal sealed class ChainCounts
        {
            private static readonly string[] Names = Enum.GetNames(typeof(Stage));
            internal readonly int[] All = new int[Names.Length], Turned = new int[Names.Length];
            internal readonly int[] Long = new int[Names.Length];
            internal readonly int[] Proposed = new int[Names.Length];
            internal Dictionary<string,int> Snapshot()
            {
                var data = new Dictionary<string,int>();
                for (int i=0; i<Names.Length; ++i)
                {
                    data[Names[i]]=All[i];
                    data["Salt"+Names[i]]=Turned[i];
                    data["LongOnly"+Names[i]]=Long[i];
                    data["Coupled"+Names[i]]=Proposed[i];
                }
                return data;
            }
        }

        internal sealed class ChainTrace
        {
            private readonly ChainCounts _counts;
            private readonly ChainTrace? _previous;
            private readonly bool _salt;
            private readonly bool _long;
            private readonly bool _proposed;
            internal readonly bool HasLong;
            private int _flags;
            internal readonly int Count;
            internal ChainTrace(ChainCounts counts, ChainTrace? previous, bool salt, int count, int throws=0,
                bool proposed=false)
            {
                _counts=counts;
                _previous=previous;
                _salt=salt;
                _proposed=proposed;
                Count=count;
                _long=throws>=5;
                HasLong=_long || previous?.HasLong==true;
                Mark(Stage.Built);
                if (_long) Mark(Stage.LongQueue);
            }
            internal void Mark(Stage stage)
            {
                int bit=1 << (int)stage, old;
                do
                {
                    old=Volatile.Read(ref _flags);
                    if ((old & bit)!=0) return;
                } while (Interlocked.CompareExchange(ref _flags,old|bit,old)!=old);
                Interlocked.Increment(ref _counts.All[(int)stage]);
                if (_salt) Interlocked.Increment(ref _counts.Turned[(int)stage]);
                if (_long) Interlocked.Increment(ref _counts.Long[(int)stage]);
                if (_proposed) Interlocked.Increment(ref _counts.Proposed[(int)stage]);
                if (stage >= Stage.Hit) _previous?.Mark(stage);
            }
        }

        // Angle i is applied after throwing item i. It rotates the entire
        // prefix, not the suffix. The last angle turns the complete queue.
        // This relaxation is only used to propose an actual sequence.
        internal static Point2 FitChain(Material[] links, float[] grind, float[] turns,
            Point2 delta, float low, float high, Func<bool> expired, Point2 paid = default)
        {
            int count = links.Length;
            var columns = new Point2[2*count];
            const float angleScale = 12;
            for (int iteration = 0; ; iteration++)
            {
                float heading = 0;
                Point2 sum = default;
                for (int i=count-1; i>=0; --i)
                {
                    heading += turns[i];
                    var profile = links[i].Profile;
                    var tip = profile.EndAtGrind(grind[i]).Rotate(heading);
                    // Store each rotated displacement until the prefix scan.
                    columns[count+i] = tip;
                    float a = Math.Max(0,grind[i]-.002f), b = Math.Min(1,grind[i]+.002f);
                    columns[i] = (profile.EndAtGrind(b)-profile.EndAtGrind(a)).Rotate(heading)/(b-a);
                    sum += tip;
                }
                var prefix = paid.Rotate(heading);
                sum += prefix;
                var error = delta-sum;
                if (iteration >= 10 || error.Length < .04f || expired()) return sum;
                for (int i=0; i<count; ++i)
                {
                    prefix += columns[count+i];
                    columns[count+i] = new Point2(-prefix.Y,prefix.X)*(angleScale*MathF.PI/180);
                }
                // Damped least squares in endpoint space. Give the grinds
                // three iterations for free before considering paid turns.
                float xx=.04f, xy=0, yy=.04f;
                for (int j=0; j<columns.Length; ++j)
                {
                    var v = columns[j];
                    bool positive = Point2.Dot(error,v)>0;
                    if (j<count ? (positive ? grind[j]>=1 : grind[j]<=0) :
                        iteration<3 || (positive ? turns[j-count]>=high : turns[j-count]<=low))
                        columns[j] = default;
                    else { xx+=v.X*v.X; xy+=v.X*v.Y; yy+=v.Y*v.Y; }
                }
                float det=xx*yy-xy*xy;
                if (det<=1e-8f) return sum;
                var motion = new Point2(yy*error.X-xy*error.Y,xx*error.Y-xy*error.X)/det;
                for (int i=0; i<count; ++i)
                {
                    grind[i]=Math.Clamp(grind[i]+Math.Clamp(Point2.Dot(columns[i],motion),-.15f,.15f),0,1);
                    var change = Math.Clamp(Point2.Dot(columns[count+i],motion),-1,1)*angleScale;
                    turns[i]=Math.Clamp(turns[i]+change,low,high);
                }
            }
        }

        // Ordered pairs in displacement space. The first and second link
        // trade length continuously, so the cheapest individual stroke
        // toward the target need not be a member of the cheapest pair.
        internal sealed class PairIndex
        {
            internal readonly struct Pair
            {
                internal readonly Material A,B;
                internal readonly GrindTemplate U,V;
                internal readonly Point2 Delta;
                internal readonly double Price;
                internal Pair(Material a, GrindTemplate u, Material b, GrindTemplate v)
                {
                    A=a; U=u; B=b; V=v; Delta=u.Path.End+v.Path.End;
                    Price=a.Item.BasePrice+b.Item.BasePrice;
                }
            }
            internal readonly Dictionary<(int,int),List<Pair>> Buckets = new();
            internal static PairIndex? Build(Material[] stock, Func<bool> expired)
            {
                var index=new PairIndex();
                foreach (var a in stock)
                foreach (var b in stock)
                {
                    if (expired()) return null;
                    if (a==b && a.Item.Count<2) continue;
                    foreach (var u in a.Profile.Templates)
                    foreach (var v in b.Profile.Templates)
                    {
                        var pair=new Pair(a,u,b,v);
                        var key=((int)Math.Round(pair.Delta.X),(int)Math.Round(pair.Delta.Y));
                        if (!index.Buckets.TryGetValue(key,out var bucket))
                            index.Buckets.Add(key,bucket=new List<Pair>(8));
                        if (bucket.Count==8 && pair.Price>bucket[7].Price) continue;
                        // Nearly identical grinds must not evict all the
                        // other orders or every affordable stock fallback.
                        int duplicate=-1;
                        for (int k=0; k<bucket.Count; ++k)
                            if (bucket[k].A==a && bucket[k].B==b) { duplicate=k; break; }
                        if (duplicate>=0)
                        {
                            var center=new Point2(key.Item1,key.Item2);
                            if (bucket[duplicate].Delta.DistanceTo(center)>pair.Delta.DistanceTo(center))
                                bucket[duplicate]=pair;
                            continue;
                        }
                        if (bucket.Count==8 && pair.Price>=bucket[7].Price) continue;
                        int i=0;
                        while (i<bucket.Count && bucket[i].Price<=pair.Price) i++;
                        if (bucket.Count==8) bucket.RemoveAt(7);
                        bucket.Insert(i,pair);
                    }
                }
                return index;
            }
        }

        private sealed partial class LegSearch
        {
            // Compare two-purchase closures against
            // the current price ceiling. Every pair gets the whole range of
            // water fractions; inventory and motion still use the live state.
            private void BridgeTo(Stop p,Point2 aim,double limit,bool carry,Func<Stop,bool> accept)
            {
                var menu=_tour._ordinary;
                if (p.Tail!=null || p.Count+2>_tour._options.MaxIngredients || menu.Length==0 ||
                    p.Cost+2*menu[0].Item.BasePrice>=limit || _expired()) return;
                var start=p.At-_home;
                var target=aim-_home;
                float gap=_tour.Gap(p.At,aim);
                if (gap>2*_tour._reach+.001f) return;
                double best=limit-p.Cost;
                foreach (var a in menu)
                {
                    if (a.Item.BasePrice+menu[0].Item.BasePrice>=best || _expired()) break;
                    if (a.Reach+_tour._reach+.001f<gap || !p.Available(a)) continue;
                    var first=a.Profile.GroundTrack;
                    foreach (var b in menu)
                    {
                        double price=a.Item.BasePrice+b.Item.BasePrice;
                        if (price>=best) break;
                        if (a.Reach+b.Reach+.001f<gap || !p.Available(b)) continue;
                        var second=b.Profile.GroundTrack;
                        if (!first.MayBridge(second,start,target)) continue;
                        if (_expired()) return;
                        int tried=0;
                        first.VisitBridge(second,start,target,(x,f,y)=>
                        {
                            if (++tried>6 || _expired()) return true;
                            PairProbes++;
                            var pre=Travel(p,a,a.Profile.GrindAtArc(x));
                            if (pre==null || !pre.Available(b)) return false;
                            if (f<1 && (pre=Pour(pre,_home+(pre.At-_home)*f))==null) return false;
                            bool Add(Stop? s) => s!=null && s.At.DistanceTo(aim)<.01f && accept(s);
                            var found=Add(Travel(pre,b,b.Profile.GrindAtArc(y)));
                            if (carry && y<b.Profile.Full.Length-.025f)
                                found|=Add(Travel(pre,b,stop:y));
                            if (found) best=price;
                            return found;
                        },_expired);
                    }
                }
            }

            private Stop? MatchPair(Stop from, Point2 delta, Point2? entry, int variant, bool precise)
            {
                var index=_tour._cache.Pairs;
                if (index==null || from.Tail!=null || from.Count+2>_tour._options.MaxIngredients ||
                    delta.Length<1 || _expired()) return null;
                var x=(int)Math.Round(delta.X);
                var y=(int)Math.Round(delta.Y);
                double best=double.PositiveInfinity;
                PairIndex.Pair? selected=null;
                for (int i=x-3; i<=x+3; ++i)
                for (int j=y-3; j<=y+3; ++j)
                {
                    if (!index.Buckets.TryGetValue((i,j),out var bucket)) continue;
                    foreach (var pair in bucket)
                    {
                        if (pair.Price>=best || from.Cost+pair.Price>_limit) break;
                        float gap=pair.Delta.DistanceTo(delta);
                        double score=pair.Price+gap*(precise ? 8 : 3.4);
                        if (entry is { } rim) score+=pair.U.Path.End.DistanceTo(rim)*2.8;
                        if (score>=best || !from.Available(pair.A) || !from.Available(pair.B)) continue;
                        if (pair.A==pair.B && pair.A.Item.Count<=from.Count+1)
                        {
                            int left=pair.A.Item.Count;
                            for (var s=from; s!=null; s=s.Parent)
                                if (s.Step?.Action==RecipeAction.Ingredient && s.Step.IngredientId==pair.A.Item.Id) left--;
                            if (left<2) continue;
                        }
                        best=score;
                        selected=pair;
                    }
                }
                if (selected is not { } pick) return null;
                var links=new[]{pick.A,pick.B};
                var grind=new[]{pick.U.Grind,pick.V.Grind};
                var turns=new float[2];
                var fit=FitChain(links,grind,turns,delta,0,0,_expired);
                // Charge for the actual grains. Do not buy an arbitrary
                // common rotation just to land near an intermediate cell.
                var error=fit.DistanceTo(delta);
                if (error>(precise ? .1f : 1.2f) && _tour._salts.Length>0 && variant%3!=0)
                {
                    float low=0,high=0;
                    foreach (var salt in _tour._salts)
                    {
                        float angle=Unit(salt)*Remaining(from,salt);
                        low=Math.Min(low,Math.Max(-24,angle));
                        high=Math.Max(high,Math.Min(24,angle));
                    }
                    var adjusted=(float[])grind.Clone();
                    var tilted=FitChain(links,adjusted,turns,delta,low,high,_expired);
                    double cost=0;
                    foreach (var t in turns)
                    {
                        if (Math.Abs(t)<.0001f) continue;
                        var salt=Array.Find(_tour._salts,s=>Unit(s)*t>0);
                        if (salt==null) return null;
                        cost+=Math.Round(t/Unit(salt))*salt.BasePrice;
                    }
                    if (cost<(precise ? 7 : 2.6)*(error-tilted.DistanceTo(delta))) grind=adjusted;
                    else Array.Clear(turns,0,turns.Length);
                }
                if (entry==null && variant%2!=0)
                {
                    // Reversing the order is equivalent only without turns.
                    if (turns[0]==0) { Array.Reverse(links); Array.Reverse(grind); }
                }
                return Queue(from,links,grind,turns);
            }

            private Stop? Connect(Stop from, Point2 delta, int variant)
            {
                if (delta.Length < 3 || _tour._ordinary.Length == 0) return null;
                // delta is measured from the bottle. A turn after the first
                // new throw also rotates the paid prefix, so fit in that frame.
                var paid = from.Tail?.End ?? default;
                int count=Math.Min(_tour._options.MaxIngredients-from.Count,2+variant%3);
                if (count < 2) return null;
                var links = new Material[count];
                var grind = new float[count];
                var turns = new float[count];
                float low=0, high=0;
                foreach (var salt in _tour._salts)
                {
                    float available=Unit(salt)*Remaining(from,salt);
                    low=Math.Min(low,Math.Max(-180,available));
                    high=Math.Max(high,Math.Min(180,available));
                }
                // A long queue may be affordable only after a common turn.
                // Generate in that rotated frame without changing the map.
                if (variant%4==1 || variant%4==2)
                {
                    float sweep=variant%4==1 ? high : low;
                    if (sweep==0) sweep=low+high;
                    turns[count-1]=sweep*(1+variant/4%7)/8;
                }
                var rest=delta.Rotate(-turns[count-1])-paid;
                double price=from.Cost;
                // Alternate between the two ends. Cheap displacements can
                // cancel sideways error even when one points off course.
                for (int n=0; n<count; ++n)
                {
                    if (_expired()) return null;
                    double best = double.PositiveInfinity;
                    int k = n%2 == 0 ? n/2 : count-1-n/2;
                    foreach (var m in _tour._ordinary)
                    {
                        if (price+m.Item.BasePrice>_limit) break;
                        if (!from.Available(m)) continue;
                        if (m.Item.Count<from.Count+count)
                        {
                            int left=m.Item.Count;
                            for (var at=from; at!=null; at=at.Parent)
                                if (at.Step?.Action==RecipeAction.Ingredient && at.Step.IngredientId==m.Item.Id) left--;
                            foreach (var link in links) if (link==m) left--;
                            if (left<=0) continue;
                        }
                        foreach (var t in m.Profile.Templates)
                        {
                            var score = (rest-t.Path.End).Length + m.Item.BasePrice *
                                (n==count-1 ? .15 : .27+.055*(variant%5));
                            if (score >= best) continue;
                            best=score;
                            links[k]=m;
                            grind[k]=t.Grind;
                        }
                    }
                    if (links[k]==null) return null;
                    price+=links[k].Item.BasePrice;
                    rest-=links[k].Profile.EndAtGrind(grind[k]);
                }
                var fitted=FitChain(links,grind,turns,delta,low,high,_expired,paid);
                if (_expired() || fitted.DistanceTo(delta)>1.5f) return null;
                return Queue(from,links,grind,turns);
            }

            private Stop? Queue(Stop from, Material[] links, float[] grind, float[] turns,bool proposed=false)
            {
                if (_expired()) return null;
                var p=from;
                bool salted=false;
                for (int i=0; i<links.Length; ++i)
                {
                    var m=links[i];
                    if (!p.Available(m) || p.Cost+m.Item.BasePrice>_limit) return null;
                    var curve=m.Profile.AtGrind(grind[i]);
                    p=new Stop(p.At,p.Health,p,new RecipeStep(m.Item.Id,m.Item.Name,grind[i],
                        "投料，保留整段路径",p.At,expectedAngle:p.Angle,queueOnly:true),
                        m.Item.BasePrice,p.Tail?.Append(curve) ?? curve);
                    if (Math.Abs(turns[i])<.0001f) continue;
                    var salt=Array.Find(_tour._salts,s => Unit(s)*turns[i]>0 && Math.Abs(Unit(s))>1e-6f);
                    if (salt==null) return null;
                    int grains=(int)Math.Round(turns[i]/Unit(salt));
                    if (grains<=0) continue;
                    var turned=Turn(p,salt,grains);
                    if (turned==null) return null;
                    salted=true;
                    p=turned;
                }
                CorridorLinks++;
                p.Trace=new ChainTrace(_tour._cache.Chains,from.Trace,salted,p.Count,links.Length,proposed);
                if (from.Tail!=null) p.Trace.Mark(Stage.Extended);
                return p;
            }
        }
    }
}
