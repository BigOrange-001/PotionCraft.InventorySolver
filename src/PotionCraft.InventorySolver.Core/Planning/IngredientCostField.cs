using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Reverse Dijkstra with real ingredient prices. Only a ranking heuristic:
// the lattice rounds endpoints and omits heading, exact damage and inventory
// depletion. Every proposed control must still be simulated forwards.
internal sealed class IngredientCostField
{
    public enum Kind : byte { Goal, Throw, Draw, Swirl, Portal, Crossing }
    public readonly struct Advice(Point2 at, Kind move, IngredientPathProfile? herb, float grind)
    {
        public readonly Point2 At = at;
        public readonly Kind Move = move;
        public readonly IngredientPathProfile? Herb = herb;
        public readonly float Grind = grind;
    }
    sealed class Edge(int x, int y, float cost, IngredientPathProfile? herb, float grind,
        int[] samples, float step, int left, int right, int down, int up)
    {
        public readonly int X = x, Y = y, Left = left, Right = right, Down = down, Up = up;
        public readonly float Cost = cost, Grind = grind, Step = step;
        public readonly int[] Samples = samples;
        public readonly IngredientPathProfile? Herb = herb;
    }

    internal bool Complete { get; }
    const int Scale=3;
    readonly MapObstacleGrid grid;
    readonly Point2 origin,goal,min;
    readonly float pitch,limit,strong,weak;
    readonly int width,height;
    readonly float[] prices;
    readonly int[] next,source;
    readonly Kind[] kind;
    readonly List<Edge> edges=[];
    readonly int[] fine;
    readonly float[] lookup;
    readonly int[] from;

    public int Reached{get;private set;}
    public int Templates=>edges.Count(e=>e.Herb!=null);
    public object Describe()=>new{Reached,Templates,primary=Enumerable.Range(0,next.Length)
        .Where(i=>next[i]>=0).GroupBy(i=>kind[i]).ToDictionary(g=>g.Key.ToString(),g=>g.Count())};

    int Cell(Point2 p)
    {
        int x=(int)MathF.Floor((p.X-min.X)/pitch),y=(int)MathF.Floor((p.Y-min.Y)/pitch);
        return (uint)x<width && (uint)y<height ? x+width*y : -1;
    }

    int Fine(Point2 p)
    {
        int x=(int)MathF.Floor((p.X-min.X)/grid.CellSize),y=(int)MathF.Floor((p.Y-min.Y)/grid.CellSize);
        return (uint)x<grid.Width && (uint)y<grid.Height?x+grid.Width*y:-1;
    }
    Point2 Place(int i)=>new(min.X+pitch*(i%width+.5f),min.Y+pitch*(i/width+.5f));
    float Burn(float zone)=>zone>=10?strong:weak;

    public IngredientCostField(SearchRequest request,IReadOnlyList<IngredientPathProfile> stock,
        MaterialCostLedger cost,float floor,Func<bool> stop, EffectGoal? target = null)
    {
        var w=request.World;
        goal=target?.Target.Position ?? request.Target.Position;
        origin=w.BasePosition;
        grid=MapObstacleGrid.ForWorld(w);
        min=new(grid.Bounds.MinX,grid.Bounds.MinY);
        pitch=grid.CellSize*Scale;
        width=grid.Width/Scale;height=grid.Height/Scale;
        limit=1-floor;
        strong=MathF.Abs(w.Physics.Strong);weak=MathF.Abs(w.Physics.Weak);
        int size=width*height;
        prices=new float[size];Array.Fill(prices,float.PositiveInfinity);
        next=new int[size];Array.Fill(next,-1);
        kind=new Kind[size];source=new int[size];
        lookup=new float[grid.CellCount];Array.Fill(lookup,float.PositiveInfinity);
        from=new int[grid.CellCount];Array.Fill(from,-1);
        fine=new int[size];
        for(int i=0;i<size;i++)fine[i]=i%width*Scale+Scale/2+grid.Width*(i/width*Scale+Scale/2);

        // Retain the curve, not merely its endpoint. Sample in the native
        // obstacle grid. Coarsening is only for the graph of resting states.
        void Add(Polyline path,float price,IngredientPathProfile? herb,float grind)
        {
            int dx=(int)MathF.Round(path.End.X/pitch),dy=(int)MathF.Round(path.End.Y/pitch);
            if(dx==0 && dy==0)return;
            int count=herb?.Definition.IsTeleportation==true ? 0 : (int)MathF.Ceiling(path.Length/grid.CellSize);
            var offsets=new int[count];
            int left=0,right=0,up=0,down=0;
            float dt=path.Length/Math.Max(1,count);
            for(int i=0;i<count;i++)
            {
                var p=path.AtDistance((i+.5f)*dt);
                int x=(int)MathF.Round(p.X/grid.CellSize),y=(int)MathF.Round(p.Y/grid.CellSize);
                left=Math.Min(left,x);right=Math.Max(right,x);
                down=Math.Min(down,y);up=Math.Max(up,y);
                offsets[i]=x+y*grid.Width;
            }
            float error=path.End.DistanceTo(new Point2(dx*pitch,dy*pitch));
            edges.Add(new(dx,dy,price+1.5f*error,herb,grind,offsets,dt,left,right,down,up));
        }
        foreach(var herb in stock)
        {
            float price=(float)cost.Price(herb.Definition.Id);
            if(!float.IsFinite(price)||price<0)continue;
            foreach(var g in herb.Templates)
                if(g.Grind==1 || g.Grind==.5f || price<=13)
                    Add(g.Path,price,herb,g.Grind);
        }
        // Costly steering links connect narrow passages between grid nodes.
        // They never become actual controls or free repositioning.
        for(int x=-1;x<=1;x++)for(int y=-1;y<=1;y++)
        {
            if(x==0 && y==0)continue;
            foreach(int k in new[]{1,3,5})
            {
                var d=new Point2(x*pitch*k,y*pitch*k);
                Add(new Polyline(new Point2[]{default,d}),d.Length*2.45f+.32f,null,0);
            }
        }
        var queue=new RadixDistanceQueue();
        void Relax(int i,int successor,float price,Kind via,int edge=-1)
        {
            if(price>=prices[i])return;
            prices[i]=price;next[i]=successor;kind[i]=via;source[i]=edge;
            queue.Push(i,price);
        }
        IEnumerable<int> Disk(Point2 center,float radius)
        {
            int at=Cell(center);if(at<0)yield break;
            int k=(int)MathF.Ceiling(radius/pitch)+1;
            for(int y=Math.Max(0,at/width-k);y<=Math.Min(height-1,at/width+k);y++)
            for(int x=Math.Max(0,at%width-k);x<=Math.Min(width-1,at%width+k);x++)
            {
                int i=x+width*y;
                if(grid.Costs[fine[i]]<=1 && center.DistanceTo(Place(i))<=radius)yield return i;
            }
        }
        var links=new Dictionary<int,List<(int Start,Kind Move,float Price)>>();
        void Connect(int to,int start,Kind how,float price)
        {
            if(to==start)return;
            if(!links.TryGetValue(to,out var items)) links.Add(to,items=[]);
            items.Add((start,how,price));
        }
        if(request.AllowVortex)foreach(var gate in w.Map.Vortexes)
        {
            var near=Disk(gate.ColliderCenter,gate.ColliderRadius+w.Physics.Radius-.1f).ToArray();
            var exits=Disk(gate.ExitCenter,pitch).ToArray();
            foreach(int a in near)
            {
                foreach(int b in exits)Connect(b,a,Kind.Portal,.35f+bias(b,gate.ExitCenter));
                foreach(int b in near)Connect(b,a,Kind.Swirl,.45f+.23f*Place(a).DistanceTo(Place(b)));
            }
        }
        float bias(int i,Point2 p)=>Place(i).DistanceTo(p)*1.4f;
        foreach(int i in Disk(goal,Math.Max(pitch,(target?.Radius ?? request.ContactRadius)-.07f))) Relax(i,-1,0,Kind.Goal);
        while(queue.TryPop(out int at,out float paid))
        {
            if(paid>prices[at])continue;
            if((Reached++&255)==0 && stop())return;
            if(links.TryGetValue(at,out var inbound))
                foreach(var (a,k,c) in inbound)Relax(a,at,paid+c,k);
            int tx=at%width,ty=at/width;
            for(int e=0;e<edges.Count;e++)
            {
                var edge=edges[e];
                int x=tx-edge.X,y=ty-edge.Y;
                if((uint)x>=width || (uint)y>=height)continue;
                int i=y*width+x;
                float price=paid+edge.Cost;
                if(prices[i]<=price || grid.Costs[fine[i]]>1)continue;
                int sx=x*Scale+Scale/2,sy=y*Scale+Scale/2;
                if(sx+edge.Left<0 || sy+edge.Down<0 || sx+edge.Right>=grid.Width || sy+edge.Up>=grid.Height)continue;
                float damage=0,peak=0;
                int anchor=fine[i];
                foreach(int sample in edge.Samples)
                {
                    float zone=grid.Costs[anchor+sample];
                    if(zone<=1){damage=0;continue;}
                    if(!float.IsFinite(zone)){peak=2;break;}
                    damage+=edge.Step*Burn(zone);peak=Math.Max(peak,damage);
                    if(peak>=limit)break;
                }
                if(peak>=limit)continue;
                Relax(i,at,price+.65f*peak*peak,edge.Herb==null?Kind.Crossing:Kind.Throw,e);
            }

            // An incoming pour starts farther from the base. Trace the ray
            // through recovery gaps, charging only a small rounding penalty.
            var p=Place(at);
            var axis=p-origin;
            if(axis.Length<.001f)continue;
            var u=axis/axis.Length;
            float loss=0;
            int last=at;
            for(int k=1;k<=grid.Width+grid.Height;k++)
            {
                float d=grid.CellSize*k;
                var q=p+u*d;
                int f=Fine(q);
                if(f<0 || !float.IsFinite(grid.Costs[f]))break;
                if(grid.Costs[f]>1)
                {
                    loss+=grid.CellSize*Burn(grid.Costs[f]);
                    if(loss>=limit)break;
                    continue;
                }
                loss=0;
                int i=Cell(q);
                if(i<0 || i==last || grid.Costs[fine[i]]>1)continue;
                last=i;
                float side=Math.Abs(Point2.Cross(Place(i)-p,u));
                Relax(i,at,paid+.09f+.035f*d+2*side,Kind.Draw);
            }
        }
        // Extend the guidance back into bone cells. Health and forcefield
        // crossings are checked again on the actual forward motion.
        for(int i=0;i<lookup.Length;i++)
        {
            if((i&8191)==0 && stop())return;
            if(!float.IsFinite(grid.Costs[i]))continue;
            var p=grid.Centre(i%grid.Width,i/grid.Width);
            int cell=Cell(p);
            if(cell<0)continue;
            int cx=cell%width,cy=cell/width;
            int range=float.IsFinite(prices[cell])?1:4;
            for(int y=Math.Max(0,cy-range);y<=Math.Min(height-1,cy+range);y++)
            for(int x=Math.Max(0,cx-range);x<=Math.Min(width-1,cx+range);x++)
            {
                int j=y*width+x;
                if(!float.IsFinite(prices[j]))continue;
                float d=p.DistanceTo(Place(j));
                float score=prices[j]+(range==1?2.2f:4)*d;
                if(score>=lookup[i])continue;
                lookup[i]=score;from[i]=j;
            }
        }
        Complete = true;
    }

    public float Cost(Point2 p)
    {
        int i=Fine(p);
        return i<0?float.PositiveInfinity:lookup[i];
    }

    // Stop at a change in travel mode, the mouth of a vortex, or the next
    // paid move after a short steering correction. Never aim through a portal.
    public Advice Guide(Point2 p,bool further)
    {
        int f=Fine(p);
        int i=f<0?-1:from[f];
        if(i<0 || next[i]<0)return new(goal,Kind.Goal,null,0);
        var move=kind[i];
        Edge? first=move==Kind.Throw?edges[source[i]]:null;
        if(move==Kind.Portal)return new(Place(i),move,null,0);
        int j=next[i];
        float length=Place(i).DistanceTo(Place(j));
        int throws=move==Kind.Throw?1:0;
        while(next[j]>=0 && length<(further?10:5) && kind[j]!=Kind.Portal && kind[j]!=Kind.Swirl)
        {
            if(kind[j]==Kind.Throw && throws++>=(further?2:1))break;
            if(kind[j]==Kind.Draw && move!=Kind.Draw && !further)break;
            if(kind[j]!=Kind.Draw && move==Kind.Draw)break;
            length+=Place(j).DistanceTo(Place(next[j]));
            j=next[j];
        }
        var point = next[j]<0 ? goal : Place(j);
        if (move == Kind.Draw) point = ProjectDraw(p, point);
        return new(point,move,first?.Herb,first?.Grind??0);
    }

    // A neighboring lookup cell may be able to draw past a wall that
    // blocks the actual ray. Never borrow the neighbor's lateral motion.
    private Point2 ProjectDraw(Point2 p, Point2 aim)
    {
        var ray = origin-p;
        float length = ray.Length;
        if (length < .01f) return p;
        var u = ray / length;
        float distance = Math.Clamp(Point2.Dot(aim-p, u), 0, length);
        float last = 0, damage = 0;
        while (last < distance)
        {
            float d = Math.Min(distance, last + grid.CellSize);
            int cell = Fine(p + u*d);
            if (d <= last || cell < 0 || !float.IsFinite(grid.Costs[cell])) break;
            float zone = grid.Costs[cell];
            damage = zone <= 1 ? 0 : damage + (d-last) * Burn(zone);
            if (damage >= limit) break;
            last = d;
        }
        return p + u*last;
    }

    // Actual suffix rotation after the proposed pour changes its value.
    public float Pull(WorldSnapshot w,Point2 p,float angle,float hp,Point2 tail,out float best)
    {
        var axis=origin-p;
        best=Cost(p+tail);
        float length=axis.Length,chosen=0;
        if(length<.03f)return 0;
        var u=axis/length;
        float loss=(1-hp),peak=loss;
        for(float d=grid.CellSize;d<length;d+=grid.CellSize)
        {
            var q=p+u*d;
            int i=Fine(q);
            if(i<0 || !float.IsFinite(grid.Costs[i]))break;
            if(grid.Costs[i]>1)
            {
                loss+=grid.CellSize*Burn(grid.Costs[i]);
                if(loss>=limit)break;
            }
            else loss=0;
            peak=Math.Max(peak,loss);
            var tip=q;
            if(tail.X!=0 || tail.Y!=0)
                tip+=tail.Rotate(BrewingSimulator.PourRotation(p,q,origin,angle,w.BaseAngle,w.PourDegreesPerUnit));
            float rank=Cost(tip)+.02f*d+peak*peak;
            if(rank<best){best=rank;chosen=d;}
        }
        return chosen;
    }
}
