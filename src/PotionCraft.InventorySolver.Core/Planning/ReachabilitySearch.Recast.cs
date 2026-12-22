using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // The original grinds need not be close to the cheapest solution.
    // Change the inventory, then search again along the whole chain.
    // Keep several positions at each prefix. Solve the final two grinds
    // against the pour ray, independently of their previous values.
    private void Recast()
    {
        if (_hasSwamp || _materials.Length<2 || _options.MaxIngredients<3) return;
        var pool=_lane.Shared.Pool!;
        int cap=Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients);
        var plans=Enumerable.Range(3,cap-2).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==3 && p.MaterialCost?.Complete==true &&
                p.Steps.All(s=>s.Action is RecipeAction.Ingredient or RecipeAction.Pour or RecipeAction.Collect) &&
                p.Steps.All(s=>s.Action!=RecipeAction.Ingredient || s.StirToEnd && !s.QueueOnly))
            .OrderBy(p=>p.MaterialCost!.Added).ToArray();
        if (plans.Length==0) return;
        var rng=new Random(_lane.Index*4177+_lane.Round*2311);
        var plan=plans[_lane.Index%3==1 ? rng.Next(plans.Length) : 0];
        var entries=plan.Steps.Where(s=>s.Action==RecipeAction.Ingredient).ToArray();
        if (entries.Length>18) return;
        var index=_fitIndex ??= _materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var original=entries.Select(e=>index[e.IngredientId]).ToArray();
        var brew=_request.Snapshot.Brew!;
        var initial=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var root=new Prefix(brew.Position,Array.Empty<RecipeStep>(),initial,0,brew.Health,brew.Angle);
        var clock=Stopwatch.StartNew();
        var seconds=Math.Min(.44,_options.BudgetSeconds*.083);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=seconds; }
        var edits=new List<(int i,Material? m,double rank)>();
        for (int i=0;i<original.Length;i++)
        {
            var old=original[i];
            var prior=old.Path.EndAtGrind(entries[i].GrindFraction);
            edits.Add((i,null,prior.Length+rng.NextDouble()));
            foreach (var m in _materials)
            {
                if (m.Price>=old.Price-.0001) break;
                var d=m.Path.EndAtGrind(Project(m.Path,prior)).DistanceTo(prior);
                edits.Add((i,m,d+.08*m.Price+rng.NextDouble()*1.6));
            }
        }
        var sorted=edits.OrderBy(e=>e.rank).ToArray();
        for (int pass=0;pass<4 && !Stop();pass++)
        foreach (var (i,m,_) in sorted)
        {
            if (Stop()) return;
            var chain=original.ToList();
            if (m==null) chain.RemoveAt(i); else chain[i]=m;
            if (chain.Count<3 || !WorthTrying(chain.Count,chain.Sum(item=>item.Price),pool)) continue;
            if (pass!=0 || _lane.Index%4==0)
            {
                int swap=rng.Next(chain.Count);
                int replace=Math.Min(i,chain.Count-1);
                (chain[swap],chain[replace])=(chain[replace],chain[swap]);
            }
            var used=initial;
            bool valid=true;
            foreach (var item in chain)
            {
                if (!CanAdd(used,item,0)) { valid=false; break; }
                used=used.Add(item.Id);
            }
            if (!valid || !_order.TerminalMaterialsSatisfied(used)) continue;
            if (Walk(chain)) return;
        }

        bool Walk(List<Material> chain)
        {
            int n=chain.Count;
            float[,] support=new float[n+1,Support.Last+1];
            for (int j=n-1;j>=0;j--)
            {
                var hull=chain[j].Envelope.Value;
                for (int k=0;k<=Support.Last;k++) support[j,k]=support[j+1,k]+hull.Max[k]+
                    (j==n-1 ? hull.Extra[k] : 0);
            }
            var normals=Enumerable.Range(0,Support.Last+1).Select(j=>Support.Normal(_axis,j)).ToArray();
            float Slack(int j,Point2 p)
            {
                float margin=float.PositiveInfinity;
                var delta=_target-p;
                for (int k=0;k<normals.Length;k++)
                    margin=Math.Min(margin,support[j,k]-Point2.Dot(normals[k],delta));
                return margin;
            }
            if (Slack(0,root.Position)<-.005f) return false;
            _stats.RecastTests++;
            if (!_world.Physics.InstantRegeneration && _options.MemoryMiB>=256 &&
                _world.Physics.Offset.Length<1e-5f && chain.All(z=>!z.Path.Definition.IsTeleportation) &&
                (_lane.Index/4+_lane.Round)%3!=0)
                return BalanceHealth(root,chain,entries,rng,Stop);
            var active=new List<Prefix>{root};
            int width=_lane.Index%3==0 ? 32 : 14;
            float health=.8f+2f*(float)rng.NextDouble();
            for (int j=0;j<n-2;j++)
            {
                var m=chain[j];
                var path=m.Path.Full;
                var next=new Dictionary<(int,int),(float rank,Prefix child)>();
                foreach (var here in active)
                {
                    if (Stop()) return false;
                    float min=path.Length*m.Path.Definition.UngroundFraction;
                    void Probe(float arc)
                    {
                        var estimated=here.Position+path.AtDistance(arc);
                        float slack=Slack(j+1,estimated);
                        if (slack<-.005f) return;
                        var bin=((int)MathF.Round(estimated.X*7),(int)MathF.Round(estimated.Y*7));
                        float rating=Math.Min(1.4f,slack)+.16f*slack+(float)rng.NextDouble()*.38f;
                        if (next.TryGetValue(bin,out var before) && before.rank>=rating+health) return;
                        var child=Advance(here,m,m.Path.GrindAtArc(arc));
                        if (child==null || child.Health<HealthReserve(_world.Physics)) return;
                        rating+=child.Health*health;
                        if (before.child==null || rating>before.rank) next[bin]=(rating,child);
                    }
                    Probe(path.Length);
                    Probe(min);
                    var step=Math.Max(.14f,(path.Length-min)/19);
                    for (float s=path.Length-step*(float)rng.NextDouble();s>min;s-=step) Probe(s);
                }
                if (next.Count==0) return false;
                active=next.Values.OrderByDescending(e=>e.rank).Take(width).Select(e=>e.child).ToList();
            }
            foreach (var p in active)
            {
                if (Stop()) break;
                var need=_target-p.Position;
                var x=Point2.Dot(_axis,need);
                var y=Point2.Cross(_axis,need);
                if (Join(p,chain[n-2],chain[n-1],x,y) || chain[n-1]!=chain[n-2] &&
                    Join(p,chain[n-1],chain[n-2],x,y))
                {
                    if (_hit!=null && pool.Publish(_request,_hit)) _stats.RecastWins++;
                    _hit=null;
                    return true;
                }
            }
            return false;
        }
    }
}
