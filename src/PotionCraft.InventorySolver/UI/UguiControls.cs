using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using PotionCraftInventorySolver.Core.Presentation;

namespace PotionCraftInventorySolver.UI;

internal sealed class UguiControls
{
    private readonly RuntimeSkin _skin;
    public UguiControls(RuntimeSkin skin) { _skin = skin; }
    public RuntimeSkin Skin => _skin;

    public static RectTransform Rect(string name, Transform parent)
    {
        var obj = new GameObject(name, typeof(RectTransform));
        obj.layer = 5;
        var rect = (RectTransform)obj.transform;
        rect.SetParent(parent, false);
        return rect;
    }

    public static void Stretch(RectTransform rect, float inset = 0)
    {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = new Vector2(inset, inset);
        rect.offsetMax = new Vector2(-inset, -inset);
    }

    public static LayoutElement Size(RectTransform rect, float height = -1, float width = -1, float flexibleHeight = 0, float flexibleWidth = 0)
    {
        var layout = rect.gameObject.GetComponent<LayoutElement>() ?? rect.gameObject.AddComponent<LayoutElement>();
        layout.preferredHeight = height;
        layout.preferredWidth = width < 0 && flexibleWidth > 0 ? 0 : width;
        layout.flexibleHeight = flexibleHeight;
        layout.flexibleWidth = flexibleWidth;
        return layout;
    }

    public static VerticalLayoutGroup Vertical(RectTransform rect, int padding = 0, float spacing = 5)
    {
        var layout = rect.gameObject.AddComponent<VerticalLayoutGroup>();
        layout.padding = new RectOffset(padding, padding, padding, padding);
        layout.spacing = spacing;
        layout.childControlWidth = true; layout.childControlHeight = true;
        layout.childForceExpandWidth = true; layout.childForceExpandHeight = false;
        layout.childAlignment = TextAnchor.UpperLeft;
        return layout;
    }

    public static HorizontalLayoutGroup Horizontal(RectTransform rect, float spacing = 5)
    {
        var layout = rect.gameObject.AddComponent<HorizontalLayoutGroup>();
        layout.spacing = spacing;
        layout.childControlWidth = true; layout.childControlHeight = true;
        layout.childForceExpandWidth = false; layout.childForceExpandHeight = false;
        layout.childAlignment = TextAnchor.MiddleLeft;
        return layout;
    }

    public static RectTransform Row(Transform parent, string name, float height, float gap = 6)
    {
        var row = Rect(name, parent);
        Size(row, height); Horizontal(row, gap);
        return row;
    }

    public static Image Surface(RectTransform rect, Color color, bool hit = false)
    {
        var image = rect.gameObject.AddComponent<Image>();
        image.color = color;
        image.raycastTarget = hit;
        return image;
    }

    public static void Rule(RectTransform parent, float offset = -3)
    {
        var line = Rect("Divider", parent);
        line.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        line.anchorMin = Vector2.zero; line.anchorMax = Vector2.right;
        line.anchoredPosition = new Vector2(0, offset); line.sizeDelta = new Vector2(0, 1);
        Surface(line, RuntimeSkin.Line);
    }

    public TextMeshProUGUI Label(Transform parent, string name, string value, float size = 16, float height = -1, TMP_FontAsset? fontOverride = null)
    {
        var rect = Rect(name, parent);
        rect.gameObject.SetActive(false);
        var text = rect.gameObject.AddComponent<GuardedTextMeshProUGUI>();
        text.BindNativeFont(RuntimeSkin.RequireSafeFont(fontOverride, _skin.Font));
        text.fontSize = size;
        text.color = RuntimeSkin.Ink;
        text.text = value;
        text.richText = false;
        text.enableWordWrapping = true;
        text.overflowMode = TextOverflowModes.Overflow;
        text.alignment = TextAlignmentOptions.MidlineLeft;
        text.raycastTarget = false;
        Size(rect, height);
        rect.gameObject.SetActive(true);
        return text;
    }

    public static void FitText(TMP_Text text, float minimum, float maximum, bool wrap = true)
    {
        text.enableAutoSizing = true; text.fontSizeMin = minimum; text.fontSizeMax = maximum;
        text.enableWordWrapping = wrap; text.overflowMode = TextOverflowModes.Truncate;
    }

    public static string FontSafe(TMP_Text text, string value)
    {
        var font = text.font;
        if (font == null) return value;
        if (value.IndexOf('\u2265') >= 0 && !font.HasCharacter('\u2265')) value = value.Replace("\u2265", ">=");
        if (value.IndexOf('\u2264') >= 0 && !font.HasCharacter('\u2264')) value = value.Replace("\u2264", "<=");
        return value;
    }

    public Toggle Checkbox(Transform parent, string name, Action<bool> changed, float size = 20)
    {
        var box = Rect(name, parent); Size(box, size, size);
        var toggle = box.gameObject.AddComponent<Toggle>();
        Style(toggle, SolverChrome.Draw(box, SolverChrome.Face.Field));
        var check = Rect("Check", box); Stretch(check, 2);
        toggle.graphic = SolverChrome.Draw(check, SolverChrome.Face.Tick, false);
        toggle.SetIsOnWithoutNotify(false);
        toggle.onValueChanged.AddListener(done => changed(done));
        return toggle;
    }

    public static void ClickLabel(TMP_Text label, Toggle toggle)
    {
        label.raycastTarget = true;
        var click = label.gameObject.AddComponent<Button>();
        click.transition = Selectable.Transition.None;
        click.navigation = new Navigation { mode = Navigation.Mode.None };
        click.onClick.AddListener(() => { if (toggle.IsInteractable()) toggle.isOn = !toggle.isOn; });
    }

    public Button Button(Transform parent, string name, string title, Action action, float width = -1,
        float height = 32, float fontSize = 15, bool primary = false)
    {
        var rect = Rect(name, parent);
        Size(rect, height, width, flexibleWidth: width < 0 ? 1 : 0);
        var button = rect.gameObject.AddComponent<Button>();
        Style(button, SolverChrome.Draw(rect, primary ? SolverChrome.Face.Primary : SolverChrome.Face.Button));
        button.onClick.AddListener(() => action());
        var label = Label(rect, "Label", title, fontSize, fontOverride: primary ? _skin.TitleFont : _skin.Font);
        label.alignment = TextAlignmentOptions.Center;
        label.color = primary ? RuntimeSkin.Background : RuntimeSkin.Ink;
        FitText(label, 11, fontSize, false);
        Stretch(label.rectTransform, 3);
        return button;
    }

    public static void Select(Button button, bool selected)
    {
        ((SolverChrome)button.targetGraphic).Style = selected ? SolverChrome.Face.Selected : SolverChrome.Face.Button;
        button.GetComponentInChildren<TMP_Text>(true).color = selected ? RuntimeSkin.Success : RuntimeSkin.Ink;
    }

    public void GrindBar(Transform parent, float height, out RectTransform targetFill, out RectTransform liveFill)
    {
        var track = Rect("GrindBar", parent); Size(track, height);
        Surface(track, new Color32(207, 187, 151, 255));
        targetFill = Rect("Target", track); Stretch(targetFill, 1);
        Surface(targetFill, RuntimeSkin.Success);
        liveFill = Rect("Live", track); Stretch(liveFill);
        liveFill.offsetMin = new Vector2(-1, -1); liveFill.offsetMax = new Vector2(1, 1);
        Surface(liveFill, RuntimeSkin.Danger);
    }

    private static void Style(Selectable control, Graphic graphic)
    {
        control.targetGraphic = graphic;
        control.navigation = new Navigation { mode = Navigation.Mode.None };
        control.transition = Selectable.Transition.ColorTint;
        control.colors = new ColorBlock
        {
            normalColor = Color.white, highlightedColor = new Color(0.91f, 1f, 0.86f),
            pressedColor = new Color(0.81f, 0.84f, 0.72f), selectedColor = Color.white,
            disabledColor = new Color(0.88f, 0.86f, 0.8f, 0.48f), colorMultiplier = 1, fadeDuration = 0.08f
        };
    }

    public RectTransform Scroll(Transform parent, string name, float preferredHeight = -1, float flexibleHeight = 1)
    {
        var root = Rect(name, parent);
        Size(root, preferredHeight, flexibleHeight: flexibleHeight);
        root.gameObject.AddComponent<RectMask2D>();
        var scroll = root.gameObject.AddComponent<ScrollRect>();
        scroll.horizontal = false;
        scroll.vertical = true;
        scroll.movementType = ScrollRect.MovementType.Clamped;
        scroll.scrollSensitivity = 24;
        var viewport = Rect("Viewport", root);
        Stretch(viewport);
        viewport.offsetMin = new Vector2(0, 2); viewport.offsetMax = new Vector2(0, -2);
        var image = viewport.gameObject.AddComponent<Image>();
        image.color = new Color(1, 1, 1, 0);
        image.raycastTarget = true;
        viewport.gameObject.AddComponent<RectMask2D>();
        var content = Rect("Content", viewport);
        content.anchorMin = new Vector2(0, 1); content.anchorMax = Vector2.one;
        content.pivot = new Vector2(0.5f, 1); content.sizeDelta = Vector2.zero;
        Vertical(content, 2, 4);
        content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
        scroll.viewport = viewport; scroll.content = content;
        return content;
    }

    public TMP_Dropdown Dropdown(Transform parent, Action<int> selected)
    {
        var root = Rect("EffectDropdown", parent);
        Size(root, 34);
        var image = SolverChrome.Draw(root, SolverChrome.Face.Field);
        var dropdown = root.gameObject.AddComponent<CursorSafeDropdown>();
        Style(dropdown, image);
        var caption = Label(root, "Caption", "选择当前基底药效", 15);
        Stretch(caption.rectTransform);
        caption.rectTransform.offsetMin = new Vector2(36, 2);
        caption.rectTransform.offsetMax = new Vector2(-24, -2);
        var captionIcon = Rect("Icon", root);
        captionIcon.anchorMin = new Vector2(0, 0.5f); captionIcon.anchorMax = captionIcon.anchorMin;
        captionIcon.pivot = new Vector2(0, 0.5f); captionIcon.anchoredPosition = new Vector2(6, 0); captionIcon.sizeDelta = new Vector2(24, 24);
        dropdown.captionImage = captionIcon.gameObject.AddComponent<Image>();
        dropdown.captionImage.preserveAspect = true; dropdown.captionImage.raycastTarget = false;
        var arrow = Rect("Arrow", root);
        arrow.anchorMin = arrow.anchorMax = new Vector2(1, 0.5f);
        arrow.anchoredPosition = new Vector2(-13, 0); arrow.sizeDelta = new Vector2(12, 9);
        SolverChrome.Draw(arrow, SolverChrome.Face.Arrow, false);

        var template = Rect("Template", root);
        template.anchorMin = Vector2.zero; template.anchorMax = new Vector2(1, 0);
        template.pivot = new Vector2(0.5f, 1); template.anchoredPosition = new Vector2(0, -3);
        template.sizeDelta = new Vector2(0, 252);
        SolverChrome.Draw(template, SolverChrome.Face.Panel);
        var scroll = template.gameObject.AddComponent<NormalizedDropdownScrollRect>();
        scroll.horizontal = false; scroll.movementType = ScrollRect.MovementType.Clamped; scroll.scrollSensitivity = 1;
        var viewport = Rect("Viewport", template); Stretch(viewport, 7);
        viewport.offsetMax = new Vector2(-25, -7);
        viewport.gameObject.AddComponent<RectMask2D>();
        viewport.gameObject.AddComponent<Image>().color = new Color(1, 1, 1, 0);
        var content = Rect("Content", viewport);
        content.anchorMin = new Vector2(0, 1); content.anchorMax = Vector2.one;
        content.pivot = new Vector2(0.5f, 1); content.sizeDelta = new Vector2(0, DropdownWheelPolicy.ItemHeight);
        var item = Rect("Item", content);
        item.anchorMin = new Vector2(0, 0.5f); item.anchorMax = new Vector2(1, 0.5f); item.sizeDelta = new Vector2(0, DropdownWheelPolicy.ItemHeight);
        var itemBg = item.gameObject.AddComponent<Image>(); itemBg.color = RuntimeSkin.Background;
        var toggle = item.gameObject.AddComponent<Toggle>(); Style(toggle, itemBg); toggle.transition = Selectable.Transition.None;
        var border = item.gameObject.AddComponent<Outline>(); border.effectDistance = new Vector2(1, -1); border.enabled = false;
        var stripe = Rect("SelectedStripe", item);
        stripe.anchorMin = new Vector2(0, 0); stripe.anchorMax = new Vector2(0, 1);
        stripe.pivot = new Vector2(0, 0.5f); stripe.offsetMin = new Vector2(0, 3); stripe.offsetMax = new Vector2(4, -3);
        var stripeImage = stripe.gameObject.AddComponent<Image>(); stripeImage.color = RuntimeSkin.Success;
        stripeImage.raycastTarget = false; stripeImage.enabled = false;
        var check = Rect("Checkmark", item);
        check.anchorMin = new Vector2(0, 0.5f); check.anchorMax = check.anchorMin;
        check.anchoredPosition = new Vector2(12, 0); check.sizeDelta = new Vector2(12, 12);
        toggle.graphic = SolverChrome.Draw(check, SolverChrome.Face.Tick, false);
        var icon = Rect("ItemIcon", item);
        icon.anchorMin = new Vector2(0, 0.5f); icon.anchorMax = icon.anchorMin;
        icon.anchoredPosition = new Vector2(34, 0); icon.sizeDelta = new Vector2(22, 22);
        var itemImage = icon.gameObject.AddComponent<Image>(); itemImage.preserveAspect = true; itemImage.raycastTarget = false;
        var itemLabel = Label(item, "ItemLabel", "药效", 15);
        Stretch(itemLabel.rectTransform);
        itemLabel.rectTransform.offsetMin = new Vector2(50, 0); itemLabel.rectTransform.offsetMax = new Vector2(-5, 0);
        scroll.content = content; scroll.viewport = viewport;
        item.gameObject.AddComponent<DropdownItemFeedback>();
        var bar = Rect("Scrollbar", template);
        bar.anchorMin = new Vector2(1, 0); bar.anchorMax = Vector2.one; bar.pivot = new Vector2(1, 0.5f);
        bar.offsetMin = new Vector2(-20, 7); bar.offsetMax = new Vector2(-7, -7);
        var barBackground = bar.gameObject.AddComponent<Image>(); barBackground.color = RuntimeSkin.Inset;
        var sliding = Rect("SlidingArea", bar); Stretch(sliding, 2);
        var handle = Rect("Handle", sliding); Stretch(handle);
        var handleImage = handle.gameObject.AddComponent<Image>(); handleImage.color = RuntimeSkin.Muted;
        var scrollbar = bar.gameObject.AddComponent<Scrollbar>();
        scrollbar.direction = Scrollbar.Direction.BottomToTop; scrollbar.handleRect = handle; scrollbar.targetGraphic = handleImage;
        scrollbar.navigation = new Navigation { mode = Navigation.Mode.None };
        scroll.verticalScrollbar = scrollbar; scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
        dropdown.template = template; dropdown.captionText = caption; dropdown.itemText = itemLabel; dropdown.itemImage = itemImage;
        dropdown.onValueChanged.AddListener(index => selected(index));
        template.gameObject.SetActive(false);
        return dropdown;
    }
}
