using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;

internal sealed partial class SkirtBuffer
{
    // A pair can miss its first tier even though the last turn is optimal.
    // Move an integer turn across the capture, optionally undoing it before
    // the next stroke. Adjacent opposite doses cancel in the zero-offset
    // model. The resulting shorter script still needs a full replay.
    private RecipeStep[] MoveDose(RecipeStep[] script,int at,int before,int after)
    {
        var seq=new List<RecipeStep>();
        int dose=0;
        void Flush()
        {
            if(dose!=0) seq.Add(new RecipeStep(dose>0 ? moon : sun,"",0,"",null,RecipeAction.Salt,amount:Math.Abs(dose)));
            dose=0;
        }
        for(int i=0;i<script.Length;i++)
        {
            var s=script[i];
            if(s.Action==RecipeAction.Salt && (s.IngredientId==moon || s.IngredientId==sun))
            {
                dose+=s.IngredientId==moon ? s.Amount : -s.Amount;
                continue;
            }
            if(i==at) dose+=before;
            Flush();
            seq.Add(s);
            if(i==at) dose+=after;
        }
        Flush();
        return seq.ToArray();
    }

    private void RefineCaptures(RecipeStep[] seed,Func<bool> stop)
    {
        if(r.World.Physics.Offset.Length>1e-6f || Math.Abs(unit+r.World.Salts.SunDeltaDegrees)>.00001f) return;
        var batch=new List<RecipeStep[]>{seed};
        for(int i=0;i<seed.Length;i++)
        {
            if(seed[i].Action!=RecipeAction.Collect) continue;
            foreach(int change in new[]{-1,1,-2,2,-3,3,-4,4})
            foreach(var payback in i==seed.Length-1 ? new[]{0} : new[]{-change,0,-Math.Sign(change)})
            {
                var shifted=MoveDose(seed,i,change,payback);
                if(Price(shifted)>cap || Price(shifted)<floor) continue;
                batch.Add(shifted);
                Test(shifted);
            }
        }
        foreach(var s in batch)
        {
            if(stop()) return;
            Recenter(s,7,stop);
        }
        if(targets.Length==1 || buffer!=null && buffer.Cost<=floor+SkirtClearance.ExtraGrains) return;
        // Two captures may both need a small extra dose. Reduce a turn
        // *between* the stops, pay for the marginal angle with those grains,
        // and refit the affected waypoints before judging the complete plan.
        foreach(var s in batch.OrderBy(_=>random.Next()))
        {
            if(stop()) return;
            for(int i=0;i<s.Length;i++)
            {
                if(s[i].Action!=RecipeAction.Salt || s[i].Amount<2) continue;
                foreach(int cut in new[]{1,2,3,5,9,15})
                {
                    if(stop()) return;
                    if(cut>=s[i].Amount) continue;
                    var t=(RecipeStep[])s.Clone();
                    t[i]=Edit(t[i],amount:t[i].Amount-cut);
                    Test(t);
                    Recenter(t,6,stop);
                    if(i+1>=s.Length || s[i+1].Action==RecipeAction.Collect) continue;
                    int pick=Array.FindIndex(t,i+1,x=>x.Action==RecipeAction.Collect);
                    if(pick<0) continue;
                    foreach(int direction in new[]{-1,1})
                    {
                        var paired=MoveDose(t,pick,direction*Math.Min(cut,3),0);
                        if(Price(paired)<=cap) Recenter(paired,5,stop);
                    }
                }
            }
        }
    }

    private readonly record struct Capture(int Index,int Prior,Point2 At,float Angle,float Gap);
    private Capture? Barrier(RecipeStep[] steps,bool center=false)
    {
        var plan=Plan(steps,Price(steps));
        int prior=-1;
        Capture? first=null;
        int observed=0;
        var result=RecipeReplay.RunObserved(r,plan,simulator:sim,correctFinalPour:false,observe:(i,p,a,_,_)=>{
            if(steps[i].Action!=RecipeAction.Collect) return;
            var check=new SkirtClearance(r,plan);
            check.Observe(i,p,a,0,0);
            float gap=Math.Min(check.PowerGap,check.ContactGap*.2f);
            if(first==null && gap<(center ? .01996f : SkirtClearance.Power*1.04f)) first=new Capture(i,prior,p,a,gap);
            observed=i+1;
            prior=i;
        });
        visits++;
        if(!result.Success && (observed!=result.FailedAt || result.Failure!="Collect")) return null;
        return first;
    }

    // Project a marginal capture into the interior of the requested tier.
    // Fit several grind amounts, strokes and pours together, using a 2x2
    // damped least-squares system. Recompute the Jacobian after each step.
    private void Recenter(RecipeStep[] input,int passes,Func<bool> stop,bool center=false)
    {
        if(Price(input)>cap || Price(input)<floor) return;
        var script=(RecipeStep[])input.Clone();
        for(int round=0;round<passes && !stop();round++)
        {
            if(Barrier(script,center) is not {} b) { Test(script); return; }
            var target=r.Compound?.Find(script[b.Index].IngredientId)??end;
            var offset=b.At-target.Target.Position;
            float d=offset.Length;
            float angle=TierRules.DeltaAngle(b.Angle,target.Target.Rotation);
            var rules=r.World.Tiers;
            float desired=target.Tier switch {
                1 => rules.Middle-.004f,
                2 => rules.RawPower(d,angle)>(1+rules.Middle)/2 ? .998f : rules.Middle+.002f,
                _ => 1.0017f
            };
            float lo=0,hi=target.Radius-.011f;
            for(int k=0;k<18;k++)
            {
                float mid=(lo+hi)*.5f;
                if(rules.RawPower(mid,angle)>desired) lo=mid; else hi=mid;
            }
            if(center) lo=0;
            if(b.Gap<0 && Math.Abs(d-lo)>(center ? 4 : .25f)) return;
            var error=(d>1e-6f ? offset/d : new Point2(1,0))*(lo-d);
            if(error.Length<1e-6f) return;
            var variables=new List<(int slot,Point2 gradient)>();
            RecipeStep Apply(RecipeStep s,float delta) => s.Action==RecipeAction.Ingredient ?
                Edit(s,grind:Math.Clamp(s.GrindFraction+delta/30,0,1)) : Edit(s,travel:Math.Max(.0001f,s.TravelDistance+delta));
            float xx=.0001f,xy=0,yy=.0001f;
            for(int i=b.Index-1;i>b.Prior && variables.Count<16;i--)
            {
                var s=script[i];
                if(!center && s.Action==RecipeAction.Vortex) break;
                if(s.Action!=RecipeAction.Ingredient &&
                    (s.Action is not (RecipeAction.Stir or RecipeAction.Pour or RecipeAction.VortexArc) ||
                     s.Action==RecipeAction.Stir && (s.StirToEnd || s.AdaptiveStir) || s.TravelDistance<.002f)) continue;
                float h=center && d>.09f ? .022f : .0009f;
                float step=s.Action==RecipeAction.Ingredient && s.GrindFraction>.999f ? -h : h;
                script[i]=Apply(s,step);
                Point2? hit=null;
                RecipeReplay.RunObserved(r,Plan(script,Price(script)),simulator:sim,correctFinalPour:false,
                    observe:(k,p,_,_,_)=>{ if(k==b.Index) hit=p; });
                visits++;
                script[i]=s;
                if(hit is not {} pt) continue;
                var direction=(pt-b.At)/step;
                if(direction.Length<.01f || direction.Length>5) continue;
                variables.Add((i,direction));
                xx+=direction.X*direction.X;
                xy+=direction.X*direction.Y;
                yy+=direction.Y*direction.Y;
            }
            if(variables.Count==0) return;
            var correction=new Point2(yy*error.X-xy*error.Y,xx*error.Y-xy*error.X)/(xx*yy-xy*xy);
            bool progressed=false;
            for(float rate=1;rate>=.0625f;rate*=.5f)
            {
                var trial=(RecipeStep[])script.Clone();
                float radius=center ? .9f : .15f;
                foreach(var (slot,g) in variables)
                    trial[slot]=Apply(script[slot],Math.Clamp(Point2.Dot(g,correction),-radius,radius)*rate);
                var candidate=Test(trial);
                if(candidate?.Meets==true && (!center || candidate.Power>=.01996f)) return;
                if(Barrier(trial,center) is not {} next || next.Index<b.Index ||
                    next.Index==b.Index && next.Gap<=b.Gap+1e-7f) continue;
                script=trial;
                progressed=true;
                break;
            }
            if(!progressed) return;
        }
    }
}
