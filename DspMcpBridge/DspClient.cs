using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DspMcpBridge;

/// <summary>
/// Information published by the in-game bridge so this process can find it.
/// The bridge rewrites this file every time the game starts (new random token),
/// which is exactly why the MCP server must not cache it for the process lifetime.
/// </summary>
public sealed record DspRuntimeInfo(
    int Port,
    string Token,
    int Pid,
    int SchemaVersion,
    string GameRoot,
    bool AllowWrites,
    DateTimeOffset? StartedAt,
    string BridgeVersion = null);

/// <summary>
/// HTTP client for the in-game bridge.
///
/// Every failure mode is translated into a readable, actionable message rather than a
/// transport exception, because the LLM (not a human reading a stack trace) is the
/// consumer. Specifically, "the game is not running" must come back as an ordinary tool
/// result, not a protocol-level error -- otherwise the whole MCP session looks broken the
/// moment the player closes the game (doc 5.6 step 6).
/// </summary>
public sealed class DspClient
{
    private readonly ILogger<DspClient> _log;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(75) };
    private readonly object _gate = new();

    private DspRuntimeInfo _info;
    private string _lastError;

    public DspClient(ILogger<DspClient> log) => _log = log;

    /// <summary>Where the game writes its discovery file.</summary>
    public static string RuntimeFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DSPBridge", "runtime.json");

    /// <summary>
    /// Candidate discovery paths, in priority order.
    ///
    /// The extra entries exist because this repo's build scripts redirect LOCALAPPDATA into
    /// the workspace; when the game is launched from such a shell the file lands there
    /// instead. Every path is derived at runtime, so the tree can be moved to another
    /// machine, drive or folder and still find the bridge.
    /// </summary>
    public static IEnumerable<string> CandidateRuntimePaths()
    {
        var explicitPath = Environment.GetEnvironmentVariable("DSP_BRIDGE_RUNTIME");
        if (!string.IsNullOrWhiteSpace(explicitPath)) yield return explicitPath;

        yield return RuntimeFilePath;

        // Ask Windows for the profile rather than trusting the LOCALAPPDATA env var, which a
        // parent process may have redirected.
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (!string.IsNullOrWhiteSpace(userProfile))
            yield return Path.Combine(userProfile, "AppData", "Local", "DSPBridge", "runtime.json");

        // Workspace-local redirect used by tools\dspenv.ps1 (fallback only). Derived from
        // this assembly's location: <repo>\DspMcpBridge\bin\Release\net10.0\ -> <repo>.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "localappdata", "DSPBridge", "runtime.json");
            if (File.Exists(candidate)) { yield return candidate; break; }
        }
    }

    /// <summary>True when a discovery file is currently present.</summary>
    public bool HasRuntimeFile => TryLoadRuntimeInfo(out _, out _);

    /// <summary>Schema version reported by the last successful discovery, for diagnostics.</summary>
    public int SchemaVersion => _info?.SchemaVersion ?? 0;

    public bool AllowWrites
    {
        get
        {
            TryLoadRuntimeInfo(out var info, out _);
            return info?.AllowWrites ?? false;
        }
    }

    public string DescribeStatus()
    {
        if (TryLoadRuntimeInfo(out var info, out var why))
            return $"bridge found on port {info!.Port} (pid {info.Pid}, schemaVersion {info.SchemaVersion})";
        return why ?? "bridge not found";
    }

    /// <summary>
    /// Loads the discovery file. Candidate paths are de-duplicated (LOCALAPPDATA and
    /// USERPROFILE usually point at the same file) and ALL candidates are inspected:
    /// a dead/stale runtime.json for an old game process no longer shadows a live file
    /// further down the list (D-B5). A candidate whose PID is alive wins.
    /// </summary>
    private bool TryLoadRuntimeInfo(out DspRuntimeInfo info, out string reason)
    {
        info = null;
        reason = null;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var valid = new List<DspRuntimeInfo>();
        string lastReason = null;

        foreach (var path in CandidateRuntimePaths())
        {
            if (string.IsNullOrWhiteSpace(path)) continue;

            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { full = path; }
            if (!seen.Add(full)) continue;

            try
            {
                if (!File.Exists(full)) continue;

                // UTF-8 explicitly, for the same reason as StubMode.Read: the bridge writes
                // runtime.json with a UTF-8 (no BOM) encoder and can contain non-ASCII paths
                // such as gameRoot.
                using var doc = JsonDocument.Parse(File.ReadAllText(full, System.Text.Encoding.UTF8));
                var root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("port", out var portEl) || portEl.ValueKind != JsonValueKind.Number
                    || !root.TryGetProperty("token", out var tokenEl) || tokenEl.ValueKind != JsonValueKind.String)
                {
                    lastReason = $"{full} exists but has no port/token (schema drift?)";
                    continue;
                }

                var pid = root.TryGetProperty("pid", out var pidEl) && pidEl.ValueKind == JsonValueKind.Number ? pidEl.GetInt32() : 0;
                var schema = root.TryGetProperty("schemaVersion", out var svEl) && svEl.ValueKind == JsonValueKind.Number ? svEl.GetInt32() : 0;
                var gameRoot = root.TryGetProperty("gameRoot", out var grEl) && grEl.ValueKind == JsonValueKind.String ? grEl.GetString() : null;
                var allowWrites = root.TryGetProperty("allowWrites", out var awEl) && awEl.ValueKind == JsonValueKind.True;
                var bridgeVersion = root.TryGetProperty("bridgeVersion", out var bvEl) && bvEl.ValueKind == JsonValueKind.String ? bvEl.GetString() : null;
                DateTimeOffset? startedAt = null;
                if (root.TryGetProperty("startedAt", out var saEl) && saEl.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(saEl.GetString(), out var parsed))
                    startedAt = parsed;

                valid.Add(new DspRuntimeInfo(portEl.GetInt32(), tokenEl.GetString(), pid, schema, gameRoot, allowWrites, startedAt, bridgeVersion));
            }
            catch (Exception ex)
            {
                lastReason = $"could not read {full}: {ex.Message}";
            }
        }

        if (valid.Count == 0)
        {
            reason = lastReason;
            return false;
        }

        // Prefer a candidate whose game process is actually alive; fall back to the first
        // valid candidate (Resolve() then produces the actionable "process exited" error).
        foreach (var candidate in valid)
        {
            if (candidate.Pid > 0 && IsProcessAlive(candidate.Pid))
            {
                info = candidate;
                _lastError = null;
                return true;
            }
        }

        info = valid[0];
        _lastError = null;
        return true;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns the discovery info, refreshing from disk first so a restarted game is picked
    /// up automatically (and a stale pid is detected).
    /// </summary>
    private DspRuntimeInfo Resolve()
    {
        if (!TryLoadRuntimeInfo(out var info, out var reason))
        {
            lock (_gate) { _info = null; _lastError = reason; }
            throw new DspUnavailableException(
                "游戏未运行：没有找到 %LOCALAPPDATA%\\DSPBridge\\runtime.json。\n" +
                "请先启动戴森球计划，并确认 DspBridge 插件已加载（BepInEx\\LogOutput.log 里搜 [DspBridge]）。\n" +
                $"（查询过的路径：{string.Join("; ", CandidateRuntimePaths())}）" +
                (reason is null ? "" : $"\n最后原因：{reason}"));
        }

        if (info.Pid > 0 && !IsProcessAlive(info.Pid))
        {
            throw new DspUnavailableException(
                $"runtime.json 指向的进程 {info.Pid} 已退出，游戏可能刚刚关闭（或这是旧的 runtime.json）。请重新启动游戏。");
        }

        lock (_gate) { _info = info; }
        return info;
    }

    /// <summary>GET /health -- cheapest liveness probe; no Unity access in the game process.</summary>
    public Task<string> HealthAsync(CancellationToken ct)
    {
        var stub = StubMode.Read("get_health");
        if (stub is not null) return Task.FromResult(EnsureJson(stub, HttpStatusCode.OK));
        return SendAuthorizedAsync(HttpMethod.Get, "/health", null, ct);
    }

    /// <summary>GET /state -- the main-thread snapshot; never blocks the game.</summary>
    public Task<string> StateAsync(CancellationToken ct)
    {
        var stub = StubMode.Read("get_state");
        if (stub is not null) return Task.FromResult(EnsureJson(stub, HttpStatusCode.OK));
        return SendAuthorizedAsync(HttpMethod.Get, "/state", null, ct);
    }

    /// <summary>POST /command -- dispatch an op. Business errors come back as JSON, not exceptions.</summary>
    public Task<string> CommandAsync(string op, object args, CancellationToken ct)
    {
        var stub = StubMode.Read(op);
        // The stub is validated exactly like a real response would be, otherwise the
        // malformed-payload path could only be tested by hijacking a real port.
        if (stub is not null) return Task.FromResult(EnsureJson(stub, HttpStatusCode.OK));

        var payload = new Dictionary<string, object>(StringComparer.Ordinal) { ["op"] = op };
        if (args is not null) payload["args"] = args;
        return SendAuthorizedAsync(HttpMethod.Post, "/command", payload, ct);
    }

    /// <summary>
    /// Shared authorized request path (D-B5): one 401 retry after re-reading runtime.json
    /// (the token rotates on every game start), using-disposal of every request, and a
    /// readable error for non-2xx JSON responses.
    /// </summary>
    private async Task<string> SendAuthorizedAsync(HttpMethod method, string path, object payload, CancellationToken ct)
    {
        var info = Resolve();
        using var resp = await SendOnceAsync(info, method, path, payload, ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            _log.LogInformation("得到 401，重新读取 runtime.json 后重试一次（游戏可能已重启，token 已轮换）。");
            var refreshed = Resolve();
            using var retry = await SendOnceAsync(refreshed, method, path, payload, ct).ConfigureAwait(false);
            var retryBody = await retry.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (retry.StatusCode == HttpStatusCode.Unauthorized)
                throw new DspUnavailableException(
                    "鉴权失败（401）：runtime.json 里的 token 与游戏内插件不一致。" +
                    "游戏可能正在切换存档，或 runtime.json 是另一个实例写的。请重试，或重启游戏。");
            EnsureJson(retryBody, retry.StatusCode);
            if (!retry.IsSuccessStatusCode) throw HttpFailure(retry.StatusCode, retryBody);
            return retryBody;
        }

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        EnsureJson(body, resp.StatusCode);
        if (!resp.IsSuccessStatusCode) throw HttpFailure(resp.StatusCode, body);
        return body;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(DspRuntimeInfo info, HttpMethod method, string path, object payload, CancellationToken ct)
    {
        var uri = $"http://127.0.0.1:{info.Port}{path}";
        using var req = new HttpRequestMessage(method, uri);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + info.Token);
        if (payload is not null) req.Content = JsonContent.Create(payload);
        return await SendAsync(req, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _lastError = ex.Message;
            throw new DspUnavailableException(
                $"无法连接游戏内桥接（{req.RequestUri}）：{ex.Message}\n" +
                "常见原因：游戏已退出；游戏正在加载画面；端口被另一个程序占用。" +
                "请确认游戏正在运行且已进入存档。", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _lastError = ex.Message;
            throw new DspUnavailableException(
                "请求超时（75 秒）。游戏可能严重卡顿、正在读档，或窗口失焦被 Unity 暂停。" +
                "请确认游戏侧 [Bridge] KeepRunningInBackground = true 或切回游戏窗口后重试。", ex);
        }
    }

    private static DspUnavailableException HttpFailure(HttpStatusCode status, string body)
    {
        var snippet = (body ?? string.Empty).Trim();
        if (snippet.Length > 300) snippet = snippet[..300] + "...";
        return new DspUnavailableException($"桥接返回 HTTP {(int)status}：{snippet}");
    }

    private static string EnsureJson(string body, HttpStatusCode status)
    {
        if (string.IsNullOrWhiteSpace(body))
            throw new DspUnavailableException($"桥接返回了空响应（HTTP {(int)status}）。游戏可能正在退出。");

        // Guards against something that is NOT our bridge answering on that port: a stale
        // runtime.json pointing at a recycled port would otherwise feed the model an HTML
        // error page or a fragment of unrelated output.
        var trimmed = body.TrimStart();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
            throw new DspUnavailableException(
                $"桥接返回了非 JSON 内容（HTTP {(int)status}）：{trimmed[..Math.Min(120, trimmed.Length)]}\n" +
                "该端口可能被其它程序占用，或 runtime.json 指向了错误的实例。");

        try
        {
            using var _ = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new DspUnavailableException(
                $"桥接返回的内容不是合法 JSON（HTTP {(int)status}）：{ex.Message}\n" +
                "游戏可能正在写入过程中被查询，或端口被其它程序占用。重试一次；" +
                "若持续失败，用 dsp_tail_log 查看 BepInEx 日志。", ex);
        }

        return body;
    }

    /// <summary>Raised for conditions the user can act on; rendered as a tool error, not a crash.</summary>
    public sealed class DspUnavailableException : Exception
    {
        public DspUnavailableException(string message) : base(message) { }
        public DspUnavailableException(string message, Exception inner) : base(message, inner) { }
    }
}

/// <summary>
/// File-backed fake bridge.
///
/// Setting <c>DSP_BRIDGE_STUB=&lt;json file&gt;</c> makes every call read a canned response
/// from that file instead of talking to the game. This exists so the whole MCP layer can be
/// verified end to end (handshake, tools/list, tools/call, error text) without a running
/// game -- the acceptance checklist needs an offline path anyway.
/// </summary>
internal static class StubMode
{
    public static string Path => Environment.GetEnvironmentVariable("DSP_BRIDGE_STUB");

    public static bool Enabled => !string.IsNullOrWhiteSpace(Path);

    public static string Read(string op)
    {
        if (!Enabled) return null;

        try
        {
            // Read as UTF-8 explicitly: File.ReadAllText would fall back to the system ANSI
            // code page (gb2312 here), turning every Chinese planet name into mojibake.
            using var doc = JsonDocument.Parse(File.ReadAllText(Path, System.Text.Encoding.UTF8));
            var root = doc.RootElement;

            // Verbatim escape hatch, checked first.
            if (root.TryGetProperty("_raw", out var rawSection) && rawSection.ValueKind == JsonValueKind.Object
                && rawSection.TryGetProperty(op, out var rawValue))
                return rawValue.GetString();

            if (root.TryGetProperty(op, out var picked))
                return picked.GetRawText();

            if (root.TryGetProperty("_default", out var fallback))
                return fallback.GetRawText();

            return null;
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = "stub_read_failed", detail = ex.Message, path = Path });
        }
    }
}
