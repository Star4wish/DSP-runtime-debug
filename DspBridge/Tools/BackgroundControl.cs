using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace DspBridge.Tools
{
    /// <summary>
    /// Background keep-alive (Harmony postfix on DSPGame.DetermineProgramStateInBackground),
    /// optional unfocused audio mute, and in-process no-activate window mode control.
    ///
    /// Eliminates the need for SetForegroundWindow / Alt+Enter when operating the game
    /// from the background. Zero third-party dependencies beyond already-referenced 0Harmony.
    /// </summary>
    internal static class BackgroundControl
    {
        internal static volatile bool KeepRunningInBackground = true;
        internal static volatile bool MuteInBackground = true;
        internal static volatile bool BackgroundOnStartup;

        /// <summary>Scoped flag used by LoadSaveTool(discardCurrent=true) to skip overwriting _lastexit_.</summary>
        internal static volatile bool SuppressSaveAsLastExit;

        private static bool _harmonyInstalled;
        private static bool _appliedMuteOverride;
        private static bool _startupBackgroundDone;
        private static int _startupFrameCount;

        // ------------------------------------------------------------------ Harmony patches

        internal static void InstallHarmonyPatches(ManualLogSource log)
        {
            if (_harmonyInstalled) return;
            _harmonyInstalled = true;

            try
            {
                var harmony = new Harmony("org.yourname.dspbridge.bg");

                var bgMethod = AccessTools.Method(typeof(DSPGame), "DetermineProgramStateInBackground");
                if (bgMethod != null)
                {
                    var postfix = new HarmonyMethod(typeof(BackgroundControl), nameof(DetermineProgramStateInBackgroundPostfix));
                    harmony.Patch(bgMethod, postfix: postfix);
                    log?.LogInfo("[DspBridge] 已挂载后台保活补丁：DSPGame.DetermineProgramStateInBackground");
                }
                else
                {
                    log?.LogWarning("[DspBridge] 未找到 DSPGame.DetermineProgramStateInBackground，后台保活仅依赖每帧写入。");
                }

                var saveExitMethod = AccessTools.Method(typeof(GameSave), "SaveAsLastExit");
                if (saveExitMethod != null)
                {
                    var prefix = new HarmonyMethod(typeof(BackgroundControl), nameof(SaveAsLastExitPrefix));
                    harmony.Patch(saveExitMethod, prefix: prefix);
                    log?.LogInfo("[DspBridge] 已挂载 discardCurrent 保护补丁：GameSave.SaveAsLastExit");
                }
                else
                {
                    log?.LogWarning("[DspBridge] 未找到 GameSave.SaveAsLastExit，discardCurrent=true 可能仍会覆盖 _lastexit_。");
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning("[DspBridge] 安装 Harmony 补丁失败（保留桥接）：" + ex.Message);
            }
        }

        private static void DetermineProgramStateInBackgroundPostfix(DSPGame __instance)
        {
            try
            {
                if (!KeepRunningInBackground) return;
                if (!Application.runInBackground)
                    Application.runInBackground = true;
                if (__instance != null)
                    __instance.debugApplicationRunInBackground = true;
            }
            catch (Exception)
            {
            }
        }

        private static bool SaveAsLastExitPrefix(ref bool __result)
        {
            if (!SuppressSaveAsLastExit) return true;
            __result = false;
            return false;
        }

        // ------------------------------------------------------------------ per-frame tick

        internal static void TickFrame(ManualLogSource log)
        {
            try
            {
                if (KeepRunningInBackground && !Application.runInBackground)
                {
                    Application.runInBackground = true;
                }
            }
            catch (Exception) { }

            TickAudioMute();
            TickStartupBackground(log);
        }

        private static void TickAudioMute()
        {
            try
            {
                var unfocused = !Application.isFocused;
                if (MuteInBackground && unfocused)
                {
                    if (!_appliedMuteOverride)
                    {
                        VFListener.SetMute(true);
                        _appliedMuteOverride = true;
                    }
                }
                else if (_appliedMuteOverride)
                {
                    _appliedMuteOverride = false;
                    // Restore according to vanilla preference.
                    var wantMute = unfocused && VFAudio.backgroundMute;
                    VFListener.SetMute(wantMute);
                }
            }
            catch (Exception)
            {
            }
        }

        private static void TickStartupBackground(ManualLogSource log)
        {
            if (!BackgroundOnStartup || _startupBackgroundDone) return;
            _startupFrameCount++;
            if (_startupFrameCount < 3) return;

            var hwnd = FindGameWindowHandle();
            if (hwnd == IntPtr.Zero) return;

            _startupBackgroundDone = true;
            try
            {
                int w = DefaultWindowWidth();
                int h = DefaultWindowHeight();
                if (Screen.fullScreenMode != FullScreenMode.Windowed)
                {
                    Screen.SetResolution(w, h, FullScreenMode.Windowed);
                }
                EnsureCursorUnrestricted(log);
                MoveWindowNoActivate(hwnd, "background", activate: false, out _);
                log?.LogInfo("[DspBridge] BackgroundOnStartup: 已请求窗口化并无焦点置底。");
            }
            catch (Exception ex)
            {
                log?.LogWarning("[DspBridge] BackgroundOnStartup 失败：" + ex.Message);
            }
        }

        /// <summary>
        /// Silent/background startup switches only Screen.fullScreenMode to Windowed. The game option
        /// itself defaults to BorderlessFullScreenWithCursorConfined (GameOption ctor) and UICursor
        /// re-applies Confined whenever that option is active, so the cursor stays trapped.
        /// Force the cursor-freed variant, persist it, and drop any OS-level clip.
        /// </summary>
        internal static bool EnsureCursorUnrestricted(ManualLogSource log)
        {
            var changed = false;

            try
            {
                if (Cursor.lockState == CursorLockMode.Confined)
                {
                    Cursor.lockState = CursorLockMode.None;
                    changed = true;
                }
            }
            catch (Exception)
            {
            }

            try
            {
                if (UICursor.optionDisplayMode == EOptionDisplayMode.BorderlessFullScreenWithCursorConfined)
                {
                    UICursor.optionDisplayMode = EOptionDisplayMode.BorderlessFullScreenWithCursorFreed;
                    changed = true;
                }

                // GameOption is a struct: assign straight to the static field, never to a copy.
                if (DSPGame.globalOption.displayMode == EOptionDisplayMode.BorderlessFullScreenWithCursorConfined)
                {
                    DSPGame.globalOption.displayMode = EOptionDisplayMode.BorderlessFullScreenWithCursorFreed;
                    try
                    {
                        DSPGame.globalOption.SaveGlobal();
                    }
                    catch (Exception ex)
                    {
                        log?.LogWarning("[DspBridge] 保存光标不受限选项失败：" + ex.Message);
                    }
                    changed = true;
                }
            }
            catch (Exception ex)
            {
                log?.LogWarning("[DspBridge] 同步光标不受限选项失败：" + ex.Message);
            }

            try
            {
                ClipCursor(IntPtr.Zero);
            }
            catch (Exception)
            {
            }

            if (changed)
            {
                log?.LogInfo("[DspBridge] 静默/后台模式：光标模式已由受限切换为不受限（BorderlessFullScreenWithCursorFreed）。");
            }
            return changed;
        }

        // ------------------------------------------------------------------ Win32 window helpers

        private static readonly IntPtr HwndTop = IntPtr.Zero;
        private static readonly IntPtr HwndBottom = new IntPtr(1);

        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;

        private const int SwShowNoActivate = 4;
        private const int SwRestore = 9;

        private const int SmCxScreen = 0;
        private const int SmCyScreen = 1;
        private const int SmXVirtualScreen = 76;
        private const int SmYVirtualScreen = 77;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll", EntryPoint = "ClipCursor")]
        private static extern bool ClipCursor(IntPtr lpRect);

        internal static IntPtr FindGameWindowHandle()
        {
            try
            {
                var myPid = (uint)Process.GetCurrentProcess().Id;
                var found = IntPtr.Zero;
                var fallback = IntPtr.Zero;
                EnumWindows((hwnd, _) =>
                {
                    uint pid;
                    GetWindowThreadProcessId(hwnd, out pid);
                    if (pid != myPid) return true;
                    if (!IsWindowVisible(hwnd)) return true;

                    var sb = new System.Text.StringBuilder(64);
                    GetClassName(hwnd, sb, sb.Capacity);
                    var cls = sb.ToString();
                    if (string.Equals(cls, "UnityWndClass", StringComparison.Ordinal))
                    {
                        found = hwnd;
                        return false;
                    }
                    if (fallback == IntPtr.Zero) fallback = hwnd;
                    return true;
                }, IntPtr.Zero);

                if (found != IntPtr.Zero) return found;
                if (fallback != IntPtr.Zero) return fallback;
                return Process.GetCurrentProcess().MainWindowHandle;
            }
            catch (Exception)
            {
                return IntPtr.Zero;
            }
        }

        internal static int DefaultWindowWidth()
        {
            try
            {
                if (Screen.fullScreenMode == FullScreenMode.Windowed && Screen.width >= 640)
                    return Screen.width;
                var sysW = Display.main != null ? Display.main.systemWidth : Screen.width;
                return Math.Max(800, Math.Min(1280, sysW > 0 ? sysW : 1280));
            }
            catch (Exception) { return 1280; }
        }

        internal static int DefaultWindowHeight()
        {
            try
            {
                if (Screen.fullScreenMode == FullScreenMode.Windowed && Screen.height >= 480)
                    return Screen.height;
                var sysH = Display.main != null ? Display.main.systemHeight : Screen.height;
                return Math.Max(600, Math.Min(720, sysH > 0 ? sysH : 720));
            }
            catch (Exception) { return 720; }
        }

        internal static bool MoveWindowNoActivate(IntPtr hwnd, string mode, bool activate, out RECT rectAfter)
        {
            rectAfter = default(RECT);
            if (hwnd == IntPtr.Zero) return false;

            GetWindowRect(hwnd, out var r);
            var w = Math.Max(1, r.Right - r.Left);
            var h = Math.Max(1, r.Bottom - r.Top);

            switch (mode)
            {
                case "offscreen":
                {
                    if (IsIconic(hwnd)) ShowWindow(hwnd, SwShowNoActivate);
                    var vx = GetSystemMetrics(SmXVirtualScreen);
                    var vy = GetSystemMetrics(SmYVirtualScreen);
                    var x = vx - w - 60;
                    var y = vy + 40;
                    SetWindowPos(hwnd, HwndBottom, x, y, 0, 0, SwpNoSize | SwpNoActivate);
                    break;
                }
                case "background":
                {
                    SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                    break;
                }
                case "show":
                {
                    if (IsIconic(hwnd)) ShowWindow(hwnd, activate ? SwRestore : SwShowNoActivate);
                    var sw = GetSystemMetrics(SmCxScreen);
                    var sh = GetSystemMetrics(SmCyScreen);
                    var x = Math.Max(0, (sw - w) / 2);
                    var y = Math.Max(0, (sh - h) / 2);
                    var flags = SwpNoSize | (activate ? 0u : SwpNoActivate);
                    SetWindowPos(hwnd, activate ? HwndTop : HwndBottom, x, y, 0, 0, flags);
                    if (activate) SetForegroundWindow(hwnd);
                    break;
                }
                case "windowed":
                {
                    if (IsIconic(hwnd)) ShowWindow(hwnd, SwShowNoActivate);
                    SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                    break;
                }
            }

            GetWindowRect(hwnd, out rectAfter);
            return true;
        }
    }

    // ------------------------------------------------------------------ set_window_mode (L1, menu-capable)

    internal sealed class SetWindowModeTool : IGameToolHandler, IMenuCapableTool
    {
        public string Name => "set_window_mode";
        public int TimeoutMs => 10000;

        public IGameToolJob Start(JsonValue args)
        {
            var mode = (args["mode"].AsString("background") ?? "background").Trim().ToLowerInvariant();
            if (mode != "windowed" && mode != "offscreen" && mode != "background" && mode != "show" && mode != "fullscreen")
            {
                throw new ArgumentException("mode 必须是 windowed / offscreen / background / show / fullscreen 之一");
            }

            var width = args["width"].AsInt(0);
            var height = args["height"].AsInt(0);
            var activate = args["activate"].AsBool(false);

            return new SetWindowModeJob(mode, width, height, activate);
        }

        private sealed class SetWindowModeJob : IGameToolJob
        {
            private readonly string _mode;
            private readonly int _reqWidth;
            private readonly int _reqHeight;
            private readonly bool _activate;
            private int _framesWaited;
            private bool _requestedResolution;
            private bool _appliedWindowPos;
            private string _posError;
            private BackgroundControl.RECT _rectAfter;
            private IntPtr _hwnd;

            public SetWindowModeJob(string mode, int reqWidth, int reqHeight, bool activate)
            {
                _mode = mode;
                _reqWidth = reqWidth;
                _reqHeight = reqHeight;
                _activate = activate;

                if (_mode == "fullscreen")
                {
                    var w = _reqWidth > 0 ? _reqWidth : (Display.main != null ? Display.main.systemWidth : Screen.width);
                    var h = _reqHeight > 0 ? _reqHeight : (Display.main != null ? Display.main.systemHeight : Screen.height);
                    if (w <= 0) w = 1920;
                    if (h <= 0) h = 1080;
                    Screen.SetResolution(w, h, FullScreenMode.FullScreenWindow);
                    _requestedResolution = true;
                }
                else
                {
                    var needWindowed = Screen.fullScreenMode != FullScreenMode.Windowed || (_reqWidth > 0 && _reqHeight > 0);
                    if (needWindowed)
                    {
                        var w = _reqWidth > 0 ? _reqWidth : BackgroundControl.DefaultWindowWidth();
                        var h = _reqHeight > 0 ? _reqHeight : BackgroundControl.DefaultWindowHeight();
                        Screen.SetResolution(w, h, FullScreenMode.Windowed);
                        _requestedResolution = true;
                    }
                }
            }

            public bool Step(int budgetMs)
            {
                _framesWaited++;
                // Give Unity a few frames to actually transition FullScreenWindow -> Windowed
                // before moving the Win32 HWND.
                var waitTarget = _requestedResolution ? 4 : 1;
                if (_framesWaited < waitTarget) return false;

                if (_mode != "fullscreen")
                {
                    BackgroundControl.EnsureCursorUnrestricted(null);
                    _hwnd = BackgroundControl.FindGameWindowHandle();
                    if (_hwnd != IntPtr.Zero)
                    {
                        try
                        {
                            _appliedWindowPos = BackgroundControl.MoveWindowNoActivate(_hwnd, _mode, _activate, out _rectAfter);
                        }
                        catch (Exception ex)
                        {
                            _posError = ex.Message;
                        }
                    }
                    else
                    {
                        _posError = "game_window_handle_not_found";
                    }
                }
                return true;
            }

            public GameToolJobResult Finish()
            {
                var o = JsonValue.NewObject();
                o.Set("mode", _mode);
                o.Set("fullScreenMode", Screen.fullScreenMode.ToString());
                o.Set("width", Screen.width);
                o.Set("height", Screen.height);
                o.Set("runInBackground", Application.runInBackground);
                o.Set("isFocused", Application.isFocused);
                o.Set("resolutionChanged", _requestedResolution);
                o.Set("windowMoved", _appliedWindowPos);
                if (_hwnd != IntPtr.Zero)
                {
                    var rect = JsonValue.NewObject();
                    rect.Set("left", _rectAfter.Left);
                    rect.Set("top", _rectAfter.Top);
                    rect.Set("width", _rectAfter.Right - _rectAfter.Left);
                    rect.Set("height", _rectAfter.Bottom - _rectAfter.Top);
                    o.Set("windowRect", rect);
                }
                if (!string.IsNullOrEmpty(_posError)) o.Set("windowWarning", _posError);
                o.Set("display", "窗口模式已切换为 " + _mode + " (" + Screen.width + "x" + Screen.height + ", " + Screen.fullScreenMode + ")");
                return new GameToolJobResult { Data = o };
            }
        }
    }
}
