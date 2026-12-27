using System;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // A purchased curve can meet a waypoint partway through one of its
        // links. The remaining displacement after the cut depends on that
        // same parameter. Solving for the tip alone loses this constraint.
        internal sealed partial class CoupledStroke
        {
            private readonly WorldSnapshot _world;
            private readonly Stop _start;
            private readonly bool _rotate;
            private readonly VortexDefinition? _gate;
            private readonly int _split;
            private readonly Point2 _aim;
            private readonly Material[] _links;
            private readonly float[] _controls;

            // g[0..n), cut as a fraction of the split link, radial draw,
            // signed salt turns after each purchase. A split of -1 cuts
            // an existing tail before the first new link.
            internal CoupledStroke(SearchRequest request, Stop start, Material[] links, float[] grind,
                int split, float cut, VortexDefinition? gate, Point2 aim)
            {
                _world=request.World;
                _rotate=request.RotatePathOnPour;
                _start=start;
                _links=links;
                _split=split;
                _gate=gate;
                _aim=aim;
                _controls=new float[2*links.Length+2];
                grind.CopyTo(_controls,0);
                _controls[links.Length]=cut;
            }

            internal float Draw => _controls[_links.Length+1];
            internal void SetDraw(float fraction) => _controls[_links.Length+1]=fraction;
            internal void SetTurn(int i,float degrees) => _controls[_links.Length+2+i]=degrees;
            internal float TurnAt(int i) => _controls[_links.Length+2+i];
            internal void CopyTo(float[] grind,float[] turns)
            {
                Array.Copy(_controls,grind,grind.Length);
                Array.Copy(_controls,grind.Length+2,turns,0,turns.Length);
            }

            internal readonly struct Residual
            {
                internal readonly Point2 Entrance, Tip;
                internal readonly float Clearance;
                internal Residual(Point2 entrance,Point2 tip,float clearance=0)
                { Entrance=entrance; Tip=tip; Clearance=clearance; }
                internal float Dot(Residual other) =>
                    Point2.Dot(Entrance,other.Entrance)+Point2.Dot(Tip,other.Tip)+Clearance*other.Clearance;
                internal float Norm2 => Dot(this);
                internal Residual Add(Residual v,float scale) =>
                    new Residual(Entrance+v.Entrance*scale,Tip+v.Tip*scale,Clearance+v.Clearance*scale);
            }

            // Forecast only. Health, collision, snapping, rounded grains and
            // the actual length of the reconstructed arc are checked later.
            internal Residual Forecast(out float arc)
            {
                int n=_links.Length;
                float cut=_controls[n], heading=0;
                Point2 total=default, prefix=default, sample=default;
                arc=0;
                for (int i=n-1;i>=0;--i)
                {
                    heading+=TurnAt(i);
                    var (path,length)=_links[i].Profile.PrefixAt(_controls[i]);
                    var tip=path.AtDistance(length);
                    total+=heading==0 ? tip : tip.Rotate(heading);
                    if (_guarded && i<=_link)
                        sample+=(i==_link ? path.AtDistance(Math.Min(length,_arc)) : tip).Rotate(heading);
                    if (i>_split) continue;
                    float distance=i==_split ? length*cut : length;
                    var part=i==_split ? path.AtDistance(distance) : tip;
                    prefix+=heading==0 ? part : part.Rotate(heading);
                    arc+=distance;
                }
                if (_start.Tail is {} paid)
                {
                    total+=paid.End.Rotate(heading);
                    if (_guarded) sample+=(_link<0 ? paid.AtDistance(_arc) : paid.End).Rotate(heading);
                    float distance=_split<0 ? cut*paid.Length : paid.Length;
                    prefix+=paid.AtDistance(distance).Rotate(heading);
                    arc+=distance;
                }
                var at=_start.At+prefix;
                var angle=_start.Angle+heading;
                Point2 error=default;
                if (_gate!=null)
                {
                    error=at+_world.Physics.Offset.Rotate(angle)-_gate.ColliderCenter;
                    // Once inside the safe part of the disk, the cut may
                    // slide freely to correct the exit without extra salt.
                    float d=error.Length;
                    float margin=Math.Max(0,_gate.ColliderRadius+_world.Physics.Radius-.22f);
                    error=d>margin ? error*((d-margin)/d) : default;
                    at=_gate.ExitCenter;
                }
                var pulled=at+(_world.BasePosition-at)*Draw;
                var tail=total-prefix;
                float turn=_rotate && Draw>0 ? BrewingSimulator.PourRotation(at,pulled,
                    _world.BasePosition,angle,_world.BaseAngle,_world.PourDegreesPerUnit) : 0;
                if (turn!=0) tail=tail.Rotate(turn);
                float clearance=0;
                if (_guarded)
                {
                    var probe=_afterCut ? pulled+(sample-prefix).Rotate(turn) : _start.At+sample;
                    clearance=Math.Max(0,Point2.Dot(_normal,_safe-probe));
                }
                return new Residual(error,pulled+tail-_aim,clearance);
            }

            // Bounded damped least squares with an active set. Each column
            // predicts both misses. Try the free controls first, then open
            // only the paid turn with the greatest remaining leverage. A
            // turn on the last throw is a single rotation of the whole queue.
            internal Residual Fit(float low,float high,Func<bool> expired,bool fixedTurns=false)
            {
                int n=_links.Length, m=_controls.Length;
                Span<Residual> jacobian=stackalloc Residual[m];
                Span<float> delta=stackalloc float[m];
                Span<float> original=stackalloc float[m];
                Span<float> scales=stackalloc float[m];
                Span<float> lo=stackalloc float[m], hi=stackalloc float[m];
                for (int i=0;i<m;i++)
                {
                    scales[i]=i<n ? .18f : i==n ? .22f : i==n+1 ? .08f : 12;
                    lo[i]=i<=n+1 ? 0 : low;
                    hi[i]=i<=n+1 ? 1 : high;
                    if (fixedTurns && i>n+1) lo[i]=hi[i]=_controls[i];
                }
                var residual=Forecast(out _);
                bool allowTurn=false;
                for (int iteration=0;iteration<16 && residual.Norm2>.0004f && !expired();iteration++)
                {
                    _controls.AsSpan().CopyTo(original);
                    delta.Clear();
                    bool paid=allowTurn || iteration>=4;
                    for (int i=0;i<m;i++)
                    {
                        jacobian[i]=default;
                        if (hi[i]<=lo[i] || i>n+1 && !paid) continue;
                        float h=.015f*scales[i];
                        float a=Math.Max(lo[i], original[i]-h), b=Math.Min(hi[i],original[i]+h);
                        _controls[i]=a;
                        var left=Forecast(out _);
                        _controls[i]=b;
                        var right=Forecast(out _);
                        _controls[i]=original[i];
                        jacobian[i]=default(Residual).Add(right.Add(left,-1),scales[i]/(b-a));
                    }
                    var rest=residual;
                    // Orthogonalize against the currently affordable controls.
                    // Coordinate descent handles bounds at 0 or full grind.
                    int variable=-1;
                    for (int sweep=0;sweep<4;sweep++)
                    {
                        int hire=-1;
                        float gain=.0001f, step=0;
                        for (int i=0;i<m;i++)
                        {
                            var v=jacobian[i];
                            if (v.Norm2<1e-9f) continue;
                            float x=delta[i];
                            float grad=v.Dot(rest)+.012f*x;
                            float d=Math.Clamp(x-grad/(v.Norm2+.012f),
                                Math.Max(-1,(lo[i]-original[i])/scales[i]),
                                Math.Min(1,(hi[i]-original[i])/scales[i]))-x;
                            if (i>n+1 && original[i]==0 && variable!=i)
                            {
                                if (variable>=0 || sweep!=1) continue;
                                float score=-d*(2*grad+d*v.Norm2)-.008f*Math.Abs(d);
                                if (score>gain) { hire=i; gain=score; step=d; }
                                continue;
                            }
                            delta[i]+=d;
                            rest=rest.Add(v,d);
                        }
                        if (hire>=0)
                        {
                            variable=hire;
                            delta[hire]=step;
                            rest=rest.Add(jacobian[hire],step);
                        }
                    }
                    bool changed=false;
                    for (float t=1;t>=.125f;t*=.5f)
                    {
                        for (int i=0;i<m;i++)
                            _controls[i]=Math.Clamp(original[i]+t*delta[i]*scales[i],lo[i],hi[i]);
                        var next=Forecast(out _);
                        if (next.Norm2>=residual.Norm2-.000001f) continue;
                        changed=true;
                        residual=next;
                        break;
                    }
                    if (changed) continue;
                    original.CopyTo(_controls);
                    if (paid || low==high || fixedTurns) break;
                    allowTurn=true;
                }
                return residual;
            }
        }
    }
}
