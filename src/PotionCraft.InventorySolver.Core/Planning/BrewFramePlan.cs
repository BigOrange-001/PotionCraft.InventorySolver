using System;
using System.Linq;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Only for the selected route. The cumulative minimum cannot identify the
// dangerous action: it would mark every later step, including after healing.
public sealed class BrewFramePlan
{
    private static readonly int[] Rates = { 60, 120, 144, 30, 240 };
    internal const float CriticalHealth = .01f;
    private readonly float[] _low;
    private readonly bool[] _pins;
    public int Rate { get; private set; }
    public int FailedRate { get; private set; }
    public bool Verified { get; private set; }
    public bool HasLocks => Rate>0;
    public int At(int index) => IsCritical(index) ? Rate : 0;
    public bool IsCritical(int index) => index>=0 && index<_pins.Length && _pins[index];
    public float LowestAt(int index) => _low[index];

    private BrewFramePlan(int count)
    {
        _pins=new bool[count];
        _low=Enumerable.Repeat(1f,count).ToArray();
    }

    public static BrewFramePlan Analyze(SearchRequest request,RecipePlan plan,int completed=0)
    {
        if (request.World.Map.Zones.Count==0) return new BrewFramePlan(plan.Steps.Count);
        var tail = completed == 0 ? plan : new RecipePlan(request.Snapshot.Sequence, plan.TargetId,
            plan.Steps.Skip(completed), "", plan.PredictedTier);
        var simulator=new BrewingSimulator(request.World.Map,request.World.Physics,
            allowVortex:request.AllowVortex,useAtlas:false);
        bool Sample(int ambient,int locked,bool[] pins,float[] low)
        {
            var free=simulator.WithSpoonFrames(ambient);
            var fixedStep=locked==ambient ? free : simulator.WithSpoonFrames(locked);
            var result=RecipeReplay.Run(request,tail,simulator:free,correctFinalPour:false,
                pulseDelta:(i,_)=>1f/(pins[completed+i] ? locked : ambient),
                stepSimulator:i=>pins[completed+i] ? fixedStep : free,
                onDamage:(i,hp)=>low[completed+i]=Math.Min(low[completed+i],Math.Max(0,hp)));
            return result.Success && result.Tier==plan.PredictedTier;
        }
        return Select(plan.Steps.Count,Sample);
    }

    internal static BrewFramePlan Select(int count,Func<int,int,bool[],float[],bool> sample)
    {
        var schedule=new BrewFramePlan(count);
        if (count==0) return schedule;
        var passes=new float[Rates.Length];
        var low=new float[count];
        for (int r=0;r<Rates.Length;r++)
        {
            Array.Fill(low,1f);
            bool ok=sample(Rates[r],Rates[r],schedule._pins,low);
            passes[r]=ok ? low.Min() : -1;
            if (!ok && low.Min()<=0) schedule.FailedRate=Rates[r];
            for (int i=0;i<count;i++) schedule._low[i]=Math.Min(schedule._low[i],low[i]);
        }
        for (int i=0;i<count;i++) schedule._pins[i]=schedule._low[i]<=CriticalHealth;
        if (!schedule._pins.Any(x=>x))
        {
            schedule.Verified=passes.All(p=>p>0);
            return schedule;
        }

        // Keep ordinary steps free. Try the passing clock with the largest
        // health reserve first, then check it in combination with each free rate.
        foreach (int r in Enumerable.Range(0,Rates.Length).Where(r=>passes[r]>0).OrderByDescending(r=>passes[r]))
        {
            int hz=Rates[r];
            if (schedule.Rate==0) schedule.Rate=hz;
            bool verified=true;
            foreach (int ambient in Rates)
            {
                if (ambient==hz) continue;
                Array.Fill(low,1f);
                if (!sample(ambient,hz,schedule._pins,low)) { verified=false; break; }
            }
            if (!verified) continue;
            schedule.Rate=hz;
            schedule.Verified=true;
            break;
        }
        return schedule;
    }
}
