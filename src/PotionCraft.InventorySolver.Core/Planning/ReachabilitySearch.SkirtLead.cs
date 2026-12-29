using System;
using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A solution with one fewer throw supplies a geometry seed only.
    // Consume the extra curve with short radial returns, and let its
    // final chord replace part of the steering on the original approach.
    // A full return gives a legal fallback even with a very narrow gate.
    private void SkirtLead(int count,IReadOnlyList<RecipeStep> source)
    {
        Check();
        var pool=_lane.Shared.Pool!;
        var def=_world.Ingredients.FirstOrDefault(i=>i.Id==SearchPolicy.PhantomSkirtId && !i.IsTeleportation);
        if (def==null || _order.Forbidden(def.Id) || source.Count<2) return;
        var origin=_world.BasePosition;
        float initial=_world.BaseAngle;
        var profile=IngredientPathProfile.For(def,count);
        var room=Math.Max(.35f,HazardTree().SignedDistance(origin+_world.Physics.Offset.Rotate(initial),out _)-
            _world.Physics.Radius-_world.Physics.Clearance-.05f);
        var steps=new List<RecipeStep>(source.Count+24);
        void Stir(float amount,bool end)=>steps.Add(new RecipeStep(def.Id,def.Name,0,"搅到标记处",null,
            RecipeAction.Stir,travelDistance:amount,stirToEnd:end));
        void Lead(float grind,float arc,float shift)
        {
            steps.Clear();
            steps.Add(new RecipeStep(def.Id,def.Name,grind,"投料，保留路径",null,queueOnly:true));
            var parts=(int)Math.Ceiling((arc-shift)/room);
            for (int j=0;j<parts;j++)
            {
                Stir((arc-shift)/parts,shift==0 && j==parts-1);
                steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,"倒回起点，保留后段",origin,
                    RecipeAction.Pour,initial));
            }
            if (shift>0) Stir(shift,true);
        }
        int last=source.Count-1;
        while (last>0 && source[last].Action is RecipeAction.Salt or RecipeAction.Collect) last--;
        int grains=source.Where(s=>s.Action==RecipeAction.Salt).Sum(s=>s.Amount);
        if (grains+count<pool.GoalGold(3))
        {
            Lead(0,profile.AtGrind(0).Length,0);
            for (int i=0;i<=last;i++) steps.Add(source[i]);
            OfferSkirt(steps);
        }
        var salts=_world.Salts;
        float unit=salts.MoonDeltaDegrees;
        if (count!=2 || grains==0 || !_request.AllowRotationSalts || _order.ForbidsSalts ||
            unit<.001f || Math.Abs(unit+salts.SunDeltaDegrees)>1e-6f ||
            Math.Abs(MathF.Round(360/unit)*unit-360)>.0001f ||
            source[0].Action!=RecipeAction.Ingredient || !source[0].QueueOnly) return;
        var stock=_request.Snapshot.Inventory;
        var moon=stock.FirstOrDefault(i=>i.Id==salts.MoonId);
        var sun=stock.FirstOrDefault(i=>i.Id==salts.SunId);
        if (sun==null || moon==null) return;
        void Salt(int n)
        {
            if (n==0) return;
            var item=n>0 ? moon : sun;
            steps.Add(new RecipeStep(item.Id,item.Name,0,"转动剩余曲线",null,RecipeAction.Salt,amount:Math.Abs(n)));
        }
        var arcs=new List<float>();
        var headings=new List<float>();
        int spin=0,paid=0,k=1;
        float length=0;
        for (;k<=last;k++)
        {
            var s=source[k];
            if (s.Action==RecipeAction.Salt)
            {
                paid+=s.Amount;
                spin+=s.IngredientId==moon.Id ? s.Amount : -s.Amount;
            }
            else if (s.Action==RecipeAction.Stir)
            {
                length+=s.TravelDistance;
                if (headings.Count>0 && headings[^1]==spin) arcs[^1]=length;
                else { arcs.Add(length); headings.Add(spin); }
            }
            else break;
        }
        bool warp=k<=last && source[k].Action==RecipeAction.Vortex;
        if (k<=last && !warp || arcs.Count==0 || arcs.Count>48 || source[k-1].Action!=RecipeAction.Stir) return;
        var target=_target;
        float radius=0;
        int next=k+1;
        if (warp)
        {
            var gate=_world.Map.Vortexes.FirstOrDefault(v=>"vortex:"+v.Id==source[k].IngredientId);
            if (gate==null) return;
            target=gate.ColliderCenter-_world.Physics.Offset.Rotate(initial+spin*unit);
            radius=Math.Max(0,gate.ColliderRadius+_world.Physics.Radius-.06f);
            for (;next<=last && source[next].Action==RecipeAction.Salt;next++)
            {
                var s=source[next];
                paid+=s.Amount;
                spin+=s.IngredientId==moon.Id ? s.Amount : -s.Amount;
            }
        }
        else paid=grains;
        if (paid==0 || count+grains-paid>=pool.GoalGold(3)) return;
        float aim=warp ? spin : TierRules.DeltaAngle(initial,_request.Target.Rotation)/unit;
        var tail=profile.AtGrind(source[0].GrindFraction);
        if (length>tail.Length+.001f) return;
        var fit=new BendFit(this,new SkirtArc(tail),arcs.ToArray(),headings.ToArray(),warp);
        var due=new TurnChoices(_request);
        for (int test=0;test<128;test++)
        {
            Check();
            if (count+grains-paid>=pool.GoalGold(3)) break;
            float grind=(test*7%23)/22f;
            var path=profile.AtGrind(grind);
            float shift=Math.Min(path.Length,.3f+test%8*.88f);
            var offset=path.End-path.AtDistance(path.Length-shift);
            int step=9+test%5*17;
            fit.Fit(target-origin-offset,radius,aim,step,0,0,22,(cuts,doses)=>{
                int correction=0,turns=0;
                float sum=count+grains-paid;
                foreach (int d in doses) { sum+=Math.Abs(d); turns+=d; }
                if (warp)
                {
                    correction=(int)MathF.Round(TierRules.DeltaAngle(turns*unit,spin*unit)/unit);
                    sum+=Math.Abs(correction);
                }
                else sum+=due.Due(initial+turns*unit);
                if (sum>=pool.GoalGold(3)-.0001) return false;
                Lead(grind,path.Length,shift);
                steps.Add(source[0]);
                for (int j=0;j<cuts.Length;j++)
                {
                    Salt(doses[j]);
                    Stir(cuts[j]-(j==0 ? 0 : cuts[j-1]),false);
                }
                if (warp)
                {
                    steps.Add(source[k]);
                    Salt(correction);
                    for (int j=next;j<=last;j++) steps.Add(source[j]);
                }
                OfferSkirt(steps);
                return true;
            });
        }
    }
}
