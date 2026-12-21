using UnityEngine;
using UnityEngine.UI;

namespace PotionCraftInventorySolver.UI;

// Draw directly into the overlay canvas. No textures, font glyphs or separate
// raycast targets for the bevels, corner trim or alchemy emblem.
internal sealed class SolverChrome : MaskableGraphic
{
    internal enum Face { Panel, Field, Button, Primary, Selected, Flask, Tick, Arrow }
    private Face _face;
    public Face Style
    {
        get => _face;
        set { if (_face == value) return; _face = value; SetVerticesDirty(); }
    }

    internal static SolverChrome Draw(RectTransform rect, Face face, bool hit = true)
    {
        var chrome = rect.gameObject.AddComponent<SolverChrome>();
        chrome.Style = face;
        chrome.raycastTarget = hit;
        return chrome;
    }

    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        var r = rectTransform.rect;
        var w = r.width;
        var h = r.height;
        if (w < 1 || h < 1) return;
        var border = new Color32(159, 119, 70, 255);
        var ink = RuntimeSkin.Success;
        var dark = new Color32(93, 61, 32, 255);

        // Coordinates measured from the upper left in canvas units.
        void Quad(Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color top, Color bottom)
        {
            var start = mesh.currentVertCount;
            void Vertex(Vector2 p, Color tint) =>
                mesh.AddVert(new Vector3(r.xMin + p.x, r.yMax - p.y, 0), tint * color, Vector2.zero);
            Vertex(a, top); Vertex(b, top); Vertex(c, bottom); Vertex(d, bottom);
            mesh.AddTriangle(start, start + 1, start + 2);
            mesh.AddTriangle(start, start + 2, start + 3);
        }
        void Fill(float x, float y, float width, float height, Color top, Color? bottom = null)
        {
            Quad(new Vector2(x, y), new Vector2(x + width, y), new Vector2(x + width, y + height),
                new Vector2(x, y + height), top, bottom ?? top);
        }
        void Edge(float inset, Color tint)
        {
            Fill(inset, inset, w - 2 * inset, 1, tint);
            Fill(inset, h - inset - 1, w - 2 * inset, 1, tint);
            Fill(inset, inset, 1, h - 2 * inset, tint);
            Fill(w - inset - 1, inset, 1, h - 2 * inset, tint);
        }
        void Stroke(float x, float y, float u, float v, Color tint, float width = 1.6f)
        {
            var a = new Vector2(x * w / 24, y * h / 24);
            var b = new Vector2(u * w / 24, v * h / 24);
            var n = new Vector2(a.y - b.y, b.x - a.x).normalized * (width * 0.5f);
            Quad(a - n, b - n, b + n, a + n, tint, tint);
        }

        switch (_face)
        {
            case Face.Flask:
                Stroke(7, 2, 17, 2, ink);
                Stroke(9, 2, 9, 8, ink); Stroke(15, 2, 15, 8, ink);
                Stroke(9, 7, 3, 17, ink); Stroke(15, 7, 21, 17, ink);
                Stroke(3, 16, 5, 21, ink); Stroke(21, 16, 19, 21, ink);
                Stroke(4, 21, 20, 21, ink);
                Stroke(7, 16, 17, 16, RuntimeSkin.Success, 2.6f);
                Stroke(7, 18, 17, 18, new Color32(99, 150, 107, 255), 2);
                Stroke(11, 12, 13, 12, ink);
                break;
            case Face.Tick:
                Stroke(3, 12, 10, 19, ink, 2.2f); Stroke(9, 19, 21, 5, ink, 2.2f);
                break;
            case Face.Arrow:
                Stroke(2, 6, 12, 19, ink); Stroke(12, 19, 22, 6, ink);
                break;
            case Face.Panel:
                Fill(0, 0, w, h, RuntimeSkin.Background);
                Fill(4, 4, w - 8, Mathf.Min(64, h - 8), new Color32(226, 197, 146, 216), new Color32(247, 231, 198, 0));
                Edge(0, dark); Edge(1, border); Edge(4, RuntimeSkin.Line);
                for (var i = 0; i < 4; ++i)
                {
                    var left = i % 2 == 0; var top = i < 2;
                    Fill(left ? 4 : w - 26, top ? 4 : h - 6, 22, 2, border);
                    Fill(left ? 4 : w - 6, top ? 4 : h - 19, 2, 15, border);
                    Fill(left ? 7 : w - 10, top ? 7 : h - 10, 3, 3, ink);
                }
                break;
            case Face.Field:
                Fill(0, 0, w, h, RuntimeSkin.Inset); Edge(0, border);
                break;
            default:
                var primary = _face == Face.Primary;
                var selected = _face == Face.Selected;
                Color high = primary ? new Color32(66, 120, 95, 255) :
                    selected ? new Color32(223, 233, 199, 255) : new Color32(251, 235, 199, 255);
                Color low = primary ? new Color32(34, 84, 69, 255) :
                    selected ? new Color32(202, 220, 184, 255) : new Color32(229, 201, 155, 255);
                Fill(0, 0, w, h, high, low);
                Edge(0, primary || selected ? ink : border);
                Fill(2, 1, w - 4, 1, new Color32(255, 249, 215, 100));
                Fill(1, h - 3, w - 2, 2, selected ? ink : new Color32(78, 45, 15, 48));
                break;
        }
    }
}
