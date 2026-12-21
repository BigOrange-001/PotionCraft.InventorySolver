using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

namespace PotionCraftInventorySolver.GameAccess;

// This entry point deliberately references Unity only. Do not add game managers,
// Commands, NewInputWrapper, Harmony or game reflection to this class.
internal static class RuntimeReadiness
{
    private static PlayerInput? _checkedPlayer;
    private static InputActionAsset? _checkedActions;
    private static Scene? _brewScene;
    private static bool _restoreBackground;

    // Only a brew started in the fully initialized game can outlive player
    // input. Keyboard, cursor and UI hooks still require a live PlayerInput.
    internal static void BeginBrew()
    {
        _brewScene = SceneManager.GetActiveScene();
        _restoreBackground = !Application.runInBackground;
        if (_restoreBackground) Application.runInBackground = true;
    }

    internal static void EndBrew()
    {
        _brewScene = null;
        if (_restoreBackground) Application.runInBackground = false;
        _restoreBackground = false;
    }

    internal static bool GameReady => _brewScene is { } scene
        ? scene.IsValid() && scene.isLoaded && SceneManager.GetActiveScene() == scene
        : InputReady;

    private static readonly string[] RequiredActions = {
        "Click Primary", "Click Secondary", "Click Middle", "Cursor Position", "Cursor Scroll", "Any Keyboard Key",
        "Gamepad LS", "Gamepad RS", "Gamepad LS Click", "Gamepad RS Click", "Gamepad DPad", "Gamepad A", "Gamepad B",
        "Gamepad X", "Gamepad Y", "Gamepad LT", "Gamepad LB", "Gamepad RT", "Gamepad RB", "Gamepad Start", "Gamepad Back"
    };
    public static bool InputReady
    {
        get
        {
            try
            {
                var players = PlayerInput.all;
                if (players.Count == 0) { _checkedPlayer = null; _checkedActions = null; return false; }
                var player = players[0];
                if (player == null || !player.isActiveAndEnabled || player.actions == null) return false;
                var scene = SceneManager.GetActiveScene();
                if (!scene.IsValid() || !scene.isLoaded) return false;
                var actions = player.actions;
                if (_checkedPlayer == player && _checkedActions == actions) return true;
                // NewInputWrapper caches these actions in its type initializer. An empty
                // or partially assigned PlayerInput is insufficient even when Count > 0.
                foreach (var name in RequiredActions) if (actions.FindAction(name, false) == null) return false;
                _checkedPlayer = player; _checkedActions = actions; return true;
            }
            catch { return false; }
        }
    }
}
