using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using P=System.Numerics.Complex;

sealed record ClockResult(int step,int hz,bool brake,int count,int passed,int safe,float low,float high,
    float? maxError,string reason);
sealed record ReplayResult(int hz,float phase,int step,string reason,float min,double error,float[] at);
static class FrameChecks
{
    static Point2 XY(P at)=>new((float)at.Real,(float)at.Imaginary);
    public static ClockResult[] Sample(BrewingSimulator sim,int step,State before,Motion action,int count)
    {
        var from=XY(before.At);var end=XY(action.End.At);
        var path=new Polyline(action.Trail.Select(p=>XY(p-before.At)));
        var rows=new System.Collections.Concurrent.ConcurrentBag<ClockResult>();
        foreach(bool brake in new[]{true,false})
        Parallel.For(24,361,new ParallelOptions{MaxDegreeOfParallelism=16},hz=>
        {
            int pass=0,safe=0;
            float low=1,high=-100,maxError=0;
            string reason="";
            for(int i=0;i<count;i++)
            {
                var solver=sim.WithSpoonFrames(hz,(float)i/count,brake);
                var result=solver.StirPhysical(from,path,(float)before.Angle,(float)before.Hp);
                low=Math.Min(low,result.Minimum);high=Math.Max(high,result.Minimum);
                if(!result.Success || result.Minimum<=0){reason=result.Reason; continue;}
                maxError=Math.Max(maxError,result.EndPosition.DistanceTo(end));
                pass++;
                if(result.Minimum>.008f)safe++;
            }
            rows.Add(new(step,hz,brake,count,pass,safe,low,high,pass==0?null:maxError,reason));
        });
        return rows.OrderByDescending(row=>row.brake).ThenBy(row=>row.hz).ToArray();
    }

    // Replay the commands from the origin in the local model. Do not transplant
    // any of the player's bottle positions or the reference HP into this pass.
    public static ReplayResult FromOrigin(WorldSnapshot world,BrewingSimulator sim,Step[] actions,List<(Step act,Motion move,double total)> log,int hz,float phase)
    {
        var stock=world.Ingredients.ToDictionary(i=>i.Id,i=>new IngredientPathProfile(i,100000));
        var solver=sim.WithSpoonFrames(hz,phase);
        var p=world.BasePosition;
        float angle=world.BaseAngle,hp=1,min=1;
        Polyline tail=Polyline.Empty;
        int idx=0;
        double error=0;
        ReplayResult End(string reason)=>new(hz,phase,idx+1,reason,min,error,[p.X,p.Y]);
        for(;idx<actions.Length;idx++)
        {
            var s=actions[idx];
            var value=(float)s.Value;
            switch(s.Op)
            {
                case "add-ingredient":
                    var part=stock[s.Id].AtGrind(value);
                    tail=tail.Length<1e-6f ? part : tail.Append(part);
                    break;
                case "stir-cauldron":
                    if(value==0 || tail.Length==0)break;
                    var use=Math.Min(value,tail.Length);
                    var stir=solver.StirPhysical(p,tail.Prefix(use),angle,hp);
                    min=Math.Min(min,stir.Minimum);
                    if(!stir.Success)return End("搅拌 · "+stir.Reason);
                    p=stir.EndPosition;hp=stir.Health;
                    tail=use>=tail.Length ? Polyline.Empty:tail.TailRelative(use);
                    break;
                case "pour-solvent":
                    var v=world.BasePosition-p;
                    var dest=v.Length<=value?world.BasePosition:p+v*(value/v.Length);
                    var water=solver.Pour(p,dest,world.BasePosition,angle,world.BaseAngle,world.PourDegreesPerUnit,hp,out var after);
                    min=Math.Min(min,water.Minimum);
                    if(!water.Success)return End("加水 · "+water.Reason);
                    p=dest;hp=water.Health;tail=tail.Rotate(after-angle);angle=after;
                    break;
                case "heat-vortex":
                    var gate=solver.TouchingVortex(p,angle,0);
                    if(gate==null)return End("未接触漩涡");
                    if(log[idx+1].move.FlightAt>=0)
                    {
                        var fly=solver.SimulateVortex(gate,p,angle,hp,.45f,out _,_=>1f/hz);
                        min=Math.Min(min,fly.Minimum);
                        if(!fly.Success)return End("传送 · "+fly.Reason);
                        p=gate.ExitCenter;hp=fly.Health;
                    }
                    else
                    {
                        var arc=solver.FollowArc(gate,p,angle,hp,value,_=>1f/hz);
                        min=Math.Min(min,arc.Minimum);
                        if(!arc.Success)return End("漩涡弧段 · "+arc.Reason);
                        p=arc.EndPosition;hp=arc.Health;
                    }
                    break;
                case "add-rotation-salt":
                    var delta=value*(s.Id=="sun"?world.Salts.SunDeltaDegrees:world.Salts.MoonDeltaDegrees);
                    var turn=solver.RotateInPlace(p,angle,delta,hp);
                    min=Math.Min(min,turn.Minimum);
                    if(!turn.Success)return End("旋转 · "+turn.Reason);
                    hp=turn.Health;tail=tail.Rotate(delta);angle+=delta;
                    break;
            }
            error=Math.Max(error,p.DistanceTo(XY(log[idx+1].move.End.At)));
        }
        idx--;
        return End("操作结束，未验证收效");
    }
}
