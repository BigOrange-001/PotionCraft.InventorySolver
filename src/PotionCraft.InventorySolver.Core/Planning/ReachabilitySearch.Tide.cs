using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    internal static bool SupportsCorridors(WorldSnapshot world) =>
        world.Physics.InstantRegeneration && world.Physics.Offset.Length<=1e-6f &&
        world.Physics.Vortex.SpiralThetaPower==1 && world.Physics.Vortex.SpiralStep>=.1f &&
        world.Map.Vortexes.Count!=0 &&
        !world.Map.Zones.Any(z=>z.Kind is ZoneKind.Swamp or ZoneKind.Weak or ZoneKind.Heal);

    private void ExploreTides()
    {
        if (_options.MemoryMiB<512 || _order.PrefersCount || !_request.AllowVortex ||
            _request.Optimization!=OptimizationMode.CostFirst || !SupportsCorridors(_world)) return;
        var map=PrepareTides();
        var variant=_lane.Index+_lane.Round*_lane.Count;
        new Tide(this,map,_options.BudgetSeconds*(variant%3==0?.14:.24),variant).Run();
    }

    private TideMap PrepareTides()
    {
        var shared=_lane.Shared;
        TideMap map;
        lock(shared.TideLock)
        {
            Check();
            map=shared.Tides??=new TideMap(_world,Check);
            shared.Approach??=new Retreat(this,map);
        }
        return map;
    }
    // Near a target inside a ring, Euclidean distance points at the wrong
    // side of the wall. Reverse a crossing as one edge between clear spots:
    // a second step inside bone must not implicitly refill the bottle.
    internal sealed class Retreat
    {
        private const int Side=321,Mid=Side/2;
        private const float Step=.145f;
        private readonly float[] _cost=new float[Side*Side];
        private readonly Point2 _goal;
        internal Retreat(ReachabilitySearch s,TideMap map)
        {
            _goal=s._target;
            var risk=new byte[Side*Side];
            for(int i=0;i<risk.Length;i++)
            {
                if((i&4095)==0)s.Check();
                risk[i]=(byte)map.Zone(Point(i));
            }
            Point2 Point(int i)=>_goal+new Point2(i%Side-Mid,i/Side-Mid)*Step;
            Array.Fill(_cost,float.PositiveInfinity);
            var queue=new RadixDistanceQueue();
            int root=Mid*Side+Mid;
            queue.Push(root,0);
            _cost[root]=0;
            int rounds=0;
            float max=Math.Min(6,.942f/Math.Max(.001f,Math.Abs(s._world.Physics.Strong)));
            while(queue.TryPop(out int i,out var cost))
            {
                if((rounds++&1023)==0)s.Check();
                if(cost>_cost[i])continue;
                var p=Point(i);
                var radial=p-s._world.BasePosition;
                radial=radial/Math.Max(.001f,radial.Length);
                var v=map.Gate(p);
                for(int dy=-1;dy<=1;dy++)
                for(int dx=-1;dx<=1;dx++)
                {
                    if(dx==0&&dy==0) continue;
                    var dir=new Point2(dx,dy);
                    var step=dir.Length*Step;
                    float dot=Point2.Dot(radial,dir)/dir.Length;
                    float price=dot>.905f?.37f:1;
                    for(int k=1;k*step<max;k++)
                    {
                        if((uint)(i%Side+dx*k)>=Side || (uint)(i/Side+dy*k)>=Side)break;
                        int j=i+(dy*Side+dx)*k;
                        if(risk[j]==2)break;
                        bool wall=risk[j]!=0;
                        float fare=k*step*(price+(k>1?.23f:0));
                        if (v!=null && map.Gate(Point(j))==v)fare*=.36f;
                        float need=cost+fare;
                        if(need<_cost[j])
                        {
                            _cost[j]=need;
                            if(!wall)queue.Push(j,need);
                        }
                        if(!wall)break;
                    }
                }
            }
        }
        internal float At(Point2 p,float fallback)
        {
            var d=p-_goal;
            float r=d.Length;
            if(r>=Mid*Step)return fallback;
            var i=Mid+(int)MathF.Round(d.X/Step)+Side*(Mid+(int)MathF.Round(d.Y/Step));
            var c=_cost[i];
            float blend=Math.Min(1,(Mid*Step-r)/5);
            return fallback+blend*(Math.Min(c,r+22)-fallback);
        }
    }
    internal sealed partial class Tide
    {
        // A cut is a position on a paid curve, not a request to buy the next
        // ingredient. Preserve it through pulls, salt, spirals and jumps. Pick
        // the grind only when we actually leave the curve.
        internal sealed class State
        {
            internal State? Parent;
            internal Point2 At;
            internal Material? Active;
            internal Bundle? Queue;
            internal Polyline Path => Queue?.Curve ?? Active!.Path.Full;
            internal bool HasBundle;
            internal VortexDefinition? Gate;
            internal InventoryEntry? Salt;
            internal RecipeAction Action;
            internal float Hp,Low,Heading,Turn,Cursor,Travel;
            internal double Spent;
            internal int Depth,Steps,Grains,Next;
            internal bool Released;
        }

        // Only states generated by these workers on this request are eligible.
        // They can guide the next segment, never set a price bound.
        internal sealed class Bank
        {
            private readonly Dictionary<(int,int,int),(State state,float value)> _entries=new();
            internal void Record(State n,float value,int key)
            {
                var cell=((int)MathF.Round(n.At.X*1.5f),(int)MathF.Round(n.At.Y*1.5f),key);
                lock(_entries)
                {
                    if (_entries.TryGetValue(cell,out var old))
                    {
                        if (old.value<=value) return;
                    }
                    else if(_entries.Count>=4096) return;
                    _entries[cell]=(n,value);
                }
            }
            internal List<(State state,float value)> Read()
            {
                lock(_entries) return _entries.Values.ToList();
            }
        }
        private readonly ReachabilitySearch _s;
        private readonly SearchDiagnostics _stats;
        private readonly TideMap _map;
        private readonly Random _rng;
        private readonly Point2 _origin,_target;
        private readonly WorldSnapshot _world;
        private readonly SharedParetoPool _pool;
        private readonly MinPriorityQueue<State> _open=new(),_cuts=new();
        private readonly Prefix? _anchor;
        private readonly Point2? _joinTarget;
        private readonly IngredientUsage _used;
        private readonly Bank _bank;
        private readonly int _variant;
        private readonly PassageField? _passage;
        private readonly bool _steer;
        private readonly Dictionary<(int,int,int,int),float> _seen=new();
        private readonly Material[] _choices;
        private readonly (InventoryEntry item,float unit)[] _salt;
        private readonly float _weight,_scale,_reserve,_harm,_noise;
        private readonly int _capacity;
        private readonly EconomyField? _prices;
        private readonly List<VortexDefinition> _via=new();
        private readonly List<float> _remaining=new();
        private double _limit;
        private readonly Stopwatch _clock=Stopwatch.StartNew();
        private readonly double _seconds;

        internal Tide(ReachabilitySearch s,TideMap map,double seconds,int variant,Corridor? corridor=null)
        {
            _corridor=corridor;
            _anchor=corridor?.Head;
            _bank=s._lane.Shared.TideBank; _variant=variant;
            _s=s; _map=map; _stats=s._stats; _world=s._world;
            _origin=_world.BasePosition; _target=s._target; _pool=s._lane.Shared.Pool!;
            _rng=new Random(unchecked(variant*7919+839));
            _seconds=seconds;
            if(corridor?.ResumePlan is {} resume && LiveGate(resume,corridor.Head) is {} entry)
            {
                _anchor=entry.head;
                _live=entry.root;
            }
            _capacity=Math.Clamp(s._options.MemoryMiB/s._lane.Count*730,6000,190000);
            _weight=1.8f+Noise()*2.6f;
            var plan=corridor!=null ? null : Enumerable.Range(1,Math.Min(s._options.MaxIngredients,SharedParetoPool.MaxCount))
                .Select(i=>_pool.At(i)?.Plan).OfType<RecipePlan>()
                .Where(p=>p.PredictedTier==s._goal && p.MaterialCost?.Complete==true)
                .OrderBy(p=>p.MaterialCost!.Added).FirstOrDefault();
            if(plan!=null && variant%3!=0 && variant%4==2 && LiveGate(plan) is {} live)
            {
                _anchor=live.head;
                _live=live.root;
                CollectTargets(plan);
                _joins.RemoveAll(j=>j.count+_anchor.Depth>s._options.MaxIngredients ||
                    j.price+_anchor.Cost>=plan.MaterialCost!.Added-.00001);
                if(_joins.Count>0)_joinTarget=_joins[_rng.Next(_joins.Count)].at;
            }
            if (plan!=null && variant%3==0)
            {
                // Optimize different lengths of the last approach independently.
                // A prefix must end with no pending curve, and pass full replay.
                var options=s.Anchors(plan,plan.IngredientCount-1,default);
                if(options.Count>0)
                {
                    int end=options.Count;
                    int start=Math.Max(0,end-6);
                    _anchor=options[_rng.Next(start,end)];
                }
            }
            // The cheapest verified candidate of this request describes a
            // traversable corridor even if its material choices were poor.
            // Route other workers independently; no checkpoint is mandatory.
            _used=_anchor?.Used ?? new IngredientUsage(s._request.Snapshot.Brew!.UsedComponents
                .Where(i=>i.IsIngredient).ToDictionary(i=>i.Id,i=>i.Count),s._materials.Select(m=>m.Id).ToArray());
            if (_anchor==null && plan!=null && variant%7!=0)
            {
                CollectTargets(plan);
                if (_joins.Count>0 && variant%4==0)
                {
                    // Aim some workers directly at intermediate stops. Passing
                    // through every observed portal is optional.
                    var j=_joins[_rng.Next(_joins.Count)];
                    _joinTarget=j.at;
                }
                foreach(var step in plan.Steps)
                {
                    if (step.Action!=RecipeAction.VortexArc && step.Action!=RecipeAction.Vortex)continue;
                    var gate=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==step.IngredientId);
                    if (gate!=null && !_via.Contains(gate) && (Noise()<.83f || variant%2==0))_via.Add(gate);
                }
                _remaining.Add(0);
                for(int j=_via.Count-1;j>=0;j--)
                {
                    var end=j+1<_via.Count?_via[j+1].EntryCenter:_target;
                    float distance=_via[j].EntryCenter.DistanceTo(end);
                    _remaining.Insert(0,_remaining[0]+distance+1.25f);
                }
            }
            _bundles=(variant%3!=0 || corridor?.ResumePlan!=null) && s._materials.Length>1;
            _steer=variant%3!=0;
            _passage=variant%2==0 ? s._lane.Shared.Passages : null;
            _scale=2.2f+Noise()*4.4f;
            _noise=.3f+Noise()*1.65f;
            _reserve=s._request.SafeOnly ? .022f+.09f*Noise() : .005f;
            _harm=Math.Abs(_world.Physics.Strong);
            if (variant%3!=0) _prices=s._lane.Shared.TerrainPrices ?? s._lane.Shared.Prices;
            var salts=_world.Salts;
            _salt=s._request.AllowRotationSalts && !s._order.ForbidsSalts ?
                s._request.Snapshot.Inventory.Select(i=>(item:i,unit:i.Id==salts.SunId ?
                    salts.SunDeltaDegrees : i.Id==salts.MoonId ? salts.MoonDeltaDegrees : 0))
                .Where(e=>e.item.Count>0 && e.item.PriceKnown && Math.Abs(e.unit)>.0001f).ToArray() :
                Array.Empty<(InventoryEntry,float)>();
            _choices=s._materials.Where(m=>!m.Path.Definition.IsTeleportation && m.Price>0 &&
                m.Path.Full.Length>.02f).ToArray();
        }

        private float Noise() => (float)_rng.NextDouble();
        private float Left(Point2 p,int via)
        {
            if (_joinTarget is {} stop)return p.DistanceTo(stop);
            if (via>=_via.Count)return Left(p);
            return p.DistanceTo(_via[via].EntryCenter)+_remaining[via];
        }
        private float Left(Point2 p)
        {
            float d=p.DistanceTo(_target);
            if (_corridor?.Interior==true) return d;
            var e=_passage?.At(p) ?? _prices?.At(p)??float.PositiveInfinity;
            float guide=e<1500 ? .36f*d+.45f*e : d;
            return _variant%3!=1 ? guide : _s._lane.Shared.Approach!.At(p,guide);
        }
        private bool Move(Point2 p,float distance,ref float hp,ref float low)
        {
            int zone=_map.Zone(p);
            if (zone==0) { hp=1; return true; }
            if (zone==2) return false;
            hp-=_harm*distance;
            low=Math.Min(low,hp);
            return hp>_reserve;
        }

        internal void Run()
        {
            if(_corridor?.ResumePlan!=null && _live==null)return;
            var brew=_s._request.Snapshot.Brew!;
            var root=new State{At=brew.Position,Hp=brew.Health,Low=brew.Health,Heading=brew.Angle,Released=true};
            if(_anchor!=null)root=new State { At=_anchor.Position,Hp=_anchor.Health,Low=_anchor.Health,
                Heading=_anchor.Angle,Spent=_anchor.Cost,Depth=_anchor.Depth,Released=true };
            if(_live!=null)
            {
                _stats.LiveGateStarts++;
                root=_live;
                _packed.Push(root,0);
            }
            else _open.Push(root,0);
            _limit=Math.Min(_s._options.GoldLimit+.00001,_pool.GoalGold(_s._goal)-.00001);
            if (_corridor!=null && _live==null) BuildReverse();
            if(_bundles)StartBundles(root);
            if (_anchor==null && _via.Count>0 && _s._lane.Round>0 && _variant%5!=0) Resume();
            int picked=0;
            bool Next(out State n) => (++picked%4==0 && _packed.TryPop(out n,out _)) ||
                (picked%3!=0 && _cuts.TryPop(out n,out _)) || _open.TryPop(out n,out _) ||
                _cuts.TryPop(out n,out _) || _packed.TryPop(out n,out _);
            while (Next(out var node) && _clock.Elapsed.TotalSeconds<_seconds)
            {
                _s.Check();
                _limit=Math.Min(_s._options.GoldLimit+.00001,_pool.GoalGold(_s._goal)-.00001);
                if (node.Spent>=_limit) continue;
                if (_seen.Count>_capacity) return;
                if (_open.Count>_capacity) _open.KeepBest(_capacity/2);
                if (_packed.Count>_capacity/2) _packed.KeepBest(_capacity/4);
                if (_cuts.Count>_capacity) _cuts.KeepBest(_capacity/2);
                _stats.TideExpanded++;
                if(node.At.DistanceTo(_target)<10) _stats.TideNear++;
                if (node.Released) { _stats.TideFree++; Reconnect(node); }
                var gate=_map.Gate(node.At);
                if (_anchor==null && !node.HasBundle && gate!=null && node.Steps>0 && node.Action!=RecipeAction.Salt)
                {
                    var reach=node.Released ? 0 : (node.Active!.Path.Full.End-node.Active.Path.Full.AtDistance(node.Cursor)).Length;
                    float value=(float)node.Spent+.046f*node.Steps+.85f*(1-node.Low)+.37f*(1-node.Hp)-reach*1.25f;
                    _bank.Record(node,value,node.Released?0:1+Array.IndexOf(_choices,node.Active!));
                }
                if (_bundles && !node.Released)
                {
                    if (gate!=null) InvertRegion(node,gate);
                    if (CanBundle(node,gate)) Extend(node,gate);
                }
                if (gate!=null && node.Action!=RecipeAction.VortexArc && node.Action!=RecipeAction.Vortex)
                    Swirl(node,gate);
                if ((node.Parent!=null || _anchor!=null) && node.Action!=RecipeAction.Pour && node.Action!=RecipeAction.Salt && (gate!=null || node.Released || node.Action==RecipeAction.Ingredient || node.At.DistanceTo(_target)<10))
                    Pulls(node,gate);
                if (!node.Released)
                {
                    Stroke(node,node.Active!,true);
                    if (_steer && _salt.Length>0 && (node.Action==RecipeAction.Ingredient ||
                        node.Queue!=null && node.Action==RecipeAction.Stir) && Noise()<.21f) Steer(node);
                    continue;
                }
                if (node.Depth>=Math.Min(_s._options.MaxIngredients,SharedParetoPool.MaxCount)) continue;
                foreach(var m in _choices)
                {
                    if (m.Price+node.Spent>=_limit) break;
                    _used.TryGetValue(m.Id,out int count);
                    if (m.Limit<=node.Depth+count && Used(node,m)+count>=m.Limit) continue;
                    Stroke(node,m,false);
                }
            }
        }

        private static int Used(State node,Material m)
        {
            int count=0;
            for (State? p=node;p?.Parent!=null;p=p.Parent)
                if (p.Action==RecipeAction.Ingredient && p.Active==m) count++;
            return count;
        }

        private bool CanPour(Point2 p,float hp)
        {
            float d=Point2.Dot(p-_target,_s._axis);
            float low=hp;
            for(float t=.055f;t<d;t+=.055f)
                if(!Move(p-_s._axis*t,.055f,ref hp,ref low))return false;
            return true;
        }

        private State? Offer(State parent,Point2 at,RecipeAction action,float travel,float hp,float low,
            Material? m,float cursor,bool released,float heading,float turn,VortexDefinition? v=null,
            InventoryEntry? salt=null,int grains=0,Bundle? append=null)
        {
            var buy=action==RecipeAction.Ingredient;
            var queue=buy?append:released?null:parent.Queue;
            double spent=parent.Spent+(buy?m!.Price:0)+(salt?.BasePrice??0)*grains;
            if(spent>=_limit)return null;
            int depth=parent.Depth+(buy?1:0);
            float gap=_s.RayGap(at);
            bool terminal=gap<.048f && CanPour(at,hp);
            int next=parent.Next;
            if (next<_via.Count && at.DistanceTo(_via[next].ColliderCenter)<=
                _via[next].ColliderRadius+_world.Physics.Radius+.08f)next++;
            float left=Left(at,next);
            int kind=0,segment=0;
            if(!released)
            {
                var path=queue?.Curve ?? m!.Path.Full;
                var a=path.AtDistance(cursor);
                var t=path.End-a;
                if(turn!=0)t=t.Rotate(turn);
                left=Math.Min(left,Left(at+t,next)+.04f);
                kind=queue?.Key ?? (Array.IndexOf(_choices,m!)+1);
                segment=(int)(cursor*1.6f)+4096*(int)MathF.Round(turn*2);
            }
            var key=((int)MathF.Round(at.X*_scale),(int)MathF.Round(at.Y*_scale),kind+next*(_choices.Length+1),segment);
            float quality=(float)spent+(_bundles?0:.17f*parent.Steps)+.62f*(1-hp)+.5f*(1-low)+.07f*Math.Abs(TierRules.DeltaAngle(heading,_world.BaseAngle));
            if(_corridor!=null) quality+=_corridor.Penalty(parent,buy?m:null,depth);
            bool duplicate=_seen.TryGetValue(key,out var prior) && prior<=quality+.0001f;
            if (duplicate && (!terminal || gap>.011f)) return null;
            if (!duplicate)_seen[key]=quality;
            var n=new State { Parent=parent,At=at,Active=m,Action=action,Travel=travel,Gate=v,Hp=hp,
                Queue=queue,HasBundle=queue!=null || parent.HasBundle,
                Low=low,Heading=heading,Turn=turn,Cursor=cursor,Spent=spent,Depth=depth,Next=next,
                Steps=parent.Steps+1,Released=released,Salt=salt,Grains=grains };
            if(terminal && depth>0 && (released || _corridor?.Interior!=true)) Verify(n);
            if(duplicate)return null;
            var score=quality+_weight*left+Noise()*_noise;
            if (_map.Zone(at)!=0) score+=.95f*(1-hp);
            if (_map.Gate(at) is {} aperture)
            {
                var field=_world.Motion.Field(aperture);
                if (field.CanEnter(at))
                {
                    // Rank by what a free transfer buys downstream. Neither
                    // this value nor the field enters a cost bound or replay.
                    float onward=field.CanTeleport ? Left(aperture.ExitCenter,next) : left;
                    if (!released && _bundles && field.At(at)==VortexAccess.Free)
                    {
                        var aim=next<_via.Count?_via[next].EntryCenter:_target;
                        if (field.TrySuffix(n.Path,cursor,turn,aim,out _,out _))
                            onward=Math.Min(onward,Left(aim,next));
                    }
                    score-=_weight*Math.Max(0,left-onward);
                }
            }
            if(released) _open.Push(n,score);
            else if(queue!=null) _packed.Push(n,score);
            else _cuts.Push(n,score+(action==RecipeAction.Salt?.16f:0));
            return n;
        }

        private List<RecipeStep> Instructions(State n)
        {
            _s.Check();
            var stack=new Stack<State>();
            for(var p=n;p.Parent!=null;p=p.Parent) stack.Push(p);
            var steps=new List<RecipeStep>(stack.Count);
            if (_anchor!=null)steps.AddRange(_anchor.Steps);
            int first=-1;
            foreach(var p in stack)
            {
                var action=p.Action;
                if(action==RecipeAction.Ingredient || action==RecipeAction.Stir)
                {
                    var m=p.Active!;
                    if(action==RecipeAction.Ingredient && p.Queue is {} bundle)
                    {
                        steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,bundle.Grind,"投料，保留余路",
                            p.At,action,p.Heading,queueOnly:true));
                        continue;
                    }
                    if(action==RecipeAction.Ingredient) first=steps.Count;
                    steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,action==RecipeAction.Ingredient?1:0,
                        p.Released?"冷锅搅到底":"搅至标记处",p.At,action,p.Heading,p.Travel,p.Released));
                    if(p.Released && (action==RecipeAction.Ingredient || p.Parent!.Queue==null))
                    {
                        var g=m.Path.GrindAtArc(p.Cursor);
                        var put=steps[first];
                        steps[first]=new RecipeStep(m.Id,put.Name,g,put.Instruction,put.ExpectedPosition,
                            put.Action,put.ExpectedAngle,put.TravelDistance,put.StirToEnd);
                    }
                }
                else if(action==RecipeAction.Pour)
                    steps.Add(new RecipeStep("base:"+_s._request.Snapshot.BaseId,"倒基底",0,
                        "倒到标记处",p.At,action,p.Heading,p.Travel));
                else if(action==RecipeAction.Salt)
                    steps.Add(new RecipeStep(p.Salt!.Id,p.Salt.Name,0,"旋转剩余路径",p.At,action,p.Heading,amount:p.Grains));
                else if(action==RecipeAction.Vortex) steps.Add(_s.PortalStep(p.Gate!,p.Heading));
                else steps.Add(new RecipeStep("vortex:"+p.Gate!.Id,"漩涡转向",0,"沿漩涡转至标记处",p.At,action,p.Heading,p.Travel));
            }
            return steps;
        }

        // Resample a corridor learned during the current call. A queued
        // material is still free to choose its final grind after resuming.
        private void Resume()
        {
            var i=_rng.Next(_via.Count);
            var v=_via[i];
            var seeds=_bank.Read().Where(x=>_map.Gate(x.state.At)==v)
                .Select(x=>(x.state,score:x.value+Noise()*5f)).OrderBy(x=>x.score).Take(32);
            foreach(var item in seeds)
            {
                var p=item.state;
                var steps=Instructions(p);
                var plan=new RecipePlan(_s._request.Snapshot.Sequence,_s._request.Target.Id,steps,"");
                float hp=0,low=1;
                int completed=0;
                var probe=RecipeReplay.Run(_s._request,plan,simulator:_s._sim,checkpoint:_s.Check,
                    followArcMarkers:false,observe:(index,_,_,h,__)=>{hp=h;completed=index+1;},
                    onDamage:(_,h)=>low=Math.Min(low,h));
                if (completed!=steps.Count || low<=_s.RequiredReserve || probe.Position.DistanceTo(p.At)>.09f ||
                    _map.Gate(probe.Position)!=v) continue;
                var seed=new State { At=probe.Position,Hp=hp,Low=low,Heading=probe.Angle,Parent=p.Parent,
                    Active=p.Active,Action=p.Action,Travel=p.Travel,Gate=p.Gate,Released=p.Released,
                    Cursor=p.Cursor,Turn=p.Turn,Spent=p.Spent,Depth=p.Depth,Steps=p.Steps,Next=i+1 };
                _stats.TideSeeds++;
                if(seed.Released)_open.Push(seed,0);else _cuts.Push(seed,0);
            }
        }

        private readonly List<(Point2 at,RecipeStep[] suffix,double price,int count)> _joins=new();
        private readonly HashSet<(int,int,int,int)> _attempted=new();
        private int _probes;

        private void CollectTargets(RecipePlan plan)
        {
            if (plan.Steps.Any(s=>s.Action==RecipeAction.VortexPulse))return;
            double price=0;
            int count=0;
            for(int i=plan.Steps.Count-2;i>0;i--)
            {
                var step=plan.Steps[i];
                if (step.Action==RecipeAction.Ingredient)count++;
                if (step.Action is RecipeAction.Ingredient or RecipeAction.Salt)
                    price+=step.Amount*_s._prices.Price(step.IngredientId);
                var previous=plan.Steps[i-1];
                if(count==0 || previous.ExpectedRemainingPathLength is not <=.0001f ||
                    previous.ExpectedPosition is not {} at) continue;
                _joins.Add((at,plan.Steps.Skip(i).Take(plan.Steps.Count-i-1).ToArray(),price,count));
            }
        }

        // Match a cheaper prefix to any empty-queue stop of a verified plan
        // of the same request. Recover the exact position by sliding controls.
        private void Reconnect(State n)
        {
            if(_probes>=96 || _joins.Count==0 || n.Depth==0) return;
            for(int i=0;i<_joins.Count;i++)
            {
                var j=_joins[i];
                if(j.price+n.Spent>=_limit || n.Depth+j.count>_s._options.MaxIngredients)continue;
                var delta=n.At-j.at;
                float error=delta.Length;
                if (error>1.12f || error>.15f && Noise()>.17f ||
                    !_attempted.Add((i,(int)MathF.Round(delta.X*9),(int)MathF.Round(delta.Y*9),(int)(n.Spent*2)))) continue;
                _stats.TideTrials++;
                var steps=Instructions(n);
                int cut=steps.Count;
                steps.AddRange(j.suffix);
                bool ok=false;
                if(error<.19f)
                {
                    var r=_s.Replay(steps);
                    if (_s._trace.Count==steps.Count)
                        ok=_s.Finish(_s._trace.ToArray(),r.Position,r.Angle);
                }
                _probes++;
                var index=_s._fitIndex??=_s._materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
                if(!ok && !steps.Any(a=>a.Action==RecipeAction.Ingredient && !index.ContainsKey(a.IngredientId)))
                    ok=_s.RestoreJoin(steps.ToArray(),index,cut,j.at,_rng,false);
                if(!ok)continue;
                Publish();
                break;
            }
        }

        private void Verify(State n)
        {
            var steps=Instructions(n);
            _stats.TideTrials++;
            if (!_s.Finish(steps.ToArray(),n.At,n.Heading)) return;
            Publish();
        }

        private void Publish()
        {
            // Another worker may already have published a cheaper candidate.
            // Count only plans actually admitted to the shared pool.
            if (_s._hit==null) return;
            if (_s.PublishWaveHit(_s._hit))
            {
                _stats.TideWins++;
                if(_corridor!=null) _stats.CorridorWins++;
                if(_s._hit.Plan.Steps.Any(step=>step.QueueOnly)) _stats.BundleWins++;
            }
            _stats.GeometrySolved=true;
            _s._hit=null;
            _limit=Math.Min(_limit,_pool.GoalGold(_s._goal)-.00001);
        }

        private void Stroke(State n,Material m,bool resume)
        {
            var a=resume?RecipeAction.Stir:RecipeAction.Ingredient;
            float start=resume?n.Cursor:0,turn=resume?n.Turn:0;
            var path=resume?n.Path:m.Path.Full;
            if(start>=path.Length-.001f) return;
            var pivot=path.AtDistance(start);
            var length=path.Length;
            // A queued grind was fixed at purchase. An intermediate cut must
            // preserve the unused movement on every component of the queue.
            var min=resume && n.Queue!=null?length:m.Path.Definition.UngroundFraction*length;
            float hp=n.Hp,low=n.Low;
            int segment=1;
            var prev=n.At;
            float old=start,settle=min+Noise()*.45f,cut=start+Noise()*1.4f+.25f;
            var gate=_map.Gate(prev);
            bool aim=(!resume || n.Queue!=null && n.Action==RecipeAction.Ingredient) &&
                _steer && _salt.Length>0 && _variant%4!=0;
            VortexDefinition? missed=null;
            float miss=float.PositiveInfinity,arrival=0;
            float stride=.09f;
            float side=Point2.Cross(_s._axis,prev-_target);
            var rot=turn==0 ? new Point2(1,0) : new Point2(1,0).Rotate(turn);
            for(float t=start+stride;;t+=stride)
            {
                var u=Math.Min(length,t);
                var diff=path.Advance(u,ref segment)-pivot;
                var p=n.At+new Point2(diff.X*rot.X-diff.Y*rot.Y,diff.X*rot.Y+diff.Y*rot.X);
                if(_reverse!=null && u>=min && n.Queue==null && (resume ? n.Depth : n.Depth+1)<_s._options.MaxIngredients)
                    CrossBack(n,m,a,turn,start,old,u,min,prev,p,hp,low);
                var inside=_map.Gate(p,out var nearby);
                var contact=inside??gate??nearby;
                if (contact!=null && (inside!=gate || inside==null &&
                    ClipsDisk(prev-contact.ColliderCenter,p-prev,contact.ColliderRadius+_world.Physics.Radius)))
                {
                    var center=contact.ColliderCenter;
                    float reach=contact.ColliderRadius+_world.Physics.Radius;
                    var x=prev-center;
                    float amount=DiskCut(x,p-prev,reach,gate==null);
                    var touch=old+amount*(u-old);
                    var point=prev+(p-prev)*amount;
                    float h=hp,l=low;
                    if (touch>start+.015f && touch<length-.004f && Move(point,touch-old,ref h,ref l))
                    {
                        _stats.TideEdges++;
                        Offer(n,point,a,touch-start,h,l,m,touch,false,n.Heading,turn);
                        if(touch>=min)Offer(n,point,a,touch-start,h,l,m,touch,true,n.Heading,turn);
                    }
                }
                if (aim && nearby!=null && gate==null && inside==null && u>start+.35f)
                {
                    float gap=p.DistanceTo(nearby.ColliderCenter)-(nearby.ColliderRadius+_world.Physics.Radius);
                    if (gap<miss) { missed=nearby; miss=gap; arrival=u; }
                }
                var cross=Point2.Cross(_s._axis,p-_target);
                if (side*cross<=0 && Math.Abs(side-cross)>.00001f && Point2.Dot(p-_target,_s._axis)>-.1f)
                {
                    float f=side/(side-cross);
                    float at=old+f*(u-old);
                    var point=prev+(p-prev)*f;
                    float h=hp,l=low;
                    if(at>start+.01f && Move(point,at-old,ref h,ref l))
                        Offer(n,point,a,at-start,h,l,m,at,false,n.Heading,turn);
                }
                if(!Move(p,u-old,ref hp,ref low)) break;
                bool last=u==length;
                bool near=p.DistanceTo(_target)<2;
                if (last || u>=settle || near && u>=min && u>=cut || inside!=null && u>=min && u>=cut)
                {
                    if(u-start>.004f)Offer(n,p,a,u-start,hp,low,m,u,true,n.Heading,turn);
                    settle=u+.48f+Noise()*.45f;
                }
                if(!last && u>=cut && u<length-.06f)
                {
                    if (inside!=null || near || (!resume || n.Action!=RecipeAction.Stir || n.At.DistanceTo(_target)<10) &&
                        (n.At.DistanceTo(_target)<length+.1f || Noise()<.022f))
                        Offer(n,p,a,u-start,hp,low,m,u,false,n.Heading,turn);
                    cut=u+(inside!=null || p.DistanceTo(_target)<8?.35f+Noise()*.4f:1.4f+Noise());
                }
                if(last) break;
                side=cross; old=u; prev=p; gate=inside;
            }
            if(missed!=null)AimAtRim(n,m,missed,arrival);
        }

        private void Swirl(State n,VortexDefinition v)
        {
            float hp=n.Hp,low=n.Low;
            var r=n.At.DistanceTo(v.EntryCenter);
            var k=_world.Physics.Vortex.SpiralStep/(2*MathF.PI);
            var last=n.At;
            float prev=0,next=.085f+Noise()*.23f;
            for(float theta=.049f;theta*k<r-.12f;theta+=.049f)
            {
                var pos=v.EntryCenter+(n.At-v.EntryCenter).Rotate(-theta*(180/MathF.PI))*(1-k*theta/r);
                var ds=pos.DistanceTo(last);
                if (!Move(pos,ds,ref hp,ref low)) return;
                prev+=ds;
                if(prev>=next)
                {
                    if (_s.PredictArc(n.At,v,theta,out _,out var distance))
                        Offer(n,pos,RecipeAction.VortexArc,distance,hp,low,n.Active,n.Cursor,n.Released,n.Heading,n.Turn,v);
                    next=prev+.21f+Noise()*.28f;
                }
                last=pos;
            }
            if (n.At.DistanceTo(v.ExitCenter)>.04f)
                Offer(n,v.ExitCenter,RecipeAction.Vortex,0,1,low,n.Active,n.Cursor,n.Released,n.Heading,n.Turn,v);
        }

        // Pick the amount of water *before* consuming more of this
        // curve. Check both legs against walls, including the health
        // carried out of the first leg. The final pull is handled by Finish.
        private void Intercept(State n,Point2 unit,float max)
        {
            var path=n.Path;
            float available=path.Length-n.Cursor;
            if(available<.09f || _s.RayGap(n.At)>available+.05f) return;
            var start=path.AtDistance(n.Cursor);
            float previous=-1;
            for(float u=path.Length;u>n.Cursor+.08f;u-=.13f)
            {
                var arm=path.AtDistance(u)-start;
                if(n.Turn!=0)arm=arm.Rotate(n.Turn);
                if(!IntersectReturn(n.At,arm,_target,_s._axis,unit,max,out float d) || Math.Abs(previous-d)<.05f)
                    continue;
                var at=n.At+unit*d;
                var spin=BrewingSimulator.PourRotation(n.At,at,_origin,n.Heading,_world.BaseAngle,_world.PourDegreesPerUnit);
                var turn=n.Turn+(_s._request.RotatePathOnPour?spin:0);
                var end=at+(turn==n.Turn?arm:arm.Rotate(turn-n.Turn));
                if(_s.RayGap(end)>.038f || !CanPour(end,1))continue;
                float hp=n.Hp,low=n.Low;
                bool alive=true;
                for(float t=0;t<d;)
                {
                    float x=Math.Min(d,t+.055f);
                    if(!Move(n.At+unit*x,x-t,ref hp,ref low)){alive=false;break;}
                    t=x;
                }
                if(!alive)continue;
                float final=hp,floor=low;
                int ix=1;
                for(float t=n.Cursor;t<u;)
                {
                    float x=Math.Min(u,t+.055f);
                    var v=path.Advance(x,ref ix)-start;
                    if(!Move(at+(turn==0?v:v.Rotate(turn)),x-t,ref final,ref floor)){alive=false;break;}
                    t=x;
                }
                if(!alive || !CanPour(end,final)) continue;
                previous=d;
                var pour=new State {At=at,Parent=n,Active=n.Active,Hp=hp,Low=low,Spent=n.Spent,Queue=n.Queue,HasBundle=n.HasBundle,
                    Action=RecipeAction.Pour,Heading=n.Heading+spin,Turn=turn,Travel=d,Cursor=n.Cursor,
                    Depth=n.Depth,Next=n.Next,Steps=n.Steps+1};
                Offer(pour,end,RecipeAction.Stir,u-n.Cursor,final,floor,n.Active,u,false,pour.Heading,turn);
                if(n.Spent>=_limit)return;
            }
        }

        private void Pulls(State n,VortexDefinition? gate)
        {
            var delta=_origin-n.At;
            var length=delta.Length;
            if(length<.04f)return;
            var unit=delta/length;
            float hp=n.Hp,low=n.Low;
            float next=.05f+Noise()*(gate==null?.62f:.21f);
            float max=Math.Min(length,gate==null ? 6.5f : 4.6f);
            if (_bundles || gate!=null)
            {
                var field=_world.Motion;
                var aim=n.Next<_via.Count?_via[n.Next].EntryCenter:_target;
                var exact=field.Closest(n.At,aim);
                float d=exact.DistanceTo(n.At);
                if (d>.04f)
                {
                    var p=field.Pour(n.At,n.Heading,d,out var spin);
                    // A forecast alone never grants a free transition.
                    float life=n.Hp,floor=n.Low;
                    bool ok=true;
                    for(float t=0;t<d;)
                    {
                        float x=Math.Min(t+.055f,d);
                        if(!Move(n.At+unit*x,x-t,ref life,ref floor)) { ok=false; break; }
                        t=x;
                    }
                    if(ok) Offer(n,p,RecipeAction.Pour,d,life,floor,n.Active,n.Cursor,n.Released,
                        n.Heading+spin,n.Turn+(_s._request.RotatePathOnPour?spin:0));
                }
            }
            if (!n.Released && n.At.DistanceTo(_target)<12 && (_anchor!=null || Noise()<.12f))
                Intercept(n,unit,max);
            float before=0;
            for(float d=.08f;d<max;d+=.08f)
            {
                var point=n.At+unit*d;
                if(_reverse!=null && n.Released && n.Depth<_s._options.MaxIngredients)
                    CrossBack(n,null,RecipeAction.Pour,0,0,before,d,0,n.At+unit*before,point,hp,low);
                if(!Move(point,d-before,ref hp,ref low)) break;
                var v=_map.Gate(point);
                if (d>=next || v!=gate)
                {
                    var turn=BrewingSimulator.PourRotation(n.At,point,_origin,n.Heading,_world.BaseAngle,_world.PourDegreesPerUnit);
                    Offer(n,point,RecipeAction.Pour,d,hp,low,n.Active,n.Cursor,n.Released,n.Heading+turn,
                        n.Turn+(_s._request.RotatePathOnPour?turn:0));
                    next=d+(v!=null?.19f+Noise()*.24f:!n.Released?.22f+Noise()*.45f:.63f+Noise()*.98f);
                }
                gate=v;
                before=d;
            }
        }

        // A near miss can occur far from the final target. Back out the
        // salt interval at several earlier cuts of this paid curve, before
        // the ordinary queue has a chance to drop the unrotated prefix.
        private void AimAtRim(State n,Material m,VortexDefinition rim,float arrival)
        {
            bool queued=!n.Released;
            var path=queued?n.Path:m.Path.Full;
            var contact=path.AtDistance(arrival);
            var center=rim.ColliderCenter-n.At;
            float radius=rim.ColliderRadius+_world.Physics.Radius;
            float cursor=0,hp=n.Hp,low=n.Low;
            int segment=1;
            for(int k=0;k<3;k++)
            {
                var cut=arrival*(.07f+.31f*k+.12f*Noise());
                var pivot=path.AtDistance(cut);
                var arm=contact-pivot;
                foreach(var (salt,unit) in _salt)
                {
                    int max=Math.Min(salt.Count,(int)MathF.Ceiling(6/Math.Abs(unit)));
                    if (!ContactDoses(arm,center-pivot,radius,unit,max,out var lo,out var hi)) continue;
                    int grains=lo;
                    // If one extra grain gives appreciably more clearance,
                    // keep both cost-first and margin-first workers.
                    if (lo<hi && _variant%2==1 && arm.Rotate(lo*unit).DistanceTo(center-pivot)>radius-.008f)
                        grains++;
                    if (n.Spent+(queued?0:m.Price)+grains*salt.BasePrice>=_limit || grains>GrainsLeft(n,salt))continue;
                    while(cursor<cut)
                    {
                        var u=Math.Min(cut,cursor+.075f);
                        if (!Move(n.At+path.Advance(u,ref segment),u-cursor,ref hp,ref low))return;
                        cursor=u;
                    }
                    var split=queued?Motion(n,RecipeAction.Stir,n.At+pivot,cut,hp,low,cut):
                        new State{Parent=n,At=n.At+pivot,Hp=hp,Low=low,Depth=n.Depth+1,HasBundle=n.HasBundle,
                        Action=RecipeAction.Ingredient,Heading=n.Heading,Spent=n.Spent+m.Price,
                        Active=m,Cursor=cut,Travel=cut,Steps=n.Steps+1,Next=n.Next};
                    float angle=unit*grains;
                    _stats.TideTurns++;
                    Offer(split,split.At,RecipeAction.Salt,0,hp,low,m,cut,false,n.Heading+angle,angle,null,salt,grains);
                }
            }
        }

        private int GrainsLeft(State n,InventoryEntry salt)
        {
            int left=_anchor==null?salt.Count:AvailableDose(salt,_anchor.Steps);
            for(State? q=n;q!=null;q=q.Parent) if(q.Salt==salt)left-=q.Grains;
            return left;
        }

        private void Steer(State n)
        {
            var path=n.Path;
            var start=path.AtDistance(n.Cursor);
            foreach(var (salt,unit) in _salt)
            {
                var max=Math.Min(salt.Count,(int)MathF.Ceiling(6/Math.Abs(unit)));
                max=Math.Min(max,60);
                if (max<=0 || n.Spent+salt.BasePrice>=_limit) continue;
                int choice=_rng.Next(1,max+1);
                float reach=path.Length-n.Cursor;
                foreach(var v in _world.Map.Vortexes)
                {
                    var center=v.ColliderCenter-n.At;
                    var rad=v.ColliderRadius+_world.Physics.Radius;
                    if(center.Length>reach+rad || center.Length<rad)continue;
                    for(float d=reach;d>.08f;d-=.24f)
                    {
                        var arm=path.AtDistance(n.Cursor+d)-start;
                        if(n.Turn!=0)arm=arm.Rotate(n.Turn);
                        if (arm.DistanceTo(center)<=rad ||
                            !ContactDoses(arm,center,rad,unit,max,out int lo,out int hi)) continue;
                        choice=Noise()<.5f?lo:_rng.Next(lo,hi+1);
                        break;
                    }
                }
                if (choice>GrainsLeft(n,salt)) continue;
                float spin=unit*choice;
                _stats.TideTurns++;
                Offer(n,n.At,RecipeAction.Salt,0,n.Hp,n.Low,n.Active,n.Cursor,false,n.Heading+spin,n.Turn+spin,null,salt,choice);
            }
        }
    }

    // Translate a paid suffix by pouring water at its start. Intersect
    // that line with the outward ray of the goal, then pour back to it.
    internal static bool IntersectReturn(Point2 at,Point2 arm,Point2 goal,Point2 axis,Point2 unit,
        float max,out float pull)
    {
        float det=Point2.Cross(axis,unit);
        var error=at+arm-goal;
        pull=Math.Abs(det)<.00001f ? -Point2.Dot(error,unit) : -Point2.Cross(axis,error)/det;
        if (pull<.012f || pull>max) return false;
        var rest=error+unit*pull;
        return Point2.Dot(rest,axis)>=-.012f && Math.Abs(Point2.Cross(rest,axis))<.012f;
    }

    internal static bool ClipsDisk(Point2 from,Point2 delta,float radius)
    {
        float a=Point2.Dot(delta,delta);
        float b=-Point2.Dot(from,delta);
        if (b<=0 || b>=a) return false;
        var nearest=from+delta*(b/a);
        return Point2.Dot(nearest,nearest)<=radius*radius;
    }

    // Root of the line/disk quadratic, biased by a tiny travel tolerance
    // toward the interior. Never shrink the full capture disk.
    internal static float DiskCut(Point2 from,Point2 delta,float radius,bool entering)
    {
        float a=Point2.Dot(delta,delta);
        if (a<1e-12f) return entering?1:0;
        float b=Point2.Dot(from,delta);
        float disc=b*b-a*(Point2.Dot(from,from)-radius*radius);
        float pad=Math.Min(.002f/MathF.Sqrt(a),MathF.Sqrt(Math.Max(0,disc))/a*.5f);
        float t=-b/a+(entering?-1:1)*(MathF.Sqrt(Math.Max(0,disc))/a-pad);
        return Math.Clamp(t,0,1);
    }
}
