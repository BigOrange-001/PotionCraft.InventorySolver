using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Planning;
using System.Text.Json;
using J=System.Text.Json.JsonElement;

// Rebuild the embedded catalogue from independently packed batches. Order
// within one exact count is significant. Keep the raw minimum even if the
// default return has room for an extra grain or two.
internal static class SkirtArchive
{
    private sealed record Row(string Text,int Salt,bool Safe,bool Margin,float Health,int Steps);
    internal static void Run(string[] args)
    {
        if(args.Length<4) throw new ArgumentException("--skirt-archive maps output original [additional batches...] [--demote=folder]");
        var dest=Directory.CreateDirectory(args[2]).FullName;
        var inputs=args.Skip(3).Where(d=>!d.StartsWith("--",StringComparison.Ordinal)).ToArray();
        if(inputs.Length==0) throw new ArgumentException("Missing original catalogue");
        var rejected=args.Skip(3).Where(d=>d.StartsWith("--demote=",StringComparison.Ordinal))
            .Select(d=>d["--demote=".Length..]).ToArray();
        foreach(string map in new[]{"Water","Oil","Wine"})
        {
            var file=map+".tsv";
            var effects=JsonSerializer.Deserialize<J>(File.ReadAllBytes(Path.Combine(args[1],map+".json"))).GetProperty("effects");
            var radii=effects.EnumerateArray().ToDictionary(x=>x.GetProperty("id").GetString()!,x=>x.GetProperty("radius").GetSingle());
            var source=WorldData.Load(args[1],map,radii.Keys.First(),3,"full",OptimizationMode.CostFirst,true);
            var old=File.ReadAllLines(Path.Combine(inputs[0],file)).Select(s=>s.Split('\t')[0].Split('/'))
                .Select(f=>(f[1],int.Parse(f[0]))).ToHashSet();
            // A longer drift test may reject a particular sequence without
            // disqualifying a different script with the same cost and ID.
            var weak=rejected.SelectMany(d=>File.ReadAllLines(Path.Combine(d,file))).ToHashSet(StringComparer.Ordinal);
            var groups=inputs.Select(d=>Path.Combine(d,file)).Where(File.Exists)
                .SelectMany(f=>File.ReadAllLines(f)).Distinct()
                .Select(s=>weak.Contains(s) ? s.Replace("\tfull\t","\tnominal\t") : s).Select(s=>s.Split('\t'))
                .GroupBy(f=>f[2]).OrderBy(g=>g.Key,StringComparer.Ordinal);
            var output=new List<string>();
            var pending=new List<string>();
            var touchup=new List<string>();
            int raw=0,extra=0,buffered=0,full=0;
            foreach(var group in groups)
            {
                string[] names=group.Key.Split(',');
                var spec=names.Select(t=>{
                    var pair=t.Split(':');
                    return new EffectGoal(source.Snapshot.Targets.Single(g=>g.EffectId==pair[0]),int.Parse(pair[1]),
                        radii[pair[0]]+source.World.Physics.Radius);
                }).ToArray();
                int low=int.MaxValue,padded=int.MaxValue;
                foreach(var bundle in group.GroupBy(f=>int.Parse(f[0].Split('/')[0])).OrderBy(g=>g.Key))
                {
                    int n=bundle.Key;
                    var req=new SearchRequest(source.World,source.Snapshot,spec[0].Target,spec[0].Radius,Polyline.Empty,true,false,map,
                        allowRotationSalts:true,allowVortex:true,maxTargetTier:spec[0].Tier,safeOnly:true,
                        compound:names.Length==1 ? null : new CompoundSpec(spec),exactSkirts:n);
                    var candidates=new List<Row>();
                    foreach(var row in bundle)
                    {
                        int salt=int.Parse(row[0].Split('/')[2]);
                        var entry=new SolverRoutes.Entry(row[0],row[1]=="full",names,row[3]);
                        if(entry.Resolve(req) is not {} steps || !req.AcceptsSkirts(steps) ||
                            steps.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount)!=salt ||
                            req.Compound?.Matches(req,steps)==false || SolverRoutes.Replay(req,steps) is not {} rebound)
                            throw new InvalidDataException(row[0]);
                        var plan=new RecipePlan(req.Snapshot.Sequence,req.Target.Id,rebound,"",req.MaxTargetTier,saltGrains:salt);
                        var clearance=new SkirtClearance(req,plan);
                        var checkedPlan=RecipeReplay.Run(req,plan,observe:clearance.Observe,correctFinalPour:false);
                        if(!checkedPlan.Success) throw new InvalidDataException(map+row[0]);
                        candidates.Add(new Row(string.Join('\t',row),salt,entry.Safe,clearance.Meets(checkedPlan.MinimumHealth),
                            checkedPlan.MinimumHealth,steps.Length));
                    }
                    var ordered=candidates.OrderBy(c=>c.Salt).ThenByDescending(c=>c.Safe).ThenByDescending(c=>c.Margin)
                        .ThenByDescending(c=>Math.Min(.25f,c.Health)).ThenBy(c=>c.Steps).DistinctBy(c=>c.Salt).ToList();
                    var first=ordered[0];
                    var robust=ordered.FirstOrDefault(c=>c.Safe);
                    var choice=ordered.Where(c=>c.Salt<=first.Salt+SkirtClearance.ExtraGrains && c.Margin)
                        .OrderByDescending(c=>c.Safe).ThenBy(c=>c.Salt).FirstOrDefault() ?? first;
                    // Exact quotas are separate requests. A shorter route
                    // cannot replace a tested option for this specific N.
                    // Limit speculative long plans only when a smaller N
                    // already matches both nominal cost and clearance.
                    if(n>4 && robust==null && !old.Contains((string.Join('+',names),n)) &&
                        low<=first.Salt && (!choice.Margin || padded<=choice.Salt)) continue;
                    low=Math.Min(low,first.Salt);
                    if(choice.Margin) padded=Math.Min(padded,choice.Salt);
                    ++raw;
                    if(!choice.Margin) pending.Add(first.Text);
                    if(robust==null || robust.Salt>first.Salt+SkirtClearance.ExtraGrains)
                        touchup.Add(first.Text);
                    if(choice.Margin) ++buffered;
                    if(choice!=first) ++extra;
                    if(robust!=null) ++full;
                    foreach(var accepted in new[]{choice,first,robust}.OfType<Row>().Distinct())
                        output.Add(accepted.Text);
                }
            }
            File.WriteAllLines(Path.Combine(dest,file),output);
            File.WriteAllLines(Path.Combine(Directory.CreateDirectory(Path.Combine(dest,"edges")).FullName,file),pending);
            File.WriteAllLines(Path.Combine(Directory.CreateDirectory(Path.Combine(dest,"fragile")).FullName,file),touchup);
            Console.WriteLine($"{map} {raw} quotas, {buffered} with clearance ({extra} within +2), {full} with robust option, {output.Count} rows");
        }
    }
}
