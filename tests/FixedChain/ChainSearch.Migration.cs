// All entries are tied to one order and to this invocation.  A suffix is
// a sequence of commands, never a pre-computed position or health credit.
sealed partial class ChainSearch
{
    internal sealed class Exchange(Acceptance owner)
    {
        internal enum Boundary { Collect,Portal,Empty }
        readonly record struct Key(Boundary Kind,string Name,int X=0,int Y=0);
        internal sealed record Tail(RecipePlan Plan,int Begin,double Cost,Point2 P,float A,float Length,int Serial);
        internal sealed record Work(Boundary Kind,Cursor From,double Price,Tail To,double Rank,int Head);
        sealed record Front(Cursor C,double Price,int Head);
        sealed class Bin
        {
            public readonly List<Front> Fronts=[];
            public readonly List<Tail> Tails=[];
        }
        readonly Dictionary<Key,Bin> bins=[];
        readonly List<Work>[] jobs=[[],[],[]];
        readonly object sync=new();
        readonly System.Collections.Concurrent.ConcurrentQueue<RecipePlan> incoming=new();
        readonly Dictionary<int,(double cost,double time,double? tried)> heads=[];
        int serial;
        readonly long[] issued=new long[3],attempted=new long[3];
        public long Replays,Repairs,Seeds,Published,Skipped;
        static Key Cell(Point2 p)=>new(Boundary.Empty,"",(int)MathF.Floor(p.X/2),(int)MathF.Floor(p.Y/2));
        Bin At(Key k)
        {
            if(!bins.TryGetValue(k,out var b))bins[k]=b=new();
            return b;
        }
        public void Publish(RecipePlan plan)=>incoming.Enqueue(plan);

        void Schedule(Boundary kind,Front f,Tail t)
        {
            double price=f.Price+t.Cost;
            if(price>=owner.BestCost-.0001)return;
            var n=f.C.N;
            float distance=n.P.DistanceTo(t.P);
            if(kind==Boundary.Empty && distance>1.3f)return;
            var angle=Math.Abs(TierRules.DeltaAngle(n.A,t.A));
            var error=Math.Abs(f.C.Remaining.Length-t.Length);
            var score=price+3*distance+Math.Min(angle,90)*.09+Math.Min(15,1.7*error)+3*(1-n.Hp);
            int k=(int)kind;
            var queue=jobs[k];
            int limit=kind==Boundary.Collect?128:64;
            if(queue.Count>=limit && score>=queue[^1].Rank)return;
            var item=new Work(kind,f.C,price,t,score,f.Head);
            int pos=queue.FindIndex(x=>x.Rank>=score);
            queue.Insert(pos<0?queue.Count:pos,item);
            if(queue.Count>limit)queue.RemoveAt(limit);
            issued[k]++;
        }

        void Store(Key key,Tail part)
        {
            var bin=At(key);
            // A lower-cost copy with the same join and commands supersedes
            // a previous one. Different controls at the same price can work.
            if(bin.Tails.Any(t=>Math.Abs(t.Cost-part.Cost)<.0001 &&
                t.Plan.Steps.Count-t.Begin==part.Plan.Steps.Count-part.Begin &&
                t.P.DistanceTo(part.P)<.03f && Math.Abs(t.Length-part.Length)<.02f &&
                Math.Abs(TierRules.DeltaAngle(t.A,part.A))<.15f &&
                t.Plan.Steps[t.Begin].IngredientId==part.Plan.Steps[part.Begin].IngredientId &&
                Math.Abs(t.Plan.Steps[t.Begin].TravelDistance-part.Plan.Steps[part.Begin].TravelDistance)<.01f))return;
            int max=key.Kind==Boundary.Empty?5:14;
            if(bin.Tails.Count>=max && bin.Tails[^1].Cost<part.Cost-.0001)return;
            int pos=bin.Tails.FindIndex(t=>t.Cost>=part.Cost-.0001);
            bin.Tails.Insert(pos<0?bin.Tails.Count:pos,part);
            if(bin.Tails.Count>max)bin.Tails.RemoveAt(max);
            Published++;
            foreach(var f in bin.Fronts)Schedule(key.Kind,f,part);
        }

        public void Drain()
        {
            while(incoming.TryDequeue(out var plan))
            {
                double cost=0;
                lock(sync)
                {
                    serial++;
                    for(int i=plan.Steps.Count-2;i>=0;i--)
                    {
                        var s=plan.Steps[i];var next=plan.Steps[i+1];
                        if(next.Action==RecipeAction.Ingredient)cost+=owner.Prices.Price(next.IngredientId);
                        if(next.Action==RecipeAction.Salt)cost+=owner.Prices.Price(next.IngredientId)*next.Amount;
                        if(s.ExpectedPosition is not {} p || s.ExpectedRemainingPathLength is not {} len)continue;
                        var tail=new Tail(plan,i+1,cost,p,s.ExpectedAngle,len,serial);
                        if(s.Action==RecipeAction.Collect)
                        {
                            Store(new(Boundary.Collect,""),tail);
                            break;
                        }
                        if(s.Action==RecipeAction.Vortex)Store(new(Boundary.Portal,s.IngredientId),tail);
                        if(len<.0001f && next.Action==RecipeAction.Ingredient)
                        {
                            var cell=Cell(p);
                            for(int x=-1;x<=1;x++)for(int y=-1;y<=1;y++)
                                Store(cell with {X=cell.X+x,Y=cell.Y+y},tail);
                        }
                    }
                }
            }
        }

        public void Head(Cursor c,double price,int id,double time)
        {
            lock(sync)
            {
                heads[id]=(price,time,null);
                var bin=At(new(Boundary.Collect,""));
                var front=new Front(c,price,id);
                bin.Fronts.Add(front);
                foreach(var t in bin.Tails)Schedule(Boundary.Collect,front,t);
            }
        }
        public void Arrive(Cursor c,double price,bool empty)
        {
            var n=c.N;
            var key=empty?Cell(n.P):new Key(Boundary.Portal,n.Step!.IngredientId);
            lock(sync)
            {
                // Empty cells without any downstream contract do not need
                // to retain every passing history across the entire map.
                if(empty && !bins.ContainsKey(key))return;
                var bin=At(key);
                int cap=empty?6:28;
                if(bin.Fronts.Count>=cap && price>bin.Fronts[^1].Price+.0001)return;
                var delta=c.Delta;
                int at=bin.Fronts.FindIndex(f=>f.C.N.P.DistanceTo(n.P)<.22f &&
                    Math.Abs(TierRules.DeltaAngle(n.A,f.C.N.A))<3 &&
                    Math.Abs(c.Remaining.Length-f.C.Remaining.Length)<.28f &&
                    f.C.Delta.DistanceTo(delta)<.3f);
                if(at>=0)
                {
                    var old=bin.Fronts[at];
                    if(price>old.Price+.0001 || price>=old.Price-.0001 && old.C.N.Hp>=n.Hp-.02f)return;
                    bin.Fronts.RemoveAt(at);
                }
                var front=new Front(c,price,0);
                var pos=bin.Fronts.FindIndex(f=>f.Price>=price);
                bin.Fronts.Insert(pos<0?bin.Fronts.Count:pos,front);
                if(bin.Fronts.Count>cap)bin.Fronts.RemoveAt(cap);
                foreach(var t in bin.Tails)Schedule(key.Kind,front,t);
            }
        }
        public Work? Take(bool onlyHead)
        {
            lock(sync)
            {
                for(int k=0;k<(onlyHead?1:3);k++)
                {
                    var queue=jobs[k];
                    while(queue.Count>0)
                    {
                        var item=queue[0];
                        queue.RemoveAt(0);
                        if(item.Price>=owner.BestCost-.0001){Skipped++;continue;}
                        attempted[k]++;
                        if(item.Head>0 && heads.TryGetValue(item.Head,out var h) && h.tried==null)
                            heads[item.Head]=(h.cost,h.time,owner.Elapsed);
                        return item;
                    }
                }
                return null;
            }
        }
        public object Summary()
        {
            lock(sync)return new {serial,Published,Replays,Repairs,Seeds,Skipped,
                perBoundary=Enumerable.Range(0,3).Select(i=>new {kind=((Boundary)i).ToString(),
                    offered=issued[i],tried=attempted[i],pending=jobs[i].Count}).ToArray(),
                firstUse=heads.Select(p=>new {id=p.Key,price=p.Value.cost,found=p.Value.time,first=p.Value.tried,
                    delay=p.Value.tried-p.Value.time}).OrderBy(p=>p.price).Take(8).ToArray()};
        }
    }

    // Local re-targeting. Only the approach to the next stable junction
    // changes. Every expansion carries the real pending curve and ledger.
    IEnumerable<Cursor> Adapt(Cursor c,RecipeStep command)
    {
        var n=c.N;var path=c.Remaining;
        var aim=command.ExpectedPosition!.Value;
        var id=command.IngredientId;
        switch(command.Action)
        {
            case RecipeAction.Ingredient:
            {
                var profile=catalog!.FirstOrDefault(x=>x.profile.Definition.Id==id).profile;
                if(profile==null)yield break;
                var price=check.Prices.Price(id);
                var old=path.Rotate(n.A-n.Reference);
                var g=command.GrindFraction;
                foreach(float grind in new[]{g,Math.Clamp(g-.08f,0,1),Math.Clamp(g+.08f,0,1)}.Distinct())
                {
                    var shape=profile.AtGrind(grind);
                    if(command.IsTeleportation)
                    {
                        if(path.Length>.0001f)continue;
                        var jump=sim.Teleport(n.P,shape,n.A,n.Hp);
                        var end=n.P+shape.End;
                        if(!jump.Success || jump.Minimum<check.Floor || !sim.InitialPositionAllowed(end))continue;
                        yield return new(n.Next(new RecipeStep(id,id,grind,"",end,RecipeAction.Ingredient,n.A,
                            isTeleportation:true),jump.Health,jump.Minimum) with {Paid=n.Paid+price,Reference=n.A},Polyline.Empty);
                    }
                    else
                    {
                        var step=new RecipeStep(id,id,grind,"",n.P,RecipeAction.Ingredient,n.A,queueOnly:true);
                        yield return new(n.Next(step,n.Hp,n.Hp) with {Paid=n.Paid+price,Reference=n.A},
                            old.Length<.0001f?shape:old.Append(shape));
                    }
                }
                yield break;
            }
            case RecipeAction.Stir:
            {
                if(path.Length<.0001f){yield return c;yield break;}
                if(command.StirToEnd)
                {
                    if(Stir(n,path,true) is {} spent)yield return new(spent,Polyline.Empty);
                    yield break;
                }
                // Align either the old remainder or the bottle position.
                // Project on every segment so a curve can turn back.
                var local=(aim-n.P).Rotate(n.Reference-n.A);
                var best=float.MaxValue;
                float arc=0;
                for(int i=1;i<path.Points.Count;i++)
                {
                    var a=path.Points[i-1];var v=path.Points[i]-a;
                    var k=Math.Clamp(Point2.Dot(local-a,v)/Math.Max(.0000001f,Point2.Dot(v,v)),0,1);
                    var error=(a+v*k-local).Length;
                    if(error>=best)continue;
                    arc=path.ArcAt(i-1)+k*(path.ArcAt(i)-path.ArcAt(i-1));
                    best=error;
                }
                foreach(float x in new[]{path.Length-command.ExpectedRemainingPathLength!.Value,arc,
                    command.TravelDistance}.Distinct())
                {
                    if(x<=.003f)yield return c;
                    else if(x>=path.Length-.003f)
                    {
                        if(Stir(n,path,true) is {} spent)yield return new(spent,Polyline.Empty);
                    }
                    else if(Cut(n,path,x) is {} mid)yield return mid;
                }
                yield break;
            }
            case RecipeAction.Pour:
            {
                var axis=w.BasePosition-n.P;
                float distance=Point2.Dot(aim-n.P,axis)/Math.Max(.001f,axis.Length);
                foreach(var d in new[]{distance,command.TravelDistance,distance+.12f,distance-.12f}.Distinct())
                    if(Pull(n,d) is {} poured)yield return c with {N=poured};
                yield return c;
                yield break;
            }
            case RecipeAction.Salt:
            {
                var units=(int)MathF.Round(TierRules.DeltaAngle(n.A,command.ExpectedAngle)/grain);
                int old=command.Amount*(id==positive?1:-1);
                foreach(int k in new[]{old,0,units,old/2}.Distinct())
                    if(Turn(n,k) is {} rotated)yield return c with {N=rotated};
                yield break;
            }
            case RecipeAction.Vortex:
            {
                if(sim.TouchingVortex(n.P,n.A,0) is not {} gate || "vortex:"+gate.Id!=id)yield break;
                if(Jump(n,path) is {} exit)yield return c with {N=exit};
                yield break;
            }
            case RecipeAction.VortexArc:
            {
                if(sim.TouchingVortex(n.P,n.A,0) is not {} gate || "vortex:"+gate.Id!=id)yield break;
                var result=sim.FollowArc(gate,n.P,n.A,n.Hp,command.TravelDistance,coolBeforeMotion:true,marker:aim);
                if(result.Success && result.Minimum>=check.Floor)
                {
                    var step=new RecipeStep(id,"",0,"",result.EndPosition,RecipeAction.VortexArc,n.A,command.TravelDistance);
                    yield return c with {N=n.Next(step,result.Health,result.Minimum)};
                }
                yield break;
            }
        }
    }

    void Migrate(Exchange hub,Exchange.Work job)
    {
        if(job.Price>=check.Room-.0001 || check.Expired)return;
        var route=job.To.Plan.Steps;
        string tag=job.Kind switch {
            Exchange.Boundary.Collect=>"reuse-head",Exchange.Boundary.Portal=>"reuse-portal",_=>"reuse-dry"};
        void Replay(Node n,int start,string source)
        {
            var stack=new Stack<RecipeStep>();
            for(var p=n;p?.Step!=null;p=p.Prev)stack.Push(p.Step);
            Interlocked.Increment(ref hub.Replays);
            check.Try(stack.Concat(route.Skip(start)).ToArray(),lane,source);
        }
        var oldPrice=check.Room;
        Replay(job.From.N,job.To.Begin,tag);
        if(check.Expired || check.Room<oldPrice-.0001)return;
        catalog??=new MaterialChainPlanner(req,field).Stock
            .Select(p=>(p,check.Prices.Price(p.Definition.Id))).ToArray();
        saltLimit=int.MaxValue;
        Interlocked.Increment(ref hub.Repairs);
        var beam=new List<Cursor>{job.From};
        int dry=0,trials=0;
        var nextCost=job.To.Cost;
        for(int i=job.To.Begin;i<route.Count-1 && !check.Expired;i++)
        {
            var cmd=route[i];
            if(cmd.Action==RecipeAction.Ingredient)nextCost-=check.Prices.Price(cmd.IngredientId);
            if(cmd.Action==RecipeAction.Salt)nextCost-=cmd.Amount*check.Prices.Price(cmd.IngredientId);
            var candidates=new List<(Cursor c,double rank)>();
            foreach(var c in beam)
            {
                if(check.Expired)return;
                foreach(var after in Adapt(c,cmd))
                {
                    if(PriceOf(after.N)+nextCost>=check.Room-.0001)continue;
                    var distance=after.N.P.DistanceTo(cmd.ExpectedPosition!.Value);
                    var heading=Math.Abs(TierRules.DeltaAngle(after.N.A,cmd.ExpectedAngle));
                    var left=Math.Abs(after.Remaining.Length-cmd.ExpectedRemainingPathLength!.Value);
                    var rank=distance+.46*left+.018*heading+.04*PriceOf(after.N)+.32*(1-after.N.Hp);
                    candidates.Add((after,rank));
                }
            }
            if(candidates.Count==0)return;
            beam.Clear();
            var used=new HashSet<(int,int,int,int)>();
            foreach(var (c,_) in candidates.OrderBy(t=>t.rank))
            {
                if(!used.Add(((int)Math.Round(c.N.P.X*32),(int)Math.Round(c.N.P.Y*32),
                    (int)Math.Round(TierRules.DeltaAngle(0,c.N.A)*2),(int)Math.Round(c.Remaining.Length*16))))continue;
                beam.Add(c);
                if(beam.Count==6)break;
            }
            bool gate=cmd.Action==RecipeAction.Vortex;
            bool approach=route[i+1].Action==RecipeAction.Collect;
            if(!gate && !approach && !(cmd.ExpectedRemainingPathLength<.0001f &&
                route[i+1].Action==RecipeAction.Ingredient))continue;
            foreach(var c in beam.Take(3))
            {
                if(check.Expired)return;
                if(c.N.P.DistanceTo(cmd.ExpectedPosition!.Value)>1.2f)continue;
                if(gate || dry==0)
                {
                    Archive.Offer(this,c);
                    Interlocked.Increment(ref hub.Seeds);
                }
                if(!gate && !approach && c.N.P.DistanceTo(cmd.ExpectedPosition.Value)>.45f)continue;
                if(trials++>=6)return;
                oldPrice=check.Room;
                Replay(c.N,i+1,tag+"-fit");
                if(check.Room<oldPrice-.0001)return;
            }
            if(gate || ++dry>=3)return;
        }
    }
    public bool TryMigration(bool onlyHead)
    {
        var hub=check.Exchange!;
        hub.Drain();
        if(hub.Take(onlyHead) is not {} job)return false;
        Migrate(hub,job);
        return true;
    }
}
