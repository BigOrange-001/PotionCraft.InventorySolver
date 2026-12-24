using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;

// Render only formula-derived fields. No external recipes, results or scores.
internal static class MotionMap
{
    public static void Export(string input,string folder)
    {
        Directory.CreateDirectory(folder);
        foreach(var (key,name) in new[]{("Water","水"),("Oil","油"),("Wine","酒")})
        {
            using var map=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(input,key+".json")));
            var effect=map.RootElement.GetProperty("effects")[0].GetProperty("id").GetString()!;
            var world=WorldData.Load(input,key,effect,1,"full",OptimizationMode.CostFirst,true).World;
            var timer=Stopwatch.StartNew();
            var field=world.Motion;
            var grid=field.Grid;
            var rays=field.WaterEdges(()=>false) ?? throw new InvalidDataException("Incomplete water fan");
            timer.Stop();
            var gates=world.Map.Vortexes.Select(field.Field).ToArray();
            int active=gates.Count(f=>f.FreeCells>0);
            int teleport=gates.Count(f=>f.CanTeleport);
            Console.WriteLine($"{key} cells={grid.CellCount} ray_nodes={rays.Cell.Length} vortices={gates.Length} recurrent={active} centre_from_core={teleport} ms={timer.ElapsedMilliseconds}");
            var width=grid.Width;
            var height=grid.Height;
            float scale=1000f/Math.Max(width,height);
            float X(Point2 p)=>(p.X-grid.Bounds.MinX)/grid.CellSize;
            float Y(Point2 p)=>height-(p.Y-grid.Bounds.MinY)/grid.CellSize;
            float max=Enumerable.Range(0,grid.CellCount).Max(field.Range);
            int Level(int i)=>!float.IsFinite(grid.Costs[i])?0:grid.Costs[i]>1?1:2+(int)Math.Round(12*field.Range(i)/Math.Max(.01f,max));
            string[] palette={"#0c1525","#475267","#14253d","#1a3351","#1d4266","#22517a","#24628b","#25749c","#2585a5","#2998ac","#3aabb1","#58bfba","#81d0bf","#addfc8","#dcf1d3"};
            var paths=palette.Select(_=>new StringBuilder()).ToArray();
            for(int y=0;y<height;y++)
            for(int x=0;x<width;)
            {
                int first=x, level=Level(y*width+x++);
                while(x<width && Level(y*width+x)==level) x++;
                paths[level].Append($"M{first} {height-y-1}h{x-first}v1H{first}Z");
            }
            using var file=File.CreateText(Path.Combine(folder,key+".svg"));
            file.WriteLine("<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 1100 1215' width='1100' height='1215' font-family='Microsoft YaHei, sans-serif' fill='#ecf0f8'>");
            file.WriteLine("<rect width='1100' height='1215' fill='#0c1525'/>");
            file.WriteLine($"<text x='50' y='51' font-weight='bold' font-size='30'>{name}基底 · 免费移动势能图</text>");
            file.WriteLine($"<text x='1050' y='51' text-anchor='end' font-size='19'>{gates.Length} 个漩涡　{active} 个检测到可循环区域</text>");
            file.WriteLine($"<g transform='translate({550-width*scale/2:F2} {76+(1000-height*scale)/2:F2}) scale({scale:F4})'>");
            for(int i=0;i<palette.Length;i++) file.WriteLine($"<path shape-rendering='crispEdges' fill='{palette[i]}' d='{paths[i]}'/>");
            foreach(var v in world.Map.Vortexes)
            {
                var f=field.Field(v);
                float s=f.Resolution/grid.CellSize;
                var patches=new[]{new StringBuilder(),new StringBuilder()};
                foreach(var patch in f.Patches())
                {
                    var p=patch.point;
                    patches[patch.enter && patch.leave?1:0].Append($"M{X(p)-s/2:F3} {Y(p)-s/2:F3}h{s:F3}v{s:F3}h{-s:F3}Z");
                }
                file.WriteLine($"<path fill='#f2a14d' d='{patches[0]}'/><path fill='#ffec96' d='{patches[1]}'/>");
                file.WriteLine($"<circle cx='{X(v.ColliderCenter):F3}' cy='{Y(v.ColliderCenter):F3}' r='{(v.ColliderRadius+world.Physics.Radius)/grid.CellSize:F3}' stroke='#ffec96' stroke-width='.19' fill='none'/>");
                file.WriteLine($"<path d='M{X(v.ExitCenter):F2} {Y(v.ExitCenter)-1:F2}l1 1 -1 1 -1 -1Z' fill='#ff74ba' stroke='#0c1525' stroke-width='.14'/>");
            }
            file.WriteLine($"<circle cx='{X(field.Origin):F3}' cy='{Y(field.Origin):F3}' r='1.6' fill='none' stroke='#fff' stroke-width='.62'/></g>");
            file.WriteLine("<g font-size='19'><text x='50' y='1118'>加水回拉距离</text><text x='193' y='1118'>0</text>");
            for(int i=2;i<palette.Length;i++)
                file.WriteLine($"<rect x='{220+22*(i-2)}' y='1101' width='22' height='17' fill='{palette[i]}'/>");
            file.WriteLine($"<text x='516' y='1118'>{max:F1}</text><text x='650' y='1118' fill='#bfc9de'>■ 风险区</text><text x='830' y='1118'>○ 基底原点</text>");
            file.WriteLine("<text x='50' y='1155' fill='#ffec96'>■ 可循环区</text><text x='228' y='1155' fill='#f2a14d'>■ 单向或受限区域</text><text x='510' y='1155' fill='#ff74ba'>◆ 传送出口</text>");
            file.WriteLine("<text x='50' y='1192' fill='#bfc9de' font-size='17'>按地图和物理规则生成。颜色表示搜索估计，实际安全性以逐段模拟为准。</text></g></svg>");
        }
    }
}
