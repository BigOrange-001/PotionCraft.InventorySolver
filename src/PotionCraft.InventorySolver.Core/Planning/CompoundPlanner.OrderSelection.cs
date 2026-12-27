using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // Price a tiny directed graph before committing workers to actual
        // searches. Five effects require at most 25 map queries. Ranking
        // the legal permutations on that table does NOT simulate 120 tours.
        internal sealed class OrderSelection
        {
            private readonly HashSet<int> _tried=new();
            private readonly Dictionary<int,double> _finished=new();
            private readonly Dictionary<int,double> _prior=new();
            private readonly List<int> _active=new();
            private int _idle, _extra, _fields=-1, _revisions;
            private bool _corridors;
            private double _progress=double.PositiveInfinity;
            private int _last;
            internal int Count => _active.Count;
            internal int Attempted => _tried.Count;
            internal int Revisions => _revisions;

            // The search can discover an unselected order while traversing
            // free motion. Keep its real price even if it was never seeded.
            internal void Complete(int key,double price)
            {
                if (key!=0 && price<_finished.GetValueOrDefault(key,double.PositiveInfinity)) _finished[key]=price;
            }

            // Include mixed tiers, fixed orders and late submissions from
            // the fallback beam. Only admitted complete bottles are counted.
            internal void Report(CompoundSpec spec,List<EffectGoal[]> paths,SearchDiagnostics stats)
            {
                var prices=new Dictionary<string,double>();
                foreach (var path in paths)
                    if (_finished.TryGetValue(spec.OrderKey(path),out var price))
                        prices[string.Join(">",path.Select(g=>g.Target.EffectId))]=price;
                stats.OrderVerified=prices;
                stats.OrderExplored=Attempted;
                stats.OrderWidenings=Revisions;
                if (_active.Count>0) stats.OrderActive=_active.Count;
            }

            internal void Started(int key) => _tried.Add(key);
            internal bool Selected(int key) => _active.Count==0 || _active.Contains(key);

            private void Price(EffectTour tour,List<EffectGoal[]> paths)
            {
                _prior.Clear();
                _fields=tour._cache.Paid.Count;
                _corridors=tour._cache.Prices!=null;
                var goals=paths[0];
                var origin=tour._request.Snapshot.Brew!.Position;
                int n=goals.Length;
                double unit=tour._ordinary.Length==0 ? 1 : tour._ordinary[0].Item.BasePrice;
                var cost=new double[n+1,n];
                var nearest=new double[n];
                var index=goals.Select((g,i)=>(g,i)).ToDictionary(t=>t.g,t=>t.i);
                for (int i=0;i<=n;i++)
                {
                    var start=i==n ? origin : goals[i].Target.Position;
                    for (int j=0;j<n;j++)
                    {
                        if (i==j) { cost[i,j]=double.PositiveInfinity; continue; }
                        var g=goals[j];
                        double quote=tour.Fare(start,g);
                        // A small tie-break for the physical separation.
                        // Pouring, portals and obstacles can make B -> A
                        // a very different proposition from A -> B.
                        double direct=Math.Max(0,start.DistanceTo(g.Target.Position)-g.Radius);
                        cost[i,j]=quote+.14*Math.Min(3*unit,direct);
                    }
                    if (i<n) nearest[i]=Enumerable.Range(0,n).Min(j=>cost[i,j]);
                }

                foreach (var path in paths)
                {
                    double total=0;
                    int from=n;
                    foreach (var g in path)
                    {
                        int to=index[g];
                        double fare=cost[from,to];
                        total+=fare;
                        // Favor mutual neighbors, but never force that pair.
                        if (from!=n && fare<=nearest[from]+.5*unit && cost[to,from]<=nearest[to]+.5*unit)
                            total-=.65*unit;
                        from=to;
                    }
                    _prior[tour.OrderKey(path)]=total;
                }
            }

            internal List<EffectGoal[]> Choose(EffectTour tour,List<EffectGoal[]> paths)
            {
                if (paths.Count<=8 || paths[0].Length<4 || tour._request.Compound!.FixedOrder)
                    return paths;
                bool changed=_prior.Count!=paths.Count || _fields!=tour._cache.Paid.Count ||
                    _corridors!=(tour._cache.Prices!=null);
                if (changed) Price(tour,paths);
                int n=paths[0].Length;
                int opening=n==5 ? 10 : 6;
                var best=_finished.Values.DefaultIfEmpty(double.PositiveInfinity).Min();
                bool improved=double.IsFinite(best) &&
                    (!double.IsFinite(_progress) || best<_progress-Math.Max(.5,.005*_progress));
                if (improved)
                {
                    _progress=best;
                    _idle=0;
                    _extra=Math.Min(_extra,2);
                }
                else ++_idle;
                // Broaden after a dry spell. Without a feasible bottle
                // eventually reconsider every legal order. With one, keep
                // the pool small and rotate the uncertain runners-up.
                bool widen=_idle>0 && _idle%(double.IsFinite(best) ? 10 : 5)==0;
                if (widen)
                {
                    ++_revisions;
                    _extra=double.IsFinite(best) ? Math.Min(_extra+2,n==5 ? 8 : 4)
                        : Math.Min(paths.Count-opening,Math.Max(4,2*_extra));
                }
                int size=Math.Min(paths.Count,opening+_extra);
                var all=paths.ToDictionary(tour.OrderKey);
                if (!changed && !widen && !improved && _active.Count==size &&
                    _last==_finished.Count) return _active.Select(k=>all[k]).ToList();
                _last=_finished.Count;
                _active.Clear();
                var ordered=_prior.OrderBy(kv=>kv.Value).ThenBy(kv=>kv.Key).Select(kv=>kv.Key).ToArray();
                var starts=new Dictionary<int,int>();
                var ends=new Dictionary<int,int>();
                var arcs=new Dictionary<int,int>();
                int Bit(EffectGoal g)=>tour._bits[g];
                void Add(int key)
                {
                    if (_active.Count==size || _active.Contains(key) || !all.TryGetValue(key,out var path)) return;
                    _active.Add(key);
                    int first=Bit(path[0]),last=Bit(path[^1]);
                    starts[first]=starts.GetValueOrDefault(first)+1;
                    ends[last]=ends.GetValueOrDefault(last)+1;
                    for (int i=1;i<n;++i)
                    {
                        int link=(Bit(path[i-1])<<5)|Bit(path[i]);
                        arcs[link]=arcs.GetValueOrDefault(link)+1;
                    }
                }
                foreach (var item in _finished.OrderBy(kv=>kv.Value).Take(size/3)) Add(item.Key);
                foreach (int key in ordered.Take(Math.Max(2,opening/3))) Add(key);
                double unit=tour._ordinary.Length==0 ? 1 : tour._ordinary[0].Item.BasePrice;
                double Score(int key)
                {
                    var path=all[key];
                    double repeat=1.9*starts.GetValueOrDefault(Bit(path[0]))+ends.GetValueOrDefault(Bit(path[^1]));
                    for (int i=1;i<n;++i)
                        repeat+=.64*arcs.GetValueOrDefault((Bit(path[i-1])<<5)|Bit(path[i]));
                    return _prior[key]+unit*repeat;
                }
                while (_active.Count<size-1)
                {
                    int next=ordered.Where(k=>!_active.Contains(k)).OrderBy(Score).First();
                    Add(next);
                }
                // One outsider with a different approach. The opportunity
                // to explore is not tied to collecting another effect.
                var outsiders=ordered.Where(k=>!_active.Contains(k)).OrderBy(Score).ToArray();
                if (outsiders.Length>0)
                {
                    var skipped=outsiders.Where(k=>!_tried.Contains(k)).ToArray();
                    if (skipped.Length>0 && widen) Add(skipped[0]);
                    else Add(outsiders[(_revisions*3+1)%Math.Min(outsiders.Length,8)]);
                }
                return _active.Select(k=>all[k]).ToList();
            }
        }
    }
}
