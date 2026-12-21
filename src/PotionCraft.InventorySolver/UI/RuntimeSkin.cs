using System;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using PotionCraftInventorySolver.Core.Presentation;

namespace PotionCraftInventorySolver.UI;

internal sealed class RuntimeSkin
{
    public static readonly Color Ink = new Color32(62, 41, 26, 255);
    public static readonly Color Paper = new Color32(232, 211, 166, 255);
    public static readonly Color Inset = new Color32(211, 185, 137, 255);
    public static readonly Color CardActive = new Color32(241, 224, 182, 240);
    public static readonly Color CardIdle = new Color32(223, 199, 152, 220);
    public static readonly Color CardDone = new Color32(207, 184, 141, 175);
    public static readonly Color Muted = new Color32(114, 89, 57, 255);
    public static readonly Color Danger = new Color32(146, 48, 34, 255);
    public static readonly Color Success = new Color32(58, 98, 45, 255);
    public static readonly Color GoldAccent = new Color32(178, 128, 42, 255);
    public static readonly Color PourAccent = new Color32(46, 82, 114, 255);
    public static readonly Color MagicAccent = new Color32(112, 56, 122, 255);

    private RuntimeSkin(
        TMP_FontAsset font, TMP_FontAsset titleFont, TMP_FontAsset numberFont,
        Sprite? paperSeamless, Sprite? panel,
        Sprite? cornerTopLeft, Sprite? cornerTopRight, Sprite? cornerBottomRight, Sprite? cornerBottomLeft,
        Sprite? edgeTop, Sprite? edgeBottom, Sprite? edgeLeft, Sprite? edgeRight,
        Sprite? edgeTopOrnament, Sprite? edgeBottomOrnament, Sprite? scratches,
        Sprite? divider,
        Sprite? primaryButton, Sprite? primaryButtonHover, Sprite? primaryLineLeft, Sprite? primaryLineRight,
        Sprite? button, Sprite? buttonHover,
        Sprite? closeIdle, Sprite? closeHover, Sprite? minimizeIdle, Sprite? minimizeHover,
        Sprite? checkboxSlot, Sprite? checkboxIdle, Sprite? checkboxTicked, Sprite? checkboxLocked, Sprite? filledTick,
        Sprite? plateLeft, Sprite? plateMiddle, Sprite? plateRight,
        Sprite? barEmpty, Sprite? barFilledLeft, Sprite? barForeground, Sprite? barScratches,
        Sprite? baseWaterDecor, Sprite? baseOilDecor, Sprite? baseWineDecor,
        Sprite? sunSaltIcon, Sprite? moonSaltIcon,
        Sprite? bookmark, Sprite? dropdownArrow)
    {
        Font = font; TitleFont = titleFont; NumberFont = numberFont;
        PaperSeamless = paperSeamless; Panel = panel;
        CornerTopLeft = cornerTopLeft; CornerTopRight = cornerTopRight;
        CornerBottomRight = cornerBottomRight; CornerBottomLeft = cornerBottomLeft;
        EdgeTop = edgeTop; EdgeBottom = edgeBottom; EdgeLeft = edgeLeft; EdgeRight = edgeRight;
        EdgeTopOrnament = edgeTopOrnament; EdgeBottomOrnament = edgeBottomOrnament; Scratches = scratches;
        Divider = divider;
        PrimaryButton = primaryButton; PrimaryButtonHover = primaryButtonHover;
        PrimaryLineLeft = primaryLineLeft; PrimaryLineRight = primaryLineRight;
        Button = button; ButtonHover = buttonHover;
        CloseIdle = closeIdle; CloseHover = closeHover;
        MinimizeIdle = minimizeIdle; MinimizeHover = minimizeHover;
        CheckboxSlot = checkboxSlot; CheckboxIdle = checkboxIdle;
        CheckboxTicked = checkboxTicked; CheckboxLocked = checkboxLocked; FilledTick = filledTick;
        PlateLeft = plateLeft; PlateMiddle = plateMiddle; PlateRight = plateRight;
        BarEmpty = barEmpty; BarFilledLeft = barFilledLeft;
        BarForeground = barForeground; BarScratches = barScratches;
        BaseWaterDecor = baseWaterDecor; BaseOilDecor = baseOilDecor; BaseWineDecor = baseWineDecor;
        SunSaltIcon = sunSaltIcon; MoonSaltIcon = moonSaltIcon;
        Bookmark = bookmark; DropdownArrow = dropdownArrow;
    }

    public TMP_FontAsset Font { get; }
    public TMP_FontAsset TitleFont { get; }
    public TMP_FontAsset NumberFont { get; }

    public Sprite? PaperSeamless { get; }
    public Sprite? Panel { get; }
    public Sprite? CornerTopLeft { get; }
    public Sprite? CornerTopRight { get; }
    public Sprite? CornerBottomRight { get; }
    public Sprite? CornerBottomLeft { get; }
    public Sprite? EdgeTop { get; }
    public Sprite? EdgeBottom { get; }
    public Sprite? EdgeLeft { get; }
    public Sprite? EdgeRight { get; }
    public Sprite? EdgeTopOrnament { get; }
    public Sprite? EdgeBottomOrnament { get; }
    public Sprite? Scratches { get; }
    public Sprite? Divider { get; }

    public Sprite? PrimaryButton { get; }
    public Sprite? PrimaryButtonHover { get; }
    public Sprite? PrimaryLineLeft { get; }
    public Sprite? PrimaryLineRight { get; }
    public Sprite? Button { get; }
    public Sprite? ButtonHover { get; }
    public Sprite? CloseIdle { get; }
    public Sprite? CloseHover { get; }
    public Sprite? MinimizeIdle { get; }
    public Sprite? MinimizeHover { get; }

    public Sprite? CheckboxSlot { get; }
    public Sprite? CheckboxIdle { get; }
    public Sprite? CheckboxTicked { get; }
    public Sprite? CheckboxLocked { get; }
    public Sprite? FilledTick { get; }

    public Sprite? PlateLeft { get; }
    public Sprite? PlateMiddle { get; }
    public Sprite? PlateRight { get; }

    public Sprite? BarEmpty { get; }
    public Sprite? BarFilledLeft { get; }
    public Sprite? BarForeground { get; }
    public Sprite? BarScratches { get; }

    public Sprite? BaseWaterDecor { get; }
    public Sprite? BaseOilDecor { get; }
    public Sprite? BaseWineDecor { get; }
    public Sprite? SunSaltIcon { get; }
    public Sprite? MoonSaltIcon { get; }

    public Sprite? Bookmark { get; }
    public Sprite? DropdownArrow { get; }

    public bool HasParchmentFrame => PaperSeamless != null && CornerTopLeft != null && EdgeTop != null;
    public bool HasPlate => PlateLeft != null && PlateMiddle != null && PlateRight != null;
    public bool HasCheckbox => CheckboxIdle != null && (CheckboxTicked != null || FilledTick != null);
    public bool HasGrindBar => BarEmpty != null && BarForeground != null;

    public string Description =>
        "font=" + Font.name + "/" + TitleFont.name + "/" + NumberFont.name +
        "; frame=" + (HasParchmentFrame ? "TooltipSeamless" : Panel != null ? Panel.name : "fallback") +
        "; plate=" + (HasPlate ? "3part" : "none") +
        "; checkbox=" + (HasCheckbox ? "FollowButton" : "fallback");

    internal static bool IsSafeUiFont(TMP_FontAsset? font)
    {
        if (font == null || font.material == null || font.material.shader == null)
            return false;
        if (font.name.IndexOf("Vollkorn", StringComparison.OrdinalIgnoreCase) >= 0)
            return false;
        var hasCullMode = font.material.HasProperty("_CullMode");
        var verifiedFallback = string.Equals(font.name, "NotoSerifSC-Bold SDF", StringComparison.Ordinal) ||
            string.Equals(font.name, "NotoSerifSC-Black SDF", StringComparison.Ordinal);
        // The user-approved exception is restricted to the verified native Chinese fonts.
        // GuardedTextMeshProUGUI suppresses unsupported writes, including fallback submeshes.
        return FontMaterialPolicy.CanUseUiFont(true, true, font.atlasTexture != null,
            font.material.HasProperty("_Stencil"), font.material.HasProperty("_ClipRect"), hasCullMode, verifiedFallback);
    }

    internal static TMP_FontAsset RequireSafeFont(TMP_FontAsset? preferred, TMP_FontAsset fallback) =>
        IsSafeUiFont(preferred) ? preferred! : IsSafeUiFont(fallback) ? fallback :
        throw new InvalidOperationException("No compatible native UGUI font is ready.");

    public static RuntimeSkin? TryResolve()
    {
        var loadedFonts = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();

        TMP_FontAsset? FindFont(params string[] names)
        {
            foreach (var name in names)
            {
                var f = loadedFonts.FirstOrDefault(x => x != null && string.Equals(x.name, name, StringComparison.Ordinal))
                    ?? Resources.Load<TMP_FontAsset>("PrimaryFonts/" + name);
                if (IsSafeUiFont(f)) return f;
            }
            return null;
        }

        var font = FindFont("NotoSerifSC-Bold SDF", "NotoSerifSC-Black SDF")
            ?? Resources.FindObjectsOfTypeAll<TMP_Text>().Select(t => t != null ? t.font : null).FirstOrDefault(IsSafeUiFont)
            ?? (IsSafeUiFont(TMP_Settings.defaultFontAsset) ? TMP_Settings.defaultFontAsset : null);
        if (font == null) return null; // Wait for a valid native font; never build broken TMP components.

        var titleFont = FindFont("NotoSerifSC-Black SDF", "NotoSerifSC-Bold SDF") ?? font;
        var numberFont = titleFont;

        var sprites = Resources.FindObjectsOfTypeAll<Sprite>();
        Sprite? Find(params string[] names)
        {
            foreach (var name in names)
            {
                var sprite = sprites.FirstOrDefault(s => s != null && string.Equals(s.name, name, StringComparison.Ordinal));
                if (sprite != null) return sprite;
            }
            return null;
        }

        var panelFallback = Find("InventoryWindow Background Var1", "Tooltips Background Seamless", "Save & Load CreateWindow Background");
        var paperSeamless = Find("Tooltips Background Seamless", "InventoryWindow Background Var1", "Save & Load CreateWindow Background");
        var buttonIdle = Find("Haggle Back Button Idle", "BuildingMode Panel Button Idle", "RecipeBook Brew1PotionButton Background Idle, Hover");
        var buttonHover = Find("Haggle Back Button Hover", "BuildingMode Panel Button Hover");
        var primaryIdle = Find("Haggle Button Idle", "RecipeBook Brew1PotionButton Background Idle, Hover") ?? buttonIdle;
        var primaryHover = Find("Haggle Button Hover") ?? buttonHover;

        return new RuntimeSkin(
            font, titleFont, numberFont,
            paperSeamless, panelFallback,
            Find("Tooltip Corner 1"), Find("Tooltip Corner 2"), Find("Tooltip Corner 3"), Find("Tooltip Corner 4"),
            Find("Tooltip Filler Top Edge"), Find("Tooltip Filler Bottom Edge"), Find("Tooltip Filler Left Edge"), Find("Tooltip Filler Right Edge"),
            Find("Tooltip Top Edge 4", "Tooltip Top Edge 3", "Tooltip Top Edge 2", "Tooltip Top Edge 1"),
            Find("Tooltip Bottom Edge 4", "Tooltip Bottom Edge 3", "Tooltip Bottom Edge 2", "Tooltip Bottom Edge 1"),
            Find("Tooltip Scratches", "Save & Load CreateWindow Scratches"),
            Find("Tooltip Divider", "MainMenu Subscribe Window Divider"),
            primaryIdle, primaryHover, Find("Haggle Button Line Left"), Find("Haggle Button Line Right"),
            buttonIdle, buttonHover,
            Find("CloseButton Idle", "DebugWindow Button Close Normal"), Find("CloseButton Hover", "DebugWindow Button Close Hover"),
            Find("DebugWindow Button Minimize Normal"), Find("DebugWindow Button Minimize Hover"),
            Find("FollowButton Slot"), Find("FollowButton Checkbox Idle"), Find("FollowButton Checkbox Ticked"),
            Find("FollowButton Checkbox Ticked Locked"), Find("VesselButton FilledTick"),
            Find("Inventory ItemTooltip Plate Left"), Find("Inventory ItemTooltip Plate Middle"), Find("Inventory ItemTooltip Plate Right"),
            Find("Lvl Button Progress Bar Background Empty"), Find("Lvl Button Progress Bar Background Filled Left"),
            Find("Lvl Button Progress Bar Foreground"), Find("Lvl Button Progress Bar Scratches"),
            Find("PotionBase Water Tooltip Decor"), Find("PotionBase Oil Tooltip Decor"), Find("PotionBase Wine Tooltip Decor"),
            Find("Sun Salt Tooltip Icon"), Find("Moon Salt Tooltip Icon"),
            Find("Encyclopedia Button Idle", "LegendaryRecipes Button Idle"), Find("Arrow down"));
    }

    public static void ApplySurface(Image image, Sprite? sprite, Color fallback) =>
        ApplyTiledOrSliced(image, sprite, fallback, tiled: false);

    public static void ApplyTiledOrSliced(Image image, Sprite? sprite, Color fallback, bool tiled, Color? spriteTint = null)
    {
        var validSprite = sprite != null && sprite.texture != null ? sprite : null;
        image.sprite = validSprite;
        image.color = validSprite != null ? (spriteTint ?? Color.white) : fallback;
        if (validSprite != null)
        {
            if (tiled && !(validSprite.packed && validSprite.packingMode == SpritePackingMode.Tight))
                image.type = Image.Type.Tiled;
            else
                image.type = validSprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple;
        }
        else
        {
            image.type = Image.Type.Simple;
            var outline = image.gameObject.GetComponent<Outline>() ?? image.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color(Ink.r, Ink.g, Ink.b, 0.5f);
            outline.effectDistance = new Vector2(1, -1);
            outline.useGraphicAlpha = true;
        }
    }
}
