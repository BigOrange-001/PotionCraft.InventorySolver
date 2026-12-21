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
        layout.preferredWidth = width;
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

    public Image Surface(RectTransform rect, Sprite? sprite, Color color)
    {
        var image = rect.gameObject.GetComponent<Image>() ?? rect.gameObject.AddComponent<Image>();
        RuntimeSkin.ApplySurface(image, sprite, color);
        image.raycastTarget = true;
        return image;
    }

    public Image ParchmentFrame(RectTransform target, float edgeThickness = 11, bool withScratches = true, Color? paperTint = null)
    {
        var bg = target.gameObject.GetComponent<Image>() ?? target.gameObject.AddComponent<Image>();
        bg.raycastTarget = true;
        if (!_skin.HasParchmentFrame)
        {
            RuntimeSkin.ApplySurface(bg, _skin.Panel, paperTint ?? RuntimeSkin.Paper);
            return bg;
        }
        RuntimeSkin.ApplyTiledOrSliced(bg, _skin.PaperSeamless, paperTint ?? RuntimeSkin.Paper, tiled: true, spriteTint: paperTint ?? Color.white);

        var chrome = Rect("ParchmentChrome", target);
        Stretch(chrome);
        chrome.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;

        void Edge(string name, Sprite? sprite, Vector2 anchorMin, Vector2 anchorMax, Vector2 offsetMin, Vector2 offsetMax, bool tiled)
        {
            if (sprite == null) return;
            var r = Rect(name, chrome);
            r.anchorMin = anchorMin; r.anchorMax = anchorMax;
            r.offsetMin = offsetMin; r.offsetMax = offsetMax;
            var img = r.gameObject.AddComponent<Image>();
            img.raycastTarget = false;
            RuntimeSkin.ApplyTiledOrSliced(img, sprite, Color.white, tiled);
        }

        void Corner(string name, Sprite? sprite, Vector2 anchor, Vector2 pivot)
        {
            if (sprite == null) return;
            var r = Rect(name, chrome);
            r.anchorMin = anchor; r.anchorMax = anchor; r.pivot = pivot;
            r.anchoredPosition = Vector2.zero;
            r.sizeDelta = new Vector2(edgeThickness, edgeThickness);
            var img = r.gameObject.AddComponent<Image>();
            img.sprite = sprite; img.preserveAspect = true; img.raycastTarget = false;
        }

        var c = edgeThickness * 0.72f;
        Edge("EdgeTop", _skin.EdgeTop, new Vector2(0, 1), Vector2.one, new Vector2(c, -edgeThickness), new Vector2(-c, 0), true);
        Edge("EdgeBottom", _skin.EdgeBottom, Vector2.zero, new Vector2(1, 0), new Vector2(c, 0), new Vector2(-c, edgeThickness), true);
        Edge("EdgeLeft", _skin.EdgeLeft, Vector2.zero, new Vector2(0, 1), new Vector2(0, c), new Vector2(edgeThickness, -c), true);
        Edge("EdgeRight", _skin.EdgeRight, new Vector2(1, 0), Vector2.one, new Vector2(-edgeThickness, c), new Vector2(0, -c), true);

        Corner("CornerTL", _skin.CornerTopLeft, new Vector2(0, 1), new Vector2(0, 1));
        Corner("CornerTR", _skin.CornerTopRight, Vector2.one, Vector2.one);
        Corner("CornerBR", _skin.CornerBottomRight, new Vector2(1, 0), new Vector2(1, 0));
        Corner("CornerBL", _skin.CornerBottomLeft, Vector2.zero, Vector2.zero);

        if (withScratches && _skin.Scratches != null)
        {
            var sc = Rect("Scratches", chrome);
            Stretch(sc, 3);
            var img = sc.gameObject.AddComponent<Image>();
            img.raycastTarget = false;
            RuntimeSkin.ApplyTiledOrSliced(img, _skin.Scratches, Color.white, tiled: true, spriteTint: new Color(1, 1, 1, 0.2f));
        }

        return bg;
    }

    public Image PlateSurface(RectTransform target, Color tint, bool raycast = false)
    {
        var bg = target.gameObject.GetComponent<Image>() ?? target.gameObject.AddComponent<Image>();
        bg.raycastTarget = raycast;
        if (!_skin.HasPlate)
        {
            RuntimeSkin.ApplySurface(bg, null, tint);
            bg.raycastTarget = raycast;
            return bg;
        }
        bg.sprite = null;
        bg.color = new Color(1, 1, 1, 0);

        var plate = Rect("Plate", target);
        Stretch(plate);
        plate.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;

        var capWidth = 9f;
        var left = Rect("Left", plate);
        left.anchorMin = Vector2.zero; left.anchorMax = new Vector2(0, 1); left.pivot = new Vector2(0, 0.5f);
        left.offsetMin = Vector2.zero; left.offsetMax = new Vector2(capWidth, 0);
        var leftImg = left.gameObject.AddComponent<Image>();
        leftImg.sprite = _skin.PlateLeft; leftImg.color = tint; leftImg.raycastTarget = false;

        var right = Rect("Right", plate);
        right.anchorMin = new Vector2(1, 0); right.anchorMax = Vector2.one; right.pivot = new Vector2(1, 0.5f);
        right.offsetMin = new Vector2(-capWidth, 0); right.offsetMax = Vector2.zero;
        var rightImg = right.gameObject.AddComponent<Image>();
        rightImg.sprite = _skin.PlateRight; rightImg.color = tint; rightImg.raycastTarget = false;

        var middle = Rect("Middle", plate);
        middle.anchorMin = Vector2.zero; middle.anchorMax = Vector2.one;
        middle.offsetMin = new Vector2(capWidth - 0.5f, 0); middle.offsetMax = new Vector2(-capWidth + 0.5f, 0);
        var midImg = middle.gameObject.AddComponent<Image>();
        midImg.color = tint; midImg.raycastTarget = false;
        RuntimeSkin.ApplyTiledOrSliced(midImg, _skin.PlateMiddle, tint, tiled: true, spriteTint: tint);

        return bg;
    }

    public RectTransform Hairline(RectTransform parent, bool vertical, float offset = 0)
    {
        var rect = Rect(vertical ? "VerticalDivider" : "HorizontalDivider", parent);
        rect.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        var img = rect.gameObject.AddComponent<Image>();
        img.raycastTarget = false;
        if (vertical)
        {
            rect.anchorMin = new Vector2(offset, 0.04f); rect.anchorMax = new Vector2(offset, 0.96f);
            rect.pivot = new Vector2(0.5f, 0.5f); rect.sizeDelta = new Vector2(2, 0);
            img.color = new Color(RuntimeSkin.Ink.r, RuntimeSkin.Ink.g, RuntimeSkin.Ink.b, 0.22f);
        }
        else
        {
            rect.anchorMin = new Vector2(0.01f, 0); rect.anchorMax = new Vector2(0.99f, 0);
            rect.pivot = new Vector2(0.5f, 0.5f); rect.anchoredPosition = new Vector2(0, offset);
            rect.sizeDelta = new Vector2(0, _skin.Divider != null ? 5 : 1.5f);
            if (_skin.Divider != null)
                RuntimeSkin.ApplyTiledOrSliced(img, _skin.Divider, Color.white, tiled: false, spriteTint: new Color(1, 1, 1, 0.72f));
            else
                img.color = new Color(RuntimeSkin.Ink.r, RuntimeSkin.Ink.g, RuntimeSkin.Ink.b, 0.28f);
        }
        return rect;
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
        toggle.navigation = new Navigation { mode = Navigation.Mode.None };

        if (_skin.HasCheckbox)
        {
            var bg = box.gameObject.AddComponent<Image>();
            bg.sprite = _skin.CheckboxSlot ?? _skin.CheckboxIdle;
            bg.preserveAspect = true;
            bg.color = Color.white;
            bg.raycastTarget = true;

            if (_skin.CheckboxSlot != null && _skin.CheckboxIdle != null)
            {
                var frame = Rect("Frame", box);
                Stretch(frame, 1);
                var frameImg = frame.gameObject.AddComponent<Image>();
                frameImg.sprite = _skin.CheckboxIdle;
                frameImg.preserveAspect = true;
                frameImg.raycastTarget = false;
                toggle.targetGraphic = frameImg;
            }
            else toggle.targetGraphic = bg;

            var check = Rect("Check", box);
            Stretch(check, 2);
            var checkImg = check.gameObject.AddComponent<Image>();
            checkImg.sprite = _skin.CheckboxTicked ?? _skin.FilledTick;
            checkImg.preserveAspect = true;
            checkImg.raycastTarget = false;
            toggle.graphic = checkImg;
        }
        else
        {
            var background = Surface(box, null, RuntimeSkin.Paper);
            var check = Rect("Check", box); Stretch(check, 5);
            var checkImage = check.gameObject.AddComponent<Image>(); checkImage.color = RuntimeSkin.Ink; checkImage.raycastTarget = false;
            toggle.targetGraphic = background; toggle.graphic = checkImage;
        }

        toggle.SetIsOnWithoutNotify(false);
        toggle.onValueChanged.AddListener(done => changed(done));
        return toggle;
    }

    public Button Button(Transform parent, string name, string title, Action action, float width = -1, float height = 32, float fontSize = 15)
    {
        var rect = Rect(name, parent);
        Size(rect, height, width, flexibleWidth: width < 0 ? 1 : 0);
        var image = Surface(rect, _skin.Button, RuntimeSkin.Inset);
        var button = rect.gameObject.AddComponent<Button>();
        Style(button, image, _skin.Button, _skin.ButtonHover);
        button.onClick.AddListener(() => action());
        var label = Label(rect, "Label", title, fontSize);
        label.alignment = TextAlignmentOptions.Center;
        FitText(label, 10, fontSize, false);
        Stretch(label.rectTransform, 3);
        return button;
    }

    public Button PrimaryButton(Transform parent, string name, string title, Action action, float width = -1, float height = 34, float fontSize = 15)
    {
        var rect = Rect(name, parent);
        Size(rect, height, width, flexibleWidth: width < 0 ? 1 : 0);
        var idle = _skin.PrimaryButton ?? _skin.Button;
        var hover = _skin.PrimaryButtonHover ?? _skin.ButtonHover;
        var image = Surface(rect, idle, new Color32(204, 165, 96, 255));
        var button = rect.gameObject.AddComponent<Button>();
        Style(button, image, idle, hover);
        button.onClick.AddListener(() => action());

        if (_skin.PrimaryLineLeft != null && _skin.PrimaryLineRight != null)
        {
            void Ornament(string childName, Sprite sprite, Vector2 anchor, Vector2 pivot, Vector2 pos)
            {
                var r = Rect(childName, rect);
                r.anchorMin = anchor; r.anchorMax = anchor; r.pivot = pivot;
                r.anchoredPosition = pos; r.sizeDelta = new Vector2(10, height * 0.48f);
                var img = r.gameObject.AddComponent<Image>();
                img.sprite = sprite; img.preserveAspect = true; img.raycastTarget = false;
            }
            Ornament("LineL", _skin.PrimaryLineLeft, new Vector2(0, 0.5f), new Vector2(0, 0.5f), new Vector2(4, 0));
            Ornament("LineR", _skin.PrimaryLineRight, new Vector2(1, 0.5f), new Vector2(1, 0.5f), new Vector2(-4, 0));
        }

        var label = Label(rect, "Label", title, fontSize, fontOverride: _skin.TitleFont);
        label.alignment = TextAlignmentOptions.Center;
        FitText(label, 11, fontSize, false);
        Stretch(label.rectTransform, 4);
        return button;
    }

    public Button IconButton(Transform parent, string name, Sprite? idle, Sprite? hover, string fallbackGlyph, Action action, float width = 28, float height = 28)
    {
        var rect = Rect(name, parent);
        Size(rect, height, width);
        var button = rect.gameObject.AddComponent<Button>();
        if (idle != null)
        {
            var img = rect.gameObject.AddComponent<Image>();
            img.sprite = idle; img.preserveAspect = true; img.raycastTarget = true;
            Style(button, img, idle, hover);
        }
        else
        {
            var img = Surface(rect, _skin.Button, RuntimeSkin.Inset);
            Style(button, img, _skin.Button, _skin.ButtonHover);
            var label = Label(rect, "Label", fallbackGlyph, 16);
            label.alignment = TextAlignmentOptions.Center;
            Stretch(label.rectTransform, 2);
        }
        button.onClick.AddListener(() => action());
        return button;
    }

    public void GrindBar(Transform parent, float height, out RectTransform targetFill, out RectTransform liveFill)
    {
        var track = Rect("GrindBar", parent);
        Size(track, height);
        var bg = track.gameObject.AddComponent<Image>();
        bg.raycastTarget = false;
        if (_skin.HasGrindBar)
            RuntimeSkin.ApplyTiledOrSliced(bg, _skin.BarEmpty, RuntimeSkin.Paper, tiled: false);
        else
            RuntimeSkin.ApplySurface(bg, null, RuntimeSkin.Paper);

        var fill = Rect("Fill", track);
        fill.anchorMin = Vector2.zero; fill.anchorMax = new Vector2(0, 1);
        fill.offsetMin = new Vector2(1, 1); fill.offsetMax = new Vector2(-1, -1);
        var fillImg = fill.gameObject.AddComponent<Image>();
        fillImg.raycastTarget = false;
        if (_skin.BarFilledLeft != null)
            RuntimeSkin.ApplyTiledOrSliced(fillImg, _skin.BarFilledLeft, RuntimeSkin.GoldAccent, tiled: false, spriteTint: new Color32(198, 148, 72, 235));
        else
            fillImg.color = RuntimeSkin.Muted;

        var live = Rect("LiveGrind", track);
        live.anchorMin = Vector2.zero; live.anchorMax = new Vector2(0, 1);
        live.offsetMin = new Vector2(1, 1); live.offsetMax = new Vector2(-1, -1);
        // The live layer is a thin cursor rather than another opaque filled bar.
        live.offsetMin = new Vector2(0, 1); live.offsetMax = new Vector2(0, -1);
        var liveImg = live.gameObject.AddComponent<Image>();
        liveImg.raycastTarget = false;
        if (_skin.BarFilledLeft != null)
            RuntimeSkin.ApplyTiledOrSliced(liveImg, _skin.BarFilledLeft, RuntimeSkin.Success, tiled: false, spriteTint: new Color32(78, 134, 62, 240));
        else
            liveImg.color = RuntimeSkin.Success;

        if (_skin.BarForeground != null)
        {
            var fg = Rect("Foreground", track);
            Stretch(fg);
            var fgImg = fg.gameObject.AddComponent<Image>();
            fgImg.raycastTarget = false;
            RuntimeSkin.ApplyTiledOrSliced(fgImg, _skin.BarForeground, Color.white, tiled: false);
        }
        if (_skin.BarScratches != null)
        {
            var sc = Rect("Scratches", track);
            Stretch(sc);
            var scImg = sc.gameObject.AddComponent<Image>();
            scImg.raycastTarget = false;
            RuntimeSkin.ApplyTiledOrSliced(scImg, _skin.BarScratches, Color.white, tiled: false, spriteTint: new Color(1, 1, 1, 0.45f));
        }

        targetFill = fill;
        liveFill = live;
    }

    public void Style(Selectable selectable, Image image, Sprite? idle = null, Sprite? hover = null)
    {
        selectable.targetGraphic = image;
        selectable.navigation = new Navigation { mode = Navigation.Mode.None };
        if (idle != null && hover != null)
        {
            selectable.transition = Selectable.Transition.SpriteSwap;
            selectable.spriteState = new SpriteState { highlightedSprite = hover, pressedSprite = hover };
        }
        else
        {
            selectable.transition = Selectable.Transition.ColorTint;
            selectable.colors = new ColorBlock
            {
                normalColor = Color.white,
                highlightedColor = new Color(1, 0.95f, 0.82f),
                pressedColor = new Color(0.84f, 0.75f, 0.56f),
                selectedColor = Color.white,
                disabledColor = new Color(0.78f, 0.75f, 0.68f, 0.65f),
                colorMultiplier = 1,
                fadeDuration = 0.08f
            };
        }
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
        var image = PlateSurface(root, new Color32(236, 217, 174, 255), raycast: true);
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
        if (_skin.DropdownArrow != null)
        {
            var arrowImage = arrow.gameObject.AddComponent<Image>();
            arrowImage.sprite = _skin.DropdownArrow; arrowImage.preserveAspect = true; arrowImage.raycastTarget = false;
        }
        else if (_skin.Font.HasCharacter('v'))
        {
            var glyph = Label(arrow, "VerifiedGlyph", "v", 16); Stretch(glyph.rectTransform);
            glyph.alignment = TextAlignmentOptions.Center; glyph.enableWordWrapping = false;
        }
        else
        {
            // A glyph-free final fallback: two small UGUI strokes, no texture or font dependency.
            for (var i = 0; i < 2; i++)
            {
                var stroke = Rect("Stroke", arrow); stroke.sizeDelta = new Vector2(7, 2);
                stroke.anchoredPosition = new Vector2(i == 0 ? -2.4f : 2.4f, 0);
                stroke.localRotation = Quaternion.Euler(0, 0, i == 0 ? -45 : 45);
                var line = stroke.gameObject.AddComponent<Image>(); line.color = RuntimeSkin.Ink; line.raycastTarget = false;
            }
        }

        var template = Rect("Template", root);
        template.anchorMin = Vector2.zero; template.anchorMax = new Vector2(1, 0);
        template.pivot = new Vector2(0.5f, 1); template.anchoredPosition = new Vector2(0, -3);
        template.sizeDelta = new Vector2(0, 252);
        ParchmentFrame(template, 10, true);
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
        var itemBg = item.gameObject.AddComponent<Image>(); itemBg.color = RuntimeSkin.Paper;
        var toggle = item.gameObject.AddComponent<Toggle>(); Style(toggle, itemBg); toggle.transition = Selectable.Transition.None;
        var border = item.gameObject.AddComponent<Outline>(); border.effectDistance = new Vector2(1, -1); border.enabled = false;
        var stripe = Rect("SelectedStripe", item);
        stripe.anchorMin = new Vector2(0, 0); stripe.anchorMax = new Vector2(0, 1);
        stripe.pivot = new Vector2(0, 0.5f); stripe.offsetMin = new Vector2(0, 3); stripe.offsetMax = new Vector2(4, -3);
        var stripeImage = stripe.gameObject.AddComponent<Image>(); stripeImage.color = new Color32(151, 89, 29, 255);
        stripeImage.raycastTarget = false; stripeImage.enabled = false;
        var check = Rect("Checkmark", item);
        check.anchorMin = new Vector2(0, 0.5f); check.anchorMax = check.anchorMin;
        check.anchoredPosition = new Vector2(12, 0); check.sizeDelta = new Vector2(12, 12);
        var checkImage = check.gameObject.AddComponent<Image>();
        if (_skin.FilledTick != null || _skin.CheckboxTicked != null)
        {
            checkImage.sprite = _skin.FilledTick ?? _skin.CheckboxTicked;
            checkImage.preserveAspect = true;
            checkImage.color = RuntimeSkin.Ink;
        }
        else checkImage.color = RuntimeSkin.Ink;
        checkImage.raycastTarget = false;
        toggle.graphic = checkImage;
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
