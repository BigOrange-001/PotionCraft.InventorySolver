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
    // A portal fixes the bottle but not the path cursor. Work back from the
    // pour ray: for each affordable turn, find cuts of the last paid contour
    // that leave the right chord on the far side. Intersect the near side
    // with the outgoing spiral of the preceding vortex.
    private void InvertQueue()
    {
        if (_request.PendingSegments.Count>0 || _hasSwamp || !_world.Physics.InstantRegeneration || _order.PrefersCount ||
            _request.Optimization!=OptimizationMode.CostFirst || _materials.Length==0 ||
            _world.Physics.Vortex.SpiralThetaPower!=1) return;
        var pool=_lane.Shared.Pool!;
        int cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        var plans=Enumerable.Range(1,cap).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==_goal && p.MaterialCost?.Complete==true && p.UsesVortex)
            .OrderBy(p=>p.MaterialCost!.Added).ToArray();
        if (plans.Length==0) return;
        var clock=Stopwatch.StartNew();
        var budget=Math.Min(.7,_options.BudgetSeconds*.16);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=budget; }
        var phase=_lane.Round+_lane.Index/4;
        var plan=plans[phase%3==0 ? (phase/3)%plans.Length : 0];
        var a=plan.Steps.ToArray();
        var brew=_request.Snapshot.Brew!;
        int n=0;
        while (n<a.Length && a[n].QueueOnly && !a[n].IsTeleportation &&
            a[n].Action==RecipeAction.Ingredient) n++;
        if (n<2 || n>=a.Length || a[n].Action!=RecipeAction.Salt) return;
        var items=new Material[n];
        for (int i=0;i<n;i++)
        {
            var m=Array.Find(_materials,v=>v.Id==a[i].IngredientId);
            if (m==null || m.Path.HasCacheDifference) return;
            items[i]=m;
        }
        if (phase%3==0) RenewBridge(a,items,phase,Stop);
        else if (phase%3==1 && _lane.Round>=12) RetargetTail(a,items,phase,Stop);
        if (Stop()) return;
        var last=items[n-1];
        var end=Array.FindLastIndex(a,x=>x.Action==RecipeAction.Vortex);
        if (end<=n+2 || a[end-1].Action!=RecipeAction.Stir ||
            a[end-2].Action!=RecipeAction.VortexArc) return;
        var gate=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==a[end].IngredientId);
        var pivot=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==a[end-2].IngredientId);
        if (gate==null || pivot==null || gate==pivot) return;
        for (int i=n;i<end;i++)
            if (a[i].Action is RecipeAction.Ingredient or RecipeAction.Teleport or RecipeAction.VortexPulse ||
                a[i].Action==RecipeAction.Pour && !_request.RotatePathOnPour) return;
        int cut=end-2;
        if (phase%4!=0 && cut>n+2 && a[cut-1].Action==RecipeAction.Stir &&
            a[cut-2].Action==RecipeAction.VortexArc && a[cut-2].IngredientId==a[cut].IngredientId) cut-=2;
        var angle=a[cut].ExpectedAngle;
        var spin=angle-brew.Angle;
        if (a[cut-1].ExpectedPosition is not {} start ||
            a[cut-1].ExpectedRemainingPathLength is not {} rest) return;
        float at=last.Path.PrefixAt(a[n-1].GrindFraction).Length-rest;
        if (at<.002f || at>=last.Path.Full.Length-.01f) return;
        var pay=a.Take(n).Sum(x=>_prices.Price(x.IngredientId))+
            a.Take(cut).Where(x=>x.Action==RecipeAction.Salt).Sum(x=>_prices.Price(x.IngredientId)*x.Amount);
        var rotate=_world.Salts;
        float radius=gate.ColliderRadius+_world.Physics.Radius;
        var head=a.Take(cut).ToArray();
        head[n-1]=new RecipeStep(last.Id,last.Path.Definition.Name,1,"先投料",a[n-1].ExpectedPosition,
            expectedAngle:a[n-1].ExpectedAngle,queueOnly:true);
        var path=last.Path.Full;
        var shifted=path.AtDistance(at);
        var origin=_world.BasePosition;
        var offset=_world.Physics.Offset.Rotate(angle);
        var residual=gate.ColliderCenter-offset-pivot.EntryCenter;
        // A long turn spends radius. When the paid track points outward,
        // alternately take a shorter turn and stir up to the contact rim.
        // Keep the best release for every future cut, with its own controls.
        var controls=new List<RecipeStep>(head);
        var samples=new List<(float cursor,int prefix,float start,float slack)>();
        // Vary both independently across workers, including on later
        // rounds that revisit the same material count.
        int variant=phase*7+_lane.Index/6*5+phase/4;
        float step=.038f+.013f*(variant%12);
        float margin=.016f+.004f*((variant/3)%6);
        float rim=pivot.ColliderRadius+_world.Physics.Radius-margin;
        int bins=(int)Math.Ceiling((path.Length-at-.03f)/.005f);
        if (bins<=0 || bins>50000) return;
        var byCut=new int[bins];
        for (int j=0;j<=16 && at+step<path.Length;j++)
        {
            if (Stop()) return;
            var v=start-pivot.EntryCenter;
            float maxRadius=v.Length;
            for (int i=0;i<bins;i++)
            {
                float s=path.Length-.015f-i*.005f;
                if (s<=at+.01f) break;
                var chord=(path.AtDistance(s)-shifted).Rotate(spin);
                var d=residual-chord;
                if (d.Length>maxRadius+radius || d.Length<.001f) continue;
                float theta=MathF.Atan2(Point2.Cross(d,v),Point2.Dot(v,d));
                if (theta<0) theta+=2*MathF.PI;
                // Closest point of a shrinking spiral is slightly before radial alignment.
                float pitch=_world.Physics.Vortex.SpiralStep/(2*MathF.PI);
                float projected=maxRadius-pitch*theta;
                float lead=pitch*(d.Length-projected)/Math.Max(.01f,projected*d.Length+pitch*pitch);
                float turn=Math.Max(.03f,theta-Math.Clamp(lead,0,.25f));
                if (!PredictArc(start,pivot,turn,out var point,out var heat)) continue;
                var enter=point+chord;
                var slack=radius-(enter+offset).DistanceTo(gate.ColliderCenter);
                if (slack<.009f) continue;
                var sample=(s,controls.Count,at,slack);
                var existing=byCut[i]-1;
                if (existing<0)
                {
                    samples.Add(sample);
                    byCut[i]=samples.Count;
                }
                else if (slack>samples[existing].slack+.002f && samples[existing].slack<.055f)
                    samples[existing]=sample;
            }
            var next=path.AtDistance(at+step);
            var forward=(next-shifted).Rotate(spin);
            if ((start+offset+forward).DistanceTo(pivot.ColliderCenter)<rim-.09f) break;
            float lo=0,hi=1.65f;
            for (int k=0;k<14;k++)
            {
                var t=(lo+hi)*.5f;
                if (!PredictArc(start,pivot,t,out var estimate,out _) ||
                    (estimate+offset+forward).DistanceTo(pivot.ColliderCenter)>rim) lo=t;
                else hi=t;
            }
            if (hi>1.64f || !PredictArc(start,pivot,hi,out _,out var drive)) break;
            var turnResult=_sim.FollowArc(pivot,start,angle,1,drive,check:Check,coolBeforeMotion:true);
            if (!turnResult.Success) break;
            start=turnResult.EndPosition+forward;
            if ((start+offset).DistanceTo(pivot.ColliderCenter)>rim+.004f) break;
            controls.Add(new RecipeStep(a[cut].IngredientId,a[cut].Name,0,a[cut].Instruction,
                turnResult.EndPosition,RecipeAction.VortexArc,angle,drive));
            controls.Add(new RecipeStep(last.Id,last.Path.Definition.Name,0,"沿漩涡边缘搅拌",
                start,RecipeAction.Stir,angle,step,false));
            at+=step;
            shifted=next;
        }
        if (samples.Count==0) return;
        foreach (var salt in _request.Snapshot.Inventory.OrderByDescending(i=>a.Skip(end).Any(x=>x.Action==RecipeAction.Salt && x.IngredientId==i.Id)))
        {
            var unit=salt.Id==rotate.SunId ? rotate.SunDeltaDegrees :
                salt.Id==rotate.MoonId ? rotate.MoonDeltaDegrees : 0;
            if (Math.Abs(unit)<1e-6f || salt.Count<1 || salt.BasePrice<=0) continue;
            var room=(int)Math.Min(AvailableDose(salt,head),Math.Min(1000,Math.Floor(
                (pool.GoalGold(_goal)-pay+.00001)/salt.BasePrice)));
            if (room<0) continue;
            // Sort by price, not absolute angular error. A later correction
            // is still allowed by Finish if the cheapest chord needs one.
            int every=1+room/140;
            for (int grains=0;grains<=room;grains+=every)
            {
                if (Stop() || pay+grains*salt.BasePrice>pool.GoalGold(_goal)-.00001) break;
                var delta=unit*grains;
                var finishAngle=angle+delta;
                var axis=_axis.Rotate(-spin-delta);
                var line=Point2.Cross(_axis,gate.ExitCenter-origin);
                var sorted=new List<(float error,int index,float stop)>();
                for (int j=0;j<samples.Count;j++)
                {
                    if ((j&31)==0 && Stop()) return;
                    var cursor=samples[j].cursor;
                    var p=path.AtDistance(cursor);
                    var baseLine=Point2.Cross(axis,p)-line;
                    var best=1f;
                    var exit=path.Length;
                    float distance=path.Length;
                    float prev=Point2.Cross(axis,path.End)-baseLine;
                    for (int k=path.Points.Count-1;k>=0;k--)
                    {
                        float length=Math.Max(path.ArcAt(k),cursor);
                        float error=Point2.Cross(axis,length==cursor ? p : path.Points[k])-baseLine;
                        if (prev*error<=0 && Math.Abs(prev-error)>.000001f)
                        {
                            exit=distance+(length-distance)*(prev/(prev-error));
                            best=0;
                            break;
                        }
                        if (Math.Abs(prev)<best) { best=Math.Abs(prev); exit=distance; }
                        if (length<=cursor) break;
                        prev=error;
                        distance=length;
                    }
                    if (best>.036f || exit-cursor<.012f) continue;
                    var point=gate.ExitCenter+(path.AtDistance(exit)-p).Rotate(spin+delta);
                    var to=origin-point;
                    var len=to.Length;
                    if (len<.001f) continue;
                    var stop=point+to*Math.Clamp(Point2.Dot(to,_target-point)/(len*len),0,1);
                    var final=finishAngle+BrewingSimulator.PourRotation(point,stop,origin,
                        finishAngle,_world.BaseAngle,_world.PourDegreesPerUnit);
                    var power=_world.Tiers.RawPower(stop.DistanceTo(_target)+(_request.SafeOnly ? .0043f : 0),TierRules.DeltaAngle(final,_request.Target.Rotation));
                    if (power<1) continue;
                    // Prefer margin at both ends of the jump. A tiny gain on the
                    // final ray is useless when it costs all portal clearance.
                    float roomWeight=phase%3==0 ? .15f : .04f;
                    sorted.Add((best-roomWeight*Math.Min(.045f,samples[j].slack),j,exit));
                }
                foreach (var hit in sorted.OrderBy(x=>x.error).Take(12))
                {
                    if (Stop()) return;
                    var (cursor,prefix,used,_)=samples[hit.index];
                    if (controls[prefix-1].ExpectedPosition is not {} release) continue;
                    var track=path.Stroke(used,cursor-used,spin);
                    var d=residual-track.End;
                    var v=release-pivot.EntryCenter;
                    float theta=MathF.Atan2(Point2.Cross(d,v),Point2.Dot(v,d));
                    if (theta<0) theta+=2*MathF.PI;
                    float reach=v.Length-theta*_world.Physics.Vortex.SpiralStep/(2*MathF.PI);
                    float span=GateSpan(reach,d.Length,radius);
                    if (!ReleaseThroughGap(pivot,release,angle,track,gate,theta-(phase%2==0 ? .8f : .35f)*span,
                        theta-span-.14f,theta+span+.04f,out var actual,out var heat)) continue;
                    var enter=actual+track.End;
                    var trial=new List<RecipeStep>(controls.Take(prefix)) {
                        new RecipeStep(a[cut].IngredientId,a[cut].Name,0,a[cut].Instruction,actual,
                            RecipeAction.VortexArc,angle,heat),
                        new RecipeStep(last.Id,last.Path.Definition.Name,0,"搅至漩涡入口",enter,
                            RecipeAction.Stir,angle,cursor-used,false), a[end]
                    };
                    if (grains>0)
                        trial.Add(new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",gate.ExitCenter,
                            RecipeAction.Salt,finishAngle,amount:grains));
                    trial.Add(new RecipeStep(last.Id,last.Path.Definition.Name,0,"继续搅拌剩余路径",null,
                        RecipeAction.Stir,finishAngle,hit.stop-cursor,path.Length-hit.stop<.001f));
                    if (CheckChain(trial,balancePour:true)) return;
                }
            }
        }
    }

    // Replace the last ingredient while it is still part of a rotated
    // queue. Reconstruct the start of that contour, not the old portal
    // entry, then solve two contacts and a final pour on the same path.
    private void RetargetTail(RecipeStep[] steps,Material[] queue,int phase,Func<bool> stop)
    {
        int n=queue.Length;
        var end=Array.FindLastIndex(steps,x=>x.Action==RecipeAction.Vortex);
        if (end<=n+3) return;
        var gate=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==steps[end].IngredientId);
        if (gate==null) return;
        var last=queue[^1];
        int a=end-1;
        while (a>n && (steps[a].Action!=RecipeAction.VortexArc ||
            steps[a].IngredientId==steps[end].IngredientId)) --a;
        if (a<=n+1) return;
        var pivot=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==steps[a].IngredientId);
        if (pivot==null) return;
        for (int i=a-1;i>n;i--)
        {
            if (steps[i].Action is RecipeAction.Stir or RecipeAction.Pour) continue;
            if (steps[i].Action!=RecipeAction.VortexArc || steps[i].IngredientId!=steps[a].IngredientId) break;
            a=i;
        }
        var stir=steps[a-1];
        if (stir.Action!=RecipeAction.Stir || stir.ExpectedPosition is not {} ep ||
            stir.ExpectedRemainingPathLength is not {} rest || !_request.RotatePathOnPour ||
            steps.Skip(n).Take(a-n).Any(x=>x.Action is RecipeAction.Ingredient or RecipeAction.Teleport)) return;
        var before=last.Path.PrefixAt(steps[n-1].GrindFraction).Length-rest;
        var shift=stir.TravelDistance-before;
        if (before<0 || shift<0) return;
        var brew=_request.Snapshot.Brew!;
        var angle=stir.ExpectedAngle;
        var spin=angle-brew.Angle;
        var start=ep-last.Path.Full.AtDistance(before).Rotate(spin);
        var head=steps.Take(a-1).ToArray();
        var baseCost=_prices.Estimate(head).Added-last.Price;
        var pool=_lane.Shared.Pool!;
        var origin=_world.BasePosition;
        var r=pivot.ColliderRadius+_world.Physics.Radius;
        var radius=gate.ColliderRadius+_world.Physics.Radius;
        var offset=_world.Physics.Offset.Rotate(angle);
        var rng=new Random(5323*phase+_lane.Index);
        var choices=_materials.Where(m=>!m.Path.Definition.IsTeleportation && !m.Path.HasCacheDifference &&
            baseCost+m.Price<pool.GoalGold(_goal)-.00001).OrderBy(m=>m.Price).ToArray();
        var limit=r+radius;
        int attempts=0;
        for (int generation=0;generation<48;generation++)
        {
            var at=start;
            float drift=0;
            if (generation>0)
            {
                // A longer or shorter preceding grind translates all later
                // contours. Only edit material that the bottle has not left.
                int j=n-2;
                float available=shift;
                while (j>=0 && queue[j].Path.PrefixAt(steps[j].GrindFraction).Length<available-.01f && rng.Next(2)==0)
                {
                    available-=queue[j].Path.PrefixAt(steps[j].GrindFraction).Length;
                    j--;
                }
                if (j<0 || available<.02f) continue;
                var path=queue[j].Path;
                var old=path.PrefixAt(steps[j].GrindFraction).Length;
                var next=Math.Clamp(old+4*((float)rng.NextDouble()-.5f),Math.Max(0,old-available+.01f),path.Full.Length);
                var g=path.GrindAtArc(next);
                next=path.PrefixAt(g).Length;
                at+=(path.Full.AtDistance(next)-path.Full.AtDistance(old)).Rotate(spin);
                drift=next-old;
                head=steps.Take(a-1).ToArray();
                head[j]=new RecipeStep(queue[j].Id,path.Definition.Name,g,"先投料",brew.Position,
                    expectedAngle:brew.Angle,queueOnly:true);
            }
            foreach (var m in choices)
            {
                if (stop() || attempts>78) return;
                if (baseCost+m.Price>=pool.GoalGold(_goal)-.00001 || m==last) continue;
                var path=m.Path.Full;
                var points=path.Points;
                var name=m.Path.Definition.Name;
                var edge=ReachableCut(m.Oriented(spin),at+offset,0,path.Length,.006f);
                head[n-1]=new RecipeStep(m.Id,name,1,"先投料",brew.Position,expectedAngle:brew.Angle,queueOnly:true);
                for (int k=0;k<points.Count-1;k++)
                {
                    var s=path.ArcAt(k);
                    if (s>edge) break;
                    if ((k&31)==0 && stop()) return;
                    var dest=at+points[k].Rotate(spin);
                    var p=dest;
                    if (shift+drift+s<.01f) continue;
                    float draw=0,initialAngle=angle;
                    if ((p+offset).DistanceTo(pivot.ColliderCenter)>r-.016f)
                    {
                        var inward=(origin-p)/Math.Max(.001f,p.DistanceTo(origin));
                        var radialIn=p+offset-pivot.ColliderCenter;
                        var along=-Point2.Dot(inward,radialIn);
                        var disc=along*along+(r-.042f)*(r-.042f)-Point2.Dot(radialIn,radialIn);
                        if (along<=0 || disc<=0) continue;
                        draw=along-MathF.Sqrt(disc);
                        if (draw<.005f || draw>p.DistanceTo(origin)) continue;
                        p+=inward*draw;
                        initialAngle+=BrewingSimulator.PourRotation(dest,p,origin,angle,_world.BaseAngle,_world.PourDegreesPerUnit);
                    }
                    var radial=p-pivot.EntryCenter;
                    if ((p+offset).DistanceTo(pivot.ColliderCenter)>r-.016f || radial.Length<.15f) continue;
                    var delta=gate.EntryCenter-pivot.EntryCenter;
                    if (path.Length-s<delta.Length-limit) break;
                    bool possible=false;
                    var localDelta=delta.Rotate(-spin);
                    for (int l=k+1;l<points.Count;l+=2)
                        if ((points[l]-points[k]).DistanceTo(localDelta)<limit+.55f)
                        { possible=true; break; }
                    if (!possible) continue;
                    for (int pump=0;pump<=12;pump++)
                    {
                        if (stop() || attempts>78) return;
                        var turn=p;
                        var heading=initialAngle;
                        var pour=0f;
                        var water=p;
                        float heat=0;
                        if (pump>0)
                        {
                            if (!PredictArc(p,pivot,(pump-.5f)*MathF.PI/6,out turn,out heat)) continue;
                            var towards=origin-turn;
                            var u=towards/Math.Max(.0001f,towards.Length);
                            var v=turn+offset-pivot.ColliderCenter;
                            var h=Point2.Dot(v,u);
                            float reach=r-.023f;
                            var disc=h*h+reach*reach-Point2.Dot(v,v);
                            if (disc<=0) continue;
                            pour=MathF.Sqrt(disc)-h;
                            if (pour<.012f || pour>towards.Length) continue;
                            water=turn+u*pour;
                            heading+=BrewingSimulator.PourRotation(turn,water,origin,initialAngle,_world.BaseAngle,_world.PourDegreesPerUnit);
                        }
                        var rotated=heading-brew.Angle;
                        var axis=_axis.Rotate(-rotated);
                        var gap=Point2.Cross(_axis,gate.ExitCenter-origin);
                        var need=(gate.ColliderCenter-pivot.EntryCenter-_world.Physics.Offset.Rotate(heading)).Rotate(-rotated);
                        var bound=(water-pivot.EntryCenter).Length+radius;
                        int step=(generation%2==0 ? -1 : 1);
                        for (int l=step<0 ? points.Count-2 : k+1;l>k && l<points.Count-1;l+=step)
                        {
                            if ((l&15)==0 && stop()) return;
                            var chord=points[l]-points[k];
                            if (chord.DistanceTo(need)>=bound-.012f) continue;
                            float ray=Point2.Cross(axis,points[l])-gap;
                            if (!TailCrossing(path,l,axis,ray,out var finish)) continue;
                            var aim=(need-chord).Rotate(rotated);
                            var w=water-pivot.EntryCenter;
                            float theta=MathF.Atan2(Point2.Cross(aim,w),Point2.Dot(aim,w));
                            if (theta<0) theta+=2*MathF.PI;
                            // Prefer the outside of the receiving disk when the direct approach crosses bones.
                            float reach=w.Length-theta*_world.Physics.Vortex.SpiralStep/(2*MathF.PI);
                            if (reach<.12f || aim.Length>reach+radius+.2f) continue;
                            float span=GateSpan(reach,aim.Length,radius);
                            var ideal=theta;
                            theta+=(((phase+generation)%5) switch { 0=>0, 1=>-.985f, 2=>.93f, 3=>-.8f, _=>-.95f })*span;
                            var stroke=path.Stroke(s,path.ArcAt(l)-s,rotated);
                            if (!ReleaseThroughGap(pivot,water,heading,stroke,gate,theta,
                                ideal-span-.04f,ideal+span+.04f,out var leave,out var sweep)) continue;
                            var entry=leave+chord.Rotate(rotated);
                            if ((entry+_world.Physics.Offset.Rotate(heading)).DistanceTo(gate.ColliderCenter)>radius-.018f) continue;
                            attempts++;
                            var trial=new List<RecipeStep>(head);
                            trial.Add(new RecipeStep(m.Id,name,0,"搅至漩涡入口",dest,RecipeAction.Stir,angle,shift+drift+s,false));
                            if (draw>0) trial.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                                "缓慢倒到标记处停手",p,RecipeAction.Pour,initialAngle,draw));
                            if (pump>0)
                            {
                                trial.Add(new RecipeStep(steps[a].IngredientId,steps[a].Name,0,steps[a].Instruction,turn,
                                    RecipeAction.VortexArc,initialAngle,heat));
                                trial.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"缓慢倒到标记处停手",
                                    water,RecipeAction.Pour,heading,pour));
                            }
                            trial.Add(new RecipeStep(steps[a].IngredientId,steps[a].Name,0,steps[a].Instruction,leave,
                                RecipeAction.VortexArc,heading,sweep));
                            trial.Add(new RecipeStep(m.Id,name,0,"搅至漩涡入口",entry,RecipeAction.Stir,heading,path.ArcAt(l)-s,false));
                            trial.Add(PortalStep(gate,heading));
                            trial.Add(new RecipeStep(m.Id,name,0,"继续搅拌剩余路径",null,
                                RecipeAction.Stir,heading,finish-path.ArcAt(l),path.Length-finish<.001f));
                            if (CheckChain(trial)) return;
                            break;
                        }
                    }
                }
            }
        }
    }

    internal static bool TailCrossing(Polyline path,int after,Point2 axis,float level,out float stop)
    {
        stop=0;
        var v=Point2.Cross(axis,path.Points[after])-level;
        for (int j=after+1;j<path.Points.Count;j++)
        {
            var next=Point2.Cross(axis,path.Points[j])-level;
            if (v*next<=0 && Math.Abs(v-next)>.000001f)
            {
                stop=path.ArcAt(j-1)+(path.ArcAt(j)-path.ArcAt(j-1))*v/(v-next);
                if (stop>path.ArcAt(after)+.01f) return true;
            }
            v=next;
        }
        return false;
    }

    // For a fixed queue the remaining path at a cut is translated without
    // changing its shape. If a spiral is inserted there, both the entry and
    // the required exit move by the same vector as we slide the cut. Only
    // the scalar radial residual remains to be solved.
    internal static bool BridgeResidual(Point2 entry,Point2 exit,float pitch,out float theta,out float residual)
    {
        theta=residual=0;
        if (entry.Length<.12f || exit.Length<.12f || pitch<=0) return false;
        theta=MathF.Atan2(Point2.Cross(exit,entry),Point2.Dot(entry,exit));
        if (theta<0) theta+=2*MathF.PI;
        residual=entry.Length-exit.Length-pitch*theta;
        return true;
    }

    private void RenewBridge(RecipeStep[] a,Material[] items,int phase,Func<bool> stop)
    {
        var marks=new List<(int Step,int Item,float Local,VortexDefinition Gate)>();
        float run=0;
        int n=items.Length;
        var lengths=new float[n];
        for (int i=0;i<n;i++) lengths[i]=items[i].Path.PrefixAt(a[i].GrindFraction).Length;
        for (int i=n+1;i<a.Length;i++)
        {
            var x=a[i];
            if (x.Action==RecipeAction.Stir)
            {
                if (x.StirToEnd || x.AdaptiveStir) break;
                run+=x.TravelDistance;
                continue;
            }
            if (x.Action==RecipeAction.Pour && _request.RotatePathOnPour) continue;
            if (x.Action!=RecipeAction.VortexArc && x.Action!=RecipeAction.Vortex) break;
            var gate=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==x.IngredientId);
            if (gate==null) break;
            float t=run;
            int k=0;
            while (k<n && t>lengths[k]) t-=lengths[k++];
            if (k>=n) break;
            marks.Add((i,k,t,gate));
        }
        if (marks.Count<2) return;
        var windows=new List<(int left,int right,VortexDefinition? bend)>();
        for (int i=0;i<marks.Count-1;i++)
        {
            var src=marks[i];
            VortexDefinition? mid=null;
            for (int j=i+1;j<marks.Count;j++)
            {
                var dst=marks[j];
                if (dst.Gate==src.Gate) continue;
                if (Enumerable.Range(src.Step+1,dst.Step-src.Step-1).Any(k=>a[k].Action==RecipeAction.Pour)) break;
                if (dst.Gate==mid) continue;
                if (dst.Item>src.Item+1 && a[dst.Step-1].Action==RecipeAction.Stir)
                    windows.Add((i,j,mid));
                if (mid!=null || a[dst.Step].Action==RecipeAction.Vortex) break;
                mid=dst.Gate;
            }
        }
        if (windows.Count==0) return;
        var rng=new Random(3041*phase+_lane.Index*23);
        var pool=_lane.Shared.Pool!;
        var pitch=_world.Physics.Vortex.SpiralStep/(2*MathF.PI);
        var ranked=_materials.Where(x=>!x.Path.Definition.IsTeleportation && !x.Path.HasCacheDifference)
            .OrderBy(x=>x.Price).ToArray();
        var brew=_request.Snapshot.Brew!;
        foreach (var window in windows.OrderBy(_=>rng.Next()))
        {
            if (stop()) return;
            var src=marks[window.left];
            var dst=marks[window.right];
            var bend=window.bend;
            var first=items[src.Item];
            var last=items[dst.Item];
            var angle=a[src.Step].ExpectedAngle;
            var heading=angle-brew.Angle;
            if (a[src.Step].ExpectedPosition is not {} home || a[dst.Step-1].ExpectedPosition is not {} target ||
                a[src.Step-1].ExpectedPosition is not {} approach) continue;
            var initial=first.Path.Full.AtDistance(src.Local);
            var end=target-last.Path.Full.AtDistance(dst.Local).Rotate(heading);
            var save=items.Skip(src.Item+1).Take(dst.Item-src.Item-1).Sum(m=>m.Price);
            var oldCost=_prices.Estimate(a).Added;
            var ceiling=save+pool.GoalGold(_goal)-oldCost;
            if (ceiling<=0) continue;
            var pairs=new List<(Material? a,Material? b)>{(null,null)};
            foreach (var x in ranked)
            {
                if (x.Price>=ceiling-.00001) break;
                pairs.Add((x,null));
                foreach (var y in ranked)
                {
                    if (x.Price+y.Price>=ceiling-.00001) break;
                    pairs.Add((x,y));
                }
            }
            var piece=new (Polyline Path,float Length)[4];
            var which=new Material[4];
            var grinds=new float[4];
            int count=0;
            float length=0;
            void Add(Material m,float grind,float len)
            {
                grinds[count]=grind;
                which[count]=m;
                piece[count++]=(m.Path.Full,len);
                length+=len;
            }
            Point2 Delta(float t)=>(QueuePosition(piece,count,src.Local+t)-initial).Rotate(heading);
            int attempts=0;
            for (int generation=0;generation<52;generation++)
            {
                var enter=home;
                var launch=a[src.Step];
                if (generation>1 && launch.Action==RecipeAction.VortexArc)
                {
                    if (!PredictArc(approach,src.Gate,(float)rng.NextDouble()*6.28f,out enter,out var travel)) continue;
                    launch=new RecipeStep(launch.IngredientId,launch.Name,0,launch.Instruction,enter,
                        RecipeAction.VortexArc,angle,travel);
                }
                var grind=generation==0 ? a[src.Item].GrindFraction : generation%3==1 ? 1 :
                    first.Path.GrindAtArc(src.Local+(first.Path.Full.Length-src.Local)*(float)rng.NextDouble());
                var head=first.Path.PrefixAt(grind).Length;
                if (head<src.Local+.005f) continue;
                Point2 shift=default;
                foreach (var (x,y) in pairs)
                {
                    if (stop() || attempts>=18) return;
                    count=0;
                    length=-src.Local;
                    Add(first,grind,head);
                    void AddNew(Material m)
                    {
                        var g=generation<2 || rng.Next(3)!=0 ? 1 : (float)rng.NextDouble();
                        Add(m,g,m.Path.PrefixAt(g).Length);
                    }
                    if (x!=null) AddNew(x);
                    if (y!=null) AddNew(y);
                    if (length+.08f<enter.DistanceTo(end)-(bend==null ? 0 :
                        2*(bend.ColliderRadius+_world.Physics.Radius))) continue;
                    shift=end-enter-Delta(length);
                    Add(last,0,dst.Local);
                    if (bend==null)
                    {
                        if (shift.Length<.034f && Submit(0,0)) return;
                        continue;
                    }
                    var radius=bend.ColliderRadius+_world.Physics.Radius;
                    if (shift.Length>2*radius || shift.Length<.045f) continue;
                    float lo=Math.Max(.01f,enter.DistanceTo(bend.EntryCenter)-radius);
                    float hi=Math.Min(length-.01f,length-target.DistanceTo(bend.EntryCenter)+radius);
                    bool Eval(float arc,out float theta,out float error)
                    {
                        var v=enter+Delta(arc)-bend.EntryCenter;
                        theta=error=0;
                        return v.Length<radius-.008f && (v+shift).Length<radius &&
                            BridgeResidual(v,v+shift,pitch,out theta,out error);
                    }
                    bool valid=false,clipped=false;
                    float prev=0,t0=0,alpha=0;
                    for (float t=lo;t<=hi;t+=.08f)
                    {
                        if (!Eval(t,out var theta,out var err)) { valid=false; continue; }
                        if (!clipped)
                        {
                            // All possible turns split the same paid contour. The outgoing side
                            // is its translation by shift. Clip from both ends before solving.
                            clipped=true;
                            var track=piece[0].Path.Prefix(piece[0].Length).TailRelative(src.Local);
                            for (int h=1;h<count;h++) track=track.Append(piece[h].Path.Prefix(piece[h].Length));
                            track=track.Rotate(heading);
                            var center=enter+_world.Physics.Offset.Rotate(angle);
                            hi=Math.Min(hi,ReachableCut(track,center,0,track.Length,.006f));
                            lo=Math.Max(lo,ReachableCut(track,center+shift,0,track.Length,.006f,true));
                            if (lo>hi || t>hi) break;
                            if (t<lo) { t=lo-.08f; continue; }
                        }
                        if (valid && prev*err<=0 && Math.Abs(theta-alpha)<MathF.PI)
                        {
                            float left=t0,right=t;
                            for (int iter=0;iter<11;iter++)
                            {
                                var m=(left+right)*.5f;
                                if (!Eval(m,out _,out var r)) break;
                                if (r*prev<=0) right=m; else left=m;
                            }
                            float u=(left+right)*.5f;
                            if (Eval(u,out var phi,out var miss) && Math.Abs(miss)<.001f &&
                                PredictArc(enter+Delta(u),bend,phi,out _,out var drive) && Submit(u,drive)) return;
                        }
                        valid=true; t0=t; prev=err; alpha=theta;
                    }
                }

                bool Submit(float cursor,float heat)
                {
                    attempts++;
                    var steps=new List<RecipeStep>(a.Take(src.Item));
                    for (int k=0;k<count-1;k++)
                    {
                        var m=which[k];
                        steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,grinds[k],"先投料",
                            brew.Position,expectedAngle:brew.Angle,queueOnly:true));
                    }
                    steps.AddRange(a.Skip(dst.Item).Take(src.Step-dst.Item));
                    steps.Add(launch);
                    if (bend!=null)
                    {
                        int k=0;
                        float p=src.Local+cursor;
                        while (k<count-1 && p>piece[k].Length) p-=piece[k++].Length;
                        var m=which[k];
                        var pos=enter+Delta(cursor);
                        steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅至漩涡入口",pos,
                            RecipeAction.Stir,angle,cursor,false));
                        steps.Add(new RecipeStep("vortex:"+bend.Id,"漩涡转向",0,"沿漩涡转至标记处",
                            pos+shift,RecipeAction.VortexArc,angle,heat));
                    }
                    steps.Add(new RecipeStep(last.Id,last.Path.Definition.Name,0,"搅至漩涡入口",target,
                        RecipeAction.Stir,angle,length-cursor,false));
                    steps.AddRange(a.Skip(dst.Step).Take(a.Length-dst.Step-1));
                    return CheckChain(steps);
                }
            }
        }
    }

    // Shorter grinds and longer intermediate stirs can all move the final
    // endpoint towards the base. A nominal closest-point pour then overshoots.
    // Measure that corner and balance the two radial errors. Other directions
    // of drift still have to pass the complete screen in TryStop.
    private bool BalancePour(RecipeStep[] steps,Point2 from,float angle)
    {
        if (!_request.SafeOnly || !steps[^1].StirToEnd) return false;
        var inward=_world.BasePosition-from;
        float length=inward.Length;
        if (length<.01f) return false;
        inward/=length;
        float pull=Point2.Dot(_target-from,inward);
        if (pull<=0 || pull>=length) return false;
        var grinds=new float[steps.Length];
        var shifted=steps.ToArray();
        ShortQueueCorner(steps,shifted,grinds);
        var trial=new RecipePlan(_request.Snapshot.Sequence,_request.Target.Id,shifted,"",_goal);
        var trace=new List<RecipeStep>();
        _stats.GeometryReplays++;
        var corner=RecipeReplay.Run(_request,trial,grinds,simulator:_sim,trace:trace,checkpoint:Check,correctFinalPour:false);
        if (trace.Count!=steps.Length) return false;
        float bias=Point2.Dot(corner.Position-from,inward)*.5f;
        if (Math.Abs(bias)<.001f || pull<=bias || pull-bias>=length) return false;
        var stop=from+inward*(pull-bias);
        var a=angle+BrewingSimulator.PourRotation(from,stop,_world.BasePosition,angle,_world.BaseAngle,_world.PourDegreesPerUnit);
        if (_world.Tiers.RawPower(stop.DistanceTo(_target)+.004f,
            TierRules.DeltaAngle(a,_request.Target.Rotation))<1) return false;
        return TryStop(steps,from,angle,stop);
    }

    private bool CheckChain(List<RecipeStep> trial,bool balancePour=false)
    {
        _stats.RefitTrials++;
        _stats.QueueBridgeTrials++;
        var replay=Replay(trial);
        if (_trace.Count!=trial.Count) return false;
        var steps=_trace.ToArray();
        if (!(balancePour && BalancePour(steps,replay.Position,replay.Angle)) &&
            !Finish(steps,replay.Position,replay.Angle)) return false;
        if (_hit==null) return false;
        bool won=_lane.Shared.Pool!.Publish(_request,_hit);
        _hit=null;
        if (won) { _stats.RefitWins++; _stats.QueueBridgeWins++; }
        return won;
    }
}
