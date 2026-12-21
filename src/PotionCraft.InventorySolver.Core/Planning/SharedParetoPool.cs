using System;
using System.Threading;

namespace PotionCraftInventorySolver.Core.Planning;

// Best verified incumbent for every count, not a claim of exhaustive optimality.
// Immutable candidates are published with CAS; search frontiers remain thread-local.
public sealed class SharedParetoPool
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PotionCraftInventorySolver.Core.Model.GameSnapshot,MaterialCostLedger> Ledgers=new();
    private readonly SearchCandidate?[] _best = new SearchCandidate?[16];
    public SearchCandidate? At(int count) => count>=0&&count<_best.Length?Volatile.Read(ref _best[count]):null;
    public bool Publish(SearchRequest request,SearchCandidate candidate)
    {
        var k=candidate.Plan.IngredientCount;
        if(k<0||k>=_best.Length||!candidate.Plan.MeetsOrder)return false;
        var old=At(k);
        if(old!=null&&Compare(candidate,old)>=0)return false;
        var ledger=Ledgers.GetValue(request.Snapshot,s=>new MaterialCostLedger(s)).Estimate(candidate.Plan.Steps);
        if(candidate.Plan.MaterialCost==null||Math.Abs(ledger.Added-candidate.Plan.MaterialCost.Added)>.000001)return false;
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
            old=At(k);if(old!=null&&Compare(candidate,old)>=0)return false;
            if(ReferenceEquals(Interlocked.CompareExchange(ref _best[k],candidate,old),old))return true;
        }
    }
    private static int Compare(SearchCandidate a,SearchCandidate b)
    {
        var grade=b.Plan.PredictedTier.CompareTo(a.Plan.PredictedTier);if(grade!=0)return grade;
        var cost=(a.Plan.MaterialCost?.Added??double.PositiveInfinity).CompareTo(b.Plan.MaterialCost?.Added??double.PositiveInfinity);
        return cost!=0?cost:CandidateVerification.Compare(a,b);
    }
    public double GoalGold(int grade, int maxIngredients = 15, bool allowVortex = true)
    {
        var value=double.PositiveInfinity;
        for(var k=0;k<=Math.Min(maxIngredients,_best.Length-1);k++){var c=At(k);if(c!=null&&c.Plan.PredictedTier==grade&&(allowVortex||!c.Plan.UsesVortex))value=Math.Min(value,c.Plan.MaterialCost?.Added??double.PositiveInfinity);}
        return value;
    }
}

public enum SearchLane { General, Economy, Vortex, Rotation, SingleKind, Clearance }
