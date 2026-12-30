using System;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// Record margins separately, in native units. In particular, a tier II
// capture must also leave room below the threshold for tier III.
internal sealed class SkirtClearance
{
    private readonly SearchRequest request;
    private readonly RecipePlan plan;
    internal SkirtClearance(SearchRequest request,RecipePlan plan)
    {
        this.request=request;
        this.plan=plan;
    }
    public const float Health = .005f;
    public const float Contact = .005f;
    public const float Power = .001f;
    public float PowerGap { get; private set; } = 1;
    public float ContactGap { get; private set; } = float.MaxValue;
    public bool Meets(float health) => health>=Health && PowerGap>=Power && ContactGap>=Contact;
    internal const int ExtraGrains = 2;
    internal static bool Buffered(SearchRequest request, RecipePlan plan)
    {
        if(plan.MinimumHealth<Health) return false;
        var margins=new SkirtClearance(request,plan);
        int collected=0;
        for(int i=0;i<plan.Steps.Count;i++)
        {
            var step=plan.Steps[i];
            if(step.Action!=RecipeAction.Collect) continue;
            if(step.ExpectedPosition is not {} at) return false;
            collected++;
            margins.Observe(i,at,step.ExpectedAngle,0,0);
        }
        return collected>0 && margins.Meets(plan.MinimumHealth);
    }

    // Keep numerical bounds and early termination tied to the strict cost.
    // Only choose between two already verified bottles when reporting.
    internal static bool Prefer(SearchRequest request,SearchCandidate? alternative,SearchCandidate current)
    {
        if(request.ExactSkirts==0 || request.SafeOnly || alternative==null || current==alternative) return false;
        var a=alternative.Plan;
        var b=current.Plan;
        return a.MeetsOrder && !a.IsFallback && a.PredictedTier==b.PredictedTier &&
            a.IngredientCount==request.RemainingSkirts &&
            a.IngredientCount==b.IngredientCount && a.SaltGrains>=b.SaltGrains &&
            a.SaltGrains-b.SaltGrains<=ExtraGrains && Buffered(request,a) && !Buffered(request,b);
    }

    public void Observe(int i,Point2 position,float angle,float health,float pending)
    {
        var step=plan.Steps[i];
        if (step.Action!=RecipeAction.Collect) return;
        var goal=request.Compound?.Find(step.IngredientId);
        var target=goal?.Target ?? request.Target;
        var tier=goal?.Tier ?? plan.PredictedTier;
        var world=request.World;
        float gap=(goal?.Radius ?? request.ContactRadius)-
            (position+world.Physics.Offset.Rotate(angle)).DistanceTo(target.Position);
        var power=world.Tiers.RawPower(position.DistanceTo(target.Position),
            TierRules.DeltaAngle(angle,target.Rotation));
        float middle=world.Tiers.Middle;
        PowerGap=Math.Min(PowerGap,tier switch {
            1 => middle-power,
            2 => Math.Min(power-middle,1-power),
            3 => power-1,
            _ => -1
        });
        ContactGap=Math.Min(ContactGap,gap);
    }
}
