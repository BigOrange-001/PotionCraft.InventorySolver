using System;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal static partial class SkirtStraightener
{
    private sealed partial class Fitter
    {
        // Moving a salt dose by ds changes the displacement by the
        // difference of the tangents before and after that dose, times ds.
        // Refit the continuous stir distances jointly after each discrete
        // grain reduction. Portal landings split the Jacobian into blocks.
        private bool Refit(Line source,Line trial,int first,int last,Point2 offset=default)
        {
            var old=source.Strokes;
            var strokes=trial.Strokes;
            var need=offset;
            Point2 Chord(Stroke s)
            {
                var path=Source(source,s.Piece);
                return (path.AtDistance(s.End)-path.AtDistance(s.Start)).Rotate(s.Spin*_step);
            }
            for (int i=first;i<=last;i++)
            {
                if ((i&255)==255) _checkpoint();
                need+=Chord(old[i]);
            }
            bool portal=old[last].Jump!=null && old[last].Arc==0;
            var jacobian=new Point2[last-first+1];
            for (int it=0;it<=7;it++)
            {
                var residual=need;
                float xx=.0003f, yy=xx, xy=0;
                for (int i=first;i<=last;i++)
                {
                    if ((i&255)==255) _checkpoint();
                    var s=strokes[i];
                    residual-=Chord(s);
                    if (i==last ? last!=strokes.Count-1 || s.Piece+1!=_count : s.Piece!=strokes[i+1].Piece) continue;
                    var path=Source(trial,s.Piece);
                    var tangent=path.AtDistance(s.End+.003f)-path.AtDistance(s.End-.003f);
                    tangent/=Math.Max(.0001f,tangent.Length);
                    var j=tangent.Rotate(s.Spin*_step);
                    if (i!=last) j-=tangent.Rotate(strokes[i+1].Spin*_step);
                    jacobian[i-first]=j;
                    xx+=j.X*j.X;
                    yy+=j.Y*j.Y;
                    xy+=j.X*j.Y;
                }
                if (residual.Length<.001f) return true;
                if (it==7) return residual.Length<(portal ? .45f : .024f);
                float det=xx*yy-xy*xy;
                if (det<1e-11f) return false;
                var dual=new Point2(yy*residual.X-xy*residual.Y,xx*residual.Y-xy*residual.X)/det;
                for (int i=first;i<=last;i++)
                {
                    var s=strokes[i];
                    var change=Point2.Dot(jacobian[i-first],dual);
                    if (Math.Abs(change)<.000001f) continue;
                    float lo=s.Start+.001f;
                    float hi=i==last ? Source(trial,s.Piece).Length : strokes[i+1].End-.001f;
                    if (hi<lo) continue;
                    s.End=Math.Clamp(s.End+Math.Clamp(change,-.5f,.5f),lo,hi);
                    strokes[i]=s;
                    if (i==last) continue;
                    var next=strokes[i+1];
                    next.Start=s.End;
                    strokes[i+1]=next;
                }
            }
            return false;
        }

        private void Polish(Line line)
        {
            // The centering model deliberately ignores hazards, mud and
            // timing. Every improvement must pass the real queued replay.
            var strokes=line.Strokes;
            var trial=new Line(line.Grind,line.First) { QueueAll=line.QueueAll,PourRotation=line.PourRotation };
            // Replaying a long queue repeatedly copies and rotates the
            // remaining vertices. Scale only the number of extra polishing
            // attempts; never trim a stroke from a candidate or its replay.
            long work=(long)strokes.Count*_profile.Full.Points.Count*_count;
            int retries=(int)Math.Max(4,8_000_000/Math.Max(1,work));
            // A projection visits the whole uninterrupted region. Spread
            // the trial cuts over long regions rather than optimizing only
            // their beginning until the deadline.
            int stride=(int)Math.Max(1,(long)strokes.Count*strokes.Count/(128*128));
            foreach (int size in new[]{50,22,9,4,1})
            {
                bool better=false;
                for (int i=size%stride;i<strokes.Count && retries>0 && !_expired();i+=stride)
                {
                    int a=i,b=i;
                    while (a>0 && strokes[a-1].Jump==null && strokes[a-1].Pull==0) a--;
                    while (b+1<strokes.Count && strokes[b].Jump==null && strokes[b].Pull==0) b++;
                    int r=i;
                    while (r<b && strokes[r+1].Piece==strokes[i].Piece && strokes[r+1].Spin==strokes[i].Spin) r++;
                    var spin=strokes[i].Spin;
                    int left=i==0 ? 0 : strokes[i-1].Spin;
                    int right=r+1<strokes.Count ? strokes[r+1].Spin :
                        (int)Math.Round(TierRotation(line)/_step);
                    for (int sign=-1;sign<=1;sign+=2)
                    {
                        int shift=size;
                        if (Turn(left-spin)*sign>0) shift=Math.Min(shift,Math.Abs(Turn(left-spin)));
                        if (Turn(right-spin)*sign>0) shift=Math.Min(shift,Math.Abs(Turn(right-spin)));
                        trial.Strokes.Clear();
                        trial.Strokes.AddRange(strokes);
                        for (int j=i;j<=r;j++)
                        {
                            var changed=strokes[j];
                            changed.Spin=Turn(spin+sign*shift);
                            trial.Strokes[j]=changed;
                        }
                        Price(trial);
                        if (trial.Cost>=line.Cost || !Refit(line,trial,a,b) || _expired()) continue;
                        if (retries--<=0) break;
                        var trace=Replay(trial);
                        if (trace==null || trace[^1].ExpectedPosition!.Value.DistanceTo(_target)>.039f) continue;
                        (line,trial)=(trial,line);
                        strokes=line.Strokes;
                        better=true;
                        break;
                    }
                    i=r;
                }
                if (_expired()) return;
                if (better) Send(line);
                if (retries<=0) break;
            }
        }

        private float TierRotation(Line line) => Simulation.TierRules.DeltaAngle(_angle+line.PourRotation,_request.Target.Rotation);
    }
}
