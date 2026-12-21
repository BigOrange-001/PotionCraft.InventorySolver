namespace PotionCraftInventorySolver.Core.Model;

/// <summary>Own a mouse gesture from press through its release frame, independent of Update ordering.</summary>
public sealed class PointerOwnership
{
    private int _lastFrame = -1;
    private bool _wasHeld;
    private bool _uiOwns;
    private bool _gameOwns;
    private bool _releaseToUi;
    private bool _releaseToGame;

    public bool BlockGamePointer { get; private set; }
    public bool AllowUi { get; private set; } = true;

    public void Sample(int frame, bool overUi, bool held, bool pressedThisFrame, bool gameHasGrabbedItem)
    {
        if (_lastFrame != frame)
        {
            _lastFrame = frame;
            _releaseToUi = _uiOwns && _wasHeld && !held;
            _releaseToGame = _gameOwns && _wasHeld && !held;
            if (!held) { _uiOwns = false; _gameOwns = false; }
            // Additional buttons join the existing gesture; they must never transfer its owner mid-drag.
            if (!_wasHeld && (pressedThisFrame || held))
            {
                _uiOwns = overUi && !gameHasGrabbedItem;
                _gameOwns = !_uiOwns;
            }
            _wasHeld = held;
        }
        AllowUi = !gameHasGrabbedItem && !_gameOwns && !_releaseToGame;
        BlockGamePointer = AllowUi && (_uiOwns || _releaseToUi || overUi);
    }
}
