using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Geometry;

// Local counterfactuals. Do not modify the recorded steps, or join the variants
// together. Each trial starts before one chosen control in the original trace.
static class Sensitivity
{
    public static object[] Compare(Plot plot, List<(Step act,Motion move,double total)> log)
    {
        var results=new List<object>();
        for(int target=1;target<log.Count;target++)
        {
            if(log[target].move.Minimum>0 || log[target].act.Op!="stir-cauldron")continue;
            int until=Math.Min(target+2,log.Count-1);
            for(int control=target-1;control>=Math.Max(1,target-5);control--)
            {
                var a=log[control].act;
                bool grind=a.Op=="add-ingredient";
                if(!grind && a.Op!="pour-solvent" && a.Op!="heat-vortex" && a.Op!="stir-cauldron")continue;
                bool found=false;
                foreach(var limit in new[]{.008,0})
                for(int k=1;k<=200 && !found;k++)
                foreach(int sign in new[]{-1,1})
                {
                    double value=Math.Round(a.Value+sign*k*(grind?.0001:.001),6);
                    if(value<0 || (grind && value>1))continue;
                    var state=log[control-1].move.End;
                    double min=state.Hp,atTarget=1,shift=0;
                    for(int j=control;j<=until;j++)
                    {
                        var m=plot.Apply(state,j==control?a with{Value=value}:log[j].act);
                        if(m.Gate!=log[j].move.Gate || (m.FlightAt>=0)!=(log[j].move.FlightAt>=0)){min=-1;break;}
                        state=m.End;
                        min=Math.Min(min,m.Minimum);
                        if(j==target){atTarget=m.Minimum;shift=(state.At-log[j].move.End.At).Magnitude;}
                        if(min<=limit)break;
                    }
                    if(min<=limit)continue;
                    results.Add(new{target,control,until,original=a.Value,value,atTarget,min,shift,
                        drift=(state.At-log[until].move.End.At).Magnitude});
                    found=true;break;
                }
            }
        }
        return results.ToArray();
    }

    // Change only one input before the first failure of the native model.
    // Require contact with the same gate at the end of the crossing.
    public static object[] Opening(WorldSnapshot world,BrewingSimulator sim,Step[] actions,
        List<(Step act,Motion move,double total)> log,int stop)
    {
        var results=new List<object>();
        if(stop<2 || stop>=actions.Length || actions[stop].Op!="heat-vortex")return [];
        var original=log[stop].move.End;
        var gate=sim.TouchingVortex(new Point2((float)original.At.Real,(float)original.At.Imaginary),(float)original.Angle,0);
        if(gate==null)return [];
        var trial=actions.Take(stop).ToArray();
        for(int c=0;c<stop-1;c++)
        {
            var a=actions[c];
            bool grind=a.Op=="add-ingredient";
            if(!grind && a.Op!="stir-cauldron")continue;
            bool found=false;
            for(int k=1;k<=200 && !found;k++)
            foreach(int sign in new[]{-1,1})
            {
                double value=Math.Round(a.Value+sign*k*(grind?.0001:.001),6);
                if(value<0 || (grind && value>1))continue;
                trial[c]=a with {Value=value};
                var passes=new List<ReplayResult>();
                for(int i=0;i<64;i++)
                {
                    var r=FrameChecks.FromOrigin(world,sim,trial,log,60,i/64f);
                    if(r.min<=.008 || r.step!=stop || !r.reason.StartsWith("操作结束") ||
                       sim.TouchingVortex(new Point2(r.at[0],r.at[1]),(float)original.Angle,0)?.Id!=gate.Id)break;
                    passes.Add(r);
                }
                if(passes.Count!=64)continue;
                results.Add(new{target=stop,control=c+1,original=a.Value,value,atTarget=passes.Min(r=>r.min),
                    worstPositionError=passes.Max(r=>r.error),hz=60,phases=64});
                found=true;break;
            }
            trial[c]=a;
        }
        return results.ToArray();
    }
}
