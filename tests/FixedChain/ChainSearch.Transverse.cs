// Reprice stretches of a live, accepted plan. The only way to seed a
// stretch is through an empty-queue state observed in this run's replay.
sealed partial class ChainSearch
{
    public long Batches,Pairs,Triples,Links,Joins;
    bool inBridge;
    RecipePlan? basis;
    readonly List<SpanGoal> spans=[];
    readonly record struct SpanGoal(Node Start,int Begin,int End,Point2 Aim,double Budget,double Priority);
    readonly record struct Leg(IngredientPathProfile Herb,float Grind,double Price,Point2 Tip);
    readonly record struct Chain(Leg A,Leg? B,Leg? C)
    {
        public double Cost=>A.Price+(B?.Price??0)+(C?.Price??0);
        public Point2 End=>A.Tip+(B?.Tip??default)+(C?.Tip??default);
        public Leg[] Parts=>C.HasValue?[A,B!.Value,C.Value]:B.HasValue?[A,B.Value]:[A];
    }

    bool WantsBridge()=>lane%3==2 && Attempts%6!=0 || lane==0 && Attempts%9==2;

    void Measure(RecipePlan plan)
    {
        spans.Clear();
        var points=new List<(Node node,int index)>();
        var price=0d;
        // Reconstruct the incumbent from its own original snapshot even when
        // the worker was last dispatched with another first-effect prefix.
        var n=Original();
        bool ready=!check.Shared;
        float low=n.Min;
        if(ready && req.RemainingPath.Length<.0001f)points.Add((n,0));
        var replay=RecipeReplay.Run(req,plan,correctFinalPour:false,onDamage:(_,v)=>low=Math.Min(low,v),
            observe:(i,p,angle,h,r)=>{
                var step=plan.Steps[i];
                if(step.Action==RecipeAction.Collect)ready=true;
                if(step.Action==RecipeAction.Ingredient)price+=check.Prices.Price(step.IngredientId);
                low=Math.Min(low,h);
                n=new Node(p,angle,h,low,n.Salt+(step.Action==RecipeAction.Salt?step.Amount:0),angle,n,step,price);
                if(ready && r<.0001f && i+1<plan.Steps.Count && plan.Steps[i+1].Action==RecipeAction.Ingredient)
                    points.Add((n,i+1));
            });
        basis=plan;
        if(!replay.Success || replay.MinimumHealth<check.Floor)return;
        for(int a=0;a<points.Count;a++)
        for(int b=a+1;b<=points.Count;b++)
        {
            bool final=b==points.Count;
            var start=points[a].node;
            var aim=final?goal:points[b].node.P;
            var delta=aim-start.P;
            var radial=start.P-w.BasePosition;
            double cap=(final?plan.MaterialCost!.Added:PriceOf(points[b].node))-PriceOf(start);
            if(cap<=catalog![0].price+.0001 || delta.Length<.3f)continue;
            var side=Math.Abs(Point2.Cross(radial,delta))/Math.Max(1,radial.Length);
            double weight=(.2+side/delta.Length)*Math.Min(18,side+1.2)
                *Math.Min(1.5,cap/(delta.Length*1.8+1))/(1+.085*Math.Max(0,delta.Length-19));
            if(final)weight*=.58;
            spans.Add(new(start,points[a].index,final?plan.Steps.Count-1:points[b].index,aim,cap,weight));
        }
    }

    // Distance left after the best free pull on either end or between
    // throws. In the fixed-angle model a series of pulls removes a convex
    // combination of vectors from the base to points on the unshifted path.
    static float ConeMiss(Point2 need,Point2 x,Point2 y)
    {
        var det=Point2.Cross(x,y);
        if(Math.Abs(det)>1e-5f)
        {
            var u=Point2.Cross(need,y)/det;
            var v=Point2.Cross(x,need)/det;
            if(u>=0 && v>=0 && u+v<=1)return 0;
        }
        static float Segment(Point2 q,Point2 a)
        {
            var f=Math.Clamp(Point2.Dot(q,a)/Math.Max(.000001f,Point2.Dot(a,a)),0,1);
            var d=q-a*f;
            return Point2.Dot(d,d);
        }
        return MathF.Sqrt(Math.Min(Segment(need-x,y-x),Math.Min(Segment(need,x),Segment(need,y))));
    }

    static float Error(Chain c,Point2 from,Point2 required)
    {
        var need=c.End-required;
        var to=from+c.End;
        var x=from+c.A.Tip;
        float miss=ConeMiss(need,from,to);
        if(c.B.HasValue && miss>0)
            miss=Math.Min(miss,Math.Min(ConeMiss(need,from,x),ConeMiss(need,x,to)));
        return miss+.035f*need.Length;
    }

    // Propose joint displacement before spending any time in the physical
    // simulator. Keep distinct recipes, including both orders of each pair.
    List<Chain> Propose(SpanGoal span)
    {
        var required=span.Aim-span.Start.P;
        var from=span.Start.P-w.BasePosition;
        var menu=new List<Leg>();
        double minimum=double.PositiveInfinity;
        foreach(var (herb,price) in catalog!)
        {
            if(herb.Definition.IsTeleportation || price>=span.Budget-.0001)continue;
            minimum=Math.Min(minimum,price);
            foreach(var t in herb.Templates)menu.Add(new(herb,t.Grind,price,t.Path.End));
            float g=rng.NextSingle();
            menu.Add(new(herb,g,price,herb.EndAtGrind(g)));
        }
        var recipes=new Dictionary<(IngredientPathProfile,IngredientPathProfile?,IngredientPathProfile?),(Chain c,double rank)>();
        float jitter=.07f+.45f*rng.NextSingle();
        double unit=1.6+4*rng.NextDouble();
        void Rate(Chain c)
        {
            var error=Error(c,from,required);
            double score=c.Cost+unit*error+jitter*rng.NextSingle();
            var key=(c.A.Herb,c.B?.Herb,c.C?.Herb);
            if(!recipes.TryGetValue(key,out var prev) || score<prev.rank)recipes[key]=(c,score);
        }
        foreach(var a in menu)
        {
            if(check.Expired)return [];
            Rate(new(a,null,null));
            if(a.Price+minimum>=span.Budget-.0001)continue;
            foreach(var b in menu)
            {
                if(a.Price+b.Price>=span.Budget-.0001)continue;
                Rate(new(a,b,null));
            }
        }
        // Extend promising pairs with a third link and allow it on either end.
        var heads=recipes.Values.Where(t=>t.c.B.HasValue && t.c.Cost+minimum<span.Budget-.0001)
            .OrderBy(t=>t.rank+3*rng.NextDouble()).Take(45).ToArray();
        foreach(var (pair,_) in heads)
        foreach(var c in menu)
        {
            if(pair.Cost+c.Price>=span.Budget-.0001)continue;
            Rate(pair with {C=c});
            Rate(new(c,pair.A,pair.B));
        }
        var sorted=recipes.Values.OrderBy(t=>t.rank).ToArray();
        var choices=sorted.Take(5).Concat(sorted.Skip(5).Take(30).OrderBy(t=>rng.Next()).Take(4))
            .Concat(sorted.OrderBy(t=>Error(t.c,from,required)+rng.NextSingle()*.28f).Take(7))
            .Select(t=>t.c).Distinct().ToList();
        return choices;
    }

    // Coordinate minimization on the original curves. A common shift does
    // not require the individual endpoints to be near a discrete template.
    Chain Refine(Chain chain,SpanGoal span)
    {
        var from=span.Start.P-w.BasePosition;
        var required=span.Aim-span.Start.P;
        int size=chain.C.HasValue?3:chain.B.HasValue?2:1;
        float scale=.3f;
        for(int round=0;round<5;round++,scale*=.44f)
        {
            int first=rng.Next(size);
            for(int k=0;k<size;k++)
            {
                int i=(k+first)%size;
                var l=i==0?chain.A:i==1?chain.B!.Value:chain.C!.Value;
                float best=Error(chain,from,required);
                for(int j=-4;j<=4;j++)
                {
                    if(j==0)continue;
                    float grind=Math.Clamp(l.Grind+scale*j*.25f,0,1);
                    var q=l with {Grind=grind,Tip=l.Herb.EndAtGrind(grind)};
                    var test=i==0?chain with {A=q}:i==1?chain with {B=q}:chain with {C=q};
                    float loss=Error(test,from,required);
                    if(loss<best){chain=test;best=loss;}
                }
            }
        }
        return chain;
    }

    // At each arc decide how much of the needed radial correction to take
    // now. A later draw scales the earlier draw, so its factor is (1-v).
    IEnumerable<Node> Steer(Node n,Polyline tail,Point2 aim)
    {
        var axis=n.P-w.BasePosition;
        float radius=axis.Length;
        if(radius<.04f)yield break;
        var rotation=n.A-n.Reference;
        var last=tail.End.Rotate(rotation);
        var need=n.P+last-aim;
        var straight=Math.Clamp(Point2.Dot(need,axis)/radius,0,radius);
        float best=0,error=float.PositiveInfinity;
        for(int i=1;i<=5;i++)
        {
            var x=axis+tail.AtDistance(tail.Length*i/5f).Rotate(rotation);
            float det=Point2.Cross(axis,x);
            if(Math.Abs(det)<1e-5f)continue;
            float u=Point2.Cross(need,x)/det,v=Point2.Cross(axis,need)/det;
            if(v>=1)continue;
            var d=Math.Clamp(u/(1-v),0,1);
            var f=Math.Clamp(v,0,1);
            var miss=(need-x*f-axis*(d*(1-f))).Length;
            if(miss<error){error=miss;best=d*radius;}
        }
        // Include the edges of the legal interval when a wall prevents
        // applying the desired pull in one step.
        float top=Math.Max(best,straight);
        if(top<.05f)top=Math.Min(radius,.15f+1.5f*rng.NextSingle());
        var far=Pull(n,top);
        if(far==null)
        {
            float left=0,right=top;
            while(right-left>.055f)
            {
                var mid=(left+right)*.5f;
                if(Pull(n,mid) is {} possible){left=mid;far=possible;}
                else right=mid;
            }
            top=left;
        }
        if(far!=null)yield return far;
        if(best<top-.03f && Pull(n,best) is {} exact)yield return exact;
        if(straight<top-.03f && Pull(n,straight) is {} near)yield return near;
        if(top>.1f && Pull(n,top*(.07f+.86f*rng.NextSingle())) is {} midDraw)yield return midDraw;
        if(top>1 && Pull(n,.1f+Math.Min(top-.1f,1.5f)*rng.NextSingle()) is {} small)yield return small;
    }

    float ReachError(Node n,Polyline tail,Point2 aim)
    {
        var from=n.P-w.BasePosition;
        var rotation=n.A-n.Reference;
        var tip=tail.End.Rotate(rotation);
        var need=n.P+tip-aim;
        float miss=ConeMiss(need,from,from+tip);
        if(miss>.02f)
        {
            var mid=from+tail.AtDistance(tail.Length*.5f).Rotate(rotation);
            miss=Math.Min(miss,Math.Min(ConeMiss(need,from,mid),ConeMiss(need,mid,from+tip)));
        }
        return miss+.05f*need.Length+.08f*(1-n.Hp)+Math.Max(0,.06f-n.Min)*4;
    }

    void Join(List<Node> landings,SpanGoal span,RecipePlan plan)
    {
        var ready=new List<Node>();
        foreach(var n in landings)
        {
            ready.Add(n);
            var u=w.BasePosition-n.P;
            var length=u.Length;
            if(length<.02f)continue;
            float d=Point2.Dot(span.Aim-n.P,u)/length;
            if(d>.01f && Pull(n,d) is {} q)ready.Add(q);
        }
        var diverse=new HashSet<(int,int,int)>();
        var frontier=new List<Node>();
        foreach(var n in ready.OrderBy(n=>n.P.DistanceTo(span.Aim)+Math.Max(0,.04f-n.Min)*5))
        {
            if(check.Expired || check.Best!=plan)return;
            if(!diverse.Add(((int)MathF.Round(n.P.X*15),(int)MathF.Round(n.P.Y*15),(int)MathF.Round(n.Hp*4))))continue;
            frontier.Add(n);
            Inspect(n);
            if(span.End<plan.Steps.Count-1 && n.P.DistanceTo(span.Aim)<.55f)
            {
                Joins++;
                var stack=new Stack<RecipeStep>();
                for(var it=n;it?.Step!=null;it=it.Prev)stack.Push(it.Step);
                // Only the prefix before the old stretch is reused. The full
                // suffix must pass the same replay and stress tests again.
                var steps=stack.Concat(plan.Steps.Skip(span.End)).ToArray();
                check.Try(steps,lane,"cross-splice");
            }
            if(frontier.Count>=6)break;
        }
        if(frontier.Count==0)return;
        OfferSweep(frontier);
        Marks().Offer(this,frontier);
    }

    void Drive(Chain chain,SpanGoal span,RecipePlan plan,bool deep)
    {
        var root=span.Start;
        var tail=Polyline.Empty;
        foreach(var leg in chain.Parts)
        {
            var id=leg.Herb.Definition.Id;
            root=root.Next(new RecipeStep(id,id,leg.Grind,"",root.P,RecipeAction.Ingredient,root.A,queueOnly:true),
                root.Hp,root.Hp) with {Paid=root.Paid+leg.Price};
            tail=tail.Append(leg.Herb.AtGrind(leg.Grind));
        }
        if(tail.Length<.01f)return;
        Links++;
        if(chain.C.HasValue)Triples++;
        else if(chain.B.HasValue)Pairs++;
        // One or two exact pulls are cheap to try. Their straight-line
        // approach can still die, so also explore interior interruptions.
        var exact=new List<Node>();
        if(Stir(root,tail,true) is {} raw)exact.Add(raw);
        float gap=WaterEnvelope.NearestDraw(tail,root.P,w.BasePosition,span.Aim,out var cursor,out var draw);
        if(gap<1.2f && Cut(root,tail,cursor) is {} c && Pull(c.N,draw) is {} drawn &&
            Stir(drawn,c.Remaining,true) is {} single)exact.Add(single);
        if(deep && gap<2 && new WaterEnvelope(tail).Pair(root.P,w.BasePosition,span.Aim,out var x,out var f,out var y,out var g)
            && Cut(root,tail,x) is {} one && Pull(one.N,f*one.N.P.DistanceTo(w.BasePosition)) is {} left &&
            Cut(left,one.Remaining,y-x) is {} two && Pull(two.N,g*two.N.P.DistanceTo(w.BasePosition)) is {} right &&
            Stir(right,two.Remaining,true) is {} pair)exact.Add(pair);
        if(exact.Count>0)Join(exact,span,plan);
        if(!deep)return;

        var front=new List<Node>{root};
        float stride=.45f+1.65f*rng.NextSingle();
        int breadth=rng.Next(5,11);
        while(!check.Expired && check.Best==plan && front.Count>0 && tail.Length>.001f)
        {
            var options=new List<Node>();
            foreach(var n in front)
            {
                options.Add(n);
                options.AddRange(Steer(n,tail,span.Aim));
                if(rng.Next(7)==0)options.AddRange(PullRange(n,tail.End.Rotate(n.A-n.Reference)));
            }
            if(rng.Next(3)!=0)SweepGates(options,tail,3);
            var next=new List<Node>();
            float dist=Math.Min(tail.Length,stride*(.6f+.9f*rng.NextSingle()));
            while(!check.Expired)
            {
                bool end=dist>=tail.Length-.08f;
                var path=end?tail:tail.Prefix(dist);
                foreach(var n in options)
                {
                    if(check.Expired || check.Best!=plan)return;
                    if(span.End==plan.Steps.Count-1 || n.P.DistanceTo(goal)<req.ContactRadius+path.Length)
                        ProbeGoal(n,path);
                    if(Stir(n,path,end) is {} s)next.Add(s);
                }
                if(next.Count>0 || dist<.2f)break;
                dist*=.5f;
            }
            if(next.Count==0 || check.Expired)return;
            if(dist>=tail.Length-.08f)
            {
                Join(next,span,plan);
                return;
            }
            tail=tail.TailRelative(dist);
            front.Clear();
            var seen=new HashSet<(int,int,int)>();
            foreach(var n in next.OrderBy(n=>ReachError(n,tail,span.Aim)+rng.NextSingle()*.17f))
            {
                if(!seen.Add(((int)Math.Round(n.P.X*5),(int)Math.Round(n.P.Y*5),(int)(n.Hp*3))))continue;
                front.Add(n);
                if(front.Count==breadth)break;
            }
            if(front.Count>0 && rng.Next(5)==0)Archive.Offer(this,new(front[0],tail));
        }
    }

    bool Bridge(RecipePlan plan)
    {
        catalog??=new MaterialChainPlanner(req,field).Stock
            .Select(p=>(p,check.Prices.Price(p.Definition.Id))).ToArray();
        if(catalog.Length==0)return false;
        if(basis!=plan)Measure(plan);
        if(spans.Count==0)return false;
        var span=spans[rng.Next(spans.Count)];
        if(rng.Next(5)!=0)
        {
            double lottery=rng.NextDouble()*spans.Sum(s=>s.Priority*s.Priority);
            foreach(var s in spans)
            {
                lottery-=s.Priority*s.Priority;
                if(lottery<=0){span=s;break;}
            }
        }
        var options=Propose(span);
        if(options.Count==0)return false;
        inBridge=true;
        try
        {
            Attempts++;
            Batches++;
            saltLimit=int.MaxValue;
            costWeight=.3f+.7f*rng.NextSingle();
            int index=0;
            foreach(var candidate in options)
            {
                if(check.Expired || check.Best!=plan)break;
                var tuned=Refine(candidate,span);
                if(tuned!=candidate)Drive(candidate,span,plan,false);
                if(check.Expired || check.Best!=plan)break;
                Drive(tuned,span,plan,index++<3 || rng.Next(3)==0);
            }
            return true;
        }
        finally{inBridge=false;}
    }
}
