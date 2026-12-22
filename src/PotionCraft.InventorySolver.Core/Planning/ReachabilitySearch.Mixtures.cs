using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Separate the cost of a multiset from how it is brewed. Enumerate
    // unordered sets once. A fractional relaxation bounds how far the
    // remaining money can move the bottle along each supporting normal.
    // Only this straight-chain proposal uses these bounds. A vortex, a
    // turn or even a pull before the last grind may invalidate them.
    private void SearchMixtures()
    {
        if (_hasSwamp || _world.Physics.InstantRegeneration || _options.MemoryMiB<384 ||
            _world.Physics.Offset.Length>.00001f || _materials.Length==0) return;
        var root=_request.Snapshot.Brew!;
        if (Math.Abs(TierRules.DeltaAngle(root.Angle,_world.BaseAngle))>.00001f ||
            Math.Abs(TierRules.DeltaAngle(root.Angle,_request.Target.Rotation))>.001f) return;
        var shared=_lane.Shared;
        var pool=shared.Pool!;
        var cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        double limit=Math.Min(_options.GoldLimit,pool.GoalGold(3,cap));
        int slots=Math.Min(cap,10);
        if (slots<3 || !double.IsFinite(limit) || limit<3*_materials[0].Price) return;
        var clock=Stopwatch.StartNew();
        double duration=Math.Min(.74,_options.BudgetSeconds*.151);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=duration; }
        int pass=_lane.MixPass++;
        float inset=_tierInterior;
        var rng=new Random(4199+pass*7577+_lane.Index*1307);
        var demand=_target-root.Position;
        const int count=Support.Last+1;
        var normals=Enumerable.Range(0,count).Select(j=>Support.Normal(_axis,j)).ToArray();
        var required=normals.Select(x=>Point2.Dot(x,demand)).ToArray();
        var stock=new IngredientUsage(root.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var items=_materials.Where(m=>!m.Path.Definition.IsTeleportation &&
            m.Price+2*_materials[0].Price<=limit && CanAdd(stock,m,0)).ToArray();
        if (items.Length==0) return;
        var rate=new float[items.Length+1,count];
        var bonus=new float[items.Length+1,count];
        for (int i=items.Length-1;i>=0;i--)
        {
            var m=items[i];
            var hull=m.Envelope.Value;
            for (int k=0;k<count;k++)
            {
                rate[i,k]=Math.Max(rate[i+1,k],hull.Max[k]/(float)Math.Max(.00001,m.Price));
                bonus[i,k]=Math.Max(bonus[i+1,k],hull.Extra[k]);
            }
        }
        var sets=new List<(Material[] set,double price)>();
        var sum=new float[slots+1,count];
        var extra=new float[slots+1,count];
        var chain=new Material[slots];
        int probes=0;
        void Enumerate(int i,int depth,double price,IngredientUsage used)
        {
            if ((probes++&127)==0) Check();
            if (depth>=3)
            {
                int k=0;
                while (k<count && sum[depth,k]+extra[depth,k]+inset+.0005f>=required[k]) k++;
                if (k==count && _order.TerminalMaterialsSatisfied(used))
                {
                    var copy=new Material[depth];
                    Array.Copy(chain,copy,depth);
                    sets.Add((copy,price));
                }
            }
            if (depth==slots) return;
            float left=(float)(limit-price);
            for (int j=i;j<items.Length;j++)
            {
                var m=items[j];
                if (m.Price>left+.0001f || sets.Count>=4200 || probes>48000) return;
                for (int k=0;k<count;k++)
                    if (sum[depth,k]+Math.Max(extra[depth,k],bonus[j,k])+rate[j,k]*left+inset+.0005f<required[k])
                        return;
                if (!CanAdd(used,m,price)) continue;
                var hull=m.Envelope.Value;
                for (int k=0;k<count;k++)
                {
                    sum[depth+1,k]=sum[depth,k]+hull.Max[k];
                    extra[depth+1,k]=Math.Max(extra[depth,k],hull.Extra[k]);
                }
                chain[depth]=m;
                Enumerate(j,depth+1,price+m.Price,used.Add(m.Id));
            }
        }
        Enumerate(0,0,0,stock);
        if (sets.Count==0 || Stop()) return;
        Exposure field;
        lock (shared.HealthGate) field=shared.Damage ??= new Exposure(_world);
        sets.Sort((a,b)=>a.price.CompareTo(b.price));
        int lanes=Math.Max(1,(_lane.Count+1)/2);
        int lane=_lane.Index/2;
        int shift=pass==0 ? 0 : rng.Next(sets.Count);
        int stride=sets.Count>=lanes ? lanes : 1;
        int width=pass%3==0 ? 48 : pass%3==1 ? 190 : 380;
        if (sets.Count>200) width=Math.Min(width,pass%3==1 ? 92 : 28);
        for (int i=0;i<sets.Count && !Stop();i+=stride)
        {
            int index=(i+lane+shift)%sets.Count;
            var (list,price)=sets[index];
            if (price>=pool.GoalGold(3,cap)-.0001) continue;
            _stats.MixtureSets++;
            if (Brew(list)) return;
        }

        // A state retains its remaining multiset. Even at identical positions
        // different inventories have different future motion. The grid below
        // only limits this pass. Two free arcs are solved without that grid.
        bool Brew(Material[] set)
        {
            int n=set.Length;
            int size=1<<n;
            var supports=new float[size,count];
            var ready=new bool[size];
            float Slack(int mask,Point2 position)
            {
                if (!ready[mask])
                {
                    for (int j=0;j<count;j++)
                    {
                        float extension=0,value=0;
                        for (int m=0;m<n;m++)
                            if ((mask & (1<<m))!=0)
                            {
                                var h=set[m].Envelope.Value;
                                value+=h.Max[j];
                                extension=Math.Max(extension,h.Extra[j]);
                            }
                        supports[mask,j]=value+extension+inset;
                    }
                    ready[mask]=true;
                }
                var delta=_target-position;
                float least=1000;
                for (int j=0;j<count;j++)
                {
                    least=Math.Min(least,supports[mask,j]-Point2.Dot(normals[j],delta));
                    if (least<-.001f) break;
                }
                return least;
            }
            // At any cut on the current stroke the water displacement
            // translates all remaining segments equally. Clip its scalar
            // length against the remaining family's support inequalities.
            bool DrawRange(int mask,Point2 end,Point2 axis,ref float lo,ref float hi)
            {
                if (!ready[mask]) Slack(mask,end);
                var delta=_target-end;
                for (int j=0;j<count;j++)
                {
                    float c=Point2.Dot(normals[j],axis);
                    float slack=supports[mask,j]-Point2.Dot(delta,normals[j]);
                    if (c>.000001f) hi=Math.Min(hi,slack/c);
                    else if (c<-.000001f) lo=Math.Max(lo,slack/c);
                    else if (slack<0) return false;
                    if (lo>hi) return false;
                }
                return true;
            }
            int work=0;
            float bin=2.7f+(float)rng.NextDouble()*5;
            float hpWeight=.9f+(float)rng.NextDouble()*2.3f;
            var active=new List<MixPoint>{new(root.Position,root.Health,size-1,0)};
            var next=new Dictionary<(int,int,int),MixPoint>();
            int cuts=width<90 ? 8 : 15;
            int back=n>=4 && (pass+lane)%3!=0 ? 1+rng.Next(n-3) : 0;
            for (int depth=0;depth<n-2-back;depth++)
            {
                next.Clear();
                foreach (var prev in active)
                {
                    if ((work++&7)==0 && Stop()) return false;
                    for (int j=0;j<n;j++)
                    {
                        int bit=1<<j;
                        if ((prev.Mask&bit)==0 || j>0 && set[j-1]==set[j] && (prev.Mask&(bit>>1))!=0) continue;
                        var path=set[j].Path.Full;
                        var from=prev.Position;
                        float first=path.Length*set[j].Path.Definition.UngroundFraction;
                        float hp=prev.Health,worst=hp,last=0;
                        int mask=prev.Mask-bit;
                        for (int h=0;h<=cuts;h++)
                        {
                            float t=h==cuts ? path.Length : h==0 ? first :
                                first+(path.Length-first)*(h-.5f+(float)rng.NextDouble())/cuts;
                            if (worst>=-.012f) field.Accumulate(from,path,t,ref hp,ref worst,last);
                            bool interior=h==cuts || (h+lane+pass)%4==1;
                            if (worst<-.012f && !interior) continue;
                            last=t;
                            var endpoint=from+path.AtDistance(t);
                            void Keep(Point2 point,float health,float pour,float cut=0)
                            {
                                float s=Slack(mask,point);
                                if (s<-.001f) return;
                                float score=hpWeight*health+Math.Min(s,1)*.44f+Math.Min(s,3)*.08f+
                                    (float)rng.NextDouble()*.27f;
                                var key=(mask,(int)MathF.Round(point.X*bin),(int)MathF.Round(point.Y*bin));
                                if (next.TryGetValue(key,out var other) && other.Score>=score) return;
                                next[key]=new MixPoint(point,health,mask,score,prev,set[j],t,pour,cut);
                            }
                            if (worst>=-.012f) Keep(endpoint,hp,0);
                            if (!interior && (depth==0 || (h+lane+pass)%5!=0 || worst<-.012f)) continue;
                            var cut=interior ? t*(.03f+.94f*(float)rng.NextDouble()) : t;
                            var anchor=interior ? from+path.AtDistance(cut) : endpoint;
                            var ray=anchor-_world.BasePosition;
                            if (ray.Length<=.03f) continue;
                            var axis=ray/ray.Length;
                            float lo=.018f,hi=Math.Min(ray.Length,3.8f);
                            if (!DrawRange(mask,endpoint,axis,ref lo,ref hi)) continue;
                            var f=(float)rng.NextDouble();
                            float poured=lo+f*f*(hi-lo);
                            var shift=axis*poured;
                            float remaining=interior ? prev.Health : hp,low=remaining;
                            if (interior) field.Accumulate(from,path,cut,ref remaining,ref low);
                            if (low<-.012f) continue;
                            field.Line(anchor,anchor-shift,poured,ref remaining,ref low);
                            if (interior) field.Accumulate(from-shift,path,t,ref remaining,ref low,cut);
                            if (low>=-.012f) Keep(endpoint-shift,remaining,poured,interior ? cut : 0);
                        }
                    }
                }
                if (next.Count==0) return false;
                _stats.MixtureStates+=next.Count;
                // Keep a few options for every remaining family before
                // competing for spare breadth on margin and health.
                var ranked=next.Values.OrderByDescending(x=>x.Score).ToList();
                if (ranked.Count<=width) active=ranked;
                else
                {
                    var seen=new int[size];
                    active=ranked.OrderBy(x=>Math.Min(3,seen[x.Mask]++)).Take(width).ToList();
                }
            }
            int attempts=0;
            if (back>0)
            {
                var tails=Reverse(back);
                if (tails.Count==0) return false;
                foreach (var prev in active)
                foreach (var tail in tails)
                {
                    if (attempts>40 || ((work++&63)==0 && Stop())) return false;
                    if ((prev.Mask | tail.Mask)!=size-1) continue;
                    int bits=prev.Mask & tail.Mask;
                    int a=0,b=n-1;
                    while ((bits & (1<<a))==0) a++;
                    while ((bits & (1<<b))==0) b--;
                    _stats.MeetMixPairs++;
                    if (Meet(prev,tail,set[a],set[b]) || set[a]!=set[b] && Meet(prev,tail,set[b],set[a])) return true;
                }
                return false;
            }
            foreach (var prev in active)
            {
                if (Stop() || attempts>40) return false;
                int a=0,b=n-1;
                while ((prev.Mask & (1<<a))==0) a++;
                while ((prev.Mask & (1<<b))==0) b--;
                if (Close(prev,set[a],set[b]) || set[a]!=set[b] && Close(prev,set[b],set[a])) return true;
            }
            return false;

            List<RecipeStep> Reconstruct(MixPoint prev)
            {
                var steps=new List<RecipeStep>(n+3);
                for (var x=prev;x.Parent!=null;x=x.Parent)
                {
                    if (x.Cut>0)
                    {
                        var m=x.Item!;
                        var anchor=x.Parent.Position+m.Path.Full.AtDistance(x.Cut);
                        var after=x.Position-(m.Path.Full.AtDistance(x.Arc)-m.Path.Full.AtDistance(x.Cut));
                        steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅完剩余路径",x.Position,
                            RecipeAction.Stir,root.Angle,x.Arc-x.Cut));
                        steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                            "倒到标记处",after,RecipeAction.Pour,root.Angle,x.Pour));
                        steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,m.Path.GrindAtArc(x.Arc),
                            "搅至加水点",anchor,expectedAngle:root.Angle,travelDistance:x.Cut,stirToEnd:false));
                        continue;
                    }
                    if (x.Pour>0) steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                        "倒到标记处",x.Position,RecipeAction.Pour,root.Angle,x.Pour));
                    steps.Add(x.Item!.Step(x.Item.Path.GrindAtArc(x.Arc)));
                }
                steps.Reverse();
                return steps;
            }
            List<MixPoint> Reverse(int depth)
            {
                var open=new List<MixPoint>();
                float margin=.008f+(float)rng.NextDouble()*.02f;
                for (int i=0;i<=10;i++)
                {
                    float amount=i==0 ? 0 : (.5f+(float)rng.NextDouble()+i-1)*.28f;
                    var end=_target+_axis*amount;
                    if (i>0 && (pass+lane+i)%3!=0)
                        end+=_axis.Rotate(rng.Next(360))*inset;
                    float delta=0,hp=0;
                    field.Line(end,_target,amount,ref hp,ref delta);
                    if (delta<-.99f) continue;
                    open.Add(new MixPoint(end,margin-delta,size-1,0));
                }
                var choice=new Dictionary<(int,int,int),MixPoint>();
                for (int k=0;k<depth;k++)
                {
                    choice.Clear();
                    foreach (var suffix in open)
                    {
                        if (Stop()) return new List<MixPoint>();
                        for (int j=0;j<n;j++)
                        {
                            int bit=1<<j;
                            if ((suffix.Mask&bit)==0 || j+1<n && set[j+1]==set[j] && (suffix.Mask&(bit<<1))!=0) continue;
                            int mask=suffix.Mask-bit;
                            var m=set[j];
                            var path=m.Path.Full;
                            float min=k==0 ? .03f : path.Length*m.Path.Definition.UngroundFraction;
                            for (int h=0;h<=cuts;h++)
                            {
                                float t=h==0 ? path.Length : h==cuts ? min :
                                    min+(path.Length-min)*(h-.5f+(float)rng.NextDouble())/cuts;
                                var p=suffix.Position-path.AtDistance(t);
                                float slack=Slack(mask,root.Position+(_target-p));
                                if (slack<-.001f) continue;
                                var demand=field.Demand(p,path,t,suffix.Health,margin);
                                if (demand>1.029f) continue;
                                var key=(mask,(int)MathF.Round(p.X*bin),(int)MathF.Round(p.Y*bin));
                                float score=hpWeight*(1-demand)+Math.Min(slack,1.5f)*.63f+(float)rng.NextDouble()*.27f;
                                if (choice.TryGetValue(key,out var old) && old.Score>=score) continue;
                                choice[key]=new MixPoint(p,demand,mask,score,suffix,m,t);
                            }
                        }
                    }
                    if (choice.Count==0) return new List<MixPoint>();
                    _stats.MixtureStates+=choice.Count;
                    var seen=new int[size];
                    open=choice.Values.OrderByDescending(x=>x.Score).ToArray()
                        .OrderBy(x=>Math.Min(4,seen[x.Mask]++)).Take(Math.Min(150,width)).ToList();
                }
                return open;
            }
            bool Meet(MixPoint prev,MixPoint suffix,Material a,Material b)
            {
                var d=suffix.Position-prev.Position;
                var local=new Point2(Point2.Dot(_axis,d),Point2.Cross(_axis,d));
                bool won=false;
                a.Track.VisitPoint(b.Track,local,new Point2(1,0),(u,v)=>
                {
                    var mid=prev.Position+a.Path.Full.AtDistance(u);
                    var hp=prev.Health;
                    var low=hp;
                    field.Accumulate(prev.Position,a.Path.Full,u,ref hp,ref low);
                    if (low<-.035f) return false;
                    field.Accumulate(mid,b.Path.Full,v,ref hp,ref low);
                    if (low<-.035f || hp+.045f<suffix.Health) return false;
                    if (Stop()) return true;
                    var steps=Reconstruct(prev);
                    steps.Add(a.Step(a.Path.GrindAtArc(u)));
                    steps.Add(b.Step(b.Path.GrindAtArc(v)));
                    var tail=suffix;
                    while (tail.Parent!=null)
                    {
                        var m=tail.Item!;
                        if (tail.Arc<m.Path.Full.Length*m.Path.Definition.UngroundFraction)
                            steps.Add(new RecipeStep(m.Id,m.Path.Definition.Name,1,"搅至药效延长线",tail.Parent.Position,
                                expectedAngle:root.Angle,travelDistance:tail.Arc,stirToEnd:false));
                        else steps.Add(m.Step(m.Path.GrindAtArc(tail.Arc)));
                        tail=tail.Parent;
                    }
                    _stats.MixtureReplays++;
                    attempts++;
                    if (!Finish(steps.ToArray(),tail.Position,root.Angle)) return attempts>40;
                    won=_hit!=null && pool.Publish(_request,_hit);
                    _hit=null;
                    if (won) { _stats.MixtureWins++; _stats.MeetMixWins++; }
                    return won;
                });
                return won;
            }
            bool Close(MixPoint prev,Material a,Material b)
            {
                var d=_target-prev.Position;
                int probes=0,checks=0;
                bool found=false;
                Point2 last=default;
                a.Track.Visit(b.Terminal,Point2.Dot(_axis,d),Point2.Cross(_axis,d),inset*.7f,(u,v)=>
                {
                    if (v<.01f || Math.Abs(last.X-u)+Math.Abs(last.Y-v)<.09f) return false;
                    last=new Point2(u,v);
                    probes++;
                    var mid=prev.Position+a.Path.Full.AtDistance(u);
                    var p=mid+b.Path.Full.AtDistance(v);
                    var hp=prev.Health;
                    float low=hp;
                    field.Accumulate(prev.Position,a.Path.Full,u,ref hp,ref low);
                    if (low<-.035f) return false;
                    field.Accumulate(mid,b.Path.Full,v,ref hp,ref low);
                    if (low<-.035f) return false;
                    field.Line(p,_target,p.DistanceTo(_target),ref hp,ref low);
                    if (low<-.035f || Stop()) return false;
                    var steps=Reconstruct(prev);
                    steps.Add(a.Step(a.Path.GrindAtArc(u)));
                    if (v>=b.Path.Full.Length*b.Path.Definition.UngroundFraction)
                        steps.Add(b.Step(b.Path.GrindAtArc(v)));
                    else steps.Add(new RecipeStep(b.Id,b.Path.Definition.Name,1,"搅至药效延长线",p,
                        expectedAngle:root.Angle,travelDistance:v,stirToEnd:false));
                    _stats.MixtureReplays++;
                    attempts++;
                    if (!Finish(steps.ToArray(),p,root.Angle)) return attempts>40;
                    found=_hit!=null && pool.Publish(_request,_hit);
                    _hit=null;
                    if (found) _stats.MixtureWins++;
                    return found;
                },()=>++checks>1100 || probes>=28 || attempts>40);
                return found;
            }
        }
    }

    private sealed class MixPoint
    {
        internal readonly MixPoint? Parent;
        internal readonly Material? Item;
        internal readonly float Health,Score,Arc,Pour,Cut;
        internal readonly Point2 Position;
        internal readonly int Mask;
        internal MixPoint(Point2 p,float hp,int mask,float score,MixPoint? parent=null,
            Material? item=null,float arc=0,float pour=0,float cut=0)
        {
            Position=p; Health=hp; Mask=mask; Score=score; Parent=parent; Item=item; Arc=arc; Pour=pour; Cut=cut;
        }
    }
}
