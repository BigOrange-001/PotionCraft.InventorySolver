using System;
using System.Linq;
using PotionCraft.ManagersSystem;
using PotionCraftInventorySolver.Core.Presentation;
using UnityEngine;

namespace PotionCraftInventorySolver.UI;

internal sealed class CursorCanvasBinding
{
    private readonly Canvas _canvas;
    private readonly Action<string> _log;
    private string _lastDescription = "";
    public CursorCanvasBinding(Canvas canvas, Action<string> log) { _canvas = canvas; _log = log; }
    public bool IsReady { get; private set; }
    public Camera? EventCamera => _canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : _canvas.worldCamera;

    public void Refresh()
    {
        var cursor = Managers.Cursor != null ? Managers.Cursor.cursor : null;
        var camera = Managers.Game != null ? Managers.Game.Cam : null;
        if (cursor == null || camera == null || !camera.isActiveAndEnabled)
        { Unavailable("waiting for the game cursor/main camera"); return; }

        var overlay = cursor.GetComponentsInChildren<Canvas>(true)
            .Where(c => c != null && c.isActiveAndEnabled && c.renderMode == RenderMode.ScreenSpaceOverlay)
            .OrderBy(c => SortingLayer.GetLayerValueFromID(c.sortingLayerID)).ThenBy(c => c.sortingOrder).FirstOrDefault();
        var sprites = cursor.GetComponentsInChildren<SpriteRenderer>(true);
        var hand = sprites.FirstOrDefault(s => s.name == "CursorSprite") ?? sprites.FirstOrDefault(s => s.sortingLayerName == "Cursor");
        if (overlay == null && hand == null) { Unavailable("no original cursor renderer found"); return; }
        var layer = overlay != null ? overlay.sortingLayerID : hand!.sortingLayerID;
        var lowest = overlay != null ? overlay.sortingOrder : sprites.Where(s => s.sortingLayerID == layer).Min(s => s.sortingOrder);
        if (!CanvasOrderBand.TryBelow(lowest, out var orders)) { Unavailable("no safe sorting band below the cursor"); return; }

        _canvas.renderMode = overlay != null ? RenderMode.ScreenSpaceOverlay : RenderMode.ScreenSpaceCamera;
        _canvas.worldCamera = overlay != null ? null : camera;
        _canvas.overrideSorting = true;
        _canvas.sortingLayerID = layer;
        _canvas.sortingOrder = orders.Root;
        _canvas.targetDisplay = camera.targetDisplay;
        if (overlay == null)
        {
            var near = Mathf.Max(0.1f, camera.nearClipPlane + 0.1f);
            if (camera.farClipPlane <= near + 0.1f || (camera.cullingMask & (1 << _canvas.gameObject.layer)) == 0)
            { Unavailable("main camera clip range/UI culling mask is incompatible"); return; }
            _canvas.planeDistance = Mathf.Clamp(1, near, camera.farClipPlane - 0.1f);
        }
        IsReady = true; _canvas.enabled = true;
        var description = "Canvas=" + _canvas.renderMode + ", camera=" + camera.name + ", layer=" + SortingLayer.IDToName(layer) +
            ", planeDistance=" + _canvas.planeDistance + ", root/popup=" + orders.Root + "/" + orders.Popup + ", cursor=" +
            string.Join(",", sprites.Select(s => s.name + ":" + s.sortingLayerName + "/" + s.sortingOrder));
        if (description != _lastDescription) { _lastDescription = description; _log(description); }
    }

    private void Unavailable(string reason)
    {
        IsReady = false; _canvas.enabled = false;
        var message = "Canvas binding pending: " + reason;
        if (message != _lastDescription) { _lastDescription = message; _log(message); }
    }
}
