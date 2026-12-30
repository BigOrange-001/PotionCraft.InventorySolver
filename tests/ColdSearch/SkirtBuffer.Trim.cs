using System.Diagnostics;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Planning;

internal sealed partial class SkirtBuffer
{
    // Work directly in grains. A pour can make a turn redundant, and
    // two opposite turns can sometimes be shortened together. Feasibility
    // is not monotone in dose, so probe both large and small changes.
    private void Trim(RecipeStep[] seed,string path,double seconds,bool stable)
    {
        var watch=Stopwatch.StartNew();
        bool Stop()=>watch.Elapsed.TotalSeconds>=seconds;
        int first=Price(seed),best=first;
        if(first<=floor) return;
        var original=Test(seed,false) ?? throw new InvalidDataException(path);
        float reserve=stable ? ReachabilitySearch.HealthReserve(r.World.Physics) : SkirtClearance.Health;
        var options=new List<Trial>();
        var keys=new HashSet<string>();
        var runs=0;
        void Push(Trial t)
        {
            if(!t.Meets || t.Health<reserve || t.Cost>=first) return;
            var key=string.Join(" ",t.Steps.Select((s,i)=>s.Action==RecipeAction.Salt ? $"{i}/{s.Amount}" : null).OfType<string>());
            if(keys.Add(key)) options.Add(t);
        }
        void Sweep(Trial root,int mode,bool strict)
        {
            var steps=root.Steps;
            var slots=Enumerable.Range(0,steps.Length).Where(i=>steps[i].Action==RecipeAction.Salt);
            int[] order=(mode%3==0 ? slots.OrderByDescending(i=>steps[i].Amount) :
                mode%3==1 ? slots.Reverse() : slots.OrderBy(_=>random.Next())).ToArray();
            // Retain the original command indices even when an entire
            // dose is removed, and strip zeroes before every replay.
            var edits=(RecipeStep[])steps.Clone();
            int limit=root.Cost-floor;
            foreach(int i in order)
            {
                if(Stop() || limit<=0) break;
                int other=-1;
                if(mode%2!=0)
                {
                    foreach(int j in order.OrderBy(j=>Math.Abs(i-j)))
                    {
                        if(edits[j].IngredientId==edits[i].IngredientId || edits[j].Amount==0) continue;
                        if(Math.Abs(i-j)>15) continue;
                        other=j;
                        break;
                    }
                }
                foreach(int j in other<0 ? new[]{-1} : new[]{other,-1})
                {
                    int max=Math.Min(edits[i].Amount,j<0 ? limit : Math.Min(limit/2,edits[j].Amount));
                    if(max<=0 || Stop()) continue;
                    int cut=max;
                    while(cut>0 && limit>0 && !Stop())
                    {
                        var a=edits[i];
                        var b=j<0 ? a : edits[j];
                        if(a.Amount<cut || j>=0 && b.Amount<cut || cut*(j>=0 ? 2 : 1)>limit)
                        {
                            cut/=2;
                            continue;
                        }
                        edits[i]=Edit(a,amount:a.Amount-cut);
                        if(j>=0) edits[j]=Edit(b,amount:b.Amount-cut);
                        var script=edits.Where(s=>s.Action!=RecipeAction.Salt || s.Amount>0).ToArray();
                        var trial=Test(script,false);
                        if(trial!=null && trial.Meets && trial.Health>=reserve &&
                            (!strict || Screen(trial).Failed==0))
                        {
                            limit=trial.Cost-floor;
                            Push(trial);
                            if(cut==1) break;
                        }
                        else
                        {
                            edits[i]=a;
                            if(j>=0) edits[j]=b;
                            cut/=2;
                        }
                    }
                }
            }
        }
        for(int i=0;i<6 && watch.Elapsed.TotalSeconds<seconds*.75;i++)
        {
            Sweep(i%2==0 || options.Count==0 ? original : options.MinBy(x=>x.Cost)!,round+i,stable);
            runs++;
            if(options.Any(x=>x.Cost==floor)) break;
        }
        int checkedCount=0;
        // Lower costs first. If the most aggressive edit is unstable,
        // also try an intermediate reduction and an isolated small edit.
        var ranked=options.OrderBy(x=>x.Cost).ThenByDescending(x=>x.Margin).ToArray();
        var probes=ranked.Take(3).Concat(ranked.Skip(ranked.Length/2).Take(2))
            .Concat(ranked.Reverse().Take(2)).Concat(ranked).Distinct();
        foreach(var t in probes)
        {
            if(checkedCount>=12 || checkedCount>=2 && Stop()) break;
            if(t.Cost>=best || !r.AcceptsSkirts(t.Steps) || SolverRoutes.Replay(r,t.Steps) is not {} replay) continue;
            checkedCount++;
            var verified=Plan(replay,t.Cost,t.Health);
            if(stable && !ReachabilitySearch.ToleratesDrift(r,verified,()=>false,sim)) continue;
            var eval=JsonSerializer.SerializeToElement(Stress.Evaluate(r,verified,r.MaxTargetTier,true,64));
            if(!eval.GetProperty("Success").GetBoolean() || !eval.GetProperty("margin").GetBoolean() ||
                stable && !eval.GetProperty("robust").GetBoolean()) continue;
            int n=r.ExactSkirts,salt=best=t.Cost;
            object result=targets.Length>1 ?
                new {map,n,targets,salt,lower=floor,margin=true,original=first,visits,plans=new[]{eval}} :
                new {map,count=n,effect=end.Target.EffectId,salt,lower=floor,margin=true,original=first,visits,plan=eval};
            File.WriteAllBytes(path+"-"+salt+".json",JsonSerializer.SerializeToUtf8Bytes(result));
            if(t.Cost==ranked[0].Cost) break;
        }
        Console.WriteLine($"{Path.GetFileName(path)} trim {first}->{best}, {runs} runs, {visits} visits, {checkedCount} checks");
    }
}
