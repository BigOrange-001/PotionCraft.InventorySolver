using System;
using PotionCraftInventorySolver.Core.Presentation;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

// Both expanded views use the same commands, hit areas and state transitions.
internal sealed class SolverActions
{
    private readonly Button _solve, _execute;
    private readonly TMP_Text _solveText, _executeText;

    public SolverActions(UguiControls ui, Transform header, Action solveOrCancel, Action executeOrStop)
    {
        _solve = ui.Button(header, "Solve", "一键求解", solveOrCancel, 102, 36, 16);
        _execute = ui.Button(header, "AutoBrew", "自动执行", executeOrStop, 114, 36, 16);
        _solveText = _solve.GetComponentInChildren<TMP_Text>(true);
        _executeText = _execute.GetComponentInChildren<TMP_Text>(true);
    }

    public void Render(SolverActionState state)
    {
        Paint(_solve, _solveText, state.SolveTitle, state.CanSolve, !state.CanExecute);
        Paint(_execute, _executeText, state.ExecuteTitle, state.CanExecute, state.CanExecute);
    }

    private static void Paint(Button button, TMP_Text label, string title, bool enabled, bool primary)
    {
        button.interactable = enabled;
        label.text = title;
        ((SolverChrome)button.targetGraphic).Style = primary && enabled ? SolverChrome.Face.Primary : SolverChrome.Face.Button;
        label.color = !enabled ? RuntimeSkin.Muted : primary ? RuntimeSkin.Background : RuntimeSkin.Ink;
    }
}
