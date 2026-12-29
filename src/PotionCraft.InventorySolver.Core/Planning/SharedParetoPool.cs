using System;
using System.Threading;

namespace PotionCraftInventorySolver.Core.Planning;

// Best verified incumbent for every count, not a claim of exhaustive optimality.
// Immutable candidates are published with CAS; search frontiers remain thread-local.
public sealed class SharedParetoPool
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PotionCraftInventorySolver.Core.Model.GameSnapshot,MaterialCostLedger> Ledgers=new();
    // This bounds paid ingredient slots, never pours, spins, or heating.
    internal const int MaxCount = 64;
    internal Action<SearchCandidate>? OnPublish { get; set; }
    private readonly SearchCandidate?[] _best = new SearchCandidate?[MaxCount + 1];
    // Tier III is maximal. Its verified cost at each count can only fall.
    // Cache prefix minima on publication instead of scanning volatile
    // references for every proposed edge. This state belongs to one pool.
    private readonly double[] _tierThree = new double[MaxCount+1];
    public SharedParetoPool() => Array.Fill(_tierThree,double.PositiveInfinity);

    private void PublishBound(int count,double cost)
    {
        for (int i=count;i<_tierThree.Length;i++)
        {
            double old;
            do
            {
                old=Volatile.Read(ref _tierThree[i]);
                if (!(cost<old)) break;
            } while (Interlocked.CompareExchange(ref _tierThree[i],cost,old)!=old);
        }
    }
    public SearchCandidate? At(int count) => count>=0&&count<_best.Length?Volatile.Read(ref _best[count]):null;
    public bool Publish(SearchRequest request,SearchCandidate candidate)
    {
        var k=candidate.Plan.IngredientCount;
        if(k<0||k>=_best.Length||!candidate.Plan.MeetsOrder)return false;
        bool skirts = request.ExactSkirts > 0;
        if (skirts && k != request.RemainingSkirts) return false;
        var old=At(k);
        if(old!=null&&Compare(candidate,old,skirts)>=0)return false;
        var ledger=Ledgers.GetValue(request.Snapshot,s=>new MaterialCostLedger(s)).Estimate(candidate.Plan.Steps);
        if(candidate.Plan.MaterialCost==null||Math.Abs(ledger.Added-candidate.Plan.MaterialCost.Added)>.000001)return false;
        // The zero-salt stopping condition reads this field. A stale total
        // must never terminate a search or lower another worker's bound.
        if (skirts && ledger.Added - k != candidate.Plan.SaltGrains) return false;
        if(!new OrderConstraints(request.Snapshot.Order,request.RespectOrder).Accepts(request, candidate.Plan.Steps, candidate.Plan.PredictedTier))return false;
        var trace=new System.Collections.Generic.List<RecipeStep>();
        var replay=RecipeReplay.Run(request,candidate.Plan,trace:trace);
        if(!replay.Success||replay.Tier!=candidate.Plan.PredictedTier)return false;
        for(var i=0;i<trace.Count;i++)
        {
            var expected=candidate.Plan.Steps[i];var actual=trace[i];
            if(expected.ExpectedPosition.HasValue&&actual.ExpectedPosition.HasValue&&expected.ExpectedPosition.Value.DistanceTo(actual.ExpectedPosition.Value)>expected.PositionTolerance+.0001f)return false;
            if(expected.ExpectedRemainingPathLength.HasValue&&actual.ExpectedRemainingPathLength.HasValue&&
                i+1<trace.Count-1&&Math.Abs(expected.ExpectedRemainingPathLength.Value-actual.ExpectedRemainingPathLength.Value)>.02f)return false;
        }
        while(true)
        {
            old=At(k);if(old!=null&&Compare(candidate,old,skirts)>=0)return false;
            if(ReferenceEquals(Interlocked.CompareExchange(ref _best[k],candidate,old),old))
            {
                if (candidate.Plan.PredictedTier==3) PublishBound(k,candidate.Plan.MaterialCost.Added);
                OnPublish?.Invoke(candidate);
                return true;
            }
        }
    }
    private static int Compare(SearchCandidate a,SearchCandidate b, bool skirts)
    {
        var grade=b.Plan.PredictedTier.CompareTo(a.Plan.PredictedTier);if(grade!=0)return grade;
        if (skirts) return a.Plan.SaltGrains.CompareTo(b.Plan.SaltGrains);
        var cost=(a.Plan.MaterialCost?.Added??double.PositiveInfinity).CompareTo(b.Plan.MaterialCost?.Added??double.PositiveInfinity);
        return cost!=0?cost:CandidateVerification.Compare(a,b);
    }
    public double GoalGold(int grade, int maxIngredients = MaxCount, bool allowVortex = true)
    {
        if (grade==3 && allowVortex && maxIngredients>=0)
            return Volatile.Read(ref _tierThree[Math.Min(maxIngredients,MaxCount)]);
        var value=double.PositiveInfinity;
        for(var k=0;k<=Math.Min(maxIngredients,_best.Length-1);k++){var c=At(k);if(c!=null&&c.Plan.PredictedTier==grade&&(allowVortex||!c.Plan.UsesVortex))value=Math.Min(value,c.Plan.MaterialCost?.Added??double.PositiveInfinity);}
        return value;
    }

    internal bool HasShorterGoal(int grade, int count, bool allowVortex)
    {
        for (var k = 0; k < Math.Min(count, _best.Length); k++)
        {
            var c = At(k);
            if (c != null && c.Plan.PredictedTier == grade && (allowVortex || !c.Plan.UsesVortex)) return true;
        }
        return false;
    }

    internal bool CoversVortex(int grade, int count, double spent, int salt, float minimum)
    {
        for (var k = 0; k <= Math.Min(count, MaxCount); k++)
        {
            var p = At(k)?.Plan;
            if (p != null && p.PredictedTier == grade && p.UsesVortex && p.MaterialCost is { Complete: true } cost &&
                cost.Added <= spent && p.SaltGrains <= salt && p.MinimumHealth >= minimum) return true;
        }
        return false;
    }
}

public enum SearchLane { General, Economy, Vortex, Rotation, SingleKind, Clearance }
