using System;

namespace PotionCraftInventorySolver.GameAccess;

// Pure lifecycle policy, linked into ContractChecks. Readiness delegates remain lazy:
// querying the game's scene/managers is forbidden before the Unity input precondition.
internal sealed class RuntimeStartupGate
{
    public bool Initialized { get; private set; }
    public bool TryEnter(bool inputReady, Func<bool> gameReady, Action initialize)
    {
        if (!inputReady || !gameReady()) return false;
        if (!Initialized) { initialize(); Initialized = true; }
        return true;
    }
}
