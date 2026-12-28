using System;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Geometry;

namespace PotionCraftInventorySolver.Core.Simulation;

public sealed partial class BrewingSimulator
{
    private float _renderHz, _renderPhase;
    private bool _spoonFrames,_brakeAtWalls;
    private float _boneMargin;

    internal BrewingSimulator CopyForReplay() =>
        new BrewingSimulator(_map,_settings,_cancellation,_allowVortex,_index,_atlas!=null)
        {
            _renderHz=_renderHz, _renderPhase=_renderPhase, _spoonFrames=_spoonFrames,
            _brakeAtWalls=_brakeAtWalls, _boneMargin=_boneMargin
        };

    // Additional stress probe for cold stirring only. Leave the nominal
    // simulator, steering speed, portal activation and healing unchanged.
    internal BrewingSimulator WithBoneMargin(float hz,float phase,float margin)
    {
        if (!(margin>0 && margin<=.02f)) throw new ArgumentOutOfRangeException(nameof(margin));
        var other=WithSpoonFrames(hz,phase);
        other._boneMargin=margin;
        return other;
    }

    // Alternate schedule for the real spoon driver. One input is queued
    // per render frame. Several physics ticks can erase the path before
    // the next Update moves the indicator to the latest tween target.
    public BrewingSimulator WithSpoonFrames(float hz,float phase=0,bool brakeAtWalls=true)
    {
        var other=WithRenderCadence(hz,phase);
        other._spoonFrames=true;
        other._brakeAtWalls=brakeAtWalls;
        return other;
    }

    // Stress scenario. FixedUpdate advances the path but the health observer
    // can run once for several physics ticks. Keep the normal simulator and
    // each independent phase separate; do not mutate a shared replay instance.
    public BrewingSimulator WithRenderCadence(float hz,float phase=0)
    {
        if (!float.IsFinite(hz) || hz<=0 || !(phase>=0 && phase<1))
            throw new ArgumentOutOfRangeException(nameof(hz));
        return new BrewingSimulator(_map,_settings,_cancellation,_allowVortex,_index,useAtlas:false)
            { _renderHz=hz,_renderPhase=phase };
    }

    // Keep the frame input close to one native cold tick while crossing
    // a swamp or bone boundary. Elsewhere the normal spoon speed is unchanged.
    private const float Approach=.51f;
    private const float SwampApproach=.24f;
    private const float SwampTicks=.32f;
    private const float BoneApproach=.14f;
    private const float BoneTicks=.4f;
    public float SpoonScale(Point2 position,float angle,float dt)
    {
        if (dt<=0 || _settings.FixedDeltaTime<=0 || dt<=_settings.FixedDeltaTime*SwampTicks)
            return 1;
        var center=position+_settings.Offset.Rotate(angle);
        _index.Query(Bounds2.Segment(center,center).Expand(_settings.Radius+Approach+_settings.BoxSkin),
            _nearby);
        var cap=EdgeTicks(center,true);
        return Math.Min(1,cap*_settings.FixedDeltaTime/dt);
    }

    // A frame at either side of a mud boundary can erase a different
    // part of the path. Limit the queued distance a second time only
    // while the circle actually straddles a narrow band at the edge.
    private float EdgeTicks(Point2 center,bool walls)
    {
        bool nearSwamp=false,deepSwamp=false,nearWall=false,deepWall=false;
        bool close=false,inside=false,boneEdge=false,boneInterior=false;
        foreach (var zone in _nearby)
        {
            bool swamp=zone.Kind==ZoneKind.Swamp && _settings.SwampPathDeletion>0;
            if (!swamp && (!walls || zone.Kind!=ZoneKind.Strong)) continue;
            if (swamp ? deepSwamp : deepWall) continue;
            var radius=ContactRadius(zone);
            if (!zone.IntersectsCircle(center,radius+Approach)) continue;
            var deep=radius>Approach && zone.IntersectsCircle(center,radius-Approach);
            if (swamp)
            {
                nearSwamp=true;
                deepSwamp=deep;
                close|=zone.IntersectsCircle(center,radius+SwampApproach);
                inside|=radius>SwampApproach && zone.IntersectsCircle(center,radius-SwampApproach);
            }
            else
            {
                nearWall=true;
                deepWall=deep;
                if (_settings.InstantRegeneration)
                {
                    boneEdge|=zone.IntersectsCircle(center,radius+BoneApproach);
                    boneInterior|=radius>BoneApproach && zone.IntersectsCircle(center,radius-BoneApproach);
                }
            }
        }
        if (close && !inside) return SwampTicks;
        // A short gap resets damage only if the health observer sees
        // it. Keep the fast input in deep contact and in open ground.
        if (boneEdge && !boneInterior) return BoneTicks;
        return nearSwamp && !deepSwamp || nearWall && !deepWall ? 1 : float.PositiveInfinity;
    }

    // One cold stroke. Carry each collider's previous contact geometrically, not
    // by zone type: leaving one patch and entering another is not a Stay event.
    public StirResult StirPhysical(Point2 start, Polyline path, float angle, float health,
        Action? checkpoint = null, Action<float, Point2, float>? observe = null, float? arcPerTick = null, float? fixedDeltaTime = null)
        => StirPhysical(start, new Polyline.StrokeView(path), angle, health, checkpoint, observe, arcPerTick, fixedDeltaTime);

    internal StirResult StirPhysical(Point2 start, in Polyline.StrokeView path, float angle, float health,
        Action? checkpoint = null, Action<float, Point2, float>? observe = null, float? arcPerTick = null, float? fixedDeltaTime = null)
    {
        var tick = arcPerTick ?? (_settings.ColdStirArc > 0 ? _settings.ColdStirArc : ReferenceStirArc);
        if (!float.IsFinite(tick) || tick < .0001f) throw new ArgumentOutOfRangeException(nameof(arcPerTick));
        if (health <= 0) return new StirResult(false, start, health, health, "生命值已耗尽");
        // MoveUsingSpoonStirring enqueues input. DeleteSegmentsFromPath consumes
        // a fraction of that queue each FixedUpdate, including the coast after release.
        var dt = fixedDeltaTime ?? _settings.FixedDeltaTime;
        if (!float.IsFinite(dt) || dt <= 0) throw new ArgumentOutOfRangeException(nameof(fixedDeltaTime));
        var drain = Math.Min(1, dt / .05f);
        var queued = 0f;
        var offset = _settings.Offset.Rotate(angle);
        var deletion = _settings.SwampPathDeletion;
        var ratio = _settings.SwampSpeed / (1 - deletion);
        var ticksPerFrame=_spoonFrames ? 1/(_renderHz*dt) : 1;
        if (ticksPerFrame<=0 || !float.IsFinite(ticksPerFrame))
            throw new ArgumentOutOfRangeException(nameof(fixedDeltaTime));
        var maxStep = tick * Math.Max(1, ratio)*MathF.Ceiling(ticksPerFrame)*1.2f;
        if (ticksPerFrame<1) maxStep=Math.Max(maxStep,tick*Math.Max(1,ratio)*2);
        var guard = _settings.Radius + _settings.Clearance;
        var reach = _settings.Radius + Math.Max(_settings.Clearance, _settings.BoxSkin) + _boneMargin;
        var origin = path[0];
        var pos = start;
        var priorCenter = pos + offset;
        var lost = default(Point2);
        var cursor = 0f;
        int segment = 1;
        var minimum = health;
        var cache = default(Bounds2);
        var frame = 0;
        var active = ActiveZones.None;
        var pendingContacts=ActiveZones.None;
        var possible = ActiveZones.None;
        var nearbySwamp = false;
        var lastObserved=start;
        var fraction=_renderPhase;
        bool grouped=!_spoonFrames && _renderHz>0 && _renderHz*dt<1;
        while (cursor < path.Length)
        {
            if ((frame++ & 31) == 0)
            {
                _cancellation.ThrowIfCancellationRequested();
                checkpoint?.Invoke();
            }
            var center = pos + offset;
            if (frame == 1 || !cache.Contains(center))
            {
                cache = Bounds2.Segment(center, center).Expand(.5f);
                _index.Query(cache.Expand(reach + (_spoonFrames ? Math.Max(Approach,maxStep) : maxStep)), _nearby);

                // Trigger presence, not the number of overlapping shapes, affects
                // health. Keep testing each shape for Stay until its kind is seen.
                // Hard boundaries always require the full intersection pass.
                possible = ActiveZones.None;
                nearbySwamp = false;
                foreach (var shape in _nearby)
                    switch (shape.Kind)
                    {
                        case ZoneKind.Swamp: nearbySwamp = true; break;
                        case ZoneKind.Weak: possible |= ActiveZones.Weak; break;
                        case ZoneKind.Strong: possible |= ActiveZones.Strong; break;
                        case ZoneKind.Heal: possible |= ActiveZones.Heal; break;
                        default: possible = (ActiveZones)(-1); break;
                    }
            }

            int ticks=1;
            if (_spoonFrames)
            {
                fraction+=ticksPerFrame;
                ticks=(int)fraction;
                fraction-=ticks;
            }
            var swamp = false;
            if (nearbySwamp && deletion > 0 && cursor > 0)
                foreach (var zone in _nearby)
                {
                    if (zone.Kind != ZoneKind.Swamp) continue;
                    var radius = ContactRadius(zone);
                    if (!zone.IntersectsCircle(center, radius) || ticks<2 && !zone.IntersectsCircle(priorCenter, radius)) continue;
                    swamp = true;
                    SwampFrames++;
                    break;
                }
            var left = path.Length - cursor;
            var inputTicks=_spoonFrames ? Math.Min(ticksPerFrame,EdgeTicks(center,_brakeAtWalls)) : 1;
            queued = Math.Min(left, queued + tick*inputTicks * (swamp ? ratio : 1));
            // Above the physics frequency there can be Update calls with
            // no FixedUpdate. These enqueue input but cannot advance a path
            // or sample contact. Only the driver's final residue may flush.
            if (ticks==0 && (queued>.001f || left>.00101f))
            {
                if (fraction+ticksPerFrame==fraction)
                    throw new InvalidOperationException("render cadence cannot advance physics");
                continue;
            }
            var consumed=0f;
            for (int k=0;k<ticks && queued>.001f;k++)
            {
                var part=queued*drain;
                consumed+=part;
                queued-=part;
            }
            // The driver flushes the <=.001 residue via the native hint.
            if (consumed==0 || _spoonFrames && left-consumed<=.00101f && queued<=.001f)
            {
                consumed+=queued;
                queued=0;
            }
            var stop = consumed >= left ? path.Length : Math.Min(path.Length, cursor + consumed);
            if (!(stop > cursor)) return new StirResult(false, pos, health, minimum, "该帧搅拌无路径进展");
            var next = path.Advance(stop, ref segment);
            // Use the absolute path point outside swamps to avoid accumulating
            // rounding errors across thousands of additions.
            var rawTarget = start + (next - origin) - lost;
            var end = _settings.UseTriggerUpdates
                ? IndicatorUpdate.StirPosition(pos, rawTarget, swamp, deletion)
                : swamp ? pos + (rawTarget - pos) * (1 - deletion) : rawTarget;
            if (swamp) lost += rawTarget - end;
            var target = end + offset;
            if (!_map.Bounds.Contains(center, guard) || !_map.Bounds.Contains(target, guard))
                return new StirResult(false, pos, health, minimum, "地图边界");

            // With one fixed sample per Update, the next UpdateHealth sees the
            // displacement just committed here. Stay registers immediately. Exit
            // queues removal; the general collection can still see it this Update.
            var contacts = ActiveZones.None;
            _hits.Clear();
            var swept = Bounds2.Segment(center, target);
            foreach (var zone in _nearby)
            {
                if (contacts == possible && _settings.UseTriggerUpdates) break;
                if (zone.Kind == ZoneKind.Swamp) continue;
                var hard = zone.Kind == ZoneKind.ForcefieldEdge || zone.Kind == ZoneKind.Excluded;
                var r = hard ? guard : ContactRadius(zone);
                if (zone.Kind is ZoneKind.Weak or ZoneKind.Strong) r+=_boneMargin;
                if (!hard && _settings.UseTriggerUpdates)
                {
                    if (zone.Kind == ZoneKind.Strong && (contacts & ActiveZones.Strong) != 0 ||
                        zone.Kind == ZoneKind.Weak && (contacts & ActiveZones.Weak) != 0 ||
                        zone.Kind == ZoneKind.Heal && (contacts & ActiveZones.Heal) != 0) continue;
                    // Two fixed ticks at the same rendered position permit
                    // both Enter and Stay before health is observed.
                    if ((ticks>=2 || zone.IntersectsCircle(center, r)) && zone.IntersectsCircle(target, r))
                    {
                        if (zone.Kind == ZoneKind.Strong) contacts |= ActiveZones.Strong;
                        if (zone.Kind == ZoneKind.Weak) contacts |= ActiveZones.Weak;
                        if (zone.Kind == ZoneKind.Heal) contacts |= ActiveZones.Heal;
                    }
                    continue;
                }
                if (swept.Expand(r).Overlaps(zone.Bounds)) zone.Intersections(center, target, r, _hits);
            }
            var distance = pos.DistanceTo(end);
            var depletedAt = 1f;
            TravelResult motion;
            if (_settings.UseTriggerUpdates && _hits.Count == 0)
            {
                var flags = active | contacts;
                active = contacts;
                var sample=true;
                if (grouped)
                {
                    pendingContacts |= flags;
                    fraction+=_renderHz*dt;
                    if (fraction>=1 || stop>=path.Length)
                    {
                        fraction-=1;
                        flags=pendingContacts;
                        pendingContacts=ActiveZones.None;
                        distance=lastObserved.DistanceTo(end);
                        lastObserved=end;
                    }
                    else
                    {
                        // No health update at this tick. In particular a short
                        // clear interval cannot reset health between two zones.
                        sample=false;
                    }
                }
                if (sample && (flags & ActiveZones.Strong) != 0) StrongIntervals++;
                var hp = !sample ? health :
                    IndicatorUpdate.Health(_settings, health, distance, flags);
                motion = new TravelResult(hp > 0, hp, Math.Min(health, hp),
                    hp > 0 ? "" : "\u5371\u9669\u533a\u751f\u547d\u503c\u4e0d\u8db3");
            }
            else if (_hits.Count == 0) motion = MoveContactFree(distance, health);
            else
            {
                _cuts.Clear();
                _cuts.Add(0);
                _cuts.Add(1);
                motion = IntegrateHits(health, distance, out depletedAt);
            }
            // Stop at the first zero crossing within a subinterval. Do not
            // attribute the rest of this tick to a bottle that already died.
            if (!motion.Success && motion.Health <= 0)
            {
                end = pos + (end - pos) * depletedAt;
                observe?.Invoke(cursor + (stop - cursor) * depletedAt, end, 0);
                return new StirResult(false, end, 0, 0, motion.Reason);
            }
            minimum = Math.Min(minimum, motion.Minimum);
            health = motion.Health;
            observe?.Invoke(stop, end, health);
            if (!motion.Success) return new StirResult(false, end, health, minimum, motion.Reason);
            priorCenter = center;
            pos = end;
            cursor = stop;
        }
        return new StirResult(true, pos, health, minimum);
    }

    private float ContactRadius(ZoneShape zone) => _settings.Radius +
        (zone.Shape == 1 && zone.Radius == 0 ? _settings.BoxSkin : 0);
}
