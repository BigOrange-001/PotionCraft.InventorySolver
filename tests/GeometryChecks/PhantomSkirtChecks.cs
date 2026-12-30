using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;
using PotionCraftInventorySolver.Core.Simulation;

internal static class PhantomSkirtChecks
{
    // A straight unit path makes the boundary between queued throws exact.
    // These checks exercise the same quota, replay and ranking as the real map.
    internal static void Run(Action<bool, string> check)
    {
        const string skirt = "PhantomSkirt", sun = "Sun Salt", moon = "Moon Salt";
        InventoryEntry Item(string id, int count) =>
            new(id, id, id.EndsWith(" Salt") ? "Salt" : "Herb", count, !id.EndsWith(" Salt"),
                id switch { skirt => 25, moon => 3, sun => .25, _ => 2 }, priceKnown: true);
        var inventory = new[] { Item(skirt, 80), Item(sun, 900), Item(moon, 800),
            Item("Waterbloom", 5), Item("RainbowCap", 5), Item("Life Salt", 5), Item("Void Salt", 5) };
        var end = new Point2(1, 0);
        IngredientDefinition Herb(string id) => new(id, id,
            new[] { new CubicSegment(default, end / 3, end * (2f / 3), end) }, .08f, 1, new Point2[] { default, end });
        var dist = new CurveModel(new[] { new CurveKey(0, .7f), new CurveKey(.015f, .7f), new CurveKey(.4f, 0) });
        var angle = new CurveModel(new[] { new CurveKey(0, .3f), new CurveKey(.25f, .3f), new CurveKey(5, 0) });
        var world = new WorldSnapshot(new MapGeometry(3, new Bounds2(-80, -80, 80, 80), Array.Empty<ZoneShape>()),
            new PhysicsSettings(.04f, default), new TierRules(dist, angle, .62f),
            new[] { Herb(skirt), Herb("Waterbloom") }, default, 0, 5, new RotationSaltSettings(sun, sun, -1, moon, moon, 1),
            new AuxiliarySaltSettings("Life Salt", .05f, "Void Salt", .05f));
        EffectTarget Target(float x, string id = "Test", float degrees = 0) =>
            new("Water/" + id, id, id, new Point2(x, 0), degrees, EffectDiscovery.Known);
        SearchRequest Ask(int n, float x = 2, bool v3 = true, InventoryEntry[]? used = null, InventoryEntry[]? stock = null,
            CompoundSpec? spec = null, RequirementSnapshot? rule = null, float rotation = 0, bool safeOnly = false)
        {
            var target = Target(x, degrees: rotation);
            var brew = new BrewSnapshot(default, 0, 1, 0, 0, "", 0, "", 0, used ?? Array.Empty<InventoryEntry>(), Array.Empty<string>());
            var order = rule == null ? null : new CustomerOrder("fixture", new[] { "Test" }, new[] { rule });
            var snap = new GameSnapshot(1, SnapshotAvailability.Ready, "", "Water", "", order, brew, stock ?? inventory, new[] { target });
            return new SearchRequest(world, RecipePricing.ForSearch(snap, v3), target, .4f, Polyline.Empty, true, rule != null,
                "fixture", allowVortex: false, optimization: OptimizationMode.CountFirst, selectedBonuses: CustomerBonuses.Defaults(order),
                compound: spec, safeOnly: safeOnly, rainbowCap: RainbowCapMode.Salted, exactSkirts: n);
        }
        RecipeStep Add(bool queue = false, string id = skirt) => new(id, id, 1, "", null, queueOnly: queue);
        RecipeStep Stir(float d) => new("", "", 0, "", null, RecipeAction.Stir, travelDistance: d, stirToEnd: false);
        RecipeStep Salt(string id, int grains) => new(id, id, 0, "", null, RecipeAction.Salt, amount: grains);
        RecipeStep Collect(string id = "Test", int tier = 3) => new("effect:" + id, "", 0, "", null, RecipeAction.Collect, amount: tier);
        bool Replay(SearchRequest r, params RecipeStep[] steps) => RecipeReplay.Run(r, new RecipePlan(1, r.Target.Id, steps, "")).Success;

        // The optimizer uses a shifted view of the first grind and a
        // full second throw. Verify both sides of a non-vertex seam.
        var loop = new Polyline(new Point2[] { default, new(1,0), new(1,1), new(0,1), default });
        var view = new ReachabilitySearch.SkirtArc(loop,2.25f,.625f);
        var joined = loop.Prefix(2.25f).Append(loop).TailRelative(.625f);
        check(view.Length==joined.Length && new[]{0f,.375f,1.6249f,1.625f,1.6251f,3.5f,view.Length}
            .All(x=>view.AtDistance(x).DistanceTo(joined.AtDistance(x))<.00001f),
            "chord view agrees with explicit grind, queued throw and early return");
        var measured = new List<RecipeStep> { new(skirt,skirt,0,"",end,RecipeAction.Stir,
            travelDistance:MathF.BitIncrement(.375f),stirToEnd:false,expectedRemainingPathLength:.625f) };
        ReachabilitySearch.KeepSkirtCommands(new[] { Stir(.375f) },measured);
        check(measured[0].TravelDistance==.375f && measured[0].ExpectedPosition?.X==1 &&
            measured[0].ExpectedRemainingPathLength==.625f, "replay keeps stir input and rebinds readings");
        var reset = new RecipeStep("base:Water","",0,"",default(Point2),RecipeAction.Pour,travelDistance:1);
        var upright = new RecipeStep("base:Water","",0,"",default(Point2),RecipeAction.Pour);
        var drain = new RecipeStep("","",0,"",null,RecipeAction.Stir,travelDistance:2);
        check(Replay(Ask(2,-2),Salt(sun,180),Add(true),Add(true),upright,drain,Collect()) &&
            !Replay(Ask(2,-2),Salt(sun,180),Add(true),upright,Add(true),drain,Collect()),
            "a stationary pour rotates the entire queued stack and leaves later throws upright");
        check(Replay(Ask(2,1),Add(),reset,Add(),Collect()) && !Replay(Ask(2,1),Add(),reset,Add(true),Collect()),
            "lower-quota seed needs two actual throws and motion on the last one");

        var normal = Ask(0);
        var exact = Ask(2);
        var aim = new RecipeStep("vortex:7","",0,"",new Point2(.85f,0),RecipeAction.VortexArc,travelDistance:.3f);
        var at = new RecipeStep("vortex:7","",0,"",end,RecipeAction.VortexArc,travelDistance:.299f);
        var turn = RecipeReplay.BindCommands(new[] { aim }, new[] { at }).Single();
        check(turn.ExpectedPosition?.X==.85f && turn.ExpectedLanding?.X==1 && turn.TravelDistance==.3f &&
            aim.ExpectedLanding?.X==.85f && turn.PositionTolerance==aim.PositionTolerance,
            "arc aiming input and measured landing are separate, without relaxing drift tolerance");
        var frozen = GrindRobustness.Exact(new SearchCandidate(
            new RecipePlan(1,exact.Target.Id,new[]{turn},"",3),end,0,1),exact).Plan.Steps.Single();
        check(frozen.ExpectedLanding?.X==1 && frozen.ExpectedPosition?.X==.85f,
            "freezing grind controls retains the arc endpoint and its original marker");
        var freeArc = new RecipeStep("vortex:7","",0,"",null,RecipeAction.VortexArc,travelDistance:.3f);
        var free = RecipeReplay.BindCommands(new[] { freeArc },new[] { at }).Single();
        check(!free.ExpectedPosition.HasValue && free.ExpectedLanding?.X==1,
            "binding an odometer-driven arc does not introduce a marker");
        var pair = new[] { Add(), Add(), Collect() };
        SearchCandidate Capture(float offset, float hp, int salt, int tier = 2)
        {
            var point = new Point2(2 + offset, 0);
            var acquire = new RecipeStep("effect:Test", "", 0, "", point, RecipeAction.Collect, amount: tier);
            var steps = new[] { Add(), Add(), Salt(sun, salt), acquire };
            return new SearchCandidate(new RecipePlan(1, exact.Target.Id, steps, "", tier, hp,
                saltGrains: salt, goalTier: tier), point, 0, 0);
        }
        var fragile = Capture(.12f, .0049f, 25);
        var padded = Capture(.12f, .005f, 27);
        check(!SkirtClearance.Buffered(exact, fragile.Plan) && SkirtClearance.Buffered(exact, padded.Plan) &&
            SkirtClearance.Prefer(exact, padded, fragile), "two grains can buy a half-percent health reserve");
        var report = exact.ForDisplay(new[] { fragile, padded }).ToArray();
        var selected = PlanAlternative.Select(report.Reverse().ToArray(), exact);
        check(report.Length == 2 && report[0].Plan.SaltGrains == 27 && report[1].Plan.SaltGrains == 25 &&
            selected.Count == 2 && selected[0].Plan.SaltGrains == 27 && selected[1].Plan.SaltGrains == 25 &&
            selected[0].Label == "留余量" && selected[1].Label == "省盐",
            "a cheaper preview cannot replace a padded recommendation or hide the strict minimum");
        check(PlanAlternative.Select(report, Ask(2, safeOnly: true))[0].Plan.SaltGrains == 25 &&
            PlanAlternative.Select(report, normal)[0].Plan.SaltGrains == 25,
            "safe-only and unrestricted panels retain the original ordering");
        check(!SkirtClearance.Prefer(exact, Capture(.12f, 1, 28), fragile) &&
            !SkirtClearance.Prefer(exact, padded, Capture(.12f, .01f, 25)) &&
            !SkirtClearance.Prefer(Ask(2, safeOnly: true), padded, fragile) &&
            !SkirtClearance.Prefer(Ask(3), padded, fragile) &&
            !SkirtClearance.Prefer(normal, padded, fragile), "reserve exception is limited to marginal exact-count records");
        check(!SkirtClearance.Buffered(exact, Capture(.01501f, 1, 25).Plan) &&
            !SkirtClearance.Buffered(exact, Capture(.399f, 1, 25, 1).Plan) &&
            SkirtClearance.Buffered(exact, Capture(.37f, 1, 25, 1).Plan) &&
            !SkirtClearance.Buffered(exact, new RecipePlan(1, exact.Target.Id, new[] { Add(), Add() }, "")),
            "allow clearance below tier III and inside the tier I contact boundary");
        check(normal.Snapshot.Inventory.Count == inventory.Length && normal.Optimization == OptimizationMode.CountFirst &&
            normal.Revision == "fixture" && normal.RainbowCap == RainbowCapMode.Salted, "normal mode keeps stock and preferences");
        check(exact.Snapshot.Inventory.Count == 3 && exact.Snapshot.Inventory[0].Count == 2 &&
            exact.Snapshot.Inventory.All(i => i.BasePrice == 1) && exact.PricingSnapshot.Inventory[0].Count == 80 &&
            exact.Revision != Ask(3).Revision, "exact mode caps available stock without changing prices or live inventory");
        check(new SearchOptions().ForSkirts(Ask(64)).MaxIngredients == 64, "raise default ingredient budget for exact query");
        check(new BeamSearch().Search(Ask(3, stock: new[] { Item(skirt, 2) })).Status == SolverStatus.KnownImpossible,
            "insufficient inventory cannot silently lower quota");
        check(Ask(2, used: new[] { Item(skirt, 3) }).SkirtViolation != null &&
            Ask(2, used: new[] { Item("Waterbloom", 1) }).SkirtViolation != null &&
            Ask(2, used: new[] { Item("Life Salt", 1) }).SkirtViolation != null, "mixed pot or exceeded quota");
        var resumed = Ask(3, used: new[] { Item(skirt, 1), Item(sun, 4) });
        check(resumed.RemainingSkirts == 2 && Replay(resumed, pair), "existing skirts count toward total");
        check(Replay(exact, pair) && !Replay(Ask(1), pair) && !Replay(Ask(3), pair), "exact count at same physical endpoint");
        check(!Replay(exact, Add(), Add(id: "Waterbloom"), Collect()) && !Replay(exact, Add(), Add(), Salt("Life Salt", 1), Collect()),
            "no other herbs or auxiliary salts");
        check(!exact.AcceptsSkirts(new[] { Add(), Add(), Salt(moon, 801) }) &&
            !exact.AcceptsSkirts(new[] { Add(), Add(), Salt(sun, 600), Salt(sun, 301) }), "independent cumulative salt stocks");
        check(!Replay(Ask(2, 1), Add(), Add(true), Collect()), "no empty final throw");
        check(!Replay(Ask(2, 1), Add(true), Add(true), Stir(1), Collect()), "only first of two queued paths stirred");
        bool AcrossBoundary(float x, float second) => Replay(Ask(2, x), Add(true), Add(true), Stir(.4f),
            Salt(moon, 10), Salt(sun, 10), Stir(second), Collect());
        check(!AcrossBoundary(1, .6f) && AcrossBoundary(1.1f, .7f), "actual last-path usage after split stir and rotations");
        check(Replay(Ask(2, 1.1f), Add(true), Stir(.5f), Add(true), Stir(.6f), Collect()), "last path may be partially used");
        var goals = new CompoundSpec(new[] { new EffectGoal(Target(1), 3, .4f), new EffectGoal(Target(2, "Second", 1.5f), 2, .4f) });
        var both = new[] { Add(), Collect(), Add(), Collect("Second", 2) };
        check(Replay(Ask(2, 1, spec: goals), both) && !Replay(Ask(3, 1, spec: goals), both), "quota applies at final compound pickup only");
        var bonus = new RequirementSnapshot("QuestRequirementNoRepeatIngredients", "", false, true, "", 1);
        check(CustomerBonuses.Apply(Ask(2, rule: bonus)).SkirtViolation != null, "selected order bonus cannot be bypassed");

        var selection = new MaterialSelection();
        selection.Set(skirt, false);
        selection.Set(moon, false);
        selection.SkirtsOnly = true;
        check(selection.Filter(normal.Snapshot).Inventory.Select(i => i.Id).SequenceEqual(new[] { skirt, sun, moon }),
            "skirt mode temporarily overrides manual selection");
        selection.SkirtsOnly = false;
        check(!selection.Enabled(skirt, false) && !selection.Enabled(moon, true) && selection.Enabled("Waterbloom", false),
            "restore manual selection on exit");
        foreach (var v3 in new[] { false, true })
        {
            var r = Ask(2, v3: v3);
            SearchCandidate Offer(string id, int grains)
            {
                var steps = new[] { Add(), Add(), Salt(id, grains), Collect() };
                var plan = new RecipePlan(1, r.Target.Id, steps, "", materialCost: new MaterialCostLedger(r.Snapshot).Estimate(steps));
                return r.ForDisplay(new SearchCandidate(plan, default, 0, 1));
            }
            var fewer = Offer(moon, 9);
            var cheaper = Offer(sun, 10);
            check(fewer.Plan.MaterialCost!.Added > cheaper.Plan.MaterialCost!.Added &&
                CandidateVerification.Compare(fewer, cheaper) < 0 && CandidateVerification.PrimaryCost(fewer.Plan) == 9 &&
                CandidateVerification.Compare(fewer, Offer(sun, 9)) == 0, "rank only grains, including price ties, V3=" + v3);
            check(PlanAlternative.Select(new[] { cheaper, fewer }).First().Candidate == fewer &&
                CandidateVerification.Frontier(new[] { cheaper, fewer }, _ => 3, _ => true).Single() == fewer,
                "verified frontier and displayed alternatives agree, V3=" + v3);
        }

        var longRoute = new List<RecipeStep> { Add(true) };
        for (int k = 0; k < 600; k++) { longRoute.Add(Salt(moon, 1)); longRoute.Add(Salt(sun, 1)); }
        longRoute.Add(Stir(1));
        longRoute.Add(Collect());
        check(Replay(Ask(1, 1), longRoute.ToArray()), "1203 ordered steps can pass full physical replay");
        {
            // Exercise the same immutable path under different controls,
            // cadence and contact conditions. Every repeat must count the
            // original contacts and preserve the cancellation checkpoints.
            var probeWorld = new WorldSnapshot(
                new MapGeometry(3, new Bounds2(-8, -8, 8, 8), new[] { ZoneShape.Circle(ZoneKind.Strong, new Point2(.2f, 0), .08f) }),
                new PhysicsSettings(.04f, default, coldStirArc: .008f, useTriggerUpdates: true),
                world.Tiers, new[] { Herb(skirt) }, default, 0, 5, world.Salts);
            var basis = Ask(1, 1);
            var r = new SearchRequest(probeWorld, basis.PricingSnapshot, basis.Target, .4f, Polyline.Empty,
                true, false, "replay-cache", exactSkirts: 1);
            var s = new[] { Add(true), Salt(moon, 7), Salt(sun, 7), Stir(.4f), Salt(moon, 3), Salt(sun, 3), Stir(.6f), Collect() };
            var sim = new BrewingSimulator(probeWorld.Map, probeWorld.Physics);
            int ticks = 0;
            Action checkpoint = () => ticks++;
            var cache = new RecipeReplay.ReplayCache(s.Length, checkpoint);
            (RecipeReplayResult result, int ticks, int contacts) Run(BrewingSimulator worker, RecipeReplay.ReplayCache? saved)
            {
                ticks = 0;
                var contacts = worker.StrongIntervals;
                var value = RecipeReplay.RunObserved(r, new RecipePlan(1, r.Target.Id, s, ""), simulator: worker,
                    checkpoint: checkpoint, cache: saved, unchanged: s.Length, correctFinalPour: false);
                return (value, ticks, worker.StrongIntervals - contacts);
            }
            var expected = Run(sim, null);
            check(expected.result.Success && expected.contacts > 0 && expected.ticks > s.Length &&
                Run(sim, cache).Equals(expected) && Run(sim, cache).Equals(expected),
                "repeated cold strokes preserve coordinates, health, contact counters and checkpoints");
            var fast = sim.WithSpoonFrames(240, .35f);
            check(Run(fast, cache).Equals(Run(fast, null)), "a new frame clock gets its own physical replay");
            s[6] = Stir(.5f);
            var shortened = Run(sim, cache);
            check(!shortened.result.Success && shortened.Equals(Run(sim, null)), "a changed stir cannot use the prior endpoint");
            s[6] = Stir(.6f);
            s[4] = Salt(moon, 27);
            var rotated = Run(sim, cache);
            check(!rotated.result.Success && rotated.Equals(Run(sim, null)), "a changed salt dose rotates the actual remaining path");
            check(Run(sim, new RecipeReplay.ReplayCache(1, checkpoint)).Equals(rotated),
                "exceeding the bounded replay cache falls back to normal simulation");
        }
        var one = Ask(1, 1, rotation: 5);
        check(one.SkirtFloor(3).Grains == 5 && one.SkirtFloor(1).Grains == 0,
            "an upright start needs the tier III turn, not a tier I alignment");
        var tooShort = new CooperativeSearchEngine().Search(Ask(1, 3),new SearchOptions(1, workers: 1));
        check(tooShort.Status==SolverStatus.KnownImpossible && tooShort.Expanded==0,
            "reject a quota below even the obstacle-free travel bound before expansion");
        var turns = new[] { Add(), Salt(moon, 5), Collect() };
        var stale = new RecipePlan(1, one.Target.Id, turns, "", materialCost: new MaterialCostLedger(one.Snapshot).Estimate(turns));
        var pool = new SharedParetoPool();
        check(!pool.Publish(one, new SearchCandidate(stale, end, 5, 1)) && pool.At(1) == null,
            "an omitted salt total cannot masquerade as a verified zero-salt incumbent");
        var solver = new CooperativeSearchEngine();
        var result = solver.Search(one, new SearchOptions(1.2, workers: 1));
        check(result.Candidates.Any(c => c.Plan is { IngredientCount: 1, RankBySalt: true, SaltGrains: 5 } &&
            RecipeReplay.Run(one, c.Plan).Success && Math.Abs(c.Plan.MaterialCost!.Added - (25 + 5 * .23 / 4)) < .00001),
            "published single-effect result has real V3 price and correct dose");
        var next = solver.Continue(new SearchOptions(.4, workers: 1));
        check(next.Candidates.Count > 0 && next.Candidates[0].Plan is { RankBySalt: true, SaltGrains: 5 },
            "continuation retains the best verified dose");

        // Use the synthetic map for real worker jobs. Simulate the two inputs
        // only available to the plugin: a library hit and native rejection.
        using var session = new SearchSession(useRouteLibrary: true);
        var options = new SearchOptions(.5, workers: 1);
        CompletedSearch Finish()
        {
            CompletedSearch? done = null;
            if (!SpinWait.SpinUntil(() => (done = session.Poll()) != null, 5000))
                throw new TimeoutException("skirt session");
            return done!;
        }
        bool RejectAsLibraryHit(CompletedSearch solved)
        {
            var r = solved.Outcome;
            return session.RejectSkirtLibrary(new CompletedSearch(solved.Request, new SearchOutcome(r.Status,
                r.Detail, r.Candidates, r.Expanded, r.Depth, r.Seconds, new SearchDiagnostics { LibraryAccepted = 1 })));
        }
        session.Start(one, options);
        var warm = Finish();
        check(!session.RejectSkirtLibrary(warm), "ordinary search miss does not discard its frontier");
        session.SetDeadline(0);
        check(RejectAsLibraryHit(warm) && session.DeadlineReached && !session.TryContinue(exact, options),
            "rejected library bound is removed without extending the deadline or allowing a changed quota");
        session.SetDeadline(15);
        check(session.TryContinue(one, options), "a later click can restart the rejected query");
        var cold = Finish();
        check(cold.Outcome.Candidates.Any(c => c.Plan.SaltGrains == 5 && RecipeReplay.Run(one, c.Plan).Success) &&
            !RejectAsLibraryHit(cold), "restarted worker has no library and verifies a new route");
        check(session.TryContinue(one, options) && !RejectAsLibraryHit(Finish()),
            "further segments continue the fresh worker without re-enabling the library");
        session.Start(one, options);
        check(RejectAsLibraryHit(Finish()), "new independent query enables the library again");
        session.Start(Ask(0, 1, stock: new[] { Item(skirt, 1) }), options);
        var ordinary = Finish();
        check(ordinary.Outcome.Candidates.Count > 0 && !RejectAsLibraryHit(ordinary),
            "ordinary mode is unaffected by skirt library fallback");
    }
}
