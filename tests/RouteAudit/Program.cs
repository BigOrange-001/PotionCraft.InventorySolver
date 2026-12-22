using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

// Post-run only. Never call a search engine or publish back into its pool.
CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
if (args.Length<3) throw new ArgumentException("maps input output [combinedSamples] [Base/Effect ...]");
var maps=args[0];
var input=args[1];
var output=args[2];
var samples=int.Parse(args.ElementAtOrDefault(3) ?? "32");
if (samples < 32 || Directory.Exists(output)) throw new ArgumentException("new directory and >=32 samples required");
string Digest(string name) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(name))).ToLowerInvariant();
var manifest=Path.Combine(input,"run.json");
var meta=JsonNode.Parse(File.ReadAllText(manifest))!;
foreach (var item in meta["hashes"]!.AsObject())
    if (item.Key.EndsWith(".json") && item.Value!.GetValue<string>()!=Digest(Path.Combine(maps,item.Key)))
        throw new InvalidDataException("world mismatch: "+item.Key);
var run=meta["arguments"]!;
var stock=run["stock"]!.GetValue<string>();
var tier=run["tier"]!.GetValue<int>();
var vortex=!run["no_vortex"]!.GetValue<bool>();
var mode=Enum.Parse<OptimizationMode>(run["mode"]!.GetValue<string>());
var audit=new JsonObject {
    ["source"]=Digest(manifest),["samples"]=samples,["audit"]=Digest(typeof(WorldData).Assembly.Location),
    ["core"]=Digest(typeof(RecipePlan).Assembly.Location)
};
meta["audit"]=audit;
if (args.Length>4)
{
    var selected=args.Skip(4).ToHashSet(StringComparer.Ordinal);
    var filtered=new JsonArray();
    foreach (var entry in meta["cases"]!.AsArray())
    {
        var key=entry![0]!.GetValue<string>()+"/"+entry[1]!.GetValue<string>();
        if (selected.Remove(key)) filtered.Add(entry.DeepClone());
    }
    if (selected.Count>0) throw new ArgumentException("unknown case(s): "+string.Join(",",selected));
    meta["cases"]=filtered;
}
Directory.CreateDirectory(output);
int cases=0,solved=0,primary=0,replay=0;
foreach (var pair in meta["cases"]!.AsArray())
{
    var map=pair![0]!.GetValue<string>();
    var effect=pair[1]!.GetValue<string>();
    var name=map+"-"+effect+".json";
    var path=Path.Combine(input,name);
    if (!File.Exists(path)) continue;
    var r=JsonNode.Parse(File.ReadAllText(path))!;
    r["source"]=Digest(path);
    cases++;
    if (r["plans"] is JsonArray plans)
    {
        if (r["stock"]!.GetValue<string>()!=stock || r["tier"]!.GetValue<int>()!=tier ||
            r["vortex"]!.GetValue<bool>()!=vortex || r["map"]!.GetValue<string>()!=map ||
            r["effect"]!.GetValue<string>()!=effect) throw new InvalidDataException(name);
        var request=WorldData.Load(maps,map,effect,tier,stock,mode,vortex);
        var ledger=new MaterialCostLedger(request.Snapshot);
        var checkedPlans=new JsonArray();
        foreach (var entry in plans)
        {
            var steps=entry!["steps"]!.AsArray().Select(raw=>{
                var s=raw!;
                string id=s["id"]!.GetValue<string>();
                return new RecipeStep(id,id,s["grind"]!.GetValue<float>(),"",
                    new Point2(s["x"]!.GetValue<float>(),s["y"]!.GetValue<float>()),
                    Enum.Parse<RecipeAction>(s["action"]!.GetValue<string>()),
                    s["ExpectedAngle"]!.GetValue<float>(),s["travel"]!.GetValue<float>(),s["StirToEnd"]!.GetValue<bool>(),
                    s["MinimumGrind"]?.GetValue<bool>()??false,s["IsTeleportation"]!.GetValue<bool>(),
                    s["Amount"]!.GetValue<int>(),s["TargetHeat"]!.GetValue<float>(),
                    s["ExpectedRemainingPathLength"]?.GetValue<float>(),adaptiveStir:s["AdaptiveStir"]!.GetValue<bool>(),
                    queueOnly:s["QueueOnly"]!.GetValue<bool>());
            }).ToArray();
            var cost=ledger.Estimate(steps);
            var plan=new RecipePlan(request.Snapshot.Sequence,request.Target.Id,steps,"",tier,materialCost:cost,
                saltGrains:steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount));
            if (!cost.Complete || Math.Abs(cost.Added-entry["cost"]!.GetValue<double>())>.00001 ||
                plan.SaltGrains!=entry["salt"]!.GetValue<int>() || plan.IngredientCount!=entry["count"]!.GetValue<int>())
                throw new InvalidDataException(name+" ledger mismatch");
            var evidence=JsonSerializer.SerializeToNode(Stress.Evaluate(request,plan,tier,vortex,samples))!;
            // Independent outcomes stay untouched, including failures.
            // This second field checks whether current admission would
            // still let a historical candidate through.
            evidence["screen"]=ReachabilitySearch.ToleratesDrift(request,plan,()=>false);
            checkedPlans.Add(evidence);
            replay++;
        }
        bool Valid(JsonNode? plan) => plan!["robust"]!.GetValue<bool>();
        if (checkedPlans.Any(Valid) && r["overrun"]!.GetValue<bool>()==false)
        {
            solved++;
            if (Valid(checkedPlans[0])) primary++;
        }
        r["plans"]=checkedPlans;
    }
    File.WriteAllText(Path.Combine(output,name),r.ToJsonString());
}
File.WriteAllText(Path.Combine(output,"run.json"),meta.ToJsonString());
Console.WriteLine($"cases={cases} plans={replay} passed={solved} primary={primary}");
