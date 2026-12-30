using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    private sealed partial class SkirtTour
    {
        private bool _bundlePass;

        // Queue several real throws, then rotate them together. The heading
        // of the combined displacement, not the initial tangent, determines
        // the shared turn. The original curved strokes still hit obstacles.
        private void Bundles(Step start,Guide guide,bool last,Action<Step> advance,Func<bool> done)
        {
            int remaining=_request.RemainingSkirts-start.Count;
            if(remaining<2 || start.Tail.Length>.0001f) return;
            var target=guide.Target;
            float length=target.DistanceTo(start.At);
            if(length<3 && !last) return;
            var aim=target-start.At;
            int maximum=Math.Min(remaining,8);
            int skip=Math.Max(1,maximum/4);
            float sweep=(float)_rng.NextDouble();
            for(int index=0;index<3;index++)
            {
                if(done() || _expired()) return;
                // Vary the endpoint, including both flanks of the curve.
                float grind=index switch { 0=>.27f, 1=>.02f+sweep*.16f, _=>.44f+sweep*.42f };
                var part=_profile.AtGrind(grind);
                float displacement=part.End.Length;
                if(displacement<.15f) continue;
                int count=Math.Clamp((int)Math.Ceiling(length/displacement),2,maximum);
                if(last && remaining<=maximum) count=remaining;
                else if(index==1) count=Math.Max(2,count-skip);
                else if(index==2) count=2;
                Step QueueStack(Step root)
                {
                    var paths=new List<Polyline>(count);
                    for(int i=0;i<count;i++)
                    {
                        paths.Add(part);
                        var path=Polyline.JoinQueued(paths);
                        root=new Step(root.At,root.Angle,root.Health,path,root,
                            new RecipeStep(_skirt.Id,_skirt.Name,grind,"加入幻影裙，先不搅拌",root.At,
                                expectedAngle:root.Angle,queueOnly:true,expectedRemainingPathLength:path.Length));
                    }
                    return root;
                }
                var queued=QueueStack(start);
                // Project an unrotated endpoint as well. Sometimes a free
                // pull from beyond the goal is cheaper than a direct turn.
                var straight=queued.Tail.End;
                var paid=Dose(Angle(straight,aim));
                void Walk(Step? turned)
                {
                    if(turned==null || done() || _expired()) return;
                    float distance=turned.Tail.Length;
                    var moved=Stir(turned,distance);
                    if(moved!=null) advance(moved);
                    if(done()) return;
                    if(moved==null || target.DistanceTo(moved.At)>guide.Radius)
                    {
                        float along=Cut(turned.Tail,Math.Max(.15f,length-.72f));
                        if(along<distance-.03f && Stir(turned,along) is {} shortMove)
                            advance(shortMove);
                    }
                    // Preserve the shared orientation over a portal, a pull
                    // or an intervening effect instead of throwing it away.
                    if(count>1 && !done() && Stir(turned,part.Length) is {} one) advance(one);
                }
                Walk(Turn(queued,paid));
                if(paid==0 || done() || _expired()) continue;
                if(Point2.Dot(aim,straight)>0) Walk(queued);
                // At the origin we can rotate the bottle first, queue a
                // stack and pour back to upright. Later pulls then keep the
                // new heading of the curve. Test the real salt direction.
                if(!done() && !_expired() && _request.RotatePathOnPour &&
                    start.At.DistanceTo(_origin)<.000001f && _world.PourDegreesPerUnit>0 &&
                    Math.Abs(TierRules.DeltaAngle(start.Angle,_world.BaseAngle))<.001f &&
                    Turn(start,-paid) is {} tilted)
                    Walk(Draw(QueueStack(tilted),0,straighten:true));
            }
        }
    }
}
