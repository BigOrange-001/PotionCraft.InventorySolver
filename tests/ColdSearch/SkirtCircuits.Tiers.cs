using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using System.Text.Json;

internal sealed partial class SkirtCircuits
{
    // At the same angle a short radial displacement can drop a perfectly
    // centered tier III to tier II. Do not spend salt to obtain that drop.
    // The exit, residual curve and drift must all be checked again.
    private void RebuildMiddle(IEnumerable<JsonElement> data)
    {
        foreach(var (key,goal) in goals.Where(e=>e.Value.Tier==2))
        {
            string effect="effect:"+goal.Target.EffectId;
            var seeds=legs[key].Select(l=>l.Steps).ToList();
            foreach(var row in data)
            {
                if(!row.TryGetProperty("plan",out var p) || !p.TryGetProperty("steps",out var steps)) continue;
                if(steps.GetArrayLength()==0 || steps[steps.GetArrayLength()-1].GetProperty("id").GetString()!=effect) continue;
                seeds.Add(steps.EnumerateArray().Select(Parse).ToArray());
            }
            int before=legs[key].Count;
            var seen=new HashSet<(int,int,int,int)>();
            foreach(var input in seeds.OrderBy(Price).ThenBy(x=>x.Length))
            {
                int end=input.Length-1;
                while(end>0 && input[end-1].Action==RecipeAction.Salt) end--;
                if(end==0) continue;
                var head=input[..end];
                int count=Quota(head),salt=Price(head);
                if(count<=0 || !seen.Add((count,salt,end,(int)Math.Round((input[^1].ExpectedRemainingPathLength??0)*50)))) continue;
                var request=Request([goal],count);
                var collect=new RecipeStep(effect,"",0,"",goal.Target.Position,RecipeAction.Collect,amount:2);
                foreach(float distance in new[]{.15f,.25f,.32f,.09f,.04f,.20f})
                {
                    var pull=new RecipeStep("base:"+map,"",0,"",goal.Target.Position,RecipeAction.Pour,travelDistance:distance);
                    RecipeStep[] script=[..head,pull,collect];
                    if(SolverRoutes.Replay(request,script) is not {} actual) continue;
                    var plan=Plan(request,actual,salt);
                    var margins=new SkirtClearance(request,plan);
                    var replay=RecipeReplay.Run(request,plan,simulator:sim,observe:margins.Observe,correctFinalPour:false);
                    if(!replay.Success || !margins.Meets(replay.MinimumHealth)) continue;
                    bool tested=Quick(request,actual);
                    if(steady && !tested) continue;
                    legs[key].Add(new Leg(actual,null,count,salt,tested,1-replay.MinimumHealth));
                }
            }
            Console.WriteLine($"{map} {key} {legs[key].Count-before} adjusted starts");
        }
    }

    // A strong route can pass through the exact lower tier before its
    // final spoon stroke or final dose. The old endpoint is only a hint.
    private IEnumerable<RecipeStep[]> LowerTier(EffectGoal goal,RecipeStep[] original)
    {
        int end=original.Length-1;
        while(end>0 && original[end-1].Action==RecipeAction.Salt) --end;
        if(end==0) yield break;
        var last=original[end-1];
        var take=new RecipeStep("effect:"+goal.Target.EffectId,"",0,"",goal.Target.Position,
            RecipeAction.Collect,amount:goal.Tier);
        if(last.ExpectedPosition is {} point)
        {
            float distance=point.DistanceTo(goal.Target.Position);
            float delta=TierRules.DeltaAngle(last.ExpectedAngle,goal.Target.Rotation);
            var unit=world.Salts.MoonDeltaDegrees;
            if(unit<=.001f) yield break;
            var rules=world.Tiers;
            int sign=rules.Tier(distance,delta,goal.Radius)>goal.Tier ? -1 : 1;
            if(delta<0) sign=-sign;
            int first=-1;
            for(int n=0;n<=Math.Ceiling(180/unit);n++)
            {
                float a=TierRules.DeltaAngle(last.ExpectedAngle+sign*n*unit,goal.Target.Rotation);
                if(rules.Tier(distance,a,goal.Radius)!=goal.Tier) continue;
                float power=rules.RawPower(distance,a);
                float gap=goal.Tier==1 ? rules.Middle-power : Math.Min(power-rules.Middle,1-power);
                if(gap<.001f) continue;
                if(first<0) first=n;
                else if(n<first+12) continue;
                if(n==0) yield return [..original[..end],take];
                else yield return [..original[..end],new RecipeStep(sign>0 ? world.Salts.MoonId : world.Salts.SunId,
                    "",0,"",null,RecipeAction.Salt,amount:n),take];
                if(n==0 || n>first) break;
            }
        }
        if(last.Action is not (RecipeAction.Stir or RecipeAction.Pour)) yield break;
        float d=last.TravelDistance;
        if(last.StirToEnd && end>=2) d=original[end-2].ExpectedRemainingPathLength??d;
        if(last.Action==RecipeAction.Pour && last.ExpectedPosition?.DistanceTo(world.BasePosition)<.0001f) yield break;
        foreach(float cut in goal.Tier==1 ? new[]{.86f,1.17f} : new[]{.14f,.22f})
        {
            if(d<cut+.02f) continue;
            var adjusted=new RecipeStep(last.IngredientId,"",0,"",last.ExpectedPosition,last.Action,last.ExpectedAngle,d-cut);
            yield return [..original[..(end-1)],adjusted,take];
        }
    }
}
