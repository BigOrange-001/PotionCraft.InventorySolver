using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal sealed partial class SkirtFront
{
    private void Fit(int index,int count,IEnumerable<Hit> hits,int tier,int[,] limit,string output,int preTurn,string? sample=null)
    {
        var goal=goals[index];
        var effect=goal.Target.EffectId;
        var req=new SearchRequest(source.World,source.Snapshot,goal.Target,goal.Radius,Polyline.Empty,true,false,
            effect,allowRotationSalts:true,allowVortex:true,maxTargetTier:tier,safeOnly:safe,exactSkirts:count);
        if(req.SkirtViolation!=null) throw new InvalidDataException(req.SkirtViolation);
        var tried=new HashSet<(Link?,int)>();
        var spots=new HashSet<(int,int)>();
        int probes=0;
        foreach(var hit in hits)
        {
            if(probes>=(safe ? 10 : tier==1 ? 18 : fine ? 64 : 32)) break;
            if(!tried.Add((hit.State.Last,(int)(hit.Cursor*2)))) continue;
            probes++;
            var controls=new List<Link>();
            for(var t=hit.State.Last;t!=null;t=t.Prev) controls.Add(t);
            controls.Reverse();
            controls.Add(new Link(null,hit.Cursor,Act.Throw,1));
            int due=hit.Due;
            int salt=controls.Where(t=>t.Action==Act.Turn).Sum(t=>Math.Abs(t.Id))+Math.Abs(due)+Math.Abs(preTurn);
            if(sample==null && salt>=limit[index,count]) continue;
            int length=controls.Count;
            var x=controls.Select(t=>t.Cursor).Concat(controls.Select(t=>t.Amount)).ToArray();
            x[^1]=hit.Pull;
            int anchor=controls.FindLastIndex(t=>t.Action==Act.Warp);
            var steps=new List<RecipeStep>();
            RecipePlan Plan(IReadOnlyList<RecipeStep> r,float health=1) => new RecipePlan(source.Snapshot.Sequence,
                req.Target.Id,r,"",tier,health,saltGrains:salt,usesVortex:r.Any(s=>s.Action is RecipeAction.Vortex or RecipeAction.VortexArc),
                goalTier:tier,rankBySalt:true);
            void Salt(int n)
            {
                if(n!=0) steps.Add(new RecipeStep(n>0 ? source.World.Salts.MoonId : source.World.Salts.SunId,
                    "",0,"",null,RecipeAction.Salt,amount:Math.Abs(n)));
            }
            void Stir(float d,bool full=false)
            {
                if(d>.0001f) steps.Add(new RecipeStep(Skirt,"",0,"",null,RecipeAction.Stir,travelDistance:d,stirToEnd:full));
            }
            RecipeReplayResult Project(float[] cursor)
            {
                steps.Clear();
                Salt(-preTurn);
                int group=0;
                while(group<controls.Count)
                {
                    int stop=group;
                    for(;stop<controls.Count;stop++)
                    {
                        if(controls[stop].Action!=Act.Throw) continue;
                        float grind=profile.GrindAtArc(cursor[stop]);
                        steps.Add(new RecipeStep(Skirt,"",grind,"",null,queueOnly:true));
                        if(controls[stop].Id!=0) break;
                    }
                    if(group==0 && preTurn!=0)
                        steps.Add(new RecipeStep("base:"+map,"",0,"",source.World.BasePosition,
                            RecipeAction.Pour,source.World.BaseAngle));
                    float run=0,last=0;
                    for(int i=group;i<=stop;i++)
                    {
                        float pos=cursor[i];
                        var c=controls[i];
                        run+=pos-last;
                        last=pos;
                        if(c.Action==Act.Throw)
                        {
                            if(i==stop) Stir(run,pos>=min);
                            last=0;
                            continue;
                        }
                        if(c.Action==Act.Trim)
                        {
                            int n=(int)Math.Ceiling(pos/2.5);
                            for(int k=0;k<n;k++)
                            {
                                Stir(pos/n);
                                steps.Add(new RecipeStep("base:"+map,"",0,"",source.World.BasePosition,RecipeAction.Pour));
                            }
                        }
                        else
                        {
                            Stir(run);
                            if(c.Action==Act.Turn) Salt(c.Id);
                            else if(c.Action==Act.Reset)
                                steps.Add(new RecipeStep("base:"+map,"",0,"",source.World.BasePosition,RecipeAction.Pour,source.World.BaseAngle));
                            else if(c.Action==Act.Pull)
                                steps.Add(new RecipeStep("base:"+map,"",0,"",new Point2(1,0),RecipeAction.Pour,travelDistance:cursor[length+i]));
                            else
                            {
                                var v=source.World.Map.Vortexes[c.Id];
                                if(c.Action==Act.Arc)
                                    steps.Add(new RecipeStep("vortex:"+v.Id,"",0,"",null,RecipeAction.VortexArc,travelDistance:cursor[length+i]));
                                else steps.Add(new RecipeStep("vortex:"+v.Id,"",0,"",v.ExitCenter,RecipeAction.Vortex,
                                    isTeleportation:true,targetHeat:.45f));
                            }
                        }
                        run=0;
                    }
                    group=stop+1;
                }
                if(hit.Pull>0)
                    steps.Add(new RecipeStep("base:"+map,"",0,"",goal.Target.Position,RecipeAction.Pour,travelDistance:cursor[^1]));
                Salt(due);
                steps.Add(new RecipeStep("effect:"+effect,"",0,"",goal.Target.Position,RecipeAction.Collect,amount:tier));
                return RecipeReplay.Run(req,Plan(steps),simulator:sim,correctFinalPour:false);
            }
            // Fit all continuous cut positions together. The damped least
            // squares update needs only a 2x2 inverse, regardless of path length.
            var initial=Project(x);
            if(!Usable(initial)) continue;
            // Save only a replayed prefix, never a simulated effect. Emit
            // it in a separate format that cannot be packed as a solution.
            if(sample!=null)
            {
                if(initial.MinimumHealth<reserve || initial.Position.DistanceTo(goal.Target.Position)>36) continue;
                steps.RemoveAt(steps.Count-1);
                var trace=new List<RecipeStep>();
                RecipeReplay.Run(req,Plan(steps),trace:trace,simulator:sim,correctFinalPour:false);
                if(trace.Count!=steps.Count ||
                    !spots.Add(((int)initial.Position.X,(int)initial.Position.Y))) continue;
                var saved=new {map,checkpoint=new {count,salt,robust=false,
                    steps=Stress.Commands(RecipeReplay.BindCommands(steps.ToArray(),trace))}};
                File.WriteAllBytes(Path.Combine(output,$"{map}-{effect}-{count}-{sample}-{spots.Count}.json"),
                    JsonSerializer.SerializeToUtf8Bytes(saved));
                if(spots.Count>=2) break;
                continue;
            }
            var aim=goal.Target.Position;
            if(tier<3)
            {
                var diff=initial.Position-aim;
                float a=TierRules.DeltaAngle(initial.Angle,goal.Target.Rotation);
                var rules=source.World.Tiers;
                // Select a point inside the requested band, including the
                // upper threshold when a stronger effect would waste a slot.
                float desired=tier==1 ? rules.Middle*.76f : (rules.Middle+1)*.5f;
                float lo=0,hi=goal.Radius;
                for(int b=0;b<16;b++)
                {
                    float mid=(lo+hi)*.5f;
                    if(rules.RawPower(mid,a)>desired) lo=mid; else hi=mid;
                }
                aim+=(diff.Length<.0001f ? new Point2(1,0) : diff/diff.Length)*lo;
            }
            var result=initial;
            var updated=new float[x.Length];
            var jac=new Point2[x.Length];
            for(int pass=0;pass<9;pass++)
            {
                var err=aim-result.Position;
                if(result.Success && err.Length<(tier==1 ? .3f : tier==2 ? .04f : .00015f)) break;
                float xx=.0001f,xy=0,yy=.0001f;
                for(int i=(fine ? x.Length : length)-1;i>=0;i--)
                {
                    int slot=i%length;
                    var t=controls[slot];
                    jac[i]=default;
                    if(slot<anchor && t.Action!=Act.Throw) continue;
                    if(i>=length)
                    {
                        // Arc length and zero-heading pulls change the exit
                        // without consuming any more of the paid path.
                        if(t.Action!=Act.Arc && (t.Action!=Act.Pull || salt>0) && (slot!=length-1 || hit.Pull<=0)) continue;
                    }
                    else if(i+1<length && t.Action!=Act.Throw && x[i]+.001f>=x[i+1]) continue;
                    float step=pass==0 ? .025f : .004f;
                    if(i<length && x[i]+step>path.Length) step=-step;
                    var old=x[i];
                    x[i]+=step;
                    var r=Project(x);
                    x[i]=old;
                    if(!Usable(r)) continue;
                    var d=(r.Position-result.Position)/step;
                    if(d.Length>5 || d.Length<.01f) continue;
                    jac[i]=d;
                    xx+=d.X*d.X;
                    xy+=d.X*d.Y;
                    yy+=d.Y*d.Y;
                }
                var y=new Point2(yy*err.X-xy*err.Y,xx*err.Y-xy*err.X)/(xx*yy-xy*xy);
                bool improved=false;
                for(float rate=1;rate>=.125f;rate*=.5f)
                {
                    for(int i=0;i<x.Length;i++)
                    {
                        if(i>=length)
                        {
                            updated[i]=x[i]==0 ? 0 : Math.Max(.01f,x[i]+Math.Clamp(Point2.Dot(y,jac[i]),-.75f,.75f)*rate);
                            continue;
                        }
                        float lo=i!=length-1 && controls[i].Action==Act.Throw ? min : 0;
                        if(i!=0 && controls[i-1].Action!=Act.Throw) lo=Math.Max(lo,updated[i-1]);
                        updated[i]=Math.Clamp(x[i]+Math.Clamp(Point2.Dot(y,jac[i]),-.7f,.7f)*rate,lo,path.Length);
                    }
                    var trial=Project(updated);
                    if(!Usable(trial) || trial.Position.DistanceTo(aim)>=err.Length) continue;
                    (x,updated)=(updated,x);
                    result=trial;
                    improved=true;
                    break;
                }
                if(!improved) break;
            }
            if(tier==3 && Usable(result))
            {
                int actual=FinishDose(index,result.Angle-due*unit,tier,result.Position.DistanceTo(goal.Target.Position));
                salt+=Math.Abs(actual)-Math.Abs(due);
                due=actual;
            }
            if(salt>=limit[index,count]) continue;
            var final=Project(x);
            if(!final.Success || !req.AcceptsSkirts(steps)) continue;
            var rebound=SolverRoutes.Replay(req,steps.ToArray());
            if(rebound==null) continue;
            var plan=Plan(rebound,final.MinimumHealth);
            var clearance=new SkirtClearance(req,plan);
            if(!RecipeReplay.Run(req,plan,simulator:sim,observe:clearance.Observe,correctFinalPour:false).Success) continue;
            if(pad>0 && !clearance.Meets(final.MinimumHealth)) continue;
            if(safe && !ReachabilitySearch.ToleratesDrift(req,plan,()=>false)) continue;
            var floor=req.SkirtFloor(tier);
            if(salt<floor.Grains || count<floor.Pieces) throw new InvalidDataException(effect);
            var file=Path.Combine(output,$"{map}-{effect}-{count}.json");
            var data=new {map,effect,count,salt,tier,lower=floor.Grains,angle=floor.Angle,geometry=floor.Geometry,
                optimal=salt==floor.Grains,plan=Stress.Evaluate(req,plan,tier,true)};
            File.WriteAllBytes(file,JsonSerializer.SerializeToUtf8Bytes(data));
            limit[index,count]=salt;
            Console.WriteLine($"{map} {effect} x{count} {salt}/{floor.Grains} in {probes}");
            break;
        }
    }
    private static bool Usable(RecipeReplayResult r) => r.Success || r.Failure=="Collect";
}
