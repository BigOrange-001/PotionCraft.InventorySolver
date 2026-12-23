using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // At a jump the position resets, but the paid cursor does not. If the
    // next capture occurs at t on path P, the first cut s must satisfy
    // |P(s) - (exit + P(t) - nextCenter)| <= nextRadius.
    // Translate the first disk by -P(s) to solve the preceding ingredient.
    private void MoveTransfer(RecipePlan plan,List<Prefix> anchors,Dictionary<string,Material> items,
        Random random,Func<bool> stop)
    {
        var steps=plan.Steps;
        var pool=_lane.Shared.Pool!;
        var cost=plan.MaterialCost!.Added;
        var salts=_world.Salts;
        var doses=_request.Snapshot.Inventory.Where(i=>_request.AllowRotationSalts && !_order.ForbidsSalts &&
            (i.Id==salts.SunId || i.Id==salts.MoonId) && i.Count>0 && i.PriceKnown && i.BasePrice>0).ToArray();
        for(int j=1;j+3<steps.Count;j++)
        {
            if(steps[j].Action!=RecipeAction.Vortex || steps[j].ExpectedPosition is not {} exit ||
                steps[j-1].Action!=RecipeAction.Ingredient || steps[j-1].QueueOnly ||
                steps[j-1].StirToEnd || steps[j-1].IsTeleportation ||
                steps[j+1].Action!=RecipeAction.Stir || steps[j+1].StirToEnd ||
                steps[j+2].Action is not (RecipeAction.VortexArc or RecipeAction.Vortex) ||
                j>1 && steps[j-2].ExpectedRemainingPathLength>.0001f ||
                !items.TryGetValue(steps[j-1].IngredientId,out var held))continue;
            var entry=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==steps[j].IngredientId);
            var next=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==steps[j+2].IngredientId);
            if(entry==null || next==null)continue;
            var landing=anchors.FirstOrDefault(p=>p.Steps.Length>j+2);
            if(landing==null)continue;
            var path=held.Path.AtGrind(steps[j-1].GrindFraction);
            var margin=.003f+(float)random.NextDouble()*.02f;
            float r1=entry.ColliderRadius+_world.Physics.Radius-margin;
            float r2=next.ColliderRadius+_world.Physics.Radius-margin;
            var before=_prices.Estimate(steps.Take(j-1).ToArray()).Added+pool.GoalGold(3)-cost;
            var first=steps[j-1].TravelDistance;
            var second=first+steps[j+1].TravelDistance;
            var candidates=new List<(Prefix p,Material m,float s,float t,float g,InventoryEntry? salt,int grains,float rank)>();
            foreach(var p in anchors)
            {
                if(p.Steps.Length>=j-1 || Math.Abs(p.Angle-_world.BaseAngle)>.001f)continue;
                foreach(var m in _materials)
                {
                    var saving=before-p.Cost-m.Price;
                    if(saving<.00001)break;
                    if(m.Path.Definition.IsTeleportation || !CanAdd(p.Used,m,p.Cost))continue;
                    var track=m.Path.Full;
                    var min=track.Length*m.Path.Definition.UngroundFraction;
                    for(int k=0;k<32;k++)
                    {
                        Check();
                        if(stop())return;
                        var t=k==0 ? second : k%4==1 ? (float)random.NextDouble()*path.Length :
                            second+((float)random.NextDouble()-.5f)*(k%4==2 ? 3 :
                                plan.SaltGrains>0 && k%4==3 ? .18f : .65f);
                        if(t<=.04f || t>=path.Length-.01f)continue;
                        var disk=exit+path.AtDistance(t)-next.ColliderCenter;
                        void Cut(float s)
                        {
                            if(s<.01f || s>t-.01f || path.AtDistance(s).DistanceTo(disk)>r2+.0001f)return;
                            var aim=entry.ColliderCenter-path.AtDistance(s)-p.Position;
                            float rank=Math.Abs(s-first)+Math.Abs(t-second);
                            if(track.Bounds.Expand(r1).Contains(aim))
                                InsideDisk(track,aim,r1,min,track.Length,arc=>
                                {
                                    var g=m.Path.GrindAtArc(arc);
                                    float clearance=r1-m.Path.EndAtGrind(g).DistanceTo(aim);
                                    if(clearance>=0 && candidates.Count<4096)
                                        candidates.Add((p,m,s,t,g,null,0,rank-.5f*clearance+.16f*(float)random.NextDouble()));
                                    return false;
                                });
                            // A salt rotates only the paid prefix. The next
                            // ingredient is thrown after the rotation.
                            if(track.End.DistanceTo(aim)<=r1)return;
                            foreach(var salt in doses)
                            {
                                float unit=salt.Id==salts.SunId ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees;
                                int max=(int)Math.Min(salt.Count,Math.Floor((saving-.00001)/salt.BasePrice));
                                if(candidates.Count<4096 && ContactDoses(track.End,aim,r1,unit,max,out int n,out _))
                                    candidates.Add((p,m,s,t,1,salt,n,rank+.65f*(float)salt.BasePrice*n+
                                        .035f*(float)random.NextDouble()));
                            }
                        }
                        Cut(first);
                        InsideDisk(path,disk,r2,.015f,t-.015f,s=>
                        {
                            Cut(s);
                            float offset=(float)random.NextDouble()*.35f+.004f;
                            Cut(s+offset);
                            Cut(s-offset);
                            return false;
                        });
                    }
                }
            }
            // Do not let a cluster of almost identical timings monopolize the replay budget.
            foreach(var c in candidates.GroupBy(x=>(x.p,x.m,x.salt,x.grains,(int)(x.s*40),(int)(x.t*40)))
                .Select(group=>group.OrderBy(x=>x.rank).First()).OrderBy(x=>x.rank).Take(48))
            {
                Check();
                if(stop() || pool.GoalGold(3)<cost-.00001)return;
                var prefix=new List<RecipeStep>(c.p.Steps);
                float heading=c.p.Angle;
                var end=c.p.Position+c.m.Path.EndAtGrind(c.g);
                if(c.salt is {} salt)
                {
                    float angle=c.grains*(salt.Id==salts.SunId ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees);
                    heading+=angle;
                    end=c.p.Position+c.m.Path.Full.End.Rotate(angle);
                    prefix.Add(new RecipeStep(c.m.Id,c.m.Path.Definition.Name,1,"投料，保留余路",c.p.Position,
                        expectedAngle:c.p.Angle,queueOnly:true));
                    prefix.Add(new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",c.p.Position,RecipeAction.Salt,heading,amount:c.grains));
                    prefix.Add(new RecipeStep(c.m.Id,c.m.Path.Definition.Name,0,"冷锅搅到底",end,RecipeAction.Stir,heading,c.m.Path.Full.Length));
                }
                else prefix.Add(c.m.Step(c.g));
                var actions=prefix.Concat(steps.Skip(j-1).Take(steps.Count-j)).ToArray();
                int pos=prefix.Count;
                int mark=pos+landing.Steps.Length-j+1;
                if(mark>=actions.Length)continue;
                var at=end+path.AtDistance(c.s);
                var after=exit+path.AtDistance(c.t)-path.AtDistance(c.s);
                var put=steps[j-1];
                actions[pos]=new RecipeStep(put.IngredientId,put.Name,put.GrindFraction,put.Instruction,
                    at,expectedAngle:heading,travelDistance:c.s,stirToEnd:false);
                actions[pos+2]=new RecipeStep(put.IngredientId,put.Name,0,steps[j+1].Instruction,
                    after,RecipeAction.Stir,heading,c.t-c.s,false);
                _stats.TransferFits++;
                // If an unchanged cut already works, never perturb it. A
                // small residual heading can still move later pours, so
                // keep the new entry fixed and allow a separate tail fit.
                bool TryRoute(RecipeStep[] route,int boundary)
                {
                    var r=Replay(route);
                    if(_trace.Count==route.Length && Finish(_trace.ToArray(),r.Position,r.Angle))return true;
                    if(RestoreJoin(route,items,boundary,landing.Position,random,false))return true;
                    if(c.salt==null)return false;
                    if(AlignReturn(route,boundary))return true;
                    var trial=Replay(route);
                    if(_trace.Count!=route.Length || trial.Position.DistanceTo(_target)>.8f)return false;
                    int last=Array.FindLastIndex(route,s=>s.Action==RecipeAction.Ingredient);
                    return Fit(route,items,route.Length,random,false,frozen:Math.Max(boundary,last));
                }
                bool solved=TryRoute((RecipeStep[])actions.Clone(),mark);
                if(!solved && c.salt!=null)
                {
                    // Unwind at an empty queue. Later draws now have the
                    // original rotation; charge the actual opposing dose.
                    foreach(var counter in doses)
                    {
                        if(counter==c.salt)continue;
                        var unit=counter.Id==salts.SunId ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees;
                        if(Math.Abs(unit)<1e-5f)continue;
                        int back=(int)Math.Round((c.p.Angle-heading)/unit);
                        if(back<1 || back>counter.Count || Math.Abs(heading+back*unit-c.p.Angle)>.001f ||
                            c.p.Cost+c.m.Price+c.salt.BasePrice*c.grains+counter.BasePrice*back>=before-.00001)continue;
                        var reset=new RecipeStep(counter.Id,counter.Name,0,"回正药瓶",end,RecipeAction.Salt,c.p.Angle,amount:back);
                        var adjusted=prefix.Append(reset).Concat(actions.Skip(pos)).ToArray();
                        if(TryRoute(adjusted,mark+1)){solved=true;break;}
                    }
                }
                if(!solved || _hit==null)continue;
                bool won=PublishWaveHit(_hit);
                _hit=null;
                if(won){_stats.TransferWins++;return;}
            }
        }
    }

    // A rotation on an early throw changes the orientation still present on
    // later draws. Keep the successful prefix, and project the last unfixed
    // stroke onto the return ray using the actual replayed tangent.
    private bool AlignReturn(RecipeStep[] actions,int boundary)
    {
        int count=actions.Length;
        while(count>boundary && actions[count-1].Action==RecipeAction.Pour)count--;
        if(count<=boundary)return false;
        var tail=actions.Take(count).ToArray();
        var r=Replay(tail);
        if(_trace.Count!=count || RayGap(r.Position)>.55f)return false;
        if(Finish(_trace.ToArray(),r.Position,r.Angle))return true;
        int tried=0;
        for(int i=count-1;i>=boundary && tried<3;i--)
        {
            var old=tail[i];
            if(old.Action==RecipeAction.Vortex || old.Action==RecipeAction.Ingredient)break;
            if(old.Action!=RecipeAction.Pour && (old.Action!=RecipeAction.Stir || old.StirToEnd || old.AdaptiveStir))continue;
            tried++;
            var previous=old.TravelDistance;
            var error=Point2.Cross(_axis,r.Position-_target);
            var step=previous>.034f ? -.025f : .025f;
            for(int it=0;it<4;it++)
            {
                var t=previous+step;
                if(t<=.002f || Math.Abs(t-old.TravelDistance)>.9f)break;
                tail[i]=new RecipeStep(old.IngredientId,old.Name,old.GrindFraction,old.Instruction,
                    old.ExpectedPosition,old.Action,old.ExpectedAngle,t,old.StirToEnd);
                var next=Replay(tail);
                if(_trace.Count!=count)break;
                float d=Point2.Cross(_axis,next.Position-_target);
                if(Math.Abs(d)<.02f && Finish(_trace.ToArray(),next.Position,next.Angle))return true;
                if(Math.Abs(d-error)<.00001f)break;
                step=-d*step/(d-error);
                previous=t;error=d;
            }
            tail[i]=old;
        }
        return false;
    }
}
