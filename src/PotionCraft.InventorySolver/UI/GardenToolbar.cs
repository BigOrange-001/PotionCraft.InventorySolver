using System;
using PotionCraftInventorySolver.Integrations;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace PotionCraftInventorySolver.UI;

internal sealed class GardenToolbar : IDisposable
{
    private readonly GameObject _root;
    private readonly RectTransform _bar;
    private readonly CanvasGroup _input;
    private readonly CursorCanvasBinding _binding;
    private readonly TMP_Text _message;
    private readonly Action<string> _log;
    private float _hideAt;
    private int _lastFrame = -1;

    public GardenToolbar(RuntimeSkin skin, Action<string> log, Func<bool, bool> setSuperGarden)
    {
        _log = log;
        _root = new GameObject("GardenActions.Canvas", typeof(RectTransform), typeof(Canvas),
            typeof(CanvasScaler), typeof(GraphicRaycaster), typeof(CanvasGroup));
        try
        {
            _root.layer = 5;
            Object.DontDestroyOnLoad(_root);
            var canvas = _root.GetComponent<Canvas>();
            canvas.enabled = false;
            _binding = new CursorCanvasBinding(canvas, log);
            var scaler = _root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.matchWidthOrHeight = 0.5f;
            _input = _root.GetComponent<CanvasGroup>();
            AllowInput(false);
            var ui = new UguiControls(skin);
            _bar = UguiControls.Rect("GardenActions", _root.transform);
            _bar.anchorMin = _bar.anchorMax = new Vector2(.44f, 1);
            _bar.pivot = new Vector2(.5f, 1);
            _bar.anchoredPosition = new Vector2(0, -20);
            _bar.sizeDelta = new Vector2(644, 62);
            SolverChrome.Draw(_bar, SolverChrome.Face.Panel);
            var row = UguiControls.Rect("Actions", _bar);
            UguiControls.Stretch(row, 9);
            UguiControls.Horizontal(row, 8);
            ui.Button(row, "Harvest", "快捷收获", () => Run(GardenAction.Harvest), height: 44, fontSize: 21);
            ui.Button(row, "Fertilize", "快捷施肥", () => Run(GardenAction.Fertilize), height: 44, fontSize: 21);
            ui.Button(row, "Water", "快捷浇水", () => Run(GardenAction.Water), height: 44, fontSize: 21);
            var option = UguiControls.Rect("SuperGarden", row);
            UguiControls.Size(option, 44, 164);
            UguiControls.Horizontal(option, 7).childAlignment = TextAnchor.MiddleCenter;
            var toggle = ui.Checkbox(option, "Enabled", enabled =>
            {
                bool changed = Ready && _input.interactable && GardenActions.Available &&
                    !PotionCraft.ManagersSystem.Managers.Cursor.IsGrabbingItem && setSuperGarden(enabled);
                if (!changed) option.GetComponentInChildren<Toggle>().SetIsOnWithoutNotify(SuperGarden.Enabled);
                Notice(!changed ? "暂时无法切换，请放下物品后重试" :
                    enabled ? "超级大花园已开启，种植半径缩至 1/3" : "已恢复原尺寸，密植的作物可能重叠");
                _log($"[Garden] SuperGarden={SuperGarden.Enabled}");
            }, 25);
            toggle.SetIsOnWithoutNotify(SuperGarden.Enabled);
            var label = ui.Label(option, "Label", "超级大花园", 21, 44);
            UguiControls.Size(label.rectTransform, 44, 116);
            UguiControls.FitText(label, 16, 21, false);
            UguiControls.ClickLabel(label, toggle);

            var notice = UguiControls.Rect("Result", _bar);
            notice.anchorMin = notice.anchorMax = new Vector2(.5f, 0);
            notice.anchoredPosition = new Vector2(0, -24);
            notice.sizeDelta = new Vector2(590, 40);
            SolverChrome.Draw(notice, SolverChrome.Face.Panel, false);
            _message = ui.Label(notice, "Summary", "", 18);
            UguiControls.Stretch(_message.rectTransform, 6);
            UguiControls.FitText(_message, 13, 18, false);
            _message.alignment = TextAlignmentOptions.Center;
            notice.gameObject.SetActive(false);
        }
        catch { Object.Destroy(_root); throw; }
    }

    public bool Ready => _root.activeInHierarchy && _binding.IsReady;
    public bool HitTest(Vector2 point) => Ready &&
        RectTransformUtility.RectangleContainsScreenPoint(_bar, point, _binding.EventCamera);

    public void Show()
    {
        if (!_root.activeSelf) _root.SetActive(true);
        _binding.Refresh();
        if (_hideAt > 0 && Time.unscaledTime >= _hideAt)
        {
            _message.transform.parent.gameObject.SetActive(false);
            _hideAt = 0;
        }
    }

    public void AllowInput(bool allow) => _input.interactable = _input.blocksRaycasts = allow;

    public void Hide()
    {
        if (_root == null || !_root.activeSelf) return;
        AllowInput(false);
        _root.SetActive(false);
    }

    private void Run(GardenAction action)
    {
        if (!Ready || !_input.interactable || _lastFrame == Time.frameCount) return;
        _lastFrame = Time.frameCount;
        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            Notice(GardenActions.Run(action));
            var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000d / System.Diagnostics.Stopwatch.Frequency;
            _log($"[Garden] {action} {_message.text} ({ms:F1} ms)");
        }
        catch (Exception ex)
        {
            Notice("操作中断，请检查花园和背包");
            _log("[Garden] " + ex);
        }
    }

    private void Notice(string text)
    {
        _message.text = text;
        _message.transform.parent.gameObject.SetActive(true);
        _hideAt = Time.unscaledTime + 3.5f;
    }

    public void Dispose()
    {
        if (_root == null) return;
        Hide();
        Object.Destroy(_root);
    }
}
