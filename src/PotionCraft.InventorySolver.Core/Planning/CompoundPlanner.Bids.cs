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
        // With no rotation, a base draw retracts the whole suffix along
        // the radius at the cut. Multiple draws can combine both extreme
        // rays. This relaxed score deliberately ignores walls and orders
        // proposals only. Interior points of loops can contribute too.
        internal static float RadialMiss(Point2 from, Point2 delta, Point2 goal)
        {
            var end=from+delta;
            float cross=Point2.Cross(from,delta);
            if (Math.Abs(cross)>1e-5f)
            {
                float a=Point2.Cross(goal,delta)/cross;
                float b=Point2.Cross(from,goal)/cross;
                if (a>=0 && a<=b && b<=1) return 0;
            }
            static float Edge(Point2 a,Point2 b,Point2 goal)
            {
                var u=b-a;
                return (a+u*Math.Clamp(Point2.Dot(goal-a,u)/Math.Max(1e-6f,Point2.Dot(u,u)),0,1)).DistanceTo(goal);
            }
            return Math.Min(Edge(default,end,goal),Math.Min(Edge(delta,end,goal),Edge(default,delta,goal)));
        }

        // Turn the paid prefix by u, append a fresh stroke, then turn
        // both by v. Both signs of the relative angle can reach the same
        // point but they have different collision and salt costs.
        internal static bool SplitAngles(Point2 prefix,Point2 rest,Point2 wanted,int side,
            out float u,out float v)
        {
            u=v=0;
            float a=prefix.Length, b=rest.Length, r=wanted.Length;
            if (a<.001f || b<.001f || r<.001f || r>a+b+.001f || r<Math.Abs(a-b)-.001f) return false;
            var angle=MathF.Acos(Math.Clamp((r*r-a*a-b*b)/(2*a*b),-1,1))*(180/MathF.PI);
            u=TierRules.DeltaAngle(Heading(rest,prefix),side*angle);
            v=Heading(prefix.Rotate(u)+rest,wanted);
            return true;
        }

        private static float Heading(Point2 from,Point2 to) =>
            MathF.Atan2(Point2.Cross(from,to),Point2.Dot(from,to))*(180/MathF.PI);

        private sealed partial class LegSearch
        {
            internal int Drifts, Fitted;
            internal readonly List<Change> Changes = new();
            internal Stop? Detour;

            // The suffix may hit a wall long after the proposed splice.
            // This nominal pass refreshes all expected positions. Submit
            // still enforces the stock, total count, price and safety checks.
            private bool CheckInterval(Interval window,Stop landed,RecipeStep[] steps,bool walk,int saved=0,bool pickup=false)
            {
                if (_expired() || landed.Count+window.Route[^1].Count-window.Route[window.End].Count>
                    _tour._options.MaxIngredients) return false;
                var trace=new List<RecipeStep>(steps.Length);
                var plan=new RecipePlan(_tour._request.Snapshot.Sequence,_tour._request.Target.Id,steps,"",
                    _tour._request.Compound!.Goals[0].Tier);
                var result=RecipeReplay.Run(_tour._request,plan,trace:trace,correctFinalPour:false);
                if (!result.Success || result.MinimumHealth<=_reserve) return false;
                double price=window.Outside+landed.Cost-window.Start.Cost;
                Changes.Add(new Change(trace.ToArray(),price,window,landed.Count-window.Start.Count,walk,saved,pickup));
                return true;
            }

            // Search runs of one or two materials. Reachability is relaxed
            // to a triangle of possible radial draws. Preserve both orders
            // because they have different wall contacts and turn points.
            private readonly struct Tender
            {
                internal readonly Material First, Last;
                internal readonly int Left, Right;
                internal readonly double Rank;
                internal readonly float Early, Late;
                internal readonly (Material[] items,float[] grinds)? Mix;
                internal Tender(Material first,int left,Material last,int right,double rank,float early=0,float late=0)
                {
                    First=first; Left=left; Last=last; Right=right; Rank=rank;
                    Early=early; Late=late; Mix=null;
                }
                internal Tender(Material[] items,float[] grinds,double rank)
                    :this(items[0],items.Length,items[^1],0,rank) => Mix=(items,grinds);
                internal Material[] Materials()
                {
                    if (Mix is {} mix) return mix.items;
                    var links=new Material[Left+Right];
                    for (int i=0;i<links.Length;++i) links[i]=i<Left ? First : Last;
                    return links;
                }
            }

            // Keep a small set of *different* paid displacements at each
            // purchase. A proposal may skip a throw, preserve its exact
            // grind or buy a different ingredient. No wall, water or pickup
            // is inferred here. Drift must realize the proposed batch.
            private sealed class MixNode
            {
                internal readonly Point2 Tip;
                internal readonly double Cost, Rank;
                internal readonly int Count;
                internal readonly MixNode? Previous;
                internal readonly Material? Item;
                internal readonly float Grind;
                internal MixNode(Point2 tip,double rank=0,MixNode? previous=null,Material? item=null,float grind=0)
                {
                    Tip=tip; Rank=rank; Previous=previous; Item=item; Grind=grind;
                    Cost=(previous?.Cost ?? 0)+(item?.Item.BasePrice ?? 0);
                    Count=(previous?.Count ?? 0)+(item==null ? 0 : 1);
                }
                internal Tender Unpack()
                {
                    var herbs=new Material[Count];
                    var grinds=new float[Count];
                    for (MixNode? m=this;m!=null;m=m.Previous)
                    {
                        if (m.Item==null) continue;
                        herbs[m.Count-1]=m.Item;
                        grinds[m.Count-1]=m.Grind;
                    }
                    return new Tender(herbs,grinds,Rank);
                }
            }

            private IEnumerable<Tender> Mixes(Interval window,int capacity,double budget)
            {
                var layer=new List<MixNode>{new(default)};
                var next=new List<MixNode>();
                var target=default(Point2);
                var stock=_tour._ordinary.Where(m=>window.Start.Available(m)).ToArray();
                int index=0;
                for (int i=window.Begin+1;i<=window.End && !_expired();++i)
                {
                    var s=window.Route[i].Step!;
                    if (s.Action!=RecipeAction.Ingredient) continue;
                    var original=Array.Find(stock,m=>m.Item.Id==s.IngredientId);
                    if (original==null) yield break;
                    ++index;
                    var old=original.Profile.EndAtGrind(s.GrindFraction);
                    target+=old;
                    next.Clear();
                    foreach (var node in layer)
                    {
                        void Bid(Material? item,Point2 shift,float grind)
                        {
                            var price=node.Cost+(item?.Item.BasePrice ?? 0);
                            if (price>=budget-.001) return;
                            var at=node.Tip+shift;
                            float gap=at.DistanceTo(target);
                            if (gap>9) return;
                            double score=price+(index==window.Count ? 3.8 : 2.5)*gap+
                                .42*(node.Rank-node.Cost)+.14*old.DistanceTo(shift);
                            next.Add(new MixNode(at,score,node,item,grind));
                        }
                        Bid(null,default,0);
                        if (node.Count>=capacity) continue;
                        Bid(original,old,s.GrindFraction);
                        foreach (var m in stock)
                        {
                            if (m.Item.BasePrice>Math.Min(18,original.Item.BasePrice+4) ||
                                node.Cost+m.Item.BasePrice>=budget-.001) break;
                            Bid(m,m.Profile.Full.End,1);
                            var g=.23f+.75f*((index*31+_seed*19)%9)/9;
                            Bid(m,m.Profile.EndAtGrind(g),g);
                        }
                    }
                    next.Sort((a,b)=>a.Rank.CompareTo(b.Rank));
                    layer.Clear();
                    var cells=new HashSet<(int,int,int)>();
                    foreach (var bid in next)
                    {
                        if (!cells.Add(StateCell(bid.Tip,1.1f,0))) continue;
                        layer.Add(bid);
                        if (layer.Count>=24) break;
                    }
                }
                if (index!=window.Count || _expired()) yield break;
                foreach (var bid in layer)
                    if (bid.Count>0) yield return bid.Unpack();
            }

            private bool QuoteTurn(ref float turn,ref double cost,double budget)
            {
                if (Math.Abs(turn)<.0001f) { turn=0; return true; }
                foreach (var salt in _tour._salts)
                {
                    var unit=Unit(salt);
                    if (unit*turn<=0 || Math.Abs(unit)<1e-6f) continue;
                    int count=(int)Math.Round(turn/unit);
                    cost+=count*salt.BasePrice;
                    turn=count*unit;
                    return count<=salt.Count && cost<budget-.001;
                }
                return false;
            }

            private List<Tender> Bids(Interval window, int capacity, double budget, bool mixed,
                Point2 retained=default,bool spin=false)
            {
                var start=window.Start;
                var sink=window.Target;
                var from=start.At-_home;
                var goal=sink.Guide(0)-_home-retained;
                // A sequence of free orbit arcs can provide displacement
                // that no cheaper purchase can supply on its own. Use the
                // observed shift as an additional bid, never as a shortcut
                // through the simulator.
                Point2 orbit=default;
                for (int i=window.Begin+1;i<=window.End;++i)
                    if (window.Route[i].Step!.Action==RecipeAction.VortexArc)
                        orbit+=window.Route[i].At-window.Route[i-1].At;
                bool steering=orbit.Length>.18f;
                var tail=start.Tail?.End ?? default;
                var proposals=new List<Tender>();
                var ordinary=_tour._ordinary;
                var smallest=ordinary[0].Item.BasePrice;
                foreach (var m in ordinary)
                {
                    if (m.Item.BasePrice>=budget || _expired()) break;
                    if (!start.Available(m)) continue;
                    var curve=m.Profile.Full;
                    var delta=tail;
                    for (int n=1; n<=capacity && n<=m.Item.Count; ++n)
                    {
                        double price=n*m.Item.BasePrice;
                        if (price>=budget-.001) break;
                        if (!mixed || spin) Add(m,n,m,0,delta,price);
                        delta+=curve.End;
                        if (!mixed || price+smallest>=budget-.001 || n>=capacity) continue;
                        foreach (var other in ordinary)
                        {
                            if (price+other.Item.BasePrice>=budget-.001) break;
                            if (m==other || !start.Available(other)) continue;
                            var before=delta;
                            for (int j=1;j<=capacity-n && j<=other.Item.Count;++j)
                            {
                                double combined=price+j*other.Item.BasePrice;
                                if (combined>=budget-.001) break;
                                Add(m,n,other,j,before,combined);
                                before+=other.Profile.Full.End;
                            }
                        }
                    }
                }
                proposals.Sort((a,b)=>a.Rank.CompareTo(b.Rank));
                return proposals;

                void Add(Material a, int n, Material b, int j, Point2 prior, double price)
                {
                    var delta=prior+b.Profile.Full.End;
                    if (spin)
                    {
                        // Aim directly and at an overshoot removable by
                        // water. Round first, then score the physical angle.
                        var head=tail+a.Profile.Full.End*n;
                        if (j==0 && n>=2)
                        {
                            j=n/2; n-=j;
                            head=tail+a.Profile.Full.End*n;
                        }
                        var rest=delta-head;
                        var need=goal-from;
                        if (need.Length>.01f && delta.Length>.01f)
                            OfferTurn(0,Heading(delta,need));
                        var along=goal/Math.Max(.001f,goal.Length);
                        float axis=Point2.Dot(need,along);
                        float h2=Point2.Dot(delta,delta)-Point2.Dot(need,need)+axis*axis;
                        if (h2>0 && MathF.Sqrt(h2)>axis+.12f)
                            OfferTurn(0,Heading(delta,need+along*(MathF.Sqrt(h2)-axis)));
                        if (j>0)
                        {
                            for (int side=-1;side<=1;side+=2)
                                if (SplitAngles(head,rest,need,side,out var u,out var v)) OfferTurn(u,v);
                        }
                        return;

                        void OfferTurn(float early,float late)
                        {
                            double paid=price;
                            if (!QuoteTurn(ref early,ref paid,budget) || !QuoteTurn(ref late,ref paid,budget) ||
                                early==0 && late==0) return;
                            var moved=(head.Rotate(early)+rest).Rotate(late);
                            var gap=RadialMiss(from,moved,goal);
                            if (gap>sink.Radius+2) return;
                            var score=paid+7*Math.Max(0,gap-sink.Radius)+.14*(from+moved-goal).Length;
                            proposals.Add(new Tender(a,n,b,j,score,early,late));
                        }
                    }
                    float miss=RadialMiss(from,delta,goal);
                    if (steering) miss=Math.Min(miss,RadialMiss(from,delta,goal-orbit)+.35f);
                    if (miss>sink.Radius && miss<sink.Radius+5+b.Span)
                    {
                        foreach (var t in b.Profile.Templates)
                        {
                            miss=Math.Min(miss,RadialMiss(from,prior+t.Path.End,goal));
                            if (steering) miss=Math.Min(miss,RadialMiss(from,prior+t.Path.End,goal-orbit)+.35f);
                        }
                    }
                    if (miss>sink.Radius+(mixed ? 2 : 5)) return;
                    double rank=price + (mixed ? 8 : 5)*Math.Max(0,miss-sink.Radius) +
                        .12*(from+delta-goal).Length;
                    if (mixed)
                    {
                        // A feasible angular projection may require an
                        // extreme draw just before a wall. Also rank some
                        // chains by direct overlap with the known corridor.
                        var midway=start.At+tail+a.Profile.Full.End*n;
                        float best=float.PositiveInfinity;
                        for (int k=window.Begin;k<=window.End;++k)
                            best=Math.Min(best,_tour.Gap(midway,window.Route[k].At));
                        rank+=best*(_seed%3==1 ? 1.6 : .45);
                    }
                    proposals.Add(new Tender(a,n,b,j,rank));
                }
            }

            internal void Rework(Repairs.Request job)
            {
                var window=job.Span;
                var start=window.Start;
                var sink=window.Target;
                double budget=_limit-window.Outside;
                int capacity=Math.Min(10,_tour._options.MaxIngredients-window.OutsideCount);
                if (capacity<=0 || _expired() || _tour._ordinary.Length==0) return;
                if (capacity>=4 && job.Visits%3==1 && OpenPickup(window))
                {
                    ThroughPickup(window,budget,job.Visits/3);
                    if (_expired() || Changes.Count>0) return;
                }
                if (job.Visits%4==2 || job.Visits%4==0 && window.Count>=5)
                {
                    Traverse(window,capacity,budget);
                    return;
                }
                // A portal discards position error but carries the actual
                // curve forward. Reserve its last throw and original grind
                // on alternate visits. Matching only the tail length often
                // fails when the next stroke immediately runs beside a wall.
                Material? keep=null;
                float fixedGrind=1;
                Point2 fixedDelta=default;
                bool spin=_tour._salts.Length!=0 && window.Count>=3 && job.Visits%6==3;
                if (!spin && sink.Carry is {} suffix && capacity>1 && job.Visits%2==1)
                {
                    for (int k=window.End;k>window.Begin;--k)
                    {
                        var step=window.Route[k].Step!;
                        if (step.Action!=RecipeAction.Ingredient) continue;
                        var last=Array.Find(_tour._ordinary,m=>m.Item.Id==step.IngredientId);
                        if (last!=null && start.Available(last) && budget>last.Item.BasePrice+.001 &&
                            last.Profile.AtGrind(step.GrindFraction) is {} stroke && stroke.Length>suffix.Length+.01f)
                        {
                            keep=last;
                            fixedGrind=step.GrindFraction;
                            fixedDelta=stroke.End;
                        }
                        break;
                    }
                }
                int free=capacity-(keep==null ? 0 : 1);
                var available=budget-(keep?.Item.BasePrice ?? 0);
                bool mixed=free>1 && job.Visits%3!=1;
                var proposals=Bids(window,free,available,mixed,fixedDelta,spin);
                if (proposals.Count==0 && spin) proposals=Bids(window,free,available,mixed);
                if (proposals.Count==0 && mixed) proposals=Bids(window,free,available,false,fixedDelta);
                if (keep==null && !spin && window.Count>=5 && job.Visits%3==1)
                    proposals.InsertRange(0,Mixes(window,capacity,budget).Take(4));
                if (keep!=null) proposals.Insert(0,new Tender(keep,0,keep,0,0));
                int total=Math.Min(proposals.Count,18);
                double best=double.PositiveInfinity;
                void Preserve(Stop p)
                {
                    if (p.Trace?.HasLong!=true || p.Collected!=window.Route[window.End].Collected ||
                        p.Cost>=window.Route[window.End].Cost-.01) return;
                    var tip=p.At+(p.Tail?.End ?? default);
                    var aim=sink.At+(sink.Carry?.End ?? default);
                    float gap=Math.Min(_tour.Gap(tip,aim),_tour.Gap(p.At,sink.At));
                    if (gap>9) return;
                    double value=p.Cost+2.2*gap+.11*tip.DistanceTo(aim)+4*(1-p.Health);
                    if (value>=best) return;
                    best=value;
                    Detour=p;
                }
                // Rotate the first bid so an expensive prediction cannot
                // consume every time slice without testing its neighbours.
                int offset=spin ? (job.Visits/6)*3 : mixed ? 6*((job.Visits-2)/3) + (job.Visits%3==0 ? 3 : 0) : job.Visits-1;
                for (int i=0;i<total && !_expired();++i)
                {
                    var bid=proposals[(offset+i)%total];
                    var links=bid.Materials();
                    if (keep!=null) links=links.Append(keep).ToArray();
                    var grinds=bid.Mix?.grinds ?? Enumerable.Repeat(1f,links.Length).ToArray();
                    if (keep!=null) grinds[^1]=fixedGrind;
                    var turns=new float[links.Length];
                    if (bid.Early!=0) turns[bid.Left-1]=bid.Early;
                    turns[^1]=bid.Late;
                    var initial=Queue(start,links,grinds,turns);
                    if (initial==null) continue;
                    ++Drifts;
                    var flexible=bid.Last.Profile;
                    float trim=keep!=null ? .002f : Math.Max(0,
                        flexible.PrefixAt(grinds[^1]).Length-flexible.PrefixAt(0).Length);
                    bool Accept(Stop landed)
                    {
                        if (_expired() || landed.Cost-start.Cost>=budget-.001) return false;
                        var original=window.Connect(landed,flexible);
                        if (original==null) return false;
                        ++Fitted;
                        if (ReduceDraws(initial,landed) is {} compact &&
                            window.Connect(landed,flexible,compact) is {} brief &&
                            brief.Length<original.Length &&
                            CheckInterval(window,landed,brief,false,original.Length-brief.Length)) return true;
                        return CheckInterval(window,landed,original,false);
                    }
                    int attempts=Fitted;
                    if (Drift(initial,sink,job.Visits%3==1 ? 12 : 22,trim,
                        p=>Fitted-attempts>=6 || Accept(p),keep!=null,
                        links.Length>=5 ? Preserve : null) && Changes.Count!=0) return;
                }
            }
        }
    }
}
