using System;

namespace PotionCraftInventorySolver.Core.Planning;

internal sealed partial class SkirtCompoundFloor
{
    // On each leg subsequent pours scale the ordered projected strokes
    // by nondecreasing factors in [0,1]. Their sum is a convex combination
    // of suffixes. A suffix can start at any cursor, but a new ingredient
    // still has to traverse a PREFIX of its native path. In particular it
    // cannot discard all the adverse strokes of every successive copy.
    private sealed class Signed
    {
        private const int C=Progress.Cells,Stride=C+1;
        private const int Rows=Progress.Directions*Stride;
        private readonly int _copies;
        private readonly float[] _prefix=new float[Rows], _suffix=new float[Rows];
        private readonly float[] _interval=new float[Rows*Stride];
        internal Signed(int copies) => _copies=copies;

        internal void AddSector(int j,ReadOnlySpan<float> source,bool first)
        {
            int row=j*Stride;
            float sum=0,peak=0;
            for (int k=0;k<C;k++)
            {
                sum+=source[k];
                peak=Math.Max(peak,sum);
                _prefix[row+k+1]=first ? peak : Math.Max(peak,_prefix[row+k+1]);
            }
            for (int a=0;a<C;a++)
            {
                int dest=(row+a)*Stride;
                float tail=0,best=0;
                for (int k=a;k<C;k++)
                {
                    tail=Math.Max(0,tail+source[k]);
                    best=Math.Max(best,tail);
                    _interval[dest+k+1]=first ? best : Math.Max(best,_interval[dest+k+1]);
                }
                _suffix[row+a]=_interval[dest+C];
            }
        }

        // Round the start down and the first admissible end down to
        // its cell's beginning. Neither operation can discard a solution.
        private static int Find(float[] table,int row,int lo,float amount)
        {
            int high=C;
            while (lo+1<high)
            {
                int mid=(lo+high)/2;
                if (table[row+mid]>=amount) high=mid;
                else lo=mid;
            }
            return lo;
        }

        internal float Advance(int dir,float start,float arrival,float amount,float deadline)
        {
            amount-=.01f;
            if (!(amount>0)) return arrival;
            int first=(int)start/C;
            if (first>=_copies) return float.PositiveInfinity;
            int row=dir*Stride;
            int a=(int)start-first*C;
            float rest=_suffix[row+a];
            if (rest>=amount)
            {
                if (arrival>=(first+1)*C) return arrival;
                int dest=(row+a)*Stride;
                if (_interval[dest+(int)(arrival-first*C)+1]>=amount) return arrival;
                if (deadline<(first+1)*C && _interval[dest+(int)(deadline-first*C)+1]<amount)
                    return float.PositiveInfinity;
                return Math.Max(arrival,first*C+Find(_interval,dest,a,amount));
            }
            int next=first+1;
            if (next>=_copies || next*C>deadline) return float.PositiveInfinity;
            // At a boundary the retained suffix is bounded by the best
            // subarray remaining in the first copy, or by a later full
            // copy's best subarray, plus one best prefix per full copy
            // after it. It may instead start in the final partial copy.
            float whole=_suffix[row],per=_prefix[row+C];
            // When a suffix starts in the next copy, either it reaches
            // the threshold there, or (only if whole < amount) we must
            // add another prefix starting one copy later. In the latter
            // case the extra copy offsets its advantage by exactly per.
            float need=amount-(whole>=amount ? rest : Math.Max(rest,whole-per));
            int earliest=int.MaxValue;
            if (whole>=amount) earliest=next*C+Find(_interval,row*Stride,0,amount);
            if (per>0 && need<=(_copies-next)*per)
            {
                int more=Math.Max(0,(int)Math.Ceiling(need/per)-1);
                earliest=Math.Min(earliest,(next+more)*C+Find(_prefix,row,0,need-more*per));
            }
            return Math.Max(arrival,earliest);
        }
    }
}
