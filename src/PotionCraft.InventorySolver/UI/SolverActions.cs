using System;
using PotionCraftInventorySolver.Core.Presentation;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

// While browsing saved recipes, only an active brew can be stopped from the footer.
internal sealed class SolverActions
{
    private readonly Button _solve, _execute;
    private readonly TMP_Text _solveText, _executeText;

    public SolverActions(UguiControls ui, Transform header, Action solveOrCancel, Action executeOrStop)
    {
        _solve = ui.Button(header, "Solve", "一键求解", solveOrCancel, 146, 39, 17);
        _execute = ui.Button(header, "AutoBrew", "自动执行", executeOrStop, 140, 39, 17);
        _solveText = _solve.GetComponentInChildren<TMP_Text>(true);
        _executeText = _execute.GetComponentInChildren<TMP_Text>(true);
    }

    public void Render(SolverActionState state, bool browsing)
    {
        _execute.gameObject.SetActive(!browsing);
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
