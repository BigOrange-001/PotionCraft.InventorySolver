using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Commit the old stroke at its current grind. Processing a later throw
    // must never rotate it retrospectively or resurrect a consumed prefix.
    internal static Polyline AppendPaid(Polyline path,float cursor,float turn,Polyline next)
    {
        var tail=path.TailRelative(cursor);
        if (turn!=0) tail=tail.Rotate(turn);
        return tail.Append(next);
    }

    internal sealed partial class Tide
    {
        internal sealed class Bundle
        {
            internal readonly Polyline Curve;
            internal readonly int Key;
            internal readonly bool Combined;
            internal readonly float Grind;
            internal Bundle(Polyline path,float grind,bool combined)
            {
                Combined=combined;
                Curve=path;
                Grind=grind;
                Key=unchecked((int)path.Signature)|int.MinValue;
            }
        }

        private readonly State? _live;
        // Start another corridor from a proven in-flight position, without
        // flattening the remaining path to its endpoint or buying it again.
        private (Prefix head,State root)? LiveGate(RecipePlan plan,Prefix? before=null)
        {
            var options=new List<(int index,State root)>();
            var held=new IngredientUsage(_s._request.Snapshot.Brew!.UsedComponents.Where(i=>i.IsIngredient)
                .ToDictionary(i=>i.Id,i=>i.Count),_s._materials.Select(m=>m.Id).ToArray());
            var records=new List<IngredientUsage>();
            Material? active=null;
            int depth=0,parts=0;
            bool valid=true;
            double cost=0;
            float low=1;
            var result=RecipeReplay.RunObserved(_s._request,plan,simulator:_s._sim,checkpoint:_s.Check,
                onDamage:(_,hp)=>low=Math.Min(low,hp),
                observe:(i,p,angle,hp,remaining)=>
                {
                    var step=plan.Steps[i];
                    if(step.Action==RecipeAction.Ingredient)
                    {
                        depth++;
                        active=Array.Find(_s._materials,m=>m.Id==step.IngredientId);
                        if(active==null){valid=false; return;}
                        parts++;
                        held=held.Add(active.Id);
                    }
                    if(step.Action is RecipeAction.Ingredient or RecipeAction.Salt)
                        cost+=step.Amount*_s._prices.Price(step.IngredientId);
                    if(remaining<=.0001f)parts=0;
                },
                observeTail:(i,p,angle,hp,path)=>
                {
                    if(before!=null && (i>=before.Steps.Length || depth!=before.Depth ||
                        Math.Abs(cost-before.Cost)>.0001))return;
                    if(active==null || path.Length<.08f || depth>=plan.IngredientCount ||
                        _map.Gate(p)==null || cost>=plan.MaterialCost!.Added)return;
                    var root=new State{At=p,Hp=hp,Low=low,Heading=angle,Active=active,
                        Queue=new Bundle(path,1,parts>1),HasBundle=true,Spent=cost,Depth=depth,
                        Action=plan.Steps[i].Action};
                    options.Add((i,root));
                    records.Add(held);
                });
            if(!valid || !result.Success || options.Count==0)return null;
            int k=_rng.Next(options.Count);
            var pick=options[k];
            var r=pick.root;
            return (new Prefix(r.At,plan.Steps.Take(pick.index+1).ToArray(),records[k],
                r.Spent,r.Hp,r.Heading,r.Depth),r);
        }

        private readonly bool _bundles;
        private readonly MinPriorityQueue<State> _packed=new();
        private readonly HashSet<(int,int,int,int)> _extensions=new();
        private int _pointsLeft;

        private void StartBundles(State root)
        {
            // Arc tables and vertices stay reachable through parent pointers.
            // Bound their total independently of the number of search states.
            _pointsLeft=Math.Min(1600000,(_s._options.MemoryMiB/_s._lane.Count)*4096);
            if(!root.Released || root.Depth>=_s._options.MaxIngredients)return;
            foreach (var m in _choices)
            {
                if (m.Price+root.Spent>=_limit) break;
                _used.TryGetValue(m.Id,out int used);
                if (used>=m.Limit) continue;
                Queue(root,m,1);
            }
        }

        private bool CanBundle(State n,VortexDefinition? gate)
        {
            if(n.Depth>=Math.Min(_s._options.MaxIngredients,SharedParetoPool.MaxCount) ||
                _pointsLeft<=0 || n.Path.Length-n.Cursor<.08f ||
                _choices.Length==0 || n.Spent+_choices[0].Price>=_limit)return false;
            if(gate==null && n.Action!=RecipeAction.Salt && n.Action!=RecipeAction.Ingredient &&
                n.Action!=RecipeAction.Vortex && Noise()>.04f) return false;
            int signature=n.Queue?.Key ?? Array.IndexOf(_choices,n.Active!);
            return _extensions.Add((signature,(int)MathF.Round(n.At.X*2),(int)MathF.Round(n.At.Y*2),
                (int)(n.Cursor*2)+4096*(int)MathF.Round(n.Turn*3)));
        }

        private State? Queue(State n,Material m,float grind)
        {
            var path=m.Path.AtGrind(grind);
            if(path.Length<.005f || _pointsLeft<path.Points.Count)return null;
            if(!n.Released)
            {
                if (_pointsLeft<path.Points.Count+n.Path.Points.Count)return null;
                path=AppendPaid(n.Path,n.Cursor,n.Turn,path);
            }
            _pointsLeft-=path.Points.Count;
            var next=Offer(n,n.At,RecipeAction.Ingredient,0,n.Hp,n.Low,m,0,false,n.Heading,0,
                append:new Bundle(path,grind,!n.Released));
            if(next!=null && !n.Released)
            {
                _stats.QueueAppends++;
                if(n.Cursor>0 || n.Turn!=0) _stats.QueuePartialAppends++;
            }
            return next;
        }

        // Pick additional ingredients using displacement available AFTER
        // discarding an unfavorable leading arc in the current vortex.
        private void Extend(State n,VortexDefinition? gate)
        {
            var path=n.Path;
            var lead=path.AtDistance(n.Cursor);
            var tip=n.At+(path.End-lead).Rotate(n.Turn);
            var goal=_joinTarget ?? (n.Next<_via.Count?_via[n.Next].EntryCenter:_target);
            if(gate!=null)
            {
                var direction=goal-gate.EntryCenter;
                if(direction.Length>.01f)
                {
                    var axis=(direction/direction.Length).Rotate(-n.Turn);
                    float low=Point2.Dot(lead,axis);
                    var entry=lead;
                    for(int i=path.FirstAfter(n.Cursor,true);i<path.Points.Count;i++)
                    {
                        var x=path.Points[i];
                        float d=Point2.Dot(x,axis);
                        if(d<low){low=d; entry=x;}
                    }
                    tip=gate.EntryCenter+(path.End-entry).Rotate(n.Turn);
                }
            }
            float near=tip.DistanceTo(goal);
            float best=float.PositiveInfinity,second=best,grind=1,otherGrind=1;
            Material? first=null,other=null;
            foreach(var m in _choices)
            {
                if(m.Price+n.Spent>=_limit)break;
                _used.TryGetValue(m.Id,out int used);
                if(used+n.Depth>=m.Limit && used+Used(n,m)>=m.Limit)continue;
                var curve=m.Path.Full;
                float gap=(tip+curve.End).DistanceTo(goal),g=1;
                if (near<curve.Length+1 && !m.Path.HasCacheDifference)
                {
                    // A whole segment can contain the best end, even when
                    // neither endpoint would be a useful stopping point.
                    var wanted=goal-tip;
                    float min=m.Path.PrefixAt(0).Length;
                    for(int j=curve.FirstAfter(min,true);j<curve.Points.Count;j++)
                    {
                        float x=curve.ArcAt(j-1),y=curve.ArcAt(j);
                        if(y<=x)continue;
                        var p=curve.Points[j-1];
                        var v=curve.Points[j]-p;
                        float f=Math.Clamp(Point2.Dot(wanted-p,v)/Math.Max(1e-10f,Point2.Dot(v,v)),
                            Math.Clamp((min-x)/(y-x),0,1),1);
                        float error=(p+v*f).DistanceTo(wanted);
                        if(error+.005f>=gap)continue;
                        gap=error;
                        g=m.Path.GrindAtArc(x+f*(y-x));
                    }
                }
                float score=(float)m.Price+gap*_weight+Noise()*_noise*2;
                if(score>=second)continue;
                if(score<best)
                {
                    other=first; otherGrind=grind; second=best;
                    first=m; best=score; grind=g;
                }
                else { other=m; otherGrind=g; second=score; }
            }
            if(first!=null)Queue(n,first,grind);
            if(other!=null && (gate!=null || Noise()<.45f))Queue(n,other,otherGrind);
        }
    }
}
