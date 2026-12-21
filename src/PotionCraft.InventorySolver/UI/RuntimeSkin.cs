using System;
using System.Linq;
using TMPro;
using UnityEngine;
using PotionCraftInventorySolver.Core.Presentation;

namespace PotionCraftInventorySolver.UI;

internal sealed class RuntimeSkin
{
    public static readonly Color Ink = new Color32(84, 57, 32, 255);
    public static readonly Color Background = new Color32(252, 241, 215, 255);
    public static readonly Color Inset = new Color32(243, 227, 193, 255);
    public static readonly Color CardActive = new Color32(214, 227, 197, 255);
    public static readonly Color CardIdle = new Color32(244, 229, 200, 255);
    public static readonly Color CardDone = new Color32(232, 223, 200, 255);
    public static readonly Color Muted = new Color32(128, 100, 69, 255);
    public static readonly Color Danger = new Color32(155, 59, 42, 255);
    public static readonly Color Success = new Color32(34, 93, 78, 255);
    public static readonly Color GoldAccent = new Color32(146, 85, 27, 255);
    public static readonly Color PourAccent = new Color32(42, 102, 128, 255);
    public static readonly Color MagicAccent = new Color32(115, 70, 128, 255);
    public static readonly Color Line = new Color32(190, 152, 97, 255);

    private RuntimeSkin(TMP_FontAsset font, TMP_FontAsset titleFont, Sprite? water, Sprite? oil,
        Sprite? wine, Sprite? sun, Sprite? moon)
    {
        Font = font; TitleFont = titleFont;
        BaseWaterDecor = water; BaseOilDecor = oil; BaseWineDecor = wine;
        SunSaltIcon = sun; MoonSaltIcon = moon;
    }

    public TMP_FontAsset Font { get; }
    public TMP_FontAsset TitleFont { get; }
    public TMP_FontAsset NumberFont => TitleFont;
    public Sprite? BaseWaterDecor { get; }
    public Sprite? BaseOilDecor { get; }
    public Sprite? BaseWineDecor { get; }
    public Sprite? SunSaltIcon { get; }
    public Sprite? MoonSaltIcon { get; }
    public string Description => "solver HUD, font=" + Font.name + "/" + TitleFont.name;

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

        return new RuntimeSkin(font, titleFont,
            Find("PotionBase Water Tooltip Decor"), Find("PotionBase Oil Tooltip Decor"), Find("PotionBase Wine Tooltip Decor"),
            Find("Sun Salt Tooltip Icon"), Find("Moon Salt Tooltip Icon"));
    }
}
