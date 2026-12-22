using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Work backwards from the *free* last stop. Subtract the remaining
    // stroke and intersect the pour ray with the vortex disk. Inverting
    // the spiral now gives a point to meet with two exact earlier grinds.
    // The first two ingredients may share a rotation with the third.
    private void ReverseTriples()
    {
        if (_hasSwamp || _options.MaxIngredients<3 || _materials.Length==0 ||
            !_request.AllowVortex || _world.Map.Vortexes.Count==0 ||
            _world.Physics.Vortex.SpiralThetaPower!=1 || _world.Physics.Offset.Length>.00001f) return;
        var brew=_request.Snapshot.Brew!;
        if (Math.Abs(TierRules.DeltaAngle(brew.Angle,_request.Target.Rotation))>.001f ||
            Math.Abs(TierRules.DeltaAngle(brew.Angle,_world.BaseAngle))>.001f) return;
        var pool=_lane.Shared.Pool!;
        var limit=pool.GoalGold(3,Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients));
        limit=Math.Min(limit,_options.GoldLimit+.0001);
        var min=_materials[0].Price;
        if (!double.IsFinite(limit) || limit<=3*min || (_target-brew.Position).Length<10) return;
        var initial=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var choices=_materials.Where(m=>!m.Path.Definition.IsTeleportation &&
            m.Price+2*min<limit && CanAdd(initial,m,0)).ToArray();
        if (choices.Length==0) return;
        float slope=_world.Physics.Vortex.SpiralStep/(2*MathF.PI);
        if (slope<.001f) return;
        var clock=Stopwatch.StartNew();
        double seconds=Math.Min(.43,.086*_options.BudgetSeconds);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>seconds; }
        int lane=_lane.Index/3;
        var rng=new Random(313+lane*7307+_lane.Round*4783);
        var turns=new List<Turn>{default};
        var salts=_world.Salts;
        if (_request.AllowRotationSalts && !_order.ForbidsSalts)
            foreach (var item in _request.Snapshot.Inventory)
            {
                var unit=item.Id==salts.SunId ? salts.SunDeltaDegrees : item.Id==salts.MoonId ? salts.MoonDeltaDegrees : 0;
                if (Math.Abs(unit)<.0001f) continue;
                foreach (int n in new[]{1,2+rng.Next(5),7+rng.Next(10),17+rng.Next(12)})
                    if (n<=item.Count && n*item.BasePrice+3*min<limit) turns.Add(new Turn(item,n,n*unit));
            }
        var spans=choices.ToDictionary(m=>m,m=>m.Path.Full.Points.Max(p=>p.Length));
        // A return to base removes an early, possibly counterproductive
        // part of the first curve. Its grinds are still solved continuously.
        var openings=choices.ToDictionary(m=>m,m=>
        {
            var path=m.Path.Full;
            var reverse=brew.Position-_world.BasePosition;
            var best=path.Points.Max(x=>Point2.Dot(x,_axis));
            var list=new List<(Point2 offset,float cut,float potential)>{(default,0,spans[m])};
            foreach (var q in m.WaterCuts)
            {
                var at=reverse+path.Points[q];
                if (at.Length<.1f || Point2.Dot(at,_axis)>.33f*at.Length) continue;
                var projected=best-Point2.Dot(at,_axis);
                var length=path.Points.Skip(q+1).Max(e=>e.DistanceTo(at));
                if (length>spans[m]+.04f || projected>best+.04f)
                    list.Add((at,path.ArcAt(q),length));
            }
            return list;
        });
        var extension=openings.ToDictionary(k=>k.Key,k=>k.Value.Max(o=>o.potential));
        float Radius(VortexDefinition gate)=>gate.ColliderRadius+_world.Physics.Radius-.013f;
        var portals=_world.Map.Vortexes.Where(v=>RayGap(v.EntryCenter)<Radius(v)+15)
            .OrderBy(v=>RayGap(v.EntryCenter)-Radius(v)).Take(5).ToArray();
        if (portals.Length==0) return;
        int start=rng.Next(choices.Length);
        int turnStart=(_lane.Round+lane)%turns.Count;
        for (int j=0;j<turns.Count;j++)
        {
            var spin=turns[(turnStart+j)%turns.Count];
            for (int i=0;i<choices.Length;i++)
            {
                var c=choices[(i+start)%choices.Length];
                var fee=c.Price+spin.Price;
                if (fee+2*min>=limit) continue;
                var path=c.Path.Full;
                var box=path.Bounds;
                float diameter=new Point2(box.MaxX-box.MinX,box.MaxY-box.MinY).Length;
                foreach (var via in portals)
                {
                    float radius=Radius(via);
                    if (Stop()) return;
                    if (RayGap(via.EntryCenter)>radius+diameter) continue;
                    float approach=via.EntryCenter.DistanceTo(brew.Position)-radius;
                    var pairs=new List<(Material a,Material b,double price,float range)>();
                    foreach (var a in choices)
                    {
                        if (fee+a.Price+min>=limit) break;
                        var stock=initial.Add(a.Id);
                        foreach (var b in choices)
                        {
                            if (fee+a.Price+b.Price>=limit) break;
                            var range=extension[a]+spans[b];
                            if (range+spans[c]<approach || !CanAdd(stock,b,a.Price) ||
                                !CanAdd(stock.Add(b.Id),c,a.Price+b.Price) ||
                                !_order.TerminalMaterialsSatisfied(stock.Add(b.Id).Add(c.Id))) continue;
                            pairs.Add((a,b,fee+a.Price+b.Price,range));
                        }
                    }
                    if (pairs.Count==0) continue;
                    pairs.Sort((a,b)=>a.price.CompareTo(b.price));
                    float reach=pairs.Max(pair=>pair.range);
                    var axis=_axis;
                    var dist=via.EntryCenter-_target;
                    if ((lane+_lane.Round)%2!=0)
                        dist+=axis.Rotate(rng.Next(360))*(_tierInterior*.75f);
                    float stride=Math.Max(.09f,path.Length/(50+rng.Next(45)));
                    int probes=0;
                    float phase=(float)rng.NextDouble();
                    for (float cut=.013f+phase*stride;cut<path.Length-.02f;cut+=stride)
                    {
                        if (Stop()) return;
                        var head=path.AtDistance(cut).Rotate(spin.Degrees);
                        var anchor=via.EntryCenter-head-brew.Position;
                        if (anchor.Length>reach+radius) continue;
                        for (float end=path.Length;end>cut+.015f;end-=stride)
                        {
                            var tail=path.AtDistance(end).Rotate(spin.Degrees)-head;
                            var delta=dist+tail;
                            var side=Point2.Cross(axis,delta);
                            var forward=Point2.Dot(axis,delta);
                            float disc=radius*radius-side*side;
                            if (disc<=0) continue;
                            float half=MathF.Sqrt(disc);
                            if (forward+half<0) continue;
                            float lo=Math.Max(0,forward-half),hi=forward+half;
                            float shift=lo==0 && rng.Next(2)==0 ? 0 :
                                Math.Clamp(forward+half*((float)rng.NextDouble()-.5f),lo,hi);
                            var radial=axis*shift-delta;
                            float r=radial.Length;
                            if (r<.12f || r>=radius-.003f) continue;
                            float angleLimit=Math.Min(6.3f,(radius-r)/slope);
                            float step=Math.Max(.035f,angleLimit/19);
                            for (float angle=angleLimit;angle>.015f;angle-=step)
                            {
                                var entry=InverseSpiral(radial,slope,angle);
                                var need=anchor+entry;
                                var length=need.Length;
                                if (length>reach) continue;
                                _stats.SweepOrigins++;
                                foreach (var (a,b,price,range) in pairs)
                                {
                                    if (length>range || price>=limit) continue;
                                    if ((probes++&63)==0 && Stop()) return;
                                    var options=openings[a];
                                    var pull=options.Count>1 && (length>spans[a]+spans[b] || rng.Next(3)!=0) ?
                                        options[rng.Next(1,options.Count)] : options[0];
                                    if (length>pull.potential+spans[b]) continue;
                                    var ratio=pull.cut>0 && rng.Next(3)==0 ? (float)rng.NextDouble() : 1;
                                    var translate=pull.offset*ratio;
                                    int mode=spin.Salt==null ? 2 : rng.Next(pull.cut>0 ? 1 : 0,3);
                                    var x=mode==0 ? spin.Degrees : 0;
                                    var y=mode<2 ? spin.Degrees : 0;
                                    var local=(need+translate).Rotate(-x);
                                    var aim=new Point2(Point2.Dot(axis,local),Point2.Cross(axis,local));
                                    var orientation=new Point2(1,0).Rotate(y-x);
                                    bool won=false;
                                    a.Track.VisitPoint(b.Track,aim,orientation,(u,v)=>
                                    {
                                        if (Stop()) return true;
                                        var at=via.EntryCenter+entry;
                                        if (!PredictArc(at,via,angle,out var after,out float arc)) return false;
                                        var steps=new List<RecipeStep>(6);
                                        var startA=a.Step(a.Path.GrindAtArc(u));
                                        var startB=b.Step(b.Path.GrindAtArc(v));
                                        if (pull.cut>0)
                                        {
                                            if (u<pull.cut+.02f || translate.Length<.01f) return false;
                                            _stats.SweepHeadDraws++;
                                            var from=_world.BasePosition+pull.offset;
                                            var endpoint=brew.Position+a.Path.Full.AtDistance(u)-translate;
                                            steps.Add(new RecipeStep(a.Id,a.Path.Definition.Name,startA.GrindFraction,
                                                "搅至加水点",from,expectedAngle:brew.Angle,travelDistance:pull.cut,stirToEnd:false));
                                            steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                                                "倒到标记处",from-translate,RecipeAction.Pour,brew.Angle,translate.Length));
                                            steps.Add(new RecipeStep(a.Id,a.Path.Definition.Name,0,"搅完剩余路径",endpoint,
                                                RecipeAction.Stir,brew.Angle,u-pull.cut));
                                        }
                                        else if (mode!=0) steps.Add(startA);
                                        if (mode==2) steps.Add(startB);
                                        float turn=brew.Angle+spin.Degrees;
                                        if (spin.Salt is {} salt)
                                        {
                                            float travel=cut;
                                            void Enqueue(Material m,float grind,float distance)
                                            {
                                                steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,grind,
                                                    "先投料",null,expectedAngle:brew.Angle,queueOnly:true));
                                                travel+=distance;
                                            }
                                            if (mode==0) Enqueue(a,startA.GrindFraction,u);
                                            if (mode<2) Enqueue(b,startB.GrindFraction,v);
                                            Enqueue(c,1,0);
                                            steps.Add(new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",null,
                                                RecipeAction.Salt,turn,amount:spin.Grains));
                                            steps.Add(new RecipeStep(c.Id,c.Path.Definition.Name,0,"搅至漩涡入口",at,
                                                RecipeAction.Stir,turn,travel,false));
                                        }
                                        else steps.Add(new RecipeStep(c.Id,c.Path.Definition.Name,1,"搅至漩涡入口",
                                            at,expectedAngle:turn,travelDistance:cut,stirToEnd:false));
                                        steps.Add(new RecipeStep("vortex:"+via.Id,"漩涡转向",0,"沿漩涡转至标记处",
                                            after,RecipeAction.VortexArc,turn,arc));
                                        steps.Add(new RecipeStep(c.Id,c.Path.Definition.Name,0,"搅至目标射线",after+tail,
                                            RecipeAction.Stir,turn,end-cut,end>=path.Length-.0001f));
                                        _stats.SweepOriginReplays++;
                                        if (!Finish(steps.ToArray(),after+tail,turn)) return false;
                                        won=_hit!=null && pool.Publish(_request,_hit);
                                        _hit=null;
                                        if (won)
                                        {
                                            _stats.SweepOriginWins++;
                                            if (pull.cut>0) _stats.SweepHeadDrawWins++;
                                        }
                                        return won;
                                    });
                                    if (won) return;
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}
