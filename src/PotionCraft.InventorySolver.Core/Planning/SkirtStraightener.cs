using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal static partial class SkirtStraightener
{
    // The caller still owns the terminal pour, correction, collection,
    // inventory check and full replay. The paid path may outlive the target.
    internal static void Search(SearchRequest request,int count,Func<bool> expired,Action<IReadOnlyList<RecipeStep>> offer)
    {
        if (count<1 || count>SearchPolicy.MaxSkirts || expired() || !request.AllowRotationSalts || request.PendingSegments.Count!=0 ||
            request.Snapshot.Brew is not {} brew || brew.Health<=0) return;
        var def=request.World.Ingredients.FirstOrDefault(d=>d.Id==SearchPolicy.PhantomSkirtId && !d.IsTeleportation);
        if (def==null || !request.Snapshot.Inventory.Any(i=>i.Id==def.Id && i.Count>=count)) return;
        var salt=request.World.Salts;
        var step=Math.Abs(salt.MoonDeltaDegrees);
        // Grain headings live on a circle when the two directions are
        // exact inverses and a whole turn is an integral number of grains.
        if (!(step>=.001f) || Math.Abs(salt.MoonDeltaDegrees+salt.SunDeltaDegrees)>.000001f ||
            Math.Abs(360-MathF.Round(360/step)*step)>.0001f) return;
        try { new Fitter(request,count,IngredientPathProfile.For(def,count),step,expired,offer).Run(); }
        catch (BudgetEnded) { }
    }

    private sealed class BudgetEnded : Exception { }

    private static float Heat(PhysicsSettings physics) =>
        physics.Vortex.HeatDependence.Evaluate(.45f)>.05f ? .45f : .8f;

    private struct Stroke
    {
        internal int Piece, Spin;
        internal float Start, End;
        internal VortexDefinition? Jump;
        internal float Arc, Pull;
        internal Point2 Stop;
        internal Stroke(int piece,int spin,float start,float end)
        { Piece=piece; Spin=spin; Start=start; End=end; Jump=null; }
    }

    private sealed class Throw
    {
        internal readonly int At, Heading, Cost;
        internal readonly Throw? Prior;
        internal Throw(int at,int heading,int cost,Throw? prior)
        { At=at; Heading=heading; Cost=cost; Prior=prior; }
    }

    private sealed class Line
    {
        internal readonly float Grind;
        internal readonly Polyline First;
        internal readonly List<Stroke> Strokes=new();
        internal int Cost;
        internal Throw? Schedule;
        internal bool QueueAll;
        internal float PourRotation;
        internal float Health=1;
        internal Line(float grind,Polyline first) { Grind=grind; First=first; }
    }

    private sealed partial class Fitter
    {
        private readonly SearchRequest _request;
        private readonly Func<bool> _expired;
        private readonly Action _checkpoint;
        private readonly Action<IReadOnlyList<RecipeStep>> _offer;
        private readonly IngredientPathProfile _profile;
        private readonly WorldSnapshot _world;
        private readonly PhysicsSettings _physics;
        private readonly BrewingSimulator _sim;
        private readonly Point2 _start,_target;
        private readonly int _count,_circle;
        private readonly float _step,_angle,_length;
        private readonly List<Line> _fits=new();
        private int _best=int.MaxValue;
        private bool _canScreen;
        private Line? _incumbent;

        internal Fitter(SearchRequest request,int count,IngredientPathProfile profile,float step,
            Func<bool> expired,Action<IReadOnlyList<RecipeStep>> offer)
        {
            _request=request; _expired=expired; _offer=offer; _profile=profile;
            _checkpoint=()=>{ if (expired()) throw new BudgetEnded(); };
            _world=request.World; _physics=_world.Physics;
            _sim=new BrewingSimulator(_world.Map,_physics,allowVortex:request.AllowVortex,useAtlas:false);
            _start=request.Snapshot.Brew!.Position; _angle=request.Snapshot.Brew.Angle; _target=request.Target.Position;
            _count=count; _step=step; _circle=(int)Math.Round(360/step);
            _length=_profile.AtGrind(1).Length;
        }

        private int Turn(int delta)
        {
            delta%=_circle;
            if (delta>_circle/2) delta-=_circle;
            if (delta<-_circle/2) delta+=_circle;
            return delta;
        }

        internal void Run()
        {
            if (_length<.01f || _expired()) return;
            var guide=new Guide(_request,_length*_count,_expired,_sim);
            // On a single contour with slow regeneration, a shortcut
            // can lose the only healthy chord. Retain the physical sweep.
            _canScreen=!guide.Mud && (_count>1 || _physics.InstantRegeneration) &&
                _count<=4 && _profile.Full.Points.Count<1000 && _physics.Offset.Length<.001f;
            if (_target.DistanceTo(_start)<=_length*_count+.05f)
                Follow(new List<Mark>{new Mark(_target)});
            if (_best==0) return;
            bool jumps=_request.AllowVortex && _world.Map.Vortexes.Count!=0;
            void Try(List<Mark>? path,bool draw=false)
            {
                if (path==null || _expired()) return;
                Follow(path,draw);
                if (_best==int.MaxValue && path.Count>1 && !_expired())
                {
                    var next=guide.Tighten(path);
                    Follow(next,draw);
                    if (_best==int.MaxValue && !draw && HasPull(next)) Follow(next,true);
                }
            }
            Try(guide.Find(.25f,.038f,1.09f,jumps));
            if (jumps && !guide.Mud && _physics.InstantRegeneration && _count<=3 &&
                (_best==int.MaxValue || _target.DistanceTo(_start)>.8f*_length))
            {
                Try(guide.Recovery(.135f,.025f,1.14f,true),true);
                if (_best==int.MaxValue || _count>=2)
                    Try(guide.Recovery(.11f,.012f,.95f,false));
            }
            // When distance buys recovery or mud removes paid arc, also
            // keep a wider corridor but relax the guide's health reserve.
            if (!_expired() && _best==int.MaxValue && (guide.Mud || !_physics.InstantRegeneration))
                Try(guide.Find(.32f,guide.Mud ? .034f : .072f,1.12f,jumps,jumps,
                    !_physics.InstantRegeneration,true),!_physics.InstantRegeneration);
            if (!_expired() && (_best==int.MaxValue || jumps))
                Try(guide.Find(.23f,.008f,1.045f,jumps,jumps));
            if (!_expired() && (_best==int.MaxValue || jumps && _count>=2))
                Try(guide.Find(.245f,.013f,1.13f,jumps,jumps,true),true);
            if (!_expired() && _best==int.MaxValue)
                Try(guide.Find(.18f,.04f,1.08f,jumps,jumps,true),true);
            if (_incumbent!=null && !_expired()) Shape(_incumbent);
            if (_incumbent!=null && !_expired()) Polish(_incumbent);
        }

        private bool HasPull(List<Mark> marks)
        {
            for (int i=1;i<marks.Count;i++)
                if (Pull(marks[i-1].After,marks[i].At)>0) return true;
            return false;
        }

        private float Pull(Point2 from,Point2 to)
        {
            var radial=from-_world.BasePosition;
            if (radial.Length<.75f || !_request.RotatePathOnPour || !(_world.PourDegreesPerUnit>0)) return 0;
            var amount=Point2.Dot(from-to,radial)/radial.Length;
            if (amount<.4f || amount<.38f*from.DistanceTo(to)) return 0;
            amount=Math.Min(amount,radial.Length-.12f);
            var at=from-radial*(amount/radial.Length);
            if (!_sim.Move(from,at,0,1).Success || !_sim.Move(at,to,0,1).Success) return 0;
            return amount;
        }

        private void Follow(List<Mark> marks,bool draw=false)
        {
            if (_expired() || marks.Count==0) return;
            float amount=0;
            var from=_start;
            foreach (var m in marks)
            {
                if (draw && Pull(from,m.At) is var pull && pull>0)
                    from-= (from-_world.BasePosition)*(pull/from.DistanceTo(_world.BasePosition));
                amount+=from.DistanceTo(m.At);
                from=m.After;
            }
            if (amount>_length*_count+.07f) return;
            float minimum=_profile.AtGrind(0).Length;
            var grinds=new List<float>{1};
            if (_count>1)
            {
                // A later throw can begin on a fresh part of the curve.
                // Its timing also changes how much of the earlier rotation
                // is inherited. Do not force the first throw to be full.
                float lo=Math.Max(minimum,amount/(_count-1)-_length/(_count-1));
                float hi=Math.Min(_length,amount/(_count-1));
                for (int i=0;i<=6 && lo<hi-.01f;i++)
                {
                    var g=_profile.GrindAtArc(lo+(hi-lo)*i/6);
                    if (g<.9999f) grinds.Add(g);
                }
            }
            if (_canScreen && amount>=.54f*_length && marks.Count<=40)
            {
                Budgeted(marks,draw,amount,grinds);
                if (_best<int.MaxValue || _expired()) return;
            }
            _fits.Clear();
            foreach (var tolerance in new[]{.09f,.35f,1.2f,.024f,2.8f,.007f,.002f,.0004f,0f})
            {
                if (_expired()) break;
                if (tolerance<.007f && _fits.Count>0) break;
                foreach (var grind in grinds)
                {
                    if (_expired()) break;
                    var line=Fit(marks,grind,tolerance,draw);
                    if (line!=null) _fits.Add(line);
                }
            }
            _fits.Sort((a,b)=>a.Cost!=b.Cost ? a.Cost.CompareTo(b.Cost) : b.Health.CompareTo(a.Health));
            foreach (var line in _fits)
                if (_expired() || line.Cost>=_best || Send(line)) break;
        }

        // Extend a chord over straight portions and split at high
        // curvature. Bound both lost radial length and lateral bow. A
        // zero allowance follows every original vertex of the paid path.
        private static float Cut(Polyline path,float cursor,float distance,float tolerance)
        {
            var start=path.AtDistance(cursor);
            int i=path.FirstAfter(cursor+.00005f,true);
            float prev=cursor;
            int middle=path.FirstAfter(cursor,true);
            for (;i<path.Points.Count;i++)
            {
                var point=path.Points[i];
                var delta=point-start;
                var arc=path.ArcAt(i);
                var chord=delta.Length;
                if (prev>cursor && (tolerance==0 || arc-cursor-chord>tolerance*.72f ||
                    Math.Abs(Point2.Cross(delta,path.Advance((cursor+arc)*.5f,ref middle)-start))>tolerance*chord))
                    return prev;
                if (chord>=distance)
                {
                    // Intersect the actual sampled segment with the circle
                    // of remaining displacement, before grain rounding.
                    var a=path.AtDistance(prev)-start;
                    var d=delta-a;
                    float dd=Point2.Dot(d,d), dot=Point2.Dot(a,d);
                    if (dd<=1e-12f) return arc;
                    var t=(MathF.Sqrt(Math.Max(0,dot*dot+dd*(distance*distance-Point2.Dot(a,a))))-dot)/dd;
                    return prev+(arc-prev)*Math.Clamp(t,0,1);
                }
                prev=arc;
            }
            return path.Length;
        }

        private Polyline Source(Line line,int piece) => piece+1<_count ? line.First : _profile.AtGrind(1);

        private Line? Fit(List<Mark> marks,float grind,float tolerance,bool draw,
            float[]? reserved=null,float width=0,bool sketch=false)
        {
            var line=new Line(grind,_profile.AtGrind(grind));
            var pos=_start;
            float cursor=0, health=_request.Snapshot.Brew!.Health;
            int piece=0, spent=0;
            int terminal=(int)Math.Round(TierRules.DeltaAngle(_angle,_request.Target.Rotation)/_step);
            for(int mi=0;mi<marks.Count;mi++)
            {
                var m=marks[mi];
                if (draw && line.Strokes.Count!=0 && Pull(pos,m.At) is var pull && pull>0)
                {
                    var radial=pos-_world.BasePosition;
                    var at=pos-radial*(pull/radial.Length);
                    var moved=_sim.Move(pos,at,0,health);
                    if (!moved.Success) return null;
                    var last=line.Strokes[^1];
                    last.Pull=pull;
                    last.Stop=at;
                    line.Strokes[^1]=last;
                    line.QueueAll=true;
                    line.PourRotation+=BrewingSimulator.PourRotation(pos,at,_world.BasePosition,
                        _angle+line.PourRotation+last.Spin*_step,_world.BaseAngle,_world.PourDegreesPerUnit);
                    line.Health=Math.Min(line.Health,moved.Minimum);
                    pos=at;
                    health=moved.Health;
                }
                float allowed=tolerance<.007f ? .0003f : .018f;
                while (pos.DistanceTo(m.At)>allowed)
                {
                    if (_expired()) return null;
                    var path=Source(line,piece);
                    if (cursor>=path.Length-.0005f)
                    {
                        if (++piece>=_count)
                        {
                            if (pos.DistanceTo(m.At)<.048f && m.Jump==null) break;
                            return null;
                        }
                        cursor=0;
                        path=Source(line,piece);
                    }
                    var aim=m.At-pos;
                    float end=Cut(path,cursor,aim.Length,tolerance);
                    var chord=path.AtDistance(end)-path.AtDistance(cursor);
                    if (chord.Length<.0001f || end<=cursor) return null;
                    var degrees=MathF.Atan2(Point2.Cross(chord,aim),Point2.Dot(chord,aim))*180/MathF.PI;
                    var spin=Turn((int)Math.Round((degrees-line.PourRotation)/_step));
                    if (reserved!=null)
                    {
                        float left=_length+(_count-piece-1)*line.First.Length-end-reserved[mi];
                        if(left+.08f<aim.Length-chord.Length) return null;
                        bool seam=line.Strokes.Count!=0 && line.Strokes[^1].Piece!=piece && !line.QueueAll;
                        int previous=line.Strokes.Count==0 ? 0 : line.Strokes[^1].Spin;
                        if(width>0 && !seam && end<path.Length-.01f && aim.Length>chord.Length+.08f)
                            spin=Steer(path,end,chord,aim,left,width,previous,spin);
                        if(!seam) spent+=Math.Abs(Turn(spin-previous));
                        if(spent>=_best)return null;
                        // Before the first new throw, all headings still
                        // refer to the original bottle. Even a later queue
                        // cannot eliminate the final angular displacement.
                        if(piece==0 && !draw && spent+Math.Abs(Turn(terminal-spin))>=_best)return null;
                    }
                    // Sketches only order the search. Keep deleted swamp
                    // arc and health across strokes in every real fit.
                    var moved=sketch ? new StirResult(true,pos+chord.Rotate(spin*_step+line.PourRotation),health,1) :
                        RecipeReplay.Stir(_physics,_sim,pos,path.Stroke(cursor,end-cursor,spin*_step+line.PourRotation),0,health,_checkpoint);
                    if (!moved.Success || moved.Minimum<=(_request.SafeOnly?.009f:0)) return null;
                    health=moved.Health;
                    pos=moved.EndPosition;
                    line.Health=Math.Min(line.Health,moved.Minimum);
                    if (line.Strokes.Count!=0 && line.Strokes[^1] is var last &&
                        last.Piece==piece && last.Jump==null && last.Pull==0 && last.Spin==spin)
                    {
                        last.End=end;
                        line.Strokes[^1]=last;
                    }
                    else line.Strokes.Add(new Stroke(piece,spin,cursor,end));
                    cursor=end;
                }
                if (m.Jump is {} jump)
                {
                    if (line.Strokes.Count==0 || line.Strokes[^1].Jump!=null) return null;
                    var last=line.Strokes[^1];
                    if (m.Radians>0)
                    {
                        if (!ReachabilitySearch.PredictArc(_physics.Vortex,pos,jump,m.Radians,out var landing,out var distance)) return null;
                        var arc=sketch ? new StirResult(true,landing,health,1) : FollowArc(jump,pos,health,distance);
                        if (!arc.Success) return null;
                        line.Health=Math.Min(line.Health,arc.Minimum);
                        health=arc.Health;
                        pos=arc.EndPosition;
                        last.Arc=distance;
                    }
                    else
                    {
                        var move=sketch ? new TravelResult(true,health,1) : Jump(jump,pos,health);
                        if (!move.Success) return null;
                        line.Health=Math.Min(line.Health,move.Minimum);
                        health=move.Health;
                        pos=jump.ExitCenter;
                    }
                    last.Jump=jump;
                    line.Strokes[^1]=last;
                }
            }
            if (line.Strokes.Count==0 || line.Strokes[^1].Piece!=_count-1) return null;
            Price(line);
            return line;
        }

        // Pending curves rotate together. A new throw can be inserted
        // during an earlier dose, inheriting only its unspent part. Carry
        // the cheapest purchase schedule for each possible bottle heading
        // at the next seam; the terminal correction is part of that price.
        private void Price(Line line)
        {
            var strokes=line.Strokes;
            int total=0;
            var choices=new Dictionary<int,Throw> { [0]=new Throw(0,0,0,null) };
            int start=0;
            while (start<strokes.Count)
            {
                _checkpoint();
                int stop=start;
                int spin=start==0 ? 0 : strokes[start].Spin;
                int lo=spin, hi=spin, atLo=start, atHi=start;
                while (stop<strokes.Count && (line.QueueAll || strokes[stop].Piece==strokes[start].Piece))
                {
                    if ((stop&255)==255) _checkpoint();
                    var turn=Turn(strokes[stop].Spin-spin);
                    total+=Math.Abs(turn);
                    spin+=turn;
                    if (spin<lo) { lo=spin; atLo=stop; }
                    if (spin>hi) { hi=spin; atHi=stop; }
                    stop++;
                }
                if (stop==strokes.Count) break;
                var next=new Dictionary<int,Throw>();
                int ideal=spin-strokes[stop].Spin;
                int aligned=lo+((ideal-lo)%_circle+_circle)%_circle;
                void Insert(int at,int z)
                {
                    foreach (var old in choices.Values)
                    {
                        int angle=Turn(old.Heading+z);
                        int cost=old.Cost+Math.Abs(Turn(ideal-z));
                        if (!next.TryGetValue(angle,out var prior) || prior.Cost>cost)
                            next[angle]=new Throw(at<0 ? old.At : at,angle,cost,old);
                    }
                }
                // The reachable offsets form one unwrapped interval. A
                // grain spent moving away from alignment can save at most
                // one on the final correction, so an optimum is attained
                // at alignment or at one of the two endpoints. Two throws
                // may also share the same instant before either is used.
                if (aligned<=hi)
                {
                    int at=start, last=start==0 ? 0 : strokes[start].Spin;
                    while (at+1<stop)
                    {
                        int end=last+Turn(strokes[at].Spin-last);
                        if (aligned>=Math.Min(last,end) && aligned<=Math.Max(last,end)) break;
                        last=end;
                        at++;
                    }
                    Insert(at,aligned);
                }
                else
                {
                    Insert(atLo,lo);
                    Insert(atHi,hi);
                    if (start!=0) Insert(-1,0);
                }
                choices=next;
                start=stop;
            }
            int terminal=(int)Math.Round(TierRules.DeltaAngle(_angle+line.PourRotation,_request.Target.Rotation)/_step);
            line.Cost=int.MaxValue;
            foreach (var option in choices.Values)
            {
                int cost=total+option.Cost+Math.Abs(Turn(terminal-option.Heading-strokes[^1].Spin));
                if (cost>=line.Cost) continue;
                line.Cost=cost;
                line.Schedule=option;
            }
        }

        private List<RecipeStep> Actions(Line line)
        {
            var def=_profile.Definition;
            var steps=new List<RecipeStep>();
            int paid=0, heading=0;
            void Buy()
            {
                var grind=++paid==_count ? 1 : line.Grind;
                steps.Add(new RecipeStep(def.Id,def.Name,grind,"投料后暂不搅拌",null,queueOnly:true));
            }
            void Spin(int target)
            {
                int delta=Turn(target-heading);
                if (delta==0) return;
                heading+=delta;
                var salts=_world.Salts;
                bool sun=delta*salts.SunDeltaDegrees>0;
                steps.Add(new RecipeStep(sun ? salts.SunId : salts.MoonId,sun ? salts.SunName : salts.MoonName,
                    0,"转动剩余路径",null,RecipeAction.Salt,amount:Math.Abs(delta)));
            }
            var schedule=new Throw[_count];
            var slot=line.Schedule!;
            for (int i=_count-1;i>=0;i--)
            {
                schedule[i]=slot;
                if (!line.QueueAll) slot=slot.Prior!;
            }
            for (int i=0;i<line.Strokes.Count;i++)
            {
                if ((i&255)==255) _checkpoint();
                var s=line.Strokes[i];
                while (paid<_count && schedule[paid].At==i)
                {
                    Spin(schedule[paid].Heading);
                    Buy();
                }
                Spin(schedule[s.Piece].Heading+s.Spin);
                bool all=paid==s.Piece+1 && s.End>=Source(line,s.Piece).Length-.00005f;
                steps.Add(new RecipeStep(def.Id,def.Name,0,"搅至转向点",null,RecipeAction.Stir,
                    travelDistance:s.End-s.Start,stirToEnd:all));
                if (s.Jump is {} g)
                    steps.Add(s.Arc>0 ? new RecipeStep("vortex:"+g.Id,"漩涡转向",0,"沿漩涡转至标记处",null,
                        RecipeAction.VortexArc,travelDistance:s.Arc) :
                        new RecipeStep("vortex:"+g.Id,"漩涡传送",0,"加热传送后等待冷却",g.ExitCenter,
                        RecipeAction.Vortex,isTeleportation:true,targetHeat:Heat(_physics)));
                if (s.Pull>0)
                {
                    steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒至标记处",s.Stop,
                        RecipeAction.Pour,_angle+heading*_step,s.Pull));
                }
            }
            return steps;
        }

        private List<RecipeStep>? Replay(Line line)
        {
            var steps=Actions(line);
            var plan=new RecipePlan(_request.Snapshot.Sequence,_request.Target.Id,steps,"");
            var trace=new List<RecipeStep>(steps.Count);
            var result=RecipeReplay.Run(_request,plan,simulator:_sim,trace:trace,checkpoint:_checkpoint);
            // A prefix intentionally has no collect. Demand that every
            // action actually executed before handing it to the finisher.
            if (trace.Count!=steps.Count || result.Position.DistanceTo(_target)>.055f) return null;
            ReachabilitySearch.KeepSkirtCommands(steps,trace);
            return trace;
        }

        private bool Send(Line line)
        {
            if (line.Cost>=_best || _expired() || Replay(line) is not {} trace) return false;
            _best=line.Cost;
            _incumbent=line;
            _offer(trace);
            // Centering can reduce the final correction or admit a safer
            // dose. Preserve the unmodified proposal until this one replays.
            if (!_expired() && line.Strokes.Count<=75 && _count<=3 && line.Strokes[^1].Jump==null)
            {
                int last=line.Strokes.Count-1;
                int first=last;
                while (first>0 && line.Strokes[first-1].Jump==null && line.Strokes[first-1].Pull==0) first--;
                var error=_target-trace[^1].ExpectedPosition!.Value;
                if(error.Length>=.003f)
                {
                    var trial=new Line(line.Grind,line.First){QueueAll=line.QueueAll,PourRotation=line.PourRotation};
                    trial.Strokes.AddRange(line.Strokes);
                    if(Refit(line,trial,first,last,error.Rotate(-line.PourRotation)))
                    {
                        Price(trial);
                        if (Replay(trial) is {} refined && refined[^1].ExpectedPosition!.Value.DistanceTo(_target)<error.Length-.001f)
                            _offer(refined);
                    }
                }
            }
            return true;
        }
    }
}
