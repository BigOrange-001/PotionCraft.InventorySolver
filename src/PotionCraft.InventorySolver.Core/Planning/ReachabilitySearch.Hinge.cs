using System;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // For fixed salt, the endpoint is P + (I-R)D(s) + RD(t), s < t.
    // Interval disks bound each term by its midpoint and its contour length.
    // At a leaf both parameters are linear. No grid of possible pivots.
    internal static bool Hinges(Polyline path, Point2 offset, float degrees, Func<float,float,bool> visit)
    {
        var unit = new Point2(1,0).Rotate(degrees);
        var scale = (new Point2(1,0)-unit).Length;
        Point2 Turn(Point2 p) => new(p.X*unit.X-p.Y*unit.Y,p.X*unit.Y+p.Y*unit.X);
        Point2 Left(Point2 p) => p-Turn(p);
        var pts = path.Points;
        bool Pair(int a, int b, int c, int d)
        {
            if (a >= d) return false;
            var first = path.ArcAt(a);
            var last = path.ArcAt(d);
            var left = path.ArcAt(b)-first;
            var right = last-path.ArcAt(c);
            var mid = (a+b)/2;
            var second = (c+d)/2;
            var r1 = Math.Max(path.ArcAt(mid)-first,path.ArcAt(b)-path.ArcAt(mid))*scale;
            var r2 = Math.Max(path.ArcAt(second)-path.ArcAt(c),last-path.ArcAt(second));
            var gap = offset - Left(pts[mid]) - Turn(pts[second]);
            var radius = r1+r2+.0001f;
            if (Point2.Dot(gap,gap) > radius*radius) return false;
            if (b-a>1 && (r1>=r2 || d-c==1))
                return Pair(a,mid,c,d) || Pair(mid,b,c,d);
            if (d-c>1) return Pair(a,b,second,d) || Pair(a,b,c,second);
            var x=Left(pts[b]-pts[a]);
            var y=Turn(pts[d]-pts[c]);
            var det=Point2.Cross(x,y);
            if (Math.Abs(det)<1e-10f) return false;
            var u=Point2.Cross(gap,y)/det;
            var v=Point2.Cross(x,gap)/det;
            if (u<0 || u>1 || v<0 || v>1) return false;
            var s=first+left*u;
            var t=last-right*(1-v);
            return s>.004f && s+.008f<t && visit(s,t);
        }
        return pts.Count>1 && scale > 1e-5f && Pair(0,pts.Count-1,0,pts.Count-1);
    }

    private void TurnInPlace(Prefix node, Material m, bool full)
    {
        if (_order.ForbidsSalts || !_request.AllowRotationSalts || m.Path.Definition.IsTeleportation ||
            !CanAdd(node.Used,m,node.Cost) || !_order.TerminalMaterialsSatisfied(node.Used.Add(m.Id))) return;
        var path = m.Path.Full;
        var delta = _target - node.Position;
        if (delta.Length > path.Length+.0001f) return;
        var pool = _lane.Shared.Pool!;
        var depth = node.Depth+1;
        var salts = _world.Salts;
        var total = node.Cost+m.Price;
        var aim = TierRules.DeltaAngle(node.Angle, _request.Target.Rotation);
        foreach (var salt in _request.Snapshot.Inventory)
        {
            var unit = salt.Id==salts.SunId ? salts.SunDeltaDegrees : salt.Id==salts.MoonId ? salts.MoonDeltaDegrees : 0;
            if (Math.Abs(unit)<1e-5f || salt.Count<=0) continue;
            var limit=Math.Min(salt.Count,(int)Math.Ceiling(180/Math.Abs(unit)));
            var attempts=0;
            for (int n=1; n<=limit; n+=full ? n<45 ? 1 : n<150 ? 3 : 9 : 4)
            {
                if (!WorthTrying(depth,total+salt.BasePrice*n,pool)) break;
                var rotation=n*unit;
                if (!full && (n>21 && Math.Abs(aim-rotation)>13 || attempts>=9)) continue;
                Check();
                attempts++;
                var trials=0;
                Hinges(path,delta,rotation,(s,t) =>
                {
                    if (++trials>4) return true;
                    var a=node.Position+path.AtDistance(s);
                    var angle=node.Angle+rotation;
                    var end=a+(path.AtDistance(t)-path.AtDistance(s)).Rotate(rotation);
                    var finish=t>=path.Length-.008f;
                    var steps=Append(node.Steps,
                        new RecipeStep(m.Id,m.Path.Definition.Name,finish ? m.Path.GrindAtArc(t) : 1,
                            "搅至转折点",a,expectedAngle:node.Angle,travelDistance:s,stirToEnd:false),
                        new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",a,RecipeAction.Salt,angle,amount:n),
                        new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅至药效中心",end,RecipeAction.Stir,angle,t-s,finish));
                    if (!Finish(steps,end,angle)) return false;
                    Publish();
                    return true;
                });
            }
        }
    }
}

