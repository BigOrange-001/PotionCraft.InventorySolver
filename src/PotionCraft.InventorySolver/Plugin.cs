using System;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Configuration;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Presentation;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.GameAccess;
using PotionCraftInventorySolver.Snapshotting;
using PotionCraftInventorySolver.UI;
using PotionCraftInventorySolver.Planning;
using PotionCraftInventorySolver.Integrations;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;

namespace PotionCraftInventorySolver;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
[BepInProcess("Potion Craft.exe")]
public sealed class Plugin : BaseUnityPlugin
{
    public const string PluginGuid = "dev.potioncraft.inventorysolver";
    public const string PluginName = "Potion Craft Inventory Solver";
    public const string PluginVersion = "0.9.7";
    private bool _quitting;
    private readonly NativeAssets _assets = new NativeAssets();
    private readonly RuntimeStartupGate _startup = new RuntimeStartupGate();
    private GameSnapshotReader _reader = null!;
    private SolverController _solver = null!;
    private ConfigEntry<Key> _shortcut = null!;
    private PanelLayoutSettings _layout = null!;
    private ConfigEntry<bool> _logSnapshots = null!;
    private PointerInputGuard? _inputGuard;
    private InventoryPanel? _panel;
    private GardenToolbar? _garden;
    private ConfigEntry<bool> _superGarden = null!;
    private float _nextGardenAttempt;
    private GameObject? _ownedEventSystem;
    private InputSystemUIInputModule? _addedInputModule;
    private TraderStockTooltips? _traderTooltips;
    private AutoHaggleController? _autoHaggle;
    private ExactGrindAssist? _grindAssist;
    private GameSnapshot _snapshot = GameSnapshot.Waiting(0, "等待游戏加载。");
    private bool _guardReady;
    private bool _startCollapsed;
    private float _nextCapture;
    private float _nextSkinAttempt;
    private float _nextPositionLog;
    private string _inventoryLogKey = "\0";
    private string _orderLogKey = "";
    private string _lastReadError = "";
    private bool _runtimeActive;
    private float _nextRuntimeAttempt;

    private void Awake()
    {
        const Key defaultToggle = Key.Insert;
        _shortcut = Config.Bind("Panel", "ToggleKey", defaultToggle,
            "Fold or restore the panel. None disables the shortcut. F8 is reserved for quick load.");
        // BepInEx keeps the old default in existing installations.
        if (_shortcut.Value == Key.F8) _shortcut.Value = defaultToggle;
        CooperativeSearchEngine.PreferredWorkers = Config.Bind("Search", "Workers", 0,
            "搜索并行度。0 自动使用约 80% 逻辑处理器，正数指定上限（最多 32）。").Value;
        _layout = new PanelLayoutSettings(Config);
        _superGarden = Config.Bind("Garden", "SuperGarden", false,
            "仅将种植碰撞半径缩至原来的 1/3，植物保持原大小。密植时贴图可能重叠，关闭后保留种植位置。");
        _logSnapshots = Config.Bind("Diagnostics", "LogSnapshots", true, "Log customer/inventory changes and a bottle-position sample every two seconds.");
        Logger.LogInfo(PluginName + " " + PluginVersion + ": waiting for Unity PlayerInput and loaded game; native hooks deferred.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InitializeRuntime()
    {
        _reader ??= new GameSnapshotReader(_assets);
        InventoryPricing.Warning = message => Logger.LogWarning(message);
        _grindAssist ??= new ExactGrindAssist(message => Logger.LogWarning(message));
        _solver ??= new SolverController(_reader, message => Logger.LogInfo(message),
            System.IO.Path.Combine(Paths.ConfigPath, "PotionCraft.InventorySolver.routes"), _grindAssist);
        _inputGuard ??= new PointerInputGuard(PluginGuid, point =>
            _garden?.HitTest(point) == true || _panel?.HitTest(point) == true);
        _guardReady = _inputGuard.Install(Logger);
        _traderTooltips ??= new TraderStockTooltips(() => _layout.TraderStock, message => Logger.LogWarning(message));
        _traderTooltips.Install();
        _autoHaggle ??= new AutoHaggleController(message => Logger.LogWarning(message), message => Logger.LogInfo(message));
        if (_superGarden.Value) SuperGarden.Set(true, message => Logger.LogWarning(message));
        Logger.LogInfo("Runtime ready: PlayerInput actions and game objects available; native hooks initialized.");
    }

    private void Update()
    {
        var inputReady = RuntimeReadiness.InputReady;
        if (!inputReady || !Application.isFocused) _garden?.Hide();
        if (_runtimeActive && _solver.AutoBrewActive)
        {
            if (!inputReady && RuntimeReadiness.GameReady)
            {
                // LateUpdate still drives the active recipe in this scene.
                _inputGuard?.SetUiInputReady(false); _panel?.SuspendInteraction();
                _nextCapture = 0;
                return;
            }
            if (Application.isFocused && inputReady && Keyboard.current is { } keys &&
                (keys.f10Key.wasPressedThisFrame || keys.escapeKey.wasPressedThisFrame))
                _solver.StopAutoBrew("已手动停止");
        }
        if (VisibilityPolicy.KeepWhileUnfocused(_runtimeActive, Application.isFocused, inputReady))
        {
            _solver?.AbortAutoProbe("窗口失焦，自动对账已停止");
            // Keep the existing Unity canvas, but do not query a native type or manager
            // while an unfocused PlayerInput is temporarily disabled.
            _inputGuard?.SetUiInputReady(false); _panel?.SuspendInteraction(); return;
        }
        if (!inputReady || Time.unscaledTime < _nextRuntimeAttempt) { SuspendRuntime(); return; }
        try
        {
            if (!_startup.TryEnter(inputReady, () => GameUiState.InLoadedGame, InitializeRuntime)) { SuspendRuntime(); return; }
        }
        catch (Exception ex)
        {
            _nextRuntimeAttempt = Time.unscaledTime + 5;
            Logger.LogWarning("Deferred runtime initialization failed: " + ex);
            SuspendRuntime(); return;
        }
        _runtimeActive = true;
        var panelVisible = GameUiState.ShowPanelInCurrentRoom;
        _panel?.SetSceneVisible(panelVisible);
        var toggleKey = _shortcut.Value;
        if (panelVisible && Application.isFocused && toggleKey is not (Key.None or Key.F8) &&
            Keyboard.current is { } keyboard && keyboard[toggleKey].wasPressedThisFrame)
        {
            if (_panel != null) _panel.Toggle(); else _startCollapsed = !_startCollapsed;
        }
        if (Time.unscaledTime >= _nextCapture)
        {
            _nextCapture = Time.unscaledTime + 0.25f;
            var captured = _reader.Capture();
            // Room transitions may briefly lack map data, without unloading the save.
            // A confirmed main-menu/loading transition is handled by SuspendRuntime.
            if (captured.IsReady || !_snapshot.IsReady) _snapshot = captured;
            if (_snapshot.IsReady && _panel == null && Time.unscaledTime >= _nextSkinAttempt)
            {
                _nextSkinAttempt = Time.unscaledTime + 5;
                TryCreatePanel();
            }
            if (_snapshot.IsReady) _panel?.SetSnapshot(_snapshot);
            panelVisible = GameUiState.ShowPanelInCurrentRoom;
            _panel?.SetSceneVisible(panelVisible);
            LogSnapshot();
        }
        _solver.Tick(_snapshot);
        if (!_solver.AutoBrewActive && _solver.ProbesEnabled && Application.isFocused && panelVisible && GameUiState.InAlchemy)
        {
            try { _solver.PollProbe(Keyboard.current, Time.frameCount, Time.deltaTime, _layout.EnableExactGrindAssist ? _grindAssist : null); }
            catch (Exception ex)
            {
                _solver.AbortAutoProbe(ex.GetBaseException().Message);
                _solver.EndProbe();
                Logger.LogWarning("Physics probe stopped: " + ex.GetBaseException().Message);
            }
        }
        _panel?.RefreshRendering();
        UpdateGarden();
        var module = EventSystem.current != null ? EventSystem.current.GetComponent<InputSystemUIInputModule>() : null;
        if (module == null && (_panel != null || _garden != null)) EnsureEventSystem();
        bool ready = Application.isFocused && (_panel?.IsRenderingReady == true || _garden?.Ready == true)
            && module != null && module.isActiveAndEnabled;
        _inputGuard?.SetUiInputReady(ready);
        bool allow = ready && _inputGuard?.AllowUi == true;
        if (_garden?.Ready == true) _garden.AllowInput(allow && _guardReady);
        if (Application.isFocused) _panel?.UpdateInteraction(allow, _guardReady);
        else _panel?.SuspendInteraction();
    }

    private void UpdateGarden()
    {
        if (Time.unscaledTime < _nextGardenAttempt) return;
        try
        {
            if (!GardenActions.Available) { _garden?.Hide(); return; }
            if (_garden == null)
            {
                var skin = RuntimeSkin.TryResolve();
                if (skin == null) { _nextGardenAttempt = Time.unscaledTime + 1; return; }
                _garden = new GardenToolbar(skin, message => Logger.LogInfo(message), enabled =>
                {
                    if (!SuperGarden.Set(enabled, message => Logger.LogWarning(message))) return false;
                    _superGarden.Value = enabled;
                    return true;
                });
            }
            _garden.Show();
        }
        catch (Exception ex)
        {
            _garden?.Dispose(); _garden = null;
            _nextGardenAttempt = Time.unscaledTime + 5;
            Logger.LogWarning("Garden toolbar unavailable: " + ex);
        }
    }

    private void LateUpdate()
    {
        var inputReady = RuntimeReadiness.InputReady;
        if (_runtimeActive && _solver.AutoBrewActive)
        {
            _solver.DriveAutoBrew();
            if (!inputReady) return;
        }
        if (VisibilityPolicy.KeepWhileUnfocused(_runtimeActive, Application.isFocused, inputReady))
        { _panel?.SuspendInteraction(); return; }
        if (!_runtimeActive || !inputReady || !GameUiState.InLoadedGame) { _panel?.SetSceneVisible(false); return; }
        if (_solver.AutoProbeActive)
        {
            if (!Application.isFocused || Keyboard.current == null || !_layout.EnableExactGrindAssist ||
                !GameUiState.InAlchemy || Time.timeScale <= 0)
                _solver.AbortAutoProbe("自动对账已停止，请保持炼金室在前台");
            else _solver.DriveProbe(Time.frameCount);
        }
        _panel?.SetSceneVisible(GameUiState.ShowPanelInCurrentRoom);
        _panel?.RefreshRendering();
        _autoHaggle?.Tick(_layout.AutoHaggle, _layout.AutoHaggleStart);
    }

    private void SuspendRuntime()
    {
        _inputGuard?.SetUiInputReady(false);
        _panel?.SetSceneVisible(false);
        if (!_runtimeActive) return;
        _runtimeActive = false;
        if (_panel != null) _startCollapsed = _panel.Mode == PanelMode.Bookmark;
        _solver?.Attach(null); _panel?.Dispose(); _panel = null; _assets.Clear();
        _garden?.Dispose(); _garden = null;
        ReleaseEventSystem();
        _snapshot = GameSnapshot.Waiting(0, "等待游戏输入与场景就绪。"); _nextCapture = 0;
    }

    private void EnsureEventSystem()
    {
        var system = EventSystem.current ?? Resources.FindObjectsOfTypeAll<EventSystem>().FirstOrDefault(e => e != null && e.isActiveAndEnabled);
        if (system == null)
        {
            _ownedEventSystem = new GameObject("InventorySolver.EventSystem", typeof(EventSystem));
            UnityEngine.Object.DontDestroyOnLoad(_ownedEventSystem);
            system = _ownedEventSystem.GetComponent<EventSystem>();
        }
        // The researched build already supplies this module. Leave its actions and player bindings untouched.
        if (system.GetComponent<InputSystemUIInputModule>() == null)
        {
            _addedInputModule = system.gameObject.AddComponent<InputSystemUIInputModule>();
            _addedInputModule.AssignDefaultActions();
        }
    }

    private void ReleaseEventSystem()
    {
        if (_addedInputModule != null)
        {
            _addedInputModule.UnassignActions(); UnityEngine.Object.Destroy(_addedInputModule);
        }
        if (_ownedEventSystem != null) UnityEngine.Object.Destroy(_ownedEventSystem);
        _ownedEventSystem = null; _addedInputModule = null;
    }

    private void TryCreatePanel()
    {
        try
        {
            var skin = RuntimeSkin.TryResolve();
            if (skin == null) { Logger.LogInfo("Waiting for a native TMP font; no replacement font or game image is bundled."); return; }
            _panel = new InventoryPanel(skin, _assets, _layout, message => Logger.LogInfo(message), message => Logger.LogWarning(message));
            _panel.ExactGrindRequested = step =>
            {
                if (_solver.AutoProbeActive || _solver.AutoBrewActive) return;
                var probe = _solver.ActiveProbeRequest(step);
                var message = _grindAssist?.Execute(_layout.EnableExactGrindAssist, step, _panel?.MapWorld, probe) ?? "研钵接口尚未就绪。";
                if (probe != null)
                    Logger.LogInfo(FormattableString.Invariant($"[PhysicsGrind] id={step.IngredientId} target={step.GrindFraction:R} result={message}"));
                _panel?.ShowNotice(message);
                _nextCapture = 0;
            };
            _solver.Attach(_panel);
            if (_startCollapsed) _panel.Fold();
            _panel.SetSceneVisible(GameUiState.ShowPanelInCurrentRoom);
            Logger.LogInfo("Native UGUI skin: " + skin.Description);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Panel initialization will retry: " + ex.GetBaseException().Message);
            _panel?.Dispose(); _panel = null;
        }
    }

    private void LogSnapshot()
    {
        if (!_snapshot.IsReady)
        {
            if ((_snapshot.Availability == SnapshotAvailability.ReadFailed || _snapshot.Availability == SnapshotAvailability.UnsupportedInterface) &&
                _lastReadError != _snapshot.Message)
            {
                _lastReadError = _snapshot.Message; Logger.LogWarning(_snapshot.Message);
            }
            _inventoryLogKey = "\0"; _orderLogKey = "";
            return;
        }
        _lastReadError = "";
        if (!_logSnapshots.Value) return;
        var inventoryKey = string.Join("|", _snapshot.Inventory.Select(i => i.Id + ":" + i.Count));
        if (inventoryKey != _inventoryLogKey)
        {
            _inventoryLogKey = inventoryKey;
            Logger.LogInfo("Inventory (read only): " + string.Join(", ", _snapshot.Inventory.Select(i => i.Id + "=" + i.Count)));
        }
        var order = _snapshot.Order;
        var orderKey = order == null ? "none" : order.Id + string.Join("|", order.Requirements.Select(r => r.Label + r.Mandatory));
        if (orderKey != _orderLogKey)
        {
            _orderLogKey = orderKey;
            Logger.LogInfo(order == null ? "Customer: no potion order." : "Customer targets: " + string.Join(", ", order.DesiredEffectIds) +
                "; requirements: " + string.Join("; ", order.Requirements.Select(r => (r.Mandatory ? "required " : "optional ") + r.Label)));
        }
        if (_snapshot.Brew != null && Time.unscaledTime >= _nextPositionLog)
        {
            _nextPositionLog = Time.unscaledTime + 2;
            var brew = _snapshot.Brew;
            Logger.LogInfo(string.Format(CultureInfo.InvariantCulture, "Bottle: base={0}, position=({1:F4},{2:F4}), angle={3:F2}, health={4:F3}, heat={5:F3}",
                _snapshot.BaseId, brew.Position.X, brew.Position.Y, brew.Angle, brew.Health, brew.Heat));
        }
    }

    private void OnDisable()
    {
        _garden?.Hide();
        _solver?.StopAutoBrew("模组已停用");
        if (_solver?.AutoProbeActive == true) _solver.EndProbe();
    }

    private void OnApplicationQuit() => _quitting = true;

    private void OnDestroy()
    {
        SuperGarden.Dispose(restorePlants: !_quitting);
        _autoHaggle?.Reset(); _autoHaggle = null;
        _traderTooltips?.Dispose(); _traderTooltips = null;
        _solver?.Dispose();
        BrewMotionSpeed.Uninstall();
        _inputGuard?.Dispose(); _inputGuard = null;
        _panel?.Dispose(); _panel = null;
        _garden?.Dispose(); _garden = null;
        ReleaseEventSystem();
        _assets.Clear();
    }
}
