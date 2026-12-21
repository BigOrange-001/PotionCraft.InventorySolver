using System;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

// Preview during drag. A BepInEx config write on every pixel would stall the UI.
internal sealed class BudgetSlider : Slider
{
    internal Action? Commit;
    internal Button Up = null!, Down = null!;

    public void SetEnabled(bool enabled)
    {
        interactable = Up.interactable = Down.interactable = enabled;
    }

    public override void OnPointerUp(PointerEventData eventData)
    {
        base.OnPointerUp(eventData);
        Commit?.Invoke();
    }
    protected override void OnDisable()
    {
        Commit?.Invoke();
        base.OnDisable();
    }
}
