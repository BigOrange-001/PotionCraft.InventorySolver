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
        internal TurnChoices(SearchRequest request)
        {
            _goal=request.Target.Rotation;
            float lo=0,hi=180;
            for (int i=0;i<18;i++)
            {
                var mid=(lo+hi)*.5f;
                if (request.World.Tiers.RawPower(0,mid)>=1) lo=mid; else hi=mid;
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

        internal float Due(float angle) =>
            Math.Max(0,Math.Abs(TierRules.DeltaAngle(angle,_goal))-_slack)*_unit;

        internal void Suggest(Prefix node,Material m,Point2 aim,bool tight,Action<float,Point2,Turn> offer)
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
                if (Math.Abs(target)<3 && tight) continue;
                if (step*target<0 && Math.Abs(target)<161 && tight) continue;
                int prior=0;
                void Try(float grind,Point2 vector,float angle)
                {
                    if (angle*step<0) return;
                    var grains=Math.Min(salt.Count,(int)Math.Round(angle/step));
                    if (grains<=0 || Math.Abs(grains-prior)<2) return;
                    var rotation=grains*step;
                    var excess=grains*salt.BasePrice+Due(current+rotation)-obligation;
                    if (excess>(tight ? .6 : 6.1) && Math.Abs(angle-target)>.0001f) return;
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
                    if (Math.Abs(target)>5 && step*target>=0 && angle*target>0)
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
        var path=m.Path.AtGrind(edge.Grind).Rotate(spin.Degrees);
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
    private float QueuedHeading(Prefix node)
    {
        var steps=node.Steps;
        if (steps.Length<3 || steps[^1].Action!=RecipeAction.Stir || !steps[^1].StirToEnd ||
            steps[^2].Action!=RecipeAction.Salt || steps[^3].Action!=RecipeAction.Ingredient ||
            !steps[^3].QueueOnly || steps[^3].IsTeleportation) return 0;
        var salt=steps[^2];
        return salt.Amount*(salt.IngredientId==_world.Salts.SunId ?
            _world.Salts.SunDeltaDegrees : _world.Salts.MoonDeltaDegrees);
    }

    private static RecipeStep[] EnlargeQueue(Prefix node,Material m,float grind,float arc,Point2 end,bool finish)
    {
        var steps=node.Steps;
        var next=new RecipeStep[steps.Length+1];
        Array.Copy(steps,next,steps.Length-2);
        next[^3]=new RecipeStep(m.Id,m.Path.Definition.Name,grind,"一并投料后再转向",steps[^3].ExpectedPosition,
            expectedAngle:steps[^3].ExpectedAngle,queueOnly:true);
        next[^2]=steps[^2];
        next[^1]=new RecipeStep(m.Id,m.Path.Definition.Name,0,"沿旋转后的组合路径搅拌",end,
            RecipeAction.Stir,node.Angle,steps[^1].TravelDistance+arc,finish);
        return next;
    }

    private Prefix? ExtendQueue(Edge edge)
    {
        var m=edge.Ingredient!;
        var node=edge.Source;
        var path=m.Path.AtGrind(edge.Grind).Rotate(edge.Carry);
        var moved=RecipeReplay.Stir(_world.Physics,_routing,node.Position,path,node.Angle,node.Health,Check);
        if (!moved.Success || !_sim.InitialPositionAllowed(moved.EndPosition)) return null;
        var steps=EnlargeQueue(node,m,edge.Grind,path.Length,moved.EndPosition,true);
        return new Prefix(moved.EndPosition,steps,node.Used.Add(m.Id),node.Cost+m.Price,
            moved.Health,node.Angle,node.Depth+1);
    }

    private void CloseQueue(Prefix node,Material m,float carry)
    {
        var curve=m.Path.Full;
        if (RayGap(node.Position)>curve.Length+.001f) return;
        var path=curve.Rotate(carry);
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
