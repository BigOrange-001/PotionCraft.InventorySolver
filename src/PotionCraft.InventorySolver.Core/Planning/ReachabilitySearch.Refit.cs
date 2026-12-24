using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    private bool _refitting;
    private Dictionary<string,Material>? _fitIndex;
    private Random? _nearby;

    // A cheap chain may miss the target but span it when earlier grinds,
    // sweeps and pours slide together. Fit it before discarding its family.
    private void FitNearby(Prefix node)
    {
        if (node.Depth==0 || node.Steps.Length==0 ||
            !_order.TerminalMaterialsSatisfied(node.Used)) return;
        var gap=RayGap(node.Position);
        if (gap<.0003f || gap>2.7f) return;
        var pool=_lane.Shared.Pool!;
        if (!WorthTrying(node.Depth,node.Cost,pool)) return;
        var forward=Point2.Dot(_axis,node.Position-_target);
        var goal=_target+_axis*Math.Max(0,forward);
        var rng=_nearby ??= new Random(_lane.Index*313+731);
        var index=_fitIndex ??= _materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var steps=node.Steps;
        // Tilt towards stopping short on the last material, even before its
        // minimum grind endpoint. The remaining path can stay in the pot.
        if (steps[^1].Action==RecipeAction.Ingredient && !steps[^1].IsTeleportation &&
            steps[^1].StirToEnd && !steps[^1].QueueOnly && _lane.Index%2==0)
        {
            var last=steps[^1];
            var path=index[last.IngredientId].Path;
            var length=path.AtGrind(last.GrindFraction).Length;
            steps=steps.ToArray();
            steps[^1]=new RecipeStep(last.IngredientId,last.Name,1,"搅到标记处停手",
                node.Position,expectedAngle:node.Angle,travelDistance:length,stirToEnd:false);
        }
        _stats.RefitTrials++;
        var actions=steps.ToArray();
        if (!Fit(actions,index,actions.Length,rng,false,goal)) return;
        if (_hit!=null && pool.Publish(_request,_hit)) _stats.RefitWins++;
        _hit=null;
    }

    // Only the current request's verified Pareto pool can provide starting
    // points. No catalogue, previous query or target-specific list is consulted.
    internal static void PolishPool(SearchRequest request, SearchOptions options, SearchDiagnostics stats,
        OrderConstraints order, Func<bool> expired, CancellationToken token, Frontier lane)
    {
        if (lane.Shared.Pool == null || lane.Shared.Materials == null || expired()) return;
        var pass = new ReachabilitySearch(request,options,stats,3,order,expired,token,lane) {
            _materials = lane.Shared.Materials, _refitting = true
        };
        try { pass.Refit(); }
        catch (EndOfProbe) { stats.GeometryTimedOut=true; }
    }

    internal static void RefitPool(SearchRequest request, SearchOptions options, SearchDiagnostics stats,
        OrderConstraints order, Func<bool> expired, CancellationToken token, Frontier lane, bool structural=false)
    {
        if (lane.Shared.Pool == null || lane.Shared.Materials == null) return;
        var pass = new ReachabilitySearch(request,options,stats,3,order,expired,token,lane) {
            _materials = lane.Shared.Materials, _refitting = true
        };
        // No refiner owns a guaranteed slice. Rotate the first job and
        // advance the generation even when an earlier job hits the clock.
        var jobs=new List<Action>(15);
        bool rotate=request.AllowRotationSalts && !order.ForbidsSalts;
        // A settled portal accepts any safe approach inside its entry disk.
        // Refit it early, then let the other workers improve the new tail.
        if (lane.Count >= 8 && lane.Index % 3 == 2 && request.AllowVortex &&
            request.World.Map.Vortexes.Count > 0 && pass._target.DistanceTo(pass._world.BasePosition) >= 28)
            jobs.Add(pass.Reenter);
        if (lane.Index%3==0 && rotate && request.AllowVortex) jobs.Add(pass.ResumeTransfer);
        if (rotate && lane.Index%6==1 && lane.Round>0 && request.AllowVortex && request.World.Map.Vortexes.Count>0)
            jobs.Add(()=>pass.TransitQueue(token));
        if (lane.Index%3==2) jobs.Add(()=>pass.FanQueue(token));
        if (lane.Index%4==2 && rotate) jobs.Add(pass.DelayTurn);
        if (lane.Index%4==1 && rotate && lane.Round%3!=2) jobs.Add(()=>pass.PlanDirections(false));
        if (lane.Index%4==0 && rotate && lane.Round>0) jobs.Add(()=>pass.PlanDirections(true));
        if (lane.Index%4==3 && rotate) jobs.Add(pass.ReduceSteering);
        if (lane.Index%4==1 && rotate && !pass._hasSwamp && lane.Round%3==2) jobs.Add(pass.PriceDraws);
        if (lane.Index%2==0 && !request.World.Physics.InstantRegeneration) jobs.Add(pass.SearchMixtures);
        if (lane.Index%3==0 && !request.World.Physics.InstantRegeneration) jobs.Add(pass.ReverseWine);
        if (lane.Index%3==1 && request.AllowVortex && request.World.Map.Vortexes.Count>0)
            jobs.Add(pass.ReverseTriples);
        if (lane.Index%4==0 && request.AllowVortex && request.World.Map.Vortexes.Count>1) jobs.Add(pass.ChainGates);
        if (lane.Index%3==2 && rotate) jobs.Add(pass.DosePairs);
        if (lane.Index%4==2) jobs.Add(pass.Recast);
        if (lane.Index%3==1 && request.AllowVortex) jobs.Add(pass.MatchRim);
        if (lane.Index%3==0 && request.AllowVortex) jobs.Add(pass.OrbitQueue);
        if (lane.Index%2==1 && rotate && lane.Round>=lane.NextBatch)
        {
            jobs.Add(() =>
            {
                int before=stats.BatchTrials, wins=stats.BatchWins;
                try { pass.TurnBatch(token); }
                finally
                {
                    if (stats.BatchWins>wins) lane.BatchBackoff=0;
                    else if (stats.BatchTrials-before>=64)
                        lane.BatchBackoff=Math.Min(4,lane.BatchBackoff+1);
                    lane.NextBatch=lane.Round+(1<<lane.BatchBackoff);
                }
            });
        }
        if (lane.Index%2==1) jobs.Add(()=>pass.ReplanWindow(token));
        if (lane.Index%3==0 && request.AllowVortex) jobs.Add(pass.Reenter);
        if (lane.Index%2==0) jobs.Add(pass.Exchange);
        if (lane.Index%3==2 && request.AllowVortex) jobs.Add(()=>pass.LinkSpirals(token));
        if (lane.Index%4==0 || lane.Count==1) jobs.Add(()=>pass.CombineSupports(token));
        if (lane.Index%4==0 || lane.Index%6==1) jobs.Add(pass.Shortcut);
        if (lane.Index%3==1 || lane.Count==1) jobs.Add(pass.Splice);
        if (lane.Index%3!=1 && rotate) jobs.Add(()=>pass.Rewire(token));
        if (!structural) jobs.Add(pass.Refit);
        else
        {
            if (lane.Index%2==0) jobs.Add(() => pass.ReplanWindow(token));
            if (lane.Index%2!=0) jobs.Add(pass.Exchange);
        }
        int start=lane.Round==0 ? 0 : (lane.Index+lane.Round)%jobs.Count;
        try
        {
            if(lane.BridgeShare>0) pass.SearchCorridors(token);
            if (lane.Count>=4 && lane.Index%3!=0 && pass._target.DistanceTo(pass._world.BasePosition)>20)
                pass.ExploreTides();
            if (rotate && request.AllowVortex && lane.Index%6==2 && lane.Round>0) pass.InvertQueue();
            for (int i=0;i<jobs.Count && !expired();i++) jobs[(start+i)%jobs.Count]();
        }
        catch (EndOfProbe) { stats.GeometryTimedOut = true; }
        finally { lane.Round++; }
    }

    // Use only a prefix from this search. Select a real settled stop and
    // recover its health from replay. Discard the rest of the recipe and
    // independently steer one new contour from that point.
    private void Rewire(CancellationToken token)
    {
        var shared=_lane.Shared;
        _field=shared.Field;
        if (_field==null || _options.MaxIngredients<3) return;
        var pool=shared.Pool!;
        var candidates=Enumerable.Range(1,Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount))
            .Select(k=>pool.At(k)).OfType<SearchCandidate>().Where(x=>x.Plan.PredictedTier==3).ToArray();
        if (candidates.Length==0 || candidates[0].Plan.IngredientCount<=2) return;
        var plan=candidates[_lane.Index % 4 == 2 ? _lane.Round % candidates.Length : 0].Plan;
        var options=Anchors(plan,candidates[0].Plan.IngredientCount-2,token);
        if (options.Count==0) return;
        var ix=(_lane.Index*5+_lane.Round*7)%options.Count;
        SearchChords(options[ix],true);
    }

    private List<Prefix> Anchors(RecipePlan plan,int cap,CancellationToken token)
    {
        var pool=_lane.Shared.Pool!;
        var held=new IngredientUsage(_request.Snapshot.Brew!.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var options=new List<Prefix>();
        int count=0;
        var price=0d;
        var verified=RecipeReplay.Run(_request,plan,simulator:_sim,checkpoint:Check,
            observe:(i,position,angle,health,remaining) =>
            {
                token.ThrowIfCancellationRequested();
                var action=plan.Steps[i];
                if (action.Action==RecipeAction.Ingredient) count++;
                if (action.Action is RecipeAction.Ingredient or RecipeAction.Salt)
                {
                    if (action.Action==RecipeAction.Ingredient) held=held.Add(action.IngredientId);
                    price+=_prices.Price(action.IngredientId)*action.Amount;
                }
                if (remaining>.0001f || count<1 || count>cap ||
                    action.Action is RecipeAction.Collect or RecipeAction.Salt || !WorthTrying(count+1,price,pool)) return;
                options.Add(new Prefix(position,plan.Steps.Take(i+1).ToArray(),held,price,health,angle,count));
            });
        if (!verified.Success) options.Clear();
        return options;
    }

    private Prefix? Focus()
    {
        var pool=_lane.Shared.Pool!;
        var best=Enumerable.Range(1,Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount))
            .Select(i=>pool.At(i)).OfType<SearchCandidate>().Select(c=>c.Plan)
            .Where(p=>p.PredictedTier==_goal && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added).FirstOrDefault();
        if (best==null || best.IngredientCount<3) return null;
        if (!ReferenceEquals(_lane.FocusedOn,best))
        {
            _lane.FocusedOn=best;
            _lane.FocusIndex=0;
        }
        var options=Anchors(best,best.IngredientCount-1,default);
        if (_lane.FocusIndex>=options.Count) return null;
        int ix=(_lane.Index*7+_lane.FocusIndex++)%options.Count;
        return options[ix];
    }

    private void Refit()
    {
        var pool = _lane.Shared.Pool!;
        var materials = _materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var slots = Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients);
        var lane = _lane.Index;
        var rng = new Random((lane+1)*1279 + _lane.Round * 7709);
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
            void Probe(List<RecipeStep> variant,bool requeue=false,bool exact=false)
            {
                Check();
                if (variant.Count == 0) return;
                var price = _prices.Estimate(variant);
                var count = variant.Count(a=>a.Action==RecipeAction.Ingredient);
                if (!WorthTrying(count,price.Added,pool)) return;
                _stats.RefitTrials++;
                if (requeue) _stats.RequeueTrials++;
                if (Fit(variant.ToArray(),materials,ix,rng,!exact && iteration>0 && (!requeue || iteration%3!=1)))
                {
                    if (_hit != null && pool.Publish(_request,_hit))
                    {
                        _stats.RefitWins++;
                        if (requeue) _stats.RequeueWins++;
                    }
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
                    // A single costly move may be dominated by two cheap
                    // strokes even when neither one can span it. Alternate
                    // projections along both full grind intervals, then
                    // let Fit readjust the neighbors and replay the route.
                    if (_request.Optimization==OptimizationMode.CostFirst && !_order.PrefersCount &&
                        plan.IngredientCount<slots && iteration<selectable.Count && (lane%2==0 || _lane.Count==1) &&
                        current.Price>2*_materials[0].Price && delta.Length>.1f)
                    {
                        var pairs=new List<(Material a,Material b,float u,float v,double score)>();
                        float x=Point2.Dot(_axis,delta), y=Point2.Cross(_axis,delta);
                        foreach (var a in _materials)
                        {
                            if (a.Price+_materials[0].Price>=current.Price) break;
                            Check();
                            foreach (var b in _materials)
                            {
                                if (a.Price+b.Price>=current.Price) break;
                                if ((a==b && a.Limit<2) ||
                                    !a.Track.Overlaps(b.Track,x,y,.45f)) continue;
                                var u=Project(a.Path,delta*.5f);
                                var v=Project(b.Path,delta-a.Path.EndAtGrind(u));
                                u=Project(a.Path,delta-b.Path.EndAtGrind(v));
                                var gap=delta.DistanceTo(a.Path.EndAtGrind(u)+b.Path.EndAtGrind(v));
                                if (gap<.45f) pairs.Add((a,b,u,v,gap+.025*(a.Price+b.Price)));
                            }
                        }
                        foreach (var pair in pairs.OrderBy(p=>p.score).Take(3))
                        {
                            var variant=new List<RecipeStep>(original);
                            variant[ix]=pair.a.Step(pair.u);
                            variant.Insert(ix+1,pair.b.Step(pair.v));
                            Probe(variant,exact:true);
                        }
                    }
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
                else if (!s.IsTeleportation)
                {
                    // Changing the ingredient also changes all of its later
                    // strokes, including those after a pull or a portal.
                    var item=materials[s.IngredientId];
                    var length=item.Path.AtGrind(s.GrindFraction).Length;
                    int stop=ix+1;
                    while (stop<original.Count && original[stop].Action!=RecipeAction.Ingredient) stop++;
                    int first=ix,last=ix+1;
                    if (s.QueueOnly)
                    {
                        while (first>0 && original[first-1].QueueOnly && !original[first-1].IsTeleportation) first--;
                        while (last<original.Count && original[last].QueueOnly && !original[last].IsTeleportation) last++;
                    }
                    if (length>.01f && last-first>1)
                    {
                        // Do not skip the earlier members of a batch simply
                        // because their next instruction is another addition.
                        float offset=0;
                        for (int j=first;j<ix;j++)
                            offset+=materials[original[j].IngredientId].Path.PrefixAt(original[j].GrindFraction).Length;
                        var prior=item.Path.EndAtGrind(s.GrindFraction);
                        var choices=_materials.Where(m=>m.Price+1e-6<item.Price && !m.Path.Definition.IsTeleportation)
                            .OrderBy(m=>Math.Abs(length-m.Path.Full.Length)*.24f+m.Path.Full.End.DistanceTo(prior)).ToArray();
                        for (int k=0;k<Math.Min(5,choices.Length);k++)
                        {
                            var m=choices[k<2 ? k : rng.Next(choices.Length)];
                            float grind=(iteration+lane+k)%3==1 ? Project(m.Path,prior) : 1;
                            var variant=UpdateQueue(original,ix,last,offset,length,m,grind);
                            if (variant!=null) Probe(variant,true);
                        }
                    }
                    else if (length>.01f && (stop>ix+1 || !s.QueueOnly))
                    {
                        var choices=_materials.Where(m=>m.Price<item.Price && !m.Path.Definition.IsTeleportation)
                            .OrderBy(m=>Math.Abs(length-m.Path.Full.Length)*.38f+
                                m.Path.Full.End.DistanceTo(item.Path.EndAtGrind(s.GrindFraction))).ToArray();
                        for (int k=0;k<Math.Min(5,choices.Length);k++)
                        {
                            var m=choices[k<2 ? k : rng.Next(choices.Length)];
                            var variant=new List<RecipeStep>(original);
                            var ratio=m.Path.Full.Length/length;
                            for (int j=ix;j<stop;j++)
                            {
                                var old=original[j];
                                if (j!=ix && old.Action!=RecipeAction.Stir) continue;
                                variant[j]=new RecipeStep(m.Id,m.Path.Definition.Name,j==ix ? 1 : 0,old.Instruction,
                                    old.ExpectedPosition,old.Action,old.ExpectedAngle,old.TravelDistance*ratio,
                                    old.StirToEnd,queueOnly:old.QueueOnly);
                            }
                            Probe(variant);
                        }
                    }
                }
                if (plan.SaltGrains > 0) Probe(original);
            }
            iteration++;
            unchanged = before == _stats.RefitWins ? unchanged+1 : 0;
        }
    }

    // Preserve absolute cuts before the replacement, proportional cuts
    // within it, and the cursor relative to the following ingredient after
    // it. A single stir can cross either or both of those boundaries.
    internal static List<RecipeStep>? UpdateQueue(IReadOnlyList<RecipeStep> source,int ix,int after,
        float offset,float length,Material replacement,float grind)
    {
        if (length<=.0001f || replacement.Path.Definition.IsTeleportation || !source[ix].QueueOnly) return null;
        var changed=new List<RecipeStep>(source);
        var prior=source[ix];
        var def=replacement.Path.Definition;
        var size=replacement.Path.PrefixAt(grind).Length;
        changed[ix]=new RecipeStep(def.Id,def.Name,grind,prior.Instruction,prior.ExpectedPosition,
            expectedAngle:prior.ExpectedAngle,queueOnly:true);
        float Relative(float u) => u+(size-length)*Math.Clamp((u-offset)/length,0,1);
        float cursor=0;
        for (int j=after;j<source.Count;j++)
        {
            var step=source[j];
            if (step.Action is RecipeAction.Ingredient or RecipeAction.Collect or RecipeAction.Teleport) break;
            if (step.Action!=RecipeAction.Stir) continue;
            bool within=cursor>=offset-.0001f && cursor<offset+length-.0001f;
            float end=cursor+step.TravelDistance;
            float travel=Relative(end)-Relative(cursor);
            if (!step.StirToEnd && travel<.005f) return null;
            changed[j]=new RecipeStep(within ? def.Id : step.IngredientId,within ? def.Name : step.Name,
                0,step.Instruction,step.ExpectedPosition,step.Action,step.ExpectedAngle,travel,step.StirToEnd);
            if (step.StirToEnd) break;
            cursor=end;
        }
        return changed;
    }

    // Restore a join on the old route before moving the entire suffix.
    // In particular a small upstream displacement can completely change
    // the point of entry to the next whirlpool. The suffix must still
    // survive an actual replay, even if the local equations are exact.
    private bool RestoreJoin(RecipeStep[] actions, Dictionary<string,Material> materials,
        int cut,Point2 at,Random rng,bool perturb)
    {
        if (cut<=0 || cut>=actions.Length || actions[cut].Action==RecipeAction.Vortex) return false;
        _stats.LocalTrials++;
        if (!Fit(actions,materials,cut,rng,perturb,at,true)) return false;
        _stats.LocalFinishes++;
        return true;
    }

    // A grind changes both the end of that ingredient and the origin
    // and arc-length interval of every ingredient queued after it.
    // Evaluate the changing chain without allocating an appended polyline
    // for each column of the finite-difference Jacobian.
    internal static Point2 QueuePosition((Polyline Path,float Length)[] chain,int count,float distance,
        float[]? turnsAtThrow=null)
    {
        var p=default(Point2);
        for (int i=0;i<count;i++)
        {
            var (path,length)=chain[i];
            // Work in the frame of the original throw. A newly appended
            // segment must not inherit any earlier rotation of the queue.
            var offset=path.AtDistance(Math.Clamp(distance,0,length));
            if (turnsAtThrow!=null && turnsAtThrow[i]!=0) offset=offset.Rotate(-turnsAtThrow[i]);
            p+=offset;
            if (distance<=length) return p;
            distance-=length;
        }
        return p;
    }

    private bool Fit(RecipeStep[] actions, Dictionary<string,Material> materials, int edit, Random rng, bool perturb,
        Point2? preferred=null,bool local=false,int frozen=0)
    {
        var first = Math.Min(edit,actions.Length);
        while (first > 0 && actions[first-1].Action != RecipeAction.Vortex) first--;
        first=Math.Max(first,frozen);
        var end = Math.Min(edit,actions.Length);
        if (!local) while (end < actions.Length && actions[end].Action != RecipeAction.Vortex) end++;
        var reset = !local && end < actions.Length ? _world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==actions[end].IngredientId) : null;
        var aim = reset?.EntryCenter ?? preferred ?? _target;
        var shift=default(Point2);
        int corrections=0;
        // For a partially stirred, unqueued herb the variable is the cursor
        // distance, which can be greater than one. Never write it to the grind.
        static bool AdjustGrind(RecipeStep a) => a.Action==RecipeAction.Ingredient &&
            (a.QueueOnly ? !a.IsTeleportation : a.StirToEnd);
        var controls = new List<(int Index,float Min,float Max,float Scale)>();
        var values = new float[actions.Length];
        for (int i=0; i<actions.Length; i++)
        {
            var a=actions[i];
            var changingGrind = AdjustGrind(a);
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
        // Queued non-crystals are one continuous path. A stroke can
        // therefore cross an ingredient boundary before the next turn.
        var queueSize=0;
        for (int i=0;i<end;i++)
            if (actions[i].QueueOnly && !actions[i].IsTeleportation) queueSize++;
        var chain=queueSize==0 ? null : new (Polyline Path,float Length)[queueSize+1];
        var turnsAtThrow=chain==null ? null : new float[chain.Length];
        if (chain!=null) _stats.QueueFits++;
        int blocked=-1,slides=0;
        Point2 anchor=default;
        var motion=new float[controls.Count];
        float[]? gradients=null;
        bool Forward(out Point2 p)
        {
            p=brew.Position;
            var angle=brew.Angle;
            var spin=0f;
            Material? pending=null;
            int parts=0,activeThrow=-1;
            float limit=0;
            float cursor=0;
            for (int i=0;i<end;i++)
            {
                if (i==blocked) anchor=p;
                var a=actions[i];
                switch(a.Action)
                {
                    case RecipeAction.Ingredient:
                        if (pending!=null && (!a.QueueOnly || a.IsTeleportation ||
                            pending.Path.Definition.IsTeleportation)) return false;
                        if (pending==null)
                        {
                            cursor=0; spin=0; limit=0; parts=0;
                        }
                        else if (parts==0)
                        {
                            // The first throw may include a partial stir.
                            chain![0]=pending.Path.PrefixAt(actions[activeThrow].GrindFraction);
                            turnsAtThrow![0]=0;
                            parts=1;
                        }
                        activeThrow=i;
                        pending=materials[a.IngredientId];
                        if (a.QueueOnly && !a.IsTeleportation)
                        {
                            var next=pending.Path.PrefixAt(values[i]);
                            limit+=next.Length;
                            turnsAtThrow![parts]=spin;
                            chain![parts++]=next;
                            break;
                        }
                        parts=0;
                        limit=pending.Path.AtGrind(a.GrindFraction).Length;
                        if (a.QueueOnly) break;
                        if (a.StirToEnd) { p+=pending.Path.EndAtGrind(values[i]); pending=null; break; }
                        goto case RecipeAction.Stir;
                    case RecipeAction.Stir:
                    case RecipeAction.Teleport:
                        if (pending==null) return false;
                        var path=pending.Path.Full;
                        var after=a.StirToEnd ? limit : cursor+values[i];
                        if (after>limit+.0001f) return false;
                        var deltaPath=parts==0 ? path.AtDistance(after)-path.AtDistance(cursor) :
                            QueuePosition(chain!,parts,after,turnsAtThrow)-QueuePosition(chain!,parts,cursor,turnsAtThrow);
                        p+=deltaPath.Rotate(spin);
                        cursor=after;
                        if (a.StirToEnd || after>=limit-.0001f)
                        {
                            pending=null;
                            parts=0;
                        }
                        break;
                    case RecipeAction.Salt:
                        if (_world.ExtraSalts is { } extra)
                        {
                            if (a.IngredientId==extra.LifeId) break;
                            if (a.IngredientId==extra.VoidId)
                            {
                                if (pending==null || cursor+a.Amount*extra.Erasure<limit-.00001f) return false;
                                pending=null; parts=0;
                                break;
                            }
                        }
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
            var residual=aim-here-shift;
            blocked=-1;
            Point2 clearance=default;
            float stepAway=0;
            if (residual.Length < (reset == null ? .0003f : reset.ColliderRadius*.86f) ||
                iteration == 13 || controls.Count == 0)
            {
                if (reset == null && residual.Length>.45f && (local || RayGap(here+shift)>.08f)) return false;
                foreach (var c in controls)
                {
                    var a=actions[c.Index];
                    var grind=AdjustGrind(a);
                    actions[c.Index]=new RecipeStep(a.IngredientId,a.Name,grind?values[c.Index]:a.GrindFraction,
                        a.Instruction,a.ExpectedPosition,a.Action,a.ExpectedAngle,grind?a.TravelDistance:values[c.Index],
                        a.StirToEnd,a.MinimumGrind,a.IsTeleportation,a.Amount,a.TargetHeat,queueOnly:a.QueueOnly);
                }
                var moved=Replay(actions);
                if (_trace.Count==actions.Length)
                {
                    var found=Finish(_trace.ToArray(),moved.Position,moved.Angle);
                    // Swamps shorten only the submerged pieces. Use measured
                    // displacement to correct the next linear solve. A reset
                    // or restored join has a different endpoint from replay.
                    if (!found && _hasSwamp && !local && reset==null && iteration<13 &&
                        controls.Count>0 && corrections<5)
                    {
                        var error=moved.Position-aim;
                        var measured=moved.Position-here;
                        if (error.Length>.002f && error.Length<5 && (measured-shift).Length>.0007f)
                        {
                            if (corrections++==0) _stats.OffsetFits++;
                            shift+=(measured-shift)*(corrections<3 ? 1 : .65f);
                            continue;
                        }
                    }
                    if (found && chain!=null) _stats.QueueFinishes++;
                    if (found && corrections>0) _stats.OffsetFinishes++;
                    if (slides>0 && found) _stats.SlideWins++;
                    return found;
                }
                blocked=_trace.Count;
                if (iteration>=12 || slides>=4 || controls.Count<2 || blocked<=first || blocked>=end ||
                    !Avoid(moved,actions[blocked],slides,out clearance,out stepAway)) return false;
                if (!Forward(out here)) return false;
                if (reset!=null) residual=default;
                gradients ??= new float[controls.Count];
                slides++;
                _stats.SlideAttempts++;
            }
            // Damped least squares on the two endpoint coordinates. Each
            // column includes translation of the complete downstream chain.
            var pivot=anchor;
            float xx=.003f, xy=0, yy=.003f;
            for (int j=0;j<controls.Count;j++)
            {
                var c=controls[j];
                var x=values[c.Index];
                values[c.Index]=Math.Clamp(x+(x+.01f*c.Scale<c.Max ? .01f : -.01f)*c.Scale,c.Min,c.Max);
                var step=values[c.Index]-x;
                Point2 q=default;
                var ok=Math.Abs(step)>.000001f && Forward(out q);
                var d=ok ? (q-here)*(c.Scale/step) : default;
                if (blocked>=0)
                    gradients![j]=ok ? Point2.Dot(anchor-pivot,clearance)*(c.Scale/step) : 0;
                values[c.Index]=x;
                if (x>=c.Max && Point2.Dot(d,residual)>0 || x<=c.Min && Point2.Dot(d,residual)<0) d=default;
                jacobian[j]=d;
                xx+=d.X*d.X; xy+=d.X*d.Y; yy+=d.Y*d.Y;
            }
            var determinant=xx*yy-xy*xy;
            if (determinant<=1e-8f) return false;
            var w=new Point2(yy*residual.X-xy*residual.Y,xx*residual.Y-xy*residual.X)/determinant;
            for (int j=0;j<controls.Count;j++) motion[j]=Point2.Dot(jacobian[j],w);
            if (blocked>=0 && !Slide(jacobian,gradients!,motion,stepAway)) return false;
            for (int j=0;j<controls.Count;j++)
            {
                var c=controls[j];
                var step=Math.Clamp(motion[j],-1.2f,1.2f)*c.Scale;
                values[c.Index]=Math.Clamp(values[c.Index]+step,c.Min,c.Max);
            }
        }
        return false;
    }
}
