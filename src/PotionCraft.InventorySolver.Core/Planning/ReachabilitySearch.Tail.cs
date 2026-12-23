using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class ReachabilitySearch
{
    // A freely moving ingredient still owns the suffix after a pull or a
    // whirlpool. Cursor is measured on its original arclength, not in map space.
    internal sealed class Remainder
    {
        internal readonly Material Material;
        internal readonly int Start;
        internal readonly float Cursor;
        internal readonly float Rotation;
        private Polyline? _oriented;
        internal Polyline Oriented => _oriented ??= Math.Abs(Rotation)<1e-6f ?
            Material.Path.Full : Material.Oriented(Rotation);
        internal Remainder(Material material, int start, float cursor,float rotation=0)
        { Material = material; Start = start; Cursor = cursor; Rotation=rotation; }
    }

    private Prefix? AdvanceTail(Edge edge)
    {
        var source = edge.Source;
        var tail = source.Tail;
        var m = edge.Ingredient ?? tail!.Material;
        var first = edge.Ingredient != null;
        var cursor = tail?.Cursor ?? 0;
        var cut = edge.Cut;
        var path = m.Path.Full;
        if (cut < cursor+.001f || cut > path.Length+.0001f ||
            !edge.KeepTail && cut < path.Length*m.Path.Definition.UngroundFraction-.0001f) return null;
        var part = first ? path.Prefix(cut) : path.Stroke(cursor,cut-cursor,tail!.Rotation);
        var stroke = RecipeReplay.Stir(_world.Physics,_routing,source.Position,part,source.Angle,source.Health,Check);
        if (!stroke.Success || !_sim.InitialPositionAllowed(stroke.EndPosition)) return null;
        var step = new RecipeStep(m.Id,m.Path.Definition.Name,first ? 1 : 0,"搅至标记处",stroke.EndPosition,
            first ? RecipeAction.Ingredient : RecipeAction.Stir,source.Angle,cut-cursor,stirToEnd:!edge.KeepTail);
        var steps = Append(source.Steps,step);
        var index = tail?.Start ?? source.Steps.Length;
        if (!edge.KeepTail && cut < path.Length-.0001f)
        {
            // Retrospectively shorten the original grind. Prior intermediate
            // actions must all occur strictly before the resulting endpoint.
            var old = steps[index];
            var grind = m.Path.GrindAtArc(cut);
            steps[index] = new RecipeStep(m.Id,m.Path.Definition.Name,grind,old.Instruction,old.ExpectedPosition,
                expectedAngle:old.ExpectedAngle,travelDistance:old.TravelDistance,stirToEnd:old.StirToEnd,queueOnly:old.QueueOnly);
        }
        return new Prefix(stroke.EndPosition,steps,first ? source.Used.Add(m.Id) : source.Used,
            source.Cost+(first ? m.Price : 0),stroke.Health,source.Angle,source.Depth+(first ? 1 : 0),
            edge.KeepTail ? new Remainder(m,index,cut,tail?.Rotation ?? 0) : null);
    }

    // A different grind at the original throw can make the most recent
    // partial stir run exactly to the end. A later vortex or pour has no
    // dependency on the absent suffix. Keep the uncut branch as well.
    internal static Prefix? SettleTail(Prefix node)
    {
        var tail=node.Tail;
        if (tail==null) return null;
        var m=tail.Material;
        var profile=m.Path;
        if (tail.Cursor<profile.Full.Length*profile.Definition.UngroundFraction ||
            tail.Cursor>profile.Full.Length || profile.Definition.IsTeleportation ||
            profile.HasCacheDifference && profile.Definition.Caches.Count!=0) return null;
        var original=node.Steps;
        int first=tail.Start, last=original.Length-1;
        while (last>first && original[last].Action is RecipeAction.Vortex or RecipeAction.VortexArc or RecipeAction.Pour)
            --last;
        if (original[first].Action!=RecipeAction.Ingredient || original[first].IngredientId!=m.Id ||
            original[last].StirToEnd ||
            last>first && original[last].Action!=RecipeAction.Stir) return null;
        var grind=profile.GrindAtArc(tail.Cursor);
        if (Math.Abs(profile.AtGrind(grind).Length-tail.Cursor)>.0001f) return null;
        var steps=(RecipeStep[])original.Clone();
        var put=steps[first];
        steps[first]=new RecipeStep(m.Id,put.Name,grind,first==last?"冷锅搅到底":put.Instruction,
            put.ExpectedPosition,expectedAngle:put.ExpectedAngle,travelDistance:put.TravelDistance,stirToEnd:first==last || put.QueueOnly,queueOnly:put.QueueOnly);
        if (last>first)
        {
            var stir=steps[last];
            steps[last]=new RecipeStep(m.Id,stir.Name,0,"搅完剩余路径",stir.ExpectedPosition,
                RecipeAction.Stir,stir.ExpectedAngle,stir.TravelDistance,stirToEnd:true);
        }
        return new Prefix(node.Position,steps,node.Used,node.Cost,node.Health,node.Angle,node.Depth);
    }

    // Below the minimum grind, shortening alone cannot free the next
    // ingredient. In the optional extended inventory, pay to remove the
    // entire remaining ordinary hint. Never erase a crystal or a queue.
    internal static Prefix? EraseTail(Prefix node,AuxiliarySaltSettings extra,InventoryEntry salt)
    {
        var tail=node.Tail;
        if (tail==null || salt.Id!=extra.VoidId) return null;
        var m=tail.Material;
        if (m.Path.Definition.IsTeleportation) return null;
        var first=node.Steps[tail.Start];
        if (first.Action!=RecipeAction.Ingredient || first.IngredientId!=m.Id || first.QueueOnly ||
            first.StirToEnd || m.Path.Definition.Caches.Count!=0 && m.Path.HasCacheDifference) return null;
        var gap=m.Path.AtGrind(0).Length-tail.Cursor;
        if (gap<.006f) return null;
        int n=(int)MathF.Ceiling((gap+.005f)/extra.Erasure);
        if (n<1 || n>salt.Count) return null;
        var steps=Append(node.Steps,new RecipeStep(salt.Id,salt.Name,0,"擦除剩余路径",node.Position,
            RecipeAction.Salt,node.Angle,amount:n));
        steps[tail.Start]=new RecipeStep(m.Id,m.Path.Definition.Name,0,first.Instruction,first.ExpectedPosition,
            expectedAngle:first.ExpectedAngle,travelDistance:first.TravelDistance,stirToEnd:false);
        return new Prefix(node.Position,steps,node.Used,node.Cost+n*salt.BasePrice,node.Health,node.Angle,node.Depth);
    }

    // For each stroke segment, the attainable points after a final pour
    // fill the triangle from the base to the two endpoints. Its nearest
    // point lies on one of the three sides, or inside when the stroke
    // crosses the outgoing ray. Return a *stir cursor*, never a point
    // inside the triangle that would require an unrecorded pour.
    internal static (float arc, float gap) ClosestPour(Polyline path,Point2 shift,Point2 target,float start)
    {
        float best=float.PositiveInfinity,arc=-1;
        void Test(Point2 p,float s)
        {
            float h=Math.Clamp(Point2.Dot(target,p)/Math.Max(1e-16f,Point2.Dot(p,p)),0,1);
            var error=target-p*h;
            var d=Point2.Dot(error,error);
            if (d<best) { arc=s; best=d; }
        }
        if (start>=path.Length) return (-1,float.PositiveInfinity);
        var b=path.End+shift;
        float hi=path.Length;
        Test(b,hi);
        for (int i=path.Points.Count-1;i>0 && hi>start;i--)
        {
            float lo=Math.Max(path.ArcAt(i-1),start);
            var a=shift+(lo==start ? path.AtDistance(start) : path.Points[i-1]);
            Test(a,lo);
            var v=b-a;
            float length2=Point2.Dot(v,v);
            void Interior(float t)
            {
                if (t>0 && t<1) Test(a+v*t,lo+t*(hi-lo));
            }
            if (length2>1e-14f) Interior(Point2.Dot(target-a,v)/length2);
            float cross=Point2.Cross(v,target);
            if (Math.Abs(cross)>1e-10f) Interior(-Point2.Cross(a,target)/cross);
            b=a; hi=lo;
        }
        return (arc,MathF.Sqrt(best));
    }

    // An already paid suffix can still be turned after a jump. At a fixed
    // angle the signed distance to the target ray is linear on each segment.
    // Its first sign change as the dose increases must involve a vertex.
    // Solve those angular roots first, then quantise solely the salt.
    internal static float FirstRayTurn(Polyline path,float cursor,Point2 origin,Point2 axis,float sense,float margin=0)
    {
        float miss=Point2.Cross(axis,origin);
        float amount=Math.Max(0,Math.Abs(miss)-margin);
        if (amount<.0001f) return float.PositiveInfinity;
        float side=-Math.Sign(miss);
        var at=path.AtDistance(cursor);
        float first=float.PositiveInfinity;
        for (int i=path.FirstAfter(cursor,true);i<path.Points.Count;i++)
        {
            var v=path.Points[i]-at;
            float r=v.Length;
            if (r<amount) continue;
            float x=Point2.Cross(axis,v)*side;
            float y=Point2.Dot(axis,v)*side*sense;
            if (x>=amount) return 0;
            float peak=MathF.Atan2(y,x);
            if (peak<0) peak+=2*MathF.PI;
            float angle=peak-MathF.Acos(amount/r);
            first=Math.Min(first,Math.Max(0,angle));
        }
        return first*180/MathF.PI;
    }

    private bool TurnToRay(Prefix node,Remainder tail)
    {
        var stock=_world.Salts;
        var path=tail.Oriented;
        var budget=Math.Min(_options.GoldLimit,_lane.Shared.Pool!.GoalGold(_goal));
        if (node.Cost>=budget-.00001) return false;
        foreach (var item in _request.Snapshot.Inventory)
        {
            float step=item.Id==stock.SunId ? stock.SunDeltaDegrees :
                item.Id==stock.MoonId ? stock.MoonDeltaDegrees : 0;
            if (Math.Abs(step)<.0001f || item.Count<1) continue;
            var angle=FirstRayTurn(path,tail.Cursor,node.Position-_target,_axis,Math.Sign(step));
            if (!float.IsFinite(angle) || angle>180) continue;
            int first=Math.Max(1,(int)Math.Ceiling(angle/Math.Abs(step)));
            int last=Math.Min(AvailableDose(item,node.Steps),first+5);
            // A strong effect accepts a small disk. Immediately before
            // exact alignment a smaller dose can place the last vertex
            // inside that disk, with a reproducible stir-to-end stop.
            int begin=first;
            if (first>1 && node.Steps[^1].Action==RecipeAction.Vortex && first<=last+6)
            {
                float lower=FirstRayTurn(path,tail.Cursor,node.Position-_target,_axis,Math.Sign(step),.06f);
                if (float.IsFinite(lower)) begin=Math.Max(Math.Max(1,first-6),
                    Math.Min(first,(int)Math.Ceiling(lower/Math.Abs(step))));
            }
            for (int n=begin;n<=last;n++)
            {
                float degrees=n*step;
                double cost=node.Cost+n*item.BasePrice;
                if (cost>budget+.00001) break;
                if (cost+(_lane.Shared.Floor?.RotationCost(node.Angle+degrees)??0)>budget+.00001) continue;
                Check();
                var trail=path.Rotate(degrees);
                var zero=node.Position-trail.AtDistance(tail.Cursor);
                var goal=node.Angle+degrees;
                int attempts=0;
                bool success=false;
                bool TryCursor(float arc, Point2 end)
                {
                    if (arc<=tail.Cursor+.006f) return false;
                    var turn=new RecipeStep(item.Id,item.Name,0,"旋转剩余路径",node.Position,RecipeAction.Salt,goal,amount:n);
                    var stir=new RecipeStep(tail.Material.Id,tail.Material.Path.Definition.Name,0,"搅至药效延长线",
                        end,RecipeAction.Stir,goal,arc-tail.Cursor,stirToEnd:arc>=trail.Length-.0001f);
                    if (Finish(Append(node.Steps,turn,stir),end,goal))
                    {
                        Publish();
                        success=true;
                        return true;
                    }
                    return ++attempts>=3;
                }
                if (n<first)
                {
                    var origin=_world.BasePosition;
                    var (s,gap)=ClosestPour(trail,zero-origin,_target-origin,tail.Cursor+.006f);
                    if (s>0 && _world.Tiers.RawPower(gap,0)>=1)
                        TryCursor(s,zero+trail.AtDistance(s));
                }
                else VisitRay(zero,trail,0,TryCursor);
                if (success) return true;
            }
        }
        return false;
    }

    private bool CloseTail(Prefix node, Remainder tail)
    {
        var m=tail.Material;
        var path=tail.Oriented;
        var start=tail.Cursor;
        var offset=node.Position-path.AtDistance(start);
        if (_order.TerminalMaterialsSatisfied(node.Used) && RayGap(node.Position) <= path.Length-start+.06f)
        {
            int trials = 0;
            bool found = false;
            VisitRay(offset,path,0,(arc,end) =>
            {
                if (arc <= start+.005f || arc > path.Length-.005f) return false;
                var stir = new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅至药效延长线",end,RecipeAction.Stir,
                    node.Angle,arc-start,stirToEnd:false);
                if (Finish(Append(node.Steps,stir),end,node.Angle)) { Publish(); found = true; return true; }
                return ++trials > 5;
            });
            if (!found && _goal==3 && tail.Cursor+.006f<path.Length)
            {
                var origin=_world.BasePosition;
                var (arc,gap)=ClosestPour(path,offset-origin,_target-origin,start+.006f);
                if (arc>start && _world.Tiers.RawPower(gap,0)>=1)
                {
                    bool full=arc>=path.Length-.0001f;
                    if (full) arc=path.Length;
                    var end=offset+path.AtDistance(arc);
                    var stir=new RecipeStep(m.Id,m.Path.Definition.Name,0,"搅至药效附近",end,
                        RecipeAction.Stir,node.Angle,arc-start,stirToEnd:full);
                    if (Finish(Append(node.Steps,stir),end,node.Angle)) { Publish(); return true; }
                }
            }
            if (!found && _goal==3 && _request.AllowRotationSalts && !_order.ForbidsSalts &&
                _lane.Work?.Scout==true && !_hasSwamp &&
                node.Steps[^1].Action is RecipeAction.Vortex or RecipeAction.Pour)
                found=TurnToRay(node,tail);
            return found;
        }
        return false;
    }

    // Remaining paid portion + the complete contour of one more ingredient.
    // The first parameter slides the earlier grind across a portal/pour; the
    // second can stop before the next unground ingredient would have ended.
    private void ClosePair(Prefix node,Remainder tail)
    {
        if (node.Depth>=Math.Min(SharedParetoPool.MaxCount,_options.MaxIngredients) ||
            Math.Abs(tail.Rotation)>1e-5f || _hasSwamp && node.Depth>4) return;
        var paid=tail.Material;
        var delta=_target-node.Position+paid.Path.Full.AtDistance(tail.Cursor);
        var x=Point2.Dot(_axis,delta);
        var y=Point2.Cross(_axis,delta);
        var pool=_lane.Shared.Pool!;
        var count=node.Depth+1;
        foreach (var m in _materials)
        {
            Check();
            var total=node.Cost+m.Price;
            if (!WorthTrying(count,total,pool)) break;
            if (!paid.Track.Overlaps(m.Terminal,x,y,.00001f) || !CanAdd(node.Used,m,node.Cost) ||
                !_order.TerminalMaterialsSatisfied(node.Used.Add(m.Id))) continue;
            int trials=0;
            bool Stop() { Check(); return trials>=4; }
            bool Visit(float a,float b)
            {
                if (a<tail.Cursor+.015f || b<.015f) return false;
                if (Stop()) return true;
                trials++;
                _stats.GeometryIntersections++;
                var pivot=AdvanceTail(new Edge(node,null,0,default,null,a,0,false));
                if (pivot==null) return false;
                var path=m.Path.Full;
                var partial=!m.Path.Definition.IsTeleportation && b<path.Length-.01f;
                var step=partial ? new RecipeStep(m.Id,m.Path.Definition.Name,1,"搅到标记处停手",
                    null,expectedAngle:pivot.Angle,travelDistance:b,stirToEnd:false) : m.Step(m.Path.GrindAtArc(b));
                var end=pivot.Position+path.AtDistance(b);
                if (!Finish(Append(pivot.Steps,step),end,pivot.Angle)) return false;
                Publish();
                return true;
            }
            paid.Track.Visit(m.Terminal,x,y,0,Visit,Stop);
        }
    }

    private void ContinueTail(Prefix node, Remainder tail, Point2 aim, Action<float,Point2,bool> offer)
    {
        var m = tail.Material;
        var path = tail.Oriented;
        var start = tail.Cursor;
        var offset = node.Position - path.AtDistance(start);
        var min = Math.Max(start+.01f, path.Length*m.Path.Definition.UngroundFraction);
        if (!CloseTail(node,tail) && (_lane.Count==1 || _lane.Index%3==1) &&
            _order.TerminalMaterialsSatisfied(node.Used) && DrawToGoal(node,m,tail)) Publish();
        if ((_lane.Index%4==0 || _lane.Count==1 || node.Depth==1) &&
            RayGap(node.Position) <= path.Length-start+11) ClosePair(node,tail);
        Point2 Orient(Point2 v) => Math.Abs(tail.Rotation)<1e-6f ? v : v.Rotate(tail.Rotation);
        foreach (var t in m.Path.Templates)
            if (t.Path.Length >= min) offer(t.Path.Length,offset+Orient(t.Path.End),false);
        var projected = m.Path.PrefixAt(Project(m.Path,(aim-offset).Rotate(-tail.Rotation)));
        if (projected.Length >= min) offer(projected.Length,offset+Orient(projected.Path.AtDistance(projected.Length)),false);
        // Event points are inexpensive. A stroke which reaches another vortex
        // may stop again; the new state retains all remaining motion.
        if (_lane.Work is { SweepContacts:true } && _request.AllowVortex && !_hasSwamp)
        {
            // The cursor stays on the original contour. Translating by offset
            // maps its entire remaining path to the current bottle position.
            // A tangent or short crossing can lie between two sampled stops.
            var centerOffset=offset+_world.Physics.Offset.Rotate(node.Angle);
            float? maxCut=null;
            foreach (var gate in _world.Map.Vortexes)
            {
                float radius=gate.ColliderRadius+_world.Physics.Radius-.025f;
                var center=gate.ColliderCenter-centerOffset;
                if (center.Length>radius+path.Length || !path.Bounds.Expand(radius).Contains(center)) continue;
                maxCut??=ReachableCut(path,centerOffset,start,path.Length,.002f);
                if (maxCut.Value<=start+.014f) break;
                var ideal=path.End+gate.ExitCenter-aim;
                float nearest=-1,error=float.PositiveInfinity;
                DepartureWindows(path,start+.014f,center,radius,ideal, (lo,t,hi) =>
                {
                    if (t>=path.Length-.012f) return;
                    float d=path.AtDistance(t).DistanceTo(ideal);
                    if (d<error) { nearest=t; error=d; }
                },maxCut.Value);
                if (nearest>start) offer(nearest,offset+path.AtDistance(nearest),true);
                InsideDisk(path,center,radius,start+.014f,Math.Min(path.Length-.012f,maxCut.Value),cut=>
                {
                    if (Math.Abs(cut-nearest)>.012f) offer(cut,offset+path.AtDistance(cut),true);
                    return false;
                });
            }
        }
        var next = start+.28f;
        for (int i=1; i<path.Points.Count-1; i++)
        {
            var arc = path.ArcAt(i);
            if (arc < next) continue;
            var point = offset+path.Points[i];
            var inside = _sim.TouchingVortex(point,node.Angle,-.015f) != null;
            if (inside || arc-start > 1.2f && _lane.Index % 4 == 1)
            {
                offer(arc,point,true);
                next = arc + (inside ? _lane.Index%3==1 ? .32f : .76f : 2.5f);
            }
            else next = arc+.23f;
        }
    }
}
