using TMPro;
using UnityEngine;

namespace PotionCraftInventorySolver.UI;

// TMP's stock template uses order 30000. Give both generated canvases the owning canvas's safe band.
public sealed class CursorSafeDropdown : TMP_Dropdown
{
    protected override GameObject CreateDropdownList(GameObject template)
    {
        var list = base.CreateDropdownList(template);
        ApplyBand(list, 2);
        return list;
    }
    protected override GameObject CreateBlocker(Canvas rootCanvas)
    {
        var blocker = base.CreateBlocker(rootCanvas);
        ApplyBand(blocker, 1);
        return blocker;
    }
    protected override void DestroyDropdownList(GameObject dropdownList)
    {
        foreach (var feedback in dropdownList.GetComponentsInChildren<DropdownItemFeedback>(true)) feedback.ResetHover();
        base.DestroyDropdownList(dropdownList);
    }
    private void ApplyBand(GameObject obj, int offset)
    {
        var owner = GetComponentInParent<Canvas>().rootCanvas;
        foreach (var canvas in obj.GetComponentsInChildren<Canvas>(true))
        {
            canvas.overrideSorting = true;
            canvas.sortingLayerID = owner.sortingLayerID;
            canvas.sortingOrder = owner.sortingOrder + offset;
            canvas.worldCamera = owner.worldCamera;
            canvas.targetDisplay = owner.targetDisplay;
        }
    }
}
