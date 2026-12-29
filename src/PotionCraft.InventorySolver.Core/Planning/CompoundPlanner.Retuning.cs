using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // Parameterize a partial whirl by its swept angle. Keeping the old
        // entry point fixed overconstrains all the grinds leading up to the
        // whirl. Conversely a full teleport is a reset, so its old model
        // continues to apply. Unsupported spirals keep the fixed-entry fit.
        internal sealed class ArcControl
        {
            internal readonly VortexDefinition Gate;
            internal readonly float Theta;
            private readonly Point2 _correction;
            private readonly float _pitch;
            private readonly VortexSettings _settings;

            private ArcControl(VortexSettings settings,VortexDefinition gate,float theta,Point2 correction)
            {
                _settings=settings;
                Gate=gate;
                Theta=theta;
                _correction=correction;
                _pitch=settings.SpiralStep/(2*MathF.PI);
            }

            internal static ArcControl? From(VortexSettings settings,VortexDefinition gate,Point2 start,
                Point2 finish,float distance)
            {
                if (settings.SpiralThetaPower!=1 || !(settings.SpiralStep>.001f) || distance<.08f)
                    return null;
                float radius=start.DistanceTo(gate.EntryCenter);
                float lo=0,hi=(radius-.14f)*(2*MathF.PI/settings.SpiralStep);
                if (hi<=0) return null;
                // Invert the actual arc length instead of taking the angle
                // between endpoints. A single step can exceed a full turn.
                for (int i=0;i<19;i++)
                {
                    float at=.5f*(lo+hi);
                    if (ReachabilitySearch.PredictArc(settings,start,gate,at,out _,out float d) && d>distance)
                        hi=at;
                    else lo=at;
                }
                if (!ReachabilitySearch.PredictArc(settings,start,gate,hi,out var point,out float length) ||
                    Math.Abs(length-distance)>.004f || point.DistanceTo(finish)>.05f) return null;
                return new ArcControl(settings,gate,hi,finish-point);
            }

            internal Point2 Advance(Point2 at,float theta,out float distance,out float deficit)
            {
                float radius=at.DistanceTo(Gate.EntryCenter);
                float sweep=Math.Min(theta,Math.Max(0,(radius-.135f)/_pitch));
                deficit=Math.Max(0,.135f+theta*_pitch-radius);
                if (ReachabilitySearch.PredictArc(_settings,at,Gate,sweep,out var point,out distance))
                    return point+_correction;
                distance=0;
                return at;
            }
        }

        // Store stirring cuts in the coordinates of the ingredient being
        // consumed, not as a distance from the last pickup. A replacement
        // changes the distance on all earlier parts of a queued stroke.
        internal sealed class StrokeProgram
        {
            internal readonly Stop[] Path;
            internal readonly Material?[] Items;
            internal readonly int[] Until;
            internal readonly float[] Length, Cut;
            internal readonly EffectGoal?[] Goals;
            internal readonly VortexDefinition?[] Gates;
            internal readonly ArcControl?[] Arcs;
            internal readonly List<int> Buys=new();
            internal readonly double Price;
            private StrokeProgram(Stop[] path)
            {
                Path=path;
                Price=path[^1].Cost;
                Items=new Material?[path.Length];
                Until=new int[path.Length];
                Length=new float[path.Length];
                Cut=new float[path.Length];
                Goals=new EffectGoal?[path.Length];
                Gates=new VortexDefinition?[path.Length];
                Arcs=new ArcControl?[path.Length];
            }

            internal static StrokeProgram? Read(EffectTour tour,Stop[] path)
            {
                if (path.Length<3 || path.Length>320 || path[0].Tail!=null) return null;
                var p=new StrokeProgram(path);
                int cursor=0;
                float used=0;
                for (int i=1;i<path.Length;i++)
                {
                    var s=path[i].Step!;
                    if (s.Action==RecipeAction.Collect)
                    {
                        if ((p.Goals[i]=tour._request.Compound!.Find(s.IngredientId))==null) return null;
                    }
                    if (s.Action==RecipeAction.Vortex)
                    {
                        if ((p.Gates[i]=Array.Find(tour._gates,v=>"vortex:"+v.Id==s.IngredientId))==null)
                            return null;
                    }
                    if (s.Action==RecipeAction.VortexArc &&
                        Array.Find(tour._gates,v=>"vortex:"+v.Id==s.IngredientId) is {} portal)
                        p.Arcs[i]=ArcControl.From(tour._world.Physics.Vortex,portal,
                            path[i-1].At,path[i].At,s.TravelDistance);
                    if (s.Action==RecipeAction.Salt && s.IngredientId!=tour._world.Salts.SunId &&
                        s.IngredientId!=tour._world.Salts.MoonId) return null;
                    if (s.Action==RecipeAction.Teleport || s.AdaptiveStir) return null;
                    if (s.Action==RecipeAction.Ingredient)
                    {
                        var herb=Array.Find(tour._stock,m=>m.Item.Id==s.IngredientId);
                        if (herb==null || s.IsTeleportation && s.QueueOnly) return null;
                        p.Items[i]=herb;
                        p.Length[i]=herb.Profile.PrefixAt(s.GrindFraction).Length;
                        if (s.IsTeleportation) continue;
                        p.Buys.Add(i);
                        if (s.QueueOnly) continue;
                    }
                    else if (s.Action!=RecipeAction.Stir) continue;
                    if (cursor>=p.Buys.Count) return null;
                    if (s.StirToEnd)
                    {
                        cursor=p.Buys.Count;
                        used=0;
                        p.Until[i]=p.Buys[^1];
                        p.Cut[i]=1;
                        continue;
                    }
                    float left=s.TravelDistance;
                    while (cursor<p.Buys.Count)
                    {
                        int at=p.Buys[cursor];
                        float d=p.Length[at];
                        if (d<=.0001f) return null;
                        p.Until[i]=at;
                        if (left+used<d-.0002f)
                        {
                            used+=left;
                            p.Cut[i]=used/d;
                            left=0;
                            break;
                        }
                        p.Cut[i]=1;
                        left-=d-used;
                        used=0;
                        ++cursor;
                        if (left<.0002f) break;
                    }
                    if (left>.005f) return null;
                }
                return p;
            }
        }

        // Enumerate price-changing moves independently of the continuous
        // solve. The predicted displacement only orders trials. Neither it
        // nor a small least-squares error establishes a valid recipe.
        internal sealed class Retuning
        {
            internal sealed class Edit
            {
                internal readonly StrokeProgram Program;
                internal readonly int Index, Remove, Salt, Omit;
                internal readonly int OtherSalt, OtherAmount;
                internal readonly Material? Second;
                internal readonly float SecondGrind;
                internal readonly Material? Substitute;
                internal readonly float Grind;
                internal readonly double Cost, Merit;
                internal Edit(StrokeProgram program,int index,Material? herb,float grind,double price,
                    double merit,int remove=0,int salt=0,Material? second=null,float secondGrind=0,int omit=0,
                    int otherSalt=0,int otherAmount=0)
                {
                    Program=program;
                    Index=index;
                    Substitute=herb;
                    Grind=grind;
                    Cost=price;
                    Merit=merit;
                    Remove=remove;
                    Second=second;
                    SecondGrind=secondGrind;
                    Omit=omit;
                    Salt=salt;
                    OtherSalt=otherSalt;
                    OtherAmount=otherAmount;
                }
            }

            private readonly List<Edit> _jobs=new();
            private readonly List<StrokeProgram> _plans=new();
            private readonly HashSet<int> _seen=new();
            private int _round;
            // A pair of inexpensive curves can cover an interval for which
            // no single replacement has enough reach. Query the existing
            // displacement index, then fit both grinds together in the full
            // sequence. The old turns, pours and paid cuts remain variables.
            private PairIndex? _localPairs;
            private void Trade(EffectTour tour,StrokeProgram program,int pos,int mark,Func<bool> expired)
            {
                var buys=program.Buys;
                if (pos+1>=buys.Count || tour._ordinary.Length==0 || tour._options.MemoryMiB<512) return;
                var pairs=tour._cache.Pairs ?? (_localPairs??=PairIndex.Build(tour._ordinary.Take(22).ToArray(),expired));
                if (pairs==null || expired()) return;
                int first=buys[pos];
                var route=program.Path;
                Point2 Tip(int i)=>program.Items[i]!.Profile.AtGrind(route[i].Step!.GrindFraction).End;
                var start=Tip(first);
                var delta=start;
                double paid=program.Items[first]!.Item.BasePrice;
                for (int k=1;k<=2 && pos+k<buys.Count;k++)
                {
                    int last=buys[pos+k];
                    if (last-first>8 || expired()) break;
                    // Collection preserves the path. A pair can straddle it,
                    // provided the joint fit still reaches the pickup. Do not
                    // add displacements across a jump or a spiral.
                    for (int i=buys[pos+k-1]+1;i<last;i++)
                        if (route[i].Step!.Action is RecipeAction.Vortex or RecipeAction.VortexArc or
                            RecipeAction.VortexPulse or RecipeAction.Teleport || route[i].Step!.IsTeleportation) return;
                    delta+=Tip(last);
                    paid+=program.Items[last]!.Item.BasePrice;
                    if (paid<=2*tour._ordinary[0].Item.BasePrice+.001) continue;
                    int x=(int)Math.Round(delta.X),y=(int)Math.Round(delta.Y);
                    var candidates=new List<Edit>();
                    for (int u=x-2;u<=x+2;u++)
                    for (int v=y-2;v<=y+2;v++)
                    {
                        if (!pairs.Buckets.TryGetValue((u,v),out var bucket)) continue;
                        foreach (var pair in bucket)
                        {
                            if (pair.Price>=paid-.001) break;
                            if (k==1 && (pair.A.Item.Id==program.Items[first]!.Item.Id ||
                                pair.B.Item.Id==program.Items[last]!.Item.Id)) continue;
                            double residual=pair.Delta.DistanceTo(delta);
                            double gain=paid-pair.Price;
                            if (residual>1.5+Math.Min(1.4,.17*gain)) continue;
                            double shift=pair.U.Path.End.DistanceTo(start);
                            double score=5.8+.53*Math.Min(gain,12)-1.38*residual-.26*shift-.35*(k-1);
                            if (score<2.2) continue;
                            candidates.Add(new Edit(program,first,pair.A,pair.U.Grind,program.Price-gain,score,
                                remove:last,second:pair.B,secondGrind:pair.V.Grind,omit:k==1 ? 0 : buys[pos+1]));
                        }
                    }
                    int keep=0;
                    foreach (var bid in candidates.OrderByDescending(q=>q.Merit))
                    {
                        if (!_seen.Add(HashCode.Combine(mark,last,bid.Substitute!.Item.Id,bid.Second!.Item.Id))) continue;
                        _jobs.Add(bid);
                        if (++keep==4) break;
                    }
                }
            }

            internal void Add(EffectTour tour,Stop[] route,Func<bool> expired)
            {
                if (expired() || StrokeProgram.Read(tour,route) is not {} program) return;
                _plans.Add(program);
                if (_plans.Count>7)
                {
                    _jobs.RemoveAll(x=>x.Program==_plans[0]);
                    _plans.RemoveAt(0);
                }
                if (_seen.Count>12000) _seen.Clear();
                var total=program.Price;
                var buys=program.Buys;
                for (int i=1;i<route.Length && !expired();++i)
                {
                    var s=route[i].Step!;
                    var paid=route[i].Cost-route[i-1].Cost;
                    if (paid<=.001) continue;
                    int mark=HashCode.Combine(s.IngredientId,(int)Math.Round(route[i-1].At.X*8),
                        (int)Math.Round(route[i-1].At.Y*8),(int)(route[i-1].Angle*3),
                        (int)((route[i-1].Tail?.Length ?? 0)*4),(int)(total*10),i,
                        route[Math.Min(i+2,route.Length-1)].Step!.IngredientId);
                    if (s.Action==RecipeAction.Salt)
                    {
                        foreach (int drop in new[]{s.Amount,Math.Max(1,s.Amount/4),Math.Min(5,s.Amount),1}.Distinct())
                        {
                            if (!_seen.Add(HashCode.Combine(mark,drop))) continue;
                            double saving=paid*drop/s.Amount;
                            _jobs.Add(new Edit(program,i,null,0,total-saving,3+Math.Min(3,saving)-.04*drop,
                                salt:s.Amount-drop));
                        }
                        continue;
                    }
                    if (program.Items[i] is not {} old || s.IsTeleportation) continue;
                    int pos=buys.IndexOf(i);
                    if (pos>=0) Trade(tour,program,pos,mark,expired);
                    if (expired()) return;
                    var end=old.Profile.AtGrind(s.GrindFraction).End;
                    if (_seen.Add(HashCode.Combine(mark,0)))
                        _jobs.Add(new Edit(program,i,null,0,total-paid,
                            6+.55*Math.Min(15,paid)-1.24*end.Length));
                    for (int pair=0;pair<=1;pair++)
                    {
                        int remove=0;
                        var offset=end;
                        double allowance=paid;
                        if (pair==1)
                        {
                            if (pos+1>=buys.Count || buys[pos+1]-i>6) break;
                            remove=buys[pos+1];
                            var next=program.Items[remove]!;
                            allowance+=next.Item.BasePrice;
                            offset+=next.Profile.AtGrind(route[remove].Step!.GrindFraction).End;
                        }
                        var ranks=new List<Edit>();
                        foreach (var herb in tour._ordinary)
                        {
                            if (herb.Item.BasePrice>=allowance-.001) break;
                            float min=herb.Profile.PrefixAt(0).Length;
                            var curve=herb.Profile.Full;
                            float best=curve.End.DistanceTo(offset),grind=1;
                            for (int j=0;j<curve.Points.Count;j+=3)
                            {
                                float arc=curve.ArcAt(j);
                                if (arc<min) continue;
                                float d=curve.Points[j].DistanceTo(offset);
                                if (d>=best) continue;
                                best=d;
                                grind=herb.Profile.GrindAtArc(arc);
                            }
                            double saving=allowance-herb.Item.BasePrice;
                            double merit=5+.57*Math.Min(saving,13)-1.48*best-pair*.75;
                            ranks.Add(new Edit(program,i,herb,grind,total-saving,merit,remove));
                        }
                        foreach (var job in ranks.OrderByDescending(r=>r.Merit).Take(6))
                            if (_seen.Add(HashCode.Combine(mark,remove,job.Substitute!.Item.Id)))
                                _jobs.Add(job);
                    }
                }
            }

            internal Edit[][] Take(int lanes,double ceiling)
            {
                _jobs.RemoveAll(x=>x.Cost>ceiling*1.06+.001);
                if (lanes<=0 || _jobs.Count==0) return Array.Empty<Edit[]>();
                bool novelty=++_round%4==0;
                double Rank(Edit e) => e.Merit-.8*Math.Max(0,e.Cost-ceiling);
                _jobs.Sort((a,b)=>Rank(b).CompareTo(Rank(a)));
                if (_jobs.Count>800) _jobs.RemoveRange(800,_jobs.Count-800);
                var parts=new List<Edit>[Math.Min(lanes,_jobs.Count)];
                for (int j=0;j<parts.Length;j++) parts[j]=new List<Edit>();
                var used=new HashSet<(StrokeProgram,int)>();
                var chosen=new HashSet<Edit>();
                for (int pass=0;pass<2;++pass)
                {
                    foreach (var edit in _jobs)
                    {
                        if (chosen.Count>=12*parts.Length) break;
                        if (chosen.Contains(edit) || pass==0 && !used.Add((edit.Program,edit.Index))) continue;
                        if (novelty && pass==0 && edit.Remove==0 && edit.Substitute!=null) continue;
                        parts[chosen.Count%parts.Length].Add(edit);
                        chosen.Add(edit);
                    }
                }
                _jobs.RemoveAll(chosen.Contains);
                return parts.Select(p=>p.ToArray()).ToArray();
            }

            internal void Defer(Edit[] jobs,int done)
            {
                for (int i=done;i<jobs.Length;++i) _jobs.Add(jobs[i]);
            }
        }

        // Kinematic proposal only. This deliberately omits walls, heat,
        // swamps and frames. No projected position is a search checkpoint.
        // Every output goes through the exact empty-pot replay and Submit.
        private sealed class StrokeFit
        {
            private readonly EffectTour _tour;
            private readonly Retuning.Edit _edit;
            private readonly StrokeProgram _program;
            private readonly Stop[] _path;
            private readonly Material?[] _items;
            private readonly WorldSnapshot _world;
            private readonly float[] _x,_low,_high,_orient;
            private readonly int[] _active;
            private readonly int _rows;
            private int _count;
            private double _sum;
            private readonly List<int> _origins=new();
            private Point2 _guard;
            private int _guardIndex;

            internal StrokeFit(EffectTour tour,Retuning.Edit edit)
            {
                _tour=tour;
                _edit=edit;
                _program=edit.Program;
                _path=_program.Path;
                _world=tour._world;
                _items=(Material?[])_program.Items.Clone();
                _items[edit.Index]=edit.Substitute;
                if (edit.Remove>0) _items[edit.Remove]=edit.Second;
                if (edit.Omit>0) _items[edit.Omit]=null;
                int n=_path.Length;
                _x=new float[4*n];
                _low=new float[4*n];
                _high=new float[4*n];
                _orient=new float[n];
                _rows=10*n;
                var knobs=new List<int>();
                void Set(int id,float start,float low,float high,bool free)
                {
                    if (high<low) high=low;
                    _x[id]=Math.Clamp(start,low,high);
                    _low[id]=low;
                    _high[id]=high;
                    if (free && high-low>.001f) knobs.Add(id);
                }
                for (int i=1;i<n;i++)
                {
                    var s=_path[i].Step!;
                    int local=Math.Abs(i-edit.Index);
                    bool involved=local<=13 || _program.Until[i]==edit.Index;
                    if (_items[i] is {} m)
                    {
                        float d=i==edit.Index ? m.Profile.PrefixAt(edit.Grind).Length :
                            i==edit.Remove ? m.Profile.PrefixAt(edit.SecondGrind).Length : _program.Length[i];
                        Set(4*i,d,m.Profile.PrefixAt(0).Length,m.Profile.Full.Length,involved && !s.IsTeleportation);
                    }
                    int end=_program.Until[i];
                    if (end>0 && _items[end] is {} last && _program.Cut[i]<1)
                        Set(4*i+1,_program.Cut[i]*_x[4*end],.01f,last.Profile.Full.Length,involved);
                    float radius=_path[i-1].At.DistanceTo(tour._home);
                    if (s.Action==RecipeAction.Pour)
                        Set(4*i+2,s.TravelDistance,0,radius+8,involved);
                    if (involved && _program.Arcs[i] is {} arc)
                        Set(4*i+2,arc.Theta,.02f,arc.Theta+3.5f,true);
                    if (local<=5 && radius>.25f && (s.Action==RecipeAction.Ingredient ||
                        s.Action==RecipeAction.Collect || s.Action==RecipeAction.Stir) &&
                        _path[i-1].Step?.Action!=RecipeAction.Pour)
                        Set(4*i+3,0,0,radius+6,true);
                }
                _active=knobs.OrderBy(k=>Math.Abs(k/4-edit.Index)).Take(22).ToArray();
            }

            private void Residual(float[] dst,float r)
            {
                dst[_count++]=r;
                _sum+=r*r;
            }
            private void Error(float[] dst,Point2 delta,float scale)
            {
                Residual(dst,delta.X*scale);
                Residual(dst,delta.Y*scale);
            }

            // The grade and the contact collider have different centers.
            // Project onto their intersection, including the hole for I/II.
            private void Contact(float[] dst,EffectGoal goal,Point2 at,float angle,Stop old)
            {
                var delta=at-goal.Target.Position;
                var offset=_world.Physics.Offset.Rotate(angle);
                float d=delta.Length;
                float a=Math.Abs(TierRules.DeltaAngle(angle,goal.Target.Rotation));
                float Bound(int tier)
                {
                    float lo=0,hi=goal.Radius+offset.Length+.1f;
                    if (_world.Tiers.Tier(0,a,float.PositiveInfinity)<tier) return 0;
                    for (int k=0;k<12;k++)
                    {
                        float r=(lo+hi)*.5f;
                        if (_world.Tiers.Tier(r,a,float.PositiveInfinity)>=tier) lo=r;
                        else hi=r;
                    }
                    return lo;
                }
                float inner=goal.Tier==3 ? 0 : Bound(goal.Tier+1);
                float outer=goal.Tier==1 ? float.PositiveInfinity : Bound(goal.Tier);
                float margin=goal.Tier==1 ? .046f : .022f;
                if (inner>0) inner+=margin;
                outer=Math.Max(inner,outer-margin);
                var dir=d>.001f ? delta/d : old.At-goal.Target.Position;
                Error(dst,dir*(d-Math.Clamp(d,inner,outer)),1);
                var v=delta+offset;
                Error(dst,v,Math.Max(0,1-(goal.Radius-margin)/Math.Max(.001f,v.Length)));
                // When the required grade has no radius at this angle, give
                // the solver a gradient towards the donor's feasible angle.
                float turn=TierRules.DeltaAngle(angle,old.Angle);
                Residual(dst,turn*(outer<.001f ? .06f : .001f));
                Error(dst,at-old.At,.007f);
            }

            private double Project(float[] dst,List<RecipeStep>? output=null)
            {
                _count=0;
                _sum=0;
                if (output!=null) _origins.Clear();
                Point2 at=_path[0].At;
                float angle=_path[0].Angle,rotation=0,consumed=0;
                int cursor=0,added=0;
                var buys=_program.Buys;
                var home=_tour._home;
                void Pour(float amount,RecipeStep? source)
                {
                    float radius=at.DistanceTo(home);
                    float distance=Math.Min(radius,amount);
                    float extra=0;
                    if (source!=null && source.ExpectedPosition!.Value.DistanceTo(home)<.00001f &&
                        _world.PourDegreesPerUnit>0 && distance>=radius)
                        extra=Math.Max(0,Math.Abs(TierRules.DeltaAngle(angle,source.ExpectedAngle))/
                            _world.PourDegreesPerUnit-distance);
                    if (distance<.001f && extra==0) return;
                    var end=distance>=radius ? home : at+(home-at)*(distance/radius);
                    float delta=BrewingSimulator.PourRotation(at,end,home,angle,
                        _world.BaseAngle,_world.PourDegreesPerUnit,extra);
                    angle+=delta;
                    if (_tour._request.RotatePathOnPour) rotation+=delta;
                    at=end;
                    output?.Add(new RecipeStep("base:"+_tour._request.Snapshot.BaseId,"倒基底液",0,
                        "向原点加水",at,RecipeAction.Pour,angle,distance,false));
                }
                for (int i=1;i<_path.Length;++i)
                {
                    var s=_path[i].Step!;
                    if (output!=null)
                        while (_origins.Count<output.Count) _origins.Add(i-1);
                    if (_x[4*i+3]>.0001f) Pour(_x[4*i+3],null);
                    if (i==_guardIndex) Error(dst,at-_guard,.84f);
                    if (s.Action==RecipeAction.Ingredient)
                    {
                        if (s.IsTeleportation)
                        {
                            at+=_items[i]!.Profile.AtGrind(s.GrindFraction).End;
                            output?.Add(s);
                            continue;
                        }
                        ++added;
                        _orient[i]=rotation;
                        if (output!=null && _items[i] is {} herb)
                        {
                            float grind=i!=_edit.Index && i!=_edit.Remove && Math.Abs(_x[4*i]-_program.Length[i])<.00001f
                                ? s.GrindFraction : herb.Profile.GrindAtArc(_x[4*i]);
                            output.Add(new RecipeStep(herb.Item.Id,herb.Item.Name,grind,
                                "加入材料，暂不搅拌",at,expectedAngle:angle,queueOnly:true));
                        }
                        if (s.QueueOnly) continue;
                    }
                    if (_program.Until[i]!=0)
                    {
                        int until=_program.Until[i];
                        float distance=0;
                        while (cursor<added && buys[cursor]<=until)
                        {
                            int j=buys[cursor];
                            var herb=_items[j];
                            if (herb!=null)
                            {
                                float length=_x[4*j];
                                float end=j==until && _program.Cut[i]<1 ?
                                    Math.Clamp(_x[4*i+1],consumed,length) : length;
                                var curve=herb.Profile.Full;
                                var move=curve.AtDistance(end)-curve.AtDistance(consumed);
                                float turn=rotation-_orient[j];
                                at+=turn==0 ? move : move.Rotate(turn);
                                distance+=end-consumed;
                                if (end<length-.0001f)
                                {
                                    consumed=end;
                                    break;
                                }
                            }
                            ++cursor;
                            consumed=0;
                        }
                        if (output!=null && distance>.0001f)
                        {
                            bool full=true;
                            for (int k=cursor;k<added;k++)
                                if (_items[buys[k]]!=null) { full=false; break; }
                            string note=full ? "冷锅搅到底" : "搅到标记处，保留余路";
                            if (output.Count>0 && output[^1] is { Action:RecipeAction.Ingredient,QueueOnly:true } prev &&
                                s.Action==RecipeAction.Ingredient && _items[i]!=null)
                                output[^1]=new RecipeStep(prev.IngredientId,prev.Name,prev.GrindFraction,
                                    note,at,RecipeAction.Ingredient,angle,distance,full);
                            else output.Add(new RecipeStep("","沿余路搅拌",0,note,at,
                                RecipeAction.Stir,angle,distance,full));
                        }
                    }
                    else if (s.Action==RecipeAction.Pour) Pour(_x[4*i+2],s);
                    else if (s.Action==RecipeAction.Salt)
                    {
                        int count=i==_edit.Index ? _edit.Salt : i==_edit.OtherSalt ? _edit.OtherAmount : s.Amount;
                        if (count==0) continue;
                        float delta=count*(s.IngredientId==_world.Salts.SunId ?
                            _world.Salts.SunDeltaDegrees : _world.Salts.MoonDeltaDegrees);
                        rotation+=delta;
                        angle+=delta;
                        output?.Add(new RecipeStep(s.IngredientId,s.Name,0,s.Instruction,at,
                            RecipeAction.Salt,angle,amount:count));
                    }
                    else if (_program.Gates[i] is {} gate)
                    {
                        var v=at+_world.Physics.Offset.Rotate(angle)-gate.ColliderCenter;
                        float r=gate.ColliderRadius+_world.Physics.Radius-.15f;
                        Error(dst,v,Math.Max(0,1-r/Math.Max(.001f,v.Length)));
                        Error(dst,at-_path[i-1].At,.018f);
                        at=gate.ExitCenter;
                        output?.Add(s);
                    }
                    else if (_program.Goals[i] is {} goal)
                    {
                        Contact(dst,goal,at,angle,_path[i]);
                        output?.Add(s);
                    }
                    else if (_program.Arcs[i] is {} arc && _high[4*i+2]>0)
                    {
                        var gateIn=arc.Gate;
                        var delta=at+_world.Physics.Offset.Rotate(angle)-gateIn.ColliderCenter;
                        float radius=gateIn.ColliderRadius+_world.Physics.Radius-.09f;
                        Error(dst,delta,Math.Max(0,1-radius/Math.Max(.001f,delta.Length)));
                        at=arc.Advance(at,_x[4*i+2],out float travel,out float deficit);
                        Residual(dst,deficit);
                        Residual(dst,Math.Max(0,.06f-travel));
                        if (output!=null && travel>.04f)
                            output.Add(new RecipeStep(s.IngredientId,s.Name,0,s.Instruction,at,
                                RecipeAction.VortexArc,angle,travel));
                    }
                    else if (s.Action is RecipeAction.VortexArc or RecipeAction.VortexPulse)
                    {
                        // Preserve the actual entry. Replay will simulate the arc.
                        Error(dst,at-_path[i-1].At,1.6f);
                        Residual(dst,.05f*TierRules.DeltaAngle(angle,_path[i-1].Angle));
                        at=_path[i].At;
                        output?.Add(s);
                    }
                }
                if (output!=null)
                    while (_origins.Count<output.Count) _origins.Add(_path.Length-1);
                return _sum;
            }

            // A kinematic fit can cross a bone bed. Use the first failing
            // stroke as a local constraint. Probe translations of the actual
            // stroke only to suggest a new inlet. Changing any earlier grind
            // can change this very stroke, so the entire bottle is replayed.
            internal bool Protect(int failed,Point2 start,float angle,float hp,Polyline path,
                BrewingSimulator sim,Func<bool> expired)
            {
                if (failed<0 || failed>=_origins.Count || path.Length<.1f || expired()) return false;
                int i=_origins[failed];
                if (i<=1 || _guardIndex==i) return false;
                var original=_path[i-1].At;
                float floor=_tour._reserve+.014f;
                bool Safe(Point2 point)
                {
                    if (expired()) return false;
                    var hit=RecipeReplay.Stir(_world.Physics,sim,point,path,angle,hp,null);
                    return hit.Success && hit.Minimum>floor;
                }
                if (original.DistanceTo(start)>.015f && original.DistanceTo(start)<2.5f && Safe(original))
                {
                    _guardIndex=i;
                    _guard=original;
                    return true;
                }
                // Locate the longest uninterrupted hazard on the failed
                // segment. Bias translations perpendicular to its tangent.
                var field=_world.Motion;
                int n=Math.Clamp((int)Math.Ceiling(path.Length/.22f),2,240);
                float step=path.Length/n,longest=0,run=0,pivot=0;
                for (int k=0;k<n;++k)
                {
                    float t=(k+.5f)*step;
                    int cell=field.Cell(start+path.AtDistance(t));
                    if (cell>=0 && field.Grid.Costs[cell]<=1) { run=0; continue; }
                    run+=step;
                    if (run<=longest) continue;
                    longest=run;
                    pivot=t+.5f*(step-run);
                }
                if (longest<.42f) return false;
                var mid=start+path.AtDistance(pivot);
                var tangent=path.AtDistance(Math.Min(path.Length,pivot+.3f))-
                    path.AtDistance(Math.Max(0,pivot-.3f));
                var shifts=new List<(float price,Point2 point)>();
                for (int k=0;k<12;++k)
                {
                    var u=new Point2(1,0).Rotate(k*30);
                    for (float d=.2f;d<=2.5f;d+=.26f)
                    {
                        int cell=field.Cell(mid+u*d);
                        if (cell<0 || field.Grid.Costs[cell]>1) continue;
                        var shift=u*(d+.1f);
                        shifts.Add((d+Math.Abs(Point2.Dot(tangent,u))+.22f*(start+shift).DistanceTo(original),
                            start+shift));
                        break;
                    }
                }
                foreach (var move in shifts.OrderBy(x=>x.price).Take(5))
                {
                    if (!Safe(move.point)) continue;
                    _guardIndex=i;
                    _guard=move.point;
                    return true;
                }
                return false;
            }

            // Bounded damped least squares. Columns with no leverage on
            // the current misses cost no real replays. Limit the step near
            // a turn of the polyline and relinearize after each success.
            internal RecipeStep[]? Solve(Func<bool> expired)
            {
                int n=_active.Length;
                var r=new float[_rows];
                double loss=Project(r);
                if (!double.IsFinite(loss)) return null;
                int m=_count;
                var tmp=new float[_rows];
                var jac=new float[n*m];
                var system=new double[n*(n+1)];
                var current=new float[n];
                var delta=new double[n];
                double damping=.04;
                int stalls=0;
                for (int iter=0;n>0 && loss>.00005 && iter<15 && !expired();++iter)
                {
                    for (int i=0;i<n;i++)
                    {
                        int k=_active[i];
                        float x=current[i]=_x[k];
                        float h=Math.Min(.018f,Math.Max(_high[k]-x,x-_low[k]));
                        if (x+h>_high[k]) h=-h;
                        _x[k]+=h;
                        Project(tmp);
                        _x[k]=x;
                        for (int j=0;j<m;j++) jac[i*m+j]=(tmp[j]-r[j])/h;
                    }
                    int width=n+1;
                    for (int i=0;i<n;i++)
                    {
                        for (int j=0;j<=i;j++)
                        {
                            double dot=0;
                            for (int p=0;p<m;p++) dot+=jac[i*m+p]*jac[j*m+p];
                            system[i*width+j]=system[j*width+i]=dot+(i==j ? damping : 0);
                        }
                        double b=0;
                        for (int p=0;p<m;p++) b-=jac[i*m+p]*r[p];
                        system[i*width+n]=b;
                    }
                    // Box-constrained solve. At a full grind or an empty
                    // draw, an outward step has zero leverage. Project during
                    // the solve so other columns can take up that motion.
                    Array.Clear(delta,0,n);
                    for (int sweep=0;sweep<10;sweep++)
                    {
                        for (int j=0;j<n;j++)
                        {
                            int i=sweep%2==0 ? j : n-j-1;
                            int row=i*width,knob=_active[i];
                            double b=system[row+n];
                            for (int k=0;k<n;k++) if (k!=i) b-=system[row+k]*delta[k];
                            delta[i]=Math.Clamp(b/system[row+i],
                                Math.Max(-2,_low[knob]-current[i]),Math.Min(2,_high[knob]-current[i]));
                        }
                    }
                    bool better=false;
                    for (float alpha=1;alpha>=.125f;alpha*=.5f)
                    {
                        for (int j=0;j<n;j++)
                        {
                            int k=_active[j];
                            float step=(float)delta[j];
                            _x[k]=Math.Clamp(current[j]+alpha*step,_low[k],_high[k]);
                        }
                        double error=Project(tmp);
                        if (error>=loss-1e-8 || !double.IsFinite(error)) continue;
                        loss=error;
                        (r,tmp)=(tmp,r);
                        damping=Math.Max(.0004,damping*.55);
                        better=true;
                        stalls=0;
                        break;
                    }
                    if (!better)
                    {
                        for (int j=0;j<n;j++) _x[_active[j]]=current[j];
                        damping*=8;
                        if (++stalls>=3) break;
                    }
                }
                if (loss>.065 || expired()) return null;
                var result=new List<RecipeStep>(_path.Length+4);
                Project(tmp,result);
                return result.ToArray();
            }
        }

        internal sealed class TuneResult
        {
            internal int Tried, Fitted, Replayed, Protected;
            internal bool Adjusted;
            internal RecipeStep[]? Steps;
            internal double Cost=double.PositiveInfinity;
        }

        internal TuneResult Retune(Retuning.Edit[] jobs,double limit,Func<bool> expired)
        {
            var result=new TuneResult();
            var ledger=new MaterialCostLedger(_request.Snapshot);
            var sim=new BrewingSimulator(_world.Map,_world.Physics,_token,_request.AllowVortex,
                _world.SpatialIndex,false);
            foreach (var job in jobs)
            {
                if (expired()) break;
                ++result.Tried;
                if (job.Cost>=Math.Min(limit,result.Cost)-.001) continue;
                var fit=new StrokeFit(this,job);
                for (int attempt=0;attempt<2 && !expired();++attempt)
                {
                    var steps=fit.Solve(expired);
                    if (steps==null || expired()) break;
                    if (attempt==0) ++result.Fitted;
                    if (_cache.BadStarts?.Contains(steps)==true || _cache.Strikes?.Contains(steps)==true) break;
                    var trace=new List<RecipeStep>(steps.Length);
                    var plan=new RecipePlan(_request.Snapshot.Sequence,_request.Target.Id,steps,"",
                        _request.Compound!.Goals[0].Tier);
                    int stroke=-1;
                    Point2 start=default;
                    float angle=0,before=0,hp=_request.Snapshot.Brew!.Health;
                    Polyline? path=null;
                    var check=RecipeReplay.RunObserved(_request,plan,simulator:sim,trace:trace,correctFinalPour:false,
                        observe:(i,p,a,health,left)=>hp=health,
                        observeStroke:(i,p,a,curve)=>{stroke=i; start=p; angle=a; before=hp; path=curve;});
                    if (!check.Success || check.MinimumHealth<=_reserve)
                    {
                        if (attempt!=0 || path==null || check.FailedStrokePrefix!=stroke+1 ||
                            !fit.Protect(stroke,start,angle,before,path,sim,expired)) break;
                        ++result.Protected;
                        continue;
                    }
                    ++result.Replayed;
                    double price=ledger.Estimate(trace).Added;
                    if (price>=Math.Min(Math.Min(limit,result.Cost),job.Program.Price)-.001) break;
                    result.Cost=price;
                    result.Steps=trace.ToArray();
                    result.Adjusted=attempt!=0;
                    break;
                }
            }
            return result;
        }
    }
}
