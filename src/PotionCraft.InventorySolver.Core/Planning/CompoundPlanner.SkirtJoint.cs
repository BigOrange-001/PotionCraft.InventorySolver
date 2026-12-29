using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    private sealed partial class SkirtTour
    {
        private JointFit? _joint;
        private int _grainFloor;

        // A smaller first turn also moves all later pickups. Fit all of the
        // grain counts, stir stops, grind endpoints and partial pours together.
        // This is a proposal generator. Its fast kinematics never certify a hit.
        private sealed class JointFit
        {
            internal readonly RecipePlan Seed;
            private readonly SkirtTour _tour;
            private readonly RecipeStep[] _steps;
            private readonly float[] _seed,_x,_scale,_residual,_test;
            private readonly float[,] _jacobian;
            private readonly double[,] _normal;
            private readonly Point2[] _bias;
            private readonly EffectGoal?[] _effect;
            private readonly int[] _end;
            private readonly int _rows;
            private readonly Random _random;
            private bool _valid;
            private int _trial;

            internal JointFit(SkirtTour tour,RecipePlan plan)
            {
                Seed=plan;
                _tour=tour;
                _steps=plan.Steps.ToArray();
                int n=_steps.Length;
                _seed=new float[n]; _x=new float[n]; _scale=new float[n];
                _effect=new EffectGoal?[n]; _bias=new Point2[n]; _end=new int[n];
                _random=new Random(3971+plan.SaltGrains);
                _rows=1+_steps.Sum(s=>s.Action==RecipeAction.Collect ? (s.Amount==1 ? 2 : 3) : 0);
                _residual=new float[_rows]; _test=new float[_rows];
                _jacobian=new float[_rows,n]; _normal=new double[_rows,_rows+1];
                int ingredient=-1;
                var prior=tour._request.Snapshot.Brew!;
                var pos=prior.Position;
                float arc=0,extent=0,angle=0;
                for (int i=0;i<n;i++)
                {
                    var s=_steps[i];
                    if (s.ExpectedPosition is not {} at || s.AdaptiveStir) return;
                    switch (s.Action)
                    {
                        case RecipeAction.Ingredient:
                            if (!s.QueueOnly || ingredient>=0 && _end[ingredient]==0) return;
                            ingredient=i; arc=0; angle=0;
                            extent=tour._profile.AtGrind(s.GrindFraction).Length;
                            break;
                        case RecipeAction.Stir:
                            if (ingredient<0) return;
                            var old=tour._profile.Full.AtDistance(arc);
                            _seed[i]=arc=s.StirToEnd ? extent : arc+s.TravelDistance;
                            _bias[i]=at-pos-(tour._profile.Full.AtDistance(arc)-old).Rotate(angle);
                            if (s.StirToEnd) _end[ingredient]=i;
                            break;
                        case RecipeAction.Pour:
                            if (at.DistanceTo(tour._origin)>.001f) _seed[i]=s.TravelDistance;
                            if (tour._request.RotatePathOnPour)
                                angle+=TierRules.DeltaAngle(i>0 ? _steps[i-1].ExpectedAngle : prior.Angle,s.ExpectedAngle);
                            break;
                        case RecipeAction.Salt:
                            _seed[i]=s.Amount;
                            angle+=s.Amount*Rate(s);
                            break;
                        case RecipeAction.Collect:
                            if (tour._request.Compound!.Find(s.IngredientId) is not {} effect) return;
                            _effect[i]=effect;
                            break;
                        case RecipeAction.Vortex:
                        case RecipeAction.VortexArc: break;
                        default: return;
                    }
                    pos=at;
                }
                _valid=true;
            }

            private float Rate(RecipeStep s)
            {
                var salts=_tour._world.Salts;
                return s.IngredientId==salts.SunId ? salts.SunDeltaDegrees : salts.MoonDeltaDegrees;
            }

            private void Error(float[] e,int cap)
            {
                var w=_tour._world;
                var pos=_tour._origin;
                var angle=w.BaseAngle;
                var last=default(Point2);
                float heading=0,spent=0;
                int r=1;
                for (int i=0;i<_steps.Length;i++)
                {
                    var s=_steps[i];
                    float x=_x[i];
                    switch (s.Action)
                    {
                        case RecipeAction.Ingredient:
                            last=default;
                            heading=0;
                            break;
                        case RecipeAction.Salt:
                            spent+=x;
                            float delta=Rate(s)*x;
                            angle+=delta; heading+=delta;
                            break;
                        case RecipeAction.Stir:
                            var p=_tour._profile.Full.AtDistance(x);
                            pos+=(p-last).Rotate(heading)+_bias[i];
                            last=p;
                            break;
                        case RecipeAction.Pour:
                            var offset=_tour._origin-pos;
                            float length=offset.Length;
                            var next=_seed[i]<=0 || length<=x ? _tour._origin : pos+offset*(x/length);
                            float extra=_seed[i]<=0 && w.PourDegreesPerUnit>0 ?
                                Math.Max(0,Math.Abs(TierRules.DeltaAngle(angle,w.BaseAngle))/w.PourDegreesPerUnit-length) : 0;
                            var turn=BrewingSimulator.PourRotation(pos,next,_tour._origin,angle,w.BaseAngle,w.PourDegreesPerUnit,extra);
                            angle+=turn;
                            if (_tour._request.RotatePathOnPour) heading+=turn;
                            pos=next;
                            break;
                        case RecipeAction.Vortex:
                        case RecipeAction.VortexArc:
                            pos=s.ExpectedPosition!.Value;
                            break;
                        case RecipeAction.Collect:
                            var g=_effect[i]!;
                            var t=g.Target;
                            float weight=g.Tier==3 ? 1 : g.Tier==2 ? .5f : .15f;
                            var mark=s.ExpectedPosition!.Value;
                            if (g.Tier==3 && _trial%3!=0) mark=t.Position;
                            if (g.Tier==2 && _trial%3==2) mark=(t.Position+mark)*.5f;
                            var missed=pos-mark;
                            e[r++]=weight*missed.X; e[r++]=weight*missed.Y;
                            if (g.Tier==1) break;
                            var diff=TierRules.DeltaAngle(t.Rotation,angle);
                            var old=TierRules.DeltaAngle(t.Rotation,s.ExpectedAngle);
                            float room=g.Tier==3 ? 7.6f : Math.Clamp(Math.Abs(old)+2,14,58);
                            e[r++]=(_trial%3==0 ? TierRules.DeltaAngle(s.ExpectedAngle,angle) :
                                diff-Math.Clamp(diff,-room,room))*.023f;
                            break;
                    }
                }
                e[0]=(spent-cap)*.032f;
            }

            // Damped minimum-norm correction d = -J' (JJ'+lambda I)^-1 r.
            // The system has at most 16 rows, independent of recipe length.
            private bool Project(int cap,int pass)
            {
                int n=_x.Length;
                Error(_residual,cap);
                float error=0;
                for (int r=0;r<_rows;r++) error+=_residual[r]*_residual[r];
                if (!(error>1e-7f)) return false;
                for (int k=0;k<n;k++)
                {
                    if (_scale[k]<=0) continue;
                    float value=_x[k];
                    _x[k]+=(_scale[k]*.004f);
                    Error(_test,cap);
                    _x[k]=value;
                    for (int r=0;r<_rows;r++) _jacobian[r,k]=(_test[r]-_residual[r])*250;
                }
                for (int r=0;r<_rows;r++)
                {
                    _normal[r,_rows]=-_residual[r];
                    for (int j=0;j<=r;j++)
                    {
                        double sum=j!=r ? 0 : pass<2 ? .0012 : .000025;
                        for (int k=0;k<n;k++)
                            if (_scale[k]>0) sum+=(double)_jacobian[r,k]*_jacobian[j,k];
                        _normal[r,j]=_normal[j,r]=sum;
                    }
                }
                for (int r=0;r<_rows;r++)
                {
                    var diag=_normal[r,r];
                    if (!(diag>0)) return false;
                    for (int j=r+1;j<=_rows;j++) _normal[r,j]/=diag;
                    for (int i=0;i<_rows;i++)
                    {
                        if (i==r) continue;
                        var f=_normal[i,r];
                        for (int j=r+1;j<=_rows;j++) _normal[i,j]-=f*_normal[r,j];
                    }
                }
                float last=0;
                for (int k=0;k<n;k++)
                {
                    var s=_steps[k];
                    if (s.Action==RecipeAction.Ingredient) { last=0; continue; }
                    if (_scale[k]<=0) continue;
                    double delta=0;
                    for (int r=0;r<_rows;r++) delta+=_jacobian[r,k]*_normal[r,_rows];
                    if (!double.IsFinite(delta)) return false;
                    var value=_x[k]+_scale[k]*(float)Math.Clamp(delta,-3,3);
                    if (s.Action==RecipeAction.Stir)
                    {
                        float lo=last+.008f;
                        if (s.StirToEnd) lo=Math.Max(lo,_tour._unground+.002f);
                        _x[k]=last=Math.Min(_tour._profile.Full.Length,Math.Max(lo,value));
                    }
                    else if (s.Action==RecipeAction.Salt)
                    {
                        _x[k]=Math.Max(0,value);
                        if (value<0) _scale[k]=0;
                    }
                    else _x[k]=Math.Max(0,value);
                }
                return true;
            }

            // Pin the total to the integer band and restore the spatial
            // constraints with only stir lengths and pours still movable.
            private bool Quantize(int cap)
            {
                double sum=0;
                for (int i=0;i<_x.Length;i++)
                    if (_steps[i].Action==RecipeAction.Salt) sum+=_x[i];
                if (!(sum>0) || !double.IsFinite(sum)) return false;
                double tally=0;
                int paid=0;
                for (int i=0;i<_x.Length;i++)
                {
                    if (_steps[i].Action!=RecipeAction.Salt) continue;
                    _scale[i]=0;
                    tally+=_x[i]*cap/sum;
                    int target=(int)Math.Round(tally);
                    _x[i]=target-paid;
                    paid=target;
                }
                return paid==cap;
            }

            private RecipeStep[]? Script()
            {
                var result=new List<RecipeStep>(_steps.Length);
                float arc=0;
                for (int i=0;i<_steps.Length;i++)
                {
                    var s=_steps[i];
                    var x=_x[i];
                    if (!float.IsFinite(x)) return null;
                    float grind=s.GrindFraction,travel=s.TravelDistance;
                    int count=s.Amount;
                    switch (s.Action)
                    {
                        case RecipeAction.Ingredient:
                            arc=0;
                            grind=_end[i]>0 ? _tour._profile.GrindAtArc(_x[_end[i]]) : 1;
                            break;
                        case RecipeAction.Salt:
                            if (x<1) continue;
                            count=(int)x;
                            break;
                        case RecipeAction.Stir:
                            travel=x-arc;
                            if (travel<.001f) return null;
                            arc=x;
                            break;
                        case RecipeAction.Pour:
                            if (_seed[i]>0)
                            {
                                if (x<.001f) continue;
                                travel=x;
                            }
                            break;
                        default:
                            result.Add(s);
                            continue;
                    }
                    result.Add(new RecipeStep(s.IngredientId,s.Name,grind,s.Instruction,s.ExpectedPosition,s.Action,
                        s.ExpectedAngle,travel,s.StirToEnd,s.MinimumGrind,s.IsTeleportation,count,s.TargetHeat,
                        queueOnly:s.QueueOnly));
                }
                return result.ToArray();
            }

            private static readonly int[] Drops={250,125,58,23,9,3,1};
            internal bool Try(Func<bool> stop,int? target=null)
            {
                if (!_valid || _trial>=Drops.Length*7) return false;
                int cap=Math.Max(_tour._grainFloor,target ?? Seed.SaltGrains-Drops[_trial%Drops.Length]);
                ++_trial;
                if ((target==null && cap>=Seed.SaltGrains) || _tour._limit()<=cap) return false;
                Array.Copy(_seed,_x,_seed.Length);
                for (int i=0;i<_scale.Length;i++)
                {
                    float range=.2f+1.4f*(float)_random.NextDouble();
                    _scale[i]=_steps[i].Action switch
                    {
                        RecipeAction.Salt=>range*(_trial%2==0 ? 26 : 11),
                        RecipeAction.Stir=>range,
                        RecipeAction.Pour when _seed[i]>0=>range,
                        _=>0
                    };
                }
                for (int pass=0;pass<8 && !stop();pass++)
                    if (!Project(cap,pass)) break;
                if (stop() || !Quantize(cap)) return false;
                for (int pass=0;pass<5 && !stop();pass++)
                    if (!Project(cap,pass)) break;
                return !stop() && Script() is {} script && SolverRoutes.Replay(_tour._request,script) is {} rebound &&
                    !_tour._expired() && _tour._submit(rebound);
            }
        }

        // An exact replay can touch the very edge of the grade window.
        // Try progressively wider margins under an integer budget, always
        // passing the result through the same physical and drift checks.
        internal void WidenMargin(RecipePlan seed,int lower)
        {
            if (_expired() || seed.Steps.Count>144 || !SearchRequest.IsFreshPot(_request) ||
                _profile.HasCacheDifference || _options.MemoryMiB<128) return;
            _grainFloor=lower;
            long end=Stopwatch.GetTimestamp()+(long)(Math.Min(.16,_options.BudgetSeconds*.1)*Stopwatch.Frequency);
            bool Stop()=>_expired() || Stopwatch.GetTimestamp()>=end;
            var fit=new JointFit(this,seed);
            foreach (int extra in new[]{0,1,2,3,4,5,6,8,11,15,20,27,36,50,75})
            {
                int cap=seed.SaltGrains+extra;
                if (Stop() || cap>=_limit() || fit.Try(Stop,cap)) return;
            }
        }

        private bool FitGrains(RecipePlan plan)
        {
            if (plan.Steps.Count>144 || !SearchRequest.IsFreshPot(_request) || _profile.HasCacheDifference ||
                plan.SaltGrains<=_grainFloor) return false;
            if (_joint?.Seed!=plan) _joint=new JointFit(this,plan);
            long until=Stopwatch.GetTimestamp()+(long)(Math.Min(.028,_options.BudgetSeconds*.012)*Stopwatch.Frequency);
            bool Stop()=>_expired() || Stopwatch.GetTimestamp()>=until;
            for (int i=0;i<10 && !Stop();i++)
                if (_joint.Try(Stop)) return true;
            return false;
        }
    }
}
