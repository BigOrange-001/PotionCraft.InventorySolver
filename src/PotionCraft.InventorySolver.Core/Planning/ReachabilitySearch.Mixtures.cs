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
        var rng=new Random(4199+pass*7577+_lane.Index*1307);
        var demand=_target-root.Position;
        const int count=Support.Last+1;
        var normals=Enumerable.Range(0,count).Select(j=>Support.Normal(_axis,j)).ToArray();
        var required=normals.Select(x=>Point2.Dot(x,demand)).ToArray();
        var stock=new IngredientUsage(root.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var items=_materials.Where(m=>!m.Path.Definition.IsTeleportation &&
            m.Price+2*_materials[0].Price<limit && CanAdd(stock,m,0)).ToArray();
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
                while (k<count && sum[depth,k]+extra[depth,k]+.0005f>=required[k]) k++;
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
                if (m.Price>=left-.0001f || sets.Count>=4200 || probes>48000) return;
                for (int k=0;k<count;k++)
                    if (sum[depth,k]+Math.Max(extra[depth,k],bonus[j,k])+rate[j,k]*left+.0005f<required[k])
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
        // only limits this pass. Final two arcs are solved without that grid.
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
                        supports[mask,j]=value+extension;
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
            int work=0;
            float bin=2.7f+(float)rng.NextDouble()*5;
            float hpWeight=.9f+(float)rng.NextDouble()*2.3f;
            var active=new List<MixPoint>{new(root.Position,root.Health,size-1,0)};
            var next=new Dictionary<(int,int,int),MixPoint>();
            int cuts=width<90 ? 8 : 15;
            for (int depth=0;depth<n-2;depth++)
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
                            field.Accumulate(from,path,t,ref hp,ref worst,last);
                            if (worst<-.012f) break;
                            last=t;
                            var endpoint=from+path.AtDistance(t);
                            void Keep(Point2 point,float health,float pour)
                            {
                                float s=Slack(mask,point);
                                if (s<-.001f) return;
                                float score=hpWeight*health+Math.Min(s,1)*.44f+Math.Min(s,3)*.08f+
                                    (float)rng.NextDouble()*.27f;
                                var key=(mask,(int)MathF.Round(point.X*bin),(int)MathF.Round(point.Y*bin));
                                if (next.TryGetValue(key,out var other) && other.Score>=score) return;
                                next[key]=new MixPoint(point,health,mask,score,prev,set[j],t,pour);
                            }
                            Keep(endpoint,hp,0);
                            if (depth>0 && ((h+lane+pass)%3==0 || h==cuts))
                            {
                                var ray=endpoint-_world.BasePosition;
                                float poured=Math.Min(2.3f,ray.Length)*(.023f+(float)rng.NextDouble()*.96f);
                                if (poured<.03f) continue;
                                var pulled=endpoint-ray*(poured/ray.Length);
                                if (Slack(mask,pulled)<-.001f) continue;
                                float remaining=hp,low=worst;
                                field.Line(endpoint,pulled,poured,ref remaining,ref low);
                                if (low>=-.012f) Keep(pulled,remaining,poured);
                            }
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
            foreach (var prev in active)
            {
                if (Stop() || attempts>40) return false;
                int a=0,b=n-1;
                while ((prev.Mask & (1<<a))==0) a++;
                while ((prev.Mask & (1<<b))==0) b--;
                if (Close(prev,set[a],set[b]) || set[a]!=set[b] && Close(prev,set[b],set[a])) return true;
            }
            return false;

            bool Close(MixPoint prev,Material a,Material b)
            {
                var d=_target-prev.Position;
                int probes=0,checks=0;
                bool found=false;
                Point2 last=default;
                a.Track.Visit(b.Terminal,Point2.Dot(_axis,d),Point2.Cross(_axis,d),0,(u,v)=>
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
                    var steps=new List<RecipeStep>(n+3);
                    for (var x=prev;x.Parent!=null;x=x.Parent)
                    {
                        if (x.Pour>0) steps.Add(new RecipeStep("base:"+_request.Snapshot.BaseId,"倒基底",0,
                            "倒到标记处",x.Position,RecipeAction.Pour,root.Angle,x.Pour));
                        steps.Add(x.Item!.Step(x.Item.Path.GrindAtArc(x.Arc)));
                    }
                    steps.Reverse();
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
        internal readonly float Health,Score,Arc,Pour;
        internal readonly Point2 Position;
        internal readonly int Mask;
        internal MixPoint(Point2 p,float hp,int mask,float score,MixPoint? parent=null,
            Material? item=null,float arc=0,float pour=0)
        {
            Position=p; Health=hp; Mask=mask; Score=score; Parent=parent; Item=item; Arc=arc; Pour=pour;
        }
    }
}
