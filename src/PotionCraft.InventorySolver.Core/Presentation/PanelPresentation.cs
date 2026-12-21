using System;
using System.Collections.Generic;
using PotionCraftInventorySolver.Core.Model;

namespace PotionCraftInventorySolver.Core.Presentation;

public enum PanelMode { Full, Compact, Bookmark }

public sealed class PanelModeState
{
    public PanelModeState(PanelMode expanded = PanelMode.Compact)
    {
        LastExpanded = expanded == PanelMode.Full ? PanelMode.Full : PanelMode.Compact;
        Mode = LastExpanded;
    }
    public PanelMode Mode { get; private set; }
    public PanelMode LastExpanded { get; private set; }
    public void Show(PanelMode mode)
    {
        Mode = mode;
        if (mode != PanelMode.Bookmark) LastExpanded = mode;
    }
    public void ToggleBookmark() => Show(Mode == PanelMode.Bookmark ? LastExpanded : PanelMode.Bookmark);
}

// Availability follows the verified plan and progress, never the panel size.
public readonly struct SolverActionState
{
    public SolverActionState(bool ready, bool searching, bool running, bool hasPlan, bool hasNextStep, bool checkedSteps,
        bool verifiedPreview = false)
    {
        CanSolve = !running && (ready || searching);
        CanExecute = running || (ready && (!searching || verifiedPreview) && hasPlan && hasNextStep && !checkedSteps);
        Running = running;
        Searching = searching;
        SolveTitle = searching ? "取消求解" : hasPlan ? "重新求解" : "一键求解";
        ExecuteTitle = running ? "停止 F10" : checkedSteps && hasNextStep ? "请先重算" : "自动执行";
    }
    public bool CanSolve { get; }
    public bool CanExecute { get; }
    private bool Running { get; }
    private bool Searching { get; }
    public string BookmarkTitle(int active, int total, string notice = "")
    {
        if (Running) return active >= 0 && active < total ? $"{active + 1}/{total}" : "执行中";
        if (notice.Length > 0) return CanExecute ? notice : notice + " · 展开";
        return CanExecute ? "展开" : Searching ? "搜索中 · 展开" : "炼药求解器";
    }
    public string SolveTitle { get; }
    public string ExecuteTitle { get; }
}

public static class PanelDocking
{
    public const float LeftColumnFraction = 318f / 802f;
    public const float Padding = 14;
    public const float Gap = 10;
    public const float HeaderHeight = 38;
    public const float FooterHeight = 80;
    public const float BodyHeight = 350;
    public const float TitleFontSize = 21;
    public const float BodyFontSize = 15;
    public const float SecondaryFontSize = 14;
    public static float ColumnWidth(bool left) => (Size(PanelMode.Full).X - Padding * 2 - Gap * 2) *
        (left ? LeftColumnFraction : 1 - LeftColumnFraction);
    public static Point2 Size(PanelMode mode) => mode switch
    {
        PanelMode.Full => new Point2(850, 516),
        PanelMode.Compact => new Point2(644, 120),
        _ => new Point2(184, 36)
    };
    public static Point2 DefaultPosition(PanelMode mode) => mode switch
    {
        PanelMode.Full => new Point2(-510, -548),
        PanelMode.Compact => new Point2(-640, -944),
        _ => new Point2(0, -16)
    };

    // All views use a top-center anchor and top-center pivot, in CanvasScaler reference units.
    public static Point2 Clamp(PanelMode mode, Point2 position, float canvasWidth, float canvasHeight)
    {
        var size = Size(mode);
        var limit = Math.Max(0, (canvasWidth - Math.Min(size.X, canvasWidth - 24)) * 0.5f - 12);
        var lowerY = Math.Min(-12, -canvasHeight + Math.Min(size.Y, canvasHeight - 24) + 12);
        var x = float.IsNaN(position.X) || float.IsInfinity(position.X) ? 0 : position.X;
        var y = float.IsNaN(position.Y) || float.IsInfinity(position.Y) ? DefaultPosition(mode).Y : position.Y;
        return new Point2(Math.Max(-limit, Math.Min(limit, x)), Math.Max(lowerY, Math.Min(-12, y)));
    }
}

public readonly struct CanvasOrderBand
{
    private CanvasOrderBand(int root) { Root = root; }
    public int Root { get; }
    public int Blocker => Root + 1;
    public int Popup => Root + 2;
    public static bool TryBelow(int lowestCursorOrder, out CanvasOrderBand band)
    {
        if (lowestCursorOrder < short.MinValue + 3 || lowestCursorOrder > short.MaxValue)
        { band = default; return false; }
        band = new CanvasOrderBand(Math.Max(short.MinValue, lowestCursorOrder - 100));
        return band.Popup < lowestCursorOrder;
    }
}

public sealed class StepProgress
{
    private readonly HashSet<int> _completed = new HashSet<int>();
    public int Count { get; private set; }
    public int ActiveIndex { get; private set; } = -1;
    public bool IsCompleted(int index) => _completed.Contains(index);
    public void Reset(int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        Count = count; _completed.Clear(); ActiveIndex = count > 0 ? 0 : -1;
    }
    public void SetCompleted(int index, bool completed)
    {
        if (index < 0 || index >= Count) return;
        if (completed) _completed.Add(index); else _completed.Remove(index);
        ActiveIndex = -1;
        for (var i = 0; i < Count; i++) if (!_completed.Contains(i)) { ActiveIndex = i; break; }
    }
    public void CompleteAndAdvance() { if (ActiveIndex >= 0) SetCompleted(ActiveIndex, true); }
}
