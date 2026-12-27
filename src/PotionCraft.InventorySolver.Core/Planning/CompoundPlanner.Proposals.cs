using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        private sealed partial class LegSearch
        {
            internal int CoupledFits, EntryMisses, TipMisses, BlockedShots, ShotLandings, ShotContacts;
            internal int TurnedShots, DrawnShots;
            internal int GuardFits, GuardLandings;

            // Select purchases against the current deficits. A single heading
            // can be tried cheaply as a seed. The fit may move that turn to
            // an earlier purchase, split it, or remove the need for it.
            private Stop? Propose(Stop from,VortexDefinition? gate,Point2 aim,int variant,double ceiling,
                Func<Stop,bool> accept)
            {
                int capacity=Math.Min(8,_tour._options.MaxIngredients-from.Count);
                if (_expired() || capacity<=0 || _tour._ordinary.Length==0) return null;
                float low=0,high=0;
                foreach (var s in _tour._salts)
                {
                    float available=Unit(s)*Remaining(from,s);
                    low=Math.Min(low,Math.Max(-55,available));
                    high=Math.Max(high,Math.Min(55,available));
                }
                var entry=gate==null ? default :
                    gate.ColliderCenter-_world.Physics.Offset.Rotate(from.Angle)-from.At;
                float rim=gate==null ? 0 : Math.Max(0,gate.ColliderRadius+_world.Physics.Radius-.32f);
                if (gate!=null && entry.Length>rim) entry*=1-rim/entry.Length;
                var need=aim-(gate?.ExitCenter ?? from.At);
                var queue=new List<Material>(capacity);
                var grinds=new List<float>(capacity);
                double price=from.Cost;
                float heading=0;
                if (variant%3!=0)
                {
                    // Reference the useful axis of a cheap ingredient, not
                    // the map axes. The whole queue may share this rotation.
                    var axis=entry.Length>1 ? entry : need;
                    double best=0;
                    foreach (var m in _tour._ordinary)
                    {
                        var tip=m.Profile.Full.End;
                        if (tip.Length<1 || !from.Available(m)) continue;
                        float angle=MathF.Atan2(Point2.Cross(tip,axis),Point2.Dot(tip,axis))*180/MathF.PI;
                        if (angle<low || angle>high) continue;
                        double score=tip.Length/(m.Item.BasePrice+.07*Math.Abs(angle));
                        if (score<=best) continue;
                        best=score; heading=angle;
                    }
                }
                var paid=(from.Tail?.End ?? default).Rotate(heading);
                var rest=gate==null ? need-paid : entry-paid;
                double bias=(variant%5)*.08;
                void Fill()
                {
                    while (!_expired() && queue.Count<capacity && rest.Length>.28f)
                    {
                        double best=0;
                        Material? pick=null;
                        float grind=0;
                        Point2 left=default;
                        foreach (var m in _tour._ordinary)
                        {
                            if (price+m.Item.BasePrice>=ceiling) break;
                            if (m.Item.Count<=from.Count+queue.Count)
                            {
                                int n=m.Item.Count;
                                foreach (var k in queue) if (k==m) --n;
                                for (var p=from;p!=null && n>0;p=p.Parent)
                                    if (p.Step?.Action==RecipeAction.Ingredient && p.Step.IngredientId==m.Item.Id) --n;
                                if (n<=0) continue;
                            }
                            foreach (var t in m.Profile.Templates)
                            {
                                var tip=heading==0 ? t.Path.End : t.Path.End.Rotate(heading);
                                var next=rest-tip;
                                // Full displacement may be zero on a loop.
                                // Intermediate grind extrema still compete.
                                double gain=rest.Length-next.Length;
                                if (gain<.08f) continue;
                                double score=gain/(m.Item.BasePrice+bias*rest.Length);
                                if (next.Length<.4f) score*=1.12;
                                if (score<=best) continue;
                                pick=m; grind=t.Grind; best=score; left=next;
                            }
                        }
                        if (pick==null) break;
                        queue.Add(pick);
                        grinds.Add(grind);
                        price+=pick.Item.BasePrice;
                        rest=left;
                    }
                }
                Fill();
                int split=queue.Count-1;
                if (gate!=null)
                {
                    if (split<0 && from.Tail==null || rest.Length>rim+3) return null;
                    rest+=need;
                    Fill();
                }
                if (queue.Count==0 || _expired() || rest.Length>6) return null;
                var links=queue.ToArray();
                var controls=grinds.ToArray();
                if (gate==null) split=variant%links.Length;
                var shot=new CoupledStroke(_tour._request,from,links,controls,split,
                    gate!=null ? 1 : .25f*(1+variant%4),gate,aim);
                CoupledFits++;
                var free=shot.Fit(0,0,_expired);
                if (free.Entrance.Length>.07f || free.Tip.Length>.18f)
                {
                    shot.SetTurn(links.Length-1,heading);
                    shot.Fit(low,high,_expired);
                }
                var turns=new float[links.Length];
                for (int pass=0;pass<2 && !_expired();pass++)
                {
                    double saltPrice=0;
                    for (int i=0;i<links.Length;i++)
                    {
                        var t=shot.TurnAt(i);
                        if (Math.Abs(t)<.0001f) { shot.SetTurn(i,0); continue; }
                        var s=Array.Find(_tour._salts,a=>Unit(a)*t>0 && Math.Abs(Unit(a))>1e-6f);
                        if (s==null) return null;
                        int grains=Math.Min(Remaining(from,s),(int)Math.Round(t/Unit(s)));
                        shot.SetTurn(i,grains*Unit(s));
                        saltPrice+=grains*s.BasePrice;
                    }
                    if (price+saltPrice>=ceiling || _expired()) return null;
                    // After rounding, use only unpriced controls to close the
                    // residual. Queue checks total stock, including repeated salts.
                    shot.Fit(0,0,_expired,fixedTurns:true);
                    var miss=shot.Forecast(out float arc);
                    if (miss.Entrance.Length>.095f) { EntryMisses++; return null; }
                    if (miss.Tip.Length>1.15f) { TipMisses++; return null; }
                    shot.CopyTo(controls,turns);
                    var queued=Queue(from,links,controls,turns,proposed:true);
                    if (queued?.Tail==null || _expired()) return null;
                    if (saltPrice>0) TurnedShots++;
                    var q=FollowShot(queued,gate,arc,shot.Draw);
                    if (q!=null && accept(q))
                    {
                        if (pass!=0) GuardLandings++;
                        return q;
                    }
                    BlockedShots++;
                    if (pass!=0 || _expired() || GuardFits>=4 || links.Length<2 ||
                        !shot.Avoid(queued.Tail,arc,queued.Angle,variant)) break;
                    GuardFits++;
                    shot.Fit(low,high,_expired);
                }
                return null;
            }

            private Stop? FollowShot(Stop start,VortexDefinition? gate,float arc,float draw)
            {
                var q=start;
                if (arc>.01f && (draw>0 || gate!=null))
                {
                    q=Travel(q,null,stop:arc);
                    if (q==null) return null;
                }
                if (gate!=null)
                {
                    if (_sim.TouchingVortex(q.At,q.Angle,0)!=gate || (q=Teleport(q,gate))==null)
                        return null;
                    q.Trace?.Mark(Stage.Jumped);
                }
                if (q.At.DistanceTo(_home)*draw>=.01f)
                {
                    q=Pour(q,q.At+(_home-q.At)*draw);
                    if (q==null) return null;
                    DrawnShots++;
                }
                return q;
            }
        }
    }
}
