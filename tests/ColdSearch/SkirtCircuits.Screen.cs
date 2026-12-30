using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal sealed partial class SkirtCircuits
{
    private bool steady;
    private readonly List<(string goal,Leg leg)> anchors=new();
    private void ScreenReturns()
    {
        // Use several different real, short second legs, so the first leg
        // cannot collect the same effect twice. A witness only screens
        // proposals. The delivered recipe gets the independent full test.
        anchors.AddRange(legs.SelectMany(kv=>kv.Value.Where(l=>l.Stable && goals[kv.Key].Tier<=2)
            .OrderBy(l=>l.Steps.Length).Take(1).Select(l=>(goal:kv.Key,leg:l)))
            .OrderBy(x=>x.leg.Steps.Length).Take(8));
        foreach(var (key,options) in legs)
        {
            for(int i=0;i<options.Count;i++)
            {
                var l=options[i];
                if(l.Stable && l.Closed!=null && !QuickClosed(key,l.Closed))
                    options[i]=l with {Closed=null};
            }
        }
    }
    private bool QuickClosed(string key,RecipeStep[] prefix)
    {
        foreach(var (name,leg) in anchors)
        {
            if(goals[key].Target.EffectId==goals[name].Target.EffectId ||
                goals[key].Tier+goals[name].Tier>5) continue;
            int n=prefix.Count(x=>x.Action==RecipeAction.Ingredient)+leg.Count;
            if(n>SearchPolicy.MaxSkirts) continue;
            var req=Request([goals[key],goals[name]],n);
            return Quick(req,[..prefix,..leg.Steps]);
        }
        return true;
    }
    private bool Quick(SearchRequest req,RecipeStep[] commands)
    {
        if(SolverRoutes.Replay(req,commands) is not {} actual) return false;
        var plan=Plan(req,actual,actual.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount));
        var grinds=new float[actual.Length];
        for(int i=0;i<8;i++)
        {
            int hz=i switch {0 or 1 or 4=>30,2 or 3=>60,5=>144,6=>240,_=>165};
            float phase=i%3*.35f;
            var runner=i%2==0 ? sim.WithSpoonFrames(hz,phase) : sim.WithRenderCadence(hz,phase);
            for(int j=0;j<actual.Length;j++)
            {
                float shift=i<3 ? 0 : i==3 ? -.0001f : i==4 ? .0001f :
                    ((j*13+i*179)%67-33)*.000003f;
                grinds[j]=Math.Clamp(actual[j].GrindFraction+shift,0,1);
            }
            var q=RecipeReplay.Run(req,plan,grinds,simulator:runner,pulseDelta:(_,_)=>1f/hz,
                pulseTiming:i%2==0 ? PulseTiming.WithCooling : PulseTiming.AfterCooling,correctFinalPour:false);
            if(!q.Success || q.MinimumHealth<.018f) return false;
        }
        return true;
    }
}
