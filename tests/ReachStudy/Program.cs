using System.Globalization;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Model;
using System.Text;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using P=System.Numerics.Complex;

CultureInfo.CurrentCulture=CultureInfo.InvariantCulture;
if(args.Length<3)throw new ArgumentException("dataset.json plot.json maps [output directory]");
JsonElement Read(string file)=>JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(file));
var data=Read(args[0]);
var source=Read(args[1]);
if(source.GetProperty("datasetId").GetString()!=data.GetProperty("datasetId").GetString() ||
    source.GetProperty("potionBaseId").GetString()!="water")throw new InvalidDataException("Wrong dataset or base");
var plot=new Plot(data);
var common=Read(Path.Combine(args[2],"common.json"));
var prices=common.GetProperty("ingredients").EnumerateArray().Concat(common.GetProperty("salts").EnumerateArray())
    .ToDictionary(i=>i.GetProperty("id").GetString()!,i=>Math.Round(i.GetProperty("price").GetDouble(),4));
var actions=source.GetProperty("plotItems").EnumerateArray().Select(r=>{
    string op=r.GetProperty("type").GetString()!;
    int version=r.TryGetProperty("version",out var ver)?ver.GetInt32():0;
    if(version!=(op=="heat-vortex"?1:0))throw new InvalidDataException($"Unsupported {op} version {version}");
    return op switch{
        "add-ingredient"=>new Step(op,r.GetProperty("ingredientId").GetString()!,r.GetProperty("grindPercent").GetDouble()),
        "add-rotation-salt"=>new Step(op,r.GetProperty("salt").GetString()!,r.GetProperty("grains").GetInt32()),
        "stir-cauldron" or "heat-vortex" or "pour-solvent"=>new Step(op,"",r.GetProperty("distance").GetDouble()),
        _=>throw new InvalidDataException(op)
    };
}).ToArray();
var s=new State(P.Zero,0,[]);
var log=new List<(Step act,Motion move,double total)>{(new Step("initial"),new Motion(s,[]),0)};
double total=0;
for(int i=0;i<actions.Length;i++)
{
    var a=actions[i];var m=plot.Apply(s,a);s=m.End;
    total+=a.Op switch{
        "add-ingredient"=>prices[a.Id],
        "add-rotation-salt"=>a.Value*prices[a.Id=="sun"?"Sun Salt":"Moon Salt"],
        _=>0
    };
    log.Add((a,m,total));
    var nearby=string.Join(',',plot.Effects.Where(t=>(s.At-t.At).Magnitude<1.53).Select(t=>t.Name));
    Console.WriteLine($"{i+1,3} {a.Op,17} {a.Id,15} {a.Value,6} {s.At.Real:R} {s.At.Imaginary:R} rem {s.Length:R} hp {m.Minimum:R} vortex {m.Gate} fly {m.FlightAt} {nearby}");
}
Console.WriteLine($"rows {actions.Length} total {total:F2} min {log.Min(x=>x.move.Minimum):F5} heat missed {log.Count(x=>x.act.Op=="heat-vortex" && x.move.Gate<0)}");
if(args.Length<4)return;
string output=args[3];
if(args.Length>=5 && args[4]=="--continuous"){
    var limit=args.Length>5?double.Parse(args[5]):.008;
    if(!double.IsFinite(limit) || limit<0 || limit>=1)throw new ArgumentOutOfRangeException("limit");
    Continuity.Check(plot,log,output,limit);return;
}
Directory.CreateDirectory(output);
var continuous=Continuity.Check(plot,log,output,.008);
var tweaks=Sensitivity.Compare(plot,log);
File.WriteAllText(Path.Combine(output,"sensitivity.json"),JsonSerializer.Serialize(tweaks));
var world=WorldData.Load(args[2],"Water",plot.Effects[0].Name,1,"full",OptimizationMode.CostFirst,true).World;
var sim=new BrewingSimulator(world.Map,world.Physics,allowVortex:true,useAtlas:false);
var critical=Enumerable.Range(1,actions.Length).Where(i=>log[i].act.Op=="stir-cauldron" && log[i].move.Minimum<=.005).ToArray();
var clocks=critical.SelectMany(i=>FrameChecks.Sample(sim,i,log[i-1].move.End,log[i].move,64)).ToArray();
var whole=(from fps in Enumerable.Range(24,337).AsParallel().WithDegreeOfParallelism(14)
           from offset in Enumerable.Range(0,16)
           select FrameChecks.FromOrigin(world,sim,actions,log,fps,offset/16f)).ToArray();
File.WriteAllText(Path.Combine(output,"frames.json"),JsonSerializer.Serialize(new{clocks,whole}));
var opening=Sensitivity.Opening(world,sim,actions,log,whole.Min(run=>run.step));
File.WriteAllText(Path.Combine(output,"opening.json"),JsonSerializer.Serialize(opening));
var samples=new double[log.Count][][];
Parallel.For(0,log.Count,new ParallelOptions{MaxDegreeOfParallelism=12},i=>
    samples[i]=Reach.Explore(plot,log[i].move.End));
double[] Point(P p)=>[p.Real,p.Imaginary];
var csv=new StringBuilder("序号,动作,对象,原始操作量,瓶X,瓶Y,角度,余路,末态血量,步骤最低血量,累计金币,命中漩涡编号从0起,传送,额外免费样本数\r\n");
var rows=log.Select((item,index)=>{
    var z=item.move.End;
    csv.AppendLine($"{index},{item.act.Op},{item.act.Id},{item.act.Value:R},{z.At.Real:R},{z.At.Imaginary:R},{z.Angle:R},{z.Length:R},{z.Hp:R},{item.move.Minimum:R},{item.total:F1},{item.move.Gate},{item.move.FlightAt>=0},{samples[index].Length-1}");
    return new{index,op=item.act.Op,id=item.act.Id,val=item.act.Value,at=Point(z.At),angle=z.Angle,
        length=z.Length,hp=z.Hp,low=item.move.Minimum,cost=item.total,flight=item.move.FlightAt,gate=item.move.Gate,
        weak=Point(item.move.Weakest??z.At),path=item.move.Trail.Select(Point),tail=z.Tail.Select(point=>Point(z.At+point)),samples=samples[index]};
}).ToArray();
var metrics=new{source=source.GetProperty("datasetId").GetString(),name=data.GetProperty("name").GetString(),rows,tweaks,opening,
    clocks=clocks.Where(x=>x.brake),allRuns=whole.Length,bottle=plot.Bottle,continuous,
    bones=plot.Bones,gates=plot.Gates.Select(v=>new{at=Point(v.Center),radius=v.Radius,to=Point(v.Center+v.Flight.LastOrDefault())}),
    effects=plot.Effects.Select(v=>new{id=v.Name,at=Point(v.At)})};
File.WriteAllText(Path.Combine(output,"steps.csv"),csv.ToString(),new UTF8Encoding(true));
var serialized=JsonSerializer.Serialize(metrics);
File.WriteAllText(Path.Combine(output,"states.json"),serialized);
var template=Path.Combine(AppContext.BaseDirectory,"viewer.html");
if(File.Exists(template))
    File.WriteAllText(Path.Combine(output,"index.html"),File.ReadAllText(template).Replace("/*DATA*/null",serialized));
Console.WriteLine($"sampled {samples.Sum(a=>a.Length-1)} branches");
