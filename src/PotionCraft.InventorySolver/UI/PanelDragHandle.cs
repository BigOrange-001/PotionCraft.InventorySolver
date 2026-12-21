using System;
using UnityEngine;
using UnityEngine.EventSystems;

namespace PotionCraftInventorySolver.UI;

public sealed class PanelDragHandle : MonoBehaviour, IBeginDragHandler, IDragHandler, IEndDragHandler
{
    private Canvas _canvas = null!;
    private RectTransform _target = null!;
    private Vector2 _startPointer;
    private Vector2 _startPosition;
    private Action _clamp = null!;
    private Action<Vector2> _save = null!;

    public void Configure(Canvas canvas, RectTransform target, Action clamp, Action<Vector2> save)
    {
        _canvas = canvas; _target = target; _clamp = clamp; _save = save;
    }
    public void OnBeginDrag(PointerEventData data)
    {
        RectTransformUtility.ScreenPointToLocalPointInRectangle((RectTransform)_canvas.transform, data.position, EventCamera, out _startPointer);
        _startPosition = _target.anchoredPosition;
    }
    public void OnDrag(PointerEventData data)
    {
        if (RectTransformUtility.ScreenPointToLocalPointInRectangle((RectTransform)_canvas.transform, data.position, EventCamera, out var pointer))
        {
            _target.anchoredPosition = _startPosition + pointer - _startPointer;
            _clamp();
            data.eligibleForClick = false;
        }
    }
    public void OnEndDrag(PointerEventData data) { _clamp(); _save(_target.anchoredPosition); }
    private Camera? EventCamera => _canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : _canvas.worldCamera;
}
