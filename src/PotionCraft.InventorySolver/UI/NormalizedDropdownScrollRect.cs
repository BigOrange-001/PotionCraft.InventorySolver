using PotionCraftInventorySolver.Core.Presentation;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

public sealed class NormalizedDropdownScrollRect : ScrollRect
{
    public override void OnScroll(PointerEventData eventData)
    {
        if (IsActive() && content != null && viewport != null)
        {
            Canvas.ForceUpdateCanvases();
            var hardware = Mouse.current != null ? Mouse.current.scroll.ReadValue().y : 0;
            var pixels = DropdownWheelPolicy.Pixels(eventData.scrollDelta.y, hardware);
            StopMovement();
            var position = content.anchoredPosition;
            var maximum = Mathf.Max(0, content.rect.height - viewport.rect.height);
            position.y = Mathf.Clamp(position.y - pixels, 0, maximum);
            SetContentAnchoredPosition(position);
        }
        // The wheel belongs to this list. PointerInputGuard also neutralizes game zoom
        // commands while the popup/blocker is open; no hardware or shared action is changed.
        eventData.Use();
    }
}
