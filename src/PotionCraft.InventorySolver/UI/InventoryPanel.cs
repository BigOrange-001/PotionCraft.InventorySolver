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

internal sealed partial class InventoryPanel : IDisposable
{
    private readonly GameObject _root;
    private readonly RectTransform _canvas;
    private readonly RectTransform _panel;
    private readonly RectTransform _bookmark;
    private readonly Canvas _rootCanvas;
    private readonly CursorCanvasBinding _renderBinding;
    private readonly MapWaypointOverlay _waypoints;
    private readonly MapAidOverlay _aids;
    private readonly RectTransform _settings;
    private readonly Toggle _hybrid, _saltedRainbowCap, _v3;
    private Toggle _skirtMode = null!;
    private BudgetSlider _skirtCount = null!;
    private WorldSnapshot? _mapWorld;
    private readonly PanelLayoutSettings _layout;
    private readonly PanelModeState _mode;
    private readonly StepProgress _progress = new StepProgress();
    private readonly AutomaticStepProgress _automatic = new AutomaticStepProgress();
    private readonly CanvasGroup _interaction;
    private readonly UguiControls _ui;
    private readonly RuntimeSkin _skin;
    private readonly NativeAssets _assets;
    private readonly TextMeshProUGUI _orderLabel;
    private readonly TextMeshProUGUI _targetLabel;
    private readonly TextMeshProUGUI _consumptionLabel;
    private readonly TextMeshProUGUI _statusLabel;
    private readonly TextMeshProUGUI _stepsMetaLabel;
    private readonly TextMeshProUGUI _forecastLabel;
    private readonly RectTransform _tags;
    public IReadOnlyList<EffectGoal> CompoundGoals => _selection.Items.Count > 1 ? _selection.Items : Array.Empty<EffectGoal>();
    private readonly RectTransform _steps;
    private readonly Button _adoptButton;
    private readonly Button _optimizationButton;
    private readonly SolverActions _actions;
    private readonly Button _continueButton;
    private readonly TMP_Text _activeLabel;
    private bool _autoBrewing;
    private string _brewPhase = "";
    private readonly Button _detailsButton;
    private readonly RectTransform _choiceBar;
    private readonly Button[] _choiceButtons = new Button[4];
    private readonly TMP_Text[] _choiceLabels = new TMP_Text[4];
    private readonly TMP_Text _detailsButtonLabel;
    private readonly CanvasGroup _orderControls;
    private bool _respectOrder;
    private readonly Toggle _allowVortex;
    private readonly Toggle _safeOnly;
    private readonly List<Action<BrewSnapshot?>> _stepUpdates = new List<Action<BrewSnapshot?>>();
    private readonly List<RectTransform> _stepCards = new List<RectTransform>();
    private int _visibleStep = -2, _pageStart;
    private bool _sceneVisible = true;
    private GameSnapshot _snapshot = GameSnapshot.Waiting(0, "等待只读快照。");
    private IReadOnlyList<EffectTarget> _targets = Array.Empty<EffectTarget>();
    private RecipePlan? _plan;
    private SolverStatus _solverStatus = SolverStatus.NotStarted;
    private string _solverDetail = "";
    private string _solverTechDetail = "";
    private string _notice = "";
    private string _bookmarkNotice = "";
    private float _noticeUntil;
    private string _targetKey = "";
    private string _orderKey = "";
    private readonly HashSet<string> _selectedBonuses = new HashSet<string>(StringComparer.Ordinal);
    private bool _followCustomer;
    private bool _showDetails;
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
    public EffectTarget? SelectedTarget => _selection.Items.Count == 0 ? null :
        _targets.FirstOrDefault(t => t.Id == _selection.Items[0].Target.Id);
    public bool RespectOrder => _respectOrder;
    public bool AllowRotationSalts => _selectionMaterials.Enabled("Moon Salt", true) || _selectionMaterials.Enabled("Sun Salt", true);
    public bool AllowVortex => _allowVortex.isOn;
    public bool AllowMinerals => _items.Keys.Any(id => _items[id].Kind == Group.Mineral && Enabled(id));
    public int ExactSkirts => _layout.SkirtMode ? _layout.SkirtCount : 0;
    public bool UseV3 => _layout.UseV3;
    public bool AllowSaltedRainbowCap => _layout.AllowSaltedRainbowCap;
    public bool SafeOnly => _safeOnly.isOn;
    public int BrewSpeedTenths => _layout.BrewSpeedTenths;
    public bool FastCooling => _layout.FastCooling;
    public bool ShowMapMarkers => _layout.MapMarkers;
    public int MaxTargetTier => _selection.Items.FirstOrDefault()?.Tier ?? 3;
    public OptimizationMode Optimization => ExactSkirts > 0 ? OptimizationMode.CostFirst : _layout.Optimization;
    public IReadOnlyList<string> SelectedBonuses => _selectedBonuses.OrderBy(k => k, StringComparer.Ordinal).ToArray();
    public WorldSnapshot? MapWorld => _mapWorld;
    public RecipePlan? Plan => _plan;

    public InventoryPanel(RuntimeSkin skin, NativeAssets assets, PanelLayoutSettings layout, Action<string> log, Action<string>? warning = null)
    {
        _skin = skin; _assets = assets; _layout = layout; _mode = new PanelModeState(); _ui = new UguiControls(skin);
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
            _interaction.alpha = 1f - _layout.Transparency / 100f;
            _interaction.interactable = false;
            _interaction.blocksRaycasts = false;

            _panel = UguiControls.Rect("Panel", _canvas);
            SolverChrome.Draw(_panel, SolverChrome.Face.Panel);
            UguiControls.Vertical(_panel, (int)PanelDocking.Padding, PanelDocking.Gap);

            var header = UguiControls.Row(_panel, "Header", PanelDocking.HeaderHeight, 8);
            UguiControls.Surface(header, Color.clear, true);
            var title = _ui.Label(header, "Title", "炼药求解器", PanelDocking.TitleFontSize, 32, skin.TitleFont);
            title.color = RuntimeSkin.Success;
            UguiControls.Size(title.rectTransform, 32, 120);
            BuildBaseIndicator(header);
            _ui.Button(header, "Settings", "设置", ToggleSettings, 62);
            _ui.Button(header, "Collapse", "收起", Fold, 68);
            UguiControls.Rule(header);
            AttachDrag(header, _panel, PanelMode.Full);

            var body = UguiControls.Row(_panel, "Workspace", PanelDocking.BodyHeight, PanelDocking.Gap * 2);
            var target = UguiControls.Rect("Planning", body);
            UguiControls.Size(target, PanelDocking.BodyHeight, PanelDocking.ColumnWidth(true));
            UguiControls.Vertical(target, 0, 6);
            BuildSelector(target);
            _settings = BuildSettings(target, out _hybrid, out _saltedRainbowCap, out _v3, out _timeSlider, out _memorySlider, out _segmented);

            var steps = UguiControls.Rect("Recipe", body);
            UguiControls.Size(steps, PanelDocking.BodyHeight, PanelDocking.ColumnWidth(false));
            UguiControls.Vertical(steps, 0, 6);
            var order = UguiControls.Row(steps, "Order", 38);
            UguiControls.Surface(order, RuntimeSkin.Inset);
            order.GetComponent<HorizontalLayoutGroup>().padding = new RectOffset(9, 5, 0, 0);
            _orderLabel = _ui.Label(order, "Customer", "等待读取订单", 15, 32, skin.TitleFont);
            UguiControls.Size(_orderLabel.rectTransform, 32, flexibleWidth: 1);
            UguiControls.FitText(_orderLabel, 12, 15, true);
            _adoptButton = _ui.Button(order, "AdoptCustomer", "按顾客筛选", () => FollowOrder(!RespectOrder), 108, 30, 14);
            _tags = _ui.Scroll(steps, "RequirementTags", 48, 0);
            _orderControls = _tags.gameObject.AddComponent<CanvasGroup>();
            _tags.parent.parent.gameObject.SetActive(false);
            _forecast = UguiControls.Row(steps, "Overview", 60, 8);
            var forecast = _forecast;
            forecast.GetComponent<HorizontalLayoutGroup>().padding = new RectOffset(12, 10, 0, 0);
            UguiControls.Surface(forecast, RuntimeSkin.Inset);
            _resultIcons = UguiControls.Rect("ResultIcons", forecast);
            UguiControls.Horizontal(_resultIcons, 2);
            UguiControls.Size(_resultIcons, 36, 0);
            var heading = UguiControls.Rect("Result", forecast);
            UguiControls.Size(heading, 52, flexibleWidth: 1); UguiControls.Vertical(heading, 0, 0);
            _forecastLabel = _ui.Label(heading, "ResultTitle", "", 18, 28, skin.TitleFont);
            UguiControls.FitText(_forecastLabel, 13, 18, false);
            _stepsMetaLabel = _ui.Label(heading, "Totals", "", 14, 24);
            UguiControls.FitText(_stepsMetaLabel, 12, 14, false);
            _activeLabel = _ui.Label(forecast, "ActiveStep", "", 14, 48);
            UguiControls.Size(_activeLabel.rectTransform, 48, 122);
            _activeLabel.alignment = TextAlignmentOptions.MidlineRight;
            _activeLabel.color = RuntimeSkin.Success;
            UguiControls.FitText(_activeLabel, 12, 14);

            BuildRecipeSave(steps, forecast);
            var tabs = UguiControls.Row(steps, "Tabs", 32);
            _timelineTab = _ui.Button(tabs, "Timeline", "制作步骤", () => OpenTab(RecipeTab.Timeline));
            _materialsTab = _ui.Button(tabs, "Materials", "用料清单", () => OpenTab(RecipeTab.Materials));
            _routesTab = _ui.Button(tabs, "Compare", "路线比较", () => OpenTab(RecipeTab.Routes));
            _replayTab = _ui.Button(tabs, "Replay", "配方回放", () => OpenTab(RecipeTab.Replay));
            BuildReplayList(steps, log);
            _steps = _ui.Scroll(steps, "StepList");
            _materials = _ui.Scroll(steps, "MaterialList");
            _choiceBar = _ui.Scroll(steps, "Routes");
            for (var i = 0; i < _choiceButtons.Length; ++i)
            {
                int slot = i;
                var button = _ui.Button(_choiceBar, "Plan" + i, "", () =>
                {
                    AlternativeRequested?.Invoke(slot);
                    OpenTab(RecipeTab.Timeline);
                }, height: 54);
                var label = button.GetComponentInChildren<TMP_Text>(true);
                UguiControls.FitText(label, 12, 15, true);
                label.maxVisibleLines = 2;
                _choiceButtons[i] = button;
                _choiceLabels[i] = label;
            }

            var footer = UguiControls.Rect("Status", _panel);
            UguiControls.Size(footer, PanelDocking.FooterHeight); UguiControls.Vertical(footer, 0, 2);
            UguiControls.Rule(footer, PanelDocking.FooterHeight + 3);
            var commands = UguiControls.Row(footer, "Commands", 39, 10);
            _optimizationButton = _ui.Button(commands, "Optimization", "优先省钱", () =>
            {
                if (_autoBrewing) return;
                if (ExactSkirts > 0) { ToggleSettings(); return; }
                _layout.Optimization = Optimization == OptimizationMode.CostFirst ? OptimizationMode.CountFirst : OptimizationMode.CostFirst;
                ResetSelection();
            }, 112, 33);
            _safeOnly = Option(commands, "仅安全路线", _layout.SafeOnly, on => { _layout.SafeOnly = on; ResetSelection(); });
            _allowVortex = Option(commands, "允许漩涡", _layout.AllowVortex, on => { _layout.AllowVortex = on; ResetSelection(); });
            _continueButton = _ui.Button(commands, "Continue", "继续", () => ContinueRequested?.Invoke(), 76, 34);
            _actions = new SolverActions(_ui, commands, SolveOrCancel, ExecuteOrStop);
            var footerBar = UguiControls.Row(footer, "Summary", 26);
            _targetLabel = _ui.Label(footerBar, "TargetDetail", "", 14, 24);
            UguiControls.Size(_targetLabel.rectTransform, 24, flexibleWidth: 1);
            UguiControls.FitText(_targetLabel, 11, 14, false);
            _targetLabel.color = RuntimeSkin.Muted;
            _consumptionLabel = _ui.Label(footerBar, "Consumption", "本锅尚未投料", 14, 26);
            UguiControls.Size(_consumptionLabel.rectTransform, 26, flexibleWidth: 1);
            UguiControls.FitText(_consumptionLabel, 12, 14, false);
            var track = UguiControls.Rect("TimeBudget", footerBar);
            UguiControls.Size(track, 6, 180); UguiControls.Surface(track, RuntimeSkin.Line);
            _timeProgress = UguiControls.Rect("Elapsed", track);
            UguiControls.Stretch(_timeProgress); UguiControls.Surface(_timeProgress, RuntimeSkin.Success);
            track.gameObject.SetActive(false);
            _detailsButton = _ui.Button(footerBar, "DetailsToggle", "详情", ToggleDetails, 68, 26, 14);
            _detailsButtonLabel = _detailsButton.GetComponentInChildren<TMP_Text>(true);
            var statusContent = _ui.Scroll(footer, "Explanation", 33, 0);
            statusContent.GetComponent<VerticalLayoutGroup>().padding = new RectOffset(0, 0, 0, 0);
            _statusLabel = _ui.Label(statusContent, "Text", "等待目标", PanelDocking.SecondaryFontSize);
            _statusLabel.enableAutoSizing = false; _statusLabel.overflowMode = TextOverflowModes.Overflow;

            _bookmark = BuildStrip();
            _panel.anchorMin = _panel.anchorMax = _panel.pivot = new Vector2(.5f, 1);
            _panel.anchoredPosition = _layout.Position(PanelMode.Full);
            _bookmark.anchorMin = _bookmark.anchorMax = _bookmark.pivot = new Vector2(.5f, 1);
            _bookmark.anchoredPosition = Vector2.zero;
            HideAlternatives();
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

    public bool IsRenderingReady => _sceneVisible && _renderBinding.IsReady;
    public void SuspendInteraction()
    { _interaction.interactable = false; _interaction.blocksRaycasts = false; }
    public void SetSceneVisible(bool visible)
    {
        if (_sceneVisible == visible) return;
        _sceneVisible = visible;
        if (!visible)
        {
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
    private RectTransform View(PanelMode mode) => mode == PanelMode.Full ? _panel : _bookmark;

    private void ApplyMode()
    {
        _hover = null;
        UpdateHint();
        _panel.gameObject.SetActive(_mode.Mode == PanelMode.Full);
        _bookmark.gameObject.SetActive(_mode.Mode == PanelMode.Bookmark);
        RefreshActions();
        Canvas.ForceUpdateCanvases();
        ClampPosition();
        if (_mode.Mode == PanelMode.Full) { _visibleStep = -2; RefreshProgress(); }
    }

    private void ToggleDetails()
    {
        _showDetails = !_showDetails;
        _visibleStep = -2;
        _detailsButtonLabel.text = _showDetails ? "简略" : "详情";
        UpdateLiveLabels();
        RefreshProgress();
    }

    public bool HitTest(Vector2 position)
    {
        if (!_root.activeInHierarchy || !_renderBinding.IsReady) return false;
        return RectTransformUtility.RectangleContainsScreenPoint(View(_mode.Mode), position, _renderBinding.EventCamera);
    }

    public void UpdateInteraction(bool allow, bool guardReady)
    {
        if (!_sceneVisible) return;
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
        if (!guardReady) _statusLabel.text = "输入保护未就绪，暂时无法点击面板。";
        else if (!inputReady) _statusLabel.text = "游戏输入模块未就绪，暂时无法点击面板。";
        else if (!allow) _statusLabel.text = "游戏拖拽进行中；放下手中物品后可操作手札。";
    }

    public void RefreshRendering()
    {
        if (!_sceneVisible) return;
        _renderBinding.Refresh();
        if (GameUiState.InAlchemy) _waypoints.RefreshZoom(); else _waypoints.Hide();
        var active = _plan != null && _progress.ActiveIndex >= 0 && _progress.ActiveIndex < _plan.Steps.Count ? _plan.Steps[_progress.ActiveIndex] : null;
        _aids.Sync(_snapshot, _mapWorld, SelectedTarget, active, _sceneVisible && GameUiState.InAlchemy, _layout.PourRay, _layout.CollisionEdges, _layout.BottlePeek);
    }

    private void AttachDrag(RectTransform handle, RectTransform view, PanelMode mode) =>
        handle.gameObject.AddComponent<PanelDragHandle>().Configure(_rootCanvas, view, ClampPosition,
            position => { ClampPosition(); _layout.Save(mode, view.anchoredPosition); });

    private void ClampPosition()
    {
        var size = _canvas.rect.size;
        if (size.x < 1 || size.y < 1) return;
        foreach (var mode in new[] { PanelMode.Full, PanelMode.Bookmark })
        {
            var view = View(mode);
            var preferred = PanelDocking.Size(mode);
            view.sizeDelta = new Vector2(preferred.X, preferred.Y);
            var scale = Mathf.Clamp(Mathf.Min((size.x - 24) / preferred.X, (size.y - 24) / preferred.Y), .01f, 1);
            view.localScale = new Vector3(scale, scale, 1);
        }
        var p = PanelDocking.Clamp(PanelMode.Full, new Point2(_panel.anchoredPosition.x, _panel.anchoredPosition.y), size.x, size.y);
        _panel.anchoredPosition = new Vector2(p.X, p.Y);
        _bookmark.anchoredPosition = Vector2.zero;
    }

    private void RefreshActions()
    {
        var calculating = _solverStatus == SolverStatus.Calculating;
        var active = _progress.ActiveIndex;
        var ready = _snapshot.IsReady && BeamSearch.IsSupportedBase(_snapshot.BaseId) && SelectedTarget != null;
        var actions = new SolverActionState(ready, calculating, _autoBrewing, _plan != null, active >= 0, HasCheckedSteps,
            _verifiedPreview);
        _actions.Render(actions, _mode.Mode == PanelMode.Full && _replayTools.gameObject.activeSelf && !_autoBrewing);
        _saveRecipe.interactable = _plan != null && !_autoBrewing && _mapWorld != null;
        _loadReplay.interactable = _snapshot.IsReady && !calculating && !_autoBrewing && _selectedReplay != null;
        _orderControls.interactable = !_autoBrewing;
        _safeOnly.interactable = _allowVortex.interactable = _optimizationButton.interactable = !_autoBrewing;
        _adoptButton.interactable = !_autoBrewing && _snapshot.IsReady && _snapshot.Order != null;
        _activeLabel.text = calculating && !_verifiedPreview ? "正在搜索" : _plan == null ? "" : active < 0 ? "已完成" :
            $"第 {active + 1} / {_plan.Steps.Count} 步\n{StepName(_plan.Steps[active])}";
        _timeProgress.parent.gameObject.SetActive(calculating);
        _timeSlider.SetEnabled(!calculating); _memorySlider.SetEnabled(!calculating); _segmented.interactable = !calculating;
        _hybrid.interactable = !calculating;
        _skirtMode.interactable = _v3.interactable = !calculating && !_autoBrewing;
        _skirtCount.SetEnabled(_skirtMode.interactable && ExactSkirts > 0);
        _saltedRainbowCap.interactable = _skirtMode.interactable && ExactSkirts == 0;
        _continueButton.interactable = !_autoBrewing && PlanSummary.CanContinue(_solverStatus);
        RenderStrip(actions);
    }

    internal void SetBrewPhase(string phase)
    {
        if (!_autoBrewing || _brewPhase == phase) return;
        _brewPhase = phase;
        RefreshActions();
        RenderSolverStatus();
    }

    internal void SetAutoBrewing(bool running)
    {
        _autoBrewing = running;
        _brewPhase = running ? "准备开始" : "";
        _noticeUntil = 0;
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
    public void ShowNotice(string message) => ShowNotice(message, "");
    internal void ShowNotice(string message, string bookmark)
    {
        _notice = message; _bookmarkNotice = bookmark; _noticeUntil = Time.unscaledTime + 6;
        RenderSolverStatus(); RefreshActions();
    }

    private void SyncWaypoints() => _waypoints.Sync(_snapshot, _plan, _progress,
        ShowMapMarkers && _sceneVisible && GameUiState.InAlchemy,
        _steps.gameObject.activeInHierarchy && !_autoBrewing ? _pageStart : _progress.ActiveIndex);
    public void SetMapWorld(WorldSnapshot? world) { _mapWorld = world; }

    private RectTransform BuildSettings(Transform parent, out Toggle hybrid, out Toggle saltedRainbowCap, out Toggle v3,
        out BudgetSlider time, out BudgetSlider memory, out Toggle segmented)
    {
        var rect = UguiControls.Rect("SettingsDrawer", parent); UguiControls.Stretch(rect, 2);
        rect.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        SolverChrome.Draw(rect, SolverChrome.Face.Panel); UguiControls.Vertical(rect, 12, 4);
        rect.gameObject.AddComponent<RectMask2D>();
        _ui.Label(rect, "SettingsTitle", "求解与辅助设置", 15, 22, _skin.TitleFont);
        var list = _ui.Scroll(rect, "SettingsList");
        time = BudgetControl(list, "求解时间", 1, SearchBudget.MaxSeconds, 1, Budget.Seconds,
            value => value < 60 ? value + " 秒" : $"{value / 60} 分 {value % 60:00} 秒", _layout.SetSeconds);
        memory = BudgetControl(list, "估算内存", 1, 64, 64, Budget.MemoryMiB,
            value => value + " MiB", _layout.SetMemory);
        segmented = AddSetting(list, "分段搜索", Budget.Segmented, _layout.SetSegmented);
        _skirtMode = AddSetting(list, "幻影裙模式 · 固定份数，优先省盐", _layout.SkirtMode,
            value => { _layout.SkirtMode = value; ResetSelection(); });
        _skirtCount = BudgetControl(list, "幻影裙", 1, SearchPolicy.MaxSkirts, 1, _layout.SkirtCount,
            value => value + " 份", value => { _layout.SkirtCount = value; ResetSelection(); });
        _ui.Label(list, "SkirtHelp", "份数含已入锅的幻影裙，只比较日盐和月盐总粒数。", 13);
        _ui.Label(list, "SkirtFilterHelp", "暂时替代材料勾选，顾客限制仍然生效。", 13);
        v3 = AddSetting(list, "按 V3 积分计价", UseV3, value =>
        {
            _layout.UseV3 = value;
            ResetSelection();
            RefreshReplayPrices();
        });
        _ui.Label(list, "PricingHelp", "默认按金币选路。幻影裙模式下计价只影响显示。", 13);
        var transparency = BudgetControl(list, "透明度", 0, 80, 1, _layout.Transparency,
            value => value + "%", value => _layout.Transparency = value);
        transparency.onValueChanged.AddListener(value => _interaction.alpha = 1f - value / 100f);
        BudgetControl(list, "自动倍速", 5, 30, 1, BrewSpeedTenths,
            value => (value / 10f).ToString("0.0") + "×", value => _layout.BrewSpeedTenths = value);
        _ui.Label(list, "SpeedHelp", "加盐、倒基底和漩涡移动。锁帧步骤使用原速。", 13);
        saltedRainbowCap = AddSetting(list, "允许盐腌彩虹盖", AllowSaltedRainbowCap,
            value => { _layout.AllowSaltedRainbowCap = value; ResetSelection(); });
        _ui.Label(list, "RainbowHelp", "关闭时优先不用彩虹盖，必要时只用无盐方案。", 13);
        hybrid = AddSetting(list, "同时启用原版 Hybrid A*", Budget.EnableHybridAStar, _layout.SetHybrid);
        AddSetting(list, "分段搜索无改善时提前停止", Budget.AdaptiveStop, _layout.SetAdaptiveStop);
        AddSetting(list, "自动执行时快速冷却", FastCooling, value => _layout.FastCooling = value);
        AddSetting(list, "倒基底对齐线", _layout.PourRay, value => _layout.PourRay = value);
        AddSetting(list, "漩涡 / 骨头 / 沼泽边界", _layout.CollisionEdges, value => _layout.CollisionEdges = value);
        AddSetting(list, "瓶心与遮挡路径", _layout.BottlePeek, value => _layout.BottlePeek = value);
        AddSetting(list, "步骤地图标记", _layout.MapMarkers, value => { _layout.MapMarkers = value; SyncWaypoints(); });
        AddSetting(list, "商人物品库存提示", _layout.TraderStock, value => _layout.TraderStock = value);
        AddSetting(list, "自动讨价还价", _layout.AutoHaggle, value => _layout.AutoHaggle = value);
        AddSetting(list, "按步骤精确研磨", _layout.EnableExactGrindAssist, value =>
        { _layout.EnableExactGrindAssist = value; RefreshProgress(); RefreshActions(); });
        _ui.Label(list, "BudgetHelp", "默认使用几何搜索。分段搜索每 5 秒一轮，共用总时限。内存仅估算搜索状态，不含地图和游戏本体。", 13);
        _ui.Button(rect, "CloseSettings", "返回目标", ToggleSettings, height: 28, fontSize: 14);
        rect.gameObject.SetActive(false); return rect;
    }
    private Toggle AddSetting(Transform parent, string title, bool value, Action<bool> changed)
    {
        var row = UguiControls.Rect("Setting", parent); UguiControls.Size(row, 22); UguiControls.Horizontal(row, 6);
        var toggle = _ui.Checkbox(row, "Toggle", changed, 20); toggle.SetIsOnWithoutNotify(value);
        var label = _ui.Label(row, "Label", title, 14, 22, _skin.Font);
        UguiControls.Size(label.rectTransform, 22, flexibleWidth: 1);
        UguiControls.FitText(label, 13, 14, false);
        UguiControls.ClickLabel(label, toggle);
        return toggle;
    }

    private void RefreshProgress()
    {
        if (_plan?.RankBySalt == true && _steps.gameObject.activeInHierarchy && _visibleStep != _progress.ActiveIndex &&
            _progress.ActiveIndex >= 0 && (_progress.ActiveIndex < _pageStart || _progress.ActiveIndex >= _pageStart + _stepCards.Count))
        {
            RenderSteps();
            return;
        }
        foreach (var update in _stepUpdates) update(_snapshot.Brew);
        if (_steps.gameObject.activeInHierarchy && _visibleStep != _progress.ActiveIndex)
        {
            _visibleStep = _progress.ActiveIndex;
            int row = _visibleStep - _pageStart;
            if (row >= 0 && row < _stepCards.Count)
            {
                Canvas.ForceUpdateCanvases();
                var viewport = (RectTransform)_steps.parent;
                var bounds = RectTransformUtility.CalculateRelativeRectTransformBounds(viewport, _stepCards[row]);
                var delta = bounds.min.y < viewport.rect.yMin ? viewport.rect.yMin - bounds.min.y :
                    bounds.max.y > viewport.rect.yMax ? viewport.rect.yMax - bounds.max.y : 0;
                var position = _steps.anchoredPosition;
                position.y = Mathf.Clamp(position.y + delta, 0, Mathf.Max(0, _steps.rect.height - viewport.rect.height));
                _steps.anchoredPosition = position;
            }
        }
        SyncWaypoints();
        RefreshActions();
    }

    private void ManualStep(int index, bool done)
    {
        if (_autoBrewing) return;
        _automatic.SetManual(index, done, _progress, _snapshot);
        RefreshProgress();
    }

    public void SetSnapshot(GameSnapshot snapshot)
    {
        var baseChanged = _snapshot.BaseId != snapshot.BaseId;
        var slotsChanged = !_snapshot.IsReady || !Collected.SequenceEqual(snapshot.Brew?.CollectedEffects ?? Array.Empty<string>());
        _snapshot = snapshot;
        if (!snapshot.IsReady)
        {
            _adoptButton.interactable = false;
            _selection.Clear();
            _followCustomer = _respectOrder = false;
            _catalogSize = default;
            _counts.Clear();
            RefreshFilters();
            DrawBaseIndicator("");
            _orderLabel.text = "当前柜台：数据未就绪";
            _targetLabel.text = snapshot.Message;
            _consumptionLabel.text = "本锅用料：—";
            _statusLabel.text = "只读数据暂不可用";
            _stepsMetaLabel.text = "—";
            _targetKey = _orderKey = "";
            _targets = Array.Empty<EffectTarget>();
            DrawGoals();
            ClearChildren(_tags); ClearChildren(_steps); ClearChildren(_materials);
            _forecastLabel.text = "等待可用地图"; _materialsTab.interactable = false;
            _ui.Label(_steps, "Waiting", snapshot.Message, 15);
            _stepUpdates.Clear(); _stepCards.Clear(); _automatic.Clear(); _progress.Reset(0); _plan = null; HideAlternatives();
            _solverStatus = SolverStatus.NotStarted; _solverDetail = ""; _solverTechDetail = "";
            SyncWaypoints();
            RefreshActions();
            return;
        }

        var order = snapshot.Order;
        var names = order == null ? Array.Empty<string>() : order.DesiredEffectIds.Select(id =>
            snapshot.Targets.FirstOrDefault(t => t.EffectId == id)?.Name ?? id).ToArray();
        _orderLabel.text = order == null ? "暂无顾客订单" : "订单 · " + (names.Length == 0 ? "未指定药效" : string.Join(" / ", names));
        var orderKey = order == null ? "none" : order.Id + string.Join("/", order.DesiredEffectIds) + string.Join("|", order.Requirements.Select(r => CustomerBonuses.Key(r) + r.Mandatory + r.Label));
        var orderChanged = orderKey != _orderKey;
        var wasFiltering = RespectOrder;
        if (orderChanged)
        {
            _orderKey = orderKey;
            if (order == null) _respectOrder = _followCustomer = false;
            _tags.parent.parent.gameObject.SetActive(order != null && order.Requirements.Count > 0);
            _selectedBonuses.Clear();
            foreach (var key in CustomerBonuses.Defaults(order)) _selectedBonuses.Add(key);
            ClearChildren(_tags);
            _tags.anchoredPosition = Vector2.zero;
            if (order == null || order.Requirements.Count == 0)
                _ui.Label(_tags, "Restrictions", "  暂无额外条件", 14, 24).color = RuntimeSkin.Muted;
            if (order != null) foreach (var requirement in order.Requirements)
                {
                    var tag = UguiControls.Rect("Requirement", _tags);
                    UguiControls.Size(tag, 40);
                    UguiControls.Horizontal(tag, 4).padding = new RectOffset(4, 4, 2, 2);
                    UguiControls.Surface(tag, requirement.Mandatory ? new Color32(240, 211, 170, 255) : RuntimeSkin.CardIdle);
                    var supported = CustomerBonuses.Supported(requirement);
                    if (!requirement.Mandatory && supported)
                    {
                        var key = CustomerBonuses.Key(requirement);
                        var check = _ui.Checkbox(tag, "BonusSelected", selected =>
                        {
                            if (_autoBrewing) return;
                            if (selected) _selectedBonuses.Add(key); else _selectedBonuses.Remove(key);
                            if (!RespectOrder) { _respectOrder = true; _followCustomer = true; }
                            if (_followCustomer) FillCustomerGoals();
                            ResetSelection();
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
                    UguiControls.FitText(label, 12, 14);
                    label.maxVisibleLines = 2;
                }
        }

        var targetKey = snapshot.BaseId + string.Join("|", snapshot.Targets.Select(t => t.Id + ":" + t.Name + ":" + t.Discovery));
        var catalogChanged = SyncCatalog();
        if (catalogChanged || baseChanged) DrawBaseIndicator(snapshot.BaseId);
        var targetsChanged = targetKey != _targetKey;
        _targetKey = targetKey;
        _targets = snapshot.Targets;
        if (baseChanged) _selection.Clear();
        var stockChanged = catalogChanged || _counts.Count != snapshot.Inventory.Count;
        foreach (var item in snapshot.Inventory)
            if (Stock(item.Id) != item.Count) stockChanged = true;
        if (stockChanged)
        {
            _counts.Clear();
            foreach (var item in snapshot.Inventory) _counts[item.Id] = item.Count;
        }
        if (catalogChanged) { RefreshReplayIcons(); RefreshReplayPrices(); }
        if (baseChanged || orderChanged)
        {
            if (_followCustomer) FillCustomerGoals();
            if (baseChanged || wasFiltering) ResetSelection();
            else RefreshFilters();
        }
        if (catalogChanged || slotsChanged || targetsChanged || orderChanged) DrawGoals();
        if (stockChanged) PaintStock();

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
        _followCustomer = false;
        _selection.Replace(new[] { new EffectGoal(_targets[index], 3) });
        ResetSelection();
        SetMode(PanelMode.Full);
    }

    private void RefreshFilters()
    {
        _selectionMaterials.SkirtsOnly = ExactSkirts > 0;
        _selectionMaterials.ApplyOrder(_snapshot.Order, RespectOrder, _selectedBonuses);
        _adoptButton.GetComponentInChildren<TMP_Text>(true).text = RespectOrder ? "取消筛选" : "按顾客筛选";
        UguiControls.Select(_adoptButton, RespectOrder);
        var orderCount = RespectOrder && new OrderConstraints(_snapshot.Order, true).PrefersCount;
        _optimizationButton.GetComponentInChildren<TMP_Text>(true).text = ExactSkirts > 0 ? $"省盐·裙×{ExactSkirts}" : orderCount ? "少料·订单" :
            Optimization == OptimizationMode.CostFirst ? (UseV3 ? "优先低分" : "优先省钱") : "优先少料";
        PaintStock();
    }

    private void ResetSelection()
    {
        _plan = null;
        HideAlternatives();
        _automatic.Clear();
        _progress.Reset(0);
        _solverStatus = SolverStatus.NotStarted;
        _solverDetail = _solverTechDetail = "";
        _verifiedPreview = false;
        _noticeUntil = 0;
        RefreshFilters();
        DrawGoals();
        RenderSteps();
        UpdateLiveLabels();
        SyncWaypoints();
        SelectionChanged?.Invoke();
    }

    private void UpdateLiveLabels()
    {
        var target = SelectedTarget;
        var brew = _snapshot.Brew;
        if (target == null) _targetLabel.text = "请选择药效，或按顾客筛选。";
        else if (brew != null)
        {
            var distance = brew.Position.DistanceTo(target.Position);
            var angle = Mathf.Abs(TierRules.DeltaAngle(brew.Angle, target.Rotation));
            _targetLabel.text = _showDetails
                ? string.Format(CultureInfo.InvariantCulture, "目标({0:F2},{1:F2}) · 距 {2:F2} · 角差 {3:F1}° · 命 {4:P0}",
                    target.Position.X, target.Position.Y, distance, angle, brew.Health)
                : string.Format(CultureInfo.InvariantCulture, "距目标 {0:F2} · 角差 {1:F1}° · 生命 {2:P0}",
                    distance, angle, brew.Health);
            if (MaxTargetTier < 3 || TargetTierPolicy.RemainingSlots(brew.CollectedEffects.Count) < 3)
            {
                var effectiveCap = TargetTierPolicy.EffectiveCap(MaxTargetTier, brew.CollectedEffects.Count);
                _targetLabel.text += " · 目标≤" + PlanSummary.Grade(effectiveCap);
            }
        }
        else _targetLabel.text = target.Name;

        if (brew == null) return;
        var usedCount = brew.UsedComponents.Where(c => c.IsIngredient).Sum(c => c.Count);
        var usedKinds = brew.UsedComponents.Count(c => c.IsIngredient);
        var usedSalts = brew.UsedComponents.Where(c => !c.IsIngredient && c.Category == "Salt").Sum(c => c.Count);
        var spent = brew.UsedComponents.Sum(c => RecipePricing.UnitCost(c.Id, c.BasePrice, UseV3) * c.Count);
        _consumptionLabel.text = _plan?.MaterialCost != null
            ? "本锅 " + usedCount + " 件 · 已耗 " + RecipePricing.Number(spent, UseV3) + " / 待用 " +
                RecipePricing.Number(Math.Max(0, _plan.MaterialCost.Total - spent), UseV3) + " " + RecipePricing.Unit(UseV3)
            : "本锅 " + usedCount + " 件 / " + usedKinds + " 种 · 盐 " + usedSalts + " 粒";

        var collected = _selection.Items.Count == 1 && target != null && brew.CollectedEffects.Count(e => e == target.EffectId) >= 3;
        var aligned = target != null && target.EffectId == brew.TouchingEffectId && brew.LiveTier == 3;
        if (!_autoBrewing && Time.unscaledTime >= _noticeUntil && (_solverStatus == SolverStatus.NotStarted ||
            collected && _solverStatus != SolverStatus.Unsupported && _solverStatus != SolverStatus.KnownImpossible && _solverStatus != SolverStatus.Calculating))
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
        RefreshActions();
    }

    private BrewFramePlan? _frames;
    public int StepFrameRate(int index) => _frames?.At(index) ?? 0;

    public void SetPlan(RecipePlan plan, GameSnapshot baseline, int completed = 0, BrewFramePlan? frames = null)
    {
        if (!_snapshot.IsReady || plan.TargetId != SelectedTarget?.Id) return;
        HideAlternatives();
        _noticeUntil = 0;
        _steps.GetComponentInParent<ScrollRect>(true)?.StopMovement();
        _steps.anchoredPosition = Vector2.zero;
        _frames = frames;
        _recipeBaseline = baseline;
        _plan = plan; _automatic.Begin(plan, baseline, _progress, _snapshot);
        for (var i = 0; i < completed; i++) _automatic.SetManual(i, true, _progress, _snapshot);
        RenderSteps(); UpdateLiveLabels(); RefreshProgress();
    }

    private void HideAlternatives()
    {
        if (_choiceBar == null) return;
        _routesTab.interactable = false;
        _routesTab.GetComponentInChildren<TMP_Text>(true).text = "路线比较";
        OpenTab(RecipeTab.Timeline);
    }

    public void SetAlternatives(IReadOnlyList<PlanAlternative> options, int index)
    {
        if (options.Count < 2 || index < 0 || index >= options.Count || _plan == null || _plan != options[index].Plan)
        { HideAlternatives(); return; }
        _routesTab.interactable = true;
        _routesTab.GetComponentInChildren<TMP_Text>(true).text = "路线比较  " + options.Count;
        for (int i = 0; i < _choiceButtons.Length; ++i)
        {
            var button = _choiceButtons[i];
            button.gameObject.SetActive(i < options.Count);
            if (i >= options.Count) continue;
            var option = options[i];
            var plan = option.Plan;
            var price = plan.MaterialCost?.Complete == true ?
                RecipePricing.Number(plan.MaterialCost.Added, UseV3) + (UseV3 ? "分" : "金") : "未知";
            var kind = UseV3 && option.Label == "省钱" ? "低分" : option.Label;
            var label = _choiceLabels[i];
            label.text = $"{(i == index ? "当前 · " : "")}{kind}    新增 {price}    {plan.IngredientCount} 份 / {option.Kinds} 种    {plan.Steps.Count} 步\n" +
                (option.Salt ? $"盐 {plan.SaltGrains} 粒" : "无盐") + (option.Vortex ? "    使用漩涡" : "    避开漩涡") + $"    最低生命 {plan.MinimumHealth:P0}";
            UguiControls.Select(button, i == index);
        }
        OpenTab(RecipeTab.Routes);
        _visibleStep = -2;
        RefreshProgress();
    }

    public void ClearPlan()
    {
        _plan = null; HideAlternatives(); _automatic.Clear(); _progress.Reset(0); RenderSteps(); SyncWaypoints();
    }

    private bool _verifiedPreview;
    public void SetSolverStatus(SolverStatus status, string detail, string techDetail = "", bool verifiedPreview = false)
    {
        _verifiedPreview = verifiedPreview;
        if (status != _solverStatus)
        {
            var content = (RectTransform)_statusLabel.transform.parent;
            content.GetComponentInParent<ScrollRect>(true)?.StopMovement();
            content.anchoredPosition = Vector2.zero;
        }
        _solverStatus = status; _solverDetail = detail;
        _solverTechDetail = techDetail;
        RenderSolverStatus(); RefreshActions();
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

    private void RenderSteps(int? browse = null)
    {
        if (_steps == null) return;
        ClearChildren(_steps); _stepUpdates.Clear(); _stepCards.Clear(); _pageStart = 0;
        _visibleStep = browse.HasValue ? _progress.ActiveIndex : -2;
        DrawResultIcons();
        RenderMaterials();
        _materialsTab.interactable = _plan != null;
        if (_plan == null)
        {
            _forecastLabel.text = SelectedTarget == null ? "配方预览" :
                string.Join(" · ", _selection.Items.Select(g => g.Target.Name + PlanSummary.Grade(g.Tier)));
            _forecastLabel.color = RuntimeSkin.Success;
            _stepsMetaLabel.text = "选定药效和等级后求解";
            _ui.Label(_steps, "HowTo", "等锅冷却，清空研钵，再点「一键求解」。", 16, 36, _skin.TitleFont);
            _ui.Label(_steps, "Follow", "有多条路线时可比较成本与用料。选好路线后，按步骤手动操作，或点「自动执行」。", 14).color = RuntimeSkin.Muted;
        }
        else
        {
            var name = _targets.FirstOrDefault(t => t.Id == _plan.TargetId)?.Name ?? _plan.TargetId;
            _forecastLabel.text = (_plan.IsFallback ? "保底  " : "预计  ") + name + "  " + PlanSummary.Grade(_plan.PredictedTier);
            if (_plan.Steps.Count(s => s.Action == RecipeAction.Collect) > 1)
                _forecastLabel.text = string.Join(" · ", _plan.Steps.Where(s => s.Action == RecipeAction.Collect)
                    .Select(s => EffectName(s.IngredientId.Substring(7)) + PlanSummary.Grade(s.Amount)));
            _forecastLabel.color = _plan.IsFallback ? RuntimeSkin.GoldAccent : RuntimeSkin.Success;
            _stepsMetaLabel.text = $"{_plan.IngredientCount} 份 · {_plan.Steps.Count} 步 · " + PlanForecast.Cost(_plan, UseV3);
            var (first, end) = StepProgress.VisibleRange(_plan, browse ?? _progress.ActiveIndex);
            _pageStart = first;
            bool paged = first != 0 || end < _plan.Steps.Count;
            if (paged)
            {
                _steps.GetComponentInParent<ScrollRect>(true)?.StopMovement();
                _steps.anchoredPosition = Vector2.zero;
                AddStepNavigation(first, end, _plan.Steps.Count);
            }
            for (var i = first; i < end; i++) AddStep(i + 1, _plan.Steps[i]);
            if (paged) AddStepNavigation(first, end, _plan.Steps.Count);
        }
        RefreshProgress();
    }

    private void AddStepNavigation(int first, int end, int count)
    {
        var bar = UguiControls.Row(_steps, "Pages", 30, 6);
        _ui.Button(bar, "Previous", "上一页", () => RenderSteps(first - 1), 80, 28, 14).interactable = first > 0;
        Caption(bar, $"第 {first + 1}–{end} 步 / {count}", -1);
        _ui.Button(bar, "Current", "当前步骤", () => RenderSteps(), 86, 28, 14);
        _ui.Button(bar, "Next", "下一页", () => RenderSteps(end), 80, 28, 14).interactable = end < count;
    }

    private string StepName(RecipeStep step) => _plan?.RankBySalt == true && step.Action == RecipeAction.Salt
        ? $"{step.Name.Split('×')[0].Trim()} ×{step.Amount} 粒" : step.Name;

    private void AddIcon(Transform parent, string id)
    {
        var rect = UguiControls.Rect("Icon", parent);
        UguiControls.Size(rect, 26, 26);
        var image = rect.gameObject.AddComponent<Image>();
        image.sprite = ResolveIcon(id); image.preserveAspect = true; image.raycastTarget = false;
        image.enabled = image.sprite != null;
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
        var cardBg = UguiControls.Surface(card, RuntimeSkin.CardIdle);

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
        UguiControls.Size(numBadge, 24, number < 100 ? 28 : 12 + 9 * number.ToString().Length);
        UguiControls.Surface(numBadge, RuntimeSkin.Background);
        var index = _ui.Label(numBadge, "Number", number.ToString(), 14.5f, fontOverride: _skin.NumberFont);
        index.alignment = TextAlignmentOptions.Center;
        UguiControls.Stretch(index.rectTransform, 1);

        AddIcon(header, step.IngredientId);
        var title = StepName(step);
        var name = _ui.Label(header, "Name", title, 15.5f, 28, _skin.TitleFont);
        UguiControls.Size(name.rectTransform, 28, flexibleWidth: 1); UguiControls.FitText(name, 13.5f, 15.5f, false);
        int hz = StepFrameRate(number - 1);
        string timing = "";
        bool critical = _frames?.IsCritical(number - 1) == true;
        if (critical)
        {
            var badge = _ui.Label(header, "FrameLock", hz > 0 ? $"危险 · 锁 {hz} 帧" : "危险 · 未验证", 13, 24);
            UguiControls.Size(badge.rectTransform, 24, 106);
            UguiControls.FitText(badge, 11, 13, false);
            badge.color = RuntimeSkin.Danger;
            timing = $"\n本步回放最低生命 {_frames!.LowestAt(number - 1):P2}。" +
                (hz == 0 ? "未找到通过的帧率。" : _frames.Verified
                    ? $"自动执行时用原速，临时锁定 {hz} 帧。" : "仅固定帧率整段回放通过，局部锁帧仍有风险。");
        }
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
            accentImage.color = critical && !done ? RuntimeSkin.Danger : active ? RuntimeSkin.GoldAccent : done ? new Color(baseAccent.r, baseAccent.g, baseAccent.b, 0.35f) : baseAccent;
            name.color = active ? RuntimeSkin.Success : done ? RuntimeSkin.Muted : RuntimeSkin.Ink;
            instruction.color = done ? RuntimeSkin.Muted : RuntimeSkin.Ink;

            index.text = _automatic.IsManualPending(number - 1) ? number + "*" : number.ToString();
            instruction.text = step.Instruction + timing + (_automatic.IsManualPending(number - 1) ? "\n手动待办：请点击勾选确认。" : "");

            var expanded = active || _showDetails || _automatic.IsManualPending(number - 1);
            instruction.gameObject.SetActive(expanded);
            if (!expanded && step.Action == RecipeAction.Ingredient)
                name.text = step.Name + "   ·   " + (step.GrindInterval?.DescribeShort() ?? step.GrindFraction.ToString("P0", CultureInfo.InvariantCulture));
            else name.text = title;
            var showGrind = expanded && !done && step.Action == RecipeAction.Ingredient;
            grind.gameObject.SetActive(showGrind);
            track.gameObject.SetActive(showGrind);
            error.gameObject.SetActive(expanded && !done);
            if (!expanded || done) return;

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
            else if (step.Action == RecipeAction.VortexArc)
            {
                error.text = $"沿漩涡移动 {step.TravelDistance:F3} · 距停点 {distance:F3}";
                error.color = distance < .02f ? RuntimeSkin.Success : RuntimeSkin.Ink;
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
        if (_root != null)
        {
            _root.SetActive(false);
            Object.Destroy(_root);
        }
        _stepUpdates.Clear();
    }
}
