using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace DspBridge.Tools
{
    /// <summary>
    /// Generic focusless UGUI inspection & interaction tools (Phase 2).
    /// Covers both vanilla panels (UIRoot, UIMessageBox) and custom MOD UI canvases
    /// without guessing pixel coordinates or stealing OS focus.
    /// </summary>
    internal static class UiAutomationCommon
    {
        internal sealed class WidgetInfo
        {
            public GameObject Go;
            public string Path;
            public string Name;
            public string Kind;
            public string Text = "";
            public string Value = "";
            public bool Interactable;
            public string CanvasName = "";
            public int SortOrder;
            public UIButton UiButton;
            public Button Button;
            public Toggle Toggle;
            public InputField Input;
            public Dropdown Dropdown;
            public Slider Slider;
        }

        internal static List<WidgetInfo> CollectWidgets(
            string rootContains,
            string nameContains,
            string textContains,
            string kindFilter,
            bool interactableOnly,
            int maxScan)
        {
            var results = new List<WidgetInfo>();
            var canvases = UnityEngine.Object.FindObjectsOfType<Canvas>(false);
            if (canvases == null || canvases.Length == 0) return results;

            var normKind = string.IsNullOrWhiteSpace(kindFilter) ? "all" : kindFilter.Trim().ToLowerInvariant();
            var wantText = normKind == "text" || normKind == "all_with_text";
            if (normKind == "all_with_text") normKind = "all";

            var visited = new HashSet<int>();
            for (var c = 0; c < canvases.Length; c++)
            {
                var canvas = canvases[c];
                if (canvas == null || !canvas.gameObject.activeInHierarchy) continue;

                // Only start DFS from root canvases (avoid visiting nested canvases twice).
                if (canvas.transform.parent != null && canvas.transform.parent.GetComponentInParent<Canvas>() != null)
                    continue;

                var canvasName = canvas.gameObject.name ?? "";
                if (!string.IsNullOrEmpty(rootContains) &&
                    canvasName.IndexOf(rootContains, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    // Still allow matching deeper panel paths inside rootContains.
                }

                WalkTransform(canvas.transform, canvasName, canvasName, canvas.sortingOrder,
                    rootContains, nameContains, textContains, normKind, wantText, interactableOnly,
                    maxScan, visited, results);

                if (results.Count >= maxScan) break;
            }

            results.Sort((a, b) =>
            {
                var cmp = b.SortOrder.CompareTo(a.SortOrder);
                if (cmp != 0) return cmp;
                return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });
            return results;
        }

        private static void WalkTransform(
            Transform t,
            string path,
            string canvasName,
            int sortOrder,
            string rootContains,
            string nameContains,
            string textContains,
            string kindFilter,
            bool wantText,
            bool interactableOnly,
            int maxScan,
            HashSet<int> visited,
            List<WidgetInfo> results)
        {
            if (t == null || !t.gameObject.activeInHierarchy || results.Count >= maxScan) return;
            var go = t.gameObject;
            var instId = go.GetInstanceID();
            if (!visited.Add(instId)) return;

            var localCanvas = go.GetComponent<Canvas>();
            if (localCanvas != null)
            {
                canvasName = go.name ?? canvasName;
                sortOrder = localCanvas.sortingOrder;
            }

            var passRoot = string.IsNullOrEmpty(rootContains) || path.IndexOf(rootContains, StringComparison.OrdinalIgnoreCase) >= 0;
            if (passRoot)
            {
                var widget = ProbeWidget(go, path, canvasName, sortOrder, kindFilter, wantText);
                if (widget != null)
                {
                    if ((!interactableOnly || widget.Interactable || widget.Kind == "text") &&
                        (kindFilter == "all" || widget.Kind == kindFilter) &&
                        (string.IsNullOrEmpty(nameContains) || widget.Name.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) >= 0 || widget.Path.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) >= 0) &&
                        (string.IsNullOrEmpty(textContains) || widget.Text.IndexOf(textContains, StringComparison.OrdinalIgnoreCase) >= 0 || widget.Value.IndexOf(textContains, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        results.Add(widget);
                    }
                }
            }

            var childCount = t.childCount;
            for (var i = 0; i < childCount; i++)
            {
                if (results.Count >= maxScan) break;
                var child = t.GetChild(i);
                if (child == null || !child.gameObject.activeSelf) continue;
                WalkTransform(child, path + "/" + child.name, canvasName, sortOrder,
                    rootContains, nameContains, textContains, kindFilter, wantText, interactableOnly,
                    maxScan, visited, results);
            }
        }

        private static WidgetInfo ProbeWidget(GameObject go, string path, string canvasName, int sortOrder, string kindFilter, bool wantText)
        {
            var uiBtn = go.GetComponent<UIButton>();
            var btn = go.GetComponent<Button>();
            if (uiBtn != null || btn != null)
            {
                var interactable = btn != null ? (btn.enabled && btn.interactable) : uiBtn.enabled;
                return new WidgetInfo
                {
                    Go = go,
                    Path = path,
                    Name = go.name ?? "",
                    Kind = "button",
                    Text = ReadLabel(go),
                    Value = uiBtn != null ? uiBtn.data.ToString(CultureInfo.InvariantCulture) : "",
                    Interactable = interactable,
                    CanvasName = canvasName,
                    SortOrder = sortOrder,
                    UiButton = uiBtn,
                    Button = btn
                };
            }

            var toggle = go.GetComponent<Toggle>();
            if (toggle != null)
            {
                return new WidgetInfo
                {
                    Go = go,
                    Path = path,
                    Name = go.name ?? "",
                    Kind = "toggle",
                    Text = ReadLabel(go),
                    Value = toggle.isOn ? "true" : "false",
                    Interactable = toggle.enabled && toggle.interactable,
                    CanvasName = canvasName,
                    SortOrder = sortOrder,
                    Toggle = toggle
                };
            }

            var input = go.GetComponent<InputField>();
            if (input != null)
            {
                var ph = input.placeholder as Text;
                return new WidgetInfo
                {
                    Go = go,
                    Path = path,
                    Name = go.name ?? "",
                    Kind = "input",
                    Text = ph != null ? (ph.text ?? "") : "",
                    Value = input.text ?? "",
                    Interactable = input.enabled && input.interactable,
                    CanvasName = canvasName,
                    SortOrder = sortOrder,
                    Input = input
                };
            }

            var dropdown = go.GetComponent<Dropdown>();
            if (dropdown != null)
            {
                var opt = "";
                if (dropdown.options != null && dropdown.value >= 0 && dropdown.value < dropdown.options.Count)
                    opt = dropdown.options[dropdown.value].text ?? "";
                return new WidgetInfo
                {
                    Go = go,
                    Path = path,
                    Name = go.name ?? "",
                    Kind = "dropdown",
                    Text = opt,
                    Value = dropdown.value.ToString(CultureInfo.InvariantCulture),
                    Interactable = dropdown.enabled && dropdown.interactable,
                    CanvasName = canvasName,
                    SortOrder = sortOrder,
                    Dropdown = dropdown
                };
            }

            var slider = go.GetComponent<Slider>();
            if (slider != null)
            {
                return new WidgetInfo
                {
                    Go = go,
                    Path = path,
                    Name = go.name ?? "",
                    Kind = "slider",
                    Text = "",
                    Value = slider.value.ToString("0.####", CultureInfo.InvariantCulture),
                    Interactable = slider.enabled && slider.interactable,
                    CanvasName = canvasName,
                    SortOrder = sortOrder,
                    Slider = slider
                };
            }

            if (wantText || kindFilter == "text")
            {
                var text = go.GetComponent<Text>();
                if (text != null && !string.IsNullOrWhiteSpace(text.text))
                {
                    return new WidgetInfo
                    {
                        Go = go,
                        Path = path,
                        Name = go.name ?? "",
                        Kind = "text",
                        Text = Clip(text.text, 200),
                        Value = "",
                        Interactable = false,
                        CanvasName = canvasName,
                        SortOrder = sortOrder
                    };
                }
            }

            return null;
        }

        private static string ReadLabel(GameObject go)
        {
            try
            {
                var text = go.GetComponentInChildren<Text>(false);
                if (text != null && !string.IsNullOrWhiteSpace(text.text))
                    return Clip(text.text.Trim(), 120);
            }
            catch (Exception) { }
            return "";
        }

        private static string Clip(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var oneLine = s.Replace("\r", " ").Replace("\n", " ");
            return oneLine.Length <= max ? oneLine : oneLine.Substring(0, max) + "...";
        }

        internal static JsonValue ToJson(WidgetInfo w)
        {
            var o = JsonValue.NewObject();
            o.Set("path", w.Path);
            o.Set("name", w.Name);
            o.Set("kind", w.Kind);
            o.Set("text", w.Text);
            o.Set("value", w.Value);
            o.Set("interactable", w.Interactable);
            o.Set("canvas", w.CanvasName);
            o.Set("sortOrder", w.SortOrder);
            if (w.UiButton != null) o.Set("hasUIButton", true);
            if (w.Slider != null)
            {
                o.Set("min", Math.Round(w.Slider.minValue, 4));
                o.Set("max", Math.Round(w.Slider.maxValue, 4));
            }
            if (w.Dropdown != null && w.Dropdown.options != null)
            {
                var opts = JsonValue.NewArray();
                var n = Math.Min(w.Dropdown.options.Count, 40);
                for (var i = 0; i < n; i++) opts.Add(w.Dropdown.options[i].text ?? "");
                o.Set("options", opts);
            }
            var rt = w.Go != null ? w.Go.GetComponent<RectTransform>() : null;
            if (rt != null)
            {
                try
                {
                    var corners = new Vector3[4];
                    rt.GetWorldCorners(corners);
                    var r = JsonValue.NewObject();
                    r.Set("x", Math.Round(corners[0].x, 1));
                    r.Set("y", Math.Round(corners[0].y, 1));
                    r.Set("w", Math.Round(corners[2].x - corners[0].x, 1));
                    r.Set("h", Math.Round(corners[2].y - corners[0].y, 1));
                    o.Set("rect", r);
                }
                catch (Exception) { }
            }
            return o;
        }
    }

    // ------------------------------------------------------------------ ui_inspect (L0, menu-capable)

    internal sealed class UiInspectTool : IGameToolHandler, IMenuCapableTool
    {
        public string Name => "ui_inspect";
        public int TimeoutMs => 10000;

        public IGameToolJob Start(JsonValue args)
        {
            var rootContains = args["rootContains"].AsString("");
            var nameContains = args["nameContains"].AsString("");
            var textContains = args["textContains"].AsString("");
            var kind = args["kind"].AsString("all");
            var interactableOnly = args["interactableOnly"].AsBool(true);
            var limit = args["limit"].AsInt(100);
            if (limit <= 0) limit = 100;
            if (limit > 300) limit = 300;

            return new OneShotJob(() =>
            {
                var widgets = UiAutomationCommon.CollectWidgets(
                    rootContains, nameContains, textContains, kind,
                    kind == "text" ? false : interactableOnly, 600);
                var returned = Math.Min(limit, widgets.Count);
                var arr = JsonValue.NewArray();
                for (var i = 0; i < returned; i++)
                {
                    arr.Add(UiAutomationCommon.ToJson(widgets[i]));
                }

                var root = JsonValue.NewObject();
                root.Set("matched", widgets.Count);
                root.Set("returned", returned);
                root.Set("truncated", widgets.Count > returned);
                root.Set("widgets", arr);
                root.Set("display", "扫描到 " + widgets.Count + " 个 UI 控件，返回 " + returned + " 个");
                return new GameToolJobResult { Data = root, Truncated = widgets.Count > returned };
            });
        }
    }

    // ------------------------------------------------------------------ ui_action (L1, menu-capable)

    internal sealed class UiActionTool : IGameToolHandler, IMenuCapableTool
    {
        public string Name => "ui_action";
        public int TimeoutMs => 10000;

        public IGameToolJob Start(JsonValue args)
        {
            var action = (args["action"].AsString("click") ?? "click").Trim().ToLowerInvariant();
            if (action != "click" && action != "set_toggle" && action != "set_text" && action != "set_value")
            {
                throw new ToolErrorException("bad_args", "action 必须是 click / set_toggle / set_text / set_value 之一");
            }

            var path = args["path"].AsString("");
            var rootContains = args["rootContains"].AsString("");
            var nameContains = args["nameContains"].AsString("");
            var textContains = args["textContains"].AsString("");
            var kind = args["kind"].AsString("all");
            var index = args["index"].AsInt(-1);
            var textValue = args["text"].AsString("");
            var boolValue = args["boolValue"].AsBool(false);
            var numValue = args["numValue"].AsDouble(0.0);
            var submit = args["submit"].AsBool(true);

            if (string.IsNullOrEmpty(path) && string.IsNullOrEmpty(nameContains) && string.IsNullOrEmpty(textContains))
            {
                throw new ToolErrorException("bad_args", "必须至少提供 path、nameContains 或 textContains 之一");
            }

            return new OneShotJob(() =>
            {
                var candidates = UiAutomationCommon.CollectWidgets(
                    rootContains,
                    string.IsNullOrEmpty(path) ? nameContains : "",
                    string.IsNullOrEmpty(path) ? textContains : "",
                    kind,
                    interactableOnly: false,
                    maxScan: 800);

                var matches = new List<UiAutomationCommon.WidgetInfo>();
                if (!string.IsNullOrEmpty(path))
                {
                    foreach (var w in candidates)
                    {
                        if (string.Equals(w.Path, path, StringComparison.OrdinalIgnoreCase))
                            matches.Add(w);
                    }
                }
                else
                {
                    matches = candidates;
                }

                if (matches.Count == 0)
                {
                    throw new ToolErrorException("ui_target_not_found", "未找到匹配的激活 UI 控件");
                }

                UiAutomationCommon.WidgetInfo target;
                if (index >= 0)
                {
                    if (index >= matches.Count)
                        throw new ToolErrorException("ui_index_out_of_range", "index=" + index + " 超出匹配数 " + matches.Count);
                    target = matches[index];
                }
                else if (matches.Count > 1)
                {
                    var sample = JsonValue.NewArray();
                    for (var i = 0; i < Math.Min(matches.Count, 5); i++) sample.Add(matches[i].Path);
                    throw new ToolErrorException("ui_target_ambiguous",
                        "匹配到 " + matches.Count + " 个控件，请提供精确 path 或 index（前 5 项：" + sample.ToJson() + "）");
                }
                else
                {
                    target = matches[0];
                }

                if (!target.Interactable && target.Kind != "text")
                {
                    throw new ToolErrorException("ui_not_interactable", "目标控件当前不可交互：" + target.Path);
                }

                var before = target.Value;
                string after;

                switch (action)
                {
                    case "click":
                    {
                        if (target.Kind != "button" && target.Kind != "toggle")
                            throw new ToolErrorException("ui_action_mismatch", "click 仅支持 button / toggle，目标类型为 " + target.Kind);
                        var evSystem = EventSystem.current;
                        var ptr = evSystem != null ? new PointerEventData(evSystem) : new PointerEventData(null);
                        ptr.button = PointerEventData.InputButton.Left;
                        var handled = ExecuteEvents.Execute(target.Go, ptr, ExecuteEvents.pointerClickHandler);
                        if (!handled && target.Button != null)
                        {
                            target.Button.onClick.Invoke();
                        }
                        else if (!handled && target.Toggle != null)
                        {
                            target.Toggle.isOn = !target.Toggle.isOn;
                        }
                        after = target.Toggle != null ? (target.Toggle.isOn ? "true" : "false") : target.Value;
                        break;
                    }
                    case "set_toggle":
                    {
                        if (target.Toggle == null)
                            throw new ToolErrorException("ui_action_mismatch", "set_toggle 仅支持 toggle，目标类型为 " + target.Kind);
                        target.Toggle.isOn = boolValue;
                        after = target.Toggle.isOn ? "true" : "false";
                        break;
                    }
                    case "set_text":
                    {
                        if (target.Input == null)
                            throw new ToolErrorException("ui_action_mismatch", "set_text 仅支持 input，目标类型为 " + target.Kind);
                        target.Input.text = textValue ?? "";
                        if (submit && target.Input.onEndEdit != null)
                        {
                            target.Input.onEndEdit.Invoke(target.Input.text);
                        }
                        after = target.Input.text ?? "";
                        break;
                    }
                    case "set_value":
                    {
                        if (target.Slider != null)
                        {
                            target.Slider.value = (float)numValue;
                            after = target.Slider.value.ToString("0.####", CultureInfo.InvariantCulture);
                        }
                        else if (target.Dropdown != null)
                        {
                            var idx = (int)Math.Round(numValue);
                            var count = target.Dropdown.options != null ? target.Dropdown.options.Count : 0;
                            if (idx < 0 || idx >= count)
                                throw new ToolErrorException("bad_args", "Dropdown index " + idx + " 超出范围 0.." + Math.Max(0, count - 1));
                            target.Dropdown.value = idx;
                            after = target.Dropdown.value.ToString(CultureInfo.InvariantCulture);
                        }
                        else
                        {
                            throw new ToolErrorException("ui_action_mismatch", "set_value 仅支持 slider / dropdown，目标类型为 " + target.Kind);
                        }
                        break;
                    }
                    default:
                        throw new ToolErrorException("bad_args", "未知 action：" + action);
                }

                var root = JsonValue.NewObject();
                root.Set("matchedPath", target.Path);
                root.Set("kind", target.Kind);
                root.Set("action", action);
                root.Set("before", before);
                root.Set("after", after);
                root.Set("canvas", target.CanvasName);
                root.Set("display", "已执行 UI 操作 " + action + " -> " + target.Path + " (" + before + " -> " + after + ")");
                return new GameToolJobResult { Data = root };
            });
        }
    }
}
