using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.Integrations;
using PotionCraftInventorySolver.Snapshotting;
using UnityEngine.InputSystem;

namespace PotionCraftInventorySolver.Planning;

// Local diagnostics only. Slots 1-7 refer to installed rows. Slot 9 is a
// separate, opt-in physical experiment and never participates in learning.
internal sealed partial class SolverController
{
    private sealed class Probe
    {
        public int Number;
        public SearchRequest Request = null!;
        public RecipePlan? Plan;
        public readonly List<(Point2 Point, float Angle, float Hp, float Tail)> Stops = new();
        public string Failure = "";
        public int Next, LiveTier;
        public float MinHp = 1, PeakHeat;
    }

    private volatile RecipeRouteLibrary.StoredRoute[]? _probes;
    private RecipeRouteLibrary.StoredRoute? _pulseScript;
    private int _pulseRate;
    private PulseTiming _experimentTiming;
    private PulseTiming ExperimentTiming(int number) => number == 9 ? _experimentTiming : PulseTiming.AfterCooling;
    private Task<Probe>? _pendingProbe;
    private Probe? _probe;
    private bool _autoRequested;
    private int _waitingSample;
    private bool _resumeHalf;
    private float _waitUntil, _nextAttempt;
    private NativeProbeDriver? _auto;
    private ProbeFrameMeter? _meter;
    internal bool AutoProbeActive => _autoRequested;
    private bool _rawTrace;
    private (float x, float y, float angle, float hp, float heat, float delete, bool vortex)? _lastFrame;
    private float _sampleTime;
    internal bool ProbesEnabled => _probes != null;

    internal SearchRequest? ActiveProbeRequest(RecipeStep step)
    {
        // The panel supplies its active step. F9 checkpoints have an independent cursor.
        var probe = _probe;
        if (probe?.Plan == null || !ReferenceEquals(_panel?.Plan, probe.Plan)) return null;
        return probe.Plan.Steps.Any(s => ReferenceEquals(s, step)) ? probe.Request : null;
    }

    private void LoadProbes(string path)
    {
        var file = Path.ChangeExtension(path, ".probes");
        if (!File.Exists(file)) return;
        var rows = _routes.Routes.SnapshotRoutes();
        var lines = File.ReadAllLines(file);
        if (lines.Length != 8 || lines[0] != rows.Length.ToString()) throw new InvalidDataException("Probe catalog mismatch");
        var selected = lines.Skip(1).Select(line =>
        {
            var fields = line.Split('|');
            var row = rows[int.Parse(fields[0])];
            if (row.BaseId != fields[1] || row.Effect != fields[2] || row.Steps.Count != int.Parse(fields[3]))
                throw new InvalidDataException("Probe row mismatch");
            return row;
        }).ToArray();
        var extra = Path.ChangeExtension(path, ".pulseprobe");
        if (File.Exists(extra))
        {
            try
            {
                _pulseScript = PulseProbeScript.Parse(File.ReadAllText(extra));
                _log("[Physics] pulse experiment ready. Ctrl+9 60 Hz, Ctrl+Shift+9 120 Hz. Add Alt for the LateUpdate control.");
            }
            catch (Exception ex) { _log("[Physics] pulse probe disabled " + ex.Message); }
        }
        _probes = selected;
        _log("[Physics] ready. Ctrl+1..7 automatic, F9 raw checkpoint, Ctrl+8 raw, Ctrl+0 stop. Learning suspended.");
    }

    internal void EndProbe()
    {
        _auto?.RestoreClock();
        _meter?.Dispose(); _meter = null;
        _auto = null; _autoRequested = false; _waitingSample = 0;
        _probe = null; _pendingProbe = null; _rawTrace = false; _lastFrame = null; _sampleTime = 0;
    }

    internal void AbortAutoProbe(string reason)
    {
        if (!_autoRequested) return;
        var probe = _probe;
        EndProbe();
        _log($"[PhysicsAuto] stopped sample={probe?.Number} step={probe?.Next + 1} reason={reason}");
        if (probe != null && _panel?.Plan == probe.Plan) _panel?.ClearPlan();
        _panel?.SetSolverStatus(SolverStatus.Cancelled, reason);
        _panel?.ShowNotice(reason);
    }

    internal void DriveProbe(int frame)
    {
        var p = _probe;
        if (_auto == null || p?.Plan == null) return;
        if (p.Number == 9 && _meter?.Ready != true) { AbortAutoProbe("逐帧记录未就绪，已停止对账"); return; }
        if (_panel?.Plan != p.Plan) { AbortAutoProbe("对账方案已切换"); return; }
        try
        {
            var s = p.Plan.Steps[p.Next];
            if (!_auto.Tick(p.Next, s)) return;
            var done = p.Next + 1 == p.Plan.Steps.Count;
            var index = p.Next;
            Checkpoint(frame);
            if (p.Next == index) throw new InvalidOperationException("对账采样不可用，已停止");
            if (p.Number == 6 && p.Request.PendingSegments.Count == 0 && index == 0)
            {
                // Discard the cold-start prediction and capture the actual unconsumed hint.
                // A failed handoff must never restart the first throw.
                _panel.ClearPlan();
                _meter?.Dispose(); _meter = null;
                WaitForMap(6, resumeHalf: true);
                return;
            }
            if (done)
            {
                var matched = p.LiveTier == p.Plan.PredictedTier;
                _log($"[PhysicsAuto] finished sample={p.Number} checkpoints={p.Next + (p.Number == 6 ? 1 : 0)} tierMatch={matched} predicted={p.Plan.PredictedTier} actual={p.LiveTier}");
                _panel.ShowNotice(matched ? $"自动对账 {p.Number} 已结束，实测 {p.LiveTier} 级" :
                    $"对账 {p.Number} 等级不符，预计 {p.Plan.PredictedTier} 级，实测 {p.LiveTier} 级");
            }
        }
        catch (Exception ex)
        {
            _log($"[PhysicsAuto] sample={p.Number} step={p.Next+1} {_auto?.PhaseInfo}");
            try { Checkpoint(frame, aborted: true); }
            catch (Exception readError) { _log("[PhysicsAuto] partial sample unavailable " + readError.Message); }
            try { _log("[PhysicsAuto] stopped before checkpoint " + _reader.ProbePath()); }
            catch (Exception readError) { _log("[PhysicsAuto] path unavailable " + readError.Message); }
            AbortAutoProbe(ex.GetBaseException().Message);
        }
    }

    internal void PollProbe(Keyboard? keyboard, int frame, float dt, ExactGrindAssist? grind)
    {
        var panel = _panel;
        if (keyboard == null || panel == null || _probes == null) return;
        if (keyboard.leftCtrlKey.isPressed || keyboard.rightCtrlKey.isPressed)
        {
            if (keyboard.digit0Key.wasPressedThisFrame || keyboard.digit8Key.wasPressedThisFrame)
            {
                var clear = _waitingSample != 0 || _pendingProbe != null || (_probe != null && panel.Plan == _probe.Plan);
                EndProbe();
                if (clear)
                {
                    panel.ClearPlan();
                    panel.SetSolverStatus(SolverStatus.NotStarted, "对账记录已停止");
                }
                _rawTrace = keyboard.digit8Key.wasPressedThisFrame;
                panel.ShowNotice(_rawTrace ? "已开始记录原版动作，按 F9 标记" : "对账记录已停止");
                _log("[Physics] raw=" + _rawTrace);
                return;
            }
            if (!_autoRequested && _pulseScript != null && keyboard.digit9Key.wasPressedThisFrame)
            {
                if (grind == null) { panel.ShowNotice("自动对账需要先开启按步骤精确研磨"); return; }
                _pulseRate = keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed ? 120 : 60;
                _experimentTiming = keyboard.leftAltKey.isPressed || keyboard.rightAltKey.isPressed
                    ? PulseTiming.AfterCooling : PulseTiming.WithCooling;
                BeginProbe(9, _pulseScript, false);
                return;
            }
            for (var i = 1; !_autoRequested && i <= 7; ++i)
                if (keyboard[(Key)((int)Key.Digit1 + i - 1)].wasPressedThisFrame)
                {
                    if (grind == null) { panel.ShowNotice("自动对账需要先开启按步骤精确研磨"); return; }
                    BeginProbe(i, _probes[i - 1], false); return;
                }
        }
        if (_waitingSample != 0)
        {
            var t = UnityEngine.Time.unscaledTime;
            if (t > _waitUntil) { RejectProbe("等待地图或余路稳定超时 " + _map.Status); return; }
            if (t < _nextAttempt || _map.World == null) return;
            _nextAttempt = t + .15f;
            BeginProbe(_waitingSample, _waitingSample == 9 ? _pulseScript! : _probes[_waitingSample - 1], _resumeHalf);
            return;
        }
        if (_pendingProbe != null && _pendingProbe.IsCompleted)
        {
            var job = _pendingProbe;
            _pendingProbe = null;
            var probe = job.GetAwaiter().GetResult();
            var req = probe.Request;
            var fresh = _reader.Capture();
            if (!_map.TryCreateRequest(fresh, req.Target, false, true, true, out var now, out var why) ||
                now!.Revision != req.Revision)
            { RejectProbe("锅或背包变化，请停稳后重试 " + why); return; }
            if (probe.Plan == null) { RejectProbe("实际余路或地图回放未通过，已停止 " + probe.Failure); return; }
            var last = probe.Stops[probe.Stops.Count - 1];
            var native = RecipeMapExtractor.VerifyNative(new SearchCandidate(probe.Plan,last.Point,last.Angle,0),req);
            _log($"[Physics] sample={probe.Number} base={fresh.BaseId} effect={req.Target.EffectId} rotate={req.RotatePathOnPour} nativeCurve={native} simTier={probe.Plan.PredictedTier} simMin={probe.Plan.MinimumHealth:R}");
            foreach (var step in probe.Plan.Steps.Where(s => s.Action == RecipeAction.Vortex))
                _log($"[PhysicsVortex] bound={step.IngredientId} exit={step.ExpectedPosition}");
            if (native != probe.Plan.PredictedTier) { RejectProbe("原版曲线复核未通过"); return; }
            try { ProbeSwampForecast.Log(now, probe.Plan, _log); }
            catch (Exception ex) { _log("[PhysicsForecast] unavailable " + ex.GetBaseException().Message); }
            probe.Request = now;
            panel.SetSnapshot(fresh);
            panel.SetPlan(probe.Plan, fresh);
            _probe = probe;
            if (grind == null) { AbortAutoProbe("精确研磨未开启"); return; }
            _auto = new NativeProbeDriver(now, probe.Plan, grind, _log, probe.Number == 6 && req.PendingSegments.Count > 0, probe.Number == 9 ? _pulseRate : 0, ExperimentTiming(probe.Number));
            _meter = new ProbeFrameMeter(probe.Number, now.World.Physics, fresh.Brew!.Health, _log);
            panel.SetSolverStatus(PlanSummary.Status(probe.Plan), $"自动对账 {probe.Number} · 请勿操作，Ctrl+0 停止");
        }
        if (!_rawTrace && _probe == null) return;
        var f = _reader.ReadProbeFrame();
        if (_probe != null)
        {
            if (panel.Plan != _probe.Plan) { EndProbe(); return; }
            _probe.MinHp = Math.Min(_probe.MinHp, f.hp);
            _probe.PeakHeat = Math.Max(_probe.PeakHeat, f.heat);
        }
        _sampleTime += dt;
        if ((_rawTrace || _sampleTime >= .1f) && (!_lastFrame.HasValue || !_lastFrame.Value.Equals(f)))
        {
            _sampleTime = 0;
            _lastFrame = f;
            _log(FormattableString.Invariant($"[PhysicsFrame] case={_probe?.Number ?? 0} frame={frame} dt={dt:R} xy={f.x:R},{f.y:R} a={f.angle:R} hp={f.hp:R} heat={f.heat:R} deleting={f.pendingDelete:R} vortex={f.vortex}"));
        }
        if (!_autoRequested && keyboard.f9Key.wasPressedThisFrame) Checkpoint(frame);
    }

    private void RejectProbe(string reason)
    {
        _log("[Physics] rejected " + reason);
        _panel?.SetSolverStatus(SolverStatus.Unavailable, reason);
        _panel?.ShowNotice(reason);
        EndProbe();
    }

    private void WaitForMap(int number, bool resumeHalf)
    {
        EndProbe();
        _waitingSample = number;
        _resumeHalf = resumeHalf;
        _autoRequested = true;
        _nextAttempt = UnityEngine.Time.unscaledTime + .45f;
        _waitUntil = _nextAttempt + 15;
        _panel?.SetSolverStatus(SolverStatus.Calculating, resumeHalf ? "正在读取原版半锅余路" : "正在等待基底地图就绪");
    }

    private void BeginProbe(int number, RecipeRouteLibrary.StoredRoute row, bool resumeHalf)
    {
        if (_session.IsRunning || _pendingProbe != null) { _panel?.ShowNotice("请等待当前任务完成"); return; }
        var waiting = _waitingSample != 0;
        if (!waiting) EndProbe();
        var snap = _reader.Capture();
        var panel = _panel!;
        if (!snap.IsReady || snap.Brew == null)
        {
            if (!waiting) RejectProbe("请等待炼金室就绪");
            return;
        }
        var switchBase = snap.BaseId != row.BaseId;
        if (switchBase && (waiting || resumeHalf)) { RejectProbe("对账期间基底已变化"); return; }
        var target = snap.Targets.FirstOrDefault(t => switchBase || t.EffectId == row.Effect);
        if (target == null) { RejectProbe("地图中没有该目标"); return; }
        if (!_map.TryCreateRequest(snap, target, false, true, true, out var request, out var reason))
        {
            if (waiting) return;
            if (_map.World == null && !switchBase) { WaitForMap(number, resumeHalf); return; }
            RejectProbe(reason); return;
        }
        var req = request!;
        if (switchBase)
        {
            try { NativeProbeDriver.SelectBase(req, row.BaseId); }
            catch (Exception ex) { RejectProbe(ex.GetBaseException().Message); return; }
            _log($"[PhysicsBase] sample={number} from={snap.BaseId} to={row.BaseId}");
            WaitForMap(number, false);
            return;
        }
        _waitingSample = 0;
        panel.SetSnapshot(snap); panel.SelectProbe(target.Id);
        if (resumeHalf)
        {
            if (number != 6 || req.PendingSegments.Count != 1 || req.PendingSegments[0].IsTeleportation ||
                snap.Brew.Heat > .001f || snap.Brew.CollectedEffects.Count > 0 || snap.Brew.MortarIngredientId.Length != 0 ||
                snap.Brew.UsedComponents.Count != 1 || snap.Brew.UsedComponents[0].Count != 1 ||
                snap.Brew.UsedComponents[0].Id != row.Steps[0].IngredientId)
            { RejectProbe("原版半锅余路或用料不符合样本，已停止"); return; }
            _log(FormattableString.Invariant($"[PhysicsHalf] pending={req.PendingSegments[0].Path.Length:R} used={row.Steps[0].IngredientId} allowed={row.Steps[1].IngredientId} count=1"));
        }
        else if (!RecipeRouteLibrary.IsFreshPot(req)) { RejectProbe("请先换空冷锅并清空研钵"); return; }
        var needs = row.Steps.Skip(resumeHalf ? 1 : 0)
            .Where(s => s.Action == RecipeAction.Salt || s.Action == RecipeAction.Ingredient).GroupBy(s => s.IngredientId);
        var missing = needs.Where(g => snap.Inventory.Where(x => x.Id == g.Key).Sum(x => x.Count) < g.Sum(s => s.Amount))
            .Select(g => g.Key + " x" + g.Sum(s => s.Amount)).ToArray();
        if (missing.Length != 0) { RejectProbe("本次需要 " + string.Join(", ", missing)); return; }
        panel.SetSolverStatus(SolverStatus.Calculating, "对账中，请保持锅与背包不变");
        var routes = _routes.Routes;
        _autoRequested = true;
        var pulseDt = number == 9 ? 1f / _pulseRate : UnityEngine.Time.smoothDeltaTime;
        if (!(pulseDt >= .0001f && pulseDt <= .25f)) { RejectProbe("帧间隔不可用，请等游戏画面稳定"); return; }
        var timing = ExperimentTiming(number);
        _log(FormattableString.Invariant($"[PhysicsClock] sample={number} timing={timing} forecastDt={pulseDt:R} fixedExperiment={number == 9}"));
        _pendingProbe = Task.Run(() => ReplayProbe(number, row, req, routes, pulseDt, timing));
    }

    private static Probe ReplayProbe(int number, RecipeRouteLibrary.StoredRoute row, SearchRequest req, RecipeRouteLibrary library, float pulseDt, PulseTiming timing)
    {
        var result = new Probe { Number = number, Request = req };
        var snap = req.Snapshot;
        IReadOnlyList<RecipeStep> steps = row.Steps;
        if (steps.Any(s => s.Action == RecipeAction.Vortex))
        {
            var bound = steps.ToArray();
            var physics = req.World.Physics;
            for (var i = 0; i < bound.Length; i++)
            {
                var s = bound[i];
                if (s.Action != RecipeAction.Vortex) continue;
                var point = i == 0 ? snap.Brew!.Position : bound[i - 1].ExpectedPosition!.Value;
                var angle = i == 0 ? snap.Brew!.Angle : bound[i - 1].ExpectedAngle;
                var id = ProbeInput.ResolveVortex(req.World.Map.Vortexes, point + physics.Offset.Rotate(angle),
                    physics.Radius, s.ExpectedPosition!.Value);
                bound[i] = new RecipeStep(id, s.Name, s.GrindFraction, s.Instruction, s.ExpectedPosition,
                    s.Action, s.ExpectedAngle, s.TravelDistance, s.StirToEnd, s.MinimumGrind, s.IsTeleportation,
                    s.Amount, s.TargetHeat, s.ExpectedRemainingPathLength, s.GrindInterval, s.PositionTolerance, s.AdaptiveStir, s.QueueOnly);
            }
            steps = bound;
        }
        if (number == 6 && req.PendingSegments.Count == 0)
        {
            var first = steps[0];
            if (first.Action != RecipeAction.Ingredient || !first.StirToEnd || first.IsTeleportation) return result;
            // Verify the whole sequence before taking any inventory. Only the queue
            // action is executed here; the rest is verified again with the live tail.
            var queue = new RecipeStep(first.IngredientId, first.Name, first.GrindFraction, "",
                snap.Brew!.Position, RecipeAction.Ingredient, snap.Brew.Angle, stirToEnd:false, queueOnly:true);
            var stir = new RecipeStep("", "", 0, "", first.ExpectedPosition, RecipeAction.Stir,
                first.ExpectedAngle, first.TravelDistance, stirToEnd:true);
            steps = new[] { queue, stir }.Concat(steps.Skip(1)).ToArray();
        }
        else if (number == 6)
        {
            // Project a single real unit into a read-only test snapshot. No inventory write.
            var item = snap.Inventory.First(x => x.Id == row.Steps[1].IngredientId);
            var one = new InventoryEntry(item.Id, item.Name, item.Category, 1, true, item.BasePrice, item.RarityWeight, item.PriceKnown);
            var limited = new GameSnapshot(snap.Sequence, snap.Availability, "", snap.BaseId, snap.BaseName,
                null, snap.Brew, new[] { one }, snap.Targets);
            var query = new SearchRequest(req.World, limited, req.Target, req.ContactRadius, req.RemainingPath,
                req.RotatePathOnPour, false, req.Revision + "/probe", false, false, req.PendingSegments, safeOnly: req.SafeOnly);
            var timer = Stopwatch.StartNew();
            var hit = library.Find(query, 1, () => timer.ElapsedMilliseconds >= 1400)
                .FirstOrDefault(c => c.Plan.PredictedTier == row.Tier && c.Plan.IngredientCount == 1);
            if (hit == null) { result.Failure = "未找到能接管实际余路的单件方案"; return result; }
            steps = hit.Plan.Steps;
        }
        var trace = new List<RecipeStep>();
        var replay = RecipeReplay.Run(req, new RecipePlan(snap.Sequence,req.Target.Id,steps,"",row.Tier), trace:trace, pulseDelta:(_,_)=>pulseDt, pulseTiming:timing,
            observe:(i,p,a,h,r) => result.Stops.Add((p,a,h,r)));
        // A probe compares a fixed action script, including a newly predicted
        // lower tier. A blocked action or missing collection must still stop it.
        if (!replay.Success && (replay.Failure.Length != 0 || replay.Tier < 1 || replay.Tier == row.Tier ||
            trace.Count != steps.Count || trace[trace.Count - 1].Action != RecipeAction.Collect))
        {
            result.Failure = $"步骤 {trace.Count + 1} {replay.Failure}";
            return result;
        }
        var localized = trace.Select(s => DescribeProbeStep(s,snap)).ToArray();
        var plan = new RecipePlan(snap.Sequence,req.Target.Id,localized,PlanSummary.Consumption(localized),replay.Tier,
            replay.MinimumHealth,materialCost:new MaterialCostLedger(snap).Estimate(localized));
        var checkedPlan = RecipeReplay.Run(req, plan, pulseDelta:(_,_)=>pulseDt, pulseTiming:timing);
        if (checkedPlan.Success && checkedPlan.Position.DistanceTo(replay.Position) <= .0001f &&
            Math.Abs(TierRules.DeltaAngle(checkedPlan.Angle,replay.Angle)) <= .0001f) result.Plan = plan;
        return result;
    }

    private static RecipeStep DescribeProbeStep(RecipeStep s, GameSnapshot snap)
    {
        var name = snap.Inventory.FirstOrDefault(e => e.Id == s.IngredientId)?.Name ?? (s.Action switch
        {
            RecipeAction.VortexArc => "漩涡转向",
            RecipeAction.VortexPulse => "短时加热",
            RecipeAction.Vortex => "漩涡传送",
            RecipeAction.Stir => "搅拌余路",
            RecipeAction.Collect => "收取药效",
            RecipeAction.Pour => "倒基底",
            _ => s.Name
        });
        var text = s.Action switch
        {
            RecipeAction.VortexArc => $"沿漩涡移动 {s.TravelDistance:F3} 后冷却",
            RecipeAction.VortexPulse => $"加热至 {s.TargetHeat:P1} 后停火，等热度归零",
            RecipeAction.Vortex => "持续加热至跃迁完成，冷却后再继续",
            RecipeAction.Salt => $"加入 {s.Amount} 粒，暂不搅拌",
            RecipeAction.Pour => $"倒基底 {s.TravelDistance:F3}，至目标点停",
            RecipeAction.Collect => "拉风箱，待目标药效写入本锅",
            _ when s.QueueOnly => "投入后不要搅拌",
            _ when s.StirToEnd => "冷锅搅到底",
            _ => $"冷锅搅拌，停在余路 {s.ExpectedRemainingPathLength:F3}"
        };
        return new RecipeStep(s.IngredientId,name,s.GrindFraction,text,s.ExpectedPosition,s.Action,s.ExpectedAngle,
            s.TravelDistance,s.StirToEnd,false,s.IsTeleportation,s.Amount,s.TargetHeat,s.ExpectedRemainingPathLength,
            positionTolerance:s.PositionTolerance,adaptiveStir:s.AdaptiveStir,queueOnly:s.QueueOnly);
    }

    private void Checkpoint(int frame, bool aborted = false)
    {
        var snap = _reader.Capture();
        var b = snap.Brew;
        if (!snap.IsReady || b == null) return;
        if (!aborted && _probe != null && b.Motion != null && (b.Motion.Stirring || b.Motion.Pouring || b.Motion.Teleporting))
        { _panel?.ShowNotice("请等药瓶停稳，再按 F9"); return; }
        var actual = FormattableString.Invariant($"frame={frame} base={snap.BaseId} liveXY={b.Position.X:R},{b.Position.Y:R} liveA={b.Angle:R} liveHP={b.Health:R} liveTail={b.Motion?.RemainingPathLength:R} heat={b.Heat:R} vortex={b.Motion?.InVortex} touching={b.TouchingEffectId} preview={b.LiveTier} mortar={b.MortarIngredientId}/{b.MortarGrind:R}");
        var used = string.Join(",", b.UsedComponents.Select(u => u.Id + "=" + u.Count));
        _log("[PhysicsMark] " + actual + " used=" + used + " " + _reader.ProbePath());
        if (_probe == null) { _panel?.ShowNotice("已记录原版状态"); return; }
        var p = _probe;
        if (snap.BaseId != p.Request.Snapshot.BaseId) { RejectProbe("基底改变"); return; }
        var i = p.Next;
        var s = p.Plan!.Steps[i];
        var stop = p.Stops[i];
        var tier = b.CollectedEffects.Count(e => e == p.Request.Target.EffectId);
        var predicted = s.Action == RecipeAction.Collect ? p.Plan.PredictedTier : 0;
        var tag = aborted ? "PhysicsPartial" : "PhysicsPair";
        var stage = p.Number != 6 ? "normal" : p.Request.PendingSegments.Count == 0 ? "prepare" : "resume";
        _log(FormattableString.Invariant($"[{tag}] sample={p.Number} step={i+1} action={s.Action} id={s.IngredientId} grind={s.GrindFraction:R} simXY={stop.Point.X:R},{stop.Point.Y:R} simA={stop.Angle:R} simHP={stop.Hp:R} simTail={stop.Tail:R} simTier={predicted} {actual} liveTier={tier} deltaXY={stop.Point.DistanceTo(b.Position):R} deltaAngle={TierRules.DeltaAngle(stop.Angle,b.Angle):R} deltaHP={b.Health-stop.Hp:R} minHP={p.MinHp:R} peakHeat={p.PeakHeat:R} stage={stage}"));
        if (aborted) return;
        if (s.Action == RecipeAction.Collect) p.LiveTier = tier;
        _panel?.MarkProbeRow(i);
        p.PeakHeat = 0;
        p.Next++;
        _panel?.ShowNotice($"已记录对账 {p.Number} · {p.Next}/{p.Stops.Count}");
        if (p.Next == p.Stops.Count) EndProbe();
    }
}
