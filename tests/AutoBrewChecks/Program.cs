using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Presentation;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Integrations;
using PotionCraftInventorySolver.Planning;
using PotionCraftInventorySolver.Snapshotting;
using PotionCraftInventorySolver.Replay;

// Synthetic checkpoint fixtures only. No game process, save or Unity assemblies.
var passed = 0;
RecipeStorageChecks.Run(Check);
PricingChecks.Run(Check);
WorkbenchChecks.Run(Check);
var infiltration = ReplayPreset.Catalog().Single(p => p.Title == "5效地牢潜入药剂");
Check(infiltration.Slots.Length == 5 && infiltration.IngredientCount == 15, "five-effect saved row");
var recorded = infiltration.Resolve(exit => "live/" + exit.X + "/" + exit.Y);
Check(infiltration.BaseId == "Water" && recorded.Length == 40 && infiltration.Label.Contains("263.1"), "replay metadata");
Check(recorded.Where(s => s.Action == RecipeAction.Collect).Select(s => s.IngredientId).SequenceEqual(
    new[] { "effect:Swiftness", "effect:Invisibility", "effect:MagicalVision", "effect:Dexterity", "effect:Shrinking" }), "replay effects");
Check(recorded.All(s => s.Amount == 1 && s.Action != RecipeAction.Salt) &&
    recorded.Where(s => s.Action == RecipeAction.Ingredient).GroupBy(s => s.IngredientId).Count(g => g.Count() == 1) == 15, "one each");
var spins = recorded.Where(s => s.Action is RecipeAction.Vortex or RecipeAction.VortexArc).ToArray();
Check(spins.Length == 6 && spins.Select(s => s.IngredientId).Distinct().Count() == 4 &&
    spins.All(s => s.IngredientId.StartsWith("vortex:live/")), "resolve live vortex identifiers");
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    passed++;
}
void Reject(Action action, string name)
{
    try { action(); }
    catch (InvalidOperationException) { passed++; return; }
    throw new Exception(name);
}
InventoryEntry Item(string id, int n) => new(id, id, "", n, true);
BrewSnapshot Pot(int flowers = 0, int roots = 0, string touching = "", int tier = 0,
    string mortar = "", string[]? effects = null, float x = 0, float tail = 0, bool vortex = false,
    int crystals = 0, int pending = 0, float angle = 0, float y = 0)
{
    var used = new List<InventoryEntry>();
    if (flowers > 0) used.Add(Item("Waterbloom", flowers));
    if (roots > 0) used.Add(Item("Terraria", roots));
    if (crystals > 0) used.Add(Item("Crystal", crystals));
    return new BrewSnapshot(new Point2(x, y), angle, 1, 0, 0, touching, tier, mortar, 0, used,
        effects ?? Array.Empty<string>(), new BrewMotion(tail, inVortex: vortex, pendingCrystals: pending,
            crystalTail: pending > 0 ? tail : 0));
}
GameSnapshot State(BrewSnapshot pot, int flowers, int roots) => new(1, SnapshotAvailability.Ready, "", "Water", "", null,
    pot, new[] { Item("Waterbloom", flowers), Item("Terraria", roots) }, Array.Empty<EffectTarget>());
RecipeStep Collect(string effect, int amount = 1) => new("effect:" + effect, "", 0, "", default(Point2), RecipeAction.Collect, amount: amount);
var flower = new RecipeStep("Waterbloom", "", 1, "", default(Point2), expectedRemainingPathLength: 0);
var root = new RecipeStep("Terraria", "", 0, "", default(Point2), expectedRemainingPathLength: 0);
var pour = new RecipeStep("pour", "", 0, "", default(Point2), RecipeAction.Pour, travelDistance: .4f);
var initial = State(Pot(), 4, 3);
var plan = new RecipePlan(1, "Water/WildGrowth",
    new[] { flower, root, root, flower, root, flower, flower, pour, Collect("WildGrowth") }, "", 3);
var guard = new AutoBrewGuard(plan, initial.Brew!, 0);
var ready = Pot(4, 3, "WildGrowth", 3);
var collected = Pot(4, 3, effects: Enumerable.Repeat("WildGrowth", 3).ToArray());
var stops = new[] { Pot(), Pot(1), Pot(1,1), Pot(1,2), Pot(2,2), Pot(2,3), Pot(3,3), Pot(4,3), ready, collected };
for (var i = 0; i < stops.Length; i++)
{
    var spent = stops[i].UsedComponents;
    var state = State(stops[i], 4 - (spent.FirstOrDefault(k => k.Id == "Waterbloom")?.Count ?? 0),
        3 - (spent.FirstOrDefault(k => k.Id == "Terraria")?.Count ?? 0));
    Check(PlanExecutionGuard.IsConsistent(state, initial, plan, "WildGrowth", false, out var reason)
        && reason.Length == 0, "prefix " + i);
    guard.Check(stops[i], i, i < plan.Steps.Count);
}
Check(plan.IngredientCount == 7 && plan.Steps.Count == 9, "steps vs ingredients");
Reject(() => guard.Check(Pot(1,2), 2, true), "extra consecutive root");
Reject(() => guard.Check(Pot(1,1), 3, false), "missing root");
Reject(() => guard.Check(Pot(mortar: "Waterbloom"), 0, true), "occupied mortar");
var driftLog = new List<string>();
foreach (var off in new[] { Pot(1, x: .1f), Pot(1, tail: .2f), Pot(1, angle: 2) })
{
    driftLog.Clear();
    guard.Check(off, 1, false, driftLog.Add);
    guard.Check(off, 1, true, driftLog.Add);
    Check(driftLog.Count == 1 && driftLog[0].Contains("continuing=2"), "log drift once and proceed");
}
Reject(() => guard.Check(Pot(1, x:float.NaN), 1, true), "invalid position");
Reject(() => guard.Check(Pot(1, tail:float.PositiveInfinity), 1, true), "invalid tail");
Reject(() => guard.Check(Pot(1, angle:float.NaN), 1, true), "invalid angle");
Reject(() => guard.Check(Pot(2, x:.1f), 1, false), "drift never masks a duplicate debit");

// Oil five-effect incident: after the fourth collection a swamp stroke
// settled off its marker. The expected stop here is deliberately synthetic.
var fourEffects = new[] { "AntiMagic", "FireProtection", "AcidProtection", "LightningProtection" };
var beforeStroke = Pot(effects:fourEffects, x:4.4939f, y:-26.9415f, tail:12.3326721f);
var afterStroke = Pot(effects:fourEffects, x:9.1065f, y:-28.4361f, tail:6.519862f);
var throughSwamp = new RecipeStep("", "", 0, "", new Point2(9.15f, -28.4361f), RecipeAction.Stir,
    travelDistance:5.81281f, stirToEnd:false, expectedRemainingPathLength:6.519862f);
var oilPlan = new RecipePlan(1, "Oil/FrostProtection", new[] { throughSwamp, pour, Collect("FrostProtection") }, "", 1);
var oilGuard = new AutoBrewGuard(oilPlan, beforeStroke, 0, isCompound:true);
driftLog.Clear();
oilGuard.Check(afterStroke, 1, false, driftLog.Add);
oilGuard.Check(afterStroke, 1, true, driftLog.Add);
Check(driftLog.Single().Contains("action=Stir") && driftLog[0].Contains("positionError="), "swamp stroke drift is advisory");
oilGuard.Check(Pot(touching:"FrostProtection", tier:1, effects:fourEffects), 2, true);
oilGuard.Check(Pot(effects:fourEffects.Append("FrostProtection").ToArray()), 3, false);
Reject(() => oilGuard.Check(afterStroke, 2, true), "do not heat with no live contact after drift");
Reject(() => guard.Check(Pot(4,3,"WildGrowth",2), 8, true), "lower tier");
Reject(() => guard.Check(Pot(4,3,"Healing",3), 8, true), "wrong effect");
Reject(() => guard.Check(Pot(4,3,"WildGrowth",3,vortex:true), 8, true), "vortex at collection");
Reject(() => guard.Check(ready, 9, false), "missing effect after heat");
Check(PlanExecutionGuard.IsConsistent(State(Pot(1), 2, 3), initial, plan, "WildGrowth", false, out var shortage)
    && shortage.Length > 0, "insufficient future stock");
Check(!PlanExecutionGuard.IsConsistent(State(Pot(4,3,effects:new[] { "Healing" }),0,0), initial, plan,
    "WildGrowth",false,out _), "effect changed externally");
var pair = new RecipePlan(1, "", new[] { Collect("Healing", 2), Collect("WildGrowth", 3) }, "");
var two = new AutoBrewGuard(pair, Pot(), 0, isCompound:true);
two.Check(Pot(touching:"Healing", tier:2), 0, true);
two.Check(Pot(touching:"WildGrowth", tier:3, effects:new[] { "Healing", "Healing" }), 1, true);
Reject(() => two.Check(Pot(touching:"Healing", tier:3), 0, true), "higher tier than compound slot");

// On resuming, the plan's predicted tier still refers to the completed primary.
// The remaining secondary has its own tier even though there is only one Collect.
var existing = new[] { "Healing", "Healing", "Healing" };
var secondary = new RecipePlan(1, "Water/Healing", new[] { Collect("WildGrowth", 2) }, "", predictedTier:3);
var beforeSecondary = Pot(touching:"WildGrowth", tier:2, effects:existing);
var afterSecondary = Pot(effects:existing.Concat(new[] { "WildGrowth", "WildGrowth" }).ToArray());
var remaining = new AutoBrewGuard(secondary, beforeSecondary, 0, isCompound:true);
remaining.Check(beforeSecondary, 0, true);
remaining.Check(afterSecondary, 1, false);
Check(PlanExecutionGuard.IsConsistent(State(afterSecondary,0,0), State(beforeSecondary,0,0), secondary,
    "Healing", false, out var finishedReason) && finishedReason.Length == 0, "resume Healing III + WildGrowth II");
Reject(() => remaining.Check(Pot(touching:"WildGrowth",tier:3,effects:existing),0,true), "reject primary tier for secondary");
Reject(() => remaining.Check(Pot(effects:existing.Append("WildGrowth").ToArray()),1,false), "missing secondary slot");
var single = new RecipePlan(1, "Water/WildGrowth", new[] { Collect("WildGrowth") }, "", predictedTier:2);
var singleGuard = new AutoBrewGuard(single, Pot(), 0);
singleGuard.Check(Pot(touching:"WildGrowth",tier:2),0,true);
Reject(() => singleGuard.Check(Pot(touching:"WildGrowth",tier:1),0,true), "single effect uses forecast over default amount");

var resumed = new AutoBrewGuard(new RecipePlan(1, "", new[] { root, Collect("Healing") }, ""), Pot(1,1), 0);
resumed.Check(Pot(1,2,"Healing",3), 1, true);
Reject(() => resumed.Check(Pot(1,1), 1, false), "resume prefix reset");
Check(ProbeInput.StirInput(.25f,.25f,1,.01f,1) == 0, "queued motion prevents overstir");
Check(ProbeInput.PourInput(.001f, f => .01f + f) == 0, "ladle minimum would overshoot");
foreach (var dt in new[] { 1f / 240, 1f / 60, 1f / 15, .25f })
foreach (var heat in new[] { 1f, .45f, .000001f })
{
    var rate = ProbeInput.CoolingRate(heat, dt, false, false, false);
    Check(Math.Clamp(heat - rate * dt, 0f, 1f) == 0, "cool residual heat in a single update");
}
Check(ProbeInput.CoolingRate(1, .02f, true, false, false) == 0 &&
    ProbeInput.CoolingRate(1, .02f, false, true, false) == 0 &&
    ProbeInput.CoolingRate(1, .02f, false, false, true) == 0, "retain heat during lock, flight or vortex attraction");
Check(ProbeInput.CoolingRate(1, 0, false, false, false) == 0 &&
    ProbeInput.CoolingRate(0, .02f, false, false, false) == 0, "paused or cold pot");

// Two-key cubic approximation of the local ladle curve. Reproduce the game's
// update order, including the loss of the speed bonus on the final ticks.
static float LadleSpeed(float x) => .04f + x * (.024505f + x * (1.297375f + x * .63812f));
static (float Seconds, float Error, bool Accelerated) PourTrial(float target, float swamp, bool fast, params float[] frames)
    => TimedPour(target, swamp, fast, 10, frames);
static (float Seconds, float Error, bool Accelerated) TimedPour(float target, float swamp, bool fast, int speed, params float[] frames)
{
    var radius = target + 2.5f;
    var initialRadius = radius;
    var held = 0f;
    var elapsed = 0f;
    var boosted = false;
    for (var tick = 0; tick < 100000; tick++)
    {
        var dt = frames[tick % frames.Length];
        var left = target - (initialRadius - radius);
        var rate = ProbeInput.MotionRate(speed, left, .05f);
        var input = fast ? ProbeInput.AutoPourInput(left, dt * swamp * rate, 6, .05f, LadleSpeed)
            : ProbeInput.PourInput(left, x => LadleSpeed(x) * dt * swamp);
        if (input == 0) return (elapsed, left, boosted);
        held = input > .95f ? held + dt : 0;
        boosted |= held > 1;
        radius -= Math.Min(6, LadleSpeed(input) + Math.Max(0, held - 1)) * dt * swamp * rate;
        elapsed += dt;
    }
    throw new Exception("pour did not finish");
}
{
    static (int Frames,Point2 End) Turn(int speed,float distance, bool variable=false)
    {
        var at = new Point2(1.53f,0);
        var remaining = distance;
        int credit=0;
        float recent=0;
        for (int i=0;i<5000;i++)
        {
            float Interval(int frame) => variable ? (frame%4) switch {0=>1f/144,1=>1f/30,2=>1f/60,_=>1f/240} : VortexPulsePhysics.DefaultFrame;
            var dt=Interval(i+1);
            var heat=VortexArcControl.HeatFor(VortexSettings.Default,remaining,ProbeInput.ArcFrame(Interval(i),ref recent));
            if (heat<=0) return (i,at);
            int ticks=ProbeInput.ReadyTicks(ProbeInput.ArcTenths(speed,remaining),ref credit);
            var next=at;
            for(int k=0;k<ticks;k++) next=BrewingSimulator.VortexUpdate(VortexSettings.Default,default,next,heat,dt);
            remaining-=at.DistanceTo(next);
            at=next;
        }
        throw new Exception("vortex did not settle");
    }
    foreach (int speed in new[]{5,10,13,17,25,30})
    {
        int credit=0,grains=0,frames=0;
        while (grains<301 && frames<610)
        {
            grains+=ProbeInput.SaltBatch(speed,301-grains,ref credit);
            frames++;
        }
        Check(grains==301 && frames==(3010+speed-1)/speed,"fractional salt delivery and last partial batch");
        foreach (float swamp in new[]{.15f,1f})
        foreach (float d in new[]{.003f,.11f,1.25f,21.3f})
            Check(Math.Abs(TimedPour(d,swamp,true,speed,1f/144,1f/60,1f/30,1f/15).Error)<.0015f,
                "speed-adjusted pour respects remaining distance");
        foreach (float arc in new[]{.03f,.11f,2.6f})
            Check(Turn(speed,arc).End.DistanceTo(Turn(10,arc).End)<.002f,"speed-adjusted arc settles at the same marker");
    }
    foreach(int speed in new[]{5,10,20,30})
    {
        float MaxError(bool variable) => Enumerable.Range(1,60).Max(i=>Turn(speed,i*.043f,variable).End.DistanceTo(Turn(10,i*.043f).End));
        var fixedError=MaxError(false);
        Check(fixedError<.002f, "locked vortex arc stays within marker tolerance");
        var jitter=MaxError(true);
        Check(jitter<.003f,"unlocked vortex motion handles changing render cadence");
        Console.WriteLine($"Arc x{speed/10f:F1} fixed={fixedError:F6} jitter={jitter:F6}");
    }
    Check(Turn(30,2.6f).Frames<Turn(10,2.6f).Frames && Turn(10,2.6f).Frames<Turn(5,2.6f).Frames,
        "vortex speed affects travel time");
    Check(TimedPour(10,1,true,30,1f/60).Seconds<TimedPour(10,1,true,10,1f/60).Seconds &&
        TimedPour(10,1,true,10,1f/60).Seconds<TimedPour(10,1,true,5,1f/60).Seconds,"pour speed affects travel time");
}
foreach (var distance in new[] { 17.6355267f, 20.97609f })
{
    var old = PourTrial(distance, 1, false, 1f / 240);
    var fast = PourTrial(distance, 1, true, 1f / 240);
    Check(old.Seconds > 18 && fast.Seconds < 6 && fast.Accelerated && Math.Abs(fast.Error) < .0001f,
        "long pour accelerates, then lands at the planned radius");
    Console.WriteLine($"Pour simulation {distance:F2} units: {old.Seconds:F2}s -> {fast.Seconds:F2}s, error={fast.Error:F6}");
}
foreach (var distance in new[] { .00002f, .003f, .734966f, 1.25358868f, 12.5335741f, 20.97609f })
foreach (var swamp in new[] { .15f, 1f })
{
    var result = PourTrial(distance, swamp, true, 1f / 144, 1f / 30, 1f / 60, 1f / 15);
    Check(Math.Abs(result.Error) <= .0015f, "precise partial pour with varying frame times and swamp slowdown");
}
foreach (var hz in new[] { 30,60,90,144,240,360 })
{
    var small=PourTrial(.001f,1,true,1f/hz);
    Check(Math.Abs(small.Error)<(hz==30 ? .00035f : .000025f),
        "short pour terminates within the nearest native movement tick");
}
Check(PourTrial(20.97609f, .15f, true, 1f / 60).Seconds > 18, "a slow but valid pour can exceed the old timeout");
Check(!ProbeInput.NeedsSalt(2,2,2,2), "stop after last grain");
Reject(() => ProbeInput.NeedsSalt(2,1,2,1), "salt stock mismatch");

var exactStock = State(Pot(), 4, 3);
var opening = State(Pot(), 3, 3);
Check(PlanExecutionGuard.IsConsistent(opening, exactStock, plan, "WildGrowth", false, out var duringThrow, 0) &&
    duringThrow == "", "one debit in flight before cauldron receipt");
Check(PlanExecutionGuard.IsConsistent(opening, exactStock, plan, "WildGrowth", false, out var missing) &&
    missing.Length > 0, "no credit without native throw");
Check(PlanExecutionGuard.IsConsistent(State(Pot(1), 3, 3), exactStock, plan, "WildGrowth", false,
    out var received, 0) && received == "", "normal usage after receipt");
Check(PlanExecutionGuard.IsConsistent(State(Pot(1), 2, 3), exactStock, plan, "WildGrowth", false,
    out var doubleDebit, 0) && doubleDebit.Length > 0, "receipt cannot double-credit an extra missing copy");
Check(PlanExecutionGuard.IsConsistent(State(Pot(1,1), 3, 1), exactStock, plan, "WildGrowth", false,
    out var repeated, 2) && repeated == "", "second identical ingredient in flight");
Check(PlanExecutionGuard.IsConsistent(State(Pot(), 3, 2), exactStock, plan, "WildGrowth", false,
    out var otherLoss, 0) && otherLoss.Length > 0, "unrelated missing item still reported");
var stamp = new MaterialRevision(17, 4);
Check(!stamp.RequiresRefresh(new MaterialRevision(17, 5), true), "lazy sampling cache while throwing");
Check(stamp.RequiresRefresh(new MaterialRevision(17, 5), false), "cache refresh before next brew");
Check(stamp.RequiresRefresh(new MaterialRevision(18, 5), true), "real trajectory change during throw");

// Immediate crystal, queued crystal and resuming an existing pair of crystals.
var crystalsBefore = passed;
var origin = new Point2(0,0);
var exit = new Point2(3,0);
var exit2 = new Point2(6,0);
var crystal = new RecipeStep("Crystal", "", .4f, "", exit, isTeleportation:true, expectedRemainingPathLength:0);
var queue = new RecipeStep("Crystal", "", .4f, "", origin, isTeleportation:true, queueOnly:true, expectedRemainingPathLength:4);
var jump = new RecipeStep("", "", 0, "", exit, RecipeAction.Teleport, expectedRemainingPathLength:0);
var armed = Pot(crystals:1, pending:1, tail:4);
var landed = Pot(crystals:1, x:3, touching:"Healing", tier:3);
RecipePlan Route(params RecipeStep[] steps) => new(1, "", steps.Append(Collect("Healing")), "");
var immediate = new AutoBrewGuard(Route(crystal), Pot(), 0);
immediate.Check(landed,1,true);
driftLog.Clear();
var offExit = Pot(crystals:1,x:2,touching:"Healing",tier:3);
immediate.Check(offExit,1,false,driftLog.Add);
immediate.Check(offExit,1,true);
Check(driftLog.Count == 1, "actual effect and tier at a shifted crystal exit");
Reject(() => immediate.Check(Pot(crystals:1,x:2),1,true), "crystal drift does not waive live contact");
Reject(() => immediate.Check(armed,1,false), "crystal not fired");
var queued = new AutoBrewGuard(Route(queue, jump), Pot(), 0);
queued.Check(armed,1,true);
queued.Check(landed,2,true);
Reject(() => queued.Check(landed,1,false), "queued crystal fired too early");
Reject(() => queued.Check(Pot(crystals:2,x:3),2,false), "queued crystal charged twice");
Reject(() => new AutoBrewGuard(Route(jump),Pot(),0), "empty teleport queue");
Reject(() => new AutoBrewGuard(Route(queue,jump,jump),Pot(),0), "too many teleports");
var jump1 = new RecipeStep("", "", 0, "", exit, RecipeAction.Teleport, expectedRemainingPathLength:4);
var jump2 = new RecipeStep("", "", 0, "", exit2, RecipeAction.Teleport, expectedRemainingPathLength:0);
var doublePot = Pot(crystals:2, pending:2, tail:8);
var pairGuard = new AutoBrewGuard(Route(jump1, jump2), doublePot, 2);
pairGuard.Check(doublePot,0,true);
pairGuard.Check(Pot(crystals:2,pending:1,x:3,tail:4),1,true);
pairGuard.Check(Pot(crystals:2,x:6,touching:"Healing",tier:3),2,true);
Reject(() => pairGuard.Check(Pot(crystals:2,x:6),1,false), "consumed two crystals in one step");

var first = doublePot.Motion!;
var transfer = new CrystalTransfer(jump1, first, origin, origin, exit, 4);
var flying = new BrewMotion(4, teleporting:true, pendingCrystals:1, crystalTail:4);
Check(transfer.Observe(true,true,first,origin) == CrystalTransfer.Command.Nudge, "arm first jump");
Check(transfer.Observe(true,false,first,origin) == CrystalTransfer.Command.Wait, "no extra input before FixedUpdate");
Check(transfer.Observe(false,false,flying,origin) == CrystalTransfer.Command.Wait && transfer.InFlight, "wait for fade");
Check(transfer.Observe(false,false,armed.Motion!,exit) == CrystalTransfer.Command.Wait, "wait for settling");
Check(transfer.Observe(false,true,armed.Motion!,exit) == CrystalTransfer.Command.Landed, "leave second crystal armed");
Reject(() => transfer.Observe(true,true,first,origin), "do not rearm a consumed crystal");
Reject(() => transfer.Observe(false,true,armed.Motion!,exit2), "wrong landing");
Reject(() => transfer.Observe(false,true,new BrewMotion(4),exit), "trailing crystal lost");
Reject(() => transfer.Observe(false,true,new BrewMotion(3,pendingCrystals:1),exit), "trailing length drift");
Reject(() => new CrystalTransfer(jump1,first,exit,origin,exit,4), "wrong start");
Reject(() => new CrystalTransfer(jump1,first,origin,origin,exit2,4), "wrong endpoint before firing");
Reject(() => new CrystalTransfer(jump1,first,origin,origin,exit,3), "wrong length before firing");
var mixed = new BrewMotion(9,pendingCrystals:1,crystalTail:6);
Reject(() => new CrystalTransfer(jump,mixed,origin,origin,exit,4), "ordinary prefix still pending");
Check(ProbeInput.StirTail(mixed,true,null,3) == 6, "stop before queued crystal and subsequent herb");
Check(ProbeInput.StirTail(mixed,false,7,2) == 7, "partial stir before crystal");
Reject(() => ProbeInput.StirTail(mixed,false,5,4), "partial stir past crystal");
Check(ProbeInput.StirTail(new BrewMotion(3),true,null,3) == 0, "ordinary stir to end");
Check(ProbeInput.StirTail(new BrewMotion(3),false,null,3.1f,allowDrift:true) == 0, "use remaining ordinary curve");
Check(ProbeInput.StirTail(new BrewMotion(3),false,3.1f,1,allowDrift:true) == 2, "unreachable stop uses measured stroke");
Reject(() => ProbeInput.StirTail(new BrewMotion(3),false,null,3.1f), "diagnostic probe stays strict");
Reject(() => ProbeInput.StirTail(mixed,false,5,4,allowDrift:true), "drift cannot consume a queued crystal");
Check(ProbeInput.StirInput(.002f,0,1,.02f,1) * .02f > .001f, "native trigger threshold");
var budgetBefore = passed;
var commands = new SolverActionState(true, false, false, false, false, false);
Check(commands.CanSolve && !commands.CanExecute && commands.SolveTitle == "一键求解", "solve before a plan");
commands = new SolverActionState(true, true, false, true, true, false);
Check(commands.CanSolve && !commands.CanExecute && commands.SolveTitle == "取消求解", "cancel instead of executing during search");
Check(new SolverActionState(true, true, false, true, true, false, verifiedPreview: true).CanExecute,
    "verified first solution can be locked during improvement");
Check(!new SolverActionState(true, true, false, true, true, true, verifiedPreview: true).CanExecute,
    "no automatic takeover of already started preview");
commands = new SolverActionState(true, false, false, true, true, false);
var modes = new PanelModeState();
modes.ToggleBookmark();
Check(commands.CanExecute && modes.Mode == PanelMode.Bookmark && commands.StripExecutes,
    "verified plan supports the top strip");
modes.ToggleBookmark();
Check(commands.CanExecute && commands.SolveTitle == "重新求解" && commands.ExecuteTitle == "自动执行" &&
    modes.Mode == PanelMode.Full, "same commands in full view");
Check(!new SolverActionState(true, false, false, true, true, true).CanExecute, "replan after manual progress");
Check(!new SolverActionState(true, false, false, true, false, true).CanExecute, "finished plan cannot be replayed");
commands = new SolverActionState(false, false, true, true, true, true);
Check(!commands.CanSolve && commands.CanExecute && commands.ExecuteTitle == "停止 F10", "stop remains available while executing");
modes.ToggleBookmark();
Check(modes.Mode == PanelMode.Bookmark && commands.StripExecutes && commands.StripTitle == "停止 F10",
    "stop remains available in the strip");
modes.ToggleBookmark();
Check(modes.Mode == PanelMode.Full && commands.CanExecute, "return directly to full panel");
var finished = new SolverActionState(true, false, false, true, false, true);
Check(!finished.CanExecute && !finished.StripExecutes && finished.StripTitle == "重新求解", "folded completion");
var readyToBrew = new SolverActionState(true, false, false, true, true, false);
Check(readyToBrew.StripExecutes && readyToBrew.StripTitle == "自动执行", "start without opening the panel");
var previewAction = new SolverActionState(true, true, false, true, true, false, true);
Check(previewAction.CanExecute && !previewAction.StripExecutes && previewAction.StripTitle == "取消求解", "strip cancels running search");
Check(PanelDocking.Clamp(PanelMode.Bookmark, new Point2(30, -541), 1920, 1080).Length == 0 &&
    PanelDocking.Size(PanelMode.Bookmark).Y == 54, "fixed single line at screen top");
Check(!new SearchBudget().Options(0, 0).EnableHybridAStar && !new SearchBudget().Options(1, 5).EnableHybridAStar,
    "original search is off by default on every segment");
Check(new SearchBudget(enableHybridAStar:true).Options(1, 5).EnableHybridAStar, "retain explicit opt-in across segments");
var maximum = new SearchBudget(999, true, 9999);
Check(maximum.Seconds == 300 && maximum.MemoryMiB == 4096, "five minute ceiling");
var minimum = new SearchBudget(-1, false, 0);
Check(minimum.Seconds == 1 && minimum.MemoryMiB == 64, "budget minima");
Check(maximum.Options(0,0).MaxIngredients >= 17, "opening segment admits long inexpensive paths");
Check(maximum.ShouldAdvance(5,SolverStatus.Tier3PlanReady,false,0,true) &&
    !maximum.ShouldAdvance(300,SolverStatus.Tier3PlanReady,false,0,true) &&
    !maximum.ShouldAdvance(5,SolverStatus.Tier3PlanReady,false,0,false) &&
    !maximum.ShouldAdvance(5,SolverStatus.KnownImpossible,false,0,true) &&
    !new SearchBudget(20,enableHybridAStar:true).ShouldAdvance(5,SolverStatus.Tier3PlanReady,false,0,true),
    "resume a timed-out geometry slice without creating fake queue entries");
Check(maximum.ShouldAdvance(5,SolverStatus.Tier3PlanReady,false,12) &&
    !maximum.ShouldAdvance(300,SolverStatus.Tier3PlanReady,false,12) &&
    !maximum.ShouldAdvance(5,SolverStatus.KnownImpossible,false,12), "resume only a useful deferred frontier within time");
Check(maximum.Options(0, 0).BudgetSeconds == 5 && !maximum.Options(0, 0).Checkpoint, "initial slice");
Check(maximum.Options(1, 5).Checkpoint && maximum.Options(1, 5).MemoryMiB == 4096, "later checkpoint");
Check(maximum.Options(3, 299.7).BudgetSeconds is > 0 and < .31 && maximum.Options(3, 301).BudgetSeconds == 0, "one shared clock");
Check(!maximum.ShouldAdvance(299.884,SolverStatus.Tier3PlanReady,false,1,true) &&
    maximum.ShouldAdvance(299.5,SolverStatus.Tier3PlanReady,false,1,true) &&
    maximum.Options(3,299.5).BudgetSeconds<=.36,
    "the last slice leaves time for completion instead of starting a 116 ms search");
Check(maximum.ShouldAdvance(2, SolverStatus.BudgetExhausted, false) &&
    maximum.ShouldAdvance(2, SolverStatus.BudgetExhaustedFallback, false), "continue on incomplete results");
Check(!maximum.ShouldAdvance(300, SolverStatus.BudgetExhausted, false) &&
    !maximum.ShouldAdvance(1, SolverStatus.Tier3PlanReady, false) &&
    !maximum.ShouldAdvance(1, SolverStatus.KnownImpossible, false) &&
    !maximum.ShouldAdvance(1, SolverStatus.Cancelled, false), "end conditions");
Check(!minimum.ShouldAdvance(0, SolverStatus.BudgetExhausted, false) &&
    maximum.ShouldAdvance(1, SolverStatus.Tier3PlanReady, true), "retry only if segmented and native verification rejected");
Check(PanelDocking.HeaderHeight + PanelDocking.BodyHeight + PanelDocking.FooterHeight +
    PanelDocking.Padding * 2 + PanelDocking.Gap * 2 == PanelDocking.Size(PanelMode.Full).Y, "full height");
Check(PanelDocking.ColumnWidth(true) >= 317 && PanelDocking.ColumnWidth(false) >= 483, "column widths");
foreach (var mode in new[] { PanelMode.Full, PanelMode.Bookmark })
{
    var p = PanelDocking.Clamp(mode, new Point2(-654, -958), 1920, 1080);
    var size = PanelDocking.Size(mode);
    Check(p.X - size.X / 2 >= -948 && p.Y - size.Y >= -1068, "previous drag position " + mode);
}

// Zero time leaves a real, unexpanded seed in the economy lane. Resuming
// must retain that state and the exact revision without relying on CPU speed.
var curve = new CurveModel(new[] { new CurveKey(0, 1), new CurveKey(1, 0) });
var straight = new CubicSegment(default, new Point2(.3f, 0), new Point2(.7f, 0), new Point2(1, 0));
var map = new MapGeometry(77, new Bounds2(-12, -12, 12, 12), Array.Empty<ZoneShape>());
var world = new WorldSnapshot(map, new PhysicsSettings(.1f, default), new TierRules(curve, curve, .6f),
    new[] { new IngredientDefinition("Waterbloom", "flower", new[] { straight }, .05f, .1f) }, default, 0, 0);
var target = new EffectTarget("Water/Test", "Test", "Test", new Point2(0, 6), 0, EffectDiscovery.Known);
var fixture = new SearchRequest(world, initial, target, .5f, new Polyline(new[] { default(Point2) }), false, false, "checkpoint");
var search = new HybridAStarSearch();
var firstSlice = search.Search(fixture, new SearchOptions(0, lane: SearchLane.Economy, memoryMiB: 16));
Check(firstSlice.Diagnostics?.FrontierBytes > 0 && search.RetainedRevision == "checkpoint", "seed accounting");
var secondSlice = search.Continue(new SearchOptions(0, lane: SearchLane.Economy, memoryMiB: 16, checkpoint: true));
Check(secondSlice.Diagnostics is { CheckpointStates: > 0, ResumedSlices: 1, FrontierBytes: > 0 and <= 16777216 }, "checkpoint resumption");
// Continue the seed along a real straight-line recipe instead of only
// asserting that an empty time slice can be resumed.
var east = new EffectTarget("Water/East", "East", "East", new Point2(1, 0), 0, EffectDiscovery.Known);
var recoveryBefore = passed;
var ice = new RecipeStep("Icefruit", "", 6.66934374E-09f, "", default(Point2));
Check(GrindAssistPolicy.AtTarget(ice, 0) && GrindAssistPolicy.AtTarget(root, 0), "fresh Icefruit roundoff needs no grinding");
Check(!GrindAssistPolicy.AtTarget(ice, .01f) && !GrindAssistPolicy.AtTarget(ice, float.NaN) &&
    !GrindAssistPolicy.AtTarget(flower, 0), "do not skip real grinding or ignore an overground stack");
Check(GrindAssistPolicy.AtTarget(new RecipeStep("Icefruit", "", 1e-6f, "", null), 0) &&
    !GrindAssistPolicy.AtTarget(new RecipeStep("Icefruit", "", 1.1e-6f, "", null), 0), "same boundary as native grind assist");

// A pulse leaves the same amount of path, but the entire curve has moved.
// Only the original flower was spent. No further ingredients are in inventory.
var pulse = new RecipeStep("pulse", "", 0, "", new Point2(.5f,0), RecipeAction.VortexPulse,
    targetHeat: .52f, expectedRemainingPathLength: .6403f);
var shortStir = new RecipeStep("", "", 0, "", east.Position, RecipeAction.Stir, travelDistance: .5f,
    stirToEnd: false, expectedRemainingPathLength: .1403f);
var driftPlan = new RecipePlan(1, east.Id, new[] { flower, pulse, shortStir, Collect("East") }, "", usesVortex:true);
var driftGuard = new AutoBrewGuard(driftPlan, Pot(), 0);
var drifted = Pot(1, x:.43728f, tail:.6403f);
var prior = State(Pot(), 1, 0);
var liveTail = new Polyline(new Point2[] { default, new(.64f, 0), new(.6403f, 0) });
var liveRequest = new SearchRequest(world, State(drifted,0,0), east, .002f, liveTail, true, false, "live", allowVortex:true);
Check(driftGuard.NeedsVortexRecovery(drifted, 2) && !driftGuard.NeedsVortexRecovery(drifted, 1) &&
    !driftGuard.NeedsVortexRecovery(Pot(1,x:.5f,tail:.64f), 2), "recover only a displaced vortex boundary");
driftLog.Clear();
driftGuard.Check(drifted, 2, false, driftLog.Add);
driftGuard.Check(drifted, 2, true);
Check(driftLog.Single().Contains("continuing=3"), "continue original stroke when vortex repair is unavailable");
var recovered = VortexRecovery.Recover(liveRequest, driftPlan, 2, 1f/240, default)!.Plan;
Check(recovered.Steps.Count == 4 && recovered.Steps[0] == flower && recovered.IngredientCount == 1 &&
    recovered.Steps[1].ExpectedPosition!.Value.DistanceTo(drifted.Position) < .00001f &&
    Math.Abs(recovered.Steps[2].TravelDistance - .56272f) < .0001f &&
    Math.Abs(recovered.Steps[2].ExpectedRemainingPathLength!.Value - .07758f) < .0001f, "slide along actual remaining curve");
var fixedGuard = new AutoBrewGuard(recovered, Pot(), 0);
fixedGuard.Check(drifted, 2, false);
fixedGuard.Check(drifted, 2, true);
fixedGuard.Check(Pot(1,touching:"East",tier:3,x:1,tail:.07758f), 3, true);
Reject(() => fixedGuard.Check(Pot(1,touching:"East",tier:2,x:1,tail:.07758f), 3, true), "no downgrade after rebinding");
Check(PlanExecutionGuard.IsConsistent(liveRequest.Snapshot, prior, recovered, "East", false, out var driftReason) &&
    driftReason.Length == 0, "recovery does not charge for the first ingredient twice");
var noPath = new SearchRequest(world, State(drifted,0,0), east, .002f, Polyline.Empty, false, false, "missing", allowVortex:true);
Check(VortexRecovery.Recover(noPath, driftPlan, 2, 1f/60, default) == null, "missing path cannot be invented");
var exitStep = new RecipeStep("vortex:one", "", 0, "", east.Position, RecipeAction.Vortex);
var arrived = new RecipePlan(1, east.Id, new[] { exitStep, Collect("East") }, "", usesVortex:true);
var exitGuard = new AutoBrewGuard(arrived, Pot(), 0);
var overshoot = Pot(x:1.06272f);
Check(exitGuard.NeedsVortexRecovery(overshoot, 1) &&
    !exitGuard.NeedsVortexRecovery(Pot(touching:"East",tier:3,x:1.06272f), 1), "prefer live tier at collection");
var fromExit = new SearchRequest(world, State(overshoot,0,0), east, .002f, Polyline.Empty, true, false, "exit", allowVortex:true);
var radial = VortexRecovery.Recover(fromExit, arrived, 1, 1f/60, default)!.Plan;
Check(radial.Steps.Count == 3 && radial.Steps[1].Action == RecipeAction.Pour &&
    Math.Abs(radial.Steps[1].TravelDistance - .06272f) < .0001f, "add a short radial correction at portal exit");
var undershoot = VortexRecovery.Recover(liveRequest, arrived, 1, 1f/60, default)!.Plan;
Check(undershoot.Steps.Count == 3 && undershoot.Steps[1].Action == RecipeAction.Stir &&
    Math.Abs(undershoot.Steps[1].TravelDistance - .56272f) < .0001f, "use existing path when a pulse stops just short");
var unavailable = new RecipePlan(1, east.Id, new[] { exitStep, flower, Collect("East") }, "");
Check(VortexRecovery.Recover(fromExit, unavailable, 1, 1f/60, default) == null, "respect stock on the unspent suffix");

// Reconstruct the three missed water collections from their logged, rounded
// poses. Isolate end-angle correction by making the unused curve unavailable.
{
    CurveModel Line(float intercept, float slope, float max) => new(new[] {
        new CurveKey(0, intercept, slope, slope), new CurveKey(max, intercept + max * slope, slope, slope) });
    var tiers = new TierRules(Line(1.02f, -.36f, 1), Line(0, -1f/600f, 180), .6f);
    var field = new MapGeometry(78, new Bounds2(-45, -45, 45, 45), Array.Empty<ZoneShape>());
    var salty = new WorldSnapshot(field, world.Physics, tiers, world.Ingredients, default, 0, 1,
        new RotationSaltSettings("Sun","Sun",-.36f,"Moon","Moon",.36f));
    InventoryEntry SaltEntry(string id, int n) => new(id, id, "Salt", n, false, .1, 1, true);
    foreach (var (id, gx, gy, x, y, angle) in new[] {
        ("Slowness", 8.41f, -29.56f, 8.4096f, -29.5585f, 11.93f),
        ("StoneSkin", -.72f, -23f, -.7191f, -23.0004f, 11.91f),
        ("Strength", .74f, -16.28f, .7414f, -16.2799f, 11.93f) })
    {
        var effect = new EffectTarget("Water/" + id, id, id, new Point2(gx, gy), 0, EffectDiscovery.Known);
        var measured = Pot(x:x, y:y, angle:angle, touching:id, tier:2);
        var step = new RecipeStep("", "", 0, "", effect.Position, RecipeAction.Pour, angle, .1f);
        var intended = new RecipePlan(1, effect.Id, new[] { step, Collect(id) }, "");
        SearchRequest At(BrewSnapshot b, int stock = 1, bool allow = true, Polyline? rest = null) =>
            new(salty, new GameSnapshot(1, SnapshotAvailability.Ready, "", "Water", "", null, b,
                new[] { SaltEntry("Sun",stock), SaltEntry("Moon",stock) }, new[] { effect }), effect, .5f,
                rest ?? Polyline.Empty, true, false, "stop", allowRotationSalts:allow);
        var start = At(Pot());
        var missGuard = new AutoBrewGuard(intended, Pot(), 0);
        Check(missGuard.NeedsCollectionRecovery(measured, 1) && !missGuard.NeedsVortexRecovery(measured, 1) &&
            tiers.Tier(measured.Position.DistanceTo(effect.Position), angle, .5f) == 2, "actual II " + id);
        SearchCandidate? Fix(SearchRequest r, bool one = true, bool free = true) =>
            VortexRecovery.Recover(r, intended, 1, 1f/60, default, start, one, free);
        var repaired = Fix(At(measured))?.Plan;
        Check(repaired != null && repaired.SaltGrains == 1 && repaired.Steps.Count == 3 &&
            repaired.Steps[1].IngredientId == "Sun" && repaired.Steps[1].Amount == 1 &&
            repaired.Steps[2].Action == RecipeAction.Collect && Math.Abs(repaired.MaterialCost!.Added - .1) < .00001,
            "one Sun grain and updated ledger " + id);
        Check(Fix(At(measured), false) == null && Fix(At(measured,0)) == null && Fix(At(measured,1,false)) == null,
            "spent budget, empty stock and disabled salt " + id);
        Check(Fix(At(Pot(x:x,y:y,angle:-angle,touching:id,tier:2)))?.Plan.Steps[1].IngredientId == "Moon" &&
            Fix(At(Pot(x:x,y:y,angle:13,touching:id,tier:2),99)) == null, "opposite sign and no multi-grain rescue " + id);
        var path = new Polyline(new[] { default(Point2), effect.Position - measured.Position });
        var freePlan = Fix(At(measured,rest:path))?.Plan;
        Check(freePlan is { SaltGrains: 0 } && freePlan.Steps[1].Action == RecipeAction.Stir, "free tail first " + id);
        var candidates = VortexRecovery.Choices(At(measured,rest:path),intended,1,1f/60,default,start,true,true);
        Check(candidates.Length > 1 && candidates[0].Plan.SaltGrains == 0 &&
            candidates.All(c=>c.Plan.SaltGrains == 0 || c.Plan.Steps[1].Action == RecipeAction.Salt) &&
            candidates.Any(c=>c.Plan.SaltGrains == 1), "native verification has a fallback without charging twice " + id);
        var resume = new RecipePlan(1, effect.Id, new[] { Collect(id) }, "");
        var firstFix = VortexRecovery.Choices(At(measured),resume,0,1f/60,default,At(measured),true,true);
        Check(firstFix.Length > 0 && firstFix[0].Plan.Steps[0].Action == RecipeAction.Salt &&
            firstFix[0].Plan.Steps.Count == 2, "resumed cauldron can correct its first action " + id);
        // Both effects lie at this stop. Spending the last available grain on
        // the first must never change the tier or exhaust stock for the second.
        SearchCandidate? Pair(float rotation, bool laterSalt)
        {
            var other = new EffectTarget("Water/Next","Next","Next",effect.Position,rotation,EffectDiscovery.Known);
            var spec = new CompoundSpec(new[] { new EffectGoal(effect,3,.5f), new EffectGoal(other,2,.5f) });
            SearchRequest Two(BrewSnapshot b) => new(salty,At(b).Snapshot,effect,.5f,Polyline.Empty,
                true,false,"pair",allowRotationSalts:true,compound:spec);
            var pair = new List<RecipeStep> { step, Collect(id,3) };
            if (laterSalt) pair.Add(new RecipeStep("Sun","Sun",0,"",effect.Position,RecipeAction.Salt,amount:1));
            pair.Add(Collect("Next",2));
            return VortexRecovery.Recover(Two(measured),new RecipePlan(1,effect.Id,pair,"",3,saltGrains:laterSalt?1:0),
                1,1f/60,default,Two(Pot()),true,false);
        }
        Check(Pair(-10,false)?.Plan.SaltGrains == 1 && Pair(0,false)==null && Pair(-10,true)==null,
            "revalidate later tiers and reserved grains before turning " + id);
        var paid = new BrewSnapshot(measured.Position, angle-.36f, 1, 0, 0, id, 3, "", 0,
            new[] { SaltEntry("Sun",1) }, Array.Empty<string>(), new BrewMotion(0));
        var fixedStop = new AutoBrewGuard(repaired!, Pot(), 0);
        fixedStop.Check(measured, 1, true);
        fixedStop.Check(paid, 2, true);
        Reject(() => fixedStop.Check(measured, 2, true), "undelivered grain cannot trigger collection " + id);
        Check(AutoBrewGuard.Grains(paid) == 1 && !fixedStop.NeedsCollectionRecovery(paid, 2), "read actual grains " + id);
    }
    Check(AutoBrewGuard.SaltSummary(603,604,true).Contains("604") &&
        AutoBrewGuard.SaltSummary(603,604,true).Contains("603"), "distinguish measured and planned grains");
    Check(driftGuard.NeedsMotionRecovery(Pot(1,x:.15f),1) &&
        !driftGuard.NeedsMotionRecovery(Pot(1,x:.001f),1), "only significant non-vortex drift needs rebinding");
    Check(ProbeInput.PourAtOrigin(330,350,0,20)==1 && ProbeInput.PourAtOrigin(30,10,0,20)==1 &&
        ProbeInput.PourAtOrigin(5,10,0,20)==0 && ProbeInput.PourAtOrigin(5,355,0,20)==0 &&
        ProbeInput.PourAtOrigin(5,0,0,0)==0, "origin correction follows the turn towards base without overshooting");
    var toOrigin = new RecipeStep("base:Oil", "", 0, "", default(Point2), RecipeAction.Pour);
    var radialStop = new RecipeStep("base:Oil", "", 0, "", new Point2(.25f,0), RecipeAction.Pour);
    var fixedTravel = new RecipeStep("base:Oil", "", 0, "", new Point2(.25f,0), RecipeAction.Pour, travelDistance:.4f);
    Check(ProbeInput.PourDistance(toOrigin,.97088f,default)==.97088f &&
        ProbeInput.PourDistance(radialStop,1,default)==.75f &&
        ProbeInput.PourDistance(fixedTravel,1,default)==.4f && ProbeInput.PourDistance(fixedTravel,.2f,default)==.2f,
        "replay Oil and Wine marker-only pours without scaling an explicit partial pull");
}

// Two successive finite heats with a partial stir in between. The second
// heat is deliberately off by .005 and must be corrected at the actual fps.
var swirl = new VortexDefinition("spin", default, default, 1.3f, new Point2(-5,0));
var spinMap = new MapGeometry(78, new Bounds2(-12,-12,12,12), Array.Empty<ZoneShape>(), vortexes:new[]{swirl});
var spinWorld = new WorldSnapshot(spinMap, world.Physics, world.Tiers, world.Ingredients, default, 0, 0);
var spinSim = new BrewingSimulator(spinMap, world.Physics, allowVortex:true);
var spinPath = new Polyline(new Point2[] { default, new(2.5f,0) });
foreach (var frame in new[] { 1f/60, 1f/240 })
{
    var fromSpin = Pot(1, x:.43728f, tail:2.5f, vortex:true);
    var secondStart = fromSpin.Position + new Point2(.5f,0);
    var secondEnd = spinSim.SimulateHeatPulse(secondStart,0,1,.215f,frame).Position;
    var goal = new EffectTarget("Water/Spin","Spin","Spin",secondEnd + new Point2(2,0),0,EffectDiscovery.Known);
    // This synthetic 0.0002-radius target is intentionally frame-specific.
    var repeat = new SearchRequest(spinWorld,State(fromSpin,0,0),goal,.0002f,spinPath,true,false,"twice",allowVortex:true,safeOnly:false);
    var nextHeat = new RecipeStep("pulse","",0,"",secondEnd,RecipeAction.VortexPulse,targetHeat:.21f);
    var finish = new RecipeStep("","",0,"",goal.Position,RecipeAction.Stir,travelDistance:2);
    var twice = new RecipePlan(1,goal.Id,new[] { flower,pulse,shortStir,nextHeat,finish,Collect("Spin") },"",usesVortex:true);
    var adjusted = VortexRecovery.Recover(repeat,twice,2,frame,default)?.Plan;
    var guardedSpin = new SearchRequest(spinWorld,State(fromSpin,0,0),goal,.0002f,spinPath,true,false,"safe",allowVortex:true,safeOnly:true);
    Check(VortexRecovery.Recover(guardedSpin,twice,2,frame,default)==null,
        "safety screen rejects the cadence-specific second pulse");
    Check(adjusted != null && adjusted.Steps.Count == 6 && Math.Abs(adjusted.Steps[3].TargetHeat - .215f) < .00001f &&
        adjusted.Steps[3].ExpectedPosition!.Value.DistanceTo(secondEnd) < .0002f &&
        Math.Abs(adjusted.Steps[3].ExpectedRemainingPathLength!.Value - 2) < .0001f, "second pulse corrected at dt=" + frame);
    var reboundGuard = new AutoBrewGuard(adjusted!, Pot(), 0);
    var afterPulse = new BrewSnapshot(secondEnd, 0, 1, 0, 1, "", 0, "", 0, fromSpin.UsedComponents, Array.Empty<string>(),
        new BrewMotion(2,inVortex:true));
    reboundGuard.Check(afterPulse,4,true);
    Check(!reboundGuard.NeedsVortexRecovery(afterPulse,4), "corrected pulse does not immediately re-trigger");
}
var recoveryChecks = passed - recoveryBefore;

var reachable = new SearchRequest(world, initial, east, .5f, new Polyline(new[] { default(Point2) }), false, false, "reachable");
var brewing = new HybridAStarSearch();
brewing.Search(reachable, new SearchOptions(0, lane: SearchLane.Economy, memoryMiB: 16));
var found = brewing.Continue(new SearchOptions(1, lane: SearchLane.Economy, memoryMiB: 16, checkpoint: true));
Check(found.Candidates.Any(c => c.Plan.PredictedTier == 3 && c.Plan.IngredientCount == 1 &&
    c.Plan.Steps.Any(s => s.Action == RecipeAction.Collect)), "one ingredient solution after a checkpoint");
using (var session = new SearchSession())
{
    session.SetDeadline(0);
    session.Start(fixture, new SearchOptions(5));
    Check(session.DeadlineReached && session.Poll() == null && !session.IsRunning, "expired search cannot start");
}
int gardenBefore = passed;
Check(GardenPolicy.PlantingRadius(1.5f, true) == .5f, "garden shrinks planting radius to one third");
Check(GardenPolicy.PlantingRadius(1.5f, false) == 1.5f, "garden restores original planting radius");
foreach (var id in new[] { "WildGrowth", "StoneSkin" })
{
    Check(GardenPolicy.PureFertilizer(3, id, id, id), "pure tier III");
    Check(!GardenPolicy.PureFertilizer(4, id, id, id), "protect extra effects");
    Check(!GardenPolicy.PureFertilizer(2, id, id, null), "protect lower tier");
}
Check(!GardenPolicy.PureFertilizer(3, "WildGrowth", "StoneSkin", "WildGrowth"), "mixed potion");
Check(!GardenPolicy.PureFertilizer(3, "Healing", "Healing", "Healing"), "unrelated potion");
Check(GardenPolicy.Classify(0, 5, false, false) == FertilizerUse.Accelerate, "first phase can advance without a bonus");
Check(GardenPolicy.Classify(1, 5, false, false) == FertilizerUse.IncreaseYield, "exactly three phases left");
Check(GardenPolicy.Classify(4, 5, false, false) == FertilizerUse.IncreaseYield, "mature without bonus");
Check(GardenPolicy.Classify(4, 5, true, false) == FertilizerUse.Skip, "already fertilized");
Check(GardenPolicy.Classify(4, 5, false, true) == FertilizerUse.Skip, "no second bottle today");
Check(GardenPolicy.Classify(0, 5, false, true) == FertilizerUse.Skip, "no second dose for seedlings");
Check(GardenPolicy.Classify(0, 4, false, false) == FertilizerUse.IncreaseYield, "short-cycle seed can mature now");
Check(GardenPolicy.Classify(0, 0, false, false) == FertilizerUse.Skip, "invalid crop");
Console.WriteLine($"PASS {passed} checks including {budgetBefore - crystalsBefore} crystal/queue, {recoveryChecks} grind/vortex, {gardenBefore - budgetBefore - recoveryChecks} budget/UI and {passed - gardenBefore} garden checks.");
