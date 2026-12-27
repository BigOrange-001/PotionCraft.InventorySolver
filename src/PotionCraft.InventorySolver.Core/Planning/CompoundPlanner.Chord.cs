using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        private sealed partial class LegSearch
        {
            internal int ChordChecks,ChordHits;

            // One continuous stroke split by a portal, with water on either
            // side. Only use the untranslated, unrotated profile when pouring
            // would leave the heading unchanged.
            private void CrossPortal(Stop p,Point2 target,float rim,bool carry,
                double ceiling,Func<Stop,bool> accept)
            {
                if (Math.Abs(TierRules.DeltaAngle(p.Angle,_world.BaseAngle))>.001f ||
                    p.Tail==null && p.Count>=_tour._options.MaxIngredients) return;
                var offset=_world.Physics.Offset.Rotate(p.Angle);
                foreach (var gate in _tour._gates)
                {
                    if (_expired() || ChordChecks>=32) break;
                    var center=gate.ColliderCenter-offset;
                    float r=gate.ColliderRadius+_world.Physics.Radius-.12f;
                    var delta=gate.ExitCenter-target;
                    var aim=target+(_seed%3==0 && delta.Length>.01f ? delta*(rim/delta.Length)
                        : new Point2(rim,0).Rotate((137*_seed+37*p.Count)%360));
                    var before=Math.Max(0,_tour.Gap(p.At,center)-r);
                    var after=_tour.Gap(gate.ExitCenter,aim);
                    if (p.Tail!=null)
                    {
                        if (Probe(null,p.Tail)) return;
                        continue;
                    }
                    foreach (var m in _tour._ordinary)
                    {
                        if (p.Cost+m.Item.BasePrice>=ceiling || ChordChecks>=32 || _expired()) break;
                        if (m.Reach+.01f>=before && p.Available(m) && Probe(m,m.Profile.Full)) return;
                    }
                    bool Probe(Material? m,Polyline curve)
                    {
                        // Both gaps must be paid from the same arc budget.
                        if (before+after>curve.Length+.01f) return false;
                        int attempts=0;
                        ChordChecks++;
                        bool drawFirst=_seed%2==0;
                        bool reached=false;
                        PortalChord.Visit(curve,p.At-_home,center-_home,r,gate.ExitCenter-_home,
                            aim-_home,0,drawFirst,(u,v,pre,post)=>
                        {
                            if (++attempts>12 || _expired()) return true;
                            var from=Pull(p,pre);
                            if (from==null) return false;
                            float grind=m==null || carry ? 1 : m.Profile.GrindAtArc(v);
                            var pivot=Travel(from,m,grind,u);
                            if (pivot?.Tail==null || _sim.TouchingVortex(pivot.At,pivot.Angle,0)!=gate ||
                                Teleport(pivot,gate) is not {} exit) return false;
                            var launch=drawFirst ? Pull(exit,post) : exit;
                            if (launch==null || Travel(launch,null,stop:v-u) is not {} end) return false;
                            var hit=drawFirst ? end : Pull(end,post);
                            if (hit==null || hit.At.DistanceTo(aim)>.025f || !accept(hit)) return false;
                            ChordHits++;
                            reached=true;
                            return true;
                        },_expired);
                        return reached;
                    }
                }

                Stop? Pull(Stop start,float f)
                {
                    var point=_home+(start.At-_home)*f;
                    return point.DistanceTo(start.At)<.01f ? start : Pour(start,point);
                }
            }
        }
    }
}
