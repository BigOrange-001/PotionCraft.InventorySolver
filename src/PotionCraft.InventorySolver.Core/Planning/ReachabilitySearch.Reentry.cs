using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Solve the entry family of a *known exit* rather than trying to hit
    // its old entrance. Inverse rotation increases the radius by k*theta.
    // The last material retains exactly the same suffix across this edit.
    internal static Point2 InverseSpiral(Point2 end,float k,float theta)
        => end.Rotate(theta*180f/MathF.PI)*(1+k*theta/end.Length);

    internal static PourRayTrack? ReverseBend(Point2 end,float k,float radius,Point2 axis)
    {
        if (k<=0 || end.Length<.1f || radius<end.Length+.005f) return null;
        var limit=(radius-end.Length)/k;
        var n=(int)Math.Clamp(MathF.Ceiling(limit/.034f),1,1600);
        var vertices=new List<PourRayTrack.Vertex>(n+1);
        for (int i=0;i<=n;i++)
        {
            var theta=limit*i/n;
            vertices.Add(new PourRayTrack.Vertex(InverseSpiral(end,k,theta)*(-1),axis,theta));
        }
        return PourRayTrack.FromArc(vertices);
    }

    // For a settled point F following the turn, preserve F while changing
    // both the ingredient and its entry cursor. Every cursor s inside the
    // translated disk is a possible exit Q = F - D(end) + D(s).
    internal static bool SlideAcross(Geometry.Polyline path,Point2 settled,Point2 center,float radius,
        Func<float,Point2,bool> accept)
    {
        var origin=settled-path.End;
        return InsideDisk(path,center-origin,radius,.012f,path.Length-.012f,
            s=>accept(s,origin+path.AtDistance(s)));
    }

    private void Reenter()
    {
        var bank=_lane.Shared.Samples;
        var pool=_lane.Shared.Pool!;
        var cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        if (bank==null || cap<2 || _world.Map.Vortexes.Count==0) return;
        int lane=_lane.Index/3;
        int round=_lane.Round;
        var choices=Enumerable.Range(2,cap-1).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==3 && p.MaterialCost?.Complete==true && p.UsesVortex)
            .OrderBy(p=>p.MaterialCost!.Added).ToArray();
        if (choices.Length==0) return;
        var plan=choices[lane%3==0 ? (round+lane/3)%choices.Length : 0];
        var marks=plan.Steps;
        var hits=Enumerable.Range(1,marks.Count-1)
            .Where(i=>marks[i].Action is RecipeAction.VortexArc or RecipeAction.Vortex).Reverse().ToArray();
        if (hits.Length==0) return;
        var brew=_request.Snapshot.Brew!;
        var initial=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var root=new Prefix(brew.Position,Array.Empty<RecipeStep>(),initial,0,brew.Health,brew.Angle);
        var radius=_world.Physics.Radius;
        var origin=_world.BasePosition;
        var spiral=_world.Physics.Vortex;
        var clock=Stopwatch.StartNew();
        var seconds=Math.Min(.25,_options.BudgetSeconds*.05);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=seconds; }
        int pick=(lane+round)%hits.Length;
        var rng=new Random(lane*7349+round*13807);
        for (int c=0;c<hits.Length*3 && !Stop();c++)
        {
            int j=hits[(pick+c)%hits.Length];
            var step=marks[j];
            var via=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==step.IngredientId);
            if (via==null || step.ExpectedPosition is not {} finish) continue;
            bool flight=step.Action==RecipeAction.Vortex;
            if (!flight && spiral.SpiralThetaPower!=1) continue;

            // Remove the old approach. If some path must survive the
            // transition, rethrow that material and stir to the same cursor.
            Material? held=null;
            float cut=0,grind=0;
            var lead=default(Point2);
            if (step.ExpectedRemainingPathLength is not {} rest) continue;
            if (rest>.0001f)
            {
                int i=j-1;
                while (i>=0 && marks[i].Action is RecipeAction.Pour or RecipeAction.Stir
                    or RecipeAction.Vortex or RecipeAction.VortexArc) i--;
                if (i<0 || marks[i].Action!=RecipeAction.Ingredient || marks[i].IsTeleportation ||
                    i>0 && marks[i-1].ExpectedRemainingPathLength>.0001f) continue;
                var item=marks[i];
                held=_materials.FirstOrDefault(m=>m.Id==item.IngredientId);
                if (held==null) continue;
                grind=item.GrindFraction;
                var path=held.Path.AtGrind(grind);
                cut=path.Length-rest;
                if (cut<.005f || cut>=path.Length) continue;
                lead=path.AtDistance(cut);
            }
            var suffix=marks.Skip(j+1).Take(marks.Count-j-2).ToArray();
            float reach=radius+via.ColliderRadius-.024f;
            var changed=false;
            if (!flight && held!=null && suffix.Length>0 && suffix[0].Action==RecipeAction.Stir &&
                suffix[0].ExpectedRemainingPathLength<.0001f && suffix[0].ExpectedPosition is {} settled &&
                (c>=hits.Length || (lane+round)%3!=0))
            {
                int skip=rng.Next(_materials.Length);
                bool swap=(lane+c+round)%2==0;
                for (int k=0;k<_materials.Length;k++)
                {
                    if (Stop()) return;
                    var trial=k==0 && !swap ? held : _materials[(skip+k)%_materials.Length];
                    if (trial.Path.Definition.IsTeleportation ||
                        trial.Price>held.Price+_materials[0].Price*.8) continue;
                    var fraction=trial==held && k==0 && !swap ? grind :
                        rng.Next(3)==0 ? (float)rng.NextDouble() : 1;
                    var path=trial.Path.AtGrind(fraction);
                    int encountered=0;
                    var newCut=0f;
                    var newExit=default(Point2);
                    SlideAcross(path,settled,via.EntryCenter,reach-.012f,(s,q)=>
                    {
                        if (q.DistanceTo(via.EntryCenter)<.18f ||
                            trial==held && Math.Abs(s-cut)<.016f && Math.Abs(grind-fraction)<.001f) return false;
                        if (rng.Next(++encountered)==0) { newCut=s; newExit=q; }
                        return false;
                    });
                    if (encountered==0) continue;
                    held=trial;
                    grind=fraction;
                    cut=newCut;
                    finish=newExit;
                    lead=path.AtDistance(cut);
                    suffix[0]=new RecipeStep(held.Id,held.Path.Definition.Name,0,"搅完漩涡后的剩余路径",
                        settled,RecipeAction.Stir,step.ExpectedAngle,path.Length-cut);
                    changed=true;
                    break;
                }
            }
            if (!changed && c>=hits.Length) continue;
            double fixedCost=(held?.Price ?? 0)+_prices.Estimate(suffix).Added;
            int fixedCount=(held==null ? 0 : 1)+suffix.Count(s=>s.Action==RecipeAction.Ingredient);
            double allowance=plan.MaterialCost!.Added-fixedCost;
            if (allowance<=.00001) continue;
            var center=(flight ? via.ColliderCenter-_world.Physics.Offset.Rotate(step.ExpectedAngle) : via.EntryCenter)-lead;
            var back=flight ? null : ReverseBend(finish-via.EntryCenter,spiral.SpiralStep/(2*MathF.PI),reach,_axis);
            if (!flight && back==null) continue;
            var list=new List<(Prefix node,float rank)>{(root,0)};
            int pad=Approaches.Bin(reach+12)+1;
            int bx=Approaches.Bin(center.X),by=Approaches.Bin(center.Y);
            for (int x=bx-pad;x<=bx+pad;x++)
            {
                if (Stop()) return;
                for (int y=by-pad;y<=by+pad;y++)
                {
                    var start=bank.At(x,y);
                    if (start==null || start.Cost>=allowance || start.Depth+fixedCount>cap) continue;
                    var gap=Math.Max(0,start.Position.DistanceTo(center)-reach);
                    float effort=lane%2==0 ? gap : gap>0 ? 6+gap*.05f : 0;
                    list.Add((start,(float)start.Cost+effort));
                }
            }
            list.Sort((x,y)=>x.rank.CompareTo(y.rank));
            foreach (var (node,_) in list)
            {
                if (Stop()) return;
                var depth=node.Depth+fixedCount;
                double paid=node.Cost+fixedCost;
                if (!WorthTrying(depth,paid,pool)) continue;
                var delta=TierRules.DeltaAngle(node.Angle,step.ExpectedAngle);
                if (Math.Abs(delta)>.005f) continue;
                var diff=center-node.Position;
                var local=new Point2(Point2.Dot(_axis,diff),Point2.Cross(_axis,diff));
                bool Join(Point2 at,float theta,RecipeStep? extra)
                {
                    if (Stop()) return true;
                    var p=at+lead;
                    var bend=step;
                    if (!flight)
                    {
                        if (!PredictArc(p,via,theta,out var expected,out var length) ||
                            expected.DistanceTo(finish)>.004f) return false;
                        bend=new RecipeStep(step.IngredientId,step.Name,0,step.Instruction,finish,
                            RecipeAction.VortexArc,node.Angle,length);
                    }
                    var actions=new List<RecipeStep>(node.Steps);
                    if (extra!=null) actions.Add(extra);
                    if (held!=null)
                        actions.Add(new RecipeStep(held.Id,held.Path.Definition.Name,grind,
                            "搅至漩涡入口",p,expectedAngle:node.Angle,travelDistance:cut,stirToEnd:false));
                    actions.Add(bend);
                    actions.AddRange(suffix);
                    _stats.ReentryTrials++;
                    if (changed) _stats.SlideAcrossTrials++;
                    var moved=Replay(actions);
                    if (_trace.Count!=actions.Count || !Finish(_trace.ToArray(),moved.Position,moved.Angle)) return false;
                    var win=_hit!=null && pool.Publish(_request,_hit);
                    _hit=null;
                    if (win)
                    {
                        _stats.ReentryWins++;
                        if (!flight) _stats.InverseWins++;
                        if (changed) _stats.SlideAcrossWins++;
                    }
                    return win;
                }

                if (flight && diff.Length<reach && Join(node.Position,0,null)) return;
                if (Math.Abs(TierRules.DeltaAngle(node.Angle,_world.BaseAngle))<.00001f)
                {
                    var water=origin-node.Position;
                    float length=water.Length;
                    bool Draw(float distance,float theta)
                    {
                        if (distance<.003f || length<distance) return false;
                        var end=node.Position+water*(distance/length);
                        return Join(end,theta,new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                            "倒至标记处",end,RecipeAction.Pour,node.Angle,distance));
                    }
                    if (length>.01f)
                    {
                        if (flight)
                        {
                            var d=Math.Clamp(Point2.Dot(diff,water)/length,0,length);
                            if ((diff-water*(d/length)).Length<reach && Draw(d,0)) return;
                        }
                        else
                        {
                            var draw=PourRayTrack.FromArc(new PourRayTrack.Vertex[]{
                                new(default,_axis,0),new(water,_axis,length)});
                            if (draw.VisitPoint(back!,local,new Point2(1,0),Draw)) return;
                        }
                    }
                }

                if (depth>=cap) continue;
                foreach (var m in _materials)
                {
                    if (Stop()) return;
                    if (node.Cost+m.Price>=allowance-.00001 || !WorthTrying(depth+1,paid+m.Price,pool)) break;
                    var path=m.Path.Full;
                    if (!path.Bounds.Expand(reach).Contains(diff) || !CanAdd(node.Used,m,node.Cost)) continue;
                    bool Match(float arc,float theta)
                    {
                        var g=m.Path.GrindAtArc(arc);
                        return Join(node.Position+m.Path.EndAtGrind(g),theta,m.Step(g));
                    }
                    if (flight ? InsideDisk(path,diff,reach,path.Length*m.Path.Definition.UngroundFraction,
                            path.Length,s=>Match(s,0))
                        : m.Track.VisitPoint(back!,local,new Point2(1,0),Match)) return;
                }
            }
        }
    }
}