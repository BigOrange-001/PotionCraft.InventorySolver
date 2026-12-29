using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Vary the first grind, the discarded part at the origin and the
    // overshoot together. Keeping any one of them fixed can pin an
    // otherwise cheap turn against the end of the second contour.
    private bool RegrindSkirt(RecipePlan plan)
    {
        int count=_request.RemainingSkirts;
        if (count>2 || count<1 || !SearchRequest.IsFreshPot(_request)) return false;
        var source=plan.Steps;
        for (int i=0;i<count;i++)
            if (source[i].Action!=RecipeAction.Ingredient || !source[i].QueueOnly) return false;
        var settings=_world.Salts;
        var stock=_request.Snapshot.Inventory;
        var positive=stock.FirstOrDefault(i=>i.Id==settings.MoonId);
        var negative=stock.FirstOrDefault(i=>i.Id==settings.SunId);
        float unit=settings.MoonDeltaDegrees;
        if (unit<.001f || Math.Abs(unit+settings.SunDeltaDegrees)>1e-6f ||
            Math.Abs(MathF.Round(360/unit)*unit-360)>.0001f || positive==null || negative==null) return false;
        var def=_world.Ingredients.First(i=>i.Id==SearchPolicy.PhantomSkirtId);
        var profile=IngredientPathProfile.For(def,count);
        var path=profile.Full;
        var origin=_world.BasePosition;
        float angle=_world.BaseAngle;
        var room=Math.Max(.35f,HazardTree().SignedDistance(origin+_world.Physics.Offset.Rotate(angle),out _)-
            _world.Physics.Radius-_world.Physics.Clearance-.05f);
        int lo=count,last=source.Count-1;
        while (last>lo && source[last].Action is RecipeAction.Collect or RecipeAction.Salt or RecipeAction.Pour) last--;
        if (source[last].Action!=RecipeAction.Stir || source[last].ExpectedPosition is not {} stop) return false;
        float reset=0;
        while (lo+1<last && source[lo].Action==RecipeAction.Stir && source[lo+1].Action==RecipeAction.Pour &&
               source[lo+1].ExpectedPosition is {} at && at.DistanceTo(origin)<.0001f)
        {
            reset+=source[lo].TravelDistance;
            lo+=2;
        }
        float length=0;
        var arcs=new List<float>();
        var angles=new List<float>();
        int spin=0;
        for (int j=lo;j<=last;j++)
        {
            var s=source[j];
            if (s.Action==RecipeAction.Salt) spin+=s.IngredientId==settings.MoonId ? s.Amount : -s.Amount;
            else if (s.Action==RecipeAction.Stir)
            {
                length+=s.TravelDistance;
                if (angles.Count>0 && angles[^1]==spin) arcs[^1]=length;
                else { arcs.Add(length); angles.Add(spin); }
            }
            else return false;
        }
        int n=angles.Count;
        if (n==0 || n>48) return false;
        var pool=_lane.Shared.Pool!;
        var due=new TurnChoices(_request);
        float wish=TierRules.DeltaAngle(angle,_request.Target.Rotation)/unit;
        float minimum=profile.AtGrind(0).Length;
        float join=count==1 ? 0 : profile.AtGrind(source[0].GrindFraction).Length;
        float extension=Math.Max(0,Point2.Dot(stop-_target,_axis));
        var steps=new List<RecipeStep>(source.Count+20);
        void Buy(float grind)=>steps.Add(new RecipeStep(def.Id,def.Name,grind,"投料，保留路径",null,queueOnly:true));
        void Stir(float arc)=>steps.Add(new RecipeStep(def.Id,def.Name,0,"搅到标记处",null,
            RecipeAction.Stir,travelDistance:arc,stirToEnd:false));
        var fit=new BendFit(this,n);
        int phase=_lane.SkirtPass+_lane.Index*3;
        for (int t=0;t<170;t++)
        {
            Check();
            float span=(t%4) switch { 0=>.18f,1=>1.18f,2=>.55f,_=>3.2f };
            float Shift(int prime)=>span*(((t+phase)*prime%101-50)/50f);
            float first=count==1 ? 0 : Math.Clamp(join+(t%7==0 ? 0 : Shift(41)),minimum,path.Length);
            float cut=Math.Max(0,reset+(t%7==1 ? 0 : Shift(67)));
            if (cut>=(count==1 ? path.Length : first)-.02f) continue;
            float extra=Math.Max(0,extension+(t%7==2 ? 0 : Shift(13)));
            if (first==join && cut==reset && extension==extra) continue;
            var target=_target+_axis*extra;
            var curve=new SkirtArc(path,first,cut);
            if (curve.Length+1e-4f<target.DistanceTo(origin)) continue;
            fit.Seed(curve,out var cursors,out var turns);
            float scale=Math.Min(1,curve.Length/Math.Max(.001f,length));
            for (int i=0;i<n;i++)
            {
                cursors[i]=arcs[i]*scale;
                turns[i]=angles[i];
            }
            int step=(t%5) switch { 0=>9,1=>27,2=>3,3=>55,_=>1 };
            bool Test(float[] x,int[] doses)
            {
                if (x[^1]+cut<=first+.015f) return false;
                int cost=0,heading=0;
                foreach (int d in doses) { cost+=Math.Abs(d); heading+=d; }
                float end=angle+heading*unit;
                if (extra>0) end+=BrewingSimulator.PourRotation(target,_target,origin,end,angle,_world.PourDegreesPerUnit);
                if (cost+due.Due(end)>=plan.SaltGrains-.0001) return false;
                steps.Clear();
                if (count==2) Buy(profile.GrindAtArc(first));
                Buy(1);
                int parts=(int)Math.Ceiling(cut/room);
                for (int i=0;i<parts;i++)
                {
                    Stir(cut/parts);
                    steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒回起点，保留后段",origin,
                        RecipeAction.Pour,angle));
                }
                for (int i=0;i<n;i++)
                {
                    if (doses[i]!=0)
                    {
                        var item=doses[i]>0 ? positive : negative;
                        steps.Add(new RecipeStep(item.Id,item.Name,0,"转动剩余曲线",null,RecipeAction.Salt,amount:Math.Abs(doses[i])));
                    }
                    Stir(x[i]-(i==0 ? 0 : x[i-1]));
                }
                OfferSkirt(steps);
                return !ReferenceEquals(plan,pool.At(count)?.Plan);
            }
            if (fit.Fit(target-origin,0,wish,step,0,0,18,Test)) return true;
        }
        return false;
    }
}
