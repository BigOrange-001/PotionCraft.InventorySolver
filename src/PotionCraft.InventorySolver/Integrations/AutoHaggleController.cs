using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using PotionCraft.ManagersSystem;
using PotionCraft.ManagersSystem.Npc;
using PotionCraft.ObjectBased;
using PotionCraft.ObjectBased.Haggle;
using PotionCraft.ObjectBased.ScalesSystem;
using PotionCraft.ObjectBased.UIElements.Dialogue;
using PotionCraft.SceneLoader;
using PotionCraftInventorySolver.Core.Trading;
using PotionCraftInventorySolver.Snapshotting;
using PotionCraftInventorySolver.GameAccess;
using UnityEngine;

namespace PotionCraftInventorySolver.Integrations;

/// <summary>
/// Independent native adapter for guarded haggling in the Meeting room.
/// Observes live HaggleWindow / HagglePointer / BonusInfo state and dispatches genuine
/// BargainButton hotkey clicks without modifying game assets or solver state.
/// </summary>
internal sealed class AutoHaggleController
{
    private readonly Action<string>? _warn;
    private readonly Action<string>? _trace;
    private readonly HashSet<BonusInfo> _spentFinalBonuses = new HashSet<BonusInfo>();
    private readonly List<HaggleBonusSlot> _slots = new List<HaggleBonusSlot>(16);
    private string _lastWarning = "";
    private readonly PropertyInfo? _currentNpc = typeof(NpcManager).GetProperty("CurrentNpcMonoBehaviour",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    public AutoHaggleController(Action<string>? warn = null, Action<string>? trace = null)
    {
        _warn = warn;
        _trace = trace;
    }

    public void Tick(bool enabled, bool autoStart)
    {
        if (!RuntimeReadiness.InputReady) return;
        TickReady(enabled, autoStart);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TickReady(bool enabled, bool autoStart)
    {
        try
        {
            if (!ObjectsLoader.isLoaded || GameUnloader.IsUnloadingStarted() ||
                Managers.Dialogue == null || Managers.Dialogue.State != DialogueState.Haggle ||
                Managers.Room == null || Managers.Room.CurrentRoomIndex != RoomIndex.Meeting ||
                Managers.Trade == null || Managers.Trade.haggle == null ||
                HaggleWindow.Instance == null || HagglePointer.Instance == null || Scales.Instance == null ||
                Managers.Npc == null || _currentNpc == null || _currentNpc.GetValue(Managers.Npc) as UnityEngine.Object == null)
            {
                if (_spentFinalBonuses.Count > 0)
                {
                    _spentFinalBonuses.Clear();
                }
                return;
            }
            // Temporary opt-out/focus loss must retain fading final hits; otherwise
            // re-enabling during that same fade could award a duplicate native hit.
            if (!enabled || !Application.isFocused || !GameUiState.InLoadedGame) return;

            var window = HaggleWindow.Instance;
            if (!window.gameObject.activeInHierarchy || window.IsPaused || window.IsPositionChangingAnimationRun ||
                window.bargainButton == null || !window.bargainButton.gameObject.activeInHierarchy || window.bargainButton.Locked ||
                Managers.Input == null || Managers.Input.HasInputGotToBeDisabled() || !window.bargainButton.CanBeInteractedNow())
            {
                return;
            }

            var haggle = Managers.Trade.haggle;
            var state = haggle.HaggleState;
            var bonuses = haggle.haggleCurrentBonuses;

            if (state == HaggleState.DifficultyNotSelected)
            {
                _spentFinalBonuses.Clear();
            }

            if (_spentFinalBonuses.Count > 0 && bonuses != null)
            {
                _spentFinalBonuses.RemoveWhere(info => !bonuses.Contains(info));
            }

            var pointer = HagglePointer.Instance;
            var pointerMoving = pointer.gameObject != null &&
                pointer.gameObject.activeInHierarchy &&
                pointer.State == HagglePointerState.Moving;
            var isActiveHaggle = state == HaggleState.DifficultySelected || state == HaggleState.HaggleStarted;

            var reachedMaxProfit = false;
            if (state == HaggleState.HaggleStarted)
            {
                var difficulty = haggle.haggleCurrentDifficulty;
                var winCoeff = DifficultySettings.GetWinCoefficient(difficulty);
                var maxProfit = window.GetCalculatedBargainedValue(winCoeff, difficulty, profit: true);
                reachedMaxProfit = maxProfit > 0 && window.Bargained >= maxProfit;
            }

            _slots.Clear();
            if (bonuses != null)
            {
                var count = bonuses.Count;
                for (var i = 0; i < count; i++)
                {
                    var info = bonuses[i];
                    var isDeal = i == 0 || i == count - 1;
                    // The native hit loop dereferences EVERY list entry. Never dispatch a
                    // click while a partially replaced bonus list could throw in that loop.
                    if (info == null || info.haggleBonus == null || info.haggleBonus.gameObject == null) return;
                    var isSpent = !isDeal && info.sizeIndex == 0 && _spentFinalBonuses.Contains(info);
                    var position = info.haggleBonus.Position;
                    var size = info.size;
                    _slots.Add(new HaggleBonusSlot(i, position, size, isDeal, isSpent));
                }
            }

            var decision = AutoHaggleDecision.Evaluate(
                pointer.Position,
                pointerMoving,
                state == HaggleState.DifficultyNotSelected,
                isActiveHaggle,
                autoStart,
                reachedMaxProfit,
                _slots);

            if (decision.Action == AutoHaggleAction.None)
            {
                return;
            }

            BonusInfo? finalHit = null;
            if (decision.Action == AutoHaggleAction.ClickBonus &&
                bonuses != null &&
                decision.BonusIndex >= 0 &&
                decision.BonusIndex < bonuses.Count)
            {
                var hit = bonuses[decision.BonusIndex];
                if (hit != null && hit.sizeIndex == 0)
                {
                    finalHit = hit;
                }
            }

            window.bargainButton.OnButtonClicked(byHotkey: true);
            if (finalHit != null && pointer.State == HagglePointerState.ClickAnimation) _spentFinalBonuses.Add(finalHit);
            _trace?.Invoke("Auto-haggle: dispatched " + decision.Action + ", target=" + decision.BonusIndex +
                ", pointer=" + pointer.Position.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;
            if (_lastWarning != message)
            {
                _lastWarning = message;
                _warn?.Invoke("Auto-haggle skipped: " + message);
            }
        }
    }

    public void Reset() => _spentFinalBonuses.Clear();
}
