using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Presentation;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.GameAccess;
using PotionCraftInventorySolver.Snapshotting;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace PotionCraftInventorySolver.UI;

internal sealed class InventoryPanel : IDisposable
{
    private readonly GameObject _root;
    private readonly RectTransform _canvas;
    private readonly RectTransform _panel;
    private readonly RectTransform _bookmark;
    private readonly Canvas _rootCanvas;
    private readonly CursorCanvasBinding _renderBinding;
    private readonly CompactHud _hud;
    private readonly MapWaypointOverlay _waypoints;
    private readonly MapAidOverlay _aids;
    private readonly RectTransform _settings;
    private WorldSnapshot? _mapWorld;
    private readonly PanelLayoutSettings _layout;
    private readonly PanelModeState _mode;
    private readonly StepProgress _progress = new StepProgress();
    private readonly AutomaticStepProgress _automatic = new AutomaticStepProgress();
    private readonly CanvasGroup _interaction;
    private readonly UguiControls _ui;
    private readonly RuntimeSkin _skin;
    private readonly NativeAssets _assets;
    private readonly Image _baseIcon;
    private readonly TextMeshProUGUI _baseLabel;
    private readonly TextMeshProUGUI _orderLabel;
    private readonly TextMeshProUGUI _targetLabel;
    private readonly TextMeshProUGUI _consumptionLabel;
    private readonly TextMeshProUGUI _statusLabel;
    private readonly TextMeshProUGUI _stepsTitle;
    private readonly TextMeshProUGUI _stepsMetaLabel;
    private readonly TextMeshProUGUI _forecastLabel;
    private readonly RectTransform _tags;
    private readonly RectTransform _goalRow;
    private readonly List<EffectGoal> _goals = new List<EffectGoal>();
    public IReadOnlyList<EffectGoal> CompoundGoals => _goals;
    private readonly RectTransform _steps;
    private readonly TMP_Dropdown _dropdown;
    private readonly Button _tierCapButton;
    private readonly Button _adoptButton;
    private readonly Button _optimizationButton;
    private readonly Button _solveButton;
    private readonly Button _cancelButton;
    private readonly Button _continueButton;
    private readonly Button _brewButton;
    private readonly TMP_Text _brewLabel;
    private bool _autoBrewing;
    private string _brewPhase = "";
    private readonly Button _detailsButton;
    private readonly RectTransform _choiceBar;
    private readonly Button[] _choiceButtons = new Button[4];
    private readonly TMP_Text[] _choiceLabels = new TMP_Text[4];
    private readonly TMP_Text _detailsButtonLabel;
    private readonly Toggle _respectOrder;
    private readonly Toggle _allowRotationSalts;
    private readonly TextMeshProUGUI _allowRotationSaltsLabel;
    private readonly Toggle _allowVortex;
    private readonly Toggle _showMapMarkers;
    private readonly List<Action<BrewSnapshot?>> _stepUpdates = new List<Action<BrewSnapshot?>>();
    private readonly List<RectTransform> _stepCards = new List<RectTransform>();
    private int _visibleStep = -2;
    private bool _sceneVisible = true;
    private GameObject? _ownedEventSystem;
    private InputSystemUIInputModule? _addedInputModule;
    private GameSnapshot _snapshot = GameSnapshot.Waiting(0, "等待只读快照。");
    private IReadOnlyList<EffectTarget> _targets = Array.Empty<EffectTarget>();
    private RecipePlan? _plan;
    private SolverStatus _solverStatus = SolverStatus.NotStarted;
    private string _solverDetail = "";
    private string _solverTechDetail = "";
    private string _notice = "";
    private float _noticeUntil;
    private string _selectedId = "";
    private string _targetKey = "";
    private string _orderKey = "";
    private readonly HashSet<string> _selectedBonuses = new HashSet<string>(StringComparer.Ordinal);
    private string _lastAdoptedOrder = "";
    private bool _followCustomer;
    private bool _showDetails;
    private bool _populating;
    private int _maxTargetTier = 3;
    private int _width;
    private int _height;
    private Vector2 _lastCanvasSize;

    public Action? SolveRequested { get; set; }
    public Action? AutoBrewRequested { get; set; }
    internal bool HasCheckedSteps => Enumerable.Range(0, _progress.Count).Any(_progress.IsCompleted);
    public Action? CancelRequested { get; set; }
    public Action? ContinueRequested { get; set; }
    public Action<int>? AlternativeRequested { get; set; }
    public Action? SelectionChanged { get; set; }
    public Action<RecipeStep>? ExactGrindRequested { get; set; }
    public EffectTarget? SelectedTarget => _targets.FirstOrDefault(t => t.Id == (_goals.Count == 0 ? _selectedId : _goals[0].Target.Id));
    public bool RespectOrder => _respectOrder.isOn;
    public bool AllowRotationSalts => _allowRotationSalts.interactable && _allowRotationSalts.isOn;
    public bool AllowVortex => _allowVortex.isOn;
    public bool ShowMapMarkers => _showMapMarkers.isOn;
    public int MaxTargetTier => _maxTargetTier;
    public OptimizationMode Optimization => _layout.Optimization;
    public IReadOnlyList<string> SelectedBonuses => _selectedBonuses.OrderBy(k => k, StringComparer.Ordinal).ToArray();
    public WorldSnapshot? MapWorld => _mapWorld;
    public RecipePlan? Plan => _plan;

    public InventoryPanel(RuntimeSkin skin, NativeAssets assets, PanelLayoutSettings layout, Action<string> log, Action<string>? warning = null)
    {
        _skin = skin; _assets = assets; _layout = layout; _mode = new PanelModeState(layout.ExpandedMode); _ui = new UguiControls(skin);
        _waypoints = new MapWaypointOverlay(log);
        _aids = new MapAidOverlay(warning ?? log, log);
        _root = new GameObject("InventorySolver.Canvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster), typeof(CanvasGroup));
        try
        {
            _root.layer = 5;
            Object.DontDestroyOnLoad(_root);
            _canvas = (RectTransform)_root.transform;
            _rootCanvas = _root.GetComponent<Canvas>();
            _rootCanvas.enabled = false;
            _renderBinding = new CursorCanvasBinding(_rootCanvas, log);
            _renderBinding.Refresh();
            var scaler = _root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;
            _interaction = _root.GetComponent<CanvasGroup>();
            _interaction.interactable = false;
            _interaction.blocksRaycasts = false;
            EnsureEventSystem();

            _panel = UguiControls.Rect("Panel", _canvas);
            _ui.ParchmentFrame(_panel, 11, true);
            UguiControls.Vertical(_panel, (int)PanelDocking.Padding, PanelDocking.Gap);

            // Header (34px)
            var header = UguiControls.Rect("Header", _panel);
            UguiControls.Size(header, PanelDocking.HeaderHeight); UguiControls.Horizontal(header, 4);
            _ui.Surface(header, null, new Color(1, 1, 1, 0)).raycastTarget = true;
            var title = _ui.Label(header, "Title", "配方手札", PanelDocking.TitleFontSize, 32, skin.TitleFont);
            UguiControls.Size(title.rectTransform, 32, flexibleWidth: 1);

            var baseBadge = UguiControls.Rect("BaseBadge", header);
            UguiControls.Size(baseBadge, 28, 106);
            UguiControls.Horizontal(baseBadge, 4).padding = new RectOffset(8, 8, 2, 2);
            _ui.PlateSurface(baseBadge, new Color32(236, 217, 174, 240));
            var baseIconRect = UguiControls.Rect("BaseIcon", baseBadge);
            UguiControls.Size(baseIconRect, 20, 20);
            _baseIcon = baseIconRect.gameObject.AddComponent<Image>();
            _baseIcon.preserveAspect = true; _baseIcon.raycastTarget = false;
            _baseLabel = _ui.Label(baseBadge, "Base", "等待", 14.5f, 24, skin.TitleFont);
            UguiControls.Size(_baseLabel.rectTransform, 24, flexibleWidth: 1);
            UguiControls.FitText(_baseLabel, 12, 14.5f, false);

            _optimizationButton = _ui.Button(header, "Optimization", _layout.Optimization == OptimizationMode.CostFirst ? "优先省钱" : "优先少料", () =>
            {
                _layout.Optimization = _layout.Optimization == OptimizationMode.CostFirst ? OptimizationMode.CountFirst : OptimizationMode.CostFirst;
                if (_optimizationButton != null) _optimizationButton.GetComponentInChildren<TMP_Text>().text = _layout.Optimization == OptimizationMode.CostFirst ? "优先省钱" : "优先少料";
                ClearPlan(); SelectionChanged?.Invoke();
            }, 86, 30, 14);
            _ui.Button(header, "Compact", "极简", () => SetMode(PanelMode.Compact), 52, 30, 14.5f);
            _ui.IconButton(header, "Collapse", skin.MinimizeIdle, skin.MinimizeHover, "—", Fold, 28, 28);
            _ui.IconButton(header, "Close", skin.CloseIdle, skin.CloseHover, "×", Fold, 28, 28);
            _ui.Hairline(header, vertical: false, offset: -2);
            AttachDrag(header, _panel, PanelMode.Full);

            // Body: Horizontal Two Columns (216px)
            var body = UguiControls.Rect("TwoColumns", _panel);
            UguiControls.Size(body, PanelDocking.BodyHeight); UguiControls.Horizontal(body, PanelDocking.Gap * 2);
            _ui.Hairline(body, vertical: true, offset: PanelDocking.LeftColumnFraction);

            // Left Column: Target, Order, Solver Actions, Toggles
            var target = UguiControls.Rect("TargetSection", body);
            UguiControls.Size(target, PanelDocking.BodyHeight, PanelDocking.ColumnWidth(true)); UguiControls.Vertical(target, 0, 2);
            _orderLabel = _ui.Label(target, "Customer", "当前柜台：等待顾客数据", 14.5f, 22);
            UguiControls.FitText(_orderLabel, 13, 14.5f, false);
            _tags = _ui.Scroll(target, "RequirementTags", 54, 0);
            var targetRow = UguiControls.Rect("TargetSelectorRow", target);
            UguiControls.Size(targetRow, 30); UguiControls.Horizontal(targetRow, 4);
            _dropdown = _ui.Dropdown(targetRow, OnManualTarget);
            UguiControls.Size((RectTransform)_dropdown.transform, 30, flexibleWidth: 1);
            UguiControls.FitText(_dropdown.captionText, 14, 15.5f, false);
            _tierCapButton = _ui.Button(targetRow, "TierCap", TargetTierPolicy.Label(_maxTargetTier), CycleTierCap, 76, 30, 13.5f);
            _goalRow = UguiControls.Rect("CompoundGoals", target);
            UguiControls.Size(_goalRow, 25); UguiControls.Horizontal(_goalRow, 2);
            DrawGoals();

            var actions = UguiControls.Rect("Actions", target);
            UguiControls.Size(actions, 30); UguiControls.Horizontal(actions, 3);
            _adoptButton = _ui.Button(actions, "AdoptCustomer", "采用顾客", AdoptCustomer, 86, 34, 14.5f);
            _solveButton = _ui.PrimaryButton(actions, "Solve", "一键求解", () => SolveRequested?.Invoke(), 98, 34, 15);
            _cancelButton = _ui.Button(actions, "Cancel", "取消", () => CancelRequested?.Invoke(), 50, 34, 14.5f);
            _continueButton = _ui.Button(actions, "Continue", "继续", () => ContinueRequested?.Invoke(), 72, 34, 14.5f);
            _cancelButton.interactable = _continueButton.interactable = false;

            var optionRow1 = UguiControls.Rect("SolverOptions1", target);
            UguiControls.Size(optionRow1, 22); UguiControls.Horizontal(optionRow1, 4);
            _respectOrder = _ui.Checkbox(optionRow1, "RespectOrder", _ => { if (_followCustomer) FillCustomerGoals(); ResetSelection(); }, 20);
            _respectOrder.SetIsOnWithoutNotify(true);
            var respectLabel = _ui.Label(optionRow1, "RespectLabel", "遵守顾客限制", 14, 22);
            UguiControls.Size(respectLabel.rectTransform, 22, 96); UguiControls.FitText(respectLabel, 12.5f, 14, false);
            _allowRotationSalts = _ui.Checkbox(optionRow1, "AllowRotationSalts", _ => ResetSelection(), 20);
            _allowRotationSalts.SetIsOnWithoutNotify(true);
            _allowRotationSaltsLabel = _ui.Label(optionRow1, "AllowRotationSaltsLabel", "允许旋转盐", 14, 22);
            UguiControls.Size(_allowRotationSaltsLabel.rectTransform, 22, flexibleWidth: 1);
            UguiControls.FitText(_allowRotationSaltsLabel, 12.5f, 14, false);

            var optionRow2 = UguiControls.Rect("SolverOptions2", target);
            UguiControls.Size(optionRow2, 22); UguiControls.Horizontal(optionRow2, 4);
            _allowVortex = _ui.Checkbox(optionRow2, "AllowVortex", _ => ResetSelection(), 20);
            _allowVortex.SetIsOnWithoutNotify(SearchPolicy.AllowVortexByDefault);
            var vortexLabel = _ui.Label(optionRow2, "AllowVortexLabel", "允许利用漩涡", 14, 22);
            UguiControls.Size(vortexLabel.rectTransform, 22, 96); UguiControls.FitText(vortexLabel, 12.5f, 14, false);
            _showMapMarkers = _ui.Checkbox(optionRow2, "ShowMapMarkers", on => { _layout.MapMarkers = on; SyncWaypoints(); }, 20);
            _showMapMarkers.SetIsOnWithoutNotify(_layout.MapMarkers);
            var markerLabel = _ui.Label(optionRow2, "ShowMapMarkersLabel", "步骤落点", 14, 22);
            UguiControls.Size(markerLabel.rectTransform, 22, flexibleWidth: 1);
            UguiControls.FitText(markerLabel, 12.5f, 14, false);

            _targetLabel = _ui.Label(target, "TargetDetail", "全基底求解 · 冷锅求解", 14, 20);
            UguiControls.FitText(_targetLabel, 12.5f, 14, false);
            _settings = BuildSettings(target);

            // Right Column: Steps List
            var steps = UguiControls.Rect("StepsSection", body);
            UguiControls.Size(steps, PanelDocking.BodyHeight, PanelDocking.ColumnWidth(false)); UguiControls.Vertical(steps, 0, 2);
            steps.gameObject.AddComponent<RectMask2D>();
            var forecastRow = UguiControls.Rect("ForecastRow", steps);
            UguiControls.Size(forecastRow, 40); UguiControls.Horizontal(forecastRow, 4);
            _forecastLabel = _ui.Label(forecastRow, "FixedForecast", "", 15, 40, skin.TitleFont);
            UguiControls.Size(_forecastLabel.rectTransform, 40, flexibleWidth: 1);
            _forecastLabel.maxVisibleLines = 2;
            _brewButton = _ui.Button(forecastRow, "AutoBrew", "自动炼药", () => AutoBrewRequested?.Invoke(), 78, 32, 14);
            _brewLabel = _brewButton.GetComponentInChildren<TMP_Text>();
            var stepsHeader = UguiControls.Rect("StepsHeader", steps);
            UguiControls.Size(stepsHeader, 24); UguiControls.Horizontal(stepsHeader, 4);
            _stepsTitle = _ui.Label(stepsHeader, "StepsTitle", "配药步骤", 15.5f, 24, skin.TitleFont);
            UguiControls.Size(_stepsTitle.rectTransform, 24, flexibleWidth: 1);
            _stepsMetaLabel = _ui.Label(stepsHeader, "StepsMeta", "自动推进 · 可勾选", 13.5f, 24, skin.NumberFont);
            _stepsMetaLabel.color = RuntimeSkin.Muted;
            _stepsMetaLabel.alignment = TextAlignmentOptions.MidlineRight;
            UguiControls.Size(_stepsMetaLabel.rectTransform, 24, 150);
            UguiControls.FitText(_stepsMetaLabel, 11.5f, 13.5f, false);
            _choiceBar = UguiControls.Rect("AlternativePlans", steps);
            UguiControls.Size(_choiceBar, 54);
            UguiControls.Horizontal(_choiceBar, 3);
            for (var i = 0; i < _choiceButtons.Length; ++i)
            {
                int slot = i;
                var button = _ui.Button(_choiceBar, "Plan" + i, "", () => AlternativeRequested?.Invoke(slot), 0, 54, 13);
                UguiControls.Size((RectTransform)button.transform, 54, 0, flexibleWidth: 1);
                var label = button.GetComponentInChildren<TMP_Text>(true);
                UguiControls.FitText(label, 10, 13, false);
                label.maxVisibleLines = 3;
                _choiceButtons[i] = button;
                _choiceLabels[i] = label;
            }
            _choiceBar.gameObject.SetActive(false);
            _steps = _ui.Scroll(steps, "StepList");

            // Footer (66px)
            var footer = UguiControls.Rect("StatusSection", _panel);
            UguiControls.Size(footer, PanelDocking.FooterHeight); UguiControls.Vertical(footer, 0, 2);
            footer.gameObject.AddComponent<RectMask2D>();
            _ui.Hairline(footer, vertical: false, offset: PanelDocking.FooterHeight - 1);

            var footerBar = UguiControls.Rect("FooterBar", footer);
            UguiControls.Size(footerBar, 20); UguiControls.Horizontal(footerBar, 4);
            _consumptionLabel = _ui.Label(footerBar, "Consumption", "本锅用料：—", 13.5f, 20);
            UguiControls.Size(_consumptionLabel.rectTransform, 20, flexibleWidth: 1);
            UguiControls.FitText(_consumptionLabel, 12, 13.5f, false);
            _detailsButton = _ui.Button(footerBar, "DetailsToggle", "详情", ToggleDetails, 66, 20, 12.5f);
            _detailsButtonLabel = _detailsButton.GetComponentInChildren<TMP_Text>();

            var statusContent = _ui.Scroll(footer, "SingleStatus", 44, 0);
            statusContent.GetComponent<VerticalLayoutGroup>().padding = new RectOffset(0, 0, 0, 0);
            _statusLabel = _ui.Label(statusContent, "Status", "全基底求解器 · 等待目标", PanelDocking.SecondaryFontSize);
            // One wrapped, scrollable status. Never shrink or truncate solver explanations.
            _statusLabel.enableAutoSizing = false; _statusLabel.overflowMode = TextOverflowModes.Overflow;

            _hud = new CompactHud(_ui, skin, assets, _canvas, () => SetMode(PanelMode.Full), Fold,
                () => ManualStep(_progress.ActiveIndex, true),
                done => ManualStep(_progress.ActiveIndex, done), RequestExactGrind, () => AutoBrewRequested?.Invoke());
            AttachDrag(_hud.Root, _hud.Root, PanelMode.Compact);

            var bookmarkButton = _ui.Button(_canvas, "Bookmark", "配方手札", () => SetMode(_mode.LastExpanded), 104, 28, 14.5f);
            _bookmark = (RectTransform)bookmarkButton.transform;
            _ui.PlateSurface(_bookmark, new Color32(236, 217, 174, 255), raycast: true);
            var bookmarkText = bookmarkButton.GetComponentInChildren<TMP_Text>();
            if (bookmarkText != null) bookmarkText.font = RuntimeSkin.RequireSafeFont(skin.TitleFont, skin.Font);
            AttachDrag(_bookmark, _bookmark, PanelMode.Bookmark);

            foreach (var mode in new[] { PanelMode.Full, PanelMode.Compact, PanelMode.Bookmark })
            {
                var view = View(mode);
                view.anchorMin = view.anchorMax = new Vector2(0.5f, 1); view.pivot = new Vector2(0.5f, 1);
                view.anchoredPosition = _layout.Position(mode);
            }
            RenderSteps();
            ApplyMode();
            Canvas.ForceUpdateCanvases();
            ClampPosition();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool Expanded => _mode.Mode != PanelMode.Bookmark;
    public bool IsRenderingReady => _sceneVisible && _renderBinding.IsReady;
    public void SuspendInteraction()
    { _interaction.interactable = false; _interaction.blocksRaycasts = false; }
    public void SetSceneVisible(bool visible)
    {
        if (_sceneVisible == visible) return;
        _sceneVisible = visible;
        if (!visible)
        {
            if (_dropdown != null && _dropdown.IsExpanded) { try { _dropdown.Hide(); } catch { } }
            _interaction.interactable = false; _interaction.blocksRaycasts = false; _waypoints.Hide();
            _aids.Hide();
        }
        _root.SetActive(visible);
        if (visible) SyncWaypoints();
    }
    public PanelMode Mode => _mode.Mode;
    public void Toggle() { _mode.ToggleBookmark(); ApplyMode(); }
    public void Fold() => SetMode(PanelMode.Bookmark);
    private void SetMode(PanelMode mode) { _mode.Show(mode); ApplyMode(); }
    private RectTransform View(PanelMode mode) => mode == PanelMode.Full ? _panel : mode == PanelMode.Compact ? _hud.Root : _bookmark;

    private void ApplyMode()
    {
        _dropdown.Hide();
        _panel.gameObject.SetActive(_mode.Mode == PanelMode.Full);
        _hud.Root.gameObject.SetActive(_mode.Mode == PanelMode.Compact);
        _bookmark.gameObject.SetActive(_mode.Mode == PanelMode.Bookmark);
        _layout.Remember(_mode.LastExpanded);
        RefreshCompact(); Canvas.ForceUpdateCanvases(); ClampPosition();
        if (_mode.Mode == PanelMode.Full) { _visibleStep = -2; RefreshProgress(); }
    }

    private void ToggleDetails()
    {
        _showDetails = !_showDetails;
        _settings.gameObject.SetActive(_showDetails);
        if (_showDetails)
        {
            Canvas.ForceUpdateCanvases();
            foreach (var text in _settings.GetComponentsInChildren<GuardedTextMeshProUGUI>(true))
                text.SetAllDirty();
        }
        if (_detailsButtonLabel != null) _detailsButtonLabel.text = _showDetails ? "收起" : "详情";
        UpdateLiveLabels();
        RefreshProgress();
    }

    public bool HitTest(Vector2 position)
    {
        if (!_root.activeInHierarchy || !_renderBinding.IsReady) return false;
        if (_mode.Mode == PanelMode.Full && _dropdown.IsExpanded) return true;
        return RectTransformUtility.RectangleContainsScreenPoint(View(_mode.Mode), position, _renderBinding.EventCamera);
    }

    public void UpdateInteraction(bool allow, bool guardReady)
    {
        if (!_sceneVisible) return;
        if (EventSystem.current == null) EnsureEventSystem();
        var module = EventSystem.current != null ? EventSystem.current.GetComponent<InputSystemUIInputModule>() : null;
        var inputReady = guardReady && _renderBinding.IsReady && module != null && module.isActiveAndEnabled;
        _interaction.interactable = allow && inputReady;
        _interaction.blocksRaycasts = allow && inputReady;
        if (Screen.width != _width || Screen.height != _height || (_canvas.rect.size - _lastCanvasSize).sqrMagnitude > 0.1f)
        {
            _width = Screen.width; _height = Screen.height;
            Canvas.ForceUpdateCanvases();
            ClampPosition();
            _lastCanvasSize = _canvas.rect.size;
        }
        if (!guardReady) _statusLabel.text = "输入保护未就绪；控件已停用，F8 仍可折叠。";
        else if (!inputReady) _statusLabel.text = "原生 UGUI 输入模块未就绪；F8 仍可折叠。";
        else if (!allow) _statusLabel.text = "游戏拖拽进行中；放下手中物品后可操作手札。";
    }

    private void EnsureEventSystem()
    {
        var system = EventSystem.current ?? Resources.FindObjectsOfTypeAll<EventSystem>().FirstOrDefault(e => e != null && e.isActiveAndEnabled);
        if (system == null)
        {
            _ownedEventSystem = new GameObject("InventorySolver.EventSystem", typeof(EventSystem));
            Object.DontDestroyOnLoad(_ownedEventSystem);
            system = _ownedEventSystem.GetComponent<EventSystem>();
        }
        // The researched build already supplies this module. Leave its actions and player bindings untouched.
        if (system.GetComponent<InputSystemUIInputModule>() == null)
        {
            _addedInputModule = system.gameObject.AddComponent<InputSystemUIInputModule>();
            _addedInputModule.AssignDefaultActions();
        }
    }

    public void RefreshRendering()
    {
        if (!_sceneVisible) return;
        _renderBinding.Refresh();
        if (GameUiState.InAlchemy) _waypoints.RefreshZoom(); else _waypoints.Hide();
        var active = _plan != null && _progress.ActiveIndex >= 0 && _progress.ActiveIndex < _plan.Steps.Count ? _plan.Steps[_progress.ActiveIndex] : null;
        _aids.Sync(_snapshot, _mapWorld, SelectedTarget, active, _sceneVisible && GameUiState.InAlchemy, _layout.PourRay, _layout.CollisionEdges, _layout.BottlePeek);
        if (!_renderBinding.IsReady) return;
        foreach (var canvas in _root.GetComponentsInChildren<Canvas>(true))
        {
            if (canvas == _rootCanvas || !canvas.overrideSorting) continue;
            canvas.sortingLayerID = _rootCanvas.sortingLayerID;
            canvas.sortingOrder = _rootCanvas.sortingOrder + (canvas.name == "Blocker" ? 1 : 2);
            canvas.worldCamera = _rootCanvas.worldCamera;
        }
    }

    private void AttachDrag(RectTransform handle, RectTransform view, PanelMode mode) =>
        handle.gameObject.AddComponent<PanelDragHandle>().Configure(_rootCanvas, view, ClampPosition,
            position => { ClampPosition(); _layout.Save(mode, view.anchoredPosition); });

    private void ClampPosition()
    {
        var size = _canvas.rect.size;
        if (size.x < 1 || size.y < 1) return;
        foreach (var mode in new[] { PanelMode.Full, PanelMode.Compact, PanelMode.Bookmark })
        {
            var view = View(mode); var preferred = PanelDocking.Size(mode);
            view.sizeDelta = new Vector2(Mathf.Min(preferred.X, size.x - 24), Mathf.Min(preferred.Y, size.y - 24));
            var p = PanelDocking.Clamp(mode, new Point2(view.anchoredPosition.x, view.anchoredPosition.y), size.x, size.y);
            view.anchoredPosition = new Vector2(p.X, p.Y);
        }
    }

    private void RefreshCompact()
    {
        _brewButton.interactable = _autoBrewing || _plan != null && _progress.ActiveIndex >= 0;
        _hud?.Render(_snapshot, SelectedTarget, _plan, _progress, _automatic.IsManualPending(_progress.ActiveIndex),
            _layout.EnableExactGrindAssist, _brewPhase, Time.unscaledTime < _noticeUntil ? _notice : "");
    }

    internal void SetBrewPhase(string phase)
    {
        if (!_autoBrewing || _brewPhase == phase) return;
        _brewPhase = phase;
        RefreshCompact();
        RenderSolverStatus();
    }

    internal void SetAutoBrewing(bool running)
    {
        _autoBrewing = running;
        _brewPhase = running ? "准备开始" : "";
        _noticeUntil = 0;
        _brewLabel.text = running ? "停止 F10" : "自动炼药";
        _brewLabel.color = running ? RuntimeSkin.Danger : RuntimeSkin.Ink;
        if (running && Mode == PanelMode.Full) SetMode(PanelMode.Compact);
        RefreshProgress();
        RenderSolverStatus();
    }

    internal void CompleteBrewStep(int index, GameSnapshot now)
    {
        _snapshot = now;
        _automatic.SetManual(index, true, _progress, now);
        RefreshProgress();
    }

    private void RequestExactGrind()
    {
        var active = _progress.ActiveIndex;
        if (_sceneVisible && _layout.EnableExactGrindAssist && _plan != null && active >= 0 && active < _plan.Steps.Count &&
            _plan.Steps[active].Action == RecipeAction.Ingredient) ExactGrindRequested?.Invoke(_plan.Steps[active]);
    }
    public void ShowNotice(string message)
    { _notice = message; _noticeUntil = Time.unscaledTime + 6; RenderSolverStatus(); RefreshCompact(); }

    private void SyncWaypoints() => _waypoints.Sync(_snapshot, _plan, _progress, ShowMapMarkers && _sceneVisible && GameUiState.InAlchemy);
    public void SetMapWorld(WorldSnapshot? world) { _mapWorld = world; }

    private RectTransform BuildSettings(Transform parent)
    {
        var rect = UguiControls.Rect("SettingsDrawer", parent); UguiControls.Stretch(rect, 2);
        rect.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        _ui.ParchmentFrame(rect, 7); UguiControls.Vertical(rect, 7, 2);
        rect.gameObject.AddComponent<RectMask2D>();
        _ui.Label(rect, "SettingsTitle", "地图辅助 / 设置", 15, 22, _skin.TitleFont);
        var list = _ui.Scroll(rect, "SettingsList");
        AddSetting(list, "倒基底对齐线", _layout.PourRay, value => _layout.PourRay = value);
        AddSetting(list, "漩涡 / 骨头 / 沼泽边界", _layout.CollisionEdges, value => _layout.CollisionEdges = value);
        AddSetting(list, "瓶心与遮挡路径", _layout.BottlePeek, value => _layout.BottlePeek = value);
        AddSetting(list, "步骤地图标记", _layout.MapMarkers, value => { _layout.MapMarkers = value; _showMapMarkers.SetIsOnWithoutNotify(value); SyncWaypoints(); });
        AddSetting(list, "商人物品库存提示", _layout.TraderStock, value => _layout.TraderStock = value);
        AddSetting(list, "自动讨价还价", _layout.AutoHaggle, value => _layout.AutoHaggle = value);
        AddSetting(list, "按步骤精确研磨", _layout.EnableExactGrindAssist, value =>
        { _layout.EnableExactGrindAssist = value; RefreshProgress(); RefreshCompact(); });
        _ui.Button(rect, "CloseSettings", "返回目标", () => { if (_showDetails) ToggleDetails(); }, height: 24, fontSize: 13);
        rect.gameObject.SetActive(false); return rect;
    }
    private Toggle AddSetting(Transform parent, string title, bool value, Action<bool> changed)
    {
        var row = UguiControls.Rect("Setting", parent); UguiControls.Size(row, 22); UguiControls.Horizontal(row, 6);
        var toggle = _ui.Checkbox(row, "Toggle", changed, 20); toggle.SetIsOnWithoutNotify(value);
        var label = _ui.Label(row, "Label", title, 14, 22, _skin.Font);
        UguiControls.Size(label.rectTransform, 22, flexibleWidth: 1);
        UguiControls.FitText(label, 13, 14, false);
        return toggle;
    }

    private void RefreshProgress()
    {
        foreach (var update in _stepUpdates) update(_snapshot.Brew);
        if (_panel.gameObject.activeInHierarchy && _visibleStep != _progress.ActiveIndex)
        {
            _visibleStep = _progress.ActiveIndex;
            if (_visibleStep >= 0 && _visibleStep < _stepCards.Count)
            {
                Canvas.ForceUpdateCanvases();
                var viewport = (RectTransform)_steps.parent;
                var bounds = RectTransformUtility.CalculateRelativeRectTransformBounds(viewport, _stepCards[_visibleStep]);
                var delta = bounds.min.y < viewport.rect.yMin ? viewport.rect.yMin - bounds.min.y :
                    bounds.max.y > viewport.rect.yMax ? viewport.rect.yMax - bounds.max.y : 0;
                var position = _steps.anchoredPosition;
                position.y = Mathf.Clamp(position.y + delta, 0, Mathf.Max(0, _steps.rect.height - viewport.rect.height));
                _steps.anchoredPosition = position;
            }
        }
        SyncWaypoints();
        RefreshCompact();
    }

    private void ManualStep(int index, bool done)
    {
        if (_autoBrewing) return;
        _automatic.SetManual(index, done, _progress, _snapshot);
        RefreshProgress();
    }

    public void SetSnapshot(GameSnapshot snapshot)
    {
        _snapshot = snapshot;
        UpdateSaltToggleAvailability();
        _solveButton.interactable = snapshot.IsReady && BeamSearch.IsSupportedBase(snapshot.BaseId) && _solverStatus != SolverStatus.Calculating;
        if (!snapshot.IsReady)
        {
            _adoptButton.interactable = false;
            _dropdown.interactable = false;
            _baseLabel.text = "等待地图";
            _baseIcon.sprite = null; _baseIcon.color = new Color(1, 1, 1, 0);
            _orderLabel.text = "当前柜台：数据未就绪";
            _targetLabel.text = snapshot.Message;
            _consumptionLabel.text = "本锅用料：—";
            _statusLabel.text = "只读数据暂不可用";
            _stepsMetaLabel.text = "—";
            _targetKey = _orderKey = "";
            _targets = Array.Empty<EffectTarget>();
            _dropdown.Hide(); _dropdown.ClearOptions();
            ClearChildren(_tags); ClearChildren(_steps);
            _ui.Label(_steps, "Waiting", snapshot.Message, 15);
            _stepUpdates.Clear(); _stepCards.Clear(); _automatic.Clear(); _progress.Reset(0); _plan = null; HideAlternatives();
            _solverStatus = SolverStatus.NotStarted; _solverDetail = ""; _solverTechDetail = "";
            SyncWaypoints();
            RefreshCompact();
            return;
        }

        _baseLabel.text = snapshot.BaseName;
        var orderCount = RespectOrder && new OrderConstraints(snapshot.Order, true).PrefersCount;
        _optimizationButton.GetComponentInChildren<TMP_Text>().text = orderCount ? "少料·订单" : Optimization == OptimizationMode.CostFirst ? "优先省钱" : "优先少料";
        _baseIcon.sprite = ResolveIcon("base:" + snapshot.BaseId);
        _baseIcon.color = _baseIcon.sprite != null ? Color.white : new Color(1, 1, 1, 0);

        var order = snapshot.Order;
        var names = order == null ? Array.Empty<string>() : order.DesiredEffectIds.Select(id =>
            snapshot.Targets.FirstOrDefault(t => t.EffectId == id)?.Name ?? id).ToArray();
        _orderLabel.text = order == null ? "当前柜台：暂无药剂订单" : "顾客可接受：" + (names.Length == 0 ? "未指定药效" : string.Join(" / ", names));
        var orderKey = order == null ? "none" : order.Id + string.Join("|", order.Requirements.Select(r => CustomerBonuses.Key(r) + r.Mandatory + r.Label));
        if (orderKey != _orderKey)
        {
            _orderKey = orderKey;
            if (_followCustomer)
            {
                _lastAdoptedOrder = "";
                _goals.Clear(); DrawGoals();
            }
            _selectedBonuses.Clear();
            foreach (var key in CustomerBonuses.Defaults(order)) _selectedBonuses.Add(key);
            ClearChildren(_tags);
            _ui.Label(_tags, "Restrictions", order == null || order.Requirements.Count == 0 ? "暂无额外条件" : "额外条件", 13.5f, 18);
            if (order != null) foreach (var requirement in order.Requirements)
                {
                    var tag = UguiControls.Rect("Requirement", _tags);
                    UguiControls.Size(tag, 40);
                    UguiControls.Horizontal(tag, 4).padding = new RectOffset(4, 4, 2, 2);
                    _ui.PlateSurface(tag, requirement.Mandatory ? new Color32(224, 186, 138, 245) : new Color32(233, 214, 174, 235));
                    var supported = CustomerBonuses.Supported(requirement);
                    if (!requirement.Mandatory && supported)
                    {
                        var key = CustomerBonuses.Key(requirement);
                        var check = _ui.Checkbox(tag, "BonusSelected", selected =>
                        {
                            if (selected) _selectedBonuses.Add(key); else _selectedBonuses.Remove(key);
                            if (_followCustomer) FillCustomerGoals();
                            ResetSelection();
                            if (_snapshot.IsReady) SolveRequested?.Invoke();
                        }, 20);
                        check.SetIsOnWithoutNotify(_selectedBonuses.Contains(key));
                        var click = tag.gameObject.AddComponent<Button>(); click.targetGraphic = tag.GetComponent<Image>();
                        click.targetGraphic.raycastTarget = true;
                        click.onClick.AddListener(() => check.isOn = !check.isOn);
                    }
                    var prefix = requirement.Mandatory ? "必需 · " : supported ? "加分 · " : "加分提示 · ";
                    var label = _ui.Label(tag, "Text", prefix + requirement.Label, 13.5f, 36, _skin.Font);
                    label.color = supported || requirement.Mandatory ? RuntimeSkin.Ink : RuntimeSkin.Muted;
                    UguiControls.Size(label.rectTransform, 36, flexibleWidth: 1);
                    label.maxVisibleLines = 2;
                }
        }

        var targetKey = snapshot.BaseId + string.Join("|", snapshot.Targets.Select(t => t.Id + ":" + t.Name + ":" + t.Discovery));
        if (targetKey != _targetKey)
        {
            if (_targets.Count > 0 && !string.Equals(_snapshot.BaseId, _targets[0].Id.Split('/')[0], StringComparison.Ordinal))
            {
                _lastAdoptedOrder = "";
                _goals.Clear(); DrawGoals();
            }
            _targetKey = targetKey; _targets = snapshot.Targets;
            var selectedIndex = _targets.ToList().FindIndex(t => t.Id == _selectedId);
            _populating = true;
            _dropdown.Hide(); _dropdown.ClearOptions();
            _dropdown.AddOptions(_targets.Select(t => new TMP_Dropdown.OptionData(
                t.Name + (t.Discovery == EffectDiscovery.Unknown ? " · 未发现" : t.Discovery == EffectDiscovery.Collected ? " · 已收集" : ""),
                _assets.Icon("effect:" + t.EffectId))).ToList());
            selectedIndex = Mathf.Max(0, selectedIndex);
            _dropdown.SetValueWithoutNotify(selectedIndex);
            _dropdown.RefreshShownValue();
            _selectedId = _targets.Count > 0 ? _targets[selectedIndex].Id : "";
            _populating = false;
        }
        _dropdown.interactable = _targets.Count > 0;
        _adoptButton.interactable = order != null && _targets.Any(t => order.DesiredEffectIds.Contains(t.EffectId));
        if (_followCustomer && order != null && order.Id != _lastAdoptedOrder) AdoptCustomer();

        if (!_autoBrewing) _automatic.Observe(snapshot, _progress);
        UpdateLiveLabels();
        RefreshProgress();
    }

    internal void MarkProbeRow(int index)
    {
        if (_plan != null && index >= 0 && index < _plan.Steps.Count && !_progress.IsCompleted(index))
            ManualStep(index, true);
    }

    internal void SelectProbe(string targetId)
    {
        var index = _targets.ToList().FindIndex(t => t.Id == targetId);
        if (index < 0) throw new InvalidOperationException("此基底未找到对账目标");
        _dropdown.SetValueWithoutNotify(index);
        _dropdown.RefreshShownValue();
        OnManualTarget(index);
        SetMode(PanelMode.Full);
    }

    private void OnManualTarget(int index)
    {
        if (_populating || index < 0 || index >= _targets.Count) return;
        _followCustomer = false; _selectedId = _targets[index].Id; ResetSelection();
    }

    private void CycleTierCap()
    {
        _maxTargetTier = TargetTierPolicy.Next(_maxTargetTier);
        var label = _tierCapButton.GetComponentInChildren<TMP_Text>();
        if (label != null) label.text = TargetTierPolicy.Label(_maxTargetTier);
        if (_followCustomer) FillCustomerGoals();
        ResetSelection();
    }

    private void ResetSelection()
    {
        _plan = null; HideAlternatives(); _automatic.Clear(); _progress.Reset(0); _solverStatus = SolverStatus.NotStarted; _solverDetail = ""; _solverTechDetail = "";
        UpdateSaltToggleAvailability();
        _solveButton.interactable = _snapshot.IsReady && BeamSearch.IsSupportedBase(_snapshot.BaseId);
        _cancelButton.interactable = _continueButton.interactable = false;
        RenderSteps(); UpdateLiveLabels(); SyncWaypoints(); SelectionChanged?.Invoke();
    }

    private void UpdateSaltToggleAvailability()
    {
        var noSaltsLocked = _snapshot.IsReady && RespectOrder && _snapshot.Order != null &&
            _snapshot.Order.Requirements.Any(r => r.Mandatory && r.Type == "QuestRequirementNoSalts");
        _allowRotationSalts.interactable = !noSaltsLocked;
        _allowRotationSaltsLabel.color = noSaltsLocked ? RuntimeSkin.Muted : RuntimeSkin.Ink;
        _allowRotationSaltsLabel.text = noSaltsLocked ? "禁盐已锁定" : "允许旋转盐";
    }

    private void DrawGoals()
    {
        ClearChildren(_goalRow);
        _ui.Button(_goalRow, "AddGoal", "+ 多效", () =>
        {
            var target = _targets.FirstOrDefault(t => t.Id == _selectedId);
            if (target == null) return;
            var index = _goals.FindIndex(g => g.Target.Id == target.Id);
            if (_goals.Where(g => g.Target.Id != target.Id).Sum(g => g.Tier) + _maxTargetTier > 5)
            { ShowNotice("总等级不能超过五级，点已添加药效可删除。"); return; }
            var goal = new EffectGoal(target, _maxTargetTier);
            if (index < 0) _goals.Add(goal); else _goals[index] = goal;
            _followCustomer = false; DrawGoals(); ResetSelection();
        }, 56, 25, 13);
        if (_goals.Count == 0)
        {
            _ui.Label(_goalRow, "AddHint", "选药效和等级后添加 · 总计≤5", 12, 25);
            return;
        }
        foreach (var goal in _goals)
        {
            var name = goal.Target.Name;
            var limit = _goals.Count >= 4 ? 2 : 4;
            var title = name.Substring(0, Math.Min(limit, name.Length)) + goal.Tier + "×";
            _ui.Button(_goalRow, "RemoveGoal", title, () =>
            {
                _goals.Remove(goal); _followCustomer = false; DrawGoals(); ResetSelection();
            }, Math.Min(110, 242f / _goals.Count), 25, 12);
        }
    }

    private void FillCustomerGoals()
    {
        _goals.Clear();
        var order = _snapshot.Order;
        var primary = SelectedTarget;
        if (order != null && primary != null && RespectOrder)
        {
            var active = order.Requirements.Where(r => r.Mandatory || _selectedBonuses.Contains(CustomerBonuses.Key(r))).ToArray();
            var extras = active.Where(r => r.Type == "QuestRequirementsAdditionalEffects").ToArray();
            if (extras.Length > 0)
            {
                var tier = active.FirstOrDefault(r => r.Type == "QuestRequirementPotionQuality")?.Amount ?? _maxTargetTier;
                _goals.Add(new EffectGoal(primary, tier));
                foreach (var extra in extras)
                {
                    var side = _targets.FirstOrDefault(t => t.EffectId == extra.ItemId);
                    if (side != null && !_goals.Any(g => g.Target.Id == side.Id))
                        _goals.Add(new EffectGoal(side, Math.Max(1, Math.Min(3, extra.Amount))));
                }
            }
        }
        DrawGoals();
        if (_goals.Count == 1) _ui.Label(_goalRow, "AutoExtra", "+ 自动兼容副效", 12, 25);
    }


    private void AdoptCustomer()
    {
        if (_snapshot.Order == null) return;
        var index = _targets.ToList().FindIndex(t => _snapshot.Order.DesiredEffectIds.Contains(t.EffectId) && t.Discovery != EffectDiscovery.Collected);
        if (index < 0) index = _targets.ToList().FindIndex(t => _snapshot.Order.DesiredEffectIds.Contains(t.EffectId));
        if (index < 0) return;
        _followCustomer = true; _lastAdoptedOrder = _snapshot.Order.Id;
        _respectOrder.SetIsOnWithoutNotify(true);
        _dropdown.SetValueWithoutNotify(index); _dropdown.RefreshShownValue();
        _selectedId = _targets[index].Id; FillCustomerGoals(); ResetSelection();
    }

    private void UpdateLiveLabels()
    {
        var target = _targets.FirstOrDefault(t => t.Id == _selectedId);
        var brew = _snapshot.Brew;
        if (target == null) _targetLabel.text = "当前基底没有可读药效。";
        else if (brew != null)
        {
            var distance = brew.Position.DistanceTo(target.Position);
            var angle = Mathf.Abs(TierRules.DeltaAngle(brew.Angle, target.Rotation));
            _targetLabel.text = _showDetails
                ? string.Format(CultureInfo.InvariantCulture, "目标({0:F2},{1:F2}) · 距 {2:F2} · 角差 {3:F1}° · 命 {4:P0}",
                    target.Position.X, target.Position.Y, distance, angle, brew.Health)
                : string.Format(CultureInfo.InvariantCulture, "距目标 {0:F2} · 角差 {1:F1}° · 生命 {2:P0}",
                    distance, angle, brew.Health);
            if (_maxTargetTier < 3 || TargetTierPolicy.RemainingSlots(brew.CollectedEffects.Count) < 3)
            {
                var effectiveCap = TargetTierPolicy.EffectiveCap(_maxTargetTier, brew.CollectedEffects.Count);
                _targetLabel.text += " · 目标≤" + PlanSummary.Grade(effectiveCap);
            }
        }
        else _targetLabel.text = target.Name;

        if (brew == null) return;
        var usedCount = brew.UsedComponents.Where(c => c.IsIngredient).Sum(c => c.Count);
        var usedKinds = brew.UsedComponents.Count(c => c.IsIngredient);
        var usedSalts = brew.UsedComponents.Where(c => !c.IsIngredient && c.Category == "Salt").Sum(c => c.Count);
        var spent = brew.UsedComponents.Sum(c => c.BasePrice * c.Count);
        _consumptionLabel.text = _plan?.MaterialCost != null
            ? "本锅 " + usedCount + " 件 · 已耗 " + spent.ToString("0.#", CultureInfo.InvariantCulture) + " / 待用 " +
                Math.Max(0, _plan.MaterialCost.Total - spent).ToString("0.#", CultureInfo.InvariantCulture) + " 金币"
            : "本锅 " + usedCount + " 件 / " + usedKinds + " 种 · 盐 " + usedSalts + " 粒";

        var collected = _goals.Count == 0 && target != null && brew.CollectedEffects.Count(e => e == target.EffectId) >= 3;
        var aligned = target != null && target.EffectId == brew.TouchingEffectId && brew.LiveTier == 3;
        if (_solverStatus == SolverStatus.NotStarted || (collected && _solverStatus != SolverStatus.Unsupported && _solverStatus != SolverStatus.KnownImpossible))
        {
            _statusLabel.color = collected || aligned ? RuntimeSkin.Success : RuntimeSkin.Ink;
            var baseStatus = collected ? "三级达成 · 当前锅已收集该药效" : aligned ? "三级对齐 · 可拉风箱收集" :
                "就绪 · " + _snapshot.BaseName + "冷锅待命";
            if (_showDetails)
                baseStatus += string.Format(CultureInfo.InvariantCulture, "\n药瓶 ({0:F2}, {1:F2}) · 角度 {2:F1}° · 热度 {3:P0} · 余路 {4} 段",
                    brew.Position.X, brew.Position.Y, brew.Angle, brew.Heat, brew.RemainingPathCount);
            _statusLabel.text = baseStatus;
        }
        else RenderSolverStatus();
        RefreshCompact();
    }

    public void SetPlan(RecipePlan plan, GameSnapshot baseline, bool compact = true)
    {
        if (!_snapshot.IsReady || plan.TargetId != SelectedTarget?.Id) return;
        HideAlternatives();
        _noticeUntil = 0;
        _steps.GetComponentInParent<ScrollRect>()?.StopMovement();
        _steps.anchoredPosition = Vector2.zero;
        _plan = plan; _automatic.Begin(plan, baseline, _progress, _snapshot);
        RenderSteps(); UpdateLiveLabels(); RefreshProgress();
        if (compact) SetMode(PanelMode.Compact);
    }

    private void HideAlternatives()
    {
        if (_choiceBar == null) return;
        _choiceBar.gameObject.SetActive(false);
        _stepsTitle.transform.parent.gameObject.SetActive(true);
    }

    public void SetAlternatives(IReadOnlyList<PlanAlternative> options, int index)
    {
        if (options.Count < 2 || index < 0 || index >= options.Count || _plan == null || _plan != options[index].Plan)
        { HideAlternatives(); return; }
        _stepsTitle.transform.parent.gameObject.SetActive(false);
        _choiceBar.gameObject.SetActive(true);
        for (int i = 0; i < _choiceButtons.Length; ++i)
        {
            var button = _choiceButtons[i];
            button.gameObject.SetActive(i < options.Count);
            if (i >= options.Count) continue;
            var option = options[i];
            var plan = option.Plan;
            var price = plan.MaterialCost?.Complete == true ?
                plan.MaterialCost.Added.ToString("0.#", CultureInfo.InvariantCulture) + "金" : "价未知";
            var label = _choiceLabels[i];
            label.text = $"{option.Label} {price}\n{plan.IngredientCount}件 {option.Kinds}种 {plan.Steps.Count}步\n" +
                (option.Salt ? "用盐" : "无盐") + (option.Vortex ? " 有涡" : " 无涡");
            label.color = i == index ? RuntimeSkin.Success : RuntimeSkin.Ink;
            button.targetGraphic.color = i == index ? RuntimeSkin.CardActive : RuntimeSkin.CardIdle;
        }
        if (Expanded && _mode.Mode != PanelMode.Full) SetMode(PanelMode.Full);
        _visibleStep = -2;
        RefreshProgress();
    }

    public void ClearPlan()
    {
        _plan = null; HideAlternatives(); _automatic.Clear(); _progress.Reset(0); RenderSteps(); SyncWaypoints();
    }

    public void SetSolverStatus(SolverStatus status, string detail, string techDetail = "")
    {
        _solverStatus = status; _solverDetail = detail;
        if (techDetail.Length > 0 || status == SolverStatus.NotStarted || status == SolverStatus.Cancelled || status == SolverStatus.Stale)
            _solverTechDetail = techDetail;
        _solveButton.interactable = _snapshot.IsReady && BeamSearch.IsSupportedBase(_snapshot.BaseId) && status != SolverStatus.Calculating;
        _cancelButton.interactable = status == SolverStatus.Calculating;
        _continueButton.interactable = PlanSummary.CanContinue(status);
        RenderSolverStatus();
    }

    public void InvalidatePlan(string detail)
    { ClearPlan(); SetSolverStatus(SolverStatus.Stale, detail); }

    private void RenderSolverStatus()
    {
        if (_autoBrewing)
        { _statusLabel.text = _brewPhase + " · 按 F10 停止 · 收效后请手动装瓶"; _statusLabel.color = RuntimeSkin.Success; return; }
        if (Time.unscaledTime < _noticeUntil)
        { _statusLabel.text = _notice; _statusLabel.color = RuntimeSkin.Ink; return; }
        var text = PanelStatus.Format(_solverStatus, _solverDetail);
        if (_showDetails && _snapshot.Brew != null)
        {
            var brew = _snapshot.Brew;
            text += string.Format(CultureInfo.InvariantCulture, "\n[详情] 瓶 ({0:F2}, {1:F2}) · {2:F1}° · 热 {3:P0} · 余路 {4} 段",
                brew.Position.X, brew.Position.Y, brew.Angle, brew.Heat, brew.RemainingPathCount);
            if (_solverTechDetail.Length > 0) text += " · " + _solverTechDetail;
        }
        _statusLabel.text = text;
        _statusLabel.color = _solverStatus == SolverStatus.KnownImpossible ? RuntimeSkin.Danger : RuntimeSkin.Ink;
    }

    private void RenderSteps()
    {
        if (_steps == null) return;
        _forecastLabel.transform.parent.gameObject.SetActive(_plan != null);
        if (_plan != null)
        {
            var name = _targets.FirstOrDefault(t => t.Id == _plan.TargetId)?.Name ?? _plan.TargetId;
            _forecastLabel.text = PlanForecast.Grade(_plan, name) + "\n" + PlanForecast.Cost(_plan);
            _forecastLabel.color = _plan.IsFallback ? RuntimeSkin.GoldAccent : RuntimeSkin.Success;
        }
        ClearChildren(_steps); _stepUpdates.Clear(); _stepCards.Clear(); _visibleStep = -2;
        _stepsTitle.text = "配药步骤";
        if (_plan == null || _plan.Steps.Count == 0)
        {
            _stepsMetaLabel.text = "自动推进 · 可勾选";
            _ui.Label(_steps, "NoPlan", "选择目标并等待锅冷却后点击“一键求解”。每一步完成后自动打勾，也可随时手动勾选确认。", 14.5f);
        }
        else
        {
            var count = _plan.Steps.Count(s => s.Action == RecipeAction.Ingredient);
            _stepsMetaLabel.text = _plan.Steps.Count + " 步 · +" + count + " 件" + (_plan.SaltGrains > 0 ? " · 盐" + _plan.SaltGrains : "");
            for (var i = 0; i < _plan.Steps.Count; i++) AddStep(i + 1, _plan.Steps[i]);
        }
        RefreshProgress();
    }

    private void AddIcon(Transform parent, string id)
    {
        var rect = UguiControls.Rect("Icon", parent);
        UguiControls.Size(rect, 26, 26);
        var image = rect.gameObject.AddComponent<Image>();
        image.sprite = ResolveIcon(id); image.preserveAspect = true; image.raycastTarget = false;
        image.color = image.sprite != null ? Color.white : RuntimeSkin.Muted;
    }

    private Sprite? ResolveIcon(string id)
    {
        var icon = _assets.Icon(id);
        if (icon != null) return icon;
        if (id == "SaltSun") return _skin.SunSaltIcon;
        if (id == "SaltMoon") return _skin.MoonSaltIcon;
        if (id == "base:Water") return _skin.BaseWaterDecor;
        if (id == "base:Oil") return _skin.BaseOilDecor;
        if (id == "base:Wine") return _skin.BaseWineDecor;
        return null;
    }

    private void AddStep(int number, RecipeStep step)
    {
        var card = UguiControls.Rect("Step", _steps);
        _stepCards.Add(card);
        var layout = UguiControls.Vertical(card, 6, 2);
        layout.padding = new RectOffset(10, 6, 5, 5);
        var cardBg = _ui.Surface(card, null, RuntimeSkin.CardIdle);

        var accentRect = UguiControls.Rect("Accent", card);
        accentRect.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        accentRect.anchorMin = Vector2.zero; accentRect.anchorMax = new Vector2(0, 1);
        accentRect.offsetMin = Vector2.zero; accentRect.offsetMax = new Vector2(4, 0);
        var accentImage = accentRect.gameObject.AddComponent<Image>();
        accentImage.raycastTarget = false;
        var baseAccent = step.Action switch
        {
            RecipeAction.Pour => RuntimeSkin.PourAccent,
            RecipeAction.Teleport or RecipeAction.Vortex => RuntimeSkin.MagicAccent,
            RecipeAction.Salt => RuntimeSkin.GoldAccent,
            RecipeAction.Collect => RuntimeSkin.Success,
            _ => RuntimeSkin.Muted
        };

        var header = UguiControls.Rect("Header", card);
        UguiControls.Size(header, 28); UguiControls.Horizontal(header, 5);
        var numBadge = UguiControls.Rect("NumBadge", header);
        UguiControls.Size(numBadge, 24, 28);
        _ui.PlateSurface(numBadge, new Color32(236, 217, 174, 245));
        var index = _ui.Label(numBadge, "Number", number.ToString(), 14.5f, fontOverride: _skin.NumberFont);
        index.alignment = TextAlignmentOptions.Center;
        UguiControls.Stretch(index.rectTransform, 1);

        AddIcon(header, step.IngredientId);
        var name = _ui.Label(header, "Name", step.Name, 15.5f, 28, _skin.TitleFont);
        UguiControls.Size(name.rectTransform, 28, flexibleWidth: 1); UguiControls.FitText(name, 13.5f, 15.5f, false);
        var toggle = _ui.Checkbox(header, "Completed", done => ManualStep(number - 1, done), 22);
        toggle.SetIsOnWithoutNotify(_progress.IsCompleted(number - 1));
        var grindButton = _ui.Button(header, "StepGrind", "磨到位", RequestExactGrind, 48, 26, 12.5f);
        grindButton.gameObject.SetActive(false);

        var instruction = _ui.Label(card, "Instruction", step.Instruction, 14.5f);
        var grind = _ui.Label(card, "Grind", "研磨目标 " + step.GrindFraction.ToString("P1", CultureInfo.InvariantCulture), 13.5f, 36, _skin.NumberFont);
        grind.color = step.GrindInterval?.IsNarrow == true ? RuntimeSkin.Danger : RuntimeSkin.Ink;
        _ui.GrindBar(card, 9, out var fill, out var liveFill);
        var track = (RectTransform)fill.parent;
        fill.anchorMin = new Vector2(step.GrindInterval?.Minimum ?? 0, 0);
        fill.anchorMax = new Vector2(step.GrindInterval?.Maximum ?? Mathf.Clamp01(step.GrindFraction), 1);
        if (step.GrindInterval?.Width <= 0.00001f)
        { fill.offsetMin = new Vector2(-1.5f, 1); fill.offsetMax = new Vector2(1.5f, -1); }

        var error = _ui.Label(card, "Error", "等待实时误差", 13.5f, 22, _skin.NumberFont);
        UguiControls.FitText(error, 12, 13.5f);

        _stepUpdates.Add(brew =>
        {
            var done = _progress.IsCompleted(number - 1);
            var active = _progress.ActiveIndex == number - 1;
            grindButton.gameObject.SetActive(!_autoBrewing && _layout.EnableExactGrindAssist && active && !done && step.Action == RecipeAction.Ingredient);
            toggle.interactable = !_autoBrewing;
            toggle.SetIsOnWithoutNotify(done);
            cardBg.color = active ? RuntimeSkin.CardActive : done ? RuntimeSkin.CardDone : RuntimeSkin.CardIdle;
            accentImage.color = active ? RuntimeSkin.GoldAccent : done ? new Color(baseAccent.r, baseAccent.g, baseAccent.b, 0.35f) : baseAccent;
            name.color = active ? RuntimeSkin.Success : done ? RuntimeSkin.Muted : RuntimeSkin.Ink;
            instruction.color = done ? RuntimeSkin.Muted : RuntimeSkin.Ink;

            index.text = _automatic.IsManualPending(number - 1) ? number + "*" : number.ToString();
            instruction.text = step.Instruction + (_automatic.IsManualPending(number - 1) ? "\n手动待办：请点击勾选确认。" : "");

            var showGrind = !done && step.Action == RecipeAction.Ingredient;
            grind.gameObject.SetActive(showGrind);
            track.gameObject.SetActive(showGrind);
            error.gameObject.SetActive(!done);
            if (done) return;

            UguiControls.Size(error.rectTransform, _showDetails ? 38 : 22);
            if (brew == null) { error.text = "实时数据不可用"; return; }
            var distance = step.ExpectedPosition.HasValue ? brew.Position.DistanceTo(step.ExpectedPosition.Value) : 0;
            var angle = Mathf.Abs(TierRules.DeltaAngle(brew.Angle, step.ExpectedAngle));
            if (step.Action == RecipeAction.Salt)
            {
                error.text = string.Format(CultureInfo.InvariantCulture,
                    "目标 {0:F1}° · 当前 {1:F1}°（差 {2:F1}°）", step.ExpectedAngle, brew.Angle, angle);
                error.color = angle < 0.5f ? RuntimeSkin.Success : RuntimeSkin.Ink;
            }
            else if (step.Action == RecipeAction.VortexPulse)
            {
                error.text = $"热度 {brew.Heat:P1} / {step.TargetHeat:P1} · 距停点 {distance:F3}";
                error.color = distance < 0.05f ? RuntimeSkin.Success : RuntimeSkin.Ink;
            }
            else if (step.Action == RecipeAction.Vortex)
            {
                error.text = step.ExpectedPosition.HasValue ? string.Format(CultureInfo.InvariantCulture,
                    _showDetails ? "目标热度 {0:P0} · 当前 {1:P0}\n出口 ({2:F2}, {3:F2}) · 距 {4:F2}" : "热度 {1:P0} / {0:P0} · 距出口 {4:F2}",
                    step.TargetHeat, brew.Heat, step.ExpectedPosition.Value.X, step.ExpectedPosition.Value.Y, distance) : "按步骤利用漩涡";
                error.color = distance < 0.05f ? RuntimeSkin.Success : RuntimeSkin.Ink;
            }
            else if (step.Action == RecipeAction.Teleport)
            {
                error.text = step.ExpectedPosition.HasValue ? string.Format(CultureInfo.InvariantCulture,
                    _showDetails ? "距传送终点 {2:F3}\n坐标 ({0:F3}, {1:F3})" : "距传送终点 {2:F3}",
                    step.ExpectedPosition.Value.X, step.ExpectedPosition.Value.Y, distance) : "触发晶体传送";
                error.color = distance < 0.015f ? RuntimeSkin.Success : RuntimeSkin.Ink;
            }
            else
            {
                error.text = step.ExpectedPosition.HasValue ? string.Format(CultureInfo.InvariantCulture,
                    _showDetails ? "距停点 {3:F3} · 角差 {4:F1}°\n停止 ({0:F3}, {1:F3}) · {2:F1}°" : "距停点 {3:F3} · 角差 {4:F1}°",
                    step.ExpectedPosition.Value.X, step.ExpectedPosition.Value.Y, step.ExpectedAngle, distance, angle) : "按步骤操作";
                if (step.PositionTolerance > 0.025f) error.text += " · 安全偏差 ≤ " + step.PositionTolerance.ToString("F2", CultureInfo.InvariantCulture);
                error.color = distance <= step.PositionTolerance && angle < 1 ? RuntimeSkin.Success : RuntimeSkin.Ink;
            }

            if (showGrind)
            {
                var isGrinding = brew.MortarIngredientId == step.IngredientId;
                liveFill.gameObject.SetActive(isGrinding);
                var prefix = step.IsTeleportation ? "晶体 · " : "";
                if (isGrinding)
                {
                    liveFill.anchorMin = new Vector2(Mathf.Clamp01(brew.MortarGrind - 0.003f), 0);
                    liveFill.anchorMax = new Vector2(Mathf.Clamp01(brew.MortarGrind + 0.003f), 1);
                    grind.text = prefix + (step.GrindInterval?.Describe() ?? ((step.MinimumGrind ? "至少研磨 " : "研磨 ") + step.GrindFraction.ToString("P1", CultureInfo.InvariantCulture))) + " · 研钵 " + brew.MortarGrind.ToString("P1", CultureInfo.InvariantCulture);
                }
                else grind.text = prefix + (step.GrindInterval?.Describe() ?? ((step.MinimumGrind ? "至少研磨 " : "研磨 ") + step.GrindFraction.ToString("P1", CultureInfo.InvariantCulture)));
                grind.text = UguiControls.FontSafe(grind, grind.text);
                grind.color = step.GrindInterval?.IsNarrow == true ? RuntimeSkin.Danger : isGrinding && step.GrindInterval != null &&
                    brew.MortarGrind >= step.GrindInterval.Minimum && brew.MortarGrind <= step.GrindInterval.Maximum ? RuntimeSkin.Success : RuntimeSkin.Ink;
            }
        });
    }

    private static void ClearChildren(Transform parent)
    {
        for (var i = parent.childCount - 1; i >= 0; i--)
        {
            var child = parent.GetChild(i).gameObject;
            child.SetActive(false); Object.Destroy(child);
        }
    }

    public void Dispose()
    {
        _aids.Dispose();
        _waypoints.Dispose();
        if (_dropdown != null && _dropdown.gameObject != null && _dropdown.IsExpanded)
        {
            try { _dropdown.Hide(); } catch { }
        }
        if (_root != null)
        {
            _root.SetActive(false);
            Object.Destroy(_root);
        }
        if (_addedInputModule != null)
        {
            _addedInputModule.UnassignActions(); Object.Destroy(_addedInputModule);
        }
        if (_ownedEventSystem != null) Object.Destroy(_ownedEventSystem);
        _stepUpdates.Clear();
    }
}
