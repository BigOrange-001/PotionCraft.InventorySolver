using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

internal sealed class TileInput : Button
{
    internal Action? Secondary;
    internal Action<bool>? Hover;

    public override void OnPointerClick(PointerEventData data)
    {
        if (data.button == PointerEventData.InputButton.Right && IsActive() && IsInteractable())
            Secondary?.Invoke();
        else base.OnPointerClick(data);
    }

    public override void OnPointerEnter(PointerEventData data)
    {
        base.OnPointerEnter(data);
        Hover?.Invoke(true);
    }

    public override void OnPointerExit(PointerEventData data)
    {
        base.OnPointerExit(data);
        Hover?.Invoke(false);
    }
}

// Native sprites are shared with the game. Tint the Image, never its sprite or material.
internal sealed class WorkbenchTile
{
    internal readonly TileInput Input;
    private readonly SolverChrome _frame;
    private readonly Image _icon;
    private readonly TMP_Text _fallback, _badge;
    private readonly Image _badgeBackground;
    internal string Hint = "";

    internal WorkbenchTile(UguiControls ui, Transform parent, string key, float size, Action click,
        Action? secondary = null, bool material = false)
    {
        var box = UguiControls.Rect(key, parent);
        UguiControls.Size(box, size, size);
        _frame = SolverChrome.Draw(box, SolverChrome.Face.Field);
        Input = box.gameObject.AddComponent<TileInput>();
        Input.targetGraphic = _frame;
        Input.navigation = new Navigation { mode = Navigation.Mode.None };
        Input.onClick.AddListener(() => click());
        Input.Secondary = secondary;
        var graphic = UguiControls.Rect("Sprite", box);
        UguiControls.Stretch(graphic, material ? 1 : size * .13f);
        _icon = graphic.gameObject.AddComponent<Image>();
        _icon.preserveAspect = true;
        _icon.raycastTarget = false;
        _fallback = ui.Label(box, "Fallback", "", 12);
        UguiControls.Stretch(_fallback.rectTransform, 2);
        UguiControls.FitText(_fallback, 9, 12);
        _fallback.alignment = TextAlignmentOptions.Center;
        var corner = UguiControls.Rect("Badge", box);
        corner.anchorMin = corner.anchorMax = corner.pivot = Vector2.right;
        corner.sizeDelta = new Vector2(material ? 23 : 21, material ? 14 : 19);
        corner.anchoredPosition = new Vector2(-1, 1);
        _badgeBackground = UguiControls.Surface(corner, RuntimeSkin.Success);
        _badge = ui.Label(corner, "Text", "", material ? 12 : 14);
        UguiControls.Stretch(_badge.rectTransform);
        UguiControls.FitText(_badge, 9, material ? 12 : 14, false);
        _badge.alignment = TextAlignmentOptions.Center;
    }

    internal void Paint(Sprite? sprite, string fallback, bool bright, bool highlight, string badge = "",
        bool banned = false, bool required = false)
    {
        _icon.sprite = sprite;
        _icon.enabled = sprite != null;
        _icon.color = bright ? Color.white : new Color(.57f, .54f, .48f, .32f);
        _fallback.text = sprite == null ? fallback : "";
        _fallback.color = bright ? RuntimeSkin.Ink : RuntimeSkin.Muted;
        _frame.Style = highlight ? SolverChrome.Face.Selected : bright ? SolverChrome.Face.Button : SolverChrome.Face.Field;
        _frame.color = banned ? new Color32(233, 174, 153, 255) : required ? new Color32(255, 215, 123, 255)
            : bright ? Color.white : new Color32(201, 197, 183, 255);
        _badge.text = badge;
        _badgeBackground.enabled = badge.Length > 0;
        _badgeBackground.color = banned ? RuntimeSkin.Danger : required ? new Color32(131, 82, 18, 255) :
            highlight ? RuntimeSkin.Success : RuntimeSkin.Background;
        _badge.color = banned || required || highlight ? RuntimeSkin.Background : RuntimeSkin.Ink;
    }
}
