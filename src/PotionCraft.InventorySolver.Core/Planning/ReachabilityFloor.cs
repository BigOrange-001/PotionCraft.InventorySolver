using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Relax walls, angles and inventory counts, but do not give away the rest
// of the map on first contact with a vortex. All lengths are in map units.
internal sealed class ReachabilityFloor
{
    private readonly Point2 _origin, _target;
    private readonly float _radius;
    private readonly Gate[] _gates;
    private readonly float _baseAngle, _needed;
    private readonly double _rotationRate;

    // A pour can only reduce displacement from the base angle. Even when
    // every such turn is free, a larger target displacement requires salt.
    // Bound the entire allowed power curve, including non-monotone keys.
    private static float MaxOffset(CurveModel curve, float end, float otherPeak)
    {
        float lo=0, hi=end;
        for (int i=0;i<16;i++)
        {
            float mid=(lo+hi)*.5f;
            if (curve.ValueRange(mid,end).Maximum + otherPeak >= .99999f) lo=mid;
            else hi=mid;
        }
        return hi;
    }

    internal double RotationCost(float angle) => _rotationRate *
        Math.Max(0,_needed-Math.Abs(TierRules.DeltaAngle(_baseAngle,angle)));

    private readonly double _rate, _cheapest, _reach;

    private sealed class Gate
    {
        internal readonly Point2 Center, Exit;
        internal readonly float Radius;
        internal float Remaining;
        internal bool Done;
        internal Gate(VortexDefinition v, float reach)
        {
            Center = v.EntryCenter;
            Exit = v.ExitCenter;
            Radius = v.ColliderRadius + reach + Center.DistanceTo(v.ColliderCenter) + .025f;
        }
    }

    // Between two free moves, every paid displacement is multiplied by
    // some factor in [0,1] by later pours. The endpoint belongs to the
    // origin-to-start segment thickened by the sum of paid arc lengths.
    internal static float Gap(Point2 from, Point2 to)
    {
        float t = Math.Clamp(Point2.Dot(to, from) / Math.Max(1e-12f, Point2.Dot(from, from)), 0, 1);
        return (from * t).DistanceTo(to);
    }

    internal ReachabilityFloor(SearchRequest request, IEnumerable<(double price, float length)> offers, bool requireTierThree = false)
    {
        var world = request.World;
        _origin = world.BasePosition;
        _target = request.Target.Position;
        _radius = request.ContactRadius + world.Physics.Offset.Length + .04f;
        _gates = Array.Empty<Gate>();
        var tiers=world.Tiers;
        if (requireTierThree && request.Compound==null &&
            tiers.Angle.PreWrap is not (2 or 4) && tiers.Angle.PostWrap is not (2 or 4) &&
            tiers.Distance.PreWrap is not (2 or 4) && tiers.Distance.PostWrap is not (2 or 4))
        {
            float bestAngle=tiers.Angle.ValueRange(0,180).Maximum;
            float bestDistance=tiers.Distance.ValueRange(0,_radius).Maximum;
            _radius=Math.Min(_radius,MaxOffset(tiers.Distance,_radius,bestAngle)+.04f);
            _baseAngle=world.BaseAngle;
            _needed=Math.Abs(TierRules.DeltaAngle(_baseAngle,request.Target.Rotation))
                -MaxOffset(tiers.Angle,180,bestDistance)-.05f;
            double minimum=double.PositiveInfinity;
            var salts=world.Salts;
            foreach (var item in request.Snapshot.Inventory)
            {
                float delta=item.Id==salts.SunId ? salts.SunDeltaDegrees :
                    item.Id==salts.MoonId ? salts.MoonDeltaDegrees : 0;
                if (delta==0 || item.Count<=0) continue;
                if (!item.PriceKnown || !(item.BasePrice>0)) { minimum=0; break; }
                minimum=Math.Min(minimum,item.BasePrice/Math.Abs(delta));
            }
            if (double.IsFinite(minimum)) _rotationRate=minimum;
        }
        double reach = 0, cheapest = double.PositiveInfinity, rate = double.PositiveInfinity;
        foreach (var (price,length) in offers)
        {
            if (!(price > 0) || !double.IsFinite(price) || !float.IsFinite(length)) return;
            double travel = length * 1.001 + .02;
            reach = Math.Max(reach, travel);
            cheapest = Math.Min(cheapest, price);
            rate = Math.Min(rate, price / travel);
        }
        if (reach <= 0) return;
        if (request.AllowVortex && world.Map.Vortexes.Count != 0)
        {
            // Contraction is required for the enclosing disk. Unrecognised
            // motion laws get no bound rather than an unsafe exclusion.
            if (world.Physics.Vortex.SpiralThetaPower != 1 || world.Physics.Vortex.SpiralStep <= 0) return;
            _gates = world.Map.Vortexes.Select(v => new Gate(v,
                world.Physics.Radius + world.Physics.Offset.Length)).ToArray();
            // Every contact grants a free choice of any point in the entry
            // disk or the exit. Reverse Dijkstra also covers cycles and chains.
            float Leave(Gate g, Point2 target, float radius) => Math.Max(0,
                Math.Min(Gap(g.Center - _origin, target - _origin) - g.Radius,
                    Gap(g.Exit - _origin, target - _origin) - .025f) - radius);
            foreach (var g in _gates) g.Remaining = Leave(g, _target, _radius);
            for (int k = 0; k < _gates.Length; k++)
            {
                Gate? next = null;
                foreach (var g in _gates)
                    if (!g.Done && (next == null || g.Remaining < next.Remaining)) next = g;
                if (next == null) return;
                next.Done = true;
                foreach (var g in _gates)
                    if (!g.Done && g.Remaining > next.Remaining)
                        g.Remaining = Math.Min(g.Remaining, Leave(g, next.Center, next.Radius) + next.Remaining);
            }
            Array.Sort(_gates, (a,b) => a.Remaining.CompareTo(b.Remaining));
        }
        _reach = reach;
        _rate = rate;
        _cheapest = cheapest;
    }

    internal (int Pieces, double Gold) From(Point2 position, float paidTail = 0)
    {
        if (_reach <= 0) return default;
        var p = position - _origin;
        float remaining = Gap(p, _target - _origin) - _radius;
        foreach (var g in _gates)
        {
            if (g.Remaining >= remaining) break;
            float arrival = Math.Max(0, Gap(p, g.Center - _origin) - g.Radius);
            remaining = Math.Min(remaining, arrival + g.Remaining);
        }
        // A single stroke can cross several gates. Subtract its full unspent
        // length and round the combined lower bound only once.
        remaining -= paidTail * 1.001f + .02f;
        if (!(remaining > 0) || remaining > _reach * SharedParetoPool.MaxCount) return default;
        int pieces = (int)Math.Ceiling(remaining / _reach);
        return (pieces, Math.Max(pieces * _cheapest, remaining * _rate));
    }
}
