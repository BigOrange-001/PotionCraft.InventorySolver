using System.Collections.Generic;
using System.Linq;
using PotionCraftInventorySolver.Core.Presentation;
using TMPro;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PotionCraftInventorySolver.UI;

// Native Noto SDF materials in this game do not declare _CullMode. Retain their
// supported UGUI rendering path, but never call TMP's unconditional culling writes.
public sealed class GuardedTextMeshProUGUI : TextMeshProUGUI
{
    [SerializeField] private TMP_FontAsset? _nativeFont;
    internal void BindNativeFont(TMP_FontAsset nativeFont)
    { _nativeFont = nativeFont; font = nativeFont; }
    protected override void Awake()
    {
        if (_nativeFont != null) font = _nativeFont;
        base.Awake();
    }
    protected override void OnEnable()
    {
        if (_nativeFont != null) font = _nativeFont;
        base.OnEnable();
    }
    private readonly Dictionary<Material, Material> _copies = new Dictionary<Material, Material>();
    private readonly HashSet<Material> _owned = new HashSet<Material>();
    private static bool SupportsCulling(Material? material) => material != null && material.HasProperty("_CullMode");

    protected override void SetCulling()
    {
        if (!SupportsCulling(fontSharedMaterial)) return;
        var submeshes = GetComponentsInChildren<TMP_SubMeshUI>(true);
        if (!FontMaterialPolicy.CanApplyCulling(SupportsCulling(materialForRendering),
            submeshes.Select(mesh => SupportsCulling(mesh.sharedMaterial) && SupportsCulling(mesh.materialForRendering)))) return;

        // TMP writes to shared/rendering materials. Copy supported materials into this
        // component's ownership before delegating, preserving the game's original assets.
        fontSharedMaterial = Own(fontSharedMaterial);
        foreach (var mesh in submeshes) mesh.sharedMaterial = Own(mesh.sharedMaterial);
        base.SetCulling();
    }

    private Material Own(Material source)
    {
        if (_owned.Contains(source)) return source;
        if (_copies.TryGetValue(source, out var copy) && copy != null) return copy;
        copy = new Material(source) { name = source.name + " [InventorySolver UI]", hideFlags = HideFlags.DontSave };
        _copies[source] = copy; _owned.Add(copy); return copy;
    }
    protected override void OnDestroy()
    {
        try { base.OnDestroy(); }
        finally
        {
            foreach (var material in _owned) if (material != null) Object.Destroy(material);
            _copies.Clear(); _owned.Clear();
        }
    }
}
