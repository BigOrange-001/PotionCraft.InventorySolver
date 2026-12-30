using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal sealed partial class SkirtCircuits
{
    private sealed record State(Point2 P,float Hp,Polyline Path,int Added,State? Previous,RecipeStep? Action,float Heading,int Salt=0);
    private IngredientPathProfile? profile;
    private RecoveryPotential? home;
    private bool flexible;

    private void ImproveReturns()
    {
        if(world.Physics.InstantRegeneration) home=new RecoveryPotential(world,world.BasePosition,.065f,()=>false);
        foreach(var (key,options) in legs)
        {
            int best=options.Where(x=>x.Closed!=null && (!steady || x.Stable))
                .Select(x=>x.Closed!.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)).DefaultIfEmpty(5000).Min();
            var picks=options.Where(l=>l.Closed==null && l.Salt<best && (!steady || l.Stable))
                .OrderBy(l=>l.Salt).ThenByDescending(l=>l.Stable).ThenBy(l=>l.Score)
                .DistinctBy(l=>(l.Count,l.Salt,l.Stable)).Take(20).ToArray();
            foreach(var l in picks)
            {
                if(l.Salt>=best) break;
                var req=Request([goals[key]],l.Count);
                float hp=0;
                Polyline tail=Polyline.Empty;
                var replay=RecipeReplay.Run(req,Plan(req,l.Steps,l.Salt),simulator:sim,correctFinalPour:false,
                    onCollect:(life,left)=>{hp=life;if(left.Length==1) tail=left[0].Path;});
                if(!replay.Success) continue;
                var reset=Detour(l.Steps,replay.Position,hp,tail,Math.Min(4100,best-l.Salt));
                if(reset==null) continue;
                if(steady && !QuickClosed(key,reset)) continue;
                options.Add(l with {Closed=reset});
                int price=reset.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
                if(l.Stable) best=Math.Min(best,price);
            }
        }
    }

    private void ReduceLoops(string options)
    {
        var fields=options.Split(',').Select(int.Parse).ToArray();
        if(world.Physics.InstantRegeneration) home??=new RecoveryPotential(world,world.BasePosition,.065f,()=>false);
        foreach(var (key,list) in legs)
        {
            var usable=list.Where(l=>!steady || l.Stable).ToList();
            int best=usable.Where(l=>l.Closed!=null).Select(l=>Price(l.Closed!)).DefaultIfEmpty(5200).Min();
            var choices=usable.Where(l=>l.Salt<best).OrderBy(l=>l.Salt).ThenBy(l=>l.Score)
                .DistinctBy(l=>(l.Salt,l.Count,(int)(l.Steps[^1].ExpectedRemainingPathLength??0))).Take(fields[1]).ToArray();
            for(int i=0;i<choices.Length;i++)
            {
                var l=choices[i];
                if(l.Salt>=best) break;
                var req=Request([goals[key]],l.Count);
                float hp=0;
                Polyline tail=Polyline.Empty;
                var replay=RecipeReplay.Run(req,Plan(req,l.Steps,l.Salt),simulator:sim,correctFinalPour:false,
                    onCollect:(life,left)=>{hp=life;if(left.Length==1) tail=left[0].Path;});
                if(!replay.Success) continue;
                int phase=(i+fields.ElementAtOrDefault(2))%5;
                int limit=Math.Min(best-l.Salt-1,phase switch {0=>0,1=>185,2=>530,3=>1240,_=>3350});
                var reset=Detour(l.Steps,replay.Position,hp,tail,limit,null,fields[0],
                    phase switch {0=>.03f,1=>.023f,2=>.011f,3=>.005f,_=>.002f});
                if(reset==null || steady && !QuickClosed(key,reset)) continue;
                list.Add(l with {Closed=reset});
                int cost=Price(reset);
                Console.WriteLine($"{key} return {best}->{cost} ({l.Salt}+{cost-l.Salt}) x{Quota(reset)}");
                best=cost;
            }
        }
    }

    // When a radial return would hit bones, try turning the corner by
    // stirring a little more, pulling, or entering a gate. Keep the entire
    // unused path. A portal can translate the bottle without consuming it.
    private RecipeStep[]? Detour(RecipeStep[] prefix,Point2 pos,float hp,Polyline tail,int cap=0,
        EffectGoal? destination=null,int trials=0,float bias=0,float? reserve=null)
    {
        const string skirt=SearchPolicy.PhantomSkirtId;
        float minimum=reserve ?? (steady ? .16f : cap>0 ? .039f : .073f);
        profile??=IngredientPathProfile.For(world.Ingredients.Single(d=>d.Id==skirt),1);
        var origin=world.BasePosition;
        var target=destination?.Target.Position??origin;
        float speed=world.PourDegreesPerUnit;
        var states=new PriorityQueue<State,float>();
        var seen=new Dictionary<(int,int,int,int,int,int),float>();
        void Push(State s)
        {
            if(s.Hp<minimum || s.Salt>cap) return;
            var tip=s.Path.Length>0 && trials>0 ? s.Path.AtDistance(Math.Min(s.Path.Length,1)) : default;
            var k=((int)MathF.Round(s.P.X*2.5f),(int)MathF.Round(s.P.Y*2.5f),
                (int)MathF.Round(s.Path.Length*1.3f),s.Added,(int)Math.Round(TierRules.DeltaAngle(s.Heading,0)/28),
                (int)MathF.Round(MathF.Atan2(tip.Y,tip.X)*3));
            float merit=s.Hp-.0008f*s.Salt;
            if(seen.TryGetValue(k,out float old) && merit<=old+.08f) return;
            seen[k]=merit;
            float distance=home?.Distance(s.P,s.Hp) ?? s.P.DistanceTo(target);
            if(!float.IsFinite(distance)) distance=s.P.DistanceTo(target)+3;
            states.Enqueue(s,distance+s.Added*.55f-1.2f*s.Hp+s.Salt*(bias>0 ? bias : cap>1000 ? .0013f : .005f));
        }
        RecipeStep Pour(Point2 p,float d=0) => new RecipeStep("base:"+map,"",0,"",p,RecipeAction.Pour,world.BaseAngle,d);
        RecipeStep Stir(float d,bool all) => new RecipeStep(skirt,"",0,"",null,RecipeAction.Stir,
            travelDistance:d,stirToEnd:all);
        RecipeStep[] Finish(State s)
        {
            var commands=new List<RecipeStep>();
            for(State? j=s;j?.Action!=null;j=j.Previous) commands.Add(j.Action);
            commands.Reverse();
            commands.InsertRange(0,prefix);
            if(destination!=null)
            {
                commands.Add(new RecipeStep("effect:"+destination.Target.EffectId,"",0,"",s.P,
                    RecipeAction.Collect,s.Heading,amount:destination.Tier));
                return commands.ToArray();
            }
            commands.Add(Pour(origin));
            // Fully consume any remaining paid arc before starting a leg
            // that assumes a fresh pot. Each short stroke ends at the base.
            int pieces=(int)Math.Ceiling(s.Path.Length/2.1f);
            for(int z=0;z<pieces;z++)
            {
                commands.Add(Stir(s.Path.Length/pieces,z+1==pieces));
                commands.Add(Pour(origin));
            }
            return commands.ToArray();
        }
        Push(new State(pos,hp,tail,0,null,null,prefix.Length==0 ? world.BaseAngle : prefix[^1].ExpectedAngle));
        int budget=trials>0 ? trials : cap>0 ? 2600 : 280;
        float minimumArc=profile.AtGrind(0).Length;
        for(int iter=0;iter<budget && states.TryDequeue(out var s,out _);iter++)
        {
            float heading=s.Heading;
            if(destination==null)
            {
                float extra=speed>0 ? Math.Max(0,Math.Abs(TierRules.DeltaAngle(heading,world.BaseAngle))/speed-s.P.DistanceTo(origin)) : 0;
                var back=sim.Pour(s.P,origin,origin,heading,world.BaseAngle,speed,s.Hp,out _,extra);
                if(back.Success && back.Minimum>=minimum) return Finish(s);
            }
            else if(s.Action?.Action!=RecipeAction.Ingredient && s.P.DistanceTo(target)<destination.Radius-.11f &&
                world.Tiers.RawPower(s.P.DistanceTo(target),TierRules.DeltaAngle(heading,destination.Target.Rotation))
                    <world.Tiers.Middle-.012f && sim.TouchingVortex(s.P,heading)==null) return Finish(s);
            var gate=sim.TouchingVortex(s.P,heading,.08f);
            if(gate!=null)
            {
                var warp=sim.SimulateVortex(gate,s.P,heading,s.Hp,.45f,out _);
                if(warp.Success && warp.Minimum>=minimum)
                    Push(new State(gate.ExitCenter,warp.Health,s.Path,s.Added,s,
                        new RecipeStep("vortex:"+gate.Id,"",0,"",gate.ExitCenter,RecipeAction.Vortex,isTeleportation:true,targetHeat:.45f),heading,s.Salt));
            }
            if(s.Action?.Action!=RecipeAction.Pour)
            {
                float r=s.P.DistanceTo(origin);
                for(float d=.45f;d<r;d+=.72f)
                {
                    var p=s.P+(origin-s.P)*(d/r);
                    var m=sim.Pour(s.P,p,origin,heading,world.BaseAngle,speed,s.Hp,out var angle);
                    if(!m.Success || m.Minimum<minimum) break;
                    var turn=BrewingSimulator.PourRotation(s.P,p,origin,heading,world.BaseAngle,speed,0);
                    var pending=turn==0 || s.Path.Length==0 ? s.Path : s.Path.Rotate(turn);
                    Push(new State(p,m.Health,pending,s.Added,s,Pour(p,d),angle,s.Salt));
                }
            }
            if(s.Path.Length<.0001f)
            {
                if(s.Added<(trials>0 ? 7 : cap>0 ? 4 : 2))
                {
                    Push(new State(s.P,s.Hp,profile.Full,s.Added+1,s,
                        new RecipeStep(skirt,"",1,"",null,queueOnly:true),heading,s.Salt));
                    if(trials>0)
                    {
                        foreach(float grind in new[]{0f,.36f,.76f})
                            Push(new State(s.P,s.Hp,profile.AtGrind(grind),s.Added+1,s,
                                new RecipeStep(skirt,"",grind,"",null,queueOnly:true),heading,s.Salt));
                    }
                }
                continue;
            }
            // A turn of the curve itself can cost more to undo than starting
            // the next skirt. End a newly bought ingredient at the actual
            // cursor, leaving the input prefix and its paid tail untouched.
            if(flexible && trials>0 && s.Added>0 && s.Action?.Action==RecipeAction.Stir &&
                s.Path.Length>.1f && s.Path.Length<profile.Full.Length-minimumArc)
            {
                var changed=s;
                var pending=new Stack<State>();
                while(changed.Action!=null && changed.Action.Action!=RecipeAction.Ingredient)
                {
                    pending.Push(changed);
                    changed=changed.Previous!;
                }
                if(changed.Action?.Action==RecipeAction.Ingredient)
                {
                    float used=changed.Path.Length-s.Path.Length;
                    if(used>=minimumArc+.002f && used<=profile.Full.Length)
                    {
                        var fit=profile.GrindAtArc(used);
                        var branch=changed with {Action=new RecipeStep(skirt,"",fit,"",null,queueOnly:true)};
                        while(pending.TryPop(out var item))
                            branch=item with {Previous=branch,Action=pending.Count==0
                                ? Stir(item.Action!.TravelDistance,true) : item.Action};
                        Push(branch with {Path=Polyline.Empty});
                    }
                }
            }
            if(s.Salt<cap && s.Action?.Action!=RecipeAction.Salt)
            {
                if(home!=null)
                {
                    // A useful turn by itself may rank worse than hundreds
                    // of radial pulls. Also queue the complete maneuver to
                    // each of several points on the reverse potential.
                    foreach(float look in flexible && trials>0 ? new[]{1.3f,3.3f,5.6f,8.5f,11f,15f} :
                        new[]{1.15f,2.6f,4.4f,7.2f})
                    {
                        var waypoint=home.Aim(s.P,s.Hp,look);
                        if(WalkToward(s,waypoint,cap,minimum) is {} reached) Push(reached);
                    }
                }
                var aim=(home?.Aim(s.P,s.Hp,3) ?? target)-s.P;
                var chord=s.Path.AtDistance(Math.Min(3,s.Path.Length));
                float degrees=MathF.Atan2(Point2.Cross(chord,aim),Point2.Dot(chord,aim))*180/MathF.PI;
                float unit=world.Salts.MoonDeltaDegrees;
                if(unit>0)
                {
                    int dose=(int)MathF.Round(degrees/unit);
                    foreach(int turn in trials>0 ? new[]{dose,dose/2,28,-28,83,-83,156,-156} :
                        new[]{dose,dose/2,66,-66,145,-145,236,-236})
                    {
                        if(turn==0 || s.Salt+Math.Abs(turn)>cap) continue;
                        float rot=turn*unit;
                        var rotated=sim.RotateInPlace(s.P,heading,rot,s.Hp);
                        if(!rotated.Success || rotated.Minimum<minimum) continue;
                        Push(new State(s.P,rotated.Health,s.Path.Rotate(rot),s.Added,s,
                            new RecipeStep(turn>0 ? world.Salts.MoonId : world.Salts.SunId,"",0,"",null,
                                RecipeAction.Salt,amount:Math.Abs(turn)),heading+rot,s.Salt+Math.Abs(turn)));
                    }
                }
            }
            for(float stride=.39f;;stride+=.72f)
            {
                float d=Math.Min(s.Path.Length,stride);
                bool done=d>=s.Path.Length-.0001f;
                var view=new Polyline.StrokeView(s.Path,d);
                var m=RecipeReplay.Stir(world.Physics,sim,s.P,view,heading,s.Hp,null);
                if(!m.Success || m.Minimum<minimum) break;
                Push(new State(m.EndPosition,m.Health,done ? Polyline.Empty : s.Path.TailRelative(d),
                    s.Added,s,Stir(d,done),heading,s.Salt));
                if(done || d>=(flexible && trials>0 ? 10f : 5.3f)) break;
            }
        }
        return null;
    }

    private State? WalkToward(State s,Point2 pt,int cap,float minimum)
    {
        var vector=pt-s.P;
        float length=vector.Length;
        if(length<.07f || s.Path.Length<.01f) return null;
        float d=Math.Min(length,s.Path.Length);
        for(int i=0;i<4 && d<s.Path.Length;i++)
        {
            float deficit=length-s.Path.AtDistance(d).Length;
            if(deficit<.001f || d>length+.9f) break;
            d=Math.Min(s.Path.Length,d+deficit);
        }
        var chord=s.Path.AtDistance(d);
        float degrees=MathF.Atan2(Point2.Cross(chord,vector),Point2.Dot(chord,vector))*180/MathF.PI;
        float unit=world.Salts.MoonDeltaDegrees;
        if(unit<.001f || Math.Abs(world.Salts.SunDeltaDegrees+unit)>.00001f) return null;
        int n=(int)MathF.Round(degrees/unit);
        if(s.Salt+Math.Abs(n)>cap) return null;
        if(n!=0)
        {
            float delta=n*unit;
            var turn=sim.RotateInPlace(s.P,s.Heading,delta,s.Hp);
            if(!turn.Success || turn.Minimum<minimum) return null;
            s=new State(s.P,turn.Health,s.Path.Rotate(delta),s.Added,s,
                new RecipeStep(n>0 ? world.Salts.MoonId : world.Salts.SunId,"",0,"",null,
                    RecipeAction.Salt,amount:Math.Abs(n)),s.Heading+delta,s.Salt+Math.Abs(n));
        }
        bool last=d>=s.Path.Length-.0001f;
        var view=last ? new Polyline.StrokeView(s.Path) : new Polyline.StrokeView(s.Path,d);
        var result=RecipeReplay.Stir(world.Physics,sim,s.P,view,s.Heading,s.Hp,null);
        if(!result.Success || result.Minimum<minimum) return null;
        return new State(result.EndPosition,result.Health,last ? Polyline.Empty : s.Path.TailRelative(d),
            s.Added,s,new RecipeStep(SearchPolicy.PhantomSkirtId,"",0,"",null,RecipeAction.Stir,
                travelDistance:d,stirToEnd:last),s.Heading,s.Salt);
    }
}
