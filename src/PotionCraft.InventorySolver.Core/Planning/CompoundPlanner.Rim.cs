using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    // Rotate the target backwards around the pot. The first contact with
    // any segment lies on an endpoint circle or a parallel offset of the
    // segment. Test the adjacent integer grains in the actual direction.
    // A zero result means the curve already meets the disk or has no
    // affordable positive contact. The ordinary free cut runs separately.
    internal static int RimGrains(Polyline path,Point2 offset,Point2 target,float radius,
        float unit,int max)
    {
        float d=target.Length;
        if (max<=0 || radius<=0 || Math.Abs(unit)<1e-6f || d<.001f ||
            d>path.Length+offset.Length+radius) return 0;
        int best=0;
        float r2=radius*radius;
        for (int i=1;i<path.Points.Count;i++)
        {
            var a=offset+path.Points[i-1];
            var b=offset+path.Points[i];
            var edge=b-a;
            float size=edge.Length;
            if (size<1e-7f || Math.Abs(a.Length-d)>size+radius+.0001f) continue;
            var u=edge/size;
            var normal=new Point2(-u.Y,u.X);
            bool Inside(Point2 q) =>
                (a+u*Math.Clamp(Point2.Dot(q-a,u),0,size)).DistanceTo(q)<=radius+.00001f;
            if (Inside(target)) return 0;

            void Test(Point2 q)
            {
                float angle=MathF.Atan2(Point2.Cross(q,target),Point2.Dot(q,target))*(180/MathF.PI);
                if (angle*unit<0) angle+=unit>0 ? 360 : -360;
                int count=Math.Max(1,(int)Math.Ceiling(angle/unit-.0001f));
                if (count>max || best>0 && count>=best) return;
                if (Inside(target.Rotate(-count*unit))) best=count;
            }
            void Cap(Point2 center)
            {
                float w=center.Length;
                if (w<.0001f || w+d<radius || Math.Abs(w-d)>radius+.00001f) return;
                var axis=center/w;
                float along=(d*d+w*w-r2)/(2*w);
                float h=MathF.Sqrt(Math.Max(0,d*d-along*along));
                var side=new Point2(-axis.Y,axis.X)*h;
                Test(axis*along+side);
                Test(axis*along-side);
            }
            void Side(float y)
            {
                if (Math.Abs(y)>d) return;
                float x=MathF.Sqrt(Math.Max(0,d*d-y*y));
                float k=Point2.Dot(a,u);
                if (x>=k && x<=k+size) Test(normal*y+u*x);
                if (-x>=k && -x<=k+size) Test(normal*y-u*x);
            }
            Cap(a); Cap(b);
            var ordinate=Point2.Dot(a,normal);
            Side(ordinate+radius); Side(ordinate-radius);
        }
        return best;
    }

    internal sealed partial class EffectTour
    {
        private sealed partial class LegSearch
        {
            internal int RimFits, RimContacts;
            private bool TurnToRim(Stop p,Material? m,EffectGoal goal,double bound,Func<Stop,bool> accept)
            {
                if (goal.Tier!=1 || _tour._salts.Length==0 || _tour._ordinary.Length==0 ||
                    p.Tail!=null && m!=null ||
                    m?.Profile.Definition.IsTeleportation==true || _expired()) return false;
                var path=m?.Profile.Full ?? p.Tail;
                var target=goal.Target.Position-p.At;
                float radius=goal.Radius-.05f;
                var offset=_world.Physics.Offset.Rotate(p.Angle);
                if (path==null || target.Length>path.Length+radius+offset.Length) return false;
                double price=p.Cost+(m?.Item.BasePrice ?? 0);
                // Do not spend more on this correction than the next cheap
                // herb. Other lanes remain free to use larger or shared turns.
                double room=Math.Min(bound-price,_tour._ordinary[0].Item.BasePrice);
                InventoryEntry? selected=null;
                int amount=0;
                foreach (var salt in _tour._salts)
                {
                    if (room<salt.BasePrice) continue;
                    int cap=Remaining(p,salt);
                    if (salt.BasePrice>0) cap=(int)Math.Min(cap,Math.Floor(room/salt.BasePrice));
                    if (cap<=0) continue;
                    // Every affordable inverse rotation lies inside this
                    // disk. Reject disjoint boxes before scanning all arcs.
                    float sweep=Math.Min(180,Math.Abs(Unit(salt))*cap);
                    float shift=2*target.Length*MathF.Sin(sweep*MathF.PI/360);
                    if (!path.Bounds.Expand(radius+shift+.0001f).Contains(target-offset)) continue;
                    RimFits++;
                    int n=RimGrains(path,offset,target,radius,Unit(salt),cap);
                    if (n==0) continue;
                    selected=salt; amount=n; room=n*salt.BasePrice;
                }
                if (selected==null) return false;
                var turned=m==null ? Turn(p,selected,amount) :
                    Queue(p,new[]{m},new[]{1f},new[]{amount*Unit(selected)});
                if (turned?.Tail==null) return false;
                bool hit=FirstStroke(_world,goal,p.At,turned.Angle,turned.Tail,turned.Tail.Length,
                    arc=>Travel(turned,null,stop:arc) is {} reached && accept(reached));
                if (hit) RimContacts++;
                return hit;
            }
        }
    }
}
