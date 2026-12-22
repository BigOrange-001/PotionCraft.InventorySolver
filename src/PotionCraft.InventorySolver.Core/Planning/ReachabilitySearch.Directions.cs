using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Max-plus distance transform on the circle of headings. The price
    // of changing direction is linear in each direction. Two sweeps
    // with wraparound replace the quadratic scan over previous angles.
    internal static void PropagateAngles(float[] score,int[] from,float positive,float negative)
    {
        int n=score.Length;
        for (int i=0;i<n;i++) from[i]=i;
        void Sweep(int i,int step,float penalty)
        {
            for (int k=0;k<2*n;k++)
            {
                int next=i+step;
                if (next==n) next=0;
                else if (next<0) next=n-1;
                var value=score[i]-penalty;
                if (value>score[next])
                {
                    score[next]=value;
                    from[next]=from[i];
                }
                i=next;
            }
        }
        Sweep(0,1,positive);
        Sweep(0,-1,negative);
    }

    // Retain only settled stops from the current query. The cheapest
    // partial chain and the best prospect at a given piece count can
    // have different locations, so sample both.
    private Prefix? SelectDirectionStart(int lane,int round,Random rng)
    {
        var pool=_lane.Shared.Pool!;
        int cap=Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients);
        if (cap<2) return null;
        var plans=Enumerable.Range(2,cap-1).Select(i=>pool.At(i)?.Plan).OfType<RecipePlan>()
            .Where(p=>p.PredictedTier==3 && p.MaterialCost?.Complete==true)
            .OrderBy(p=>p.MaterialCost!.Added).ToArray();
        if (plans.Length==0) return null;
        var plan=plans[(lane+round)%3!=0 ? 0 : rng.Next(plans.Length)];
        var bank=_lane.Shared.Samples;
        var choices=Anchors(plan,plan.IngredientCount-1,default);
        if (bank!=null && (choices.Count==0 || (lane+round)%3!=1))
        {
            int x=Approaches.Bin(_target.X),y=Approaches.Bin(_target.Y);
            for (int i=x-35;i<=x+35;i++)
            for (int j=y-35;j<=y+35;j++)
                if (bank.At(i,j) is {} p && p.Depth<cap &&
                    WorthTrying(p.Depth+1,p.Cost+_materials[0].Price,pool)) choices.Add(p);
        }
        if (choices.Count==0) return null;
        var turns=new TurnChoices(_request);
        double min=double.PositiveInfinity;
        Prefix? selected=null;
        foreach (var p in choices)
        {
            var distance=p.Position.DistanceTo(_target);
            if (distance<1 || distance>33) continue;
            double price=p.Cost+Math.Max(_materials[0].Price,1.4*distance)+turns.Due(p.Angle);
            double bound=pool.GoalGold(_goal,p.Depth+1);
            double score=(lane+round)%3==0 ? price/(double.IsFinite(bound) ? bound : 1.5*price)+rng.NextDouble()*.32 :
                price+rng.NextDouble()*10;
            if (score<min) { selected=p; min=score; }
        }
        return selected;
    }

    // For one direction and one salt price, find a sequence of rotations
    // maximizing projected displacement minus salt spend. The number of
    // turns is an output. The discrete steering here is only an initializer
    // for continuous joint refinement and physical replay, never a bound.
    private void PlanDirections(bool suffix)
    {
        if (_materials.Length==0 || _options.MaxIngredients<1) return;
        var brew=_request.Snapshot.Brew!;
        if (brew.Position.DistanceTo(_world.BasePosition)>.0001f ||
            Math.Abs(TierRules.DeltaAngle(brew.Angle,_world.BaseAngle))>.0001f) return;
        var pool=_lane.Shared.Pool!;
        var rotation=_world.Salts;
        var degree=rotation.MoonDeltaDegrees;
        if (degree<.01f || Math.Abs(degree+rotation.SunDeltaDegrees)>1e-6f) return;
        int cycle=(int)Math.Round(360/degree);
        if (Math.Abs(cycle*degree-360)>.001f || cycle<8 || cycle>4000) return;
        var stock=_request.Snapshot.Inventory;
        var moon=stock.FirstOrDefault(i=>i.Id==rotation.MoonId);
        var sun=stock.FirstOrDefault(i=>i.Id==rotation.SunId);
        if (sun==null || moon==null || sun.Count<1 || moon.Count<1) return;
        var turns=new TurnChoices(_request);
        var used=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var timer=Stopwatch.StartNew();
        double seconds=Math.Min(.39,.079*_options.BudgetSeconds);
        bool Stop() { Check(); return timer.Elapsed.TotalSeconds>=seconds; }
        int lane=_lane.Index/4;
        int round=_lane.Round;
        var rng=new Random(17891*round+2239*lane+(suffix ? 107 : 5));
        Prefix? root=suffix ? SelectDirectionStart(lane,round,rng) :
            new Prefix(brew.Position,Array.Empty<RecipeStep>(),used,0,brew.Health,brew.Angle);
        if (root==null) return;
        int depth=root.Depth+1;
        int leftPlus=AvailableDose(moon,root.Steps),leftMinus=AvailableDose(sun,root.Steps);
        var goal=_target-root.Position;
        var range=goal.Length;
        if (range<.001f) return;
        var index=_fitIndex??=_materials.ToDictionary(m=>m.Id,StringComparer.Ordinal);
        var items=_materials.Where(m=>!m.Path.Definition.IsTeleportation && CanAdd(root.Used,m,root.Cost) &&
            m.Path.Full.Length>=range-.04f && WorthTrying(depth,root.Cost+m.Price,pool) &&
            _order.TerminalMaterialsSatisfied(root.Used.Add(m.Id))).ToArray();
        if (items.Length==0) return;
        int unit=((lane+round)%3) switch { 0=>10,1=>20,_=>5 };
        if (cycle%unit!=0 || cycle/unit<8 || cycle/unit>256) return;
        int n=cycle/unit;
        var rot=new Point2[n];
        var due=new float[n];
        for (int j=0;j<n;j++)
        {
            float a=j*unit*degree;
            rot[j]=new Point2(1,0).Rotate(a);
            due[j]=turns.Due(root.Angle+a);
        }
        int Delta(int x,int y)
        {
            int steps=(y-x+n)%n;
            if (steps*moon.BasePrice>(n-steps)*sun.BasePrice) steps-=n;
            return steps*unit;
        }
        int first=rng.Next(items.Length);
        for (int pass=0;pass<10;pass++)
        for (int i=0;i<items.Length;i++)
        {
            if (Stop()) return;
            var item=items[(first+i)%items.Length];
            if (!WorthTrying(depth,root.Cost+item.Price,pool)) continue;
            float stride=.24f+.5f*(float)rng.NextDouble();
            int rows=Math.Clamp((int)MathF.Ceiling(item.Path.Full.Length/stride),2,160);
            float penalty=MathF.Pow(2,-5.3f+4.8f*(float)rng.NextDouble());
            float deviation=pass==0 ? 0 : ((float)rng.NextDouble()-.5f)*(pass%3==0 ? 130 : 53);
            Attempt(item,rows,penalty,(goal/range).Rotate(deviation));
        }

        void Attempt(Material m,int rows,float penalty,Point2 normal)
        {
            if (suffix) _stats.SuffixPrograms++;
            else _stats.DirectionPrograms++;
            var path=m.Path.Full;
            var score=new float[n];
            Array.Fill(score,float.NegativeInfinity);
            score[0]=0;
            var from=new int[n];
            var trace=new short[n*rows];
            var pos=new Point2[n]; var next=new Point2[n];
            var paid=new float[n]; var cost=new float[n];
            float step=path.Length/rows;
            int stop=0,heading=0;
            float best=float.PositiveInfinity;
            Point2 aim=default;
            Point2 previous=default;
            double budget=Math.Min(pool.GoalGold(_goal,depth),_options.GoldLimit)-root.Cost-m.Price;
            for (int r=0;r<rows;r++)
            {
                if ((r&15)==0 && Stop()) return;
                var p=path.AtDistance((r+1)*step);
                var delta=p-previous;
                previous=p;
                bool reset=!suffix && score[0]<0;
                if (reset)
                {
                    // Return to the base on the unrotated curve, discard
                    // all earlier salt. Replay must also survive the draw.
                    pos[0]=default;
                    score[0]=paid[0]=0;
                }
                PropagateAngles(score,from,penalty*unit*(float)moon.BasePrice,penalty*unit*(float)sun.BasePrice);
                for (int j=0;j<n;j++)
                {
                    int src=from[j];
                    trace[r*n+j]=(short)(reset && src==0 ? -1 : src);
                    var z=rot[j];
                    var move=new Point2(delta.X*z.X-delta.Y*z.Y,delta.X*z.Y+delta.Y*z.X);
                    score[j]+=Point2.Dot(normal,move);
                    var at=next[j]=pos[src]+move;
                    int d=Delta(src,j);
                    float fee=cost[j]=paid[src]+Math.Abs(d)*(float)(d>0 ? moon : sun).BasePrice;
                    if (fee+due[j]>=budget-1e-6) continue;
                    var projected=goal+_axis*Math.Max(0,Point2.Dot(_axis,at-goal));
                    float error=at.DistanceTo(projected);
                    if (error>Math.Min(4,range*.25f)) continue;
                    float loss=error+Math.Min(.04f,penalty*.12f)*(fee+due[j]);
                    if (loss>=best) continue;
                    best=loss;
                    stop=r+1;
                    heading=j;
                    aim=root.Position+projected;
                }
                (pos,next)=(next,pos);
                (paid,cost)=(cost,paid);
            }
            if (stop==0 || Stop()) return;
            var angles=new int[stop];
            int begin=0;
            for (int r=stop-1;r>=0;r--)
            {
                angles[r]=heading;
                heading=trace[r*n+heading];
                if (heading<0) { begin=r; break; }
            }
            var steps=new List<RecipeStep>(root.Steps);
            var atPoint=root.Position;
            var name=m.Path.Definition.Name;
            float angle=root.Angle;
            steps.Add(new RecipeStep(m.Id,name,1,"先投料",atPoint,expectedAngle:angle,queueOnly:true));
            if (begin>0)
            {
                var end=atPoint+path.AtDistance(begin*step);
                if (end.DistanceTo(atPoint)<.002f) return;
                steps.Add(new RecipeStep(m.Id,name,0,"搅至加水点",end,RecipeAction.Stir,angle,begin*step,false));
                steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                    "倒回起点",atPoint,RecipeAction.Pour,angle,end.DistanceTo(atPoint)));
            }
            heading=0;
            int plus=0,minus=0;
            for (int r=begin;r<stop;)
            {
                int count=Delta(heading,angles[r]);
                heading=angles[r];
                if (count!=0)
                {
                    if (count>0) plus+=count; else minus-=count;
                    if (plus>leftPlus || minus>leftMinus) return;
                    angle+=count*degree;
                    var salt=count>0 ? moon : sun;
                    steps.Add(new RecipeStep(salt.Id,salt.Name,0,"旋转剩余路径",atPoint,
                        RecipeAction.Salt,angle,amount:Math.Abs(count)));
                }
                int nextRow=r+1;
                while (nextRow<stop && angles[nextRow]==heading) nextRow++;
                atPoint+=(path.AtDistance(nextRow*step)-path.AtDistance(r*step)).Rotate(angle-root.Angle);
                steps.Add(new RecipeStep(m.Id,name,0,"搅至转折点",atPoint,RecipeAction.Stir,angle,
                    (nextRow-r)*step,nextRow==rows));
                r=nextRow;
            }
            if (plus+minus==0) return;
            if (suffix) _stats.SuffixTrials++;
            else _stats.DirectionTrials++;
            var actions=steps.ToArray();
            if (!Finish(actions,atPoint,angle) && !Fit(actions,index,actions.Length,rng,false,aim)) return;
            if (_hit!=null && pool.Publish(_request,_hit))
            {
                if (suffix) _stats.SuffixWins++;
                else _stats.DirectionWins++;
            }
            _hit=null;
        }
    }
}
