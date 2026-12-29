using System;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

internal static partial class SkirtStraightener
{
    private sealed partial class Fitter
    {
        // Bound total steering cost over one uninterrupted region. A
        // directional reward prices forward motion, while the reference
        // heading penalty controls how much of a detour can be removed.
        private sealed class Directions
        {
            private readonly int _n;
            private readonly Point2[] _directions;
            private readonly float[] _cost;
            private readonly int[] _prior;
            public Directions(int n,float step,int width)
            {
                _n=n;
                _directions=new Point2[n];
                for(int i=0;i<n;i++) _directions[i]=new Point2(1,0).Rotate(i*step);
                _cost=new float[n];
                _prior=new int[n*width];
            }

            public int Index(int spin) => (spin%_n+_n)%_n;
            private int Gap(int a,int b)
            {
                int dx=Math.Abs(a-b);
                return Math.Min(dx,_n-dx);
            }
            private Point2 Spin(Point2 chord,int slot)
            {
                var d=_directions[slot];
                return new Point2(chord.X*d.X-chord.Y*d.Y,chord.X*d.Y+chord.Y*d.X);
            }
            private void Propagate(int at)
            {
                var cost=_cost;
                var src=_prior;
                int n=_n;
                for (int k=0;k<n;k++) src[at+k]=k;
                // A two-sided min-plus distance transform of a circle.
                int end=n-1;
                for (int pass=0;pass<2;pass++)
                {
                    int previous=end;
                    for (int i=0;i<n;previous=i++)
                    {
                        if(cost[i]<=cost[previous]+1)continue;
                        cost[i]=cost[previous]+1;
                        src[at+i]=src[at+previous];
                    }
                }
                for (int pass=0;pass<2;pass++)
                {
                    int previous=0;
                    for (int i=end;i>=0;previous=i--)
                    {
                        if(cost[i]<=cost[previous]+1)continue;
                        cost[i]=cost[previous]+1;
                        src[at+i]=src[at+previous];
                    }
                }
            }
            private readonly struct Sample
            {
                public readonly Point2 Chord;
                public readonly int Spin;
                public readonly float Length;
                public Sample(Point2 chord,int spin,float length) {Chord=chord;Spin=spin;Length=length;}
            }

            public bool Solve(Polyline path,Line source,Line trial,int first,int last,int terminal,float penalty,Action check)
            {
                var old=source.Strokes;
                var strokes=trial.Strokes;
                int count=last-first+1;
                int before=first==0 ? 0 : old[first-1].Piece==old[first].Piece ? Index(old[first-1].Spin) : -1;
                int after=last+1==old.Count ? Index(terminal) : old[last+1].Piece==old[last].Piece ? Index(old[last+1].Spin) : -1;
                var target=default(Point2);
                var sample=new Sample[count];
                var rewards=new Point2[count];
                var picks=new int[count];
                for (int j=0;j<count;j++)
                {
                    var s=old[first+j];
                    var chord=path.AtDistance(s.End)-path.AtDistance(s.Start);
                    var spin=Index(s.Spin);
                    sample[j]=new Sample(chord,spin,s.End-s.Start);
                    target+=Spin(chord,spin);
                }
                var price=default(Point2);
                float best=float.PositiveInfinity;
                bool found=false;
                for(int iter=0;iter<7;iter++)
                {
                    check();
                    for(int k=0;k<_n;k++)_cost[k]=before<0 ? 0 : Gap(before,k);
                    for(int j=0;j<count;j++)
                    {
                        if (j>0) Propagate(j*_n);
                        var s=sample[j];
                        var reward=new Point2(Point2.Dot(s.Chord,price),Point2.Cross(s.Chord,price))+
                            _directions[s.Spin]*(penalty*s.Length);
                        rewards[j]=reward;
                        for(int k=0;k<_n;k++)_cost[k]-=Point2.Dot(_directions[k],reward);
                    }
                    int winner=0;
                    float score=float.PositiveInfinity;
                    for(int k=0;k<_n;k++)
                    {
                        var candidate=_cost[k]+(after<0 ? 0 : Gap(after,k));
                        if(candidate>=score)continue;
                        winner=k; score=candidate;
                    }
                    for(int j=count-1;j>=0;j--)
                    {
                        picks[j]=winner;
                        if (j>0) winner=_prior[j*_n+winner];
                    }
                    // Equal neighboring headings move as a single block.
                    // Linearize that block about its current maximum to
                    // update the two displacement multipliers together.
                    var remain=target;
                    float xx=.00002f,xy=0,yy=xx;
                    bool changed=false;
                    for(int j=0;j<count;)
                    {
                        int k=picks[j];
                        bool locked=j==0 && k==before;
                        var sum=default(Point2);
                        float curvature=0;
                        do
                        {
                            changed|=k!=sample[j].Spin;
                            sum+=Spin(sample[j].Chord,k);
                            curvature+=Point2.Dot(rewards[j],_directions[k]);
                        }while(++j<count && picks[j]==k);
                        remain-=sum;
                        if(locked || j==count && k==after || curvature<1) continue;
                        xx+=sum.Y*sum.Y/curvature;
                        xy-=sum.X*sum.Y/curvature;
                        yy+=sum.X*sum.X/curvature;
                    }
                    float error=remain.Length;
                    if (error<best && changed)
                    {
                        found=true;
                        best=error;
                        for(int j=0;j<count;j++)
                        {
                            var s=old[first+j];
                            s.Spin=picks[j];
                            strokes[first+j]=s;
                        }
                    }
                    if (error<.005f || !changed)break;
                    float det=xx*yy-xy*xy;
                    if (det<=1e-11f)break;
                    var correction=new Point2(yy*remain.X-xy*remain.Y,xx*remain.Y-xy*remain.X)/det;
                    price+=correction*Math.Min(.85f,penalty/Math.Max(1,correction.Length));
                }
                return found;
            }
        }

        private void Shape(Line line)
        {
            var strokes=line.Strokes;
            if (strokes.Count<3 || strokes.Count>160 || _circle<20 || _circle>2000 || _count>4) return;
            var table=new Directions(_circle,_step,Math.Min(35,strokes.Count));
            var trial=new Line(line.Grind,line.First){ QueueAll=line.QueueAll,PourRotation=line.PourRotation };
            int terminal=(int)Math.Round(TierRotation(line)/_step)-(line.Schedule?.Heading??0);
            // Long windows exchange steering between turns. Shorter,
            // overlapping windows keep the path nearer narrow clearances.
            foreach (var (penalty,limit) in new[]{(180f,34),(620f,8),(2500f,6),(90f,12),(1200f,20),
                (425f,8),(65f,5),(4600f,4),(930f,7),(200f,9)})
            {
                bool better=false;
                for(int start=0;start<strokes.Count;)
                {
                    int end=start;
                    while(end+1<strokes.Count && strokes[end].Piece==strokes[end+1].Piece && strokes[end].Jump==null &&
                        strokes[end].Pull==0 && end-start<limit)end++;
                    if (end>start)
                    {
                        trial.Strokes.Clear();
                        trial.Strokes.AddRange(strokes);
                        if (table.Solve(Source(line,strokes[start].Piece),line,trial,start,end,terminal,penalty,_checkpoint))
                        {
                            Price(trial);
                            if(trial.Cost<line.Cost && Refit(line,trial,start,end) && !_expired() &&
                                Replay(trial) is {} trace && trace[^1].ExpectedPosition!.Value.DistanceTo(_target)<.042f)
                            {
                                (line,trial)=(trial,line);
                                strokes=line.Strokes;
                                better=true;
                            }
                        }
                    }
                    int step=end-start==limit ? limit/2+1 : end-start+1;
                    start+=step;
                }
                if (better)
                {
                    terminal=(int)Math.Round(TierRotation(line)/_step)-(line.Schedule?.Heading??0);
                    Send(line);
                }
            }
        }
    }
}
