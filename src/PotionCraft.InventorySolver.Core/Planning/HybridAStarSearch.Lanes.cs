using System;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public sealed partial class HybridAStarSearch
{
    private Point2? CheapestCrystalJump(out float cost)
    {
        IngredientPathProfile? chosen=null;var rate=double.PositiveInfinity;
        foreach(var p in _profiles)
        {
            if(!p.Definition.IsTeleportation||p.Stock<=0||p.Full.End.Length<.1f)continue;
            var score=_prices.Price(p.Definition.Id)/p.Full.End.Length;
            if(score<rate){rate=score;chosen=p;}
        }
        if(chosen==null){cost=0;return null;}
        cost=_optimization==OptimizationMode.CountFirst?_distancePerIngredient:
            (float)(_prices.Price(chosen.Definition.Id)/Math.Max(.00001,_goldPerDistance*_priceScale));
        return chosen.Full.End;
    }
    private void RunLaneSearch(Node root)
    {
        var enhanced=_options.Lane!=SearchLane.Economy&&_options.EnableEnhancedActions;
        var frontier=enhanced?_heavy:_light;var end=SearchDeadline(_sliceEnd);
        _simulator=new Simulation.BrewingSimulator(_request.World.Map,_request.World.Physics,_cancellation,_request.AllowVortex,_spatial);
        SelectFrontier(frontier,enhanced);
        if (enhanced && !frontier.Initialized)
        {
            _passDeadlineSeconds = end;
            if (_options.MaxIngredients <= 2 && (_options.Lane == SearchLane.Rotation || _options.IngredientFamily != null))
                ProbeRotatedPrefixClosure(root);
            if (_options.Lane == SearchLane.Rotation) ProbeQueuedRotations(root);
        }
        RunSearchPass(root,frontier,enhanced,end);
    }
    private float QueueRemainingH(Node node,IngredientPathProfile profile)
    {
        var future=profile.Full.End;foreach(var p in node.Pending)future+=p.Path.End;
        var distance=Math.Max(0,node.Position.DistanceTo(_request.Target.Position)-future.Length);
        var angle=(float)(Math.Atan2(_request.Target.Position.Y-node.Position.Y,_request.Target.Position.X-node.Position.X)-Math.Atan2(future.Y,future.X))*180/(float)Math.PI;
        var prices=double.PositiveInfinity;var salts=_request.World.Salts;
        if(_sunStock>node.SunUsed&&Math.Abs(salts.SunDeltaDegrees)>1e-6)
            prices=Math.Min(prices,Math.Abs(TierRules.DeltaAngle(0,angle))/Math.Abs(salts.SunDeltaDegrees)*_prices.Price(salts.SunId));
        if(_moonStock>node.MoonUsed&&Math.Abs(salts.MoonDeltaDegrees)>1e-6)
            prices=Math.Min(prices,Math.Abs(TierRules.DeltaAngle(0,angle))/Math.Abs(salts.MoonDeltaDegrees)*_prices.Price(salts.MoonId));
        return distance*_costPerDistance+(double.IsInfinity(prices)?0:(float)(prices/_priceScale));
    }
}
