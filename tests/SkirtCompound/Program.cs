using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 6) throw new ArgumentException("maps manifest.json out {seconds | --audit} jobs N[,N...] [case IDs or source directories to audit]");
var align = args[3]=="--align";
var audit = align || args[3]=="--audit";
var safeOnly = Environment.GetEnvironmentVariable("SKIRT_ALLOW_RISK")!="1";
var warm = Environment.GetEnvironmentVariable("SKIRT_USE_ROUTES")=="1";
var hints=Environment.GetEnvironmentVariable("SKIRT_HINT");
var mend = Environment.GetEnvironmentVariable("SKIRT_MEND");
var five = Environment.GetEnvironmentVariable("SKIRT_FIVE");
var repair = Environment.GetEnvironmentVariable("SKIRT_REPAIR");
int round=int.TryParse(Environment.GetEnvironmentVariable("SKIRT_ROUND"),out int which) ? which : 0;
var floorOnly = args[3]=="--floor";
var seconds = audit || floorOnly ? 1 : double.Parse(args[3]);
var jobs = int.Parse(args[4]);
var counts = args[5].Split(',').Select(int.Parse).ToArray();
if (!double.IsFinite(seconds) || seconds<=0 || jobs<1 || counts.Any(n=>n<1 || n>SearchPolicy.MaxSkirts)
    || counts.Distinct().Count()!=counts.Length) throw new ArgumentException("invalid budget, jobs or quantities");
if (audit && (args.Length<7 || args.Skip(6).Any(d=>!Directory.Exists(d)))) throw new ArgumentException("missing audit input directory");
var manifest = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(args[1]));
foreach (var file in manifest.GetProperty("maps").EnumerateObject())
{
    var data=File.ReadAllBytes(Path.Combine(args[0],file.Name+".json"));
    var sha=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
    if (!sha.Equals(file.Value.GetString(),StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("map changed since manifest extraction: "+file.Name);
}
var cases = manifest.GetProperty("cases").EnumerateObject().Select(p => (
    id:p.Name, map:p.Value.GetProperty("map").GetString()!,
    targets:p.Value.GetProperty("targets").EnumerateArray().Select(v => v.GetString()!).ToArray()))
    .Where(c => c.targets.Length > 1 && (audit || args.Length == 6 || args.Skip(6).Contains(c.id))).ToArray();
if (cases.Length == 0 || !audit && args.Skip(6).Except(cases.Select(c => c.id)).Any()) throw new ArgumentException("unknown or non-compound case");
foreach (var n in counts) Directory.CreateDirectory(Path.Combine(args[2], n.ToString()));
var maps = new Dictionary<string,(SearchRequest loaded, Dictionary<string,float> radii)>();
foreach (var group in cases.GroupBy(c => c.map))
{
    var loaded = WorldData.Load(args[0], group.Key, group.First().targets[0].Split(':')[0], 3, "full", OptimizationMode.CostFirst, true);
    var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(args[0], group.Key+".json")));
    var radii = data.GetProperty("effects").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!,
        e => e.GetProperty("radius").GetSingle() + loaded.World.Physics.Radius);
    maps[group.Key] = (loaded,radii);
}
var curve = IngredientPathProfile.For(maps.Values.First().loaded.World.Ingredients.Single(i => i.Id=="PhantomSkirt"),1);
Console.WriteLine($"PhantomSkirt {curve.Full.Length:F5} arc / {curve.Full.Points.Count} points");
foreach (var (loaded,_) in maps.Values)
{
    _ = loaded.World.SpatialIndex;
    _ = loaded.World.FieldAtlas;
}
var tasks = cases.GroupBy(c => c.map + ":" + string.Join("+",c.targets.Order())).SelectMany(g => counts.Select(n => (g,n))).ToArray();
Parallel.ForEach(tasks,new ParallelOptions { MaxDegreeOfParallelism=jobs }, item =>
{
    var (g,n)=item;
    var (id,map,targets) = g.First();
    var (loaded,radii)=maps[map];
    var raw = loaded.Snapshot;
    var stock = raw.Inventory.Where(i=>i.Id is "PhantomSkirt" or "Sun Salt" or "Moon Salt")
        .Select(i=>new InventoryEntry(i.Id,i.Name,i.Category,i.IsIngredient ? n : 100000,i.IsIngredient,i.BasePrice,priceKnown:true));
    var state = new GameSnapshot(raw.Sequence,raw.Availability,"",map,map,null,raw.Brew,stock,raw.Targets);
    var goals = targets.Select(t=>{
        var parts=t.Split(':');
        return new EffectGoal(raw.Targets.Single(e => e.EffectId==parts[0]),int.Parse(parts[1]),radii[parts[0]]);
    }).ToArray();
    var start = goals[0];
    var r = new SearchRequest(loaded.World,state,start.Target,start.Radius,Polyline.Empty,true,true,id,
        allowRotationSalts:true,allowVortex:true,maxTargetTier:start.Tier,compound:new CompoundSpec(goals),
        safeOnly:safeOnly,rainbowCap:RainbowCapMode.Salted,exactSkirts:n);
    if (audit)
    {
        foreach (var c in g) Audit.Check(r,c.id,n,map,c.targets,args[2],args.Skip(6),align);
        return;
    }
    if (floorOnly)
    {
        var timer=Stopwatch.StartNew();
        var lower=r.SkirtFloor(start.Tier);
        var f=SkirtCompoundFloor.For(r);
        timer.Stop();
        foreach (var c in g)
        {
            var entry=new { c.id, map, targets, n, lower.Grains, lower.Angle, lower.Geometry, lower.Pieces,
                f.GrainsFromAngles, f.GrainsFromTravel, f.RequiredArc, f.InsufficientArc,
                capacity=n*curve.Full.Length, milliseconds=timer.Elapsed.TotalMilliseconds };
            File.WriteAllBytes(Path.Combine(args[2],n.ToString(),c.id+".json"),JsonSerializer.SerializeToUtf8Bytes(entry));
            Console.WriteLine($"{n} {c.id} {lower.Grains} {f.RequiredArc:F3} {timer.Elapsed.TotalMilliseconds:F3} ms");
        }
        return;
    }
    if (!string.IsNullOrWhiteSpace(mend))
    {
        foreach (var c in g) Mend.Check(r,c.id,n,map,c.targets,args[2],mend,seconds);
        return;
    }
    if (!string.IsNullOrWhiteSpace(five))
    {
        foreach (var c in g) Five.Run(r,c.id,n,map,c.targets,args[2],five,seconds,round);
        return;
    }
    if (!string.IsNullOrWhiteSpace(repair))
    {
        foreach (var c in g) FiveRepair.Run(r,c.id,n,map,c.targets,args[2],repair,seconds,round);
        return;
    }
    var budget = new SearchOptions(seconds,64,n,memoryMiB:384,workers:1);
    var frontier=new CompoundPlanner.Frontier { Library=warm ? new SolverRoutes() : null };
    if (!string.IsNullOrWhiteSpace(hints))
    {
        var file=Path.Combine(hints,n.ToString(),id+".json");
        if (!File.Exists(file)) return;
        var input=JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(file));
        if (input.GetProperty("salt").ValueKind==JsonValueKind.Null) return;
        var first=input.GetProperty("plans").EnumerateArray().First(z=>z.GetProperty("Success").GetBoolean() &&
            z.GetProperty("salt").GetInt32()==input.GetProperty("salt").GetInt32());
        frontier.SkirtHint=first.GetProperty("steps").EnumerateArray().Select(Audit.Parse).ToArray();
    }
    var clock = Stopwatch.StartNew();
    var outcome=CompoundPlanner.Run(r,budget,default,null,0,frontier);
    clock.Stop();
    var floor=r.SkirtFloor(start.Tier);
    var compoundFloor=SkirtCompoundFloor.For(r);
    var plans=outcome.Candidates.Select(c=>c.Plan).Where(p=>p.IngredientCount==n).OrderBy(p=>p.SaltGrains).Take(4)
        .Select(p=> JsonSerializer.SerializeToElement(Stress.Evaluate(r,p,start.Tier,true,32))).ToArray();
    var valid=plans.Where(p=>p.GetProperty(safeOnly ? "robust" : "Success").GetBoolean()).ToArray();
    var salt=valid.Length>0?valid[0].GetProperty("salt").GetInt32():(int?)null;
    foreach (var c in g)
    {
        var report = new { c.id, map, targets, safeOnly, warm, reference=id, n, seconds, elapsed=clock.Elapsed.TotalSeconds, salt,
            floor=floor.Grains, angle=floor.Angle, geometry=floor.Geometry, compoundFloor.RequiredArc, compoundFloor.InsufficientArc,
            budgets=frontier.SkirtBudgets, hint=hints,
            outcome.Diagnostics?.LibraryAttempts, outcome.Diagnostics?.LibraryAccepted,
            status=outcome.Status.ToString(), outcome.Detail, outcome.Expanded, outcome.Diagnostics?.TourDepths, outcome.Diagnostics?.QueueReviews,
            candidates=outcome.Candidates.Count, plans };
        File.WriteAllBytes(Path.Combine(args[2],n.ToString(),c.id+".json"),JsonSerializer.SerializeToUtf8Bytes(report));
        Console.WriteLine($"{n} {c.id} {clock.Elapsed.TotalSeconds:F3} {salt?.ToString() ?? "-"} {plans.Length} {outcome.Expanded} [{string.Join(",", outcome.Diagnostics?.TourDepths ?? [])}] {outcome.Detail}");
    }
});
