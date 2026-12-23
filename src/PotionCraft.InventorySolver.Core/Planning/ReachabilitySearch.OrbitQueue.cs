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
    // Exact ordered chords, including a partial first grind. The two
    // traversals of the same tree represent the grind and the earlier
    // complete return. Rotation by pi subtracts the discarded displacement.
    internal static bool ResetChords(PourRayTrack ground,PourRayTrack all,Point2 local,
        Func<float,float,bool> visit)
        => ground.VisitPoint(all,local,new Point2(-1,0),
            (end,cut)=>cut>.007f && end-cut>.009f && visit(end,cut));

    // Solve backwards from the last cold stroke. A point on the inverse
    // spiral fixes both the entry and the missing displacement before the
    // cut. Match it either to A(u)+B(v) or to A(u)-A(v) after a full pour.
    // Only the initial guess uses ideal spiral motion. Check every action
    // again with the native tick model before publishing.
    private void OrbitQueue()
    {
        if (_hasSwamp || _materials.Length==0 || _options.MaxIngredients<2 ||
            _world.Map.Vortexes.Count==0 || _world.Physics.Vortex.SpiralThetaPower!=1) return;
        var start=_request.Snapshot.Brew!;
        var origin=_world.BasePosition;
        if (start.Position.DistanceTo(origin)>.0001f ||
            Math.Abs(TierRules.DeltaAngle(start.Angle,_world.BaseAngle))>.0001f) return;
        float k=_world.Physics.Vortex.SpiralStep/(2*MathF.PI);
        if (k<=0) return;
        var pool=_lane.Shared.Pool!;
        int cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        var price=Math.Min(pool.GoalGold(_goal,cap),_options.GoldLimit);
        if (!double.IsFinite(price) || price<=2*_materials[0].Price) return;
        var clock=Stopwatch.StartNew();
        var seconds=Math.Min(.36,.069*_options.BudgetSeconds);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=seconds; }
        int lane=_lane.Index/3,round=_lane.Round;
        int mode=lane+round;
        var rng=new Random(1879*lane+5767*round+119);
        var initial=new IngredientUsage(start.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var turns=new TurnChoices(_request);
        var salts=_world.Salts;
        var move=default(Turn);
        if (mode%4!=0 && _request.AllowRotationSalts && !_order.ForbidsSalts)
        {
            bool plus=(mode+mode/4)%2==0;
            float degree=plus ? salts.MoonDeltaDegrees : salts.SunDeltaDegrees;
            var item=_request.Snapshot.Inventory.FirstOrDefault(s=>s.Id==(plus ? salts.MoonId : salts.SunId));
            int n=(mode%4) switch {1=>1,2=>rng.Next(2,9),_=>rng.Next(1,21)};
            if (item!=null && item.Count>=n && Math.Abs(degree)>.00001f) move=new Turn(item,n,n*degree);
        }
        float angle=start.Angle+move.Degrees;
        double due=move.Price+turns.Due(angle);
        var materials=_materials.Where(m=>!m.Path.Definition.IsTeleportation &&
            m.Price+due+_materials[0].Price<price && CanAdd(initial,m,0)).ToArray();
        if (materials.Length==0) return;
        var index=_fitIndex??=_materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var gates=_world.Map.Vortexes.Where(g=>RayGap(g.EntryCenter)<16)
            .OrderBy(g=>RayGap(g.EntryCenter)+.2f*origin.DistanceTo(g.EntryCenter)).Take(5).ToArray();
        if (gates.Length==0) return;
        // This job starts at the origin with one queue, a single in-place
        // spiral (no teleport) and a final pull. The common rotation keeps
        // the length of the net displacement. Even a full reset can only
        // replace the first displacement by a chord of that same contour.
        // No such restriction applies to waves chaining several portals.
        float Diameter(Material m)
        {
            if (m.Path.HasCacheDifference) return m.Path.MaxTravel;
            var box=m.Path.Full.Bounds;
            return new Point2(box.MaxX-box.MinX,box.MaxY-box.MinY).Length;
        }
        var reach=materials.Max(Diameter);
        var drift=2*(gates.Max(g=>g.ColliderRadius)+_world.Physics.Radius);
        var required=RayGap(origin)-drift-.01f;
        if (reach*Math.Min(3,cap)<required) return;
        var pairs=new List<(Material? middle,Material final,double rank)>();
        foreach (var last in materials)
        {
            pairs.Add((null,last,rng.NextDouble()*.5));
            if (cap<3) continue;
            foreach (var middle in materials)
            {
                if (last.Price+middle.Price+_materials[0].Price+due>=price) break;
                var forward=Point2.Dot(_axis,middle.Path.Full.End+last.Path.Full.End);
                var efficiency=forward/(last.Price+middle.Price);
                pairs.Add((middle,last,1-efficiency+rng.NextDouble()*.31));
            }
        }
        pairs.Sort((a,b)=>a.rank.CompareTo(b.rank));
        for (int pass=0;pass<5;pass++)
        foreach (var (middle,last,_) in pairs)
        {
            if (Stop()) return;
            price=Math.Min(price,pool.GoalGold(_goal,cap));
            double paid=last.Price+(middle?.Price??0)+due;
            if (paid+_materials[0].Price>=price ||
                reach+Diameter(last)+(middle==null ? 0 : Diameter(middle))<required) continue;
            var used=initial.Add(last.Id);
            if (middle!=null)
            {
                if (!CanAdd(used,middle,last.Price)) continue;
                used=used.Add(middle.Id);
            }
            var final=last.Path.Full;
            float end=pass==0 || (round+pass)%2==0 ? final.Length :
                (float)(.24+.76*rng.NextDouble())*final.Length;
            var total=final.AtDistance(end);
            var mid=middle?.Path.Full;
            var span=mid?.Length ?? 0;
            var link=mid?.End ?? default;
            float grind=1;
            if (middle!=null && mid!=null && pass>0 && (pass+lane)%2==0)
            {
                grind=(float)rng.NextDouble();
                var partial=middle.Path.AtGrind(grind);
                span=partial.Length;
                link=partial.End;
            }
            float length=span+end;
            var goal=_target+_axis*(pass<2 ? 0 : (float)rng.NextDouble()*1.6f);
            float spacing=Math.Max(.085f,length/149);
            var lead=(float)rng.NextDouble()*spacing;
            for (float pos=length-.01f-lead;pos>.01f;pos-=spacing)
            {
                bool earlier=pos<span;
                var approach=earlier ? mid!.AtDistance(pos) : link+final.AtDistance(pos-span);
                var after=link+total-approach;
                var exit=goal-after.Rotate(move.Degrees);
                foreach (var gate in gates)
                {
                    var offset=exit-gate.EntryCenter;
                    float radius=gate.ColliderRadius+_world.Physics.Radius-.026f;
                    float distance=offset.Length;
                    if (distance<.18f || distance>radius-.01f) continue;
                    if (Stop()) return;
                    _stats.OrbitCuts++;
                    float upper=Math.Min(2*MathF.PI,(radius-distance)/k);
                    float delta=Math.Max(.13f,upper/23);
                    float init=rng.Next(2)==0 ? 0 : delta*(float)rng.NextDouble();
                    for (float theta=upper-init;theta>.035f;theta-=delta)
                    {
                        if (Stop()) return;
                        var entry=gate.EntryCenter+InverseSpiral(offset,k,theta);
                        var need=(entry-origin).Rotate(-move.Degrees)-approach;
                        var local=new Point2(Point2.Dot(_axis,need),Point2.Cross(_axis,need));
                        int attempts=0;
                        foreach (var a in materials)
                        {
                            if (paid+a.Price>=price || attempts>=2) break;
                            if ((earlier || middle==null) && need.Length>a.Path.Full.Length+.001f || !CanAdd(used,a,paid-due) ||
                                !_order.TerminalMaterialsSatisfied(used.Add(a.Id))) continue;
                            bool Hit(float arc,float reset,float midGrind,float adjustment)
                            {
                                if (Stop() || attempts>=2) return true;
                                float first=arc-reset+pos+adjustment;
                                if (first<.01f || !PredictArc(entry,gate,theta,out var predicted,out var travel)) return false;
                                attempts++;
                                var steps=new List<RecipeStep>(10);
                                void Add(Material m,float g) => steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,g,
                                    "先投料",origin,expectedAngle:start.Angle,queueOnly:true));
                                Add(a,a.Path.GrindAtArc(arc));
                                if (middle!=null) Add(middle,midGrind);
                                Add(last,1);
                                if (reset>0)
                                {
                                    var discard=a.Path.Full.AtDistance(reset);
                                    if (discard.Length<.005f) return false;
                                    steps.Add(new RecipeStep(a.Id,a.Path.Definition.Name,0,"搅至加水点",
                                        origin+discard,RecipeAction.Stir,start.Angle,reset,false));
                                    steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                                        "倒回起点",origin,RecipeAction.Pour,start.Angle,discard.Length));
                                }
                                if (move.Salt is {} salt)
                                    steps.Add(new RecipeStep(salt.Id,salt.Name,0,"一起旋转剩余路径",
                                        origin,RecipeAction.Salt,angle,amount:move.Grains));
                                steps.Add(new RecipeStep(last.Id,last.Path.Definition.Name,0,"搅至漩涡入口",
                                    entry,RecipeAction.Stir,angle,first,false));
                                steps.Add(new RecipeStep("vortex:"+gate.Id,"漩涡转向",0,"沿漩涡转至标记处",
                                    predicted,RecipeAction.VortexArc,angle,travel));
                                steps.Add(new RecipeStep(last.Id,last.Path.Definition.Name,0,"搅至药效附近",
                                    goal,RecipeAction.Stir,angle,length-pos,end>=final.Length-.0001f));
                                _stats.OrbitTrials++;
                                var chain=steps.ToArray();
                                if (!Finish(chain,goal,angle) && !Fit(chain,index,chain.Length,rng,false)) return false;
                                if (_hit!=null && pool.Publish(_request,_hit))
                                {
                                    _stats.OrbitWins++;
                                    price=Math.Min(price,pool.GoalGold(_goal,cap));
                                }
                                _hit=null;
                                return true;
                            }
                            if (ResetChords(a.Track,a.Terminal,local,(s,t)=>Hit(s,t,grind,0))) break;
                            if (!earlier && middle!=null)
                            {
                                var pair=need+link;
                                var aim=new Point2(Point2.Dot(_axis,pair),Point2.Cross(_axis,pair));
                                if (a.Track.VisitPoint(middle.Track,aim,new Point2(1,0),
                                    (x,y)=>Hit(x,0,middle.Path.GrindAtArc(y),y-span))) break;
                            }
                        }
                    }
                }
            }
        }
    }
}
