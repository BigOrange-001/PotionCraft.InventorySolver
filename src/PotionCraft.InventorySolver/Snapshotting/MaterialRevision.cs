namespace PotionCraftInventorySolver.Snapshotting;

// Native grinding and dropping can populate sampling/length caches. Keep the
// verified model for this brew, then re-extract before the next solve. Changes
// to actual curves, spacing, minimum prefix or teleport type remain immediate.
internal readonly struct MaterialRevision
{
    private readonly ulong _geometry, _cache;
    internal MaterialRevision(ulong geometry, ulong cache) { _geometry = geometry; _cache = cache; }
    internal bool RequiresRefresh(MaterialRevision current, bool brewing) =>
        current._geometry != _geometry || (!brewing && current._cache != _cache);
}
