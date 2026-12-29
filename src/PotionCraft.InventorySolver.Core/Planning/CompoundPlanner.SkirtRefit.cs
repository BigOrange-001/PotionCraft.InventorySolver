using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    private sealed partial class SkirtTour
    {
        private RecipePlan? _indexed;
        private RecipePlan? _compressionSeed;
        private SkirtCompression? _compression;
        private RecipeStep[]? _offered;
        private readonly Queue<EffectTour.Retuning.Edit> _edits=new();

        // Opposite doses can be reduced together. This preserves their net
        // rotation in the absence of a draw, while changing the displacement
        // of the intervening stroke. Fit those cuts again before replaying.
        private void Index(RecipePlan plan)
        {
            _edits.Clear();
            _indexed=plan;
            if (_refit.Value.Index(plan) is not {} path ||
                EffectTour.StrokeProgram.Read(_refit.Value,path) is not {} program) return;
            var all=new List<EffectTour.Retuning.Edit>();
            int prior=0;
            for (int i=1;i<path.Length;i++)
            {
                if (path[i].Step is not {Action:RecipeAction.Salt} s) continue;
                foreach (int drop in new[]{s.Amount, Math.Min(60,s.Amount), Math.Min(18,s.Amount), 5, 1}.Distinct())
                    if (drop<=s.Amount)
                        all.Add(new EffectTour.Retuning.Edit(program,i,null,0,program.Price-drop,drop,salt:s.Amount-drop));
                if (prior>0 && path[prior].Step is {} opposite && opposite.IngredientId!=s.IngredientId)
                {
                    int common=Math.Min(s.Amount,opposite.Amount);
                    foreach (int drop in new[]{common,common/2,common/5,7,1}.Distinct())
                        if (drop>0 && drop<=common)
                            all.Add(new EffectTour.Retuning.Edit(program,prior,null,0,program.Price-2*drop,2*drop,
                                salt:opposite.Amount-drop,otherSalt:i,otherAmount:s.Amount-drop));
                }
                prior=i;
            }
            foreach (var edit in all.OrderByDescending(e=>e.Merit)) _edits.Enqueue(edit);
        }

        private bool Compress(RecipePlan plan)
        {
            if (_request.Compound!.Goals.Count!=5 || _options.MemoryMiB<192 || _profile.HasCacheDifference ||
                plan.Steps.Count is <45 or >512 || plan.SaltGrains<=_grainFloor ||
                !SearchRequest.IsFreshPot(_request) || _expired()) return false;
            if (_compression==null || plan!=_compressionSeed)
            {
                _compressionSeed=plan;
                _compression=new SkirtCompression(_request,plan.Steps.ToArray(),_sim,_grainFloor,plan.SaltGrains);
                _offered=null;
            }
            long end=Stopwatch.GetTimestamp()+(long)(Math.Min(.13,_options.BudgetSeconds*.05)*Stopwatch.Frequency);
            bool Stop()=>_expired() || Stopwatch.GetTimestamp()>=end;
            _compression.Scan(Stop);
            if (_expired() || _compression.Winner is not {} winner || winner==_offered) return false;
            _offered=winner;
            return SolverRoutes.Replay(_request,winner) is {} steps && !_expired() && _submit(steps);
        }

        private void Polish()
        {
            if (_request.PendingSegments.Count>0 || _options.MemoryMiB<128 || _best() is not {} best) return;
            if (_seeded && (Compress(best) || _expired())) return;
            if (_seeded && (FitGrains(best) || _expired())) return;
            if (_seeded || Trials>45000 && _pass%3==1) TightenTail(best);
            if (_expired() || _best()!=best) return;
            var start=Stopwatch.GetTimestamp();
            if (best!=_indexed) Index(best);
            double slice=Math.Min(.18,_options.BudgetSeconds*.065);
            bool Stop() => _expired() || Stopwatch.GetTimestamp()-start>=slice*Stopwatch.Frequency;
            while (_edits.Count>0 && !Stop())
            {
                var work=_edits.Take(4).ToArray();
                var fit=_refit.Value.Retune(work,double.PositiveInfinity,Stop);
                for (int i=0;i<fit.Tried;i++) _edits.Dequeue();
                if (fit.Steps!=null && !_expired() && _submit(fit.Steps)) break;
                if (fit.Tried==0) break;
            }
        }
    }
}
