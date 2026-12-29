using System;
using System.Linq;
using System.Reflection;
using PotionCraft.ManagersSystem;
using PotionCraft.ManagersSystem.Potion;
using PotionCraft.ManagersSystem.RecipeMap;
using PotionCraft.ObjectBased.Bellows;
using PotionCraft.ObjectBased.InteractiveItem.InventoryObject;
using PotionCraft.ObjectBased.RecipeMap;
using PotionCraft.ObjectBased.RecipeMap.Path;
using PotionCraft.ObjectBased.Stack;
using PotionCraft.ObjectBased.RecipeMap.RecipeMapItem.Zones;
using PotionCraft.ScriptableObjects.Salts;
using PotionCraft.ScriptableObjects.Ingredient;
using PotionCraft.Settings;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Planning;
using PotionCraftInventorySolver.Core.Simulation;
using PotionCraftInventorySolver.GameAccess;
using PotionCraftInventorySolver.Snapshotting;
using UnityEngine;

namespace PotionCraftInventorySolver.Integrations;

// Shared by player-initiated brewing and diagnostic probes. Only marked steps and timed probes own a temporary clock.
// Every action is a native game input. Bottle, path geometry, HP and effects are observations.
internal sealed class NativeProbeDriver
{
    private enum Phase { Start, Mortar, Ground, Dropped, Salting, Stir, Crystal, Vortex, Arc, BellowsInput, Cooling, Pour, Collecting, Settling, Done }
    private Phase _phase;
    private int _step = -1;
    private Point2 _arcLast;
    private float _arcLeft, _arcStall, _recentFrame;
    private int _stackId;
    internal bool IngredientInFlight => _phase == Phase.Dropped;
    internal string PhaseInfo => $"phase={_phase} stack={_stackId} elapsed={Time.unscaledTime - _since:F3}";
    internal string PlayerStatus => _phase switch
    {
        Phase.Mortar => "研钵就位",
        Phase.Ground => "准备下锅",
        Phase.Dropped => "正在投料",
        Phase.Salting => "加入旋转盐",
        Phase.Stir => "正在搅拌",
        Phase.Crystal => _transfer?.InFlight == true ? "晶体传送中" : "轻搅触发晶体",
        Phase.Pour => "正在倒基底",
        Phase.Arc => "沿漩涡转向",
        Phase.Vortex => "漩涡加热",
        Phase.Cooling => "等待冷却",
        Phase.Collecting => "正在收效",
        Phase.Settling or Phase.Done => "核对停点",
        _ => _coals.Heat > 0 ? "等待冷却" : "核对下一步"
    };
    private float _since, _readySince = -1, _tail, _startRadius;
    private readonly SearchRequest _request;
    private readonly Action<int>? _beforeAction;
    private int _effectsBefore;
    private string _collectId = "";
    private readonly Action<string> _log;
    private readonly ExactGrindAssist _grind;
    private readonly BellowsCoals _coals;
    private readonly RecipeMapManager _map;
    private readonly FieldInfo _previous;
    private readonly MethodInfo _heat, _collect;
    private Stack? _stack;
    private int _count;
    private float _beforeDrop, _stirStart;
    private bool _swamp;
    private BrewingSimulator? _spoonMap;
    private TeleportationFixedHint? _crystal;
    private CrystalTransfer? _transfer;
    private Salt? _salt;
    private int _saltStock, _saltUsed, _delivered, _saltCredit;
    private int _speedTenths = 10;

    private readonly int _pulseHz;
    private readonly PulseTiming _timing;
    private float? _restorePrevious;
    private float _firstHeat;
    private int _oldCap, _oldSync, _clockStarted, _timedFrames;
    private float _oldDelta;
    private bool _ownsClock;
    private readonly System.Diagnostics.Stopwatch _elapsed = new System.Diagnostics.Stopwatch();

    private int _clockHz;
    // The wall-clock limiter and the actual Unity simulation step are distinct.
    private bool PrepareClock(int hz)
    {
        if (hz == 0) return true;
        if (!_ownsClock)
        {
            if (_beforeAction == null && (Time.timeScale != 1 || Time.captureDeltaTime != 0))
                throw new InvalidOperationException("请先恢复正常游戏速度并停止录制定步");
            _oldCap = Application.targetFrameRate;
            _oldSync = QualitySettings.vSyncCount;
            _oldDelta = Time.captureDeltaTime;
            _clockStarted = Time.frameCount;
            _clockHz = hz;
            _ownsClock = true;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = hz;
            Time.captureDeltaTime = 1f / hz / Time.timeScale;
            if (_beforeAction != null) _log($"[AutoBrew] frame-lock step={_step + 1} hz={hz}");
            return false;
        }
        if (_beforeAction != null)
        {
            var delta = 1f / hz / Time.timeScale;
            if (Math.Abs(Time.captureDeltaTime - delta) > .000001f)
            {
                Time.captureDeltaTime = delta;
                return false;
            }
            return Time.frameCount > _clockStarted;
        }
        if (Time.frameCount - _clockStarted < 12) return false;
        _elapsed.Restart();
        return true;
    }

    internal void RestoreClock()
    {
        if (!_ownsClock) return;
        _elapsed.Stop();
        Time.captureDeltaTime = _oldDelta;
        Application.targetFrameRate = _oldCap;
        QualitySettings.vSyncCount = _oldSync;
        _ownsClock = false;
        if (_restorePrevious.HasValue && _coals != null)
        {
            _previous.SetValue(_coals, _restorePrevious.Value);
            _restorePrevious = null;
        }
        if (_beforeAction != null)
        {
            _log($"[AutoBrew] frame-lock restored step={_step + 1} hz={_clockHz}");
            return;
        }
        var seconds = _elapsed.Elapsed.TotalSeconds;
        var fps = seconds > 0 ? _timedFrames / seconds : 0;
        _log(FormattableString.Invariant($"[PhysicsClock] requestedHz={_pulseHz} elapsed={seconds:F6} frames={_timedFrames} wallFps={fps:F3} restored=true"));
    }

    internal NativeProbeDriver(SearchRequest request, RecipePlan plan, ExactGrindAssist grind, Action<string> log,
        bool resumeHalf, int pulseHz, PulseTiming timing, Action<int>? beforeAction = null)
    {
        _beforeAction = beforeAction;
        if (beforeAction != null && pulseHz != 0)
            throw new InvalidOperationException("自动炼药只能使用正常游戏时钟");
        if ((!SearchRequest.IsFreshPot(request) && !resumeHalf) ||
            !(beforeAction != null ? BeamSearch.IsSupportedBase(request.Snapshot.BaseId) :
                request.Snapshot.BaseId == "Water" || request.Snapshot.BaseId == "Oil") ||
            plan.Steps.Count == 0 || plan.Steps[plan.Steps.Count - 1].Action != RecipeAction.Collect ||
            plan.Steps.Any(s => s.Action == RecipeAction.Ingredient && s.Amount != 1))
            throw new InvalidOperationException("当前路线不支持自动执行");
        _pulseHz = pulseHz;
        _timing = timing;
        _map = Managers.RecipeMap;
        _coals = Managers.Ingredient.coals;
        _request = request; _log = log; _grind = grind;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        _previous = typeof(BellowsCoals).GetField("previousAngle", flags) ?? throw new MissingFieldException("previousAngle");
        _heat = typeof(BellowsCoals).GetMethod("Heat_Update", flags) ?? throw new MissingMethodException("Heat_Update");
        _collect = typeof(RecipeMapManager).GetMethod("UpdatePotionEffectsCollecting", flags) ?? throw new MissingMethodException("UpdatePotionEffectsCollecting");
        if (_coals == null || _coals.top == null || _coals.heatIncreasingSpeed == null ||
            _coals.disableCoolingDown || Managers.Tutorial.IsTutorialActive() || Managers.Room.CameraMover.IsMoving())
            throw new InvalidOperationException("请在非教程炼金室等待风箱及镜头就绪。");
        foreach (var s in plan.Steps)
            if (s.Action == RecipeAction.VortexPulse || s.Action == RecipeAction.Vortex) BellowsAngle(s.TargetHeat);
        if (beforeAction != null) BellowsAngle(1);
    }

    internal static void SelectBase(SearchRequest current, string target)
    {
        if (!RuntimeReadiness.InputReady || !GameUiState.InAlchemy || !Application.isFocused ||
            !SearchRequest.IsFreshPot(current) || Managers.Tutorial.IsTutorialActive() ||
            Managers.Room.CameraMover.IsMoving() || Managers.Cursor.grabbedInteractiveItem != null ||
            MapStatesManager.MapChangeLock || Managers.Potion.potionStartedAt != null)
            throw new InvalidOperationException("自动切换基底需要空冷锅与解锁的地图书签");
        var map = Managers.RecipeMap;
        var view = map.recipeMapObject;
        var tabs = view.bookmarksController;
        var bases = tabs.solventBookmarksContent;
        var index = bases.FindIndex(b => b != null && b.name == target);
        if (index < 0 || !map.potionBaseSubManager.IsBaseUnlocked(bases[index]) ||
            !MapStatesManager.MapStates.Any(m => m != null && m.potionBase == bases[index]) ||
            tabs.bookmarkControllersGroupController.GetAllBookmarksList().Count <= index)
            throw new InvalidOperationException("测试存档缺少已解锁的基底书签 " + target);
        view.SelectPotionBase(bases[index]);
        if (map.currentMap.potionBase != bases[index]) throw new InvalidOperationException("原版拒绝切换基底");
    }

    private void Enter(Phase phase)
    {
        if (_beforeAction != null && phase != Phase.Arc && phase != Phase.Vortex) BrewMotionSpeed.Reset();
        if (_beforeAction != null && phase is Phase.Settling or Phase.Done) RestoreClock();
        _phase = phase; _since = Time.unscaledTime; _readySince = -1;
    }

    private bool Stable(bool ready, float seconds)
    {
        if (!ready) { _readySince = -1; return false; }
        if (_readySince < 0) _readySince = Time.unscaledTime;
        return Time.unscaledTime - _readySince >= seconds;
    }

    private bool Still()
    {
        var indicator = _map.indicator;
        return !indicator.IsIndicatorTeleporting() && indicator.lengthToDeleteFromPath <= .001f &&
            ((Vector2)_map.recipeMapObject.indicatorContainer.localPosition - indicator.TargetPosition).sqrMagnitude < .00000025f &&
            Mathf.Abs(Mathf.DeltaAngle(_map.indicatorRotation.Value, _map.indicatorRotation.VisualValue)) < .01f;
    }

    internal bool Tick(int index, RecipeStep s, bool fastCooling = false, int speedTenths = 10, int frameRate = 0)
    {
        // A critical crossing was validated at native speed. Keep that
        // exact cadence for this step; the next one reads the slider again.
        _speedTenths = _beforeAction == null || frameRate > 0 ? 10 : Math.Clamp(speedTenths, 5, 30);
        if (_speedTenths != 10) BrewMotionSpeed.Install();
        if (_beforeAction == null && (!RuntimeReadiness.InputReady || !Application.isFocused || !GameUiState.InAlchemy))
            throw new InvalidOperationException("自动对账需要前台炼金室");
        if (_map != Managers.RecipeMap || _map.currentMap.potionBase.name != _request.Snapshot.BaseId)
            throw new InvalidOperationException("炼金地图或基底已改变");
        if (_coals != Managers.Ingredient.coals) throw new InvalidOperationException("风箱已重新载入");
        var held = Managers.Cursor.grabbedInteractiveItem;
        // Player brewing uses BrewTakeover before Tick. Diagnostic probes
        // still require an entirely idle cursor for reproducible measurements.
        if (_beforeAction == null && held != null) throw new InvalidOperationException("检测到手持物品 " + held.name);
        if (_ownsClock && _beforeAction == null)
        {
            if (Math.Abs(Time.deltaTime - 1f / _pulseHz) > .000001f || Time.timeScale != 1)
                throw new InvalidOperationException("原版帧间隔与实验设置不符，已中止");
            if (_elapsed.IsRunning) _timedFrames++;
        }
        if (Time.deltaTime <= 0) return false;
        if (index != _step)
        {
            _step = index; Enter(Phase.Start);
            _log($"[PhysicsAuto] step={index+1} action={s.Action} frame={Time.frameCount}");
        }
        if (_beforeAction != null && _phase is not (Phase.Settling or Phase.Done) &&
            !PrepareClock(frameRate)) return false;
        // Only diagnostic runs have a time limit. A valid long pour can take
        // more than 18 seconds, especially through a swamp or at low frame rates.
        if (_beforeAction == null && Time.unscaledTime - _since > (_phase == Phase.Stir ? 60f : 18f))
            throw new TimeoutException($"步骤 {index+1} 等待超时 {_phase}");
        var manager = Managers.Ingredient;
        if (Math.Abs(manager.cauldron.StirringValue) > .0001f || manager.ladle.waterStream.Pouring > .0001f)
            throw new InvalidOperationException("检测到手动搅拌或倒液");
        switch (_phase)
        {
            case Phase.Start:
                if (!Stable(Still() && _coals.Heat <= 0f, .12f)) break;
                _beforeAction?.Invoke(index);
                switch (s.Action)
                {
                    case RecipeAction.Ingredient: Take(s); break;
                    case RecipeAction.Stir: StartStir(s); break;
                    case RecipeAction.Teleport: StartCrystal(s); break;
                    case RecipeAction.Salt: StartSalt(s); break;
                    case RecipeAction.Vortex:
                        CheckVortex(s);
                        Heat(s.TargetHeat);
                        if (_beforeAction != null) BrewMotionSpeed.Vortex(_map, _speedTenths);
                        Enter(Phase.Vortex);
                        break;
                    case RecipeAction.Pour:
                        _startRadius = Radius();
                        _baseStall = 0;
                        _lastBaseTurn = float.PositiveInfinity;
                        // Phase.Pour already clamps travel to the current radius. A smaller
                        // radius after drift is fine for play, but still fails an exact probe.
                        if (_beforeAction == null && s.TravelDistance > _startRadius + .0001f)
                            throw new InvalidOperationException("倒液量超出可执行距离");
                        if (_beforeAction != null && s.TravelDistance > _startRadius + s.PositionTolerance)
                            _log(FormattableString.Invariant($"[AutoBrew] limiting pour to origin step={index + 1} requested={s.TravelDistance:R} radius={_startRadius:R}"));
                        Enter(Phase.Pour);
                        break;
                    case RecipeAction.VortexArc:
                        CheckVortex(s);
                        _arcLast = BottlePosition();
                        _arcLeft = s.TravelDistance;
                        _arcStall = _recentFrame = 0;
                        Enter(Phase.Arc);
                        ArcTick(s);
                        break;
                    case RecipeAction.VortexPulse:
                        if (_map.CurrentVortexMapItem == null) throw new InvalidOperationException("未进入漩涡，停止加热");
                        if (_beforeAction != null)
                        {
                            // Match the solver's first cooling tick, without leaving an angle
                            // queued for the next frame if the player stops the run.
                            Heat(s.TargetHeat, pulse: true);
                            Enter(Phase.Cooling);
                            break;
                        }
                        if (!PrepareClock(_pulseHz)) break;
                        if (_timing == PulseTiming.WithCooling)
                        {
                            // Supply one angle delta for the NEXT native Coals.Update.
                            // Its own Heat_Update consumes and resets previousAngle.
                            var angle = s.TargetHeat / VortexPulsePhysics.BellowsHeatPerDegree;
                            var input = _coals.heatIncreasingSpeed.Evaluate(angle);
                            var loss = _coals.heatDecreasingSpeed.Evaluate(_coals.Heat) * Time.deltaTime;
                            _firstHeat = Mathf.Clamp01(_coals.Heat + input - loss);
                            _log(FormattableString.Invariant($"[PhysicsInput] frame={Time.frameCount} angle={angle:R} curveInput={input:R} cooling={loss:R} expectedFirstHeat={_firstHeat:R}"));
                            _restorePrevious = (float)_previous.GetValue(_coals);
                            _previous.SetValue(_coals, _coals.top.rotation.eulerAngles.z - angle);
                            Enter(Phase.BellowsInput);
                        }
                        else
                        {
                            Heat(s.TargetHeat);
                            Enter(Phase.Cooling);
                        }
                        break;
                    case RecipeAction.Collect:
                        _collectId = _beforeAction == null ? _request.Target.EffectId : s.IngredientId.Substring(7);
                        if (_map.CurrentVortexMapItem != null || !_map.CanEffectBeCollected() ||
                            _map.currentPotionEffectMapItem.Effect.name != _collectId)
                            throw new InvalidOperationException("未接触指定药效，停止收效");
                        _effectsBefore = Managers.Potion.collectedPotionEffects.Count(e => e != null && e.name == _collectId);
                        Heat(1);
                        // Do the game's own collection check before the next frame starts cooling.
                        _collect.Invoke(_map, null);
                        Enter(Phase.Collecting);
                        break;
                    default: throw new InvalidOperationException("未知自动对账动作");
                }
                break;
            case Phase.Mortar:
                var stack = manager.mortar.ContainedStack;
                if (stack == null || stack != _stack || stack.Ingredient.name != s.IngredientId ||
                    !ReferenceEquals(stack.currentlyInteractingWith, manager.mortar))
                    throw new InvalidOperationException("本次投放的材料已离开研钵，停止以免重复取料");
                if (!Stable(true, .65f)) break;
                var completed = true;
                var response = GrindAssistPolicy.AtTarget(s, stack.overallGrindStatus) ? "无需研磨" :
                    _grind.Execute(true, s, _request.World, _beforeAction == null ? _request : null, out completed);
                var actual = stack.overallGrindStatus;
                _log(FormattableString.Invariant($"[PhysicsGrind] id={s.IngredientId} target={s.GrindFraction:R} actual={actual:R} result={response}"));
                if (!completed || !(Math.Abs(actual - s.GrindFraction) <= GrindAssistPolicy.Tolerance)) throw new InvalidOperationException(response);
                Enter(Phase.Ground);
                break;
            case Phase.Ground:
                if (!Stable(true, .25f)) break;
                if (_stack == null || _stack != manager.mortar.ContainedStack ||
                    !(Math.Abs(_stack.overallGrindStatus - s.GrindFraction) <= .00002f))
                    throw new InvalidOperationException("下锅前研磨值或材料已改变");
                if (!StackThrower.TryThrowToCauldron(_stack, manager.mortar.transform.position, _stack.Ingredient, Managers.Player.InventoryPanel))
                    throw new InvalidOperationException("原版拒绝向锅中投料");
                _log($"[PhysicsStack] to=cauldron id={s.IngredientId} stack={_stackId} usedBefore={_count}");
                Enter(Phase.Dropped);
                break;
            case Phase.Dropped:
                var used = Managers.Potion.PotionUsedComponents.GetSummaryComponents()
                    .Where(c => c.Component is Ingredient item && item.name == s.IngredientId).Sum(c => c.Amount);
                if (used > _count + 1) throw new InvalidOperationException("锅内材料数量异常");
                if (Stable(used == _count + 1 && manager.mortar.ContainedStack == null && Still() &&
                    GameSnapshotReader.ReadMotion().RemainingPathLength > _beforeDrop, .3f))
                {
                    _log($"[PhysicsStack] accepted id={s.IngredientId} stack={_stackId} used={used} queueOnly={s.QueueOnly}");
                    _stack = null;
                    if (s.QueueOnly) Enter(Phase.Settling);
                    else if (s.IsTeleportation) StartCrystal(s);
                    else StartStir(s);
                }
                break;
            case Phase.Salting: SaltTick(s); break;
            case Phase.Stir: Stir(); break;
            case Phase.Crystal: CrystalTick(); break;
            case Phase.Vortex:
                // The native vortex drives attraction, fade-out, flight and fade-in.
                // Stop pumping as soon as the game starts the transfer.
                if (_map.indicator.IsIndicatorTeleporting())
                {
                    _log($"[PhysicsVortex] flight started id={s.IngredientId} frame={Time.frameCount}");
                    Enter(Phase.Cooling);
                    break;
                }
                CheckVortex(s);
                if (_beforeAction != null) BrewMotionSpeed.Vortex(_map, _speedTenths);
                if (_coals.Heat < s.TargetHeat - .00001f) Heat(s.TargetHeat, true);
                break;
            case Phase.Pour: Pour(s); break;
            case Phase.Arc: ArcTick(s); break;
            case Phase.BellowsInput:
                _log(FormattableString.Invariant($"[PhysicsHeat] frame={Time.frameCount} expected={_firstHeat:R} actual={_coals.Heat:R} nativeUpdate=true"));
                if (Math.Abs(_firstHeat - _coals.Heat) > .00001f)
                    throw new InvalidOperationException("原版风箱首帧读数不符，已停止");
                _restorePrevious = null;
                Enter(Phase.Cooling);
                break;
            case Phase.Cooling:
                if (fastCooling) CoolResidualHeat(s.Action);
                if (_coals.Heat <= 0 && !_map.indicator.IsIndicatorTeleporting())
                {
                    RestoreClock();
                    Enter(Phase.Settling);
                }
                break;
            case Phase.Collecting:
                if (Managers.Potion.collectedPotionEffects.Count(e => e != null && e.name == _collectId) > _effectsBefore)
                {
                    if (fastCooling) CoolResidualHeat(s.Action);
                    Enter(Phase.Settling);
                }
                break;
            case Phase.Settling:
                if (Stable(Still() && !_map.isMovingByLadleStarted, .18f)) Enter(Phase.Done);
                break;
        }
        return _phase == Phase.Done;
    }

    private void Take(RecipeStep step)
    {
        _beforeDrop = GameSnapshotReader.ReadMotion().RemainingPathLength;
        var player = Managers.Player;
        var inventory = player.Inventory;
        var panel = player.InventoryPanel;
        var item = inventory.items.Keys.OfType<Ingredient>().FirstOrDefault(i => i != null && i.name == step.IngredientId);
        if (item != null && item.isTeleportationIngredient != step.IsTeleportation)
            throw new InvalidOperationException("材料传送类型与计划不符，请重新求解");
        if (item == null || inventory.GetItemCount(item) < 1 || panel == null || panel.Inventory != inventory ||
            Managers.Ingredient.mortar.ContainedStack != null || !item.RemoveFromInventoryOnTake(panel, false))
            throw new InvalidOperationException("请确认背包有材料，研钵为空");
        _count = Managers.Potion.PotionUsedComponents.GetSummaryComponents()
            .Where(c => c.Component is Ingredient part && part.name == step.IngredientId).Sum(c => c.Amount);
        var stock = inventory.GetItemCount(item);
        var mortar = Managers.Ingredient.mortar;
        if (mortar.LockedByTutorial || mortar.VacuumingStack != null || _stack != null)
            throw new InvalidOperationException("研钵有未完成的投料");
        // Spawn exactly one native stack at the mortar's instant-transfer offset.
        // InMortar performs the native disassembly and ownership handoff. A
        // successful ballistic throw alone does not guarantee either of these.
        var spawn = (Vector2)mortar.transform.position + mortar.instantTransferOffset;
        var stack = Stack.SpawnNewItemStack(spawn, item, panel);
        if (stack == null) throw new InvalidOperationException("原版未生成材料");
        _stackId = stack.GetInstanceID();
        try
        {
            stack.state.TryToSet(StateMachine.State.InHand);
            stack.appearState = 1;
            stack.UpdateAppearState();
            stack.state.TryToSet(StateMachine.State.InMortar);
            if (stack.state.Get() != StateMachine.State.InMortar || mortar.ContainedStack != stack ||
                !ReferenceEquals(stack.currentlyInteractingWith, mortar) || stack.Ingredient != item)
                throw new InvalidOperationException("原版未接收该材料，未扣库存");
        }
        catch
        {
            // Only this new, not-yet-debited stack belongs to this failed transfer.
            if (stack != null) stack.DestroyItem();
            throw;
        }
        _stack = stack;
        item.RemoveFromInventory(panel, 1, false);
        InventoryObject.onTakeFromInventory?.Invoke(panel.GetOwner());
        if (inventory.GetItemCount(item) != stock - 1) throw new InvalidOperationException("库存变化异常，禁止重复取料");
        _log($"[PhysicsStack] to=mortar id={item.name} stack={_stackId} stock={stock-1} state={stack.state.Get()}");
        Enter(Phase.Mortar);
    }

    private void ArcTick(RecipeStep step)
    {
        var current = BottlePosition();
        var advance = current.DistanceTo(_arcLast);
        _arcLeft -= advance;
        var command=VortexArcControl.ToMarker(_arcLast,current,step.ExpectedPosition,_arcLeft);
        _arcLast = current;
        _arcStall = advance > .00001f ? 0 : _arcStall + Time.deltaTime;
        if (_map.indicator.IsIndicatorTeleporting() || _map.CurrentVortexMapItem == null)
        {
            // Settle at the actual end so vortex recovery can replan from it.
            Enter(Phase.Cooling);
            return;
        }
        CheckVortex(step);
        var frame = _beforeAction == null ? Time.deltaTime : ProbeInput.ArcFrame(Time.deltaTime, ref _recentFrame);
        var desired = VortexArcControl.HeatFor(_request.World.Physics.Vortex, command, frame);
        if (_arcStall > .5f) desired = 0;
        if (_coals.Heat > desired)
            _coals.CoolOnPouring((_coals.Heat - desired) / Time.deltaTime + (desired <= 0 ? .001f : 0));
        if (desired <= 0) { Enter(Phase.Cooling); return; }
        if (_beforeAction != null) BrewMotionSpeed.Vortex(_map, ProbeInput.ArcTenths(_speedTenths, command));
        if (_coals.Heat < desired - .00001f) Heat(desired, sustain:true);
    }

    private void CheckVortex(RecipeStep s)
    {
        var v = _map.CurrentVortexMapItem;
        if (v == null || "vortex:" + v.name + "#" + v.GetInstanceID() != s.IngredientId)
            throw new InvalidOperationException("实际接触的漩涡与预检入口不符，已停止加热");
    }

    private static int SaltInPot(Salt salt) => Managers.Potion.PotionUsedComponents.GetSummaryComponents()
        .Where(c => c.Component is Salt part && part == salt).Sum(c => c.Amount);

    private void StartSalt(RecipeStep s)
    {
        var inventory = Managers.Player.Inventory;
        var salt = inventory.items.Keys.OfType<Salt>().SingleOrDefault(i => i != null && i.name == s.IngredientId);
        if (!(salt is SaltSun || salt is SaltMoon) || s.Amount <= 0 || inventory.GetItemCount(salt) < s.Amount)
            throw new InvalidOperationException("旋转盐种类或库存不符");
        _salt = salt;
        _saltStock = inventory.GetItemCount(salt);
        _saltUsed = SaltInPot(salt);
        _delivered = _saltCredit = 0;
        Enter(Phase.Salting);
    }

    private void SaltTick(RecipeStep s)
    {
        var salt = _salt;
        if (salt == null) throw new InvalidOperationException("旋转盐已失效");
        var inventory = Managers.Player.Inventory;
        bool More() => ProbeInput.NeedsSalt(s.Amount, _delivered,
            _saltStock - inventory.GetItemCount(salt), SaltInPot(salt) - _saltUsed);
        if (!Still()) return;
        if (!More())
        {
            _log(FormattableString.Invariant($"[PhysicsSalt] id={salt.name} grains={_delivered} stock={inventory.GetItemCount(salt)} angle={_map.indicatorRotation.Value:R}"));
            _salt = null;
            Enter(Phase.Settling);
            return;
        }
        // SaltItem.UpdateCount debits inventory. The native dissolution callback
        // records one salt mark, updates used components and rotates all hints.
        var count = ProbeInput.SaltBatch(_speedTenths, s.Amount - _delivered, ref _saltCredit);
        for (int i = 0; i < count; i++)
        {
            inventory.RemoveItem(salt, 1, true);
            if (inventory.GetItemCount(salt) != _saltStock - _delivered - 1)
                throw new InvalidOperationException("原版扣盐异常，禁止重复投入");
            salt.OnCauldronDissolve();
            _delivered++;
            if (!More()) break;
        }
    }

    private Point2 BottlePosition()
    {
        var p = _map.recipeMapObject.indicatorContainer.localPosition;
        return new Point2(p.x, p.y);
    }

    private void StartCrystal(RecipeStep step)
    {
        var path = _map.path;
        var crystal = path.fixedPathHints.OfType<TeleportationFixedHint>()
            .FirstOrDefault(h => h != null && h.isAvailableForTeleportation);
        var graphics = crystal != null ? crystal.evenlySpacedPointsFixedGraphics : null;
        if (crystal == null || graphics?.points == null || graphics.points.Length < 2)
            throw new InvalidOperationException("找不到可传送的晶体路径");

        // The native teleport moves the logical indicator along graphics points,
        // even when the physics samples or the visible straight line differ.
        var root = _map.currentMap.referencesContainer.transform;
        Point2 MapPoint(Vector2 p)
        {
            var local = root.InverseTransformPoint(path.thisTransform.TransformPoint(p));
            return new Point2(local.x, local.y);
        }
        var start = MapPoint(graphics.points[0]);
        var end = MapPoint(graphics.points[graphics.points.Length - 1]);
        var length = graphics.Length * root.InverseTransformVector(path.thisTransform.TransformVector(Vector3.right)).magnitude;
        var motion = GameSnapshotReader.ReadMotion();
        _transfer = new CrystalTransfer(step, motion, BottlePosition(), start, end, length);
        _crystal = crystal;
        _log(FormattableString.Invariant($"[AutoBrew] crystal={crystal.GetInstanceID()} pending={motion.PendingCrystals} from=({start.X:F4},{start.Y:F4}) to=({end.X:F4},{end.Y:F4})"));
        Enter(Phase.Crystal);
    }

    private void CrystalTick()
    {
        var armed = _crystal != null && _crystal.isAvailableForTeleportation;
        var motion = GameSnapshotReader.ReadMotion();
        var command = _transfer!.Observe(armed, Still(), motion, BottlePosition());
        if (command == CrystalTransfer.Command.Wait) return;
        if (command == CrystalTransfer.Command.Landed)
        {
            _log($"[AutoBrew] crystal landed pending={motion.PendingCrystals}");
            _crystal = null;
            _transfer = null;
            Enter(Phase.Settling);
            return;
        }
        if (_coals.Heat > 0 || !(Math.Abs(motion.RemainingPathLength - motion.CrystalTail) <= .0001f) ||
            _map.path.fixedPathHints.OfType<TeleportationFixedHint>()
                .FirstOrDefault(h => h != null && h.isAvailableForTeleportation) != _crystal)
            throw new InvalidOperationException("触发前晶体路径或锅温已变化");
        // The native FixedUpdate threshold is 0.001 in path space. A minimal
        // spoon input lets the game record the mark, play the flight and land.
        ApplySpoon(.002f, _map.indicator.lengthToDeleteFromPath);
    }

    private void StartStir(RecipeStep s)
    {
        var motion = GameSnapshotReader.ReadMotion();
        var start = motion.RemainingPathLength;
        _stirStart = start;
        // A measured partial stroke should not inherit a grind error from
        // any unused tail. Preserve explicit aim-based stops and probe anchors.
        var byDistance = _pulseHz != 0 || _beforeAction != null && !s.StirToEnd &&
            !s.AdaptiveStir && s.TravelDistance > 0 && s.TravelDistance < start - motion.CrystalTail;
        _tail = ProbeInput.StirTail(motion, s.StirToEnd, byDistance ? null : s.ExpectedRemainingPathLength,
            s.TravelDistance, allowDrift: _beforeAction != null);
        _log(FormattableString.Invariant($"[PhysicsStir] before={start:R} targetTail={_tail:R} plannedTravel={s.TravelDistance:R}"));
        Enter(Phase.Stir);
    }

    private void Stir()
    {
        var indicator = _map.indicator;
        var path = _map.path;
        var scale = _map.currentMap.referencesContainer.transform.InverseTransformVector(
            path.thisTransform.TransformVector(Vector3.right)).magnitude;
        if (!(scale > 0)) throw new InvalidOperationException("路径比例异常");
        var hints = path.fixedPathHints;
        var tail = GameSnapshotReader.ReadMotion().RemainingPathLength;
        var left = (tail - _tail) / scale;
        var queued = indicator.lengthToDeleteFromPath;
        if (indicator.IsIndicatorTeleporting())
            throw new InvalidOperationException("搅拌时意外触发传送，已停止");
        if (hints.Count > 0 && hints[0] is TeleportationFixedHint front && front.isAvailableForTeleportation)
        {
            if (!(Math.Abs(tail - _tail) <= .0001f && queued <= .001f))
                throw new InvalidOperationException("提前到达晶体入口，停止搅拌");
            Enter(Phase.Settling);
            return;
        }
        if (ProbeInput.PathConsumed(hints.Count,
            hints.Count == 1 ? hints[0].evenlySpacedPointsFixedPhysics?.points?.Length ?? 0 : 0,
            hints.Count == 1 && hints[0] is TeleportationFixedHint))
        {
            if (_tail > 0 && _beforeAction == null)
                throw new InvalidOperationException("原版已无可搅路径，未保留计划余路");
            if (queued > .001f) return;
            _log(FormattableString.Invariant($"[PhysicsEnd] hints={hints.Count} cachedTail={tail:R} queued={queued:R}"));
            Enter(Phase.Settling);
            return;
        }
        if (left <= .00002f && queued <= .001f) { Enter(Phase.Settling); return; }
        if (left - queued > .000005f) ApplySpoon(left, queued, tail);
        // FixedUpdate stops consuming at 0.001. Finish only its real, already queued
        // residual through the same hint + recipe mark handlers as FixedUpdate.
        queued = indicator.lengthToDeleteFromPath;
        if (queued > 0 && queued <= .001f && left > 0 && left <= .00101f && path.fixedPathHints.Count > 0 &&
            path.fixedPathHints[0] is NonTeleportationFixedHint hint)
        {
            var amount = Mathf.Min(queued, left);
            var marks = Managers.Potion.recipeMarks;
            PotionManager.RecipeMarksSubManager.AddSpoonMark(marks.GetMarksList(), amount);
            hint.RunAlongPath(amount);
        }
    }

    private void ApplySpoon(float left, float queued, float? tail = null)
    {
        var settings = Settings<RecipeMapManagerIndicatorSettings>.Asset;
        var cauldron = Managers.Ingredient.cauldron;
        var previous = cauldron.StirringValue;
        try
        {
            var cap = Mathf.Clamp01(settings.indicatorSpeedCoalsHeatDependence.Evaluate(_coals.Heat));
            var swamp = ZonePart.GetZonesActivePartsCount(typeof(SwampZonePart)) > 0;
            var speed = ProbeInput.StirSpeed(settings.indicatorSpeed, swamp,
                settings.indicatorInSwampSpeed, settings.indicatorInSwampPathDeletion);
            if (tail.HasValue && _swamp != swamp)
            {
                _swamp = swamp;
                var pos = _map.recipeMapObject.indicatorContainer.localPosition;
                var target = _map.indicator.TargetPosition;
                _log(FormattableString.Invariant($"[PhysicsSwamp] active={swamp} frame={Time.frameCount} speed={speed:R} left={left:R} queued={queued:R} arc={_stirStart-tail.Value:R} xy={pos.x:R},{pos.y:R} target={target.x:R},{target.y:R} dt={Time.deltaTime:R} fixedDt={Time.fixedDeltaTime:R}"));
            }
            if (tail.HasValue && _beforeAction!=null &&
                Time.deltaTime>0)
            {
                _spoonMap??=new BrewingSimulator(_request.World.Map,_request.World.Physics,useAtlas:false);
                var p=_map.recipeMapObject.indicatorContainer.localPosition;
                cap*=_spoonMap.SpoonScale(new Point2(p.x,p.y),_map.indicatorRotation.Value,Time.deltaTime);
            }
            cauldron.StirringValue = ProbeInput.StirInput(left, queued, speed, Time.deltaTime, cap);
            _map.indicator.MoveUsingSpoonStirring();
        }
        finally { cauldron.StirringValue = previous; }
    }

    private float Radius()
    {
        var p = _map.recipeMapObject.indicatorContainer.localPosition;
        var center = _map.currentMap.referencesContainer.potionBaseMapItem.transform.localPosition;
        return Vector2.Distance(p, center);
    }

    internal float MinimumPour()
    {
        var settings = Settings<RecipeMapManagerPouringSettings>.Asset;
        var swamp = ZonePart.GetZonesActivePartsCount(typeof(SwampZonePart)) > 0;
        var scale = swamp ? Settings<RecipeMapManagerIndicatorSettings>.Asset.indicatorInSwampSpeed : 1f;
        return settings.standardSpeedByPouring.Evaluate(.00001f) * Time.deltaTime * scale *
            ProbeInput.MotionRate(_speedTenths, 0, .05f);
    }

    private float _lastBaseTurn, _baseStall;
    private void Pour(RecipeStep step)
    {
        var travel = ProbeInput.PourDistance(step, _startRadius, _request.World.BasePosition);
        var radius = Radius();
        var remaining = travel - (_startRadius - radius);
        if (radius <= .00002f && step.ExpectedPosition is { } end &&
            end.DistanceTo(_request.World.BasePosition) < .000001f)
        {
            remaining = ProbeInput.PourAtOrigin(_map.indicatorRotation.Value, step.ExpectedAngle,
                _request.World.BaseAngle, _request.World.PourDegreesPerUnit);
            _baseStall = remaining >= _lastBaseTurn - .000001f ? _baseStall + Time.deltaTime : 0;
            _lastBaseTurn = remaining;
            if (_baseStall > .5f)
            {
                _log("[PhysicsPour] no further rotation at origin, checking live tail");
                Enter(Phase.Settling);
                return;
            }
        }
        float input;
        var rate = ProbeInput.MotionRate(_speedTenths, remaining, .05f);
        if (_beforeAction == null) input = ProbeInput.PourInput(remaining, _map.GetSpeedOfMovingTowardsBase);
        else
        {
            var settings = Settings<RecipeMapManagerPouringSettings>.Asset;
            var swamp = ZonePart.GetZonesActivePartsCount(typeof(SwampZonePart)) > 0;
            var scale = swamp ? Settings<RecipeMapManagerIndicatorSettings>.Asset.indicatorInSwampSpeed : 1f;
            input = ProbeInput.AutoPourInput(remaining, Time.deltaTime * scale * rate, settings.maxSpeedByPouring,
                settings.thresholdForResettingSpeed, settings.standardSpeedByPouring.Evaluate);
        }
        if (input == 0)
        {
            _log(FormattableString.Invariant($"[PhysicsPour] requested={travel:R} actual={_startRadius-radius:R} residual={remaining:R} minStep={_map.GetSpeedOfMovingTowardsBase(.00001f):R} seconds={Time.unscaledTime-_since:F3}"));
            Enter(Phase.Settling);
            return;
        }
        BrewMotionSpeed.Pour(_map, input, rate);
    }

    private void CoolResidualHeat(RecipeAction action)
    {
        if (_beforeAction == null || _coals.Heat <= 0) return;
        var heat = _coals.Heat;
        var rate = ProbeInput.CoolingRate(heat, Time.deltaTime, _coals.disableCoolingDown,
            _map.indicator.IsIndicatorTeleporting(), _map.CurrentVortexMapItem != null);
        if (rate <= 0) return;
        // This native coals method only changes heat. It does not pour liquid,
        // move the bottle, rotate the path or add a ladle mark.
        _coals.CoolOnPouring(rate);
        _log(FormattableString.Invariant($"[AutoBrew] cooled after={action} heat={heat:R}->{_coals.Heat:R}"));
    }

    private float BellowsAngle(float requested)
    {
        var curve = _coals.heatIncreasingSpeed;
        var angle = ProbeInput.Invert(requested, curve.Evaluate, 50);
        if (Math.Abs(curve.Evaluate(angle) - requested) > .00001f)
            throw new InvalidOperationException("热量超出风箱输入范围");
        return angle;
    }

    private void Heat(float requested, bool sustain = false, bool pulse = false)
    {
        if ((!sustain && _coals.Heat > 0) || _coals.disableCoolingDown) throw new InvalidOperationException("锅未冷却或处于禁止冷却状态");
        if (_beforeAction != null && _map.CurrentVortexMapItem != null && _map.CanEffectBeCollected() && requested >= .99999f)
            throw new InvalidOperationException("漩涡加热可能提前收效");
        var expected = pulse ? Mathf.Clamp01(requested - _coals.heatDecreasingSpeed.Evaluate(_coals.Heat) * Time.deltaTime) : requested;
        if (pulse && expected <= 0) throw new InvalidOperationException("当前帧过长，无法精确加热");
        var degrees = BellowsAngle(requested - _coals.Heat);
        var previous = _previous.GetValue(_coals);
        var priorCooling = _coals.disableCoolingDown;
        try
        {
            // A short pulse includes a cooling tick as in RecipeReplay. A full
            // bellows stroke must reach the requested heat before collection.
            _previous.SetValue(_coals, _coals.top.rotation.eulerAngles.z - degrees);
            _coals.disableCoolingDown = !pulse;
            _heat.Invoke(_coals, null);
        }
        finally
        {
            _coals.disableCoolingDown = priorCooling;
            _previous.SetValue(_coals, previous);
        }
        if (!sustain) _log(FormattableString.Invariant($"[PhysicsHeat] target={requested:R} actual={_coals.Heat:R} angle={degrees:R} vortex={_map.CurrentVortexMapItem != null}"));
        if (!(Math.Abs(_coals.Heat - expected) <= .00001f)) throw new InvalidOperationException("原版风箱热量未达到请求值");
    }
}
