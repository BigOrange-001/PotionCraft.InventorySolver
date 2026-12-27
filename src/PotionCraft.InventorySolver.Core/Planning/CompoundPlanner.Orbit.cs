using System;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // Trace the desired orbit backwards to the line on which the pot
        // can be pulled. In ray coordinates (x,b) about the spiral center,
        // the phase after spinning down to radius R is
        // atan2(b,x) - (sqrt(x*x+b*b)-R)/k. Its only stationary point
        // satisfies x*sqrt(x*x+b*b) = -b*k. Split there and at r=R,
        // then solve every winding on each monotone interval.
        internal static bool InverseOrbit(VortexSettings settings,VortexDefinition gate,
            Point2 start,Point2 home,Point2 offset,float radius,Point2 aim,
            Func<float,float,bool> accept)
        {
            var line=home-start;
            var length=line.Length;
            var delta=aim-gate.EntryCenter;
            double r=delta.Length, k=settings.SpiralStep/(2*Math.PI);
            if (settings.SpiralThetaPower!=1 || k<.00001 || r<=.125 || length<=.02f || radius<=0)
                return false;
            var unit=line/length;
            var collider=gate.ColliderCenter-offset-start;
            var side=Point2.Cross(unit,collider);
            if (Math.Abs(side)>=radius) return false;
            double half=Math.Sqrt(radius*radius-side*side);
            double center=Point2.Dot(unit,collider);
            var from=start-gate.EntryCenter;
            double origin=Point2.Dot(unit,from),b=Point2.Cross(unit,from);
            double lo=origin+Math.Max(.015,center-half), hi=origin+Math.Min(length,center+half);
            if (lo>=hi) return false;
            double angle=Math.Atan2(Point2.Cross(unit,delta),Point2.Dot(unit,delta));
            double b2=b*b;
            double critical=b==0 ? 0 : -b*k/Math.Sqrt(.5*(b2+Math.Sqrt(b2*b2+4*b2*k*k)));
            double Phase(double x) => Math.Atan2(b,x)-(Math.Sqrt(x*x+b2)-r)/k-angle;
            bool Interval(double a,double z)
            {
                if (z<=a) return false;
                var fa=Phase(a);
                var fz=Phase(z);
                const double tau=2*Math.PI;
                for (var i=Math.Ceiling(Math.Min(fa,fz)/tau);i<=Math.Floor(Math.Max(fa,fz)/tau);i++)
                {
                    var left=a;
                    var right=z;
                    for (int j=0;j<21;j++)
                    {
                        var mid=.5*(left+right);
                        if ((Phase(mid)<i*tau)==(fa<fz)) left=mid;
                        else right=mid;
                    }
                    double x=.5*(left+right);
                    float water=(float)(x-origin);
                    float theta=(float)((Math.Sqrt(x*x+b2)-r)/k);
                    if (theta<=0 || !ReachabilitySearch.PredictArc(settings,start+unit*water,gate,theta,
                        out var end,out var distance) || end.DistanceTo(aim)>.01f) continue;
                    if (accept(water,distance)) return true;
                }
                return false;
            }
            bool Band(double a,double z) =>
                Interval(a,Math.Min(z,critical)) || Interval(Math.Max(a,critical),z);
            if (r*r<=b2) return Band(lo,hi);
            double excluded=Math.Sqrt(r*r-b2);
            return Band(lo,Math.Min(hi,-excluded)) || Band(Math.Max(lo,excluded),hi);
        }

        private sealed partial class LegSearch
        {

            // Translate the target back by each possible stopping point on
            // the next stroke. Its intersection with the outward water ray
            // is the required position *before* that stroke. Work inward
            // from that position, then check all motions in forward order.
            private void AimFromOrbit(Stop p,VortexDefinition g,Point2 target,float rim,
                double ceiling,Func<Stop,bool> accept)
            {
                if (Math.Abs(TierRules.DeltaAngle(p.Angle,_world.BaseAngle))>.0005f) return;
                var offset=_world.Physics.Offset.Rotate(p.Angle);
                var hub=g.EntryCenter;
                float radius=g.ColliderRadius+_world.Physics.Radius-.125f;
                var extent=radius+(g.ColliderCenter-offset-hub).Length;
                float gap=_tour.Gap(hub,target)-rim-extent;
                if (radius<.15f || gap>Math.Max(p.Tail?.Length??0,_tour._reach)) return;
                if (TryStroke(null)) return;
                if (p.Tail!=null || p.Count>=_tour._options.MaxIngredients) return;
                foreach (var herb in _tour._ordinary)
                {
                    if (_expired() || herb.Item.BasePrice>=ceiling-p.Cost || herb.Item.BasePrice>18) break;
                    if (herb.Reach>=gap && p.Available(herb) && TryStroke(herb)) break;
                }
                bool TryStroke(Material? item)
                {
                    var shape=item?.Profile.Full??p.Tail;
                    var best=float.MaxValue;
                    var want=default(Point2);
                    float cursor=0,draw=0;
                    void Test(float at,Point2 shift)
                    {
                        var placed=hub+shift;
                        var dir=_tour.ClosestPour(placed,target)-target;
                        if (dir.Length<.001f) dir=placed-target;
                        var aim=target;
                        if (rim>0 && dir.Length>.0001f) aim+=dir*(rim/dir.Length);
                        var axis=aim-_home;
                        if (axis.Length<.01f) return;
                        axis/=axis.Length;
                        float cut=Math.Max(0,Point2.Dot(placed-aim,axis));
                        var start=aim+axis*cut-shift;
                        var distance=start.DistanceTo(hub);
                        if (distance<.32f)
                        {
                            // Near the center an arc may trigger a jump.
                            // Move the witness farther out on the same ray.
                            float a=Point2.Dot(start-hub,axis);
                            float extra=MathF.Sqrt(Math.Max(0,a*a+.36f*.36f-distance*distance))-a;
                            start+=axis*extra;
                            cut+=extra;
                            distance=start.DistanceTo(hub);
                        }
                        if (distance>=extent || distance>=best) return;
                        best=distance; cursor=at; draw=cut; want=start;
                    }
                    if (item==null) Test(0,default);
                    if (shape!=null)
                    {
                        for (int i=1;i<shape.Points.Count;i++)
                        {
                            float at=shape.ArcAt(i);
                            if (at>=.04f) Test(at,shape.Points[i]);
                        }
                    }
                    if (best==float.MaxValue || cursor==0 && item!=null || _expired()) return false;
                    bool From(Stop origin)
                    {
                        return InverseOrbit(_world.Physics.Vortex,g,origin.At,_home,offset,radius,want,(water,spin)=>
                        {
                            if (_expired()) return false;
                            var ray=_home-origin.At;
                            var dipped=Pour(origin,origin.At+ray*(water/ray.Length));
                            if (dipped==null || Arc(dipped,g,spin) is not {} turned) return false;
                            Stop? finish=turned;
                            if (cursor>0) finish=Travel(turned,item,stop:cursor);
                            if (finish==null) return false;
                            if (draw>.01f)
                            {
                                var back=_home-finish.At;
                                if (draw>=back.Length) return false;
                                finish=Pour(finish,finish.At+back*(draw/back.Length));
                            }
                            if (finish==null || !accept(finish)) return false;
                            return true;
                        });
                    }
                    if (From(p)) return true;
                    if (_sim.TouchingVortex(p.At,p.Angle,0)!=g) return false;
                    float angle=(1+_seed%11)*MathF.PI/6;
                    return ReachabilitySearch.PredictArc(_world.Physics.Vortex,p.At,g,angle,out _,out float distance) &&
                        Arc(p,g,distance) is {} alternate && From(alternate);
                }
            }

            // A valid jump does not exhaust the free moves at the entrance.
            // Search a spiral, the chord made by a radial draw, and the
            // spiral starting from that draw as one control. Only simulate
            // the selected controls. Every cycle must improve the end state.
            private void Orbit(Stop start,VortexDefinition g,Point2 target,
                Func<Point2,double> price,Action<Stop> offer)
            {
                var settings=_world.Physics.Vortex;
                float radius=g.ColliderRadius+_world.Physics.Radius-.125f;
                if (radius<.12f) return;
                double Value(Point2 p,Point2 rest)
                {
                    var at=p+rest;
                    // Smooth ties inside a cell using the projected endpoint.
                    var basePrice=price(at);
                    if (!double.IsFinite(basePrice)) basePrice=2*_tour.Gap(at,target);
                    return basePrice+.24*_tour.Gap(at,target);
                }
                var s=start;
                while (!_expired())
                {
                    var rest=s.Tail?.End??default;
                    var offset=_world.Physics.Offset.Rotate(s.Angle);
                    double before=Value(s.At,rest), best=before-.045;
                    float spin=0, pull=0, again=0;
                    for (int i=0;i<=16;i++)
                    {
                        Point2 at=s.At;
                        float first=0;
                        if (i>0 && !ReachabilitySearch.PredictArc(settings,s.At,g,i*MathF.PI/8,out at,out first)) break;
                        var ray=_home-at;
                        float len=ray.Length;
                        if (len<.02f) continue;
                        var u=ray/len;
                        var center=g.ColliderCenter-offset-at;
                        float side=Point2.Cross(u,center);
                        if (Math.Abs(side)>=radius) continue;
                        float half=MathF.Sqrt(radius*radius-side*side);
                        float mid=Point2.Dot(u,center);
                        float far=Math.Min(len,mid+half);
                        float near=Math.Max(0,mid-half);
                        if (far<=near) continue;
                        // Include the pull that aligns the remaining stroke
                        // with the target, even if it lies between both rims.
                        float projection=Math.Clamp(Point2.Dot(target-at-rest,u),near,far);
                        for (int j=0;j<4;j++)
                        {
                            float water=j switch { 0=>0,1=>far,2=>projection,_=>(far+near)*.5f };
                            if (j>0 && water<.04f) continue;
                            var pivot=at+u*water;
                            float angle=water>0 ? BrewingSimulator.PourRotation(at,pivot,_home,s.Angle,
                                _world.BaseAngle,_world.PourDegreesPerUnit) : 0;
                            var tail=_tour._request.RotatePathOnPour ? rest.Rotate(angle) : rest;
                            for (int k=0;k<=(j==0?0:12);k++)
                            {
                                var end=pivot;
                                float second=0;
                                if (k>0 && !ReachabilitySearch.PredictArc(settings,pivot,g,k*MathF.PI/6,out end,out second)) break;
                                double value=Value(end,tail);
                                if (value>=best) continue;
                                spin=first; pull=water; again=second; best=value;
                            }
                        }
                    }
                    if (spin+pull+again<=0 || _expired()) return;
                    var moved=spin>0 ? Arc(s,g,spin) : s;
                    if (moved==null) return;
                    if (spin>0) offer(moved);
                    if (pull<=0) return;
                    var line=_home-moved.At;
                    if (line.Length<.02f) return;
                    moved=Pour(moved,moved.At+line*(Math.Min(pull,line.Length)/line.Length));
                    if (moved==null) return;
                    offer(moved);
                    if (_sim.TouchingVortex(moved.At,moved.Angle,0)!=g) return;
                    if (again>0)
                    {
                        moved=Arc(moved,g,again);
                        if (moved==null) return;
                        offer(moved);
                    }
                    if (Value(moved.At,moved.Tail?.End??default)>=before-.04 ||
                        _sim.TouchingVortex(moved.At,moved.Angle,0)!=g) return;
                    s=moved;
                }
            }
        }
    }
}
