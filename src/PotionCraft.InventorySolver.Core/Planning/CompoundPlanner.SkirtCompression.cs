using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    // A pair of turns can lose equal and opposite amounts without changing
    // the orientation after both turns. At a portal even the position error
    // may disappear. Pours, damage, collection and rotations of future
    // ingredients can still change, so every proposal is physically replayed.
    internal sealed class SkirtCompression
    {
        private readonly SearchRequest _request;
        private readonly RecipeStep[] _steps;
        private readonly int[] _units;
        private readonly float[] _travel;
        private readonly int[] _turns;
        private readonly int _circle;
        private readonly BrewingSimulator[] _sims;
        private readonly RecipeReplay.ReplayCache _cache;
        private readonly float _reserve;
        private readonly int[] _rates;
        private readonly Random _random;
        private readonly int _floor;
        private readonly bool _verifyEdits;
        private int _pass;
        private int[]? _order;
        private int _next;
        internal int Grains { get; private set; }
        internal int Trials { get; private set; }
        internal int Accepted { get; private set; }
        internal RecipeStep[]? Winner { get; private set; }

        internal SkirtCompression(SearchRequest request,RecipeStep[] script,BrewingSimulator sim,int floor,int seed,
            bool verifyEdits=false)
        {
            _request=request;
            _steps=script;
            _units=new int[script.Length];
            _travel=script.Select(s=>s.TravelDistance).ToArray();
            _turns=Enumerable.Range(0,script.Length).Where(i=>script[i].Action==RecipeAction.Salt).ToArray();
            var salts=request.World.Salts;
            if (salts.MoonDeltaDegrees>.001f && salts.MoonDeltaDegrees==-salts.SunDeltaDegrees)
            {
                int n=(int)Math.Round(360/salts.MoonDeltaDegrees);
                if (Math.Abs(n*salts.MoonDeltaDegrees-360)<.001f) _circle=n;
            }
            foreach (int i in _turns)
            {
                var s=script[i];
                _units[i]=s.IngredientId==salts.SunId ? -s.Amount : s.Amount;
                Grains+=s.Amount;
            }
            _reserve=request.SafeOnly ? ReachabilitySearch.HealthReserve(request.World.Physics)+.002f : 0;
            var workers=new List<BrewingSimulator>{sim};
            var rates=new List<int>{0};
            if (request.SafeOnly)
            {
                void Add(BrewingSimulator worker,int rate) { workers.Add(worker); rates.Add(rate); }
                Add(sim.WithSpoonFrames(30,.7f),30);
                Add(sim.WithRenderCadence(30,.35f),30);
                Add(sim.WithSpoonFrames(60,.35f),60);
                Add(sim.WithSpoonFrames(240,0),240);
                Add(sim.WithRenderCadence(60,0),60);
                Add(sim.WithRenderCadence(30,0),30);
                Add(sim.WithSpoonFrames(30,0),30);
                Add(sim.WithSpoonFrames(30,.35f),30);
                Add(sim.WithRenderCadence(30,.7f),30);
                Add(sim.WithSpoonFrames(360,.7f),360);
                Add(sim.WithSpoonFrames(144,.35f),144);
                Add(sim.WithSpoonFrames(90,0),90);
                if (request.World.Physics.InstantRegeneration)
                {
                    float pad=Math.Min(.005f,.001f+.00016f*request.ExactSkirts);
                    Add(sim.WithBoneMargin(30,.45f,pad),30);
                    Add(sim.WithBoneMargin(30,.05f,pad),30);
                    Add(sim.WithBoneMargin(60,.85f,pad),60);
                }
            }
            _rates=rates.ToArray();
            _sims=workers.ToArray();
            _cache=new RecipeReplay.ReplayCache(_steps.Length,null);
            _random=new Random(seed);
            _floor=floor;
            _verifyEdits=verifyEdits;
        }

        private int Wrap(int dose)
        {
            if (_circle<=0) return dose;
            dose%=_circle;
            return 2*dose>_circle ? dose-_circle : 2*dose< -_circle ? dose+_circle : dose;
        }

        private RecipeStep[] Script()
        {
            var result=new List<RecipeStep>(_steps.Length);
            var salts=_request.World.Salts;
            for (int i=0;i<_steps.Length;i++)
            {
                var s=_steps[i];
                if (s.Action==RecipeAction.Salt)
                {
                    int dose=_units[i];
                    if (dose==0) continue;
                    if ((s.IngredientId==salts.SunId ? -s.Amount : s.Amount)!=dose)
                        s=new RecipeStep(dose<0 ? salts.SunId : salts.MoonId,dose<0 ? salts.SunName : salts.MoonName,
                            0,s.Instruction,s.ExpectedPosition,RecipeAction.Salt,s.ExpectedAngle,amount:Math.Abs(dose));
                }
                else if (s.TravelDistance!=_travel[i])
                    s=new RecipeStep(s.IngredientId,s.Name,s.GrindFraction,s.Instruction,s.ExpectedPosition,s.Action,
                        s.ExpectedAngle,_travel[i],s.StirToEnd,s.MinimumGrind,s.IsTeleportation,s.Amount,s.TargetHeat,
                        s.ExpectedRemainingPathLength,s.GrindInterval,s.PositionTolerance,s.AdaptiveStir,s.QueueOnly);
                result.Add(s);
            }
            return result.ToArray();
        }

        private bool Check(int grains,int prefix,Func<bool> stop)
        {
            Trials++;
            var steps=Script();
            int tier=_request.Compound!.Goals[0].Tier;
            var plan=new RecipePlan(_request.Snapshot.Sequence,_request.Target.Id,steps,"",tier,saltGrains:grains);
            for (int k=0;k<_sims.Length;k++)
            {
                if (stop()) return false;
                var replay=RecipeReplay.RunObserved(_request,plan,simulator:_sims[k],correctFinalPour:false,
                    cache:k==0 ? _cache : null,unchanged:Math.Max(1,prefix),pulseDelta:k==0 ? null : (_,_)=>1f/_rates[k]);
                if (!replay.Success || replay.MinimumHealth<=_reserve) return false;
            }
            if (_request.SafeOnly)
            {
                for (int k=0;k<4;k++)
                {
                    if (stop()) return false;
                    var grinds=new float[steps.Length];
                    var trial=(RecipeStep[])steps.Clone();
                    for (int i=0;i<steps.Length;i++)
                    {
                        var s=steps[i];
                        grinds[i]=Math.Clamp(s.GrindFraction+(k%2==0 ? -.0001f : .0001f),0,1);
                        if (k<2 || s.Action!=RecipeAction.Pour && (s.Action!=RecipeAction.Stir || s.StirToEnd)) continue;
                        float d=(i*7+k)%3==0 ? -.0005f : .0005f;
                        trial[i]=new RecipeStep(s.IngredientId,s.Name,s.GrindFraction,s.Instruction,s.ExpectedPosition,
                            s.Action,s.ExpectedAngle,Math.Max(0,s.TravelDistance+d),s.StirToEnd,s.MinimumGrind,
                            s.IsTeleportation,s.Amount,s.TargetHeat,s.ExpectedRemainingPathLength,s.GrindInterval,
                            s.PositionTolerance,s.AdaptiveStir,s.QueueOnly);
                    }
                    var mixed=new RecipePlan(plan.SnapshotSequence,plan.TargetId,trial,"",tier);
                    var moved=RecipeReplay.Run(_request,mixed,grinds,simulator:_sims[k<2?0:k-1],correctFinalPour:false);
                    if (!moved.Success || moved.MinimumHealth<=_reserve) return false;
                }
            }
            // A long offline run can afford the complete drift screen at
            // each accepted edit. Otherwise the caller screens each batch.
            if (_request.SafeOnly && _verifyEdits)
            {
                if (stop() || SolverRoutes.Replay(_request,steps) is not {} live) return false;
                var rebound=new RecipePlan(plan.SnapshotSequence,plan.TargetId,live,"",tier,saltGrains:grains);
                if (!ReachabilitySearch.ToleratesDrift(_request,rebound,stop,_sims[0])) return false;
            }
            Grains=grains;
            Winner=steps;
            Accepted++;
            return true;
        }

        private bool Change(int i,int j,int diff,Func<bool> stop)
        {
            int a=_units[i],b=j<0 ? 0 : _units[j];
            int x=Wrap(a+diff),y=j<0 ? 0 : Wrap(b-diff);
            int charge=Grains-Math.Abs(a)-Math.Abs(b)+Math.Abs(x)+Math.Abs(y);
            if (charge>=Grains || charge<_floor || stop()) return false;
            _units[i]=x;
            if (j>=0) _units[j]=y;
            if (Check(charge,j>=0 ? Math.Min(i,j) : i,stop)) return true;
            _units[i]=a;
            if (j>=0) _units[j]=b;
            return false;
        }

        // Nudge adjacent spoon stops in opposite directions. Keeping the
        // total arc fixed avoids shifting every later point on this throw.
        private bool Bend(int i,int j,int shift,Func<bool> stop)
        {
            int a=-1,b=-1;
            for (int k=i-1;k>=0;k--)
            {
                if (_steps[k].Action==RecipeAction.Ingredient) break;
                if (_steps[k].Action==RecipeAction.Stir) { a=k; break; }
            }
            for (int k=i+1;k<_steps.Length;k++)
            {
                if (_steps[k].Action==RecipeAction.Ingredient) break;
                if (_steps[k].Action==RecipeAction.Stir) { b=k; break; }
            }
            if (a<0 || b<0 || _steps[a].StirToEnd || _steps[a].AdaptiveStir || _steps[b].AdaptiveStir) return false;
            var x=_travel[a];var y=_travel[b];
            float delta=(float)(.01+.5*_random.NextDouble());
            for (int side=-1;side<=1;side+=2)
            {
                float d=delta*side;
                if (x+d<=.007f || y-d<=.007f) continue;
                _travel[a]=x+d;
                if (!_steps[b].StirToEnd) _travel[b]=y-d;
                if (Change(i,j,shift,stop)) return true;
                _travel[a]=x;_travel[b]=y;
            }
            return false;
        }

        internal void Scan(Func<bool> stop,int passes=1)
        {
            for (int pass=0;pass<passes && Grains>_floor && !stop();pass++)
            {
                // The live search gives us short slices between new tours.
                // Continue at the next turn instead of testing the same tail.
                if (_order==null)
                {
                    _order=_turns.Where(i=>_units[i]!=0).ToArray();
                    if (_order.Length==0) break;
                    if (_pass==0) Array.Reverse(_order);
                    else for (int k=_order.Length-1;k>0;k--)
                    {
                        int j=_random.Next(k+1);
                        (_order[k],_order[j])=(_order[j],_order[k]);
                    }
                    _next=0;
                }
                while (_next<_order.Length)
                {
                    if (stop()) return;
                    int i=_order[_next++];
                    int signed=_units[i];
                    if (signed==0) continue;
                    int size=Math.Abs(signed),direction=-Math.Sign(signed);
                    int proposal=_pass switch
                    {
                        0=>size,
                        1=>Math.Max(1,size/3),
                        2=>Math.Min(size,12),
                        3=>Math.Min(size,3),
                        4=>1,
                        _=>Math.Min(size,1+(int)Math.Pow(Math.Max(1,size),_random.NextDouble()))
                    };
                    int delta=proposal*direction;
                    if (Change(i,-1,delta,stop)) continue;
                    int span=_pass<2 ? 4 : 2;
                    int place=Array.BinarySearch(_turns,i);
                    int n=1+(_pass<3 ? 0 : _random.Next(Math.Max(1,_turns.Length-1)));
                    for (int k=0;k<span+1;k++)
                    {
                        int index=k==span ? (place+n)%_turns.Length : place+(k%2==0 ? 1 : -1)*(1+k/2);
                        if ((uint)index>=_turns.Length || index==place) continue;
                        int j=_turns[index],other=_units[j];
                        if (other==0 || stop()) continue;
                        if (Math.Sign(signed)==Math.Sign(other))
                        {
                            if (_circle>0 && size+Math.Abs(other)>_circle/2 && Change(i,j,delta,stop)) break;
                            continue;
                        }
                        int change=direction*Math.Min(proposal,Math.Abs(other));
                        if (Change(i,j,change,stop)) break;
                        if (_pass>=1 && k==0 && Bend(i,j,change,stop)) break;
                    }
                }
                _order=null;
                ++_pass;
            }
        }
    }
}
