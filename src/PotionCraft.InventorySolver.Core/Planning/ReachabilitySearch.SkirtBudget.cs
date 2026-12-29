using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    private int? _skirtGrainLimit;

    internal static void ProbeSkirtBudget(SearchRequest request, SearchOptions options, SearchDiagnostics stats,
        OrderConstraints order, Func<bool> expired, CancellationToken cancellation, Frontier lane)
    {
        if (!SearchRequest.IsFreshPot(request) || lane.Shared.Pool==null || expired() ||
            request.RemainingSkirts is <1 or >6 || Unavailable(request,order,3)!=null) return;
        var probe=new ReachabilitySearch(request,options,stats,3,order,expired,cancellation,lane) { _refitting=true };
        try { probe.FitSkirtBudget(request.SkirtFloor(3),lane.SkirtPass); }
        catch (EndOfProbe) { }
    }

    // Inverse search, in increasing salt budgets. One bend, or two
    // consecutive skirts. Solve two continuous arc cursors at once. The
    // projection envelopes may exclude budgets, a failed fit never does.
    private void FitSkirtBudget(SearchRequest.SkirtBounds lower,int pass)
    {
        var def=_world.Ingredients.FirstOrDefault(i=>i.Id==SearchPolicy.PhantomSkirtId && !i.IsTeleportation);
        if (def==null || _order.Forbidden(def.Id)) return;
        var salt=_world.Salts;
        float unit=salt.MoonDeltaDegrees;
        if (unit<=.001f || Math.Abs(unit+salt.SunDeltaDegrees)>.00001f) return;
        var moon=_request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==salt.MoonId);
        var sun=_request.Snapshot.Inventory.FirstOrDefault(i=>i.Id==salt.SunId);
        int count=_request.RemainingSkirts;
        bool paired=count>=2;
        var profile=IngredientPathProfile.For(def,count);
        var path=profile.Full;
        var origin=_world.BasePosition;
        var angle=_world.BaseAngle;
        var target=_target-origin;
        if (target.Length>=count*path.Length) return;
        var axis=new Point2(1,0);
        var curve=PourRayTrack.Build(profile,axis,true);
        var join=paired ? PourRayTrack.Build(profile,axis) : curve;
        var pool=_lane.Shared.Pool!;
        var due=new TurnChoices(_request);
        float room=Math.Max(.35f,HazardTree().SignedDistance(origin+_world.Physics.Offset.Rotate(angle),out _)-
            _world.Physics.Radius-_world.Physics.Clearance-.05f);
        float min=profile.AtGrind(0).Length;
        var steps=new List<RecipeStep>();
        bool Have(int g) => g==0 || !_order.ForbidsSalts && (g>0 ? moon?.Count>=g : sun?.Count>=-g);
        void Salt(int g)
        {
            if (g==0) return;
            var item=(g>0 ? moon : sun)!;
            steps.Add(new RecipeStep(item.Id,item.Name,0,"转动剩余曲线",null,RecipeAction.Salt,amount:Math.Abs(g)));
        }
        void Add(float grind)=>steps.Add(new RecipeStep(def.Id,def.Name,grind,"投料，保留路径",null,queueOnly:true));
        void Stir(float arc,bool end=false)=>steps.Add(new RecipeStep(def.Id,def.Name,0,"搅到标记处",null,
            RecipeAction.Stir,travelDistance:arc,stirToEnd:end));
        void Pour(Point2 to,float distance=0)=>steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
            "回拉到标记处",to,RecipeAction.Pour,angle,travelDistance:distance));
        // Middle throws have separate grind controls. Use the polyline
        // for fitting. Replay rebuilds the actual cached grinds.
        var middle=new float[Math.Max(0,count-2)];
        Point2 bridge=default;
        float bridgeLength=0;
        int cap=0;
        bool Better(int cost)=>cost+count<pool.GoalGold(3)-.00001;

        // x is the length consumed in short strokes and poured home,
        // y the joint and z the final stir. In the frame of the last
        // leg the target satisfies
        // T = P(z) + (r - same) P(y) - r P(x),  r = keep R(a-b).
        // An intermediate pour keeps a fraction of the first chord. It
        // does not rotate the remaining path at zero bottle angle.
        void Fit(int a,int last,float keep,float cut,bool fixStart,bool late)
        {
            Check();
            int delta=last-a;
            int b=late ? delta : last;
            int paid=Math.Abs(a)+Math.Abs(delta);
            if (!Have(a) || !Have(delta) || paid>cap || !Better(paid)) return;
            float cost=paid+due.Due(angle+last*unit);
            if (cost>cap+.01f || !Better((int)Math.Ceiling(cost-.01f))) return;
            var aim=target.Rotate(-b*unit)-bridge;
            var r=axis.Rotate((a-b)*unit)*keep;
            var joint=paired ? r : r-axis;
            int attempts=0;
            bool Test(float x,float y,float z)
            {
                if (y<x+.02f || paired && y<min || z<(paired ? 0 : y)+.02f) return false;
                Check();
                steps.Clear();
                Add(paired ? profile.GrindAtArc(y) : 1);
                void QueueRest()
                {
                    foreach (float fraction in middle) Add(fraction);
                    Add(1);
                }
                if (paired && !late) QueueRest();
                if (x>.0001f)
                {
                    int n=(int)Math.Ceiling(x/room);
                    for (int k=0;k<n;k++) { Stir(x/n); Pour(origin); }
                }
                Salt(a);
                Stir(y-x,late);
                if (keep<1)
                {
                    var first=path.AtDistance(y)-path.AtDistance(x);
                    Pour(origin+first*keep,first.Length*(1-keep));
                }
                if (late) QueueRest();
                Salt(delta);
                Stir(paired ? bridgeLength+z : z-y);
                OfferSkirt(steps);
                return ++attempts>=3 || !Better((int)Math.Ceiling(cost-.01f));
            }
            if (fixStart && joint.Length>.0001f)
            {
                var need=aim+path.AtDistance(cut).Rotate((a-b)*unit)*keep;
                curve.VisitPoint(join,need,joint,(z,y)=>Test(cut,y,z));
            }
            else
            {
                float y=paired ? min+(path.Length-min)*cut/path.Length : cut;
                var point=path.AtDistance(y);
                var need=aim-point.Rotate((a-b)*unit)*keep;
                if (!paired) need+=point;
                curve.VisitPoint(curve,need,r*(-1),(z,x)=>Test(x,y,z));
            }
        }

        float goalTurn=TierRules.DeltaAngle(angle,_request.Target.Rotation);
        int direction=goalTurn<0 ? -1 : 1;
        // How far can the final heading overshoot without having to
        // turn back? Compute it from the active map's alignment rules.
        int side=(int)Math.Ceiling(Math.Abs(goalTurn)/unit),edge=(int)Math.Ceiling(180/unit);
        while (side+1<edge)
        {
            int mid=(side+edge)/2;
            if (due.Due(angle+direction*mid*unit)<=.005f) side=mid;
            else edge=mid;
        }
        var random=new Random(397+pass*1709+count);
        foreach (int extra in new[] { 0,1,2,3,4,6,8,12,18,27,40,60,90,135,200,300,450,675 })
        {
            cap=lower.Grains+extra;
            if (!Better(lower.Grains)) break;
            if (pool.GoalGold(3)<cap+count+1) cap=(int)Math.Round(pool.GoalGold(3))-count-1;
            _skirtGrainLimit=cap;
            // At the angular floor every turn must be in the same direction.
            // Above it, allow a pair of opposite turns and a partial return.
            int slack=cap-lower.Angle;
            int forward=Math.Min(cap,(cap+side)/2);
            int back=Math.Min(slack,(int)Math.Ceiling(side-Math.Abs(goalTurn)/unit)+slack/2);
            if (!paired && extra<=4 && cap<=side)
            {
                // A tight directional envelope often leaves a very
                // narrow range of viable first headings at full spend.
                for (int j=0;j<cap;j++)
                {
                    int first=(cap/2+j)%cap;
                    Fit(first*direction,cap*direction,1,0,true,false);
                    if (lower.Angle==0) Fit(-first*direction,-cap*direction,1,0,true,false);
                }
            }
            int trials=extra==0 ? (paired ? 840 : 500) : extra<=4 ? 94 : 180;
            for (int i=0;i<trials;i++)
            {
                int a=0,last=0;
                if (i%8!=0)
                {
                    last=direction*random.Next(-back,forward+1);
                    if (i%8==1) last=direction*forward;
                    if (i%4>=2) a=direction*random.Next(-back,forward+1);
                    if (i%8==3) a=last;
                    if (i%8==7) a=direction*random.Next(-back,1);
                    if (lower.Angle==0 && (i&8)!=0) { a=-a; last=-last; }
                }
                if (i%5==1 && lower.Angle>0)
                {
                    last=direction*forward;
                    a=direction*random.Next(-slack/2,forward+1);
                }
                float keep=a==0 && i%4==0 ? (float)(.03+.94*random.NextDouble()) : 1;
                float cut=i%3==0 ? 0 : (float)random.NextDouble()*path.Length;
                bool late=paired && a!=0 && (i&8)!=0;
                if (middle.Length>0)
                {
                    bridge=default;
                    bridgeLength=0;
                    for (int k=0;k<middle.Length;k++)
                    {
                        // Use arc lengths on the original contour, not
                        // arbitrary new grind cache entries in the probe.
                        float arc=min+(path.Length-min)*(float)random.NextDouble();
                        middle[k]=profile.GrindAtArc(arc);
                        bridge+=path.AtDistance(arc);
                        bridgeLength+=arc;
                    }
                }
                Fit(a,last,keep,cut,cut==0 || (i&16)!=0,late);
            }
            if (!Better(cap)) break;
        }
    }
}
