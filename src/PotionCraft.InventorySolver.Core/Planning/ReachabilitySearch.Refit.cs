using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    private bool _refitting;

    // Only the current request's verified Pareto pool can provide starting
    // points. No catalogue, previous query or target-specific list is consulted.
    internal static void RefitPool(SearchRequest request, SearchOptions options, SearchDiagnostics stats,
        OrderConstraints order, Func<bool> expired, CancellationToken token, Frontier lane)
    {
        if (lane.Shared.Pool == null || lane.Shared.Materials == null) return;
        var pass = new ReachabilitySearch(request,options,stats,3,order,expired,token,lane) {
            _materials = lane.Shared.Materials, _refitting = true
        };
        try { pass.Refit(); }
        catch (EndOfProbe) { stats.GeometryTimedOut = true; }
    }

    private void Refit()
    {
        var pool = _lane.Shared.Pool!;
        var materials = _materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var slots = Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients);
        var lane = _lane.Index;
        var rng = new Random((lane+1)*1279 + _lane.Round++ * 7709);
        var iteration = 0;
        var unchanged = 0;
        while (unchanged < 70)
        {
            Check();
            var plans = Enumerable.Range(1,slots).Select(k=>pool.At(k)).OfType<SearchCandidate>()
                .Select(c=>c.Plan).Where(p=>p.MaterialCost?.Complete == true && p.PredictedTier == 3 &&
                    p.Steps.All(s => s.Action != RecipeAction.Ingredient || materials.ContainsKey(s.IngredientId)))
                .OrderBy(p=>p.MaterialCost!.Added).ToArray();
            if (plans.Length == 0) return;
            var plan = iteration % 4 == 3 ? plans[rng.Next(plans.Length)] : plans[0];
            var original = plan.Steps.Take(plan.Steps.Count-1).ToList();
            if (original.Count > 0 && original[^1].Action == RecipeAction.Salt) original.RemoveAt(original.Count-1);
            if (original.Count == 0) return;
            var selectable = Enumerable.Range(0,original.Count)
                .Where(i=>original[i].Action is RecipeAction.Ingredient or RecipeAction.Salt)
                .OrderByDescending(i=>_prices.Price(original[i].IngredientId)*original[i].Amount).ToList();
            if (selectable.Count == 0) return;
            if (selectable.Count == 1 && plan.SaltGrains == 0 && plans.Length == 1 && iteration > 4) return;
            var ix = selectable[(lane+iteration) % selectable.Count];
            var s = original[ix];
            var before = _stats.RefitWins;
            var oldEnd = s.ExpectedPosition ?? default;
            var oldStart = ix > 0 ? original[ix-1].ExpectedPosition ?? default : _request.Snapshot.Brew!.Position;
            void Probe(List<RecipeStep> variant)
            {
                Check();
                if (variant.Count == 0) return;
                var price = _prices.Estimate(variant);
                var count = variant.Count(a=>a.Action==RecipeAction.Ingredient);
                if (!WorthTrying(count,price.Added,pool)) return;
                _stats.RefitTrials++;
                if (Fit(variant.ToArray(),materials,ix,rng,iteration>0))
                {
                    if (_hit != null && pool.Publish(_request,_hit)) _stats.RefitWins++;
                    _hit = null;
                }
            }

            if (s.Action == RecipeAction.Salt)
            {
                int reduce = (iteration%5) switch {
                    0 => s.Amount, 1 => Math.Max(1,s.Amount/4), 2 => 1, 3 => 5, _ => rng.Next(1,s.Amount+1) };
                if (reduce >= s.Amount) original.RemoveAt(ix);
                else original[ix] = new RecipeStep(s.IngredientId,s.Name,0,s.Instruction,s.ExpectedPosition,
                    RecipeAction.Salt,s.ExpectedAngle,amount:s.Amount-reduce);
                Probe(original);
            }
            else
            {
                if (s.StirToEnd && !s.QueueOnly)
                {
                    var shorter = new List<RecipeStep>(original);
                    shorter.RemoveAt(ix);
                    Probe(shorter);
                    if (ix < shorter.Count && shorter[ix].Action == RecipeAction.Pour)
                    {
                        shorter.RemoveAt(ix);
                        Probe(shorter);
                    }
                    var current = materials[s.IngredientId];
                    var delta = oldEnd - oldStart;
                    var cheaper = _materials.Where(m=>m.Price < current.Price)
                        .Select(m=>(m, grind:Project(m.Path,delta)))
                        .OrderBy(x=>x.m.Path.EndAtGrind(x.grind).DistanceTo(delta)+x.m.Price*.03).ToArray();
                    for (int k=0; k<Math.Min(5,cheaper.Length); k++)
                    {
                        var sub = cheaper[k < 3 ? k : rng.Next(cheaper.Length)];
                        var variant = new List<RecipeStep>(original);
                        variant[ix] = sub.m.Step(sub.grind);
                        Probe(variant);
                    }
                }
                if (plan.SaltGrains > 0) Probe(original);
            }
            iteration++;
            unchanged = before == _stats.RefitWins ? unchanged+1 : 0;
        }
    }

    private bool Fit(RecipeStep[] actions, Dictionary<string,Material> materials, int edit, Random rng, bool perturb)
    {
        var first = Math.Min(edit,actions.Length);
        while (first > 0 && actions[first-1].Action != RecipeAction.Vortex) first--;
        var end = Math.Min(edit,actions.Length);
        while (end < actions.Length && actions[end].Action != RecipeAction.Vortex) end++;
        var reset = end < actions.Length ? _world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==actions[end].IngredientId) : null;
        var aim = reset?.EntryCenter ?? _target;
        var controls = new List<(int Index,float Min,float Max,float Scale)>();
        var values = new float[actions.Length];
        for (int i=0; i<actions.Length; i++)
        {
            var a=actions[i];
            var changingGrind = a.Action==RecipeAction.Ingredient && !a.QueueOnly && a.StirToEnd;
            values[i]=changingGrind ? a.GrindFraction : a.TravelDistance;
            if (i<first || i>=end) continue;
            if (changingGrind)
                controls.Add((i,0,1,Math.Min(.42f,2f/Math.Max(.1f,materials[a.IngredientId].Path.Full.Length))));
            else if (a.Action==RecipeAction.Pour) controls.Add((i,.001f,a.TravelDistance+5,1.6f));
            else if (a.Action==RecipeAction.VortexArc) controls.Add((i,.04f,a.TravelDistance+2,1.15f));
            else if (a.Action is RecipeAction.Stir or RecipeAction.Ingredient && !a.QueueOnly && !a.StirToEnd)
                controls.Add((i,.006f,a.TravelDistance+2,.72f));
        }
        if (perturb && controls.Count>0)
        {
            for (int j=0;j<Math.Min(3,controls.Count);j++)
            {
                var c=controls[rng.Next(controls.Count)];
                values[c.Index] = Math.Clamp(values[c.Index]+c.Scale*((float)rng.NextDouble()-.5f),c.Min,c.Max);
            }
        }
        var jacobian = new Point2[controls.Count];
        var origin = _world.BasePosition;
        var brew = _request.Snapshot.Brew!;
        bool Forward(out Point2 p)
        {
            p=brew.Position;
            var angle=brew.Angle;
            var spin=0f;
            Material? pending=null;
            float cursor=0;
            for (int i=0;i<end;i++)
            {
                var a=actions[i];
                switch(a.Action)
                {
                    case RecipeAction.Ingredient:
                        if (pending != null) return false;
                        pending=materials[a.IngredientId]; cursor=0; spin=0;
                        if (a.QueueOnly) break;
                        if (a.StirToEnd) { p+=pending.Path.EndAtGrind(values[i]); pending=null; break; }
                        goto case RecipeAction.Stir;
                    case RecipeAction.Stir:
                    case RecipeAction.Teleport:
                        if (pending==null) return false;
                        var path=pending.Path.Full;
                        var after=a.StirToEnd ? path.Length : cursor+values[i];
                        if (after>path.Length+.0001f) return false;
                        p+=(path.AtDistance(after)-path.AtDistance(cursor)).Rotate(spin);
                        cursor=after;
                        if (a.StirToEnd) pending=null;
                        break;
                    case RecipeAction.Salt:
                        var turn=a.Amount*(a.IngredientId==_world.Salts.SunId?_world.Salts.SunDeltaDegrees:_world.Salts.MoonDeltaDegrees);
                        angle+=turn; spin+=turn;
                        break;
                    case RecipeAction.Pour:
                        var v=origin-p;
                        var to=p+v*Math.Min(1,values[i]/Math.Max(.00001f,v.Length));
                        var delta=BrewingSimulator.PourRotation(p,to,origin,angle,_world.BaseAngle,_world.PourDegreesPerUnit);
                        p=to; angle+=delta;
                        if (_request.RotatePathOnPour) spin+=delta;
                        break;
                    case RecipeAction.Vortex:
                        if (a.ExpectedPosition is not { } exit) return false;
                        p=exit;
                        break;
                    case RecipeAction.VortexArc:
                        var vortex=_sim.TouchingVortex(p,angle,.6f);
                        if (vortex==null) return false;
                        var r=p-vortex.EntryCenter;
                        var radius=r.Length;
                        if (radius<.04f) return false;
                        float theta=values[i]/radius;
                        for (int k=0;k<3;k++)
                        {
                            if (!PredictArc(p,vortex,theta,out _,out var travel)) return false;
                            theta+= (values[i]-travel)/Math.Max(.1f,radius-.15915f*theta);
                        }
                        if (!PredictArc(p,vortex,theta,out p,out _)) return false;
                        break;
                    default: return false;
                }
            }
            return true;
        }
        for (int iteration=0; iteration<14; iteration++)
        {
            Check();
            if (!Forward(out var here)) return false;
            var residual=aim-here;
            if (residual.Length < (reset == null ? .003f : reset.ColliderRadius*.86f) ||
                iteration == 13 || controls.Count == 0)
            {
                if (reset == null && residual.Length>.45f && RayGap(here)>.08f) return false;
                foreach (var c in controls)
                {
                    var a=actions[c.Index];
                    var grind=a.Action==RecipeAction.Ingredient && a.StirToEnd;
                    actions[c.Index]=new RecipeStep(a.IngredientId,a.Name,grind?values[c.Index]:a.GrindFraction,
                        a.Instruction,a.ExpectedPosition,a.Action,a.ExpectedAngle,grind?a.TravelDistance:values[c.Index],
                        a.StirToEnd,a.MinimumGrind,a.IsTeleportation,a.Amount,a.TargetHeat,queueOnly:a.QueueOnly);
                }
                var moved=Replay(actions);
                return _trace.Count==actions.Length && Finish(_trace.ToArray(),moved.Position,moved.Angle);
            }
            // Damped least squares on the two endpoint coordinates. Each
            // column includes translation of the complete downstream chain.
            float xx=.003f, xy=0, yy=.003f;
            for (int j=0;j<controls.Count;j++)
            {
                var c=controls[j];
                var x=values[c.Index];
                values[c.Index]=Math.Clamp(x+(x+.01f*c.Scale<c.Max ? .01f : -.01f)*c.Scale,c.Min,c.Max);
                var step=values[c.Index]-x;
                var d=Math.Abs(step)>.000001f && Forward(out var q) ? (q-here)*(c.Scale/step) : default;
                values[c.Index]=x;
                if (x>=c.Max && Point2.Dot(d,residual)>0 || x<=c.Min && Point2.Dot(d,residual)<0) d=default;
                jacobian[j]=d;
                xx+=d.X*d.X; xy+=d.X*d.Y; yy+=d.Y*d.Y;
            }
            var determinant=xx*yy-xy*xy;
            if (determinant<=1e-8f) return false;
            var w=new Point2(yy*residual.X-xy*residual.Y,xx*residual.Y-xy*residual.X)/determinant;
            for (int j=0;j<controls.Count;j++)
            {
                var c=controls[j];
                var step=Math.Clamp(Point2.Dot(jacobian[j],w),-1.2f,1.2f)*c.Scale;
                values[c.Index]=Math.Clamp(values[c.Index]+step,c.Min,c.Max);
            }
        }
        return false;
    }
}
