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
    internal static bool Hinges(Polyline path, Point2 offset, float degrees, Func<float,float,bool> visit,float retained=1)
    {
        var unit = new Point2(1,0).Rotate(degrees);
        // Retaining a fraction h of the radius before turning generalises
        // the first term to (hI-R)D(s). This is a similarity transform,
        // so its interval bound is still exact up to the arc-length bound.
        var scale = (new Point2(retained,0)-unit).Length;
        Point2 Turn(Point2 p) => new(p.X*unit.X-p.Y*unit.Y,p.X*unit.Y+p.Y*unit.X);
        Point2 Left(Point2 p) => p*retained-Turn(p);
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
            if (aim*unit>0 && limit>=2 && Math.Abs(aim)>2f)
                SplitTurn(node,m,salt,unit,Math.Min(limit,(int)Math.Round(aim/unit)),full);
            if (full && aim*unit>0 && Math.Abs(aim)>3 && Math.Abs(TierRules.DeltaAngle(node.Angle,_world.BaseAngle))<1e-5f)
                PullAndTurn(node,m,salt,unit,Math.Min(limit,(int)Math.Round(aim/unit)));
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

    // Spend part of the required rotation as the bottle leaves an
    // intermediate pour. A complete return to the centre is allowed too.
    private void PullAndTurn(Prefix node,Material m,InventoryEntry salt,float unit,int limit)
    {
        var path=m.Path.Full;
        var origin=_world.BasePosition;
        var offset=node.Position-origin;
        var error=TierRules.DeltaAngle(node.Angle,_request.Target.Rotation);
        var pool=_lane.Shared.Pool!;
        var price=node.Cost+m.Price;
        int lo=0,hi=limit;
        if (hi==0) return;
        while (lo+1<hi)
        {
            int mid=(lo+hi)/2;
            if (_world.Tiers.RawPower(.0005f,error-mid*unit)>=1) hi=mid;
            else lo=mid;
        }
        for (int part=0;part<14;part++)
        {
            int n=part<4 ? hi+part : (int)Math.Round(hi*(part-3)/11d);
            if (n<1 || n>limit || !WorthTrying(node.Depth+1,price+n*salt.BasePrice,pool)) continue;
            var angle=node.Angle+n*unit;
            for (int k=0;k<10;k++)
            {
                Check();
                var h=k*.1f;
                var need=_target-origin-offset*h;
                if (need.Length>path.Length+.0001f) continue;
                int attempts=0;
                bool done=false;
                Hinges(path,need,n*unit,(s,t)=>
                {
                    if (++attempts>4) return true;
                    var at=node.Position+path.AtDistance(s);
                    var pulled=origin+(at-origin)*h;
                    var water=at.DistanceTo(pulled);
                    if (water<.01f) return false;
                    var end=pulled+(path.AtDistance(t)-path.AtDistance(s)).Rotate(n*unit);
                    var steps=Append(node.Steps,
                        new RecipeStep(m.Id,m.Path.Definition.Name,1,"搅至加水点",at,
                            expectedAngle:node.Angle,travelDistance:s,stirToEnd:false),
                        new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒至标记处",pulled,
                            RecipeAction.Pour,node.Angle,water),
                        new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",pulled,RecipeAction.Salt,angle,amount:n),
                        new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅至药效中心",end,RecipeAction.Stir,angle,
                            t-s,t>=path.Length-.0001f));
                    if (!Finish(steps,end,angle)) return false;
                    Publish();
                    done=true;
                    return true;
                },h);
                if (done) return;
            }
        }
    }

    // The target may already require a large correction. Split that budget
    // across two turns without charging for any extra rotation. Holding the
    // first pivot r fixed, invert its turn and solve for s,t continuously.
    internal static bool SplitHinges(Polyline path,Point2 offset,float r,float first,float last,
        Func<float,float,bool> visit)
    {
        var start=path.AtDistance(r);
        var local=start+(offset-start).Rotate(-first);
        return Hinges(path,local,last,(s,t)=>s>r+.012f && visit(s,t));
    }

    private void SplitTurn(Prefix node,Material m,InventoryEntry salt,float unit,int limit,bool full)
    {
        var path=m.Path.Full;
        var pool=_lane.Shared.Pool!;
        var error=TierRules.DeltaAngle(node.Angle,_request.Target.Rotation);
        var delta=_target-node.Position;
        var price=node.Cost+m.Price;
        if (limit<2 || _world.Tiers.RawPower(.003f,error-limit*unit)<1) return;
        int low=1, high=limit;
        while (low+1<high)
        {
            var mid=(low+high)/2;
            if (_world.Tiers.RawPower(.003f,error-mid*unit)>=1) high=mid;
            else low=mid;
        }
        var intervals=full ? 12 : 4;
        var stops=full ? 5 : 1;
        // .003 is a useful starting allowance, not a lower bound. An
        // interior stop can be insensitive to grind, and its two steering
        // errors can be nearly orthogonal. Screen smaller turns by replay.
        var startCount=full ? Math.Max(2,high-2) : high;
        for (int n=startCount;n<=limit; n+=n<high+1 ? 1 : Math.Max(1,(limit-high)/2))
        {
            if (!WorthTrying(node.Depth+1,price+n*salt.BasePrice,pool)) break;
            if (_world.Tiers.RawPower(.0005f,error-n*unit)<1) continue;
            for (int part=1;part<intervals;part++)
            {
                var paid=(int)Math.Round((double)n*part/intervals);
                if (paid<=0 || paid>=n) continue;
                var first=unit*paid;
                var last=unit*(n-paid);
                var angle=node.Angle+first;
                var final=angle+last;
                for (int k=0;k<stops;k++)
                {
                    Check();
                    var r=path.Length*k/(stops+1);
                    var start=path.AtDistance(r);
                    if (start.DistanceTo(delta)>path.Length-r+.0001f) continue;
                    var anchor=node.Position+start;
                    var trials=0;
                    if (SplitHinges(path,delta,r,first,last,(s,t)=>
                    {
                        if (++trials>3) return true;
                        var pivot=anchor+(path.AtDistance(s)-start).Rotate(first);
                        var end=pivot+(path.AtDistance(t)-path.AtDistance(s)).Rotate(final-node.Angle);
                        var finish=t>=path.Length-.0001f;
                        var steps=Append(node.Steps,
                            new RecipeStep(m.Id,m.Path.Definition.Name,1,r==0 ? "投料后先不搅拌" : "搅至第一处转折",anchor,
                                expectedAngle:node.Angle,travelDistance:r,stirToEnd:false,queueOnly:r==0),
                            new RecipeStep(salt.Id,salt.Name,0,"第一次旋转",anchor,RecipeAction.Salt,angle,amount:paid),
                            new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅到第二处转折",pivot,RecipeAction.Stir,angle,s-r,false),
                            new RecipeStep(salt.Id,salt.Name,0,"第二次旋转",pivot,RecipeAction.Salt,final,amount:n-paid),
                            new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅至目标",end,RecipeAction.Stir,final,t-s,finish));
                        if (!Finish(steps,end,final)) return false;
                        Publish();
                        return true;
                    }) && !WorthTrying(node.Depth+1,price+n*salt.BasePrice,pool)) return;
                }
            }
        }
    }
}
