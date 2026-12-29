using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal static partial class SkirtStraightener
{
    private sealed partial class Fitter
    {
        // Different grind fractions often approach the first portal
        // with identical position, health and heat. Reuse only exact
        // matches within one search; replay still executes every step.
        private readonly Dictionary<(VortexDefinition,float,float,float,float),StirResult> _arcs=new();
        private readonly Dictionary<(VortexDefinition,float,float,float),TravelResult> _flights=new();

        private StirResult FollowArc(VortexDefinition vortex,Point2 at,float health,float distance)
        {
            var key=(vortex,at.X,at.Y,health,distance);
            if(_arcs.TryGetValue(key,out var result))return result;
            result=_sim.FollowArc(vortex,at,0,health,distance,check:_checkpoint);
            if(_arcs.Count<1024)_arcs.Add(key,result);
            return result;
        }

        private TravelResult Jump(VortexDefinition vortex,Point2 at,float health)
        {
            var key=(vortex,at.X,at.Y,health);
            if(_flights.TryGetValue(key,out var result))return result;
            result=_sim.SimulateVortex(vortex,at,0,health,Heat(_physics),out _,checkpoint:_checkpoint);
            if(_flights.Count<1024)_flights.Add(key,result);
            return result;
        }

        // After committing the chord C, unspent arc R must span the
        // remaining displacement D - Rot(a) C. The resulting interval
        // of angles is centered on D. Keep the cheap end of it when
        // another turn would immediately reverse this one.
        private int Steer(Polyline path,float end,Point2 chord,Point2 aim,float left,float width,int previous,int spin)
        {
            int saving=Turn(previous-spin);
            if(saving==0)return spin;
            var next=path.AtDistance(end+.5f)-path.AtDistance(end);
            var change=Point2.Cross(next,chord);
            if(change*saving<0 && width<1)return spin;
            float c=chord.Length,d=aim.Length;
            float cap=(c*c+d*d-left*left)/(2*c*d);
            if(cap>=1)return spin;
            float turn=Math.Min(MathF.Acos(Math.Max(-1,cap))*.78f,
                MathF.Asin(Math.Min(.76f,width/Math.Max(.2f,c))));
            int allowed=(int)(turn*(180/MathF.PI)/_step);
            return Turn(spin+Math.Clamp(saving,-allowed,allowed));
        }

        // Cheap geometry predicts the grain budget of each turn schedule
        // before paying for physics. Test budgets in ascending order. The
        // distances to subsequent marks are guidance only; portals and
        // pours can still change those marks during the real simulation.
        private void Budgeted(List<Mark> marks,bool draw,float amount,List<float> grinds)
        {
            float[] reserved=new float[marks.Count];
            float left=0;
            for(int i=marks.Count-2;i>=0;i--)
            {
                var a=marks[i].After;
                var b=marks[i+1].At;
                if(draw && Pull(a,b) is var pull && pull>0)
                    a-=(a-_world.BasePosition)*(pull/a.DistanceTo(_world.BasePosition));
                reserved[i]=left+=a.DistanceTo(b);
            }
            var candidates=new List<(int Cost,float Grind,float Tol,float Width)>();
            float[] widths={0,.3f,1.05f,.085f};
            foreach(var grind in grinds)
            {
                var slack=(_count-1)*_profile.AtGrind(grind).Length+_length-amount;
                if(slack<-.06f)continue;
                foreach(var tol in new[]{.024f,.09f,.35f,1.2f,2.8f,.007f,.17f,.62f,.046f})
                {
                    foreach(var width in widths)
                    {
                        if(width>0 && (tol<.02f || slack<.04f || width<.1f && tol>1))continue;
                        _checkpoint();
                        var trial=Fit(marks,grind,tol,draw,reserved,width,true);
                        if(trial!=null && trial.Cost<_best)candidates.Add((trial.Cost,grind,tol,width));
                    }
                }
            }
            candidates.Sort((a,b)=>a.Cost.CompareTo(b.Cost));
            foreach(var item in candidates)
            {
                if(item.Cost>=_best || _expired())break;
                var fit=Fit(marks,item.Grind,item.Tol,draw,reserved,item.Width);
                if(fit!=null && Send(fit))break;
            }
        }
    }
}
