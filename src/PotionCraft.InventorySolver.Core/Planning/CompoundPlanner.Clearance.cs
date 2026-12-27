using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        internal sealed partial class CoupledStroke
        {
            private bool _guarded,_afterCut;
            private int _link;
            private float _arc;
            private Point2 _normal,_safe;

            // Attach the extra constraint to a specific ingredient, not an
            // absolute queue distance. Adjusting an upstream grind should
            // move this point together with the rest of the affected link.
            internal void Guard(float cursor,bool after,Point2 normal,Point2 safe)
            {
                _guarded=true;
                _afterCut=after;
                _normal=normal;
                _safe=safe;
                _link=-1;
                _arc=cursor;
                if (_start.Tail is {} paid)
                {
                    if (_arc<=paid.Length) return;
                    _arc-=paid.Length;
                }
                for (int i=0;i<_links.Length;i++)
                {
                    _link=i;
                    var len=_links[i].Profile.PrefixAt(_controls[i]).Length;
                    if (_arc<=len || i+1==_links.Length) return;
                    _arc-=len;
                }
            }

            // Triggered only after an actual motion failed. Approximate the
            // worst contiguous damage interval and look for a short outward
            // correction. The grid locates a new degree of freedom. It never
            // certifies a path, rejects a working shot or consumes stock.
            internal bool Avoid(Polyline path,float cut,float angle,int variant)
            {
                var field=_world.Motion;
                var origin=(_gate?.ExitCenter ?? (_start.At+path.AtDistance(cut)));
                var pulled=origin+(_world.BasePosition-origin)*Draw;
                float turn=_rotate && Draw>0 ? BrewingSimulator.PourRotation(origin,pulled,
                    _world.BasePosition,angle,_world.BaseAngle,_world.PourDegreesPerUnit) : 0;
                var before=path.AtDistance(cut);
                Point2 At(float t,bool later) => later ?
                    pulled+(path.AtDistance(t)-before).Rotate(turn) : _start.At+path.AtDistance(t);
                float longest=0,mid=0;
                bool after=false;
                void Scan(float start,float end,bool later)
                {
                    int count=Math.Clamp((int)Math.Ceiling((end-start)/.28f),1,256);
                    float step=(end-start)/count,run=0;
                    for (int i=0;i<count;i++)
                    {
                        var t=start+(i+.5f)*step;
                        int index=field.Cell(At(t,later));
                        if (index>=0 && field.Grid.Costs[index]<=1) { run=0; continue; }
                        run+=step;
                        if (run<=longest) continue;
                        longest=run;
                        mid=t+.5f*(step-run);
                        after=later;
                    }
                }
                Scan(0,cut,false);
                Scan(cut,path.Length,true);
                if (longest<.7f) return false;
                var danger=At(mid,after);
                var tangent=At(mid+.18f,after)-At(mid-.18f,after);
                float best=float.MaxValue;
                Point2 chosen=default;
                for (int k=0;k<12;k++)
                {
                    var normal=new Point2(1,0).Rotate(k*30+variant%3*10);
                    for (float d=.35f;d<=3.6f;d+=.35f)
                    {
                        var index=field.Cell(danger+normal*d);
                        if (index<0 || field.Grid.Costs[index]>1) continue;
                        var rank=d+.9f*Math.Abs(Point2.Dot(normal,tangent));
                        if (rank<best) { best=rank; chosen=normal*(d+.14f); }
                        break;
                    }
                }
                if (chosen.Length<.01f) return false;
                Guard(mid,after,chosen/chosen.Length,danger+chosen);
                return true;
            }
        }
    }
}
