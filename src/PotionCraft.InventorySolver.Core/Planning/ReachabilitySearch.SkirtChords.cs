using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Seed a few long chords independently of a collision-free guide.
    // A loose cut at the first throw can produce a much cheaper line than
    // straightening every bend. Only the simulator can accept a chord fit.
    private void FitSkirtChords(int count,int trials,int pass)
    {
        var brew=_request.Snapshot.Brew!;
        var origin=_world.BasePosition;
        if (count>2 || !_request.AllowRotationSalts || _order.ForbidsSalts ||
            brew.Position.DistanceTo(origin)>.0001f || Math.Abs(TierRules.DeltaAngle(brew.Angle,_world.BaseAngle))>.0001f) return;
        var salts=_world.Salts;
        float unit=salts.MoonDeltaDegrees;
        if (unit<.001f || Math.Abs(unit+salts.SunDeltaDegrees)>1e-6f ||
            Math.Abs(MathF.Round(360/unit)*unit-360)>.0001f) return;
        var stock=_request.Snapshot.Inventory;
        var moon=stock.FirstOrDefault(i=>i.Id==salts.MoonId);
        var sun=stock.FirstOrDefault(i=>i.Id==salts.SunId);
        if (sun==null || moon==null) return;
        var def=_world.Ingredients.FirstOrDefault(i=>i.Id==SearchPolicy.PhantomSkirtId && !i.IsTeleportation);
        if (def==null || _order.Forbidden(def.Id)) return;
        var profile=IngredientPathProfile.For(def,count);
        var path=profile.Full;
        var length=path.Length;
        var target=_target-origin;
        float distance=target.Length;
        if (distance<.1f || distance>=count*length-.03f) return;
        var pool=_lane.Shared.Pool!;
        var due=new TurnChoices(_request);
        var angle=_world.BaseAngle;
        var finish=TierRules.DeltaAngle(angle,_request.Target.Rotation)/unit;
        var limit=due.Due(angle)+count+.0001;
        var room=Math.Max(.35f,HazardTree().SignedDistance(origin+_world.Physics.Offset.Rotate(angle),out _)-
            _world.Physics.Radius-_world.Physics.Clearance-.05f);
        var steps=new List<RecipeStep>(24);
        void Buy(float grind)=>steps.Add(new RecipeStep(def.Id,def.Name,grind,"投料，保留路径",null,queueOnly:true));
        void Stir(float amount)=>steps.Add(new RecipeStep(def.Id,def.Name,0,"搅到标记处",null,
            RecipeAction.Stir,travelDistance:amount,stirToEnd:false));
        var random=new Random(727+pass*1709+_lane.Index*97);
        float Next()=> (float)random.NextDouble();
        var min=profile.AtGrind(0).Length;
        var work=new BendFit?[11];
        for (int r=0;r<trials;r++)
        {
            Check();
            if (pool.GoalGold(3)<=limit) return;
            var lower=Math.Max(min,distance-length);
            var first=count==1 ? 0 : lower+(length-lower)*(r%6==0 ? 1 : r%6==1 ? 0 : Next());
            var start=r%3==0 ? Next()*Math.Min(count==1 ? length : first-.2f,first+length-distance) : 0;
            if (start<=.001f) start=0;
            var queued=new SkirtArc(path,first,start);
            first-=start;
            var spare=queued.Length-distance;
            if (spare<.01f) continue;
            float extension=r%5==0 ? Math.Min(spare*.8f,Next()*5) : 0;
            float sweep=Math.Max(first+.15f,distance+extension);
            if (sweep>=queued.Length) continue;
            sweep+=(queued.Length-sweep)*(r%4==0 ? .999f : Next());
            var aim=target+_axis*extension;
            int n=Math.Clamp((int)(distance/9)+2+r%4,2,10);
            var bend=work[n]??=new BendFit(this,n);
            bend.Seed(queued,out var arcs,out var spins);
            int seam=count==1 ? n : Math.Clamp((int)MathF.Round(n*first/sweep),1,n-1);
            float last=0,spin=0;
            var weight=r%4==1 ? .16f : r%4==2 ? .57f : 1;
            for (int i=0;i<n;i++)
            {
                float edge=i+1==n ? sweep : i+1==seam ? first :
                    i<seam ? (count==1 ? sweep : first)*(i+.62f+Next()*.76f)/seam :
                    first+(sweep-first)*(i-seam+.62f+Next()*.76f)/(n-seam);
                var d=queued.AtDistance(edge)-queued.AtDistance(last);
                var heading=MathF.Atan2(Point2.Cross(d,aim),Point2.Dot(d,aim))*(180f/MathF.PI);
                spin+=TierRules.DeltaAngle(spin*unit,heading)/unit;
                spins[i]=weight*spin+(1-weight)*finish*(i+1)/n;
                arcs[i]=edge;
                last=edge;
            }
            bool Test(float[] cuts,int[] turns)
            {
                if (cuts[^1]<first+.03f) return false;
                int cost=0,signed=0;
                foreach (int turn in turns) { cost+=Math.Abs(turn); signed+=turn; }
                float end=angle+signed*unit;
                if (extension>0) end+=BrewingSimulator.PourRotation(aim+origin,_target,origin,end,angle,_world.PourDegreesPerUnit);
                if (cost+count+due.Due(end)>=pool.GoalGold(3)-.0001) return false;
                steps.Clear();
                Buy(count==1 ? 1 : profile.GrindAtArc(first+start));
                if (count==2) Buy(1);
                if (start>0)
                {
                    int parts=(int)Math.Ceiling(start/room);
                    for (int i=0;i<parts;i++)
                    {
                        Stir(start/parts);
                        steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒回起点，保留后段",origin,
                            RecipeAction.Pour,angle));
                    }
                }
                for (int i=0;i<n;i++)
                {
                    var turn=turns[i];
                    if (turn!=0)
                    {
                        var item=turn>0 ? moon : sun;
                        steps.Add(new RecipeStep(item.Id,item.Name,0,"转动剩余曲线",null,RecipeAction.Salt,amount:Math.Abs(turn)));
                    }
                    Stir(cuts[i]-(i==0 ? 0 : cuts[i-1]));
                }
                OfferSkirt(steps);
                return true;
            }
            bend.Fit(aim,0,finish,r%3==1 ? 16 : 52,0,0,31,Test);
        }
    }
}
