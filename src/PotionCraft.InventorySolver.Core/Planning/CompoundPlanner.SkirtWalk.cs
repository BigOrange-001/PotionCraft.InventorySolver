using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    private sealed partial class SkirtTour
    {
        // Long outer tours may require dozens of turns before the next
        // pickup. Carry one trajectory down the reverse field instead of
        // spending the entire queue on variations of the first few bends.
        private void Follow(Step start,Guide guide,Action<Step> offer,Func<bool> stop)
        {
            var p=start;
            var seen=new HashSet<(int,int,int)>();
            while (!stop() && !_expired())
            {
                var target=guide.Target;
                var distance=p.At.DistanceTo(target);
                if (!seen.Add(((int)Math.Round(p.At.X*6),(int)Math.Round(p.At.Y*6),(int)(p.Arc*3)))) return;
                if (distance<guide.Goal.Radius-.03f && Collect(p,guide.Goal)!=null)
                {
                    offer(p);
                    return;
                }
                var now=guide.Travel(p);
                if (_request.AllowVortex && _sim.TouchingVortex(p.At,p.Angle,0) is {} g &&
                    p.At.DistanceTo(g.ColliderCenter)<g.ColliderRadius+_world.Physics.Radius-.08f &&
                    Jump(p,g) is {} landed && guide.Travel(landed)<now+.06f)
                {
                    p=landed;
                    offer(p);
                    continue;
                }
                Step? best=null;
                float low=now;
                bool done=false;
                void Consider(Step? q)
                {
                    if (q==null || done || stop()) return;
                    if (q.At.DistanceTo(target)<guide.Goal.Radius-.02f && Collect(q,guide.Goal)!=null)
                    {
                        offer(q);
                        done=true;
                        return;
                    }
                    var gain=guide.Travel(q)+.13f*(q.Arc-p.Arc)+.6f*Math.Max(0,.37f-q.Health)+
                        .00015f*(q.Grains-p.Grains);
                    if (gain<low-.007f) { low=gain; best=q; }
                }
                float draw=DrawDistance(p.At,target,_origin);
                if (draw>.05f) Consider(Draw(p,draw));
                if (guide.Road!=null)
                {
                    float reset=guide.Road.SuggestedPull(p.At,_origin,p.Health,default);
                    if (reset>.25f && Math.Abs(reset-draw)>.01f) Consider(Draw(p,reset));
                }
                if (done || stop()) return;
                if (p.Tail.Length<.005f && p.Count<_request.RemainingSkirts) p=Throw(p,1);
                if (p.Tail.Length>.005f)
                {
                    var span=Span(p.Tail);
                    void To(Point2 to,float radius,bool precise)
                    {
                        if (done || stop() || _expired()) return;
                        var dir=to-p.At;
                        var length=dir.Length-radius;
                        if (length<.02f) return;
                        float cut=Cut(p.Tail,Math.Min(length,precise ? length : span));
                        if (cut<.005f || (!precise && cut>span+.3f))
                        {
                            if (precise) return;
                            cut=Math.Min(length,span);
                        }
                        var chord=p.Tail.AtDistance(cut);
                        if (Turn(p,Dose(Angle(chord,dir))) is {} turn) Consider(Stir(turn,cut));
                    }
                    if (distance<11)
                    {
                        To(target,guide.Goal.Tier==3 ? 0 : guide.Goal.Tier==2 ? .15f : 1.15f,true);
                        if (guide.Goal.Tier!=3) To(target,0,true);
                    }
                    float stride=_pass%3==1 ? 4.5f : 2.8f;
                    var mark=guide.Aim(p,stride);
                    To(mark,0,false);
                    float wet=DrawDistance(p.At,mark,_origin);
                    if (wet>.20f) Consider(Draw(p,wet));
                    To(guide.Aim(p,1.4f),0,false);
                    To(guide.Aim(p,6.8f),0,false);
                    if (best==null) To(guide.Aim(p,.58f),0,false);
                    if (best==null) To(target,0,false);
                }
                if (done || stop() || best==null) return;
                p=best;
                offer(p);
            }
        }
    }
}
