using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    private BoneSweep? _bones;
    private BoneSweep Bones => _bones ??= new BoneSweep(_world.SpatialIndex,_world.Physics,RequiredReserve);

    // Optimistic limit on one continuous cold stroke. Intersect the swept
    // bottle with individual bones, then union their contact intervals.
    // Every clear gap is allowed a full reset. Contact before a gap cannot
    // be charged again after it. Exact trigger timing stays in RecipeReplay.
    internal sealed class BoneSweep
    {
        private readonly SpatialHash _zones;
        private readonly PhysicsSettings _physics;
        private readonly List<ZoneShape> _near=new();
        private readonly List<HitInterval> _hits=new();
        private readonly HashSet<int> _seen=new();
        private readonly float _tick,_limit;

        internal BoneSweep(SpatialHash zones,PhysicsSettings physics,float reserve)
        {
            _zones=zones;
            _physics=physics;
            _tick=physics.UseTriggerUpdates ? physics.ColdStirArc+.0011f : 0;
            _limit=physics.Strong<0 ? (1-reserve)/-physics.Strong+2*_tick+.001f : float.PositiveInfinity;
        }

        // 'origin' translates the entire path into bottle-center coordinates.
        // All translations in a ball of radius drift share the eroded core.
        // In trigger mode also erode by one cold tick: whichever collider
        // contains the core then covers both ends of that physics update.
        // A chord lower-bounds actual travel even on a curved stroke.
        internal float Limit(Polyline path,Point2 origin,float start,float end,float drift=0,bool reverse=false)
        {
            float far=reverse ? start : end;
            float radius=_physics.Radius-_tick-drift;
            if (radius<=0 || end-start<=_limit || !_physics.InstantRegeneration) return far;
            var first=path.FirstAfter(start,true);
            int last=Math.Min(path.Points.Count-1,path.FirstAfter(end,false));
            if (first>last) return far;
            var point=origin+path.AtDistance(reverse ? end : start);
            var cache=default(Bounds2);
            bool refresh=true;
            float run=-1;
            var entry=point;
            float cursor=reverse ? end : start;
            for (int i=reverse ? last : first; i>=first && i<=last; i+=reverse ? -1 : 1)
            {
                float next=reverse ? Math.Max(start,path.ArcAt(i-1)) : Math.Min(end,path.ArcAt(i));
                var to=origin+(reverse ? i==first ? path.AtDistance(start) : path.Points[i-1]
                    : i==last ? path.AtDistance(end) : path.Points[i]);
                if (next==cursor) continue;
                var bounds=Bounds2.Segment(point,to);
                if (refresh || !cache.Contains(to))
                {
                    refresh=false;
                    cache=bounds.Expand(.6f);
                    _zones.Query(cache.Expand(_physics.Radius+drift+_physics.BoxSkin),_near,_seen);
                }
                _hits.Clear();
                bool healing=false;
                foreach (var zone in _near)
                {
                    if (zone.Kind==ZoneKind.Heal) { healing=true; break; }
                    if (zone.Kind!=ZoneKind.Strong) continue;
                    float r=radius+(_physics.UseTriggerUpdates && zone.Shape==1 && zone.Radius==0 ? _physics.BoxSkin : 0);
                    if (bounds.Expand(r).Overlaps(zone.Bounds)) zone.Intersections(point,to,r,_hits);
                }
                if (healing) _hits.Clear();
                if (_hits.Count>1) _hits.Sort(static (a,b)=>a.Start.CompareTo(b.Start));
                float covered=0;
                foreach (var hit in _hits)
                {
                    if (hit.End<=covered || hit.End<=hit.Start) continue;
                    if (hit.Start>covered || run<0)
                    {
                        run=cursor+(next-cursor)*hit.Start;
                        entry=point+(to-point)*hit.Start;
                    }
                    covered=hit.End;
                    var exit=point+(to-point)*covered;
                    float at=cursor+(next-cursor)*covered;
                    float distance=entry.DistanceTo(exit);
                    if (Math.Abs(at-run)>_limit && distance>_limit)
                    {
                        // Distance to the entry can grow at most one per unit
                        // of travel. Back off the excess even on a long edge.
                        float excess=Math.Min(distance-_limit,Math.Abs(at-run)-_limit);
                        return reverse ? at+excess : at-excess;
                    }
                }
                if (covered<1) run=-1;
                cursor=next;
                point=to;
            }
            return far;
        }
    }

    private float ReachableCut(Polyline path,Point2 origin,float start,float end,float drift=0,bool reverse=false)
    {
        if (_hasSwamp || !_world.Physics.InstantRegeneration || _world.Map.Zones.Count==0)
            return reverse ? start : end;
        var cut=Bones.Limit(path,origin,start,end,drift,reverse);
        if (reverse ? cut>start : cut<end) _stats.WallClips++;
        return cut;
    }

    private static float GateSpan(float reach,float distance,float radius) =>
        reach>.12f && distance>.01f ? MathF.Acos(Math.Clamp((reach*reach+distance*distance-
            (radius-.036f)*(radius-.036f))/(2*reach*distance),-1,1)) : 0;

    // Vary the release angle while keeping the same paid chord. Its whole
    // contour translates as the exit slides. Bound that translation by the
    // spiral speed in radians, reject dead angular intervals, then subdivide
    // the remaining intervals around the preferred release. A rejected
    // single angle alone never discards either side of the interval.
    private bool ReleaseThroughGap(VortexDefinition pivot,Point2 start,float angle,Polyline stroke,
        VortexDefinition gate,float preferred,float lo,float hi,out Point2 leave,out float drive)
    {
        var offset=_world.Physics.Offset.Rotate(angle);
        float speed=(start-pivot.EntryCenter).Length+_world.Physics.Vortex.SpiralStep/(2*MathF.PI);
        float radius=gate.ColliderRadius+_world.Physics.Radius-.012f;
        int tests=0;
        bool Search(float left,float right,int depth,out Point2 point,out float heat)
        {
            point=default; heat=0;
            if (right<left || tests++>=21) return false;
            float mid=(left+right)*.5f;
            if (!PredictArc(start,pivot,mid,out var center,out _)) return false;
            float drift=speed*(right-left)*.5f+.004f;
            float miss=(center+offset+stroke.End).DistanceTo(gate.ColliderCenter)-radius;
            if (miss>drift || ReachableCut(stroke,center+offset,0,stroke.Length,drift)<stroke.Length) return false;
            float t=depth==0 ? Math.Clamp(preferred,left,right) : mid;
            if (PredictArc(start,pivot,t,out point,out heat) &&
                (point+offset+stroke.End).DistanceTo(gate.ColliderCenter)<=radius &&
                ReachableCut(stroke,point+offset,0,stroke.Length,.003f)>=stroke.Length)
            {
                var arc=_sim.FollowArc(pivot,start,angle,1,heat,check:Check,coolBeforeMotion:true);
                if (arc.Success && arc.Minimum>RequiredReserve &&
                    (arc.EndPosition+offset+stroke.End).DistanceTo(gate.ColliderCenter)<=radius &&
                    RecipeReplay.Stir(_world.Physics,_sim,arc.EndPosition,stroke,angle,arc.Health,Check)
                        is { Success:true } motion && motion.Minimum>RequiredReserve)
                {
                    point=arc.EndPosition;
                    if (depth>0) _stats.WallRedirects++;
                    return true;
                }
            }
            if (depth==5 || right-left<.003f) return false;
            bool lower=preferred<mid;
            return Search(lower ? left : mid,lower ? mid : right,depth+1,out point,out heat) ||
                   Search(lower ? mid : left,lower ? right : mid,depth+1,out point,out heat);
        }
        float pitch=_world.Physics.Vortex.SpiralStep/(2*MathF.PI);
        if (pitch>0) hi=Math.Min(hi,((start-pivot.EntryCenter).Length-.12f)/pitch);
        return Search(Math.Max(.025f,lo),hi,0,out leave,out drive);
    }
}
