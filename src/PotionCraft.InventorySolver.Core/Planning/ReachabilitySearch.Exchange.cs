using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A small, per-request sample of settled approaches. Hash collisions
    // only evict samples; they never close a search state. A prefix does
    // not have to reach the effect to improve somebody else's opening.
    internal sealed class Approaches
    {
        private readonly Prefix?[] _cells;
        internal Approaches(int memoryMiB)
        {
            int size=256;
            while (size<16384 && size*2<=memoryMiB*5) size*=2;
            _cells=new Prefix?[size];
        }
        private int Slot(int i,int j) => unchecked(i*73856093^j*19349663)&(_cells.Length-1);
        internal static int Bin(float v) => (int)MathF.Floor(v*1.65f);
        internal Prefix? At(int x,int y)
        {
            var p=Volatile.Read(ref _cells[Slot(x,y)]);
            return p!=null && Bin(p.Position.X)==x && Bin(p.Position.Y)==y ? p : null;
        }
        internal void Record(Prefix p)
        {
            if (p.Tail!=null || p.Depth==0 || p.Steps.Length>48) return;
            int i=Bin(p.Position.X),j=Bin(p.Position.Y),k=Slot(i,j);
            var old=Volatile.Read(ref _cells[k]);
            if (old!=null && Bin(old.Position.X)==i && Bin(old.Position.Y)==j &&
                old.Cost-1.2*old.Health<=p.Cost-1.2*p.Health+.00001) return;
            Interlocked.CompareExchange(ref _cells[k],p,old);
        }
    }

    private void Exchange()
    {
        var bank=_lane.Shared.Samples;
        var pool=_lane.Shared.Pool!;
        if (bank==null) return;
        var timer=Stopwatch.StartNew();
        var duration=Math.Min(.18,_options.BudgetSeconds*.034);
        var plans=Enumerable.Range(1,Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount))
            .Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.MaterialCost?.Complete==true && p.PredictedTier==3 && p.IngredientCount>1)
            .OrderBy(p=>p.MaterialCost!.Added).ToArray();
        if (plans.Length==0) return;
        var lane=_lane.Index;
        var round=_lane.Round;
        var plan=plans[lane%4<2 ? 0 : (lane+round)%plans.Length];
        var steps=plan.Steps;
        int last=steps.Count-1;
        if (last>0 && steps[last-1].Action==RecipeAction.Salt) last--;
        var anchors=new List<(int index,Point2 p,double cost,int count)>();
        var price=0d;
        var depth=0;
        for (int i=0;i<last;i++)
        {
            var s=steps[i];
            if (s.Action==RecipeAction.Ingredient) depth++;
            if (s.Action is RecipeAction.Ingredient or RecipeAction.Salt)
                price+=s.Amount*_prices.Price(s.IngredientId);
            if (s.ExpectedRemainingPathLength<.0001f && s.ExpectedPosition is { } at &&
                depth>0 && Math.Abs(TierRules.DeltaAngle(s.ExpectedAngle,_world.BaseAngle))<.001f)
                anchors.Add((i+1,at,price,depth));
        }
        var rng=new Random(14591*lane+797*round);
        var index=_fitIndex ??= _materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var origin=_world.BasePosition;
        for (int a=0;a<anchors.Count;a++)
        {
            Check();
            var anchor=anchors[(a+lane*13+round)%anchors.Count];
            var ray=anchor.p-origin;
            if (ray.Length<.1f) continue;
            var dir=ray/ray.Length;
            var options=new List<(Prefix p,float pull,float priority)>();
            for (int k=0;k<=12;k++)
            {
                var pivot=anchor.p+dir*(k*.93f);
                int x=Approaches.Bin(pivot.X),y=Approaches.Bin(pivot.Y);
                for (int dx=-2;dx<=2;dx++)
                for (int dy=-2;dy<=2;dy++)
                {
                    var p=bank.At(x+dx,y+dy);
                    if (p==null || p.Cost>=anchor.cost-.0001 ||
                        Math.Abs(TierRules.DeltaAngle(p.Angle,_world.BaseAngle))>.001f) continue;
                    int pieces=depth+p.Depth-anchor.count;
                    if (pieces>_options.MaxIngredients || !WorthTrying(pieces,price+p.Cost-anchor.cost,pool)) continue;
                    var v=p.Position-origin;
                    if (v.Length<.1f) continue;
                    var move=Math.Max(0,v.Length-Point2.Dot(ray,v)/v.Length);
                    if ((int)MathF.Round(move/.93f)!=k) continue;
                    var gap=(v*(1-move/v.Length)-ray).Length;
                    float score=gap*(lane%2==0 ? 4 : 10)+(float)p.Cost+.05f*move;
                    options.Add((p,move,score));
                }
            }
            int n=0;
            foreach (var (p,move,_) in options.OrderBy(o=>o.priority))
            {
                Check();
                if (timer.Elapsed.TotalSeconds>=duration) return;
                if (n++>=16) break;
                var init=p;
                if (move>.02f)
                {
                    var v=p.Position-origin;
                    init=Pull(p,p.Position-v*(move/v.Length));
                    if (init==null) continue;
                }
                var actions=new RecipeStep[init.Steps.Length+last-anchor.index];
                Array.Copy(init.Steps,actions,init.Steps.Length);
                for (int j=anchor.index;j<last;j++) actions[init.Steps.Length+j-anchor.index]=steps[j];
                _stats.ExchangeTrials++;
                bool restored=lane%4==0 && RestoreJoin((RecipeStep[])actions.Clone(),index,init.Steps.Length,anchor.p,rng,n>6);
                if ((restored || Fit(actions,index,init.Steps.Length,rng,n>6)) && _hit!=null)
                {
                    if (pool.Publish(_request,_hit)) _stats.ExchangeWins++;
                    _hit=null;
                    return;
                }
            }
        }
    }
}
