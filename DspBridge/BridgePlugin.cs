using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using DspToolCatalog = DspBridge.Tools.DspToolCatalog;
using DspToolRuntime = DspBridge.Tools.DspToolRuntime;
using GameToolDispatcher = DspBridge.Tools.GameToolDispatcher;
using GameToolOutcome = DspBridge.Tools.GameToolOutcome;
using ModExceptionLog = DspBridge.Tools.ModExceptionLog;
using ModPerfSampler = DspBridge.Tools.ModPerfSampler;
using UnityEngine;

namespace DspBridge
{
    /// <summary>
    /// The in-game half of the runtime debugging environment: a loopback-only HTTP endpoint
    /// that lets an out-of-process MCP server read game state and issue a small, audited set
    /// of debug actions without restarting the game.
    ///
    /// THREADING (D-B4 rewrite):
    ///  * /command no longer wraps the whole handler in InvokeOnMain. Read/IO ops run on the
    ///    HTTP thread (snapshot + cached catalogue + files); short write ops hop to the main
    ///    thread through ResultBox (atomic cancel, no late re-enqueue); game tools run as
    ///    per-frame dispatcher jobs (ported IcarusII GameToolDispatcher) with TTL cache.
    ///  * The listener itself only touches pure BCL state; every Unity API call happens on
    ///    the main thread (Update / World).
    ///  * Snapshots are rebuilt at most every SnapshotEveryFrames frames AND only while HTTP
    ///    traffic happened within the last 30 s (doc 8.2). One initial build + load transition
    ///    build keep the very first request useful.
    ///  * AllowWrites is hot-reloaded from the config file every ~2 s, no restart needed.
    ///  * Zero third-party dependencies: BCL HttpListener + hand-written JSON.
    /// </summary>
    [BepInPlugin(Guid, "DSP Runtime Bridge", Version)]
    public class BridgePlugin : BaseUnityPlugin
    {
        public const string Guid = "org.yourname.dspbridge";
        public const string Version = "1.2.0";

        /// <summary>Hard cap on /command body size, enforced while streaming the request (D-B6).</summary>
        public const int MaxCommandBytes = 65536;

        private const int HotReloadIntervalMs = 2000;
        private const int AuditRotateBytes = 5 * 1024 * 1024;
        private const int SnapshotActiveWindowMs = GameSnapshot.ActivityWindowMs;
        private const int DefaultToolTimeoutMs = 30000;

        internal static BridgePlugin Instance;
        internal static ManualLogSource Log;

        /// <summary>Game root, e.g. C:\...\Dyson Sphere Program (derived from Application.dataPath).</summary>
        internal static string GameRoot;

        private ConfigEntry<int> _port;
        private ConfigEntry<string> _token;
        private ConfigEntry<bool> _allowWrites;
        private ConfigEntry<int> _snapshotEveryFrames;
        private ConfigEntry<bool> _auditLogToFile;
        private ConfigEntry<bool> _keepRunningInBackground;
        private ConfigEntry<bool> _muteInBackground;
        private ConfigEntry<bool> _backgroundOnStartup;
        private ConfigEntry<string> _autoLoadSave;
        private ConfigEntry<bool> _autoLoadOnce;
        private ConfigEntry<string> _allowedSavePrefixes;

        private bool _autoLoadFired;
        private int _autoLoadStableFrames;

        private HttpListener _listener;
        private Thread _listenerThread;
        private volatile bool _started;
        private volatile bool _stopping;

        private int _frameCounter;
        private long _frameCounterLong;
        private int _snapshotInterval = GameSnapshot.RefreshEveryFrames;
        private int _snapshotFrameCounter;
        private bool _everBuilt;
        private bool _lastLoadedSeen;

        private GameToolDispatcher _dispatcher;
        private readonly ConcurrentDictionary<string, PendingToolCall> _pending =
            new ConcurrentDictionary<string, PendingToolCall>(StringComparer.Ordinal);

        /// <summary>Stopwatch-based timestamp of the last authenticated HTTP request (for snapshot gating).</summary>
        private long _lastHttpActivityMs;

        /// <summary>Fallback channel for main-thread work (always drained in Update).</summary>
        private static readonly ConcurrentQueue<Action> MainQueue = new ConcurrentQueue<Action>();

        private int _pid;
        private bool _runtimeFileWritten;
        private string _startedAtUtc;

        private long _lastHotReloadCheckMs;
        private string _configStamp;
        private bool _configWatchUnavailable;

        private bool _auditLockWarningDone;

        private static readonly object AuditFileGate = new object();

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            _pid = Process.GetCurrentProcess().Id;
            _startedAtUtc = DateTime.UtcNow.ToString("o");

            GameRoot = ResolveGameRoot();
            GameSnapshot.CaptureUnityVersion();

            _port = Config.Bind("Bridge", "Port", 17890,
                "本地监听端口；只绑 127.0.0.1（改端口后 MCP server 无需改配置，它读 runtime.json）");
            _token = Config.Bind("Bridge", "Token", "",
                "共享密钥；留空则每次启动随机生成（写入 %LOCALAPPDATA%\\DSPBridge\\runtime.json）");
            _allowWrites = Config.Bind("Bridge", "AllowWrites", false,
                "L1 可逆写操作总开关（set_pause / dev_take_item / game_step_ticks）。默认 false = 只读；改文件后约 2 秒热加载，无需重启");
            _snapshotEveryFrames = Config.Bind("Bridge", "SnapshotEveryFrames", GameSnapshot.RefreshEveryFrames,
                "只读快照刷新间隔（帧）。30 ≈ 0.5 秒 @60fps；仅最近 30 秒有 HTTP 活跃时才刷新");
            _auditLogToFile = Config.Bind("Bridge", "AuditLogToFile", true,
                "把每个命令追加到 BepInEx\\DspBridge-audit.log（token 会被抹掉；>5MB 轮转为 .1）");
            _keepRunningInBackground = Config.Bind("Bridge", "KeepRunningInBackground", true,
                "后台常驻保活：Harmony Postfix 接管 DSPGame.DetermineProgramStateInBackground 强制保持 Application.runInBackground=true（~2s 热加载）");
            _muteInBackground = Config.Bind("Bridge", "MuteInBackground", true,
                "窗口失焦时自动静音，避免后台打扰（~2s 热加载）");
            _backgroundOnStartup = Config.Bind("Bridge", "BackgroundOnStartup", false,
                "冷启动首帧完成后自动窗口化并无焦点置底（SWP_NOACTIVATE），减少前台打扰");
            _autoLoadSave = Config.Bind("Bridge", "AutoLoadSave", "",
                "启动后自动读档目标：留空关闭；latest=最新有效档；continue=原版继续；或显式存档名");
            _autoLoadOnce = Config.Bind("Bridge", "AutoLoadOnce", true,
                "AutoLoadSave 是否仅在启动首次进入主菜单后触发一次（防止退回主菜单时被强拉回档）");
            _allowedSavePrefixes = Config.Bind("Bridge", "AllowedSavePrefixes", "test_,qs_,mh_,pse_,mut_,py_,rs_,md_,_bridge_",
                "save_game 允许写入的测试存档前缀白名单（逗号分隔，大小写不敏感；~2s 热加载）");

            if (string.IsNullOrEmpty(_token.Value))
            {
                _token.Value = System.Guid.NewGuid().ToString("N");
                Config.Save();
                Log.LogInfo("[DspBridge] 已生成新的共享 token 并保存到配置。");
            }

            CommandRouter.AllowWrites = _allowWrites.Value;
            CommandRouter.SecretToRedact = _token.Value;
            ApplyBackgroundAndSaveConfig();
            _snapshotInterval = _snapshotEveryFrames.Value <= 0 ? GameSnapshot.RefreshEveryFrames : _snapshotEveryFrames.Value;

            _configStamp = ReadConfigStamp(out _configWatchUnavailable);
            _lastHotReloadCheckMs = NowMs();

            _dispatcher = new GameToolDispatcher(Logger);
            DspToolRuntime.RegisterAll(_dispatcher);

            DspBridge.Tools.BackgroundControl.InstallHarmonyPatches(Logger);

            ModPerfSampler.Reset();
            ModExceptionLog.Start();

            // Log the process id, never the token.
            Log.LogInfo($"[DspBridge] 配置就绪 pid={_pid} 端口={_port.Value} writes={_allowWrites.Value} " +
                        $"gameRoot={GameRoot}（HTTP 活跃窗口 {SnapshotActiveWindowMs / 1000}s；AllowWrites 热加载 ~2s；监听器与首次主线程投递都推迟到首帧之后）");
        }

        /// <summary>
        /// Deferred start + per-frame work. Everything that touches Unity/game objects runs here.
        /// </summary>
        private void Update()
        {
            if (!_started)
            {
                _started = true;
                GameSnapshot.CaptureUnityVersion();
                StartHttpServer();
            }

            // 1) Main-thread work posted by HTTP threads (tool Begin, write ops, cancellations).
            DrainMainQueue();

            // 1.5) Background keep-alive / mute / startup backgrounding.
            DspBridge.Tools.BackgroundControl.TickFrame(Log);

            // 1.6) Optional AutoLoadSave after VFPreload completes.
            AutoLoadTick();

            // 2) Advance per-frame tool jobs. Budget 6 ms so a slow export cannot stall a frame.
            try
            {
                if (_dispatcher != null) _dispatcher.Tick(6, OnToolDone);
            }
            catch (Exception ex)
            {
                Log.LogWarning($"[DspBridge] 工具调度异常（保留桥接）：{ex.Message}");
            }

            // 3) Performance sampler (cheap; feeds get_perf).
            ModPerfSampler.Tick(ref _frameCounterLong);

            // 4) AllowWrites hot reload (~2 s).
            HotReloadTick();

            // 5) Snapshot refresh: only while HTTP was active recently (doc 8.2).
            SnapshotTick();
        }

        private void OnDestroy() => Shutdown("OnDestroy");

        private void OnApplicationQuit() => Shutdown("OnApplicationQuit");

        private void Shutdown(string reason)
        {
            if (_stopping) return;
            _stopping = true;

            try { _listener?.Stop(); _listener?.Close(); }
            catch (Exception) { }

            try { _dispatcher?.CancelAll("shutdown"); }
            catch (Exception) { }

            // Wake any HTTP thread still waiting on a pending tool call.
            foreach (var kv in _pending)
            {
                PendingToolCall pending;
                if (_pending.TryRemove(kv.Key, out pending))
                {
                    pending.TryComplete("{\"error\":\"shutting_down\"}");
                }
            }

            try { ModExceptionLog.Stop(); } catch (Exception) { }

            Log?.LogInfo($"[DspBridge] 已停止 HTTP 监听与工具调度（{reason}）。");
            DeleteRuntimeFile();
        }

        // ------------------------------------------------------------------ snapshot gating

        internal static void ForceSnapshotRefresh()
        {
            var instance = Instance;
            if (instance == null) return;
            try
            {
                var json = GameSnapshot.BuildStateJson();
                SnapshotHolder.Value = json;
                instance._everBuilt = true;
                instance._lastLoadedSeen = GameMain.data != null;
                instance._snapshotFrameCounter = 0;
            }
            catch (Exception ex)
            {
                Log?.LogWarning($"[DspBridge] 强制刷新快照失败：{ex.Message}");
            }
        }

        private void ApplyBackgroundAndSaveConfig()
        {
            DspBridge.Tools.BackgroundControl.KeepRunningInBackground = _keepRunningInBackground.Value;
            DspBridge.Tools.BackgroundControl.MuteInBackground = _muteInBackground.Value;
            DspBridge.Tools.BackgroundControl.BackgroundOnStartup = _backgroundOnStartup.Value;
            DspBridge.Tools.SaveTools.SetAllowedPrefixes(_allowedSavePrefixes.Value);
        }

        private void AutoLoadTick()
        {
            var target = _autoLoadSave != null ? _autoLoadSave.Value : "";
            if (string.IsNullOrWhiteSpace(target)) return;
            if (_autoLoadOnce.Value && _autoLoadFired) return;

            try
            {
                if (!VFPreload.done || !VFPreload.dbDone || GameMain.isLoading)
                {
                    _autoLoadStableFrames = 0;
                    return;
                }
                if (DspBridge.Tools.GameRefs.IsInGame)
                {
                    _autoLoadFired = true;
                    return;
                }
                if (!DSPGame.IsMenuDemo || !DSPGame.MenuDemoLoaded)
                {
                    _autoLoadStableFrames = 0;
                    return;
                }

                _autoLoadStableFrames++;
                if (_autoLoadStableFrames < 3) return;

                _autoLoadFired = true;
                _autoLoadStableFrames = 0;

                if (!DspBridge.Tools.SaveTools.ResolveTargetSave(target, out var resolvedName, out var resolvedFrom, out var errCode, out var errMsg))
                {
                    Log.LogError($"[DspBridge] AutoLoadSave 失败 ({errCode}): target='{target}' - {errMsg}");
                    return;
                }

                if (!DspBridge.Tools.SaveTools.StartLoadSave(resolvedName, discardCurrent: false, sandboxOverride: null, out errCode, out errMsg))
                {
                    Log.LogError($"[DspBridge] AutoLoadSave 启动读档失败 ({errCode}): '{resolvedName}' - {errMsg}");
                    return;
                }

                Log.LogInfo($"[DspBridge] AutoLoadSave 已自动发起读档：'{resolvedName}' (from={resolvedFrom}, config='{target}')");
            }
            catch (Exception ex)
            {
                _autoLoadFired = true;
                Log.LogError($"[DspBridge] AutoLoadSave 异常：{ex.Message}");
            }
        }

        internal static void TouchHttpActivity()
        {
            var instance = Instance;
            if (instance == null) return;
            Interlocked.Exchange(ref instance._lastHttpActivityMs, NowMs());
        }

        private void SnapshotTick()
        {
            var now = NowMs();
            var active = now - Interlocked.Read(ref _lastHttpActivityMs) <= SnapshotActiveWindowMs;
            var loadedNow = false;
            try { loadedNow = GameMain.data != null; } catch (Exception) { }
            var becameLoaded = loadedNow && !_lastLoadedSeen;
            _lastLoadedSeen = loadedNow;

            var force = !_everBuilt || becameLoaded;
            if (!active && !force) return;   // idle > 30 s: do not burn main-thread time on snapshots

            _snapshotFrameCounter++;
            if (!force && _snapshotFrameCounter < _snapshotInterval) return;
            _snapshotFrameCounter = 0;

            try
            {
                // Rebuilt on the main thread, published by whole-string replacement.
                var json = GameSnapshot.BuildStateJson();
                SnapshotHolder.Value = json;
                _everBuilt = true;
            }
            catch (Exception ex)
            {
                Log.LogWarning($"[DspBridge] 快照刷新失败（保留上一份，HTTP 照常返回）：{ex.Message}");
            }
        }

        // ------------------------------------------------------------------ hot reload

        private void HotReloadTick()
        {
            if (_configWatchUnavailable) return;
            var now = NowMs();
            if (now - Interlocked.Read(ref _lastHotReloadCheckMs) < HotReloadIntervalMs) return;
            Interlocked.Exchange(ref _lastHotReloadCheckMs, now);

            try
            {
                var stamp = ReadConfigStamp(out _configWatchUnavailable);
                if (_configWatchUnavailable || string.Equals(stamp, _configStamp, StringComparison.Ordinal)) return;
                _configStamp = stamp;

                Config.Reload();
                var newWrites = _allowWrites.Value;
                var newToken = _token.Value;
                var prevBg = DspBridge.Tools.BackgroundControl.KeepRunningInBackground;
                var prevMute = DspBridge.Tools.BackgroundControl.MuteInBackground;
                var prevPrefixes = string.Join(",", DspBridge.Tools.SaveTools.GetAllowedPrefixes());

                ApplyBackgroundAndSaveConfig();

                var newPrefixes = string.Join(",", DspBridge.Tools.SaveTools.GetAllowedPrefixes());
                var changed = newWrites != CommandRouter.AllowWrites
                              || (!string.IsNullOrEmpty(newToken) && newToken != CommandRouter.SecretToRedact);
                var extraChanged = prevBg != DspBridge.Tools.BackgroundControl.KeepRunningInBackground
                                   || prevMute != DspBridge.Tools.BackgroundControl.MuteInBackground
                                   || prevPrefixes != newPrefixes;

                CommandRouter.AllowWrites = newWrites;
                if (!string.IsNullOrEmpty(newToken)) CommandRouter.SecretToRedact = newToken;

                if (changed || extraChanged)
                {
                    Log.LogInfo($"[DspBridge] 配置热加载：AllowWrites={newWrites}, KeepRunningInBackground={_keepRunningInBackground.Value}, MuteInBackground={_muteInBackground.Value}（~2s 生效，无需重启）");
                    if (changed) WriteRuntimeFile(_port.Value);
                }
            }
            catch (Exception ex)
            {
                Log.LogWarning($"[DspBridge] 配置热加载检查失败（稍后重试）：{ex.Message}");
            }
        }

        private string ReadConfigStamp(out bool unavailable)
        {
            unavailable = false;
            try
            {
                var path = Config.ConfigFilePath;
                if (string.IsNullOrEmpty(path)) { unavailable = true; return null; }
                var info = new FileInfo(path);
                if (!info.Exists) return "";
                return info.LastWriteTimeUtc.Ticks.ToString() + ":" + info.Length.ToString();
            }
            catch (Exception)
            {
                unavailable = true;
                return null;
            }
        }

        // ------------------------------------------------------------------ HTTP server

        private void DeleteRuntimeFile()
        {
            if (!_runtimeFileWritten) return;
            try
            {
                var path = RuntimeFile.FilePath;
                if (!File.Exists(path)) return;

                var text = File.ReadAllText(path);
                var owner = System.Text.RegularExpressions.Regex.Match(text, "\"pid\"\\s*:\\s*(-?\\d+)");
                if (!owner.Success || owner.Groups[1].Value != _pid.ToString()) return;

                File.Delete(path);
                Log?.LogInfo("[DspBridge] 已删除 runtime.json（本进程正常退出）。");
            }
            catch (Exception ex)
            {
                Log?.LogWarning($"[DspBridge] 删除 runtime.json 失败（下次启动会覆盖，无害）：{ex.Message}");
            }
        }

        private void StartHttpServer()
        {
            var port = _port.Value;
            if (port <= 0 || port > 65535)
            {
                Log.LogError($"[DspBridge] 端口 {port} 非法，监听未启动。");
                return;
            }

            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");

            try
            {
                _listener.Start();
            }
            catch (Exception ex)
            {
                Log.LogError($"[DspBridge] 端口 {port} 绑定失败（可能被另一个游戏实例或其它程序占用）：{ex.Message}");
                _listener = null;
                return;
            }

            _listenerThread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "DspBridge.Http"
            };
            _listenerThread.Start();

            Log.LogInfo($"[DspBridge] 已监听 http://127.0.0.1:{port}/ （快照 + /command；dispatcher 工具已注册）");
            WriteRuntimeFile(port);
        }

        private void Loop()
        {
            while (!_stopping)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = _listener.GetContext();
                }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }
                catch (Exception ex)
                {
                    Log.LogWarning($"[DspBridge] 接受连接异常：{ex.Message}");
                    continue;
                }

                ThreadPool.QueueUserWorkItem(_ => Handle(ctx));
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            try
            {
                if (!Auth(ctx))
                {
                    Respond(ctx, 401, "{\"error\":\"unauthorized\"}");
                    return;
                }

                TouchHttpActivity();

                var path = ctx.Request.Url?.AbsolutePath?.TrimEnd('/') ?? "";
                var method = ctx.Request.HttpMethod?.ToUpperInvariant() ?? "GET";
                if (path.Length == 0) path = "/";

                switch (path)
                {
                    case "/":
                    case "/health":
                        // Pure liveness from cached values; safe on this thread even mid-load.
                        Respond(ctx, 200, GameSnapshot.HealthJson());
                        return;

                    case "/state":
                    case "/snapshot":
                    {
                        var body = SnapshotHolder.Value;
                        if (string.IsNullOrEmpty(body)) body = "{}";
                        Respond(ctx, 200, body);
                        return;
                    }

                    case "/command":
                        HandleCommand(ctx, method);
                        return;

                    default:
                        Respond(ctx, 404, "{\"error\":\"not_found\",\"hint\":\"/health /state /command\"}");
                        return;
                }
            }
            catch (Exception ex)
            {
                Log.LogError($"[DspBridge] 请求处理失败：{ex}");
                try { Respond(ctx, 500, "{\"error\":\"handler_failure\"}"); } catch { /* client gone */ }
            }
        }

        private void HandleCommand(HttpListenerContext ctx, string method)
        {
            if (method != "POST")
            {
                Respond(ctx, 200, "{\"error\":\"method_not_allowed\",\"hint\":\"POST /command\"}");
                return;
            }

            // D-B6: stream the body and enforce a BYTE cap while reading (old code buffered the
            // whole request as a string before checking 65536 chars).
            string payload;
            bool tooLarge;
            payload = ReadBodyLimited(ctx.Request.InputStream, MaxCommandBytes, out tooLarge);
            if (tooLarge)
            {
                var over = "{\"error\":\"payload_too_large\",\"hint\":\"POST /command body must be <= " + MaxCommandBytes + " bytes\"}";
                CommandRouter.RecordCall("(oversize)", "(body > " + MaxCommandBytes + " bytes)", over, 0);
                Respond(ctx, 200, over);
                return;
            }

            var req = Json.Parse(payload);
            if (req == null || !req.IsObject)
            {
                var bad = CommandRouter.Execute(payload);   // records the invalid call, returns bad_json
                Respond(ctx, 200, bad);
                return;
            }

            var op = req["op"].AsString();
            var args = req["args"].IsObject ? req["args"] : req;
            var route = CommandRouter.Classify(op);

            if (route == OpRoute.Tool)
            {
                if (DspToolCatalog.IsWriteTool(op) && !CommandRouter.AllowWrites)
                {
                    var gate = new JsonObject()
                        .Add("error", "writes_disabled")
                        .Add("op", op)
                        .Add("hint", "L1 write ops are off by default; set [Bridge] AllowWrites = true in "
                                   + "BepInEx\\config\\org.yourname.dspbridge.cfg (hot-reloaded within ~2 s, no restart needed)")
                        .ToString();
                    CommandRouter.RecordCall(op, payload, gate, 0);
                    Respond(ctx, 200, gate);
                    return;
                }

                RunToolAsync(ctx, op, payload);
                return;
            }

            if (route == OpRoute.MainThread)
            {
                if (CommandRouter.IsWriteOp(op) && !CommandRouter.AllowWrites)
                {
                    var gate = CommandRouter.Execute(payload);   // records + returns writes_disabled
                    Respond(ctx, 200, gate);
                    return;
                }

                var started = Stopwatch.StartNew();
                var json = InvokeOnMain(() => CommandRouter.ExecuteMainThread(op, args), 30000);
                started.Stop();
                CommandRouter.RecordCall(op, payload, json, (int)started.ElapsedMilliseconds);
                Respond(ctx, 200, json);
                return;
            }

            if (route == OpRoute.Immediate)
            {
                var json = CommandRouter.ExecuteImmediate(op, args, payload);
                Respond(ctx, 200, json);
                return;
            }

            // Unknown op: let the router produce + record the closed-by-default answer.
            Respond(ctx, 200, CommandRouter.Execute(payload));
        }

        private static string ReadBodyLimited(Stream input, int maxBytes, out bool tooLarge)
        {
            tooLarge = false;
            var buf = new byte[8192];
            var ms = new MemoryStream();
            int read;
            while ((read = input.Read(buf, 0, buf.Length)) > 0)
            {
                if (ms.Length + read > maxBytes)
                {
                    tooLarge = true;
                    return null;
                }
                ms.Write(buf, 0, read);
            }
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        // ------------------------------------------------------------------ dispatcher tool bridge

        private sealed class PendingToolCall
        {
            public string CallId;
            public string Op;
            public string Payload;
            public long StartedMs;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            private int _state;   // 0 pending, 1 completed, 2 timed out
            private string _result;

            public bool IsTimedOut => Volatile.Read(ref _state) == 2;
            public string Result => Volatile.Read(ref _result);

            public bool TryComplete(string json)
            {
                if (IsTimedOut) return false;
                if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return false;
                Volatile.Write(ref _result, json);
                try { Done.Set(); } catch (ObjectDisposedException) { }
                return true;
            }

            public bool TryTimeout()
            {
                return Interlocked.CompareExchange(ref _state, 2, 0) == 0;
            }
        }

        private void RunToolAsync(HttpListenerContext ctx, string op, string payload)
        {
            var startedMs = NowMs();
            var timeoutMs = _dispatcher != null ? _dispatcher.GetTimeoutMs(op) : 0;
            if (timeoutMs <= 0) timeoutMs = DefaultToolTimeoutMs;
            var callId = System.Guid.NewGuid().ToString("N");

            var pending = new PendingToolCall
            {
                CallId = callId,
                Op = op,
                Payload = payload,
                StartedMs = startedMs
            };
            _pending[callId] = pending;

            DspBridge.Tools.JsonValue toolArgs = null;
            try
            {
                var toolReq = DspBridge.Tools.JsonValue.Parse(payload);
                if (toolReq != null)
                {
                    toolArgs = toolReq["args"];
                    if (toolArgs == null || toolArgs.IsNull || !toolArgs.IsObject) toolArgs = toolReq;
                }
            }
            catch (Exception) { }
            if (toolArgs == null) toolArgs = DspBridge.Tools.JsonValue.NewObject();
            EnqueueMain(() => StartToolOnMain(pending, toolArgs, timeoutMs));

            var waitMs = timeoutMs + 2000;
            string json;
            if (pending.Done.Wait(waitMs))
            {
                json = pending.Result;
            }
            else if (pending.TryTimeout())
            {
                json = TimeoutJson();
                // Cancel queued/active work on the main thread. If the Begin action has not run
                // yet, StartToolOnMain sees IsTimedOut and skips it (no late work / "不补刀").
                PendingToolCall ignored;
                _pending.TryRemove(callId, out ignored);
                EnqueueMain(() =>
                {
                    try { if (_dispatcher != null) _dispatcher.CancelCall(callId, "client_timeout"); }
                    catch (Exception) { }
                });
            }
            else
            {
                // Completion won the race right at the deadline.
                pending.Done.Wait(1000);
                json = pending.Result;
            }

            if (string.IsNullOrEmpty(json))
                json = new JsonObject().Add("error", "timeout").Add("op", op)
                    .Add("hint", "工具未在超时内返回（游戏可能卡顿/暂停或正在加载）").ToString();

            PendingToolCall removed;
            _pending.TryRemove(callId, out removed);
            try { pending.Done.Dispose(); } catch (Exception) { }

            CommandRouter.RecordCall(op, payload, json, (int)(NowMs() - startedMs));
            Respond(ctx, 200, json);
        }

        private void StartToolOnMain(PendingToolCall pending, DspBridge.Tools.JsonValue args, int timeoutMs)
        {
            if (pending == null || pending.IsTimedOut) return;   // timeout before we even started: skip
            if (_dispatcher == null)
            {
                pending.TryComplete(new JsonObject().Add("error", "dispatcher_unavailable").ToString());
                return;
            }

            GameToolOutcome outcome = null;
            try
            {
                outcome = _dispatcher.Begin(pending.CallId, pending.Op, args, timeoutMs);
            }
            catch (Exception ex)
            {
                Log.LogWarning($"[DspBridge] 工具启动失败 {pending.Op}: {ex.Message}");
                pending.TryComplete(new JsonObject()
                    .Add("error", "internal").Add("detail", ex.GetType().Name + ": " + ex.Message).ToString());
                return;
            }

            // Begin() returns an outcome on immediate failure; null means the job is scheduled
            // and OnToolDone (dispatcher callback) will complete it later.
            if (outcome != null)
            {
                pending.TryComplete(ToolOutcomeJson(outcome));
            }
        }

        private void OnToolDone(GameToolOutcome outcome)
        {
            if (outcome == null) return;
            PendingToolCall pending;
            if (!_pending.TryGetValue(outcome.CallId ?? "", out pending) || pending == null) return;
            pending.TryComplete(ToolOutcomeJson(outcome));
        }

        private static string ToolOutcomeJson(GameToolOutcome outcome)
        {
            if (outcome == null)
                return new JsonObject().Add("error", "internal").Add("detail", "null outcome").ToString();

            try
            {
                if (outcome.Ok)
                {
                    var data = outcome.Data != null ? outcome.Data.ToJson() : "null";
                    var meta = outcome.Meta != null ? outcome.Meta.ToJson() : "null";
                    return new JsonObject()
                        .Add("schemaVersion", GameSnapshot.SchemaVersion)
                        .Add("ok", true)
                        .Add("tool", outcome.Name)
                        .Add("callId", outcome.CallId)
                        .Add("elapsedMs", outcome.ElapsedMs)
                        .AddIf("summary", outcome.Summary)
                        .Raw("data", data)
                        .Raw("meta", meta)
                        .ToString();
                }

                return new JsonObject()
                    .Add("schemaVersion", GameSnapshot.SchemaVersion)
                    .Add("ok", false)
                    .Add("tool", outcome.Name)
                    .Add("callId", outcome.CallId)
                    .Add("error", string.IsNullOrEmpty(outcome.ErrorCode) ? "tool_error" : outcome.ErrorCode)
                    .Add("detail", outcome.ErrorMessage ?? "")
                    .Raw("meta", outcome.Meta != null ? outcome.Meta.ToJson() : "null")
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("error", "internal").Add("detail", ex.GetType().Name + ": " + ex.Message).ToString();
            }
        }

        // ------------------------------------------------------------------ main-thread dispatch

        internal static void EnqueueMain(Action work)
        {
            if (work == null) return;
            MainQueue.Enqueue(work);
        }

        /// <summary>Constant-time bearer comparison, so the token cannot be probed byte by byte.</summary>
        private bool Auth(HttpListenerContext ctx)
        {
            var header = ctx.Request.Headers["Authorization"];
            var expected = "Bearer " + _token.Value;
            if (header == null || header.Length != expected.Length) return false;

            var diff = 0;
            for (var i = 0; i < header.Length; i++) diff |= header[i] ^ expected[i];
            return diff == 0;
        }

        /// <summary>
        /// Run an action on the Unity main thread and wait for its result. This is for short
        /// write actions only (set_pause / dev_take_item), never for /command as a whole.
        /// Timeout cancels queued work via ResultBox and NEVER re-enqueues ("不补刀").
        /// </summary>
        internal static string InvokeOnMain(Func<string> action, int timeoutMs = 2000)
        {
            if (action == null) return "{\"error\":\"null_action\"}";

            using (var box = new ResultBox())
            {
                Action work = () => { if (!box.TryRun(action)) return; };
                var onMain = false;
                try
                {
                    var helper = ThreadingHelper.Instance;
                    if (helper != null && !helper.InvokeRequired)
                    {
                        work();
                        onMain = true;
                    }
                }
                catch (Exception)
                {
                    // Treat as not on the main thread and fall through to the queue.
                }

                if (!onMain) MainQueue.Enqueue(work);

                if (!box.Wait(timeoutMs))
                {
                    if (box.TryCancel()) return TimeoutJson();
                    // Already running when the deadline hit: give it a short grace window.
                    if (!box.Wait(1000)) return TimeoutJson();
                }

                if (box.IsCancelled) return TimeoutJson();
                if (box.Error != null) return "{\"error\":" + Json.Str(box.Error) + "}";
                return box.Value ?? "{\"error\":\"empty_result\"}";
            }
        }

        private static string TimeoutJson()
        {
            return "{\"error\":\"timeout\",\"hint\":\"主线程未在超时内响应：游戏可能卡顿、正在加载，或窗口失去焦点被 Unity 暂停\"}";
        }

        private static void DrainMainQueue()
        {
            while (MainQueue.TryDequeue(out var a))
            {
                try { a(); }
                catch (Exception ex) { Log?.LogError($"[DspBridge] 队列动作异常：{ex}"); }
            }
        }

        private void Respond(HttpListenerContext ctx, int status, string json)
        {
            try
            {
                var buf = Encoding.UTF8.GetBytes(json ?? "{}");
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = buf.Length;
                ctx.Response.OutputStream.Write(buf, 0, buf.Length);
            }
            catch (Exception ex)
            {
                Log.LogWarning($"[DspBridge] 回写响应失败：{ex.Message}");
            }
            finally
            {
                try { ctx.Response.Close(); } catch { /* client already gone */ }
            }
        }

        // ------------------------------------------------------------------ runtime.json (atomic, D-B6)

        private void WriteRuntimeFile(int port)
        {
            try
            {
                var dir = RuntimeFile.DirPath;
                Directory.CreateDirectory(dir);

                var json = new JsonObject()
                    .Add("pid", _pid)
                    .Add("port", port)
                    .Add("token", _token.Value)
                    .Add("schemaVersion", GameSnapshot.SchemaVersion)
                    .Add("gameRoot", GameRoot)
                    .Add("allowWrites", CommandRouter.AllowWrites)
                    .Add("unityVersion", GameSnapshot.UnityVersion)
                    .Add("bridgeVersion", Version)
                    .Add("startedAt", _startedAtUtc)
                    .Add("updatedAt", DateTime.UtcNow.ToString("o"))
                    .ToString();

                var path = RuntimeFile.FilePath;
                var tmp = path + "." + _pid.ToString() + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));

                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(tmp, path, null);
                    }
                    catch (Exception)
                    {
                        // Fallback for filesystems where Replace is unavailable.
                        File.Delete(path);
                        File.Move(tmp, path);
                    }
                }
                else
                {
                    File.Move(tmp, path);
                }

                _runtimeFileWritten = true;
                Log.LogInfo($"[DspBridge] 运行时信息已原子写入 {path}");
            }
            catch (Exception ex)
            {
                Log.LogWarning($"[DspBridge] 写 runtime.json 失败（MCP server 将无法自动发现端口/token）：{ex.Message}");
            }
        }

        private static string ResolveGameRoot()
        {
            try
            {
                var dataPath = Application.dataPath;
                if (!string.IsNullOrEmpty(dataPath))
                {
                    var parent = Directory.GetParent(dataPath);
                    if (parent != null) return parent.FullName;
                }
            }
            catch (Exception) { }

            try
            {
                var asmDir = Path.GetDirectoryName(typeof(BridgePlugin).Assembly.Location);
                var plugins = Directory.GetParent(asmDir)?.Parent;
                var gameRoot = plugins?.Parent;
                if (gameRoot != null) return gameRoot.FullName;
            }
            catch (Exception) { }

            return AppDomain.CurrentDomain.BaseDirectory;
        }

        // ------------------------------------------------------------------ audit file (rotating, D-B6)

        /// <summary>Writes the audit trail next to the BepInEx log (token redacted, 5 MB rotation).</summary>
        internal static void AppendAuditFile(string line)
        {
            try
            {
                var instance = Instance;
                if (instance == null || !instance._auditLogToFile.Value) return;
                var path = Path.Combine(GameRoot, "BepInEx", "DspBridge-audit.log");
                lock (AuditFileGate)
                {
                    try
                    {
                        var dir = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        var info = new FileInfo(path);
                        if (info.Exists && info.Length >= AuditRotateBytes)
                        {
                            var backup = path + ".1";
                            if (File.Exists(backup)) File.Delete(backup);
                            File.Move(path, backup);
                        }
                    }
                    catch (Exception)
                    {
                        // Rotation failures must not drop the audit line.
                    }
                    File.AppendAllText(path, CommandRouter.Redact(line) + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch (Exception)
            {
                // Auditing must never break the request path.
            }
        }

        private static long NowMs()
        {
            try { return Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency; }
            catch (Exception) { return 0; }
        }
    }

    /// <summary>
    /// Holds the published snapshot string. Kept separate from the plugin instance so the
    /// HTTP thread never dereferences the MonoBehaviour.
    /// </summary>
    internal static class SnapshotHolder
    {
        private static volatile string _value = "{}";
        public static string Value
        {
            get => _value;
            set { if (!string.IsNullOrEmpty(value)) _value = value; }
        }
    }

    /// <summary>Shared discovery file location.</summary>
    internal static class RuntimeFile
    {
        public const string FolderName = "DSPBridge";
        public const string FileName = "runtime.json";

        public static string DirPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderName);

        public static string FilePath => Path.Combine(DirPath, FileName);
    }
}
