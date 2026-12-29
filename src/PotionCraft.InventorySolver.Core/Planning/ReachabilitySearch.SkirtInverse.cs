using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Hold a whole sequence of bends, then lower its salt budget. At
    // fixed integer doses every joint contributes a linear transform of
    // ONE point on the contour. Solve for the final cursor and a second
    // cursor (discard, grind or bend) without linearizing the contour.
    private bool InvertSkirt(RecipePlan plan)
    {
        var source=plan.Steps;
        int count=_request.RemainingSkirts;
        if (count is <1 or >2 || !SearchRequest.IsFreshPot(_request)) return false;
        for (int i=0;i<count;i++)
            if (source[i].Action!=RecipeAction.Ingredient || !source[i].QueueOnly) return false;
        var salts=_world.Salts;
        float unit=salts.MoonDeltaDegrees;
        if (unit<=.001f || Math.Abs(unit+salts.SunDeltaDegrees)>.00001f) return false;
        var sun=_request.Snapshot.Inventory.FirstOrDefault(s=>s.Id==salts.SunId);
        var moon=_request.Snapshot.Inventory.FirstOrDefault(s=>s.Id==salts.MoonId);
        if (sun==null || moon==null) return false;
        var origin=_world.BasePosition;
        int first=count,last=source.Count-1;
        while (last>=first && source[last].Action is RecipeAction.Collect or RecipeAction.Salt or RecipeAction.Pour) last--;
        if (last<first || source[last].Action!=RecipeAction.Stir || source[last].ExpectedPosition is not {} stop) return false;
        float start=0;
        while (first+1<last && source[first].Action==RecipeAction.Stir && source[first+1].Action==RecipeAction.Pour &&
            source[first+1].ExpectedPosition is {} home && home.DistanceTo(origin)<.0001f)
        {
            start+=source[first].TravelDistance;
            first+=2;
        }
        var initial=new List<int>();
        var cuts=new List<float>();
        int pending=0;
        float cursor=start;
        for (int i=first;i<=last;i++)
        {
            var s=source[i];
            if (s.Action==RecipeAction.Salt) pending+=s.IngredientId==moon.Id ? s.Amount : -s.Amount;
            else if (s.Action==RecipeAction.Stir)
            {
                if (pending!=0 || initial.Count==0) { initial.Add(pending); cuts.Add(cursor); }
                pending=0;
                cursor+=s.TravelDistance;
            }
            else return false;
        }
        int n=initial.Count;
        if (n==0 || n>36) return false;
        var def=_world.Ingredients.First(i=>i.Id==SearchPolicy.PhantomSkirtId);
        var profile=IngredientPathProfile.For(def,count);
        var path=profile.Full;
        var axis=new Point2(1,0);
        var curve=PourRayTrack.Build(profile,axis,true);
        var seam=count==2 ? PourRayTrack.Build(profile,axis) : curve;
        float join=count==2 ? profile.AtGrind(source[0].GrindFraction).Length : 0;
        float min=profile.AtGrind(0).Length;
        if (cuts[0]>=(count==1 ? path.Length : join) || cursor<join+.01f) return false;
        int joint=cuts.FindLastIndex(t=>t<=join);
        float baseAngle=_world.BaseAngle;
        float room=Math.Max(.35f,HazardTree().SignedDistance(origin+_world.Physics.Offset.Rotate(baseAngle),out _)-
            _world.Physics.Radius-_world.Physics.Clearance-.05f);
        var pool=_lane.Shared.Pool!;
        int lower=_request.SkirtFloor(3).Grains;
        int best=plan.SaltGrains;
        var due=new TurnChoices(_request);
        float overshoot=Math.Max(0,Point2.Dot(stop-_target,_axis));
        var steps=new List<RecipeStep>();
        void Add(float grind)=>steps.Add(new RecipeStep(def.Id,def.Name,grind,"投料，保留路径",null,queueOnly:true));
        void Stir(float arc)=>steps.Add(new RecipeStep(def.Id,def.Name,0,"搅到标记处",null,
            RecipeAction.Stir,travelDistance:arc,stirToEnd:false));
        var q=new int[n];
        var a=new int[n];
        var x=new float[n];
        var random=new Random(31*best+_lane.Index*397+_lane.SkirtPass*1459);
        int Sign(int z)=>z>0 ? 1 : z<0 ? -1 : 0;
        int previous=-1;
        foreach (int part in new[] { 0,1,2,4,8,16,32,48,56,60,62,63,64 })
        {
            int cap=lower+(int)((long)(best-1-lower)*part/64);
            if (cap<lower || cap==previous) continue;
            previous=cap;
            for (int t=0;t<66;t++)
            {
                Check();
                if (pool.GoalGold(3)<count+best-.01) return true;
                initial.CopyTo(q);
                cuts.CopyTo(x);
                int i=random.Next(n),j=random.Next(n);
                int drop=best-cap;
                // Opposite paid turns can be shrunk together. Other
                // trials spend the remaining allowance on a different bend.
                if (t%4==0)
                {
                    float scale=(float)cap/best;
                    for (int k=0;k<n;k++) q[k]=(int)MathF.Round(q[k]*scale);
                }
                else
                {
                    int change=t%4==1 ? drop : (drop+1)/2;
                    int reduce=Sign(q[i])*Math.Min(change,Math.Abs(q[i]));
                    q[i]-=reduce;
                    if (t%4==2 && reduce*q[j]<0) q[j]+=Sign(reduce)*Math.Min(Math.Abs(reduce),Math.Abs(q[j]));
                    if (t%4==3) q[j]+=random.Next(-drop-2,drop+3);
                }
                if ((t&4)!=0 && n>1)
                {
                    int move=random.Next(-7,8);
                    q[i]+=move;
                    q[j]-=move;
                }
                int cost=0,heading=0;
                for (int k=0;k<n;k++) { cost+=Math.Abs(q[k]); a[k]=heading+=q[k]; }
                if (cost>cap) continue;
                float extra=t%3==0 ? 0 : t%3==1 ? overshoot :
                    Math.Max(0,overshoot+((float)random.NextDouble()-.5f)*2);
                var aim=_target+_axis*extra;
                float end=baseAngle+heading*unit;
                if (extra>0) end+=BrewingSimulator.PourRotation(aim,_target,origin,end,baseAngle,_world.PourDegreesPerUnit);
                if (cost+due.Due(end)>cap+.005f) continue;
                int pivot=t%3==0 ? 0 : random.Next(n+count-1);
                float span=(t%4) switch { 0=>.13f,1=>.55f,2=>2.2f,_=>0 };
                if (i!=pivot)
                {
                    float off=x[i]+span*(float)(random.NextDouble()-.5);
                    if (off>=(i>0 ? x[i-1]+.025f : 0) && off<(i+1==n ? cursor : x[i+1])-.025f &&
                        (count==1 || (off<=join)==(i<=joint))) x[i]=off;
                }
                var need=(aim-origin).Rotate(-heading*unit);
                Point2 coefficient=default;
                for (int k=0;k<n;k++)
                {
                    float before=k==0 ? 0 : (a[k-1]-heading)*unit;
                    float after=(a[k]-heading)*unit;
                    if (pivot==k)
                    {
                        coefficient=(k==0 ? default : axis.Rotate(before))-axis.Rotate(after);
                        continue;
                    }
                    var point=path.AtDistance(k>joint ? x[k]-join : x[k]);
                    need+=point.Rotate(after);
                    if (k!=0) need-=point.Rotate(before);
                }
                if (count==2)
                {
                    float at=(a[joint]-heading)*unit;
                    if (pivot==n) coefficient=axis.Rotate(at);
                    else need-=path.AtDistance(join).Rotate(at);
                }
                if (coefficient.Length<.00001f) continue;
                bool Test(float z,float y)
                {
                    float boundary=pivot==n ? y : join;
                    if (count==2 && (boundary<min || x[joint]>boundary+.0001f && pivot!=joint)) return false;
                    float At(int k)=>k==pivot ? y+(k>joint ? boundary : 0) :
                        x[k]+(k>joint ? boundary-join : 0);
                    float finish=boundary+z;
                    if (count==2 && (At(joint)>boundary || z<.02f)) return false;
                    for (int k=0;k<n;k++)
                        if ((k==n-1 ? finish : At(k+1))-At(k)<.02f) return false;
                    Check();
                    steps.Clear();
                    if (count==2) Add(profile.GrindAtArc(boundary));
                    Add(1);
                    float discard=At(0);
                    int strokes=(int)Math.Ceiling(discard/room);
                    for (int k=0;k<strokes;k++)
                    {
                        Stir(discard/strokes);
                        steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒回起点，保留后段",origin,
                            RecipeAction.Pour,baseAngle));
                    }
                    for (int k=0;k<n;k++)
                    {
                        if (q[k]!=0)
                        {
                            var item=q[k]>0 ? moon : sun;
                            steps.Add(new RecipeStep(item.Id,item.Name,0,"转动剩余曲线",null,
                                RecipeAction.Salt,amount:Math.Abs(q[k])));
                        }
                        Stir((k==n-1 ? finish : At(k+1))-At(k));
                    }
                    _skirtGrainLimit=cap;
                    try { OfferSkirt(steps); }
                    finally { _skirtGrainLimit=null; }
                    return pool.GoalGold(3)<count+best-.01;
                }
                if (curve.VisitPoint(pivot==n ? seam : curve,need,coefficient,Test)) return true;
            }
        }
        return false;
    }
}
