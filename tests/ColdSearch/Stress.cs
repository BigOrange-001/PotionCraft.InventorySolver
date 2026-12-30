using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal static class Stress
{
    internal static object Evaluate(SearchRequest request, RecipePlan plan,int tier,bool vortex,int samples=32)
    {
        var simulator = new BrewingSimulator(request.World.Map, request.World.Physics, allowVortex:vortex, useAtlas:false);
        var steps = plan.Steps;
        var clearance = new SkirtClearance(request,plan);
        var nominal = RecipeReplay.Run(request, plan, simulator:simulator, observe:clearance.Observe, correctFinalPour:false);
        var active = Enumerable.Range(0,steps.Count).Where(i => steps[i].Action == RecipeAction.Ingredient).ToArray();
        var grinds = steps.Select(s => s.GrindFraction).ToArray();
        var checks = new Dictionary<string, int[]>();
        var errors = new Dictionary<string,int>();
        var reserve = request.World.Physics.ColdStirArc * Math.Abs(request.World.Physics.Strong);
        var minHealth = nominal.MinimumHealth;
        string lowestAt="nominal";
        int lowestAttempt=0;
        var maxShift = 0f;
        var residuals=new float[steps.Count];
        var firstFailure=new Dictionary<string,object>();
        float failedShift=0;
        void Check(string name, RecipePlan input, int fps = 0,
            PulseTiming timing = PulseTiming.WithCooling, Func<int,int,float>? jitter = null, BrewingSimulator? alternate = null)
        {
            Array.Clear(residuals);
            var replay = RecipeReplay.Run(request, input, grinds, simulator:alternate ?? simulator,
                observe:(i,where,_,_,_)=>residuals[i]=steps[i].ExpectedPosition?.DistanceTo(where) ?? -1,
                pulseDelta:jitter ?? (fps == 0 ? null : (_,_) => 1f / fps), pulseTiming:timing, correctFinalPour:false);
            if (!checks.TryGetValue(name, out var totals)) checks.Add(name, totals = new int[2]);
            totals[1]++;
            if (!replay.Success || replay.Tier != tier)
            {
                var key = name + "/" + replay.Failure;
                errors[key] = errors.GetValueOrDefault(key) + 1;
                var d=replay.Position.DistanceTo(request.Target.Position);
                var a=TierRules.DeltaAngle(replay.Angle,request.Target.Rotation);
                if (replay.Failure=="Collect") failedShift=Math.Max(failedShift,d);
                if (!firstFailure.ContainsKey(key)) firstFailure.Add(key,new {
                    attempt=totals[1],fps,timing=timing.ToString(),distance=d,angle=a,
                    power=request.World.Tiers.RawPower(d,a),displacements=residuals.ToArray() });
                return;
            }
            totals[0]++;
            if (replay.MinimumHealth<minHealth)
            {
                minHealth=replay.MinimumHealth;
                lowestAt=name;
                lowestAttempt=totals[1];
            }
            maxShift = Math.Max(maxShift, replay.Position.DistanceTo(nominal.Position));
        }
        foreach (int i in active)
        {
            var f = steps[i].GrindFraction;
            foreach (float delta in new[] { -.00001f, .00001f })
            {
                grinds[i] = Math.Clamp(f + delta,0,1);
                if (grinds[i] != f) Check("single", plan);
            }
            foreach (var shifted in new[] {MathF.BitIncrement(f), MathF.BitDecrement(f)})
                if (shifted is >=0 and <=1) { grinds[i] = shifted; Check("ulp", plan); }
            grinds[i] = f;
        }
        var random = new Random(3901);
        for (int j = 0; j < 34; ++j)
        {
            foreach (var i in active)
                grinds[i] = Math.Clamp(steps[i].GrindFraction + .0001f * (j < 2 ? 2*j-1 : random.NextSingle()*2-1),0,1);
            Check("joint",plan);
        }
        foreach (int i in active) grinds[i] = steps[i].GrindFraction;
        for (int i=0; i<steps.Count; i++)
        {
            var s = steps[i];
            if (!HasTravel(s)) continue;
            foreach (var delta in new[]{-.0005f,.0005f})
            {
                var altered = steps.ToArray();
                altered[i] = ChangeTravel(s,delta);
                Check("travel", new RecipePlan(plan.SnapshotSequence,plan.TargetId,altered,plan.Consumption,tier));
            }
        }
        static bool HasTravel(RecipeStep s) => s.Action is RecipeAction.Pour or RecipeAction.VortexArc ||
            (s.Action is RecipeAction.Stir or RecipeAction.Ingredient && !s.StirToEnd && !s.QueueOnly);
        static RecipeStep ChangeTravel(RecipeStep s, float delta) => new(s.IngredientId,s.Name,s.GrindFraction,s.Instruction,s.ExpectedPosition,
            s.Action,s.ExpectedAngle,Math.Max(0,s.TravelDistance+delta),s.StirToEnd,s.MinimumGrind,
            s.IsTeleportation,s.Amount,s.TargetHeat,s.ExpectedRemainingPathLength,s.GrindInterval,
            s.PositionTolerance,s.AdaptiveStir,s.QueueOnly);
        if (steps.Any(s => s.Action is RecipeAction.VortexPulse or RecipeAction.VortexArc or RecipeAction.Vortex))
            foreach (int fps in new[]{30,60,90,120,144,165,240})
            {
                Check("pulse"+fps,plan,fps);
                Check("after"+fps,plan,fps,PulseTiming.AfterCooling);
            }
        foreach (int hz in new[]{30,60,90,120,144,165})
        foreach (float phase in new[]{0f,.35f,.7f})
        {
            Check("render"+hz,plan,hz,alternate:simulator.WithRenderCadence(hz,phase));
            Check("spoon"+hz,plan,hz,alternate:simulator.WithSpoonFrames(hz,phase));
        }

        foreach (int hz in new[]{200,240,300,360})
        foreach (float phase in new[]{0f,.35f,.7f})
            Check("spoon"+hz,plan,hz,alternate:simulator.WithSpoonFrames(hz,phase));

        // Independent random stream and timings, no lane can read the test outcomes.
        var timingRandom=new Random(809311);
        var fastRandom=new Random(791992);
        for (int j = 0; j < samples; ++j)
        {
            foreach (var i in active) grinds[i] = Math.Clamp(steps[i].GrindFraction +
                .0001f * (random.NextSingle()*2-1),0,1);
            var altered = steps.Select(s => HasTravel(s) ? ChangeTravel(s,.0005f*(random.NextSingle()*2-1)) : s);
            var mixed = new RecipePlan(plan.SnapshotSequence,plan.TargetId,altered,plan.Consumption,tier);
            var hz = new[]{30,60,144,240}[j%4];
            Check("combined",mixed,hz,j%8 < 4 ? PulseTiming.AfterCooling : PulseTiming.WithCooling,
                (_,_) => (.86f + .28f*random.NextSingle()) / hz);
            var hz2=new[]{30,60,90,120,144,165}[j%6];
            Check("combinedSpoon",mixed,hz2,j%12<6 ? PulseTiming.AfterCooling : PulseTiming.WithCooling,
                (_,_) => (.86f+.28f*timingRandom.NextSingle())/hz2,simulator.WithSpoonFrames(hz2,timingRandom.NextSingle()));
            if (j%3==0)
            {
                int fast=new[]{210,240,260,300,360}[(j/3)%5];
                Check("fastSpoon",mixed,fast,(j/3)%2==0 ? PulseTiming.AfterCooling : PulseTiming.WithCooling,
                    (_,_) => (.86f+.28f*fastRandom.NextSingle())/fast,simulator.WithSpoonFrames(fast,fastRandom.NextSingle()));
            }
        }
        return new {
            cost = plan.MaterialCost?.Added, count = plan.IngredientCount, salt = plan.SaltGrains,
            optimization=plan.Optimization.ToString(), width=plan.GrindCertificate?.OperationalWidth,
            nominal.Success, nominal.Tier, nominal.Failure, minHealth, reserve, lowestAt, lowestAttempt, maxShift, failedShift, firstFailure,
            nominalHealth=nominal.MinimumHealth, powerGap=clearance.PowerGap, contactGap=clearance.ContactGap,
            margin=nominal.Success && clearance.Meets(nominal.MinimumHealth),
            robust = nominal.Success && nominal.Tier == tier && errors.Count == 0 && minHealth > reserve, checks, errors,
            steps = Commands(steps)
        };
    }

    internal static object Commands(IEnumerable<RecipeStep> steps) =>
        steps.Select(s => new { action = s.Action.ToString(), id = s.IngredientId,
                grind = s.GrindFraction, travel = s.TravelDistance, s.Amount, s.StirToEnd, s.QueueOnly,
                s.ExpectedAngle, x = s.ExpectedPosition?.X, y = s.ExpectedPosition?.Y, s.TargetHeat,
                s.AdaptiveStir, s.MinimumGrind, s.IsTeleportation, s.ExpectedRemainingPathLength });
}
