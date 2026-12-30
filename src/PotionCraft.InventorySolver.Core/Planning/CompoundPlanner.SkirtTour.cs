using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    // Each node carries its physical state and the already rotated paid
    // tail. A new throw starts in map coordinates, independently
    // of the bottle angle. A pour can rotate only the tail already in play.
    private sealed partial class SkirtTour
    {
        private readonly SearchRequest _request;
        private readonly WorldSnapshot _world;
        private readonly Point2 _origin;
        private readonly IngredientPathProfile _profile;
        private readonly InventoryEntry _skirt;
        private readonly BrewingSimulator _sim;
        private readonly Func<bool> _expired;
        private readonly Func<RecipeStep[],bool> _submit;
        private readonly Func<int> _limit;
        private readonly Func<int> _incumbent;
        private int _ceiling=int.MaxValue;
        private bool _bounded => _ceiling<int.MaxValue;
        private readonly Func<RecipePlan?> _best;
        private readonly Lazy<EffectTour> _refit;
        private readonly SearchOptions _options;
        private readonly float _floor;
        private float _reserve;
        private readonly BrewingSimulator _slow, _spoon, _slowStart;
        private readonly bool _checkCadence;
        private readonly bool _swampMargin;
        private readonly bool _seeded;
        private bool _tight;
        private readonly float _unground;
        private readonly int _sun, _moon;
        private readonly VortexDefinition[] _gates;
        private readonly Dictionary<EffectGoal, Guide> _guides = new();
        private Random _rng;
        private int _pass, _width;
        private bool _guided;
        private float _price;
        internal long Trials;
        internal readonly int[] Reached = new int[6];

        private sealed class Step
        {
            internal readonly Point2 At;
            internal readonly float Angle, Health, Arc, Used;
            internal readonly Polyline Tail;
            internal readonly Step? Prior;
            internal readonly RecipeStep? Action;
            internal readonly int Sun, Moon, Count;
            internal readonly bool Unstirred;
            internal int Grains => Sun + Moon;
            internal Step(Point2 at, float angle, float health, Polyline tail, Step? prior=null,
                RecipeStep? action=null, int sun=0, int moon=0, float arc=0)
            {
                At=at; Angle=angle; Health=health; Tail=tail; Prior=prior; Action=action;
                Sun=(prior?.Sun ?? 0)+sun; Moon=(prior?.Moon ?? 0)+moon;
                Count=(prior?.Count ?? 0)+(action?.Action==RecipeAction.Ingredient ? 1 : 0);
                Unstirred=action?.Action==RecipeAction.Ingredient || (prior?.Unstirred==true && arc<=.0001f);
                Arc=(prior?.Arc ?? 0)+arc;
                // Count only the arc consumed on the last paid skirt. A
                // queued group must reach it before we can shorten its grind.
                Used=action?.Action==RecipeAction.Ingredient ? -(prior?.Tail.Length ?? 0) : (prior?.Used ?? 0)+arc;
            }
            internal RecipeStep[] Steps()
            {
                var all = new List<RecipeStep>();
                for (var p=this; p!=null; p=p.Prior)
                    if (p.Action!=null) all.Add(p.Action);
                all.Reverse();
                return all.ToArray();
            }
        }

        internal SkirtTour(SearchRequest request, IngredientPathProfile profile, InventoryEntry skirt,
            CancellationToken token, Func<bool> expired, Func<RecipeStep[],bool> submit, Func<int> limit, int round,
            SearchOptions options,OrderConstraints rules,Func<RecipePlan?> best,bool mud)
        {
            _request=request; _world=request.World; _origin=_world.BasePosition; _profile=profile; _skirt=skirt;
            _sim=new BrewingSimulator(_world.Map,_world.Physics,token,request.AllowVortex,_world.SpatialIndex,false);
            _slow=_sim.WithRenderCadence(30,.35f);
            _spoon=_sim.WithSpoonFrames(30,.7f);
            _slowStart=_sim.WithRenderCadence(30,0);
            _checkCadence=_request.SafeOnly && _request.ExactSkirts>=6 && _world.Physics.InstantRegeneration;
            _swampMargin=mud && request.Compound!.Goals.Any(g=>g.Target.Position.DistanceTo(_origin)>profile.Full.Length);
            _seeded=limit()<int.MaxValue;
            _expired=expired; _submit=submit; _incumbent=limit;
            _limit=()=>Math.Min(limit(),_ceiling);
            _best=best;
            _options=options;
            _refit=new Lazy<EffectTour>(()=>new EffectTour(request,options,rules,token,new EffectTour.Cache()));
            _reserve=_floor=request.SafeOnly ? ReachabilitySearch.HealthReserve(_world.Physics) : 0;
            _unground=profile.AtGrind(0).Length;
            var salts=_world.Salts;
            _sun=request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==salts.SunId)?.Count ?? 0;
            _moon=request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==salts.MoonId)?.Count ?? 0;
            _gates=request.AllowVortex ? _world.Map.Vortexes.ToArray() : Array.Empty<VortexDefinition>();
            _rng=new Random(198701+round*71);
        }

        // Reverse shortest paths through actual portal exits, allowing an
        // inward radial draw before each leg. Obstacles are omitted here:
        // these lengths guide spending of arc, not feasibility decisions.
        private sealed class Guide
        {
            internal readonly EffectGoal Goal;
            internal readonly Point2 Target;
            internal readonly float Radius;
            internal RecoveryPotential? Road;
            internal ObstaclePotential? Safe;
            internal readonly (VortexDefinition Gate, float R, float Left)[] Gates;
            private readonly Point2 _home;
            internal Guide(EffectGoal goal, SkirtTour tour)
            {
                Goal=goal; Target=goal.Target.Position; _home=tour._origin;
                Radius=goal.Tier switch { 3=>.03f, 2=>.20f, _=>goal.Radius-.08f };
                var gates=tour._gates;
                var left=gates.Select(g=>Math.Max(0,Gap(g.ExitCenter,Target)-Radius)).ToArray();
                float Range(VortexDefinition g) => g.ColliderRadius+tour._world.Physics.Radius-.18f;
                var done=new bool[gates.Length];
                for (int k=0;k<gates.Length;k++)
                {
                    int best=-1;
                    for (int j=0;j<gates.Length;j++)
                        if (!done[j] && (best<0 || left[j]<left[best])) best=j;
                    done[best]=true;
                    var g=gates[best];
                    for (int i=0;i<gates.Length;i++)
                        if (!done[i])
                            left[i]=Math.Min(left[i],Math.Max(0,Gap(gates[i].ExitCenter,g.ColliderCenter)-Range(g))+left[best]+.2f);
                }
                Gates=gates.Select((g,i)=>(g,Range(g),left[i]+.2f)).OrderBy(t=>t.Item3).ToArray();
            }
            internal float Gap(Point2 from, Point2 to) => ReachabilityFloor.Gap(from-_home,to-_home);
            internal void Prepare(SkirtTour tour, Point2 from)
            {
                if (Road!=null || Safe!=null || tour._expired()) return;
                var world=tour._world;
                if (world.Physics.InstantRegeneration && (tour._request.AllowVortex || world.Map.Vortexes.Count==0))
                    Road=new RecoveryPotential(world,Target,tour._reserve,tour._expired);
                else
                    Safe=ObstaclePotential.Build(world.Map,world.Physics,from,Target,tour._origin,world.SpatialIndex,
                        !tour._request.AllowVortex,()=>{},tour._expired,MapObstacleGrid.ForWorld(world),discountPour:true);
            }
            internal float Travel(Step p)
            {
                var d=Road?.Distance(p.At,p.Health) ?? Safe?.DistanceAt(p.At,.42f) ?? float.PositiveInfinity;
                return float.IsFinite(d) ? Math.Max(0,d-Radius) : Distance(p.At);
            }
            internal Point2 Aim(Step p,float distance) => Road?.Aim(p.At,p.Health,distance) ??
                Safe?.TurningWaypoint(p.At,distance) ?? Target;
            internal float Distance(Point2 from)
            {
                float best=Math.Max(0,Gap(from,Target)-Radius);
                foreach (var (gate,r,left) in Gates)
                {
                    if (left>=best) break;
                    best=Math.Min(best,Math.Max(0,Gap(from,gate.ColliderCenter)-r)+left);
                }
                return best;
            }
        }

        private Step Throw(Step p,float grind)
        {
            var tail=_profile.AtGrind(grind);
            return new Step(p.At,p.Angle,p.Health,tail,p,new RecipeStep(_skirt.Id,_skirt.Name,grind,
                "加入幻影裙，先不搅拌",p.At,expectedAngle:p.Angle,queueOnly:true,expectedRemainingPathLength:tail.Length));
        }

        // At a prospective new throw the previous stroke may have been
        // deliberately shortened. Bind that decision to the earlier grind,
        // make its last stir consume the entire real remainder, and rebuild
        // every subsequent marker from the original snapshot.
        private bool Submit(Step end)
        {
            var steps=end.Steps();
            int ingredient=-1,stir=-1;
            float spent=0;
            bool changed=false;
            for (int i=0;i<steps.Length;++i)
            {
                var s=steps[i];
                if (s.Action==RecipeAction.Ingredient)
                {
                    if (ingredient>=0 && stir<ingredient)
                    {
                        // The preceding throws were queued without stirring.
                        // Charge their full length before fitting the last one.
                        spent=-(steps[ingredient].ExpectedRemainingPathLength ?? 0);
                        ingredient=i;
                        continue;
                    }
                    if (ingredient>=0 && stir>ingredient && !steps[stir].StirToEnd)
                    {
                        if (spent<_unground || spent>_profile.Full.Length) return false;
                        var buy=steps[ingredient];
                        steps[ingredient]=new RecipeStep(buy.IngredientId,buy.Name,_profile.GrindAtArc(spent),
                            buy.Instruction,buy.ExpectedPosition,expectedAngle:buy.ExpectedAngle,queueOnly:true);
                        var stop=steps[stir];
                        steps[stir]=new RecipeStep("","搅拌",0,"搅拌到底",stop.ExpectedPosition,RecipeAction.Stir,
                            stop.ExpectedAngle,stop.TravelDistance,true);
                        changed=true;
                    }
                    ingredient=i;
                    spent=0;
                }
                if (s.Action==RecipeAction.Stir) { stir=i; spent+=s.TravelDistance; }
            }
            if (!changed) return _submit(steps);
            var trace=new List<RecipeStep>();
            var plan=new RecipePlan(_request.Snapshot.Sequence,_request.Target.Id,steps,"",_request.Compound!.Goals[0].Tier);
            return RecipeReplay.Run(_request,plan,simulator:_sim,trace:trace,correctFinalPour:false).Success &&
                _submit(trace.ToArray());
        }

        private Step? Turn(Step p,int signed)
        {
            if (signed==0) return p;
            int n=Math.Abs(signed);
            if (p.Grains+n>=_limit() || (signed<0 ? p.Sun+n>_sun : p.Moon+n>_moon)) return null;
            var salt=_world.Salts;
            var delta=n*(signed<0 ? salt.SunDeltaDegrees : salt.MoonDeltaDegrees);
            var moved=_sim.RotateInPlace(p.At,p.Angle,delta,p.Health);
            if (!moved.Success || moved.Minimum<=_reserve) return null;
            var tail=p.Tail.Length>0 ? p.Tail.Rotate(delta) : p.Tail;
            return new Step(p.At,p.Angle+delta,moved.Health,tail,p,
                new RecipeStep(signed<0 ? salt.SunId : salt.MoonId,signed<0 ? salt.SunName : salt.MoonName,
                    0,"旋转药瓶和剩余路径",p.At,RecipeAction.Salt,p.Angle+delta,amount:n,expectedRemainingPathLength:tail.Length),
                sun:signed<0 ? n : 0,moon:signed>0 ? n : 0);
        }

        private Step? Draw(Step p,float length,bool straighten=false)
        {
            if (!straighten && length<.01f) return p;
            var dir=_origin-p.At;
            float full=dir.Length;
            if (!straighten && full<.01f) return p;
            if (straighten) length=full;
            var at=length>=full-.001f ? _origin : p.At+dir*(length/full);
            float extra=at.DistanceTo(_origin)<1e-6f && _world.PourDegreesPerUnit>0
                ? Math.Max(0,Math.Abs(TierRules.DeltaAngle(p.Angle,_world.BaseAngle))/_world.PourDegreesPerUnit-full) : 0;
            var move=_sim.Pour(p.At,at,_origin,p.Angle,_world.BaseAngle,_world.PourDegreesPerUnit,p.Health,out var angle,extra);
            if (!move.Success || move.Minimum<=_reserve) return null;
            if (_checkCadence && move.Minimum<.99f)
            {
                var check=_slow.Pour(p.At,at,_origin,p.Angle,_world.BaseAngle,_world.PourDegreesPerUnit,p.Health,out _,extra);
                if (!check.Success || check.Minimum<=_floor) return null;
            }
            var tail=_request.RotatePathOnPour ? p.Tail.Rotate(TierRules.DeltaAngle(p.Angle,angle)) : p.Tail;
            return new Step(at,angle,move.Health,tail,p,new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底液",0,
                "倒至标记处",at,RecipeAction.Pour,angle,p.At.DistanceTo(at),false,expectedRemainingPathLength:tail.Length));
        }

        private Step? Stir(Step p,float travel)
        {
            if (travel<.005f || p.Tail.Length<.005f) return null;
            bool end=travel>=p.Tail.Length-.012f;
            var stroke=end ? p.Tail : p.Tail.Prefix(travel);
            var move=RecipeReplay.Stir(_world.Physics,_sim,p.At,stroke,p.Angle,p.Health,null);
            Trials++;
            if (!move.Success || move.Minimum<=_reserve) return null;
            // A one-frame difference at a bone crossing can invalidate a long
            // chain. Catch common timing failures before growing the next leg.
            if (_request.SafeOnly && (_checkCadence ? move.Minimum<.99f : move.Minimum<.18f && _pass%3!=0))
            {
                var check=RecipeReplay.Stir(_world.Physics,_slow,p.At,stroke,p.Angle,p.Health,null);
                if (!check.Success || check.Minimum<=_floor) return null;
                if (_checkCadence)
                {
                    var second=RecipeReplay.Stir(_world.Physics,_spoon,p.At,stroke,p.Angle,p.Health,null);
                    if (!second.Success || second.Minimum<=_floor) return null;
                    var third=RecipeReplay.Stir(_world.Physics,_slowStart,p.At,stroke,p.Angle,p.Health,null);
                    if (!third.Success || third.Minimum<=_floor) return null;
                }
            }
            var tail=end ? Polyline.Empty : p.Tail.TailRelative(travel);
            return new Step(move.EndPosition,p.Angle,move.Health,tail,p,new RecipeStep("","搅拌",0,
                end ? "搅拌到底" : "搅至标记处，保留余路",move.EndPosition,RecipeAction.Stir,p.Angle,
                stroke.Length,end,expectedRemainingPathLength:tail.Length),arc:stroke.Length);
        }

        private Step? Jump(Step p,VortexDefinition gate)
        {
            if (_sim.TouchingVortex(p.At,p.Angle,0)!=gate) return null;
            var m=_sim.SimulateVortex(gate,p.At,p.Angle,p.Health,.45f,out _);
            if (_checkCadence && m.Success && m.Minimum<.99f)
            {
                var check=_slow.SimulateVortex(gate,p.At,p.Angle,p.Health,.45f,out _);
                if (!check.Success || check.Minimum<=_floor) return null;
            }
            return !m.Success || m.Minimum<=_reserve ? null : new Step(gate.ExitCenter,p.Angle,m.Health,p.Tail,p,
                new RecipeStep("vortex:"+gate.Id,"漩涡传送",0,"加热至传送，冷却后继续",gate.ExitCenter,RecipeAction.Vortex,
                p.Angle,targetHeat:.45f,expectedRemainingPathLength:p.Tail.Length));
        }

        private int Dose(float angle)
        {
            var d=TierRules.DeltaAngle(0,angle);
            var unit=d>0 ? _world.Salts.MoonDeltaDegrees : -_world.Salts.SunDeltaDegrees;
            return unit>.0001f ? (int)Math.Round(d/unit) : 0;
        }

        private Step? Collect(Step p, EffectGoal goal)
        {
            var target=goal.Target;
            var d=p.At.DistanceTo(target.Position);
            if (d>goal.Radius+_world.Physics.Offset.Length || _sim.TouchingVortex(p.At,p.Angle)!=null) return null;
            bool Fits(float angle)
            {
                var difference=Math.Abs(TierRules.DeltaAngle(angle,target.Rotation));
                if ((p.At+_world.Physics.Offset.Rotate(angle)).DistanceTo(target.Position)>goal.Radius-.005f) return false;
                float pad=_request.SafeOnly ? .013f : _reserve>0 ? .003f : .0002f;
                // Mud removes slightly different amounts of paid path at
                // different stir rates. Leave extra angular margin at a
                // close tier-III arrival instead of parking on the boundary.
                if (_swampMargin && goal.Tier==3 && _pass%3!=1)
                    pad=Math.Max(pad,Math.Min(.048f,.052f-d));
                return _world.Tiers.Tier(d+pad,difference,float.PositiveInfinity)==goal.Tier &&
                    _world.Tiers.Tier(Math.Max(0,d-pad),difference,float.PositiveInfinity)==goal.Tier;
            }
            if (!Fits(p.Angle))
            {
                var delta=TierRules.DeltaAngle(p.Angle,target.Rotation);
                int sign=delta>=0 ? 1 : -1;
                if (_world.Tiers.Tier(d,delta,float.PositiveInfinity)>goal.Tier) sign=-sign;
                float unit=sign>0 ? _world.Salts.MoonDeltaDegrees : _world.Salts.SunDeltaDegrees;
                if (Math.Abs(unit)<.0001f) return null;
                int n=Math.Min(501,1+(int)(Math.Abs(delta)/Math.Abs(unit)));
                if (sign*delta<=0) n=Math.Min(501,(int)(100/Math.Abs(unit)));
                // Locate the first angular band at the requested tier.
                int lo=0, hi=n;
                while (hi-lo>1)
                {
                    int mid=(lo+hi)/2;
                    float a=Math.Abs(TierRules.DeltaAngle(p.Angle+unit*mid,target.Rotation));
                    int grade=_world.Tiers.Tier(Math.Max(0,d+(sign*delta>0 ? .013f : -.013f)),a,float.PositiveInfinity);
                    if (sign*delta>0 ? grade>=goal.Tier : grade<=goal.Tier) hi=mid;
                    else lo=mid;
                }
                int amount=hi;
                while (amount<=n && !Fits(p.Angle+amount*unit)) ++amount;
                if (amount>n || Turn(p,sign*amount) is not {} turn) return null;
                p=turn;
            }
            return new Step(p.At,p.Angle,p.Health,p.Tail,p,new RecipeStep("effect:"+target.EffectId,
                "拉风箱收集 "+target.Name+" "+PlanSummary.Grade(goal.Tier),0,"确认等级后拉风箱，待冷却再继续",p.At,
                RecipeAction.Collect,p.Angle,amount:goal.Tier,expectedRemainingPathLength:p.Tail.Length));
        }

        // A rigid rotation preserves the chord length on a stroke. Intersect
        // the current polyline with a radius, then quantize only the angle.
        // The real cold stir still decides how much the swamp removed.
        private static float Cut(Polyline path, float radius)
        {
            if (radius<.006f || radius>path.Length+.0001f) return 0;
            float r2=radius*radius;
            for (int i=path.FirstAfter(radius-.001f,false); i<path.Points.Count; ++i)
            {
                var b=path.Points[i];
                if (Point2.Dot(b,b)<r2) continue;
                var a=path.Points[i-1];
                var edge=b-a;
                float aa=Point2.Dot(edge,edge);
                if (aa<1e-12f) continue;
                float ab=Point2.Dot(a,edge);
                float c=Point2.Dot(a,a)-r2;
                float u=(MathF.Sqrt(Math.Max(0,ab*ab-aa*c))-ab)/aa;
                return path.ArcAt(i-1)+Math.Clamp(u,0,1)*(path.ArcAt(i)-path.ArcAt(i-1));
            }
            return 0;
        }

        private static float Span(Polyline tail)
        {
            var last=tail.Points[0];
            var axis=tail.AtDistance(Math.Min(.4f,tail.Length));
            axis/=Math.Max(.0001f,axis.Length);
            for (int i=4;i<tail.Points.Count;i+=4)
            {
                var next=tail.Points[i];
                var edge=next-last;
                if (Point2.Dot(edge,axis)<edge.Length*.74f && tail.ArcAt(i)>.5f)
                    return tail.ArcAt(i-2);
                last=next;
            }
            return tail.Length;
        }

        private static float Angle(Point2 a,Point2 b) =>
            MathF.Atan2(Point2.Cross(a,b),Point2.Dot(a,b))*(180/MathF.PI);

        private float Loss(Step p) =>
            (_bundlePass ? .23f : 1)*p.Arc+_price*p.Grains+(1-p.Health)*.55f+
            Math.Max(0,p.Count-1)*_profile.Full.Length*(_bundlePass ? .01f : .04f);

        private float Remaining(Step p) =>
            (_request.RemainingSkirts-p.Count)*_profile.Full.Length+p.Tail.Length;

        private static float DrawDistance(Point2 at,Point2 target,Point2 home)
        {
            var v=home-at;
            return Math.Clamp(Point2.Dot(target-at,v)/Math.Max(.001f,v.Length),0,v.Length);
        }

        private List<Step> Leg(List<Step> heads, Guide guide, Guide? next, float after, int phase)
        {
            var queue=new MinPriorityQueue<Step>();
            var hits=new List<Step>();
            var seen=new Dictionary<(int,int,int,int,int),float>();
            var goal=guide.Goal;
            if (_guided) guide.Prepare(this,heads[0].At);
            int visits=0, attempts=0;
            bool done=false;
            var gain=1.15f+(float)_rng.NextDouble()*.7f;
            var wide=_pass%3;
            void Push(Step p)
            {
                if (p.Grains>=_limit() || done) return;
                float gap=guide.Distance(p.At);
                float spare=Remaining(p)-after-gap;
                if (spare<-.2f*guide.Gates.Length-2 || Remaining(p)<.005f && gap>.3f) return;
                int bin=(int)(p.Tail.Length*1.7f);
                var axis=p.Tail.AtDistance(.4f);
                var key=((int)Math.Round(p.At.X*2),(int)Math.Round(p.At.Y*2),bin,
                    (int)Math.Round(Math.Atan2(axis.Y,axis.X)*3),p.Count);
                float cost=Loss(p);
                if (seen.TryGetValue(key,out var best) && best<=cost) return;
                seen[key]=cost;
                float healthPenalty=_world.Physics.InstantRegeneration ? 0 :
                    Math.Max(0,.8f-p.Health)*(3+(_pass%4)*2.5f);
                float score=cost+(_guided ? guide.Travel(p) : gap)*gain+Math.Max(0,-spare)*2+healthPenalty;
                queue.Push(p,score);
            }

            void Land(Step p)
            {
                if (done || p.Grains>=_limit() || p.At.DistanceTo(guide.Target)>goal.Radius+.05f) return;
                if (next==null && (p.Count!=_request.RemainingSkirts || p.Unstirred || p.Count>0 && p.Used<=0)) return;
                if (Collect(p,goal) is not {} hit) return;
                ++Reached[phase];
                if (next==null)
                {
                    if (Submit(hit) || ++attempts>=10) done=true;
                    return;
                }
                hits.Add(hit);
                if (hits.Count>=_width) done=true;
            }
            void Advance(Step p)
            {
                if (done || p.Grains>=_limit()) return;
                Land(p);
                if (done) return;
                var pull=DrawDistance(p.At,guide.Target,_origin);
                if (pull>.025f && guide.Gap(p.At,guide.Target)<guide.Radius+.2f && Draw(p,pull) is {} wet)
                    Land(wet);
                Push(p);
                if (p.Count>0 && p.Count<_request.RemainingSkirts && p.Tail.Length>.25f && p.Used>_unground+.05f &&
                    (next==null || _pass%4==2 || _bundlePass))
                    Push(new Step(p.At,p.Angle,p.Health,Polyline.Empty,p));
            }

            void Aim(Step start,Point2 target,VortexDefinition? gate,float radius,bool branch)
            {
                var diff=target-start.At;
                float dist=diff.Length;
                if (gate!=null && dist<radius+.14f && Jump(start,gate) is {} through) Advance(through);
                else if (gate==null && dist<goal.Radius) Land(start);
                if (done || start.Tail.Length<.005f) return;
                var tail=start.Tail;
                float span=Span(tail);
                var visited=new HashSet<(int,int)>();
                void Probe(float cut, float offset=0, bool straight=false)
                {
                    if (done || cut<.005f || _expired()) return;
                    var chord=tail.AtDistance(cut);
                    int turn=straight ? 0 : Dose(Angle(chord,diff)+offset);
                    if (!visited.Add((turn,(int)Math.Round(cut*500))) || Turn(start,turn) is not {} rotated ||
                        Stir(rotated,cut) is not {} moved) return;
                    if (gate!=null && moved.At.DistanceTo(target)<radius+.18f && Jump(moved,gate) is {} exit)
                    {
                        Advance(exit);
                        return;
                    }
                    if (!done) Advance(moved);
                }
                if (dist<=tail.Length+radius+.01f)
                {
                    float desired=dist-radius;
                    if (desired>.005f) Probe(Cut(tail,desired));
                    if (gate==null && !done)
                    {
                        if (goal.Tier!=3) Probe(Cut(tail,dist));
                        if (goal.Tier==2) Probe(Cut(tail,dist-.11f));
                        if (goal.Tier==1) Probe(Cut(tail,dist-.71f));
                    }
                    if (gate!=null && !done && dist>radius*.75f)
                        Probe(Cut(tail,dist-radius*.58f));
                }
                if (!branch || done) return;
                float length=Math.Min(span,Math.Max(.45f,dist-radius));
                Probe(length);
                Probe(span,straight:true);
                if (span+1<tail.Length && span<dist) Probe(Math.Min(tail.Length,Math.Min(dist,span+1.25f)));
                if (length>1.35f) Probe(length*(.42f+.15f*wide));
                float deviation=13f+(float)_rng.NextDouble()*28;
                Probe(length,deviation); Probe(length,-deviation);
                if (_pass>0 && span>1.3f)
                {
                    Probe(length*.6f,deviation*1.65f); Probe(length*.6f,-deviation*1.65f);
                }
            }

            void Visit(Step p)
            {
                if (done || _expired()) return;
                if (p.Tail.Length<.005f && p.Count<_request.RemainingSkirts)
                {
                    if (_bundlePass && visits<=20 && p.Count+1<_request.RemainingSkirts)
                        Bundles(p,guide,next==null,Advance,()=>done);
                    if (done || _expired()) return;
                    // Vary the first throw's endpoint independently of its
                    // orientation. This can reset the tangent before a turn.
                    float grind=p.Count+1==_request.RemainingSkirts || _pass%4<2
                        ? 1 : .07f+.9f*(float)_rng.NextDouble();
                    p=Throw(p,grind);
                }
                if (_bounded && goal.Tier>=2 && visits<=2 && _pass%2==1 && !done &&
                    (next!=null || p.Count==_request.RemainingSkirts))
                {
                    RayCuts(p,guide,Land,()=>done);
                    if (done) return;
                }
                if (_guided)
                {
                    if (_request.AllowVortex && _sim.TouchingVortex(p.At,p.Angle,0) is {} at && Jump(p,at) is {} dest)
                        Advance(dest);
                    var draw=guide.Road?.SuggestedPull(p.At,_origin,p.Health,default) ?? 0;
                    if (draw>.35f && Draw(p,draw) is {} reset) Advance(reset);
                    var mark=guide.Aim(p,2.1f+wide*1.7f);
                    if (p.At.DistanceTo(mark)>.15f)
                    {
                        var d=DrawDistance(p.At,mark,_origin);
                        if (d>.2f && Draw(p,d) is {} wet)
                        {
                            Advance(wet);
                            Aim(wet,mark,null,0,false);
                        }
                        Aim(p,mark,null,0,true);
                        Aim(p,guide.Aim(p,1.25f),null,0,false);
                    }
                }
                float direct=guide.Gap(p.At,guide.Target)-guide.Radius;
                var gates=new List<(float cost,VortexDefinition g,float r)>();
                foreach (var (g,r,left) in guide.Gates)
                {
                    if (left>direct+4) break;
                    var cost=Math.Max(0,guide.Gap(p.At,g.ColliderCenter)-r)+left;
                    if (cost<=direct+4 && p.At.DistanceTo(g.ExitCenter)>.1f)
                        gates.Add((cost,g,r));
                }
                gates.Sort((a,b)=>a.cost.CompareTo(b.cost));
                float cheapest=gates.Count>0 ? gates[0].cost : direct;
                void Go(Point2 to,VortexDefinition? g,float radius,bool expand)
                {
                    if (done || _expired()) return;
                    float pull=DrawDistance(p.At,to,_origin);
                    if (pull>.06f && Draw(p,pull) is {} wet)
                    {
                        Aim(wet,to,g,radius,expand);
                        if (pull>2f && wide>0 && Draw(p,pull*(.17f+.66f*(float)_rng.NextDouble())) is {} partly)
                            Aim(partly,to,g,radius,false);
                    }
                    if (pull<1 || guide.Gap(p.At,to)+4>p.At.DistanceTo(to) || wide==2)
                        Aim(p,to,g,radius,expand);
                }
                for (int i=0; i<gates.Count && i<2+wide; ++i)
                {
                    var (cost,g,r)=gates[i];
                    if (cost>cheapest+3+wide) break;
                    Go(g.ColliderCenter,g,r,i<2);
                }
                if (direct<=cheapest+6 || p.At.DistanceTo(guide.Target)<10)
                    Go(guide.Target,null,goal.Tier==3 ? 0 : guide.Radius,true);
            }

            if (_guided && !_world.Physics.InstantRegeneration && phase>1)
            {
                var healed=heads.Take(3).Select(Rest).Where(p=>!heads.Contains(p)).ToArray();
                heads.AddRange(healed);
            }
            foreach (var head in heads) Advance(head);
            if (_tight && _request.RemainingSkirts==2 && _gates.Length>0 && !done && _limit()==int.MaxValue)
                foreach (var head in heads.Take(3)) Relay(head,guide,next,Advance,()=>done);
            if (_guided && !done && !_bundlePass)
                foreach (var head in (_world.Physics.InstantRegeneration ? heads.AsEnumerable() :
                    heads.OrderByDescending(h=>h.Health)).Take(2))
                {
                    if (!_world.Physics.InstantRegeneration && guide.Goal.Tier==1 && !done)
                        FollowCourse(head,guide,next==null,Advance,()=>done);
                    Follow(head,guide,Advance,()=>done);
                }
            int budget=Math.Min(360,16+5*_width+(_pass%4)*6+(_guided ? 40 : 0));
            if (_bounded) budget=Math.Min(16,4+_pass*2);
            while (!done && !_expired() && visits++<budget && queue.TryPop(out var p,out _))
            {
                if (p.Grains>=_limit()) continue;
                Visit(p);
                if (queue.Count>320) queue.KeepBest(160);
            }
            return hits.OrderBy(p=>Loss(p)+(next?.Distance(p.At) ?? 0)).Take(_width).ToList();
        }

        internal void Run(List<EffectGoal[]> paths,int round,int lower,Func<double> left,Action<int> noteCap)
        {
            _grainFloor=lower;
            if (_limit()<=lower || _expired()) return;
            foreach (var goal in paths.SelectMany(path=>path).Distinct())
                _guides[goal]=new Guide(goal,this);
            var brew=_request.Snapshot.Brew!;
            var start=new Step(brew.Position,brew.Angle,brew.Health,
                _request.PendingSegments.Count==0 ? Polyline.Empty : _request.PendingSegments[0].Path);
            float Estimate(EffectGoal[] goals)
            {
                float total=0;
                var from=start.At;
                foreach (var goal in goals)
                {
                    total+=_guides[goal].Distance(from);
                    from=goal.Target.Position;
                }
                return total;
            }
            var ranked=paths.OrderBy(Estimate).ToArray();
            // Reserve extra orbit fitting for trajectories close to their
            // length budget. Shorter tours benefit more from cheap salt
            // edits than repeated, high-turn straightening.
            _tight=_swampMargin || Estimate(ranked[0])>Remaining(start)*.84f;
            var openers=ranked.GroupBy(p=>p[0]).Select(group=>group.First()).ToArray();
            var closers=ranked.GroupBy(p=>p[^1]).Select(group=>group.First()).ToArray();
            if (Estimate(ranked[0])>Remaining(start)+2+_gates.Length*.2f+ranked[0].Sum(g=>_guides[g].Radius)) return;
            OpenBudgets(start,ranked,lower,noteCap,round);
            if (_seeded && !_expired() && _best() is {} seed) FitGrains(seed);
            for (int iter=0; !_expired() && _limit()>lower; ++iter)
            {
                if (!_seeded && _limit()<int.MaxValue && left()<Math.Min(.21,_options.BudgetSeconds*.09))
                {
                    if (_best() is {} current && _options.MemoryMiB>=128)
                    {
                        if (FitGrains(current)) continue;
                        if (_request.PendingSegments.Count==0 && _anchored!=current && !_expired())
                            TightenTail(current);
                    }
                }
                int pool=Math.Min(ranked.Length,Math.Min(24,3+iter/6));
                var goals=ranked[iter%pool];
                if (!_world.Physics.InstantRegeneration && goals.Length>=3)
                {
                    if (iter%4==1) goals=openers[(iter/4)%openers.Length];
                    if (iter%4==2) goals=closers[(iter/4)%closers.Length];
                    if (iter%4==3) goals=ranked[_rng.Next(ranked.Length)];
                }
                _pass=iter/Math.Min(2,pool)+round*11;
                // Keep some visits near the real reserve. On other passes,
                // leave margin for shifted trigger ticks before paying for
                // the independent whole-route perturbation tests.
                _reserve=_request.SafeOnly ? Math.Max(_floor,(_pass%4) switch
                    { 1=>.08f, 2=>.15f, 3=>.04f, _=>0 }) : _pass%4==0 ? 0 : .005f;
                _guided=_pass>0 && _pass%4!=3 && _options.MemoryMiB>=128;
                _bundlePass=_request.RemainingSkirts>=3 && _pass%5 is 1 or 3 && !_tight;
                _width=3+(_pass%5)*2;
                _price=_limit()<int.MaxValue || _pass%4==3 ? .006f+.018f*(float)_rng.NextDouble() : .0002f;
                if(_bundlePass) _price=.033f+.042f*(float)_rng.NextDouble();
                if (_tight && _request.RemainingSkirts<=2 && _world.Physics.InstantRegeneration &&
                    (_limit()==int.MaxValue || _pass%4==2))
                {
                    bool tight=_request.RemainingSkirts==1 && goals.Length==2 && Estimate(goals)>24;
                    int count=tight && _limit()==int.MaxValue ? 16 : 4;
                    for (int i=0;i<count && !_expired();++i)
                        Sprint(start,ranked[(i+iter)%Math.Min(ranked.Length,8)]);
                }
                var suffix=new float[goals.Length];
                for (int j=goals.Length-2;j>=0;j--)
                    suffix[j]=suffix[j+1]+Math.Max(0,_guides[goals[j+1]].Distance(goals[j].Target.Position)-_guides[goals[j]].Radius);
                var heads=new List<Step> {start};
                for (int j=0;j<goals.Length && heads.Count>0 && !_expired();j++)
                    heads=Leg(heads,_guides[goals[j]],j+1<goals.Length ? _guides[goals[j+1]] : null,suffix[j],j+1);
                if (_limit()<int.MaxValue && !_expired()) Polish();
                if (Trials==0 && iter>ranked.Length*2) break;
            }
        }
    }
}
