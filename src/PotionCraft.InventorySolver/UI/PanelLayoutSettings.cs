using System.Collections.Generic;
using BepInEx.Configuration;
using PotionCraftInventorySolver.Core.Presentation;
using PotionCraftInventorySolver.Core.Planning;
using UnityEngine;

namespace PotionCraftInventorySolver.UI;

internal sealed class PanelLayoutSettings
{
    private readonly Dictionary<PanelMode, ConfigEntry<float>> _x = new Dictionary<PanelMode, ConfigEntry<float>>();
    private readonly Dictionary<PanelMode, ConfigEntry<float>> _y = new Dictionary<PanelMode, ConfigEntry<float>>();
    private readonly ConfigEntry<PanelMode> _expanded;
    private readonly ConfigEntry<OptimizationMode> _optimization;
    private readonly ConfigEntry<bool> _pourRay, _collisionEdges, _bottlePeek, _mapMarkers;
    private readonly ConfigEntry<bool> _traderStock, _autoHaggle, _autoHaggleStart;
    private readonly ConfigEntry<bool> _exactGrind, _fastCooling;
    private readonly ConfigEntry<int> _seconds, _memoryMiB;
    private readonly ConfigEntry<bool> _segmented, _hybrid, _safeOnly, _allowVortex;
    private readonly ConfigEntry<bool> _adaptiveStop, _allowMinerals, _allowSaltedRainbowCap;
    private readonly ConfigEntry<int> _transparency, _brewSpeed;
    private readonly ConfigEntry<int> _gapPercent;

    public SearchBudget Budget => new SearchBudget(_seconds.Value, _segmented.Value, _memoryMiB.Value, _hybrid.Value,
        _adaptiveStop.Value, _gapPercent.Value);
    public void SetAdaptiveStop(bool enabled) => _adaptiveStop.Value = enabled;
    public void SetHybrid(bool enabled) => _hybrid.Value = enabled;
    public void SetSeconds(int seconds) => _seconds.Value = seconds;
    public void SetMemory(int memory) => _memoryMiB.Value = memory;
    public void SetSegmented(bool segmented) => _segmented.Value = segmented;
    public PanelLayoutSettings(ConfigFile config)
    {
        _seconds = config.Bind("Solver", "SearchSeconds", SearchBudget.DefaultSeconds,
            "Total time per search in seconds (1-300). All automatic segments share it.");
        _memoryMiB = config.Bind("Solver", "FrontierMiB", SearchBudget.DefaultMemoryMiB,
            "Estimated search state budget across lanes (64-4096 MiB). Excludes game, map caches and scratch space.");
        _segmented = config.Bind("Solver", "Segmented", true, "Continue the search in five-second segments until a verified goal or the deadline.");
        _adaptiveStop = config.Bind("Solver", "AdaptiveStop", true, "分段搜索达到成本下界或方案持续未改善时提前结束。");
        _gapPercent = config.Bind("Solver", "GapPercent", 0, "允许距离成本下界的百分比（0 到 5），默认 0 不放宽。");
        _hybrid = config.Bind("Search", "EnableHybridAStar", false, "Also run the original Hybrid A* solver alongside geometric search.");
        _safeOnly = config.Bind("Search", "SafeOnly", SearchPolicy.SafeOnlyByDefault, "只选保留生命余量且通过操作误差检查的路线。");
        _allowVortex = config.Bind("Search", "AllowVortex", SearchPolicy.AllowVortexByDefault, "允许利用漩涡。");
        _allowMinerals = config.Bind("Search", "AllowMinerals", SearchPolicy.AllowMineralsByDefault, "允许新加入矿物（晶体），不影响盐和漩涡。");
        _allowSaltedRainbowCap = config.Bind("Search", "AllowSaltedRainbowCap", SearchPolicy.AllowSaltedRainbowCapByDefault,
            "允许使用彩虹盖和连续加盐转向。关闭时优先不用彩虹盖，必要时仅尝试不加盐的备选。");
        _transparency = config.Bind("Solver", "PanelTransparency", 0, "求解器面板透明度（0 到 80%）。");
        _brewSpeed = config.Bind("AutoBrew", "SpeedTenths", 10, "自动加盐、倒基底和漩涡操作倍速。5 到 30，对应 0.5 到 3.0 倍。");
        _fastCooling = config.Bind("AutoBrew", "FastCooling", true, "Clear residual heat after collection or leaving a vortex during automatic brewing.");
        _optimization = config.Bind("Solver", "OptimizationMode", OptimizationMode.CostFirst, "CostFirst uses standard material prices; CountFirst prefers fewer ingredients. Ingredient-limit orders select CountFirst automatically.");
        _pourRay = config.Bind("MapAids", "PourRay", true, "Show a live ink line from the bottle to the base origin.");
        _collisionEdges = config.Bind("MapAids", "CollisionEdges", false, "Show captured bone/swamp colliders and effective vortex trigger edges.");
        _bottlePeek = config.Bind("MapAids", "BottlePeek", false, "Show bottle center and nearby remaining path above the bottle. Never changes its sprite.");
        _mapMarkers = config.Bind("MapAids", "StepMarkers", true, "Show read-only plan waypoints.");
        _traderStock = config.Bind("Trading", "ShowOwnedStock", true, "Append owned inventory count to native merchant item tooltips.");
        _autoHaggle = config.Bind("Trading", "AutoHaggle", true, "Click native haggle targets when the pointer is inside a safe hit area. Pauses with the game or when unfocused.");
        _autoHaggleStart = config.Bind("Trading", "AutoHaggleAutoStart", false, "Also click Start Haggling automatically using the currently selected difficulty tab.");
        _exactGrind = config.Bind("Advanced", "EnableExactGrindAssist", false, "Enable the explicit current-step mortar action. Never reverses progress or acts automatically.");
        foreach (var mode in new[] { PanelMode.Full, PanelMode.Compact, PanelMode.Bookmark })
        {
            var position = PanelDocking.DefaultPosition(mode);
            _x[mode] = config.Bind("LayoutV2", mode + "X", position.X, "Offset from screen top-center in reference-canvas units. Legacy Panel.Left/Top is not reused.");
            _y[mode] = config.Bind("LayoutV2", mode + "Y", position.Y, "Negative moves down from top-center; this view has its own saved position.");
        }
        var migrated = config.Bind("LayoutV3", "CompactBottomDefaultApplied", false, "Move only the old untouched top HUD default below the cauldron. Custom drag positions are preserved.");
        if (!migrated.Value)
        {
            if (Mathf.Abs(_x[PanelMode.Compact].Value) < 0.01f && Mathf.Abs(_y[PanelMode.Compact].Value + 16) < 0.01f)
            {
                var position = PanelDocking.DefaultPosition(PanelMode.Compact);
                _x[PanelMode.Compact].Value = position.X; _y[PanelMode.Compact].Value = position.Y;
            }
            migrated.Value = true;
        }
        _expanded = config.Bind("LayoutV2", "ExpandedMode", PanelMode.Compact, "Last expanded view: Full or Compact.");
        var fullMigrated = config.Bind("LayoutV4", "HorizontalFullDefaultApplied", false, "Move the old untouched full-panel default below the map. Preserve custom drag coordinates.");
        if (!fullMigrated.Value)
        {
            if (Mathf.Abs(_x[PanelMode.Full].Value) < 0.01f && Mathf.Abs(_y[PanelMode.Full].Value + 100) < 0.01f)
            {
                var position = PanelDocking.DefaultPosition(PanelMode.Full);
                _x[PanelMode.Full].Value = position.X; _y[PanelMode.Full].Value = position.Y;
            }
            fullMigrated.Value = true;
        }
        var readableMigrated = config.Bind("LayoutV5", "ReadableFullDefaultApplied", false, "Move only the untouched 620x265 default to the new 760x340 bottom rectangle; preserve custom drag positions.");
        if (!readableMigrated.Value)
        {
            if (Mathf.Abs(_x[PanelMode.Full].Value + 140) < 0.01f && Mathf.Abs(_y[PanelMode.Full].Value + 803) < 0.01f)
            {
                var position = PanelDocking.DefaultPosition(PanelMode.Full);
                _x[PanelMode.Full].Value = position.X; _y[PanelMode.Full].Value = position.Y;
            }
            readableMigrated.Value = true;
        }
    }
    public PanelMode ExpandedMode => _expanded.Value == PanelMode.Full ? PanelMode.Full : PanelMode.Compact;
    public OptimizationMode Optimization { get => _optimization.Value; set => _optimization.Value = value; }
    public bool PourRay { get => _pourRay.Value; set => _pourRay.Value = value; }
    public bool CollisionEdges { get => _collisionEdges.Value; set => _collisionEdges.Value = value; }
    public bool BottlePeek { get => _bottlePeek.Value; set => _bottlePeek.Value = value; }
    public bool MapMarkers { get => _mapMarkers.Value; set => _mapMarkers.Value = value; }
    public bool SafeOnly { get => _safeOnly.Value; set => _safeOnly.Value = value; }
    public bool AllowVortex { get => _allowVortex.Value; set => _allowVortex.Value = value; }
    public bool AllowMinerals { get => _allowMinerals.Value; set => _allowMinerals.Value = value; }
    public bool AllowSaltedRainbowCap { get => _allowSaltedRainbowCap.Value; set => _allowSaltedRainbowCap.Value = value; }
    public int Transparency { get => Mathf.Clamp(_transparency.Value, 0, 80); set => _transparency.Value = Mathf.Clamp(value, 0, 80); }
    public bool TraderStock { get => _traderStock.Value; set => _traderStock.Value = value; }
    public bool AutoHaggle { get => _autoHaggle.Value; set => _autoHaggle.Value = value; }
    public bool AutoHaggleStart { get => _autoHaggleStart.Value; set => _autoHaggleStart.Value = value; }
    public bool EnableExactGrindAssist { get => _exactGrind.Value; set => _exactGrind.Value = value; }
    public int BrewSpeedTenths { get => Mathf.Clamp(_brewSpeed.Value, 5, 30); set => _brewSpeed.Value = Mathf.Clamp(value, 5, 30); }
    public bool FastCooling { get => _fastCooling.Value; set => _fastCooling.Value = value; }
    public Vector2 Position(PanelMode mode) => new Vector2(_x[mode].Value, _y[mode].Value);
    public void Save(PanelMode mode, Vector2 position) { _x[mode].Value = position.x; _y[mode].Value = position.y; }
    public void Remember(PanelMode mode) { if (mode != PanelMode.Bookmark) _expanded.Value = mode; }
}
