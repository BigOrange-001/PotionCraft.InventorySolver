using System.Text.Json;

// Diagnostic only. Try to take the entire recorded sequence through the old
// model without reseeding any state. No new ingredients, salt, or actions.
static class Continuity
{
    public static object Check(Plot plot,List<(Step act,Motion move,double total)> log,string output, double limit)
    {
        var steps=log.Select(e=>e.act).ToArray();
        var states=new Motion[steps.Length];states[0]=log[0].move;
        int Run(int from,int cutoff)
        {
            for(int j=from;j<steps.Length;j++)
            {
                var motion=plot.Apply(states[j-1].End,steps[j]);
                states[j]=motion;
                var reference=log[j].move;
                if(motion.Minimum<=limit || motion.Gate!=reference.Gate ||
                    (motion.FlightAt>=0)!=(reference.FlightAt>=0))return j;
                if(j>=cutoff)return j+1;
            }
            return steps.Length;
        }
        int stop=Run(1,steps.Length);
        for(int n=0;n<24 && stop<steps.Length;n++)
        {
            int best=stop,index=-1;
            double value=0;
            int until=Math.Min(stop+19,steps.Length-1);
            int first=Math.Max(1,stop-11);
            var saved=states.ToArray();
            for(int k=1;k<=80 && best<=until;k++)
            for(int c=stop-1;c>=first && best<=until;c--)
            {
                var act=steps[c];
                if(act.Op!="pour-solvent" && act.Op!="heat-vortex" && act.Op!="stir-cauldron")continue;
                foreach(int sign in new[]{-1,1})
                {
                    var next=Math.Round(act.Value+sign*.001*k,6);
                    if(next<=0 || act.Value==0)continue;
                    states[c-1]=saved[c-1];
                    steps[c]=act with{Value=next};
                    var result=Run(c,until);
                    steps[c]=act;
                    if(result>best){best=result;index=c;value=next;}
                }
            }
            if(index<0)break;
            steps[index]=steps[index] with{Value=value};
            stop=Run(1,steps.Length);
        }
        // At a heat increment boundary a rounding difference can advance an
        // extra tick. Put the diagnostic input inside the same interval. This
        // never changes the recorded replay, nor its historical tick count.
        if(stop==steps.Length)
        for(int j=1;j<stop;j++)
        {
            var a=steps[j];
            if(a.Op!="heat-vortex" || a.Value<=.001 || states[j].FlightAt>=0)continue;
            bool Same(double amount){
                var t=plot.Apply(states[j-1].End,a with{Value=amount});
                return t.Trail.Length==states[j].Trail.Length && t.End.At==states[j].End.At;
            }
            bool less=Same(a.Value-.000001),more=Same(a.Value+.000001);
            if(less==more)continue;
            var stable=Math.Round(a.Value+(less?-.001:.001),6);
            if(Same(stable))steps[j]=a with{Value=stable};
        }
        // Independent verification starts from scratch, without the trial cache.
        Array.Clear(states);states[0]=log[0].move;
        stop=Run(1,steps.Length);
        var rows=Enumerable.Range(1,Math.Min(stop,steps.Length-1)).Select(j=>{
            var z=states[j];
            return new{index=j,op=steps[j].Op,original=log[j].act.Value,value=steps[j].Value,
                low=z.Minimum,hp=z.End.Hp,at=new[]{z.End.At.Real,z.End.At.Imaginary},
                drift=(z.End.At-log[j].move.End.At).Magnitude,remain=z.End.Length,gate=z.Gate,flight=z.FlightAt>=0};
        }).ToArray();
        var report=new{limit,verifiedThrough=stop-1,complete=stop==steps.Length,minimum=rows.Min(o=>o.low),
            changes=rows.Where(r=>r.original!=r.value).Select(o=>new{o.index,o.op,o.original,o.value}).ToArray(),rows};
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output,"continuous.json"),JsonSerializer.Serialize(report));
        var csv=new System.Text.StringBuilder("序号,操作,原数量,试算数量,步骤最低血量,终点血量,X,Y,瓶位偏移,余路,传送\r\n");
        foreach(var r in rows)
            csv.AppendLine($"{r.index},{r.op},{r.original:R},{r.value:R},{r.low:R},{r.hp:R},{r.at[0]:R},{r.at[1]:R},{r.drift:R},{r.remain:R},{r.flight}");
        File.WriteAllText(Path.Combine(output,"continuous.csv"),csv.ToString(),new System.Text.UTF8Encoding(true));
        Console.WriteLine(JsonSerializer.Serialize(new{report.verifiedThrough,report.minimum,report.changes}));
        return report;
    }
}
