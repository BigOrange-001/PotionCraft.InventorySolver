global using PotionCraftInventorySolver.Core.Geometry;
global using PotionCraftInventorySolver.Core.Model;
global using PotionCraftInventorySolver.Core.Planning;
global using PotionCraftInventorySolver.Core.Simulation;
global using System.Text.Json;
using System.Diagnostics;
using System.Security.Cryptography;
using J = System.Text.Json.JsonElement;

if (args.FirstOrDefault()=="--five")
{
    Environment.ExitCode=FiveSearch.Run(args);
    return;
}

bool corridor=args.Length==5 && args[4]=="--corridor";
bool migrate=corridor || args.Length==5 && args[4]=="--migrate";
bool negotiate=migrate || args.Length==5 && args[4]=="--negotiate";
bool transverse=negotiate || args.Length==5 && args[4]=="--transverse";
bool jointMotion=transverse || args.Length==5 && args[4]=="--joint-motion";
bool backCost=jointMotion || args.Length==5 && args[4]=="--back-cost";
bool regionOnly=backCost || args.Length==5 && args[4]=="--regions-only";
if (args.Length != 4 && !regionOnly) throw new ArgumentException("FixedChain <fixtures> <empty-output> <seconds> <workers> [--regions-only|--back-cost|--joint-motion|--transverse|--negotiate|--migrate|--corridor]");
var dir = args[0];
var output = args[1];
var seconds = int.Parse(args[2]);
var workers = int.Parse(args[3]);
if (seconds < 1 || workers < 1) throw new ArgumentOutOfRangeException();
Directory.CreateDirectory(output);
if (Directory.EnumerateFileSystemEntries(output).Any()) throw new IOException("Use a fresh output directory");
var clock = Stopwatch.StartNew();
var input = JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(dir,"start.json")));
var tier = input.GetProperty("tier").GetInt32();
var floor = input.GetProperty("floor").GetSingle();
var chain = input.TryGetProperty("chain",out var ids) ? ids.EnumerateArray().Select(x=>x.GetString()!).ToArray() : null;
var pair=input.TryGetProperty("targets",out var pairIds);
if(negotiate && !pair)throw new ArgumentException("Negotiation needs two open goals");
if(regionOnly && chain!=null) throw new ArgumentException("Region search chooses ingredients from inventory");
if (pair && (chain!=null || input.TryGetProperty("target",out _))) throw new InvalidDataException("Open targets only");
if (chain==null && input.EnumerateObject().Any(p=>p.Name is not ("map" or "at" or "angle" or "hp" or "collected" or "tail" or "tier" or "floor" or "target" or "targets")))
    throw new InvalidDataException("Unexpected field in open search");
var map = input.TryGetProperty("map",out var m) ? m.GetString()! : "Water";
var targets=pair?pairIds.EnumerateArray().Select(x=>x.GetString()!).OrderBy(x=>x,StringComparer.Ordinal).ToArray():
    new[]{input.GetProperty("target").GetString()!};
if (pair && (targets.Length!=2 || targets.Distinct().Count()!=2)) throw new InvalidDataException("Expected two distinct goals");
var loaded = WorldData.Load(dir,map,targets[0],tier,"full",OptimizationMode.CostFirst,true);
var world = loaded.World;
Point2 Point(J p) => new(p[0].GetSingle(),p[1].GetSingle());
var tail = new Polyline(input.GetProperty("tail").EnumerateArray().Select(Point));
var start = new BrewSnapshot(Point(input.GetProperty("at")),input.GetProperty("angle").GetSingle(),
    input.GetProperty("hp").GetSingle(),0,tail.Length>0?1:0,"",0,"",0,[],
    input.GetProperty("collected").EnumerateArray().Select(x=>x.GetString()!),new BrewMotion(0));
if (!(floor>=0 && floor<=start.Health && start.Health<=1) || tail.Points[0].Length>1e-5f)
    throw new InvalidDataException("Invalid floor, initial health or relative path");
var snapshot = new GameSnapshot(1,SnapshotAvailability.Ready,"",map,map,null,start,loaded.Snapshot.Inventory,loaded.Snapshot.Targets);
var goal = new EffectGoal(loaded.Target,tier,loaded.ContactRadius);
var request = new SearchRequest(world,snapshot,loaded.Target,loaded.ContactRadius,tail,true,true,"chain",
    maxTargetTier:tier,compound:new CompoundSpec([goal]),safeOnly:true,rainbowCap:loaded.RainbowCap);
var files = new[]{"start.json","common.json",map+".json"};
var hashes = files.ToDictionary(f=>f,f=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(dir,f)))));
void Save(string file,object value) => File.WriteAllText(Path.Combine(output,file+".json"),
    JsonSerializer.Serialize(value,new JsonSerializerOptions{WriteIndented=true}));
void Log(object value)
{
    var line = JsonSerializer.Serialize(value);
    File.AppendAllText(Path.Combine(output,"events.jsonl"),line+Environment.NewLine);
    Console.WriteLine(line);
}
Log(new {seconds,workers,chain,targets,fixedOrder=false,regionOnly,backCost,jointMotion,transverse,negotiate,migrate,corridor,tail=tail.Length,start.Position,goal=loaded.Target.Position,tier,floor,hashes});
if(pair)
{
    var next=WorldData.Load(dir,map,targets[1],tier,"full",OptimizationMode.CostFirst,true);
    var search=new PairSearch(request,[goal,new EffectGoal(next.Target,tier,next.ContactRadius)],floor,
        clock,seconds,workers,Save,Log,regionOnly,backCost,jointMotion,transverse,negotiate,migrate,corridor);
    if(!search.Run()) Environment.ExitCode=2;
    return;
}
var check = new Acceptance(request,chain,tier,floor,clock,seconds,Save,Log);
check.JointMotion=jointMotion;
check.Transverse=transverse;
var field = ObstaclePotential.Build(world.Map,world.Physics,start.Position,loaded.Target.Position,
    world.BasePosition,world.Map.SpatialIndex,false,()=>{},()=>check.Expired,discountPour:true);
var lanes = Enumerable.Range(0,workers).Select(i=>new ChainSearch(check,field,i)).ToArray();
if(regionOnly)
{
    check.Terrain=new RecoveryPotential(world,loaded.Target.Position,floor,()=>check.Expired);
    var stock=new MaterialChainPlanner(request,field).Stock;
    if(backCost)
        check.Future=new IngredientCostField(request,stock,check.Prices,floor,()=>check.Expired);
    Log(new {elapsed=clock.Elapsed.TotalSeconds,stock=stock.Count,reverse=check.Future?.Describe()});
}
else if (chain==null)
{
    var pool=check.Pool=new MacroPool(check,field,lanes[0].OpeningTips());
    Log(new {elapsed=clock.Elapsed.TotalSeconds,pool.Stock,pool.Count,pool.Depths});
}
object? MotionStats()=>jointMotion?new {
    bridges=transverse?new {
        batches=lanes.Sum(l=>l.Batches),pairs=lanes.Sum(l=>l.Pairs),triples=lanes.Sum(l=>l.Triples),
        links=lanes.Sum(l=>l.Links),joins=lanes.Sum(l=>l.Joins),splices=check.Splices
    }:null,
    queues=lanes.Sum(l=>l.Queues),multi=lanes.Sum(l=>l.Multi),longest=lanes.Max(l=>l.Longest),
    sweeps=lanes.Sum(l=>l.Sweeps),transfers=lanes.Sum(l=>l.Transfers),
    wetArcs=lanes.Sum(l=>l.WetArcs),repeated=lanes.Sum(l=>l.Repeated),
    longestCycle=lanes.Max(l=>l.LongestCycle),maxDraws=lanes.Max(l=>l.MaxDraws),
    restarts=lanes.Sum(l=>l.JointRestarts),archive=lanes[0].ArchiveSummary()
}:null;
var tasks = lanes.Select(l=>Task.Factory.StartNew(regionOnly?l.RunRegions:l.Run,TaskCreationOptions.LongRunning)).ToArray();
while (!Task.WaitAll(tasks,15000))
{
    lock(check) Log(new {elapsed=clock.Elapsed.TotalSeconds,attempts=lanes.Sum(l=>l.Attempts),
        moves=lanes.Sum(l=>l.Moves),closest=lanes.Min(l=>l.Closest),check.Replayed,check.Validated,check.BestSalt,check.BestCost,tried=check.Pool?.Tried,
        restarts=lanes.Sum(l=>l.Restarts),repriced=lanes.Sum(l=>l.Repriced),motion=MotionStats()});
}
clock.Stop();
var stats = new {elapsed=clock.Elapsed.TotalSeconds,attempts=lanes.Sum(l=>l.Attempts),moves=lanes.Sum(l=>l.Moves),
    restarts=lanes.Sum(l=>l.Restarts),advised=lanes.Sum(l=>l.Advised),proposedThrows=lanes.Sum(l=>l.ProposedThrows),
    repriced=lanes.Sum(l=>l.Repriced),interrupted=lanes.Sum(l=>l.Interrupted),resumed=lanes.Sum(l=>l.Resumed),
    draws=lanes.Sum(l=>l.Draws),twoDraws=lanes.Sum(l=>l.TwoDraws),gateTails=lanes.Sum(l=>l.ContinuedThroughGate),
    closest=lanes.Min(l=>l.Closest),check.Replayed,check.Validated,check.BestSalt,check.BestCost,check.First,check.Failures,motion=MotionStats()};
Log(stats);
Save("summary",stats);
if (check.Pool!=null) Save("macro",check.Pool.Summary());
if (!check.Audit()) Environment.ExitCode = 2;

sealed class Acceptance(SearchRequest request,string[]? chain,int tier,float floor,Stopwatch clock,int seconds,
    Action<string,object> save,Action<object> log)
{
    public SearchRequest Request => request;
    public string[]? Chain => chain;
    public MacroPool? Pool;
    public Action<RecipePlan,float>? Offer;
    public RecipePlan? Prefix;
    public Acceptance? Joint;
    public RecoveryPotential? Terrain;
    public IngredientCostField? Future;
    public bool JointMotion;
    public bool Transverse,Negotiate;
    public ChainSearch.Exchange? Exchange;
    public ChainSearch.Corridors? Corridor;
    public Action<RecipePlan>? Updated;
    public volatile ChainSearch.Quote[] Demands=[];
    public float Closest=float.MaxValue;
    // With a shared continuation, each node carries its entire prefix and
    // ledger. A legacy per-transfer solver only carries the suffix.
    public bool Shared=>Joint!=null && Prefix==null;
    public double Room => Joint==null?BestCost:Joint.BestCost-(Prefix?.MaterialCost?.Added??0);
    public double BestCost=>best?.MaterialCost?.Added??double.MaxValue;
    public readonly MaterialCostLedger Prices=new(request.Snapshot);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string,double> qualified=new();
    public double Limit(string key,bool diverse)
    {
        if (Joint!=null) return Room;
        var ceiling=BestCost;
        if (diverse && Pool!=null && best!=null)
            ceiling*=1.5;
        return qualified.TryGetValue(key,out var known)?Math.Min(ceiling,known):ceiling;
    }
    public float Floor => floor;
    public int Tier => tier;
    public bool Expired => clock.Elapsed.TotalSeconds >= seconds;
    public volatile int BestSalt=int.MaxValue;
    public int Replayed,Validated,Splices;
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string,int> ByFirst=new();
    public double? First;
    public Dictionary<string,int> Failures=new();
    private volatile RecipePlan? best;
    public double Elapsed => clock.Elapsed.TotalSeconds;
    public double Progress => Elapsed/seconds;
    public RecipePlan? Best => Shared ? Joint!.Best : best;
    private float bestHp;

    RecipePlan Plan(IEnumerable<RecipeStep> steps,int salt) => new(1,request.Target.Id,steps,"",tier,
        saltGrains:salt,usesVortex:steps.Any(s=>s.Action==RecipeAction.Vortex),goalTier:tier,
        materialCost:Prices.Estimate(steps));

    static bool Passed(J report,float limit) => report.GetProperty("Success").GetBoolean() &&
        !report.GetProperty("errors").EnumerateObject().Any() && report.GetProperty("minHealth").GetSingle()>=limit;

    public void Try(RecipeStep[] steps,int lane,string source="polish")
    {
        if(Joint!=null)
        {
            if(Shared)
            {
                if(!Expired)Joint.Try(steps,lane,source);
                return;
            }
            if(!Expired && Prices.Estimate(steps).Added<=Room+1e-5)
                Joint.Try(Prefix!.Steps.Concat(steps).ToArray(),lane,source);
            return;
        }
        if(request.Compound!.Goals.Count>1)
        {
            var collected=steps.Where(s=>s.Action==RecipeAction.Collect).ToArray();
            if(collected.Length!=request.Compound.Goals.Count ||
                collected.Select(s=>s.IngredientId).Distinct().Count()!=collected.Length ||
                collected.Any(s=>request.Compound.Find(s.IngredientId)?.Tier!=s.Amount))return;
        }
        var salt=steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
        var materials=steps.Where(s=>s.Action==RecipeAction.Ingredient).Select(s=>s.IngredientId).ToArray();
        if (chain!=null && !materials.SequenceEqual(chain))
            throw new InvalidDataException("Unexpected chain");
        var key=request.Compound!.Goals.Count==1?string.Join("/",materials):
            string.Join("/",steps.Where(s=>s.Action is RecipeAction.Collect or RecipeAction.Ingredient).Select(s=>s.IngredientId));
        var input=Plan(steps,salt);
        var cost=input.MaterialCost!.Added;
        if (Expired || !input.MaterialCost.Complete || cost>Limit(key,true)+1e-5) return;
        Interlocked.Increment(ref Replayed);
        if(request.Compound.Goals.Count>1)
            ByFirst.AddOrUpdate(steps.First(s=>s.Action==RecipeAction.Collect).IngredientId,1,(_,n)=>n+1);
        List<RecipeStep> trace=[];
        var replay=RecipeReplay.Run(request,input,trace:trace,correctFinalPour:false);
        if (!replay.Success || replay.Tier!=tier || replay.MinimumHealth<floor)
        {
            lock(this) {
                var reason=replay.Success?"floor":replay.Failure;
                Failures[reason]=Failures.GetValueOrDefault(reason)+1;
            }
            return;
        }
        if (Expired || cost>Limit(key,true)+1e-5) return;
        if (qualified.TryGetValue(key,out var same) && cost>=same-1e-5 && (cost>BestCost+1e-5 || replay.MinimumHealth<bestHp)) return;
        var plan=Plan(trace,salt);
        var sim=new BrewingSimulator(request.World.Map,request.World.Physics,allowVortex:true,useAtlas:false);
        foreach (var fps in new[]{30,60,144,240})
        {
            var test=RecipeReplay.Run(request,plan,simulator:sim.WithSpoonFrames(fps,.35f),correctFinalPour:false);
            if (!test.Success || test.Tier!=tier || test.MinimumHealth<floor)
            {
                lock(this) Failures["cadence"]=Failures.GetValueOrDefault("cadence")+1;
                return;
            }
        }
        if (Expired || cost>Limit(key,true)+1e-5) return;
        var full=request.Compound.Goals.Count>1 || Terrain!=null && Pool==null;
        if(full && cost>=BestCost-1e-5 && replay.MinimumHealth<=bestHp) return;
        var report=JsonSerializer.SerializeToElement(Stress.Evaluate(request,plan,tier,true,full?96:32));
        if (!Expired && Passed(report,floor) && cost<BestCost-1e-5 &&
            report.GetProperty("minHealth").GetSingle()<floor+.04f)
            report=JsonSerializer.SerializeToElement(Stress.Evaluate(request,plan,tier,true,128));
        lock(this)
        {
            if (Expired || cost>Limit(key,true)+1e-5) return;
            if (!Passed(report,floor))
            {
                Failures["stress"]=Failures.GetValueOrDefault("stress")+1;
                return;
            }
            var hp=report.GetProperty("minHealth").GetSingle();
            if (Expired) return;
            var time=clock.Elapsed.TotalSeconds;
            if (time>=seconds) return;
            var order=trace.Where(s=>s.Action==RecipeAction.Collect).Select(s=>s.IngredientId).ToArray();
            var info=new {time,lane,source,materials,order,salt,cost,hp,nominal=replay.MinimumHealth,
                steps=trace.Count,remaining=trace[^1].ExpectedRemainingPathLength,replay.Position,replay.Angle};
            if (Pool!=null && (!qualified.TryGetValue(key,out var prev) || cost<prev-1e-5))
            {
                qualified[key]=cost;
                Pool.Qualified(key,cost);
                save("candidate-"+(++saved),new{info,report});
                Offer?.Invoke(plan,hp);
            }
            if (cost>BestCost+1e-5 || (best!=null && cost>=BestCost-1e-5 &&
                (hp<bestHp || hp==bestHp && steps.Length>=best.Steps.Count))) return;
            Validated++;
            if(source=="cross-splice")Splices++;
            First??=time;
            best=plan;
            Updated?.Invoke(plan);
            bestHp=hp;
            BestSalt=salt;
            log(info);
            if (full) save("winner-"+Validated,new{info,report});
            if (Validated==1) save("first",new{info,report});
            save("best",new{info,report});
        }
    }
    int saved;
    public bool Audit()
    {
        if (best==null) return false;
        var trace=new List<object>();
        var replay=RecipeReplay.Run(request,best,correctFinalPour:false,observe:(i,p,a,h,r)=>
            trace.Add(new {step=i+1,action=best.Steps[i].Action.ToString(),p,a,h,r}));
        var report=JsonSerializer.SerializeToElement(Stress.Evaluate(request,best,tier,true,256));
        var passed=replay.Success && replay.Tier==tier && replay.MinimumHealth>=floor && Passed(report,floor);
        save("audit",new {passed,trace,report});
        log(new {passed,hp=report.GetProperty("minHealth"),checks=report.GetProperty("checks")});
        return passed;
    }
}
