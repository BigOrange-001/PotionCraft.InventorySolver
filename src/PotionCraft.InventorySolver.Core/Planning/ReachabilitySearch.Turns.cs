using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    internal readonly struct Turn
    {
        internal readonly InventoryEntry? Salt;
        internal readonly int Grains;
        internal readonly float Degrees;
        internal double Price => (Salt?.BasePrice ?? 0) * Grains;
        internal Turn(InventoryEntry salt,int grains,float degrees)
        { Salt=salt; Grains=grains; Degrees=degrees; }
    }

    // If a rotated effect already needs salt, some or all of it can steer
    // a previous ingredient at no extra price. Keep bottle and tail angles
    // separate: each new ingredient enters in its original orientation.
    private sealed class TurnChoices
    {
        private readonly float _goal,_slack;
        private readonly List<(InventoryEntry salt,float step)> _stock=new();
        private float _unit=float.PositiveInfinity;
        internal bool Available => _stock.Count>0;
        internal TurnChoices(SearchRequest request,int tier=3)
        {
            _goal=request.Target.Rotation;
            // An off-centre tier I contact need not spend salt on facing.
            float lo=tier==1 ? 180 : 0,hi=180;
            float threshold=tier==2 ? request.World.Tiers.Middle : 1;
            for (int i=0;tier>1 && i<18;i++)
            {
                var mid=(lo+hi)*.5f;
                if (request.World.Tiers.RawPower(0,mid)>=threshold) lo=mid; else hi=mid;
            }
            _slack=lo;
            var settings=request.World.Salts;
            foreach (var item in request.Snapshot.Inventory)
            {
                var step=item.Id==settings.SunId ? settings.SunDeltaDegrees :
                    item.Id==settings.MoonId ? settings.MoonDeltaDegrees : 0;
                if (Math.Abs(step)<1e-5f || item.Count<=0) continue;
                _stock.Add((item,step));
                _unit=Math.Min(_unit,(float)item.BasePrice/Math.Abs(step));
            }
        }

        internal float Due(float angle)
        {
            // No rotation at all costs zero, also with an empty salt
            // inventory where the marginal price is positive infinity.
            float need=Math.Abs(TierRules.DeltaAngle(angle,_goal))-_slack;
            return need<=0 ? 0 : need*_unit;
        }

        internal void Suggest(Prefix node,Material m,Point2 aim,bool tight,Action<float,Point2,Turn> offer,
            bool freeHeading=false, float? openingSlack=null)
        {
            var current=node.Angle;
            var obligation=Due(current);
            var wanted=aim-node.Position;
            var path=m.Path.Full;
            var def=m.Path.Definition;
            if (wanted.Length<.02f) return;
            var heading=MathF.Atan2(wanted.Y,wanted.X);
            foreach (var (salt,step) in _stock)
            {
                var target=TierRules.DeltaAngle(current,_goal);
                if (!freeHeading && Math.Abs(target)<3 && tight) continue;
                if (!freeHeading && step*target<0 && Math.Abs(target)<161 && tight) continue;
                if (openingSlack.HasValue && target*step>0 && Math.Abs(target)>_slack)
                {
                    // Divide the necessary rotation between the opening and
                    // the finish. This changes every queued contour together.
                    var slack=Math.Max(0,_slack-.2f)*openingSlack.Value;
                    int dose=Math.Min(salt.Count,(int)Math.Round((Math.Abs(target)-slack)/Math.Abs(step)));
                    if (dose>0)
                    {
                        float rotation=dose*step;
                        offer(1,node.Position+path.End.Rotate(rotation),new Turn(salt,dose,rotation));
                    }
                    continue;
                }
                int prior=0;
                void Try(float grind,Point2 vector,float angle)
                {
                    if (angle*step<0) return;
                    var grains=Math.Min(salt.Count,(int)Math.Round(angle/step));
                    if (grains<=0 || Math.Abs(grains-prior)<2) return;
                    var rotation=grains*step;
                    var excess=grains*salt.BasePrice+Due(current+rotation)-obligation;
                    if (!freeHeading && excess>(tight ? .6 : 6.1) && Math.Abs(angle-target)>.0001f) return;
                    prior=grains;
                    offer(grind,node.Position+vector.Rotate(rotation),new Turn(salt,grains,rotation));
                }
                var stride=Math.Max(1,(path.Points.Count-1)/(tight ? 5 : 10));
                var min=path.Length*def.UngroundFraction;
                for (int i=path.Points.Count-1;i>0;i-=stride)
                {
                    if (path.ArcAt(i)<min) break;
                    var v=path.Points[i];
                    if (v.Length<1.3f) continue;
                    var angle=TierRules.DeltaAngle(0,(heading-MathF.Atan2(v.Y,v.X))*(180f/MathF.PI));
                    if (!freeHeading && Math.Abs(target)>5 && step*target>=0 && angle*target>0)
                        angle=Math.Sign(angle)*Math.Min(Math.Abs(angle),Math.Abs(target));
                    Try(m.Path.GrindAtArc(path.ArcAt(i)),v,angle);
                }
                prior=0;
                Try(1,path.End,target);
                if (Math.Abs(target)>_slack)
                    Try(1,path.End,target-Math.Sign(target)*Math.Max(0,_slack-.2f));
            }
        }
    }

    // Rotate the paid stroke until the point at the desired radius meets
    // the target. Quantise only the salt, then project onto that segment.
    private void AimStroke(Prefix node,Material m,Point2 delta)
    {
        if (delta.Length<.05f) return;
        var curve=m.Path.Full;
        var t=CircleCrossing(curve,0,default,delta.Length);
        if (!(t>.01f) || t>curve.Length) return;
        var v=curve.AtDistance(t);
        var phi=MathF.Atan2(Point2.Cross(v,delta),Point2.Dot(v,delta))*180f/MathF.PI;
        var teleport=m.Path.Definition.IsTeleportation;
        if (teleport && t<curve.Length*m.Path.Definition.UngroundFraction) return;
        var salts=_world.Salts;
        foreach (var stock in _request.Snapshot.Inventory)
        {
            var unit=stock.Id==salts.SunId ? salts.SunDeltaDegrees :
                stock.Id==salts.MoonId ? salts.MoonDeltaDegrees : 0;
            if (unit*phi<=0) continue;
            int grains=(int)Math.Round(phi/unit);
            if (grains<=0 || grains>stock.Count ||
                !WorthTrying(node.Depth+1,node.Cost+m.Price+grains*stock.BasePrice,_lane.Shared.Pool!)) continue;
            var angle=node.Angle+unit*grains;
            var diff=delta.Rotate(-unit*grains)-v;
            var tangent=curve.AtDistance(Math.Min(t+.008f,curve.Length))-curve.AtDistance(t-.008f);
            var stop=Math.Clamp(t+Point2.Dot(tangent,diff)/Math.Max(tangent.Length,1e-6f),.01f,curve.Length);
            var end=node.Position+curve.AtDistance(stop).Rotate(unit*grains);
            if (RayGap(end)>SteeringSlack(.056f)) continue;
            var name=m.Path.Definition.Name;
            var full=teleport || stop>curve.Length-.005f;
            var steps=Append(node.Steps,
                new RecipeStep(m.Id,name,full ? m.Path.GrindAtArc(stop) : 1,"投料后先不搅拌",node.Position,
                    expectedAngle:node.Angle,isTeleportation:teleport,queueOnly:true),
                new RecipeStep(stock.Id,stock.Name,0,"旋转剩余路径",node.Position,RecipeAction.Salt,angle,amount:grains),
                new RecipeStep(m.Id,name,0,teleport ? "等待传送完成" : "搅至目标",end,
                    teleport ? RecipeAction.Teleport : RecipeAction.Stir,angle,stop,full,isTeleportation:teleport));
            if (Finish(steps,end,angle)) Publish();
        }
    }

    private Prefix? TurnAndAdvance(Edge edge)
    {
        var m=edge.Ingredient!;
        var node=edge.Source;
        var spin=edge.Spin;
        var salt=spin.Salt!;
        var already=0;
        foreach (var step in node.Steps)
            if (step.Action==RecipeAction.Salt && step.IngredientId==salt.Id) already+=step.Amount;
        if (already+spin.Grains>salt.Count) return null;
        var rotated=_sim.RotateInPlace(node.Position,node.Angle,spin.Degrees,node.Health);
        if (!rotated.Success) return null;
        var angle=node.Angle+spin.Degrees;
        var path=edge.Grind==1 ? m.Oriented(spin.Degrees) : m.Path.AtGrind(edge.Grind).Rotate(spin.Degrees);
        var teleport=m.Path.Definition.IsTeleportation;
        var end=node.Position+path.End;
        float health;
        if (teleport)
        {
            var flight=_sim.Teleport(node.Position,path,angle,rotated.Health);
            if (!flight.Success) return null;
            health=flight.Health;
        }
        else
        {
            var moved=RecipeReplay.Stir(_world.Physics,_routing,node.Position,path,angle,rotated.Health,Check);
            if (!moved.Success) return null;
            end=moved.EndPosition;
            health=moved.Health;
        }
        if (!_sim.InitialPositionAllowed(end)) return null;
        var steps=Append(node.Steps,
            new RecipeStep(m.Id,m.Path.Definition.Name,edge.Grind,"投料后先不搅拌",node.Position,
                expectedAngle:node.Angle,isTeleportation:teleport,queueOnly:true),
            new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",node.Position,RecipeAction.Salt,angle,amount:spin.Grains),
            new RecipeStep(m.Id,m.Path.Definition.Name,0,teleport ? "等待传送完成" : "沿旋转后的路径搅拌",end,
                teleport ? RecipeAction.Teleport : RecipeAction.Stir,angle,path.Length,isTeleportation:teleport));
        return new Prefix(end,steps,node.Used.Add(m.Id),node.Cost+m.Price+spin.Price,
            health,angle,node.Depth+1);
    }

    // The queued contour is still only a proposal. Insert new ingredients
    // before the existing salt action so the entire tail turns once. The
    // bottle does not turn again, and there is no extra charge for salt.
    // Ordinary hints are concatenated before the turn. A vortex moves
    // the bottle without consuming queued distance. Keep the old boundary
    // as a partial stir even after the concatenation has moved the end.
    internal static int QueueSalt(Prefix node)
    {
        if (node.Tail!=null) return -1;
        var steps=node.Steps;
        int i=steps.Length-1;
        while (i>=0 && steps[i].Action is RecipeAction.Vortex or RecipeAction.VortexArc or RecipeAction.Pour) i--;
        if (i<2 || steps[i].Action!=RecipeAction.Stir || !steps[i].StirToEnd ||
            steps[i].TravelDistance<=0) return -1;
        while (--i>0)
        {
            var s=steps[i];
            if (s.Action is RecipeAction.Vortex or RecipeAction.VortexArc or RecipeAction.Pour) continue;
            if (s.Action==RecipeAction.Stir && !s.StirToEnd) continue;
            if (s.Action==RecipeAction.Salt && steps[i-1].Action==RecipeAction.Ingredient &&
                steps[i-1].QueueOnly && !steps[i-1].IsTeleportation) return i;
            break;
        }
        return -1;
    }

    internal static float QueueRotation(Prefix node,int index)
        => node.Angle-node.Steps[index-1].ExpectedAngle;

    private float QueuedHeading(Prefix node)
    {
        var index=QueueSalt(node);
        if (index<0) return 0;
        var salt=node.Steps[index];
        if (salt.IngredientId!=_world.Salts.SunId && salt.IngredientId!=_world.Salts.MoonId) return 0;
        // Appending before the salt also subjects the new path to all
        // intervening pulls. The queue cannot include another turn here.
        if (_request.RotatePathOnPour) return QueueRotation(node,index);
        return salt.Amount*(salt.IngredientId==_world.Salts.SunId ?
            _world.Salts.SunDeltaDegrees : _world.Salts.MoonDeltaDegrees);
    }

    internal static RecipeStep[] EnlargeQueue(Prefix node,Material m,float grind,float arc,Point2 end,bool finish)
    {
        var steps=node.Steps;
        int index=QueueSalt(node);
        bool merge=steps[^1].Action==RecipeAction.Stir;
        var next=new RecipeStep[steps.Length+(merge ? 1 : 2)];
        Array.Copy(steps,next,index);
        var before=steps[index-1];
        next[index]=new RecipeStep(m.Id,m.Path.Definition.Name,grind,"一并投料后再转向",before.ExpectedPosition,
            expectedAngle:before.ExpectedAngle,queueOnly:true);
        Array.Copy(steps,index,next,index+1,steps.Length-index);
        if (merge) arc+=steps[^1].TravelDistance;
        else
        {
            int i=steps.Length-1;
            while (steps[i].Action!=RecipeAction.Stir) i--;
            var old=steps[i];
            next[i+1]=new RecipeStep(old.IngredientId,old.Name,0,"搅至漩涡入口",old.ExpectedPosition,
                RecipeAction.Stir,old.ExpectedAngle,old.TravelDistance,stirToEnd:false);
        }
        next[^1]=new RecipeStep(m.Id,m.Path.Definition.Name,0,"沿旋转后的组合路径搅拌",end,
            RecipeAction.Stir,node.Angle,arc,finish);
        return next;
    }

    private Prefix? ExtendQueue(Edge edge)
    {
        var m=edge.Ingredient!;
        var node=edge.Source;
        var path=edge.Grind==1 ? m.Oriented(edge.Carry) : m.Path.AtGrind(edge.Grind).Rotate(edge.Carry);
        if (edge.KeepTail) path=path.Prefix(edge.Cut);
        var moved=RecipeReplay.Stir(_world.Physics,_routing,node.Position,path,node.Angle,node.Health,Check);
        if (!moved.Success || !_sim.InitialPositionAllowed(moved.EndPosition)) return null;
        var steps=EnlargeQueue(node,m,edge.Grind,path.Length,moved.EndPosition,!edge.KeepTail);
        var tail=edge.KeepTail ? new Remainder(m,QueueSalt(node),edge.Cut,edge.Carry) : null;
        var result=new Prefix(moved.EndPosition,steps,node.Used.Add(m.Id),node.Cost+m.Price,
            moved.Health,node.Angle,node.Depth+1,tail);
        if (edge.Portal!=null) return ThroughPortal(result,edge.Portal);
        return result;
    }

    private void CloseQueue(Prefix node,Material m,float carry)
    {
        var curve=m.Path.Full;
        if (RayGap(node.Position)>curve.Length+.001f) return;
        var path=m.Oriented(carry);
        int count=0;
        VisitRay(node.Position,path,0,(arc,end)=>
        {
            if (arc<.01f) return false;
            if (++count>3) return true;
            var finish=arc>path.Length-.005f;
            if (!Finish(EnlargeQueue(node,m,1,arc,end,finish),end,node.Angle)) return false;
            Publish();
            return true;
        });
    }
}
