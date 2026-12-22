using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // Support functions add under translation and Minkowski addition. A
    // normal facing the pouring ray separates a whole family of grinds,
    // regardless of their order. This test applies only to this straight
    // chain pass. Portals, bends and interior pours use their own searches.
    internal sealed class Support
    {
        internal const int Last=16;
        internal readonly float[] Max=new float[Last+1];
        internal readonly float[] Arc=new float[Last+1];
        internal readonly float[] Extra=new float[Last+1];
        internal static Point2 Normal(Point2 axis,int j) =>
            j==0 ? new Point2(axis.Y,-axis.X) : j==Last ? new Point2(-axis.Y,axis.X) :
            axis.Rotate(180f*j/Last-90);
        private static readonly Point2[] Directions=Enumerable.Range(0,Last+1)
            .Select(j=>Normal(new Point2(1,0),j)).ToArray();

        // In ray coordinates each oblique projection of a valid endpoint
        // must reach the corresponding projection of (x,y). Include a
        // partially stirred last stroke and the full contact tolerance.
        internal bool Separated(Support last,float x,float y,float margin)
        {
            for (int k=2;k<Last;k+=2)
            {
                if (k==Last/2) continue;
                var d=Directions[k];
                if (d.X*x+d.Y*y>Max[k]+last.Max[k]+last.Extra[k]+1.415f*margin+.001f)
                    return true;
            }
            return false;
        }
        internal Support(Polyline path,Point2 axis,float min,bool allowPartial)
        {
            var first=path.AtDistance(min);
            for (int j=0;j<=Last;j++)
            {
                var normal=Normal(axis,j);
                Max[j]=Point2.Dot(normal,first);
                Arc[j]=min;
                var extra=Max[j];
                for (int i=0;i<path.Points.Count;i++)
                {
                    var h=Point2.Dot(normal,path.Points[i]);
                    if (allowPartial && h>extra) extra=h;
                    if (path.ArcAt(i)<min || h<=Max[j]) continue;
                    Max[j]=h;
                    Arc[j]=path.ArcAt(i);
                }
                Extra[j]=Math.Max(0,extra-Max[j]);
            }
        }
    }

    private void CombineSupports(CancellationToken token)
    {
        if (_options.MaxIngredients<3 || _materials.Length==0 || _hasSwamp && _lane.Index%2==1) return;
        var pool=_lane.Shared.Pool!;
        var cap=Math.Min(_options.MaxIngredients,SharedParetoPool.MaxCount);
        var best=Enumerable.Range(1,cap).Select(k=>pool.At(k)).OfType<SearchCandidate>()
            .Where(c=>c.Plan.PredictedTier==3 && c.Plan.MaterialCost?.Complete==true)
            .OrderBy(c=>c.Plan.MaterialCost!.Added).FirstOrDefault()?.Plan;
        if (best==null || best.MaterialCost!.Added<3*_materials[0].Price) return;
        var brew=_request.Snapshot.Brew!;
        var used=new IngredientUsage(brew.UsedComponents.Where(i=>i.IsIngredient)
            .ToDictionary(i=>i.Id,i=>i.Count),_materials.Select(m=>m.Id).ToArray());
        var start=new Prefix(brew.Position,Array.Empty<RecipeStep>(),used,0,brew.Health,brew.Angle);
        int id=_lane.Index/4;
        int round=_lane.Combinations++;
        if (best.IngredientCount>4 && (id>0 || round%2==1))
        {
            var pivots=Anchors(best,best.IngredientCount-2,token);
            if (pivots.Count>0) start=pivots[(id+round*5)%pivots.Count];
        }
        var axis=_axis;
        var offset=_target-start.Position;
        var basis=offset/Math.Max(.0001f,offset.Length);
        var clock=Stopwatch.StartNew();
        double seconds=Math.Min(.4,_options.BudgetSeconds*.079);
        bool Stop() { Check(); return clock.Elapsed.TotalSeconds>=seconds; }
        int first=3;
        int last=cap-start.Depth;
        if (last<first) return;
        var turns=new TurnChoices(_request);
        var salt=turns.Available && Math.Abs(TierRules.DeltaAngle(start.Angle,_world.BaseAngle))<.0001f
            ? turns.Due(start.Angle) : 0;
        double Budget() => pool.GoalGold(3,cap)-start.Cost-salt;
        var max=Budget();
        var all=_materials.Where(m=>m.Price+2*_materials[0].Price<max+.0001 &&
            CanAdd(start.Used,m,start.Cost)).ToArray();
        if (all.Length==0) return;
        const int width=Support.Last+1;
        static Support Hull(Material m) => m.Envelope.Value;
        var required=new float[width];
        var bonus=new float[width];
        var top=new float[width];
        var ratio=new float[width];
        for (int j=0;j<width;j++) required[j]=Point2.Dot(offset,Support.Normal(axis,j));
        foreach (var m in all)
        {
            if (Stop()) return;
            var s=Hull(m);
            for (int j=0;j<width;j++)
            {
                bonus[j]=Math.Max(bonus[j],s.Extra[j]);
                top[j]=Math.Max(top[j],s.Max[j]);
                ratio[j]=Math.Max(ratio[j],s.Max[j]/(float)Math.Max(.0001,m.Price));
            }
        }
        var rng=new Random(331*round+_lane.Index*997);
        var dir=basis.Rotate(round%3==0 ? 0 : rng.Next(-41,42));
        var sorted=all.OrderByDescending(m=>Point2.Dot(m.Path.Full.End,dir)/Math.Max(.1,m.Price)).ToArray();
        var chain=new Material[last];
        var sums=new float[last+1,width];
        var extras=new float[last+1,width];
        var min=_materials[0].Price;
        float inset=(round+id)%3==0 ? 0 : _tierInterior;
        int work=0;
        for (int n=first;n<=last && n*min<Budget()+.0001;n++)
        {
            if (Stop()) return;
            if (Try(0,n,0,0,start.Used)) return;
        }

        bool Try(int depth,int remaining,int seed,double cost,IngredientUsage held)
        {
            if ((work++&31)==0 && Stop()) return true;
            var money=Budget()-cost;
            if (money+.0001<remaining*min) return false;
            var slack=float.PositiveInfinity;
            int face=Support.Last/2;
            for (int j=0;j<width;j++)
            {
                var value=sums[depth,j]+(remaining==0 ? extras[depth,j] : bonus[j])-required[j];
                if (value+Math.Min(remaining*top[j],(float)money*ratio[j])<-inset-.0003f) return false;
                if (value<slack) { slack=value; face=j; }
            }
            if (remaining==0)
            {
                if (!_order.TerminalMaterialsSatisfied(held)) return false;
                _stats.HullFamilies++;
                return Connect(depth,face);
            }
            for (int k=seed;k<sorted.Length;k++)
            {
                var m=sorted[k];
                if (m.Price+(remaining-1)*min>money+.0001 || !CanAdd(held,m,cost+start.Cost)) continue;
                var h=Hull(m);
                chain[depth]=m;
                for (int j=0;j<width;j++)
                {
                    sums[depth+1,j]=sums[depth,j]+h.Max[j];
                    extras[depth+1,j]=Math.Max(extras[depth,j],h.Extra[j]);
                }
                if (Try(depth+1,remaining-1,k,cost+m.Price,held.Add(m.Id))) return true;
            }
            return false;
        }

        bool Connect(int n,int face)
        {
            var arcs=new float[n];
            var ends=new Point2[n];
            int attempts=0;
            for (int k=0;k<2;k++)
            {
                var j=k==0 ? face : Math.Clamp(face+(rng.Next(2)*2-1),0,Support.Last);
                var need=offset;
                for (int i=0;i<n;i++)
                {
                    arcs[i]=Hull(chain[i]).Arc[j];
                    ends[i]=chain[i].Path.Full.AtDistance(arcs[i]);
                    need-=ends[i];
                }
                for (int b=n-1;b>=0;b--)
                {
                    if (b+1<n && chain[b+1]==chain[b]) continue;
                    for (int a=0;a<n;a++)
                    {
                        if (a==b || a>0 && a-1!=b && chain[a-1]==chain[a]) continue;
                        if (Stop()) return true;
                        var delta=need+ends[a]+ends[b];
                        // Some cells are empty when any of the three grinds
                        // is fixed at a support point. Solve that third control
                        // jointly on alternate workers before trying pairs.
                        int c=-1;
                        if ((id+round+k)%2==1)
                        {
                            c=(rng.Next(n)+a+1)%n;
                            while (c==a || c==b) c=(c+1)%n;
                            delta+=ends[c];
                        }
                        var x=Point2.Dot(axis,delta);
                        var y=Point2.Cross(axis,delta);
                        var left=chain[a];
                        var right=chain[b];
                        if (c<0 && !left.Track.Overlaps(right.Terminal,x,y,inset+.0001f)) continue;
                        int tries=0;
                        bool Halt() => ++tries>2200 || attempts>=12;
                        bool won=false;
                        bool TryValues(float u,float v,float w)
                        {
                            if (v<.015f || ++attempts>12) return attempts>12;
                            var end=_target-delta+left.Path.Full.AtDistance(u)+right.Path.Full.AtDistance(v);
                            if (c>=0)
                            {
                                end+=chain[c].Path.Full.AtDistance(w);
                                _stats.TripleChains++;
                            }
                            if (RayGap(end)>inset+.001f) return false;
                            var steps=new RecipeStep[n];
                            int at=0;
                            for (int h=0;h<n;h++)
                            {
                                if (h==b) continue;
                                var m=chain[h];
                                steps[at++]=m.Step(m.Path.GrindAtArc(h==a ? u : h==c ? w : arcs[h]));
                            }
                            bool partial=!right.Path.Definition.IsTeleportation && v<right.Path.Full.Length-.005f;
                            steps[at]=partial ? new RecipeStep(right.Id,right.Path.Definition.Name,1,
                                "搅至药效延长线",end,expectedAngle:start.Angle,travelDistance:v,stirToEnd:false)
                                : right.Step(right.Path.GrindAtArc(v));
                            if (!_hasSwamp && n<=12 && (id+round)%2==0)
                            {
                                if (!Arrange(start,steps,end,Stop)) return false;
                                _stats.HullWins++;
                                if (c>=0) _stats.ChainWins++;
                                won=true;
                                return true;
                            }
                            for (int perm=0;perm<Math.Min(n,4);perm++)
                            {
                                if (Stop()) return true;
                                if (Finish(Append(start.Steps,steps),end,start.Angle))
                                {
                                    Publish();
                                    _stats.HullWins++;
                                    if (c>=0) _stats.ChainWins++;
                                    won=true;
                                    return true;
                                }
                                int lastIndex=partial ? n-2 : n-1;
                                if (perm==0) Array.Reverse(steps,0,lastIndex+1);
                                else for (int r=lastIndex;r>0;r--)
                                {
                                    var t=rng.Next(r+1);
                                    (steps[r],steps[t])=(steps[t],steps[r]);
                                }
                            }
                            return false;
                        }
                        if (c>=0)
                            left.Track.VisitTriple(right.Terminal,chain[c].Track,x,y,TryValues,Halt);
                        else left.Track.Visit(right.Terminal,x,y,inset*.7f,(u,v)=>TryValues(u,v,0),Halt);
                        if (won || attempts>=12) return false;
                    }
                }
            }
            return false;
        }
    }
}
