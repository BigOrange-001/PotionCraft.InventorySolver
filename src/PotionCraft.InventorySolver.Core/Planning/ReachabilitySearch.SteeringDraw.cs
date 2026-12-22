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
    // First stir to u, rotate by a and stir to s. A pour retaining
    // fraction h of the radius also retains h of the bottle angle
    // when the ladle's speed cap is inactive. Transform back by -a:
    //
    // R(-a) (goal - h (I-R(a)) D(u)) = h D(s) + R(b-a)(D(t)-D(s)).
    //
    // This is the same two-segment intersection as an ordinary hinge.
    // The real rotation may be speed-limited. Recompute it before replay.
    internal static bool DrawHinges(Polyline path,Point2 goal,float u,float turn,float retained,
        bool rotatePath,Func<float,float,bool> visit)
    {
        var before=path.AtDistance(u);
        var shift=before-before.Rotate(turn);
        var need=(goal-shift*retained).Rotate(-turn);
        float change=rotatePath ? TierRules.DeltaAngle(turn,0)*(1-retained) : 0;
        return Hinges(path,need,change,(s,t)=>s>u+.015f && visit(s,t),retained);
    }

    private void PriceDraws()
    {
        if (_hasSwamp || _materials.Length==0 || _world.Physics.Offset.Length>.00001f ||
            !_request.AllowRotationSalts || _order.ForbidsSalts) return;
        var brew=_request.Snapshot.Brew!;
        if (Math.Abs(TierRules.DeltaAngle(brew.Angle,_world.BaseAngle))>.0001f ||
            brew.Position.DistanceTo(_world.BasePosition)>.0001f) return;
        var pool=_lane.Shared.Pool!;
        var used=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var origin=_world.BasePosition;
        var goal=_target-origin;
        var heading=TierRules.DeltaAngle(_world.BaseAngle,_request.Target.Rotation);
        var salt=_world.Salts;
        var units=new List<(InventoryEntry item,float unit)>();
        foreach (var item in _request.Snapshot.Inventory)
        {
            float unit=item.Id==salt.SunId ? salt.SunDeltaDegrees : item.Id==salt.MoonId ? salt.MoonDeltaDegrees : 0;
            if (item.Count>0 && Math.Abs(unit)>.0001f) units.Add((item,unit));
        }
        if (units.Count==0) return;
        int lane=_lane.Index/4;
        int pass=_lane.DrawRound++;
        var rng=new Random(3889*pass+7469*lane+7057);
        var clock=Stopwatch.StartNew();
        double duration=Math.Min(.46,_options.BudgetSeconds*.089);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>duration; }
        var candidates=_materials.Where(m=>!m.Path.Definition.IsTeleportation &&
            m.Path.Full.Length>=goal.Length-.05f && CanAdd(used,m,0) &&
            _order.TerminalMaterialsSatisfied(used.Add(m.Id)) && WorthTrying(1,m.Price,pool)).ToArray();
        if (candidates.Length==0) return;
        int initial=(lane+pass*3)%candidates.Length;
        var due=new TurnChoices(_request);
        for (int rep=0;rep<24;rep++)
        for (int j=0;j<candidates.Length;j++)
        {
            if (Stop()) return;
            var m=candidates[(initial+j)%candidates.Length];
            if (!WorthTrying(1,m.Price,pool)) continue;
            var path=m.Path.Full;
            var spare=path.Length-goal.Length;
            float u=(rep+pass+lane)%4==0 ? 0 :
                Math.Min(path.Length*.73f,spare*(.15f+.85f*(float)rng.NextDouble()));
            if (u<.018f) u=0;
            var before=path.AtDistance(u);
            var anchor=origin+before;
            foreach (var (item,unit) in units)
            {
                int limit=Math.Min(item.Count,(int)MathF.Floor(179.999f/Math.Abs(unit)));
                int stride=4+rng.Next(13);
                for (int n=1+rng.Next(stride);n<=limit;n+=stride)
                {
                    if (Stop()) return;
                    double price=m.Price+item.BasePrice*n;
                    if (!WorthTrying(1,price,pool)) break;
                    float spin=n*unit;
                    float h=(rep+lane+pass)%3==0 && spin*heading>0 && Math.Abs(heading)<Math.Abs(spin) ?
                        Math.Clamp(heading/spin,.015f,.993f) : (float)rng.NextDouble();
                    var endAngle=brew.Angle+spin*h;
                    if (!WorthTrying(1,price+due.Due(endAngle),pool)) continue;
                    float extra=(rep+lane)%5==0 ? Math.Min(spare*.45f,3)*(float)rng.NextDouble() : 0;
                    if (extra<0) continue;
                    var aim=goal+_axis*extra;
                    int attempts=0;
                    _stats.UndoDraws++;
                    DrawHinges(path,aim,u,spin,h,_request.RotatePathOnPour,(s,t)=>
                    {
                        if (Stop() || ++attempts>6) return true;
                        var at=anchor+(path.AtDistance(s)-before).Rotate(spin);
                        var after=origin+(at-origin)*h;
                        float amount=at.DistanceTo(after);
                        if (amount<.015f) return false;
                        float change=BrewingSimulator.PourRotation(at,after,origin,brew.Angle+spin,
                            _world.BaseAngle,_world.PourDegreesPerUnit);
                        float final=brew.Angle+spin+change;
                        var p=after+(path.AtDistance(t)-path.AtDistance(s)).Rotate(
                            spin+(_request.RotatePathOnPour ? change : 0));
                        if (RayGap(p)>.044f) return false;
                        var label=m.Path.Definition.Name;
                        var steps=new[]{
                            new RecipeStep(m.Id,label,1,u==0?"先投料":"搅至转折点",anchor,
                                expectedAngle:brew.Angle,travelDistance:u,stirToEnd:false,queueOnly:u==0),
                            new RecipeStep(item.Id,item.Name,0,"旋转剩余路径",anchor,RecipeAction.Salt,
                                brew.Angle+spin,amount:n),
                            new RecipeStep(m.Id,label,0,"搅至加水点",at,RecipeAction.Stir,brew.Angle+spin,s-u,false),
                            new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"加水调整朝向",after,
                                RecipeAction.Pour,final,amount),
                            new RecipeStep(m.Id,label,0,"搅至目标",p,RecipeAction.Stir,final,t-s,t>=path.Length-.0001f)
                        };
                        if (!Finish(steps,p,final)) return false;
                        bool won=_hit!=null && pool.Publish(_request,_hit);
                        _hit=null;
                        if (won) _stats.UndoWins++;
                        return won;
                    });
                }
            }
        }
    }
}
