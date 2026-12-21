using PotionCraftInventorySolver.Core.Presentation;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

public sealed class DropdownItemFeedback : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
{
    private readonly DropdownRowState _state = new DropdownRowState();
    private Toggle? _toggle;
    private Image? _background, _stripe;
    private TMP_Text? _label;
    private Outline? _outline;

    private void OnEnable()
    {
        _toggle = GetComponent<Toggle>(); _background = GetComponent<Image>(); _outline = GetComponent<Outline>();
        _label = GetComponentInChildren<TMP_Text>(true);
        var stripe = transform.Find("SelectedStripe"); _stripe = stripe != null ? stripe.GetComponent<Image>() : null;
        _state.ResetHover();
        if (_toggle != null)
        {
            // TMP's pointer selection and the actual selected value are different states.
            // This component owns row colours; Selectable must not overwrite them.
            _toggle.transition = Selectable.Transition.None;
            _toggle.onValueChanged.AddListener(SelectionChanged);
            _state.SetSelected(_toggle.isOn);
        }
        Paint();
    }
    private void OnDisable()
    {
        if (_toggle != null) _toggle.onValueChanged.RemoveListener(SelectionChanged);
        ResetHover();
    }
    public void OnPointerEnter(PointerEventData eventData)
    {
        _state.SetHovered(_toggle != null && _toggle.IsInteractable()); Paint();
    }
    public void OnPointerExit(PointerEventData eventData) => ResetHover();
    public void ResetHover() { _state.ResetHover(); Paint(); }
    private void SelectionChanged(bool selected) { _state.SetSelected(selected); Paint(); }
    private void Paint()
    {
        if (_background == null) return;
        var colour = _state.Visual switch
        {
            DropdownRowVisual.Hover => new Color32(247, 204, 119, 255),
            DropdownRowVisual.Selected => new Color32(210, 179, 121, 255),
            DropdownRowVisual.SelectedHover => new Color32(232, 187, 103, 255),
            _ => new Color32(232, 211, 166, 255)
        };
        _background.color = colour;
        _background.canvasRenderer.SetColor(Color.white);
        if (_label != null) _label.color = _state.Hovered ? new Color32(45, 25, 13, 255) : RuntimeSkin.Ink;
        if (_stripe != null) _stripe.enabled = _state.Selected;
        if (_outline != null)
        {
            _outline.enabled = _state.Hovered || _state.Selected;
            _outline.effectColor = new Color32(120, 78, 31, _state.Hovered ? (byte)200 : (byte)125);
        }
    }
}
