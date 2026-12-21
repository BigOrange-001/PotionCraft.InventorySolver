using System;
using System.Collections.Generic;
using System.IO;

namespace PotionCraftInventorySolver.Core.Planning;

// The caller serializes Load and Learn on its background queue. Lookups on
// Routes remain available while a new generation is being written.
public sealed class LearnedRouteStore
{
    private const int SizeLimit = 64 * 1024 * 1024;
    private readonly string _catalog;
    private readonly string _personal;
    private RecipeRouteLibrary _learned = new RecipeRouteLibrary();
    private bool _ready, _dirty;
    public RecipeRouteLibrary Routes { get; } = new RecipeRouteLibrary();

    public LearnedRouteStore(string catalog)
    {
        _catalog = Path.GetFullPath(catalog);
        _personal = Path.ChangeExtension(_catalog, ".learned.routes");
    }

    public void Load()
    {
        _ready = false;
        if (File.Exists(_catalog))
        {
            using var stream = Open(_catalog);
            Routes.Import(stream);
        }
        if (File.Exists(_personal))
        {
            using var stream = Open(_personal);
            _learned = RecipeRouteLibrary.Read(stream);
            stream.Position = 0;
            Routes.Import(stream);
        }
        // An unreadable file must never be silently replaced by an empty one.
        _ready = true;
    }

    private static FileStream Open(string path)
    {
        var input = File.OpenRead(path);
        if (input.Length <= SizeLimit) return input;
        input.Dispose();
        throw new InvalidDataException("Recipe route file exceeds 64 MiB.");
    }

    public bool Learn(SearchRequest request, IReadOnlyList<SearchCandidate> verified)
    {
        if (!_ready || !RecipeRouteLibrary.IsFreshPot(request)) return false;
        foreach (var candidate in verified)
        {
            if (!candidate.Plan.MeetsOrder || !Routes.Remember(request, candidate)) continue;
            _dirty |= _learned.Remember(request, candidate);
        }
        if (!_dirty) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(_personal)!);
        var temp = _personal + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                _learned.Write(file);
                if (file.Length > SizeLimit) throw new InvalidDataException("Local recipe route file exceeds 64 MiB.");
                file.Flush(true);
            }
            if (File.Exists(_personal)) File.Replace(temp, _personal, null);
            else File.Move(temp, _personal);
            _dirty = false;
            return true;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
