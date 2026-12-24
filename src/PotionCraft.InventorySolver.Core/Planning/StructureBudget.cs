namespace PotionCraftInventorySolver.Core.Planning;

// Fractions are cumulative time cutoffs, not limits on the number of moves.
// Verification is compulsory and may use time from any earlier phase.
internal readonly struct StructureBudget
{
    internal readonly double Explore, Rebuild, Polish;
    internal StructureBudget(int idle, bool productive = false)
    {
        Explore = productive ? .78 : .55;
        Rebuild = productive ? .90 : idle >= 3 ? .90 : .80;
        Polish = .95;
    }
}
