using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

// Back-projected endpoint segments. Every returned grind is merely a proposal:
// ordinary/crystal motion, stock, HP, residual paths and curves are verified forward.
public sealed class OneStepCapture
{
    public readonly struct Hit
    {
        internal Hit(string id,float grind,float error,double price){Id=id;Grind=grind;Error=error;Price=price;}
        public string Id{get;}public float Grind{get;}
        internal float Error { get; }
        internal double Price { get; }
    }
    private readonly struct Entry
    {
        public Entry(IngredientPathProfile profile,int segment,Point2 anchor,double price,bool portal,int first=-1)
        {Profile=profile;Segment=segment;First=first<0?segment:first;Anchor=anchor;Price=price;Portal=portal;}
        public readonly IngredientPathProfile Profile;public readonly int Segment,First;public readonly Point2 Anchor;
        public readonly double Price;
        public readonly bool Portal;
    }
    private readonly Dictionary<long,List<Entry>> _cells=new();
    private const float Cell=1;
    private readonly Point2 _target,_base;
    public double BuildMilliseconds{get;}
    public OneStepCapture(SearchRequest request, ObstaclePotential? portalField = null)
    {
        var clock=Stopwatch.StartNew();_target=request.Target.Position;_base=request.World.BasePosition;
        var direction=_target-_base;var length=direction.Length;if(length>0)direction/=length;
        var anchors=new List<(Point2 Position, bool Portal)>{(_target, false)};
        for(var i=1;i<=8;i++){var p=_target+direction*(i*2);if(!request.World.Map.Bounds.Contains(p))break;anchors.Add((p, false));}
        if (request.AllowVortex && request.World.Map.Vortexes.Count > 0)
        {
            var offset = request.World.Physics.Offset.Rotate(request.Snapshot.Brew?.Angle ?? request.World.BaseAngle);
            foreach (var vortex in request.World.Map.Vortexes
                .OrderBy(v => portalField?.DistanceAt(v.ExitCenter) ?? v.ExitCenter.DistanceTo(_target))
                .ThenBy(v => v.ExitCenter.DistanceTo(_target)).Take(8))
                anchors.Add((vortex.ColliderCenter - offset, true));
        }
        foreach(var item in request.Snapshot.Inventory.OrderBy(i => i.BasePrice).ThenBy(i => i.Id, StringComparer.Ordinal))
        {
            if(!item.IsIngredient||item.Count<=0)continue;
            IngredientDefinition? definition=null;foreach(var d in request.World.Ingredients)if(d.Id==item.Id){definition=d;break;}
            if(definition==null)continue;var profile=IngredientPathProfile.For(definition,item.Count);var path=profile.Full;
            foreach(var anchor in anchors)for(var i=1;i<path.Points.Count;i++)
            {
                if(path.ArcAt(i)<path.Length*definition.UngroundFraction)continue;
                var a=anchor.Position-path.Points[i-1];var b=anchor.Position-path.Points[i];
                var minX=(int)Math.Floor(Math.Min(a.X,b.X)/Cell);var maxX=(int)Math.Floor(Math.Max(a.X,b.X)/Cell);
                var minY=(int)Math.Floor(Math.Min(a.Y,b.Y)/Cell);var maxY=(int)Math.Floor(Math.Max(a.Y,b.Y)/Cell);
                for(var y=minY;y<=maxY;y++)for(var x=minX;x<=maxX;x++)
                {
                    var key=Key(x,y);if(!_cells.TryGetValue(key,out var list))_cells[key]=list=new List<Entry>();
                    // Adjacent native samples need one representative per ingredient/
                    // anchor in a cell; lookup refines the relevant local segment.
                    var merged=false;
                    for(var k=list.Count-1;k>=0;k--)
                    {
                        var old=list[k];
                        if(ReferenceEquals(old.Profile,profile)&&old.Anchor.X==anchor.Position.X&&old.Anchor.Y==anchor.Position.Y&&old.Segment==i-1&&old.Portal==anchor.Portal)
                        {list[k]=new Entry(profile,i,anchor.Position,item.BasePrice,anchor.Portal,old.First);merged=true;break;}
                    }
                    if(!merged&&list.Count<64)list.Add(new Entry(profile,i,anchor.Position,item.BasePrice,anchor.Portal));
                }
            }
        }
        BuildMilliseconds=clock.Elapsed.TotalMilliseconds;
    }
    private static long Key(int x,int y)=>((long)x<<32)|(uint)y;
    public int Query(Point2 origin,Span<Hit> output,string? family = null, bool includePortals = false)
    {
        if(output.Length==0||!_cells.TryGetValue(Key((int)Math.Floor(origin.X/Cell),(int)Math.Floor(origin.Y/Cell)),out var entries))return 0;
        var count=0;var ray=_target-_base;
        foreach(var e in entries)
        {
            if (family != null && e.Profile.Definition.Id != family || e.Portal && !includePortals) continue;
            var path=e.Profile.Full;var arc=0f;var error=float.PositiveInfinity;
            for(var segment=e.First;segment<=e.Segment;segment++)
            {
                var a=origin+path.Points[segment-1];var d=path.Points[segment]-path.Points[segment-1];
                var dd=Point2.Dot(d,d);if(dd<1e-12f)continue;
                var span = path.ArcAt(segment) - path.ArcAt(segment - 1);
                var lower = Math.Clamp((path.Length * e.Profile.Definition.UngroundFraction - path.ArcAt(segment - 1)) /
                    Math.Max(.000001f, span), 0, 1);
                var t=Math.Max(lower,Math.Min(1,Point2.Dot(e.Anchor-a,d)/dd));
                var cross=Point2.Cross(d,ray);
                if(!e.Portal && Math.Abs(cross)>1e-8f)
                {var r=Point2.Cross(_base-a,ray)/cross;if(r>=lower&&r<=1&&Point2.Dot(a+d*r-_base,ray)>=Point2.Dot(ray,ray))t=r;}
                var end=a+d*t;var v=end-_base;var vv=Point2.Dot(v,v);
                var f=vv>0?Math.Max(0,Math.Min(1,Point2.Dot(_target-_base,v)/vv)):0;
                var loss=e.Portal ? end.DistanceTo(e.Anchor) + .003f : Math.Min(end.DistanceTo(_target),(_base+v*f).DistanceTo(_target));
                if(loss<error){error=loss;arc=path.ArcAt(segment-1)+(path.ArcAt(segment)-path.ArcAt(segment-1))*t;}
            }
            if (float.IsPositiveInfinity(error)) continue;
            var hit = new Hit(e.Profile.Definition.Id, e.Profile.GrindAtArc(arc), error, e.Price);
            var duplicate = false;
            for (var i = 0; i < count; i++)
                if (output[i].Id == hit.Id && Math.Abs(output[i].Grind - hit.Grind) < .0005f) { duplicate = true; break; }
            if (duplicate) continue;
            var index = Math.Min(count, output.Length - 1);
            if (count == output.Length && Compare(hit, output[index]) >= 0) continue;
            if (count < output.Length) count++;
            while (index > 0 && Compare(hit, output[index - 1]) < 0) { output[index] = output[index - 1]; index--; }
            output[index] = hit;
        }
        return count;
    }

    private static int Compare(Hit a, Hit b)
    {
        // Sub-cell matches are worth testing before coarser proposals. Within that
        // neighbourhood prefer cheap ingredients and retain the exact error as a tie-break.
        var bucket = (a.Error > .025f).CompareTo(b.Error > .025f);
        if (bucket != 0) return bucket;
        var quality = a.Error > .025f ? a.Error.CompareTo(b.Error) : a.Price.CompareTo(b.Price);
        return quality != 0 ? quality : a.Error.CompareTo(b.Error);
    }
}
