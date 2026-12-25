using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace DspBridge.Tools
{
    /// <summary>
    /// Main-thread performance sampler. Updated from BridgePlugin.Update (cheap, no
    /// allocation in steady state) so the HTTP thread can answer get_perf without ever
    /// touching UnityEngine.Time / GameMain off the main thread.
    /// </summary>
    internal static class ModPerfSampler
    {
        private static readonly object Gate = new object();
        private static long _frames;
        private static float _lastSampleTime;
        private static long _lastSampleFrames;
        private static long _lastSampleTick;
        private static float _lastUpdateTime;
        private static float _maxUpdateGapMs;
        private static double _fps;
        private static double _ups;
        private static int _fpsWindowFrames;
        private static long _sampleAtMs;
        private static long _gameTick;
        private static bool _paused;
        private static int _tickPerSec;
        private static bool _gameLoaded;

        public static void Reset()
        {
            lock (Gate)
            {
                _frames = 0;
                _fps = 0;
                _ups = 0;
                _maxUpdateGapMs = 0;
                _lastSampleTime = 0f;
                _lastUpdateTime = 0f;
                _lastSampleFrames = 0;
                _lastSampleTick = 0;
                _sampleAtMs = 0;
            }
        }

        /// <summary>Called every frame from Update(). Never throws.</summary>
        public static void Tick(ref long frameCounter)
        {
            try
            {
                var now = Time.realtimeSinceStartup;
                frameCounter++;
                lock (Gate)
                {
                    _frames = frameCounter;
                    if (_lastUpdateTime > 0f)
                    {
                        var gap = (now - _lastUpdateTime) * 1000f;
                        if (gap > _maxUpdateGapMs) _maxUpdateGapMs = gap;
                    }
                    _lastUpdateTime = now;

                    if (_lastSampleTime <= 0f)
                    {
                        _lastSampleTime = now;
                        _lastSampleFrames = frameCounter;
                        _lastSampleTick = GameMain.gameTick;
                        _sampleAtMs = NowMs();
                        _gameTick = _lastSampleTick;
                        _paused = GameMain.isPaused;
                        _tickPerSec = GameMain.tickPerSecI;
                        return;
                    }

                    var elapsed = now - _lastSampleTime;
                    if (elapsed >= 1.0f)
                    {
                        var df = frameCounter - _lastSampleFrames;
                        var dt = GameMain.gameTick - _lastSampleTick;
                        _fps = Math.Round(df / elapsed, 2);
                        _ups = Math.Round(dt / elapsed, 2);
                        _fpsWindowFrames = (int)df;
                        _lastSampleTime = now;
                        _lastSampleFrames = frameCounter;
                        _lastSampleTick = GameMain.gameTick;
                        _sampleAtMs = NowMs();
                        _gameTick = _lastSampleTick;
                        _paused = GameMain.isPaused;
                        _tickPerSec = GameMain.tickPerSecI;
                        _gameLoaded = GameMain.data != null && !(GameMain.instance != null && GameMain.instance.isMenuDemo);
                        _maxUpdateGapMs = 0f;
                    }
                }
            }
            catch (Exception)
            {
                // Sampling must never break the game loop.
            }
        }

        public static string SnapshotJson()
        {
            long frames;
            double fps, ups, maxGap;
            int window;
            long sampleAtMs, tick;
            bool paused, loaded;
            int tps;
            lock (Gate)
            {
                frames = _frames;
                fps = _fps;
                ups = _ups;
                maxGap = _maxUpdateGapMs;
                window = _fpsWindowFrames;
                sampleAtMs = _sampleAtMs;
                tick = _gameTick;
                paused = _paused;
                loaded = _gameLoaded;
                tps = _tickPerSec;
            }

            var ageMs = sampleAtMs > 0 ? Math.Max(0, NowMs() - sampleAtMs) : -1;
            long heap = 0;
            try { heap = GC.GetTotalMemory(false); } catch (Exception) { }
            int g0 = 0, g1 = 0, g2 = 0;
            try
            {
                g0 = GC.CollectionCount(0);
                g1 = GC.CollectionCount(1);
                g2 = GC.CollectionCount(2);
            }
            catch (Exception) { }

            return new JsonObject()
                .Add("schemaVersion", GameSnapshot.SchemaVersion)
                .Add("fps", fps)
                .Add("ups", ups)
                .Add("tickPerSec", (long)tps)
                .Add("frameCount", frames)
                .Add("sampleWindowFrames", window)
                .Add("sampleAgeMs", ageMs)
                .Add("maxUpdateGapMs", Math.Round(maxGap, 2))
                .Add("gameTick", tick)
                .Add("paused", paused)
                .Add("gameLoaded", loaded)
                .Add("gcHeapBytes", heap)
                .Add("gcCollectionsGen0", g0)
                .Add("gcCollectionsGen1", g1)
                .Add("gcCollectionsGen2", g2)
                .Add("unityVersion", GameSnapshot.UnityVersion)
                .Raw("gcCollections", "{\"gen0\":" + g0 + ",\"gen1\":" + g1 + ",\"gen2\":" + g2 + "}")
                .ToString();
        }

        private static long NowMs()
        {
            try { return System.Diagnostics.Stopwatch.GetTimestamp() * 1000L / System.Diagnostics.Stopwatch.Frequency; }
            catch (Exception) { return 0; }
        }
    }

    internal sealed class ExceptionEntry
    {
        public string Kind;
        public string Message;
        public string Stack;
        public int Count;
        public DateTime FirstAtUtc;
        public DateTime LastAtUtc;
    }

    /// <summary>
    /// Aggregates Unity log errors/exceptions using Application.logMessageReceivedThreaded
    /// (fires on arbitrary threads, so everything here is lock-protected and allocates no
    /// Unity objects). Start/Stop are idempotent and paired from BridgePlugin.Awake /
    /// Shutdown so repeated scene loads can never double-subscribe.
    /// </summary>
    internal static class ModExceptionLog
    {
        private const int MaxDistinct = 200;
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, ExceptionEntry> Entries = new Dictionary<string, ExceptionEntry>(StringComparer.Ordinal);
        private static int _started;
        private static long _totalSeen;
        private static long _droppedDistinct;

        public static bool IsStarted => Volatile.Read(ref _started) == 1;
        public static int TrackedDistinct { get { lock (Gate) return Entries.Count; } }

        public static void Start()
        {
            if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;
            try
            {
                Application.logMessageReceivedThreaded += OnLog;
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref _started, 0);
            }
        }

        public static void Stop()
        {
            if (Interlocked.Exchange(ref _started, 0) == 0) return;
            try { Application.logMessageReceivedThreaded -= OnLog; }
            catch (Exception) { }
        }

        private static void OnLog(string condition, string stackTrace, LogType type)
        {
            try
            {
                if (type != LogType.Exception && type != LogType.Error && type != LogType.Assert) return;
                var kind = type == LogType.Exception ? "exception" : (type == LogType.Assert ? "assert" : "error");
                var msg = Shorten(condition, 600);
                var stack = Shorten(stackTrace, 1600);
                var key = kind + "|" + msg + "|" + FirstFrame(stack);

                var now = DateTime.UtcNow;
                lock (Gate)
                {
                    _totalSeen++;
                    ExceptionEntry entry;
                    if (Entries.TryGetValue(key, out entry))
                    {
                        entry.Count++;
                        entry.LastAtUtc = now;
                    }
                    else if (Entries.Count < MaxDistinct)
                    {
                        Entries[key] = new ExceptionEntry
                        {
                            Kind = kind,
                            Message = msg,
                            Stack = stack,
                            Count = 1,
                            FirstAtUtc = now,
                            LastAtUtc = now
                        };
                    }
                    else
                    {
                        _droppedDistinct++;
                    }
                }
            }
            catch (Exception)
            {
                // The log callback must never throw into Unity.
            }
        }

        private static string FirstFrame(string stack)
        {
            if (string.IsNullOrEmpty(stack)) return "";
            var i = stack.IndexOf('\n');
            var line = i >= 0 ? stack.Substring(0, i) : stack;
            return line.Trim();
        }

        private static string Shorten(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }

        public static void ResetForTests()
        {
            lock (Gate) { Entries.Clear(); _totalSeen = 0; _droppedDistinct = 0; }
        }

        public static string QueryJson(DspBridge.JsonValue args)
        {
            var kind = args["kind"].AsString();
            var contains = args["contains"].AsString();
            var limit = args["limit"].AsInt(20);
            if (limit <= 0) limit = 20;
            if (limit > 100) limit = 100;

            List<ExceptionEntry> copied;
            long seen, dropped;
            lock (Gate)
            {
                copied = new List<ExceptionEntry>(Entries.Values);
                seen = _totalSeen;
                dropped = _droppedDistinct;
            }

            var filtered = new List<ExceptionEntry>();
            foreach (var e in copied)
            {
                if (!string.IsNullOrEmpty(kind) && !string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(contains)
                    && (e.Message ?? "").IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0
                    && (e.Stack ?? "").IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                filtered.Add(e);
            }

            filtered.Sort((a, b) =>
            {
                var c = b.Count.CompareTo(a.Count);
                if (c != 0) return c;
                return b.LastAtUtc.CompareTo(a.LastAtUtc);
            });

            var take = Math.Min(limit, filtered.Count);
            var sb = new StringBuilder();
            for (var i = 0; i < take; i++)
            {
                var e = filtered[i];
                if (i > 0) sb.Append(',');
                sb.Append(new JsonObject()
                    .Add("kind", e.Kind)
                    .Add("message", e.Message)
                    .Add("stack", e.Stack)
                    .Add("count", e.Count)
                    .Add("firstAtUtc", e.FirstAtUtc.ToString("o"))
                    .Add("lastAtUtc", e.LastAtUtc.ToString("o"))
                    .ToString());
            }

            return new JsonObject()
                .Add("schemaVersion", GameSnapshot.SchemaVersion)
                .Add("installed", IsStarted)
                .Add("trackedDistinct", copied.Count)
                .Add("totalSeen", seen)
                .Add("droppedDistinct", dropped)
                .Add("matched", filtered.Count)
                .Add("returned", take)
                .Add("truncated", filtered.Count > take)
                .Raw("entries", "[" + sb + "]")
                .ToString();
        }
    }

    /// <summary>MOD-specific read-only diagnostics exposed both as HTTP ops and MCP tools.</summary>
    internal static class ModDiagnostics
    {
        public static string ListPluginsJson(DspBridge.JsonValue args)
        {
            try
            {
                var contains = args["contains"].AsString();
                var limit = args["limit"].AsInt(100);
                if (limit <= 0) limit = 100;
                if (limit > 500) limit = 500;

                Dictionary<string, PluginInfo> infos = null;
                try { infos = Chainloader.PluginInfos; }
                catch (Exception) { }

                var rows = new List<PluginInfo>();
                if (infos != null)
                {
                    foreach (var kv in infos)
                    {
                        var info = kv.Value;
                        if (info == null) continue;
                        var meta = info.Metadata;
                        var guid = meta != null ? meta.GUID : kv.Key;
                        var name = meta != null ? meta.Name : "";
                        if (!string.IsNullOrEmpty(contains))
                        {
                            var hit = (guid ?? "").IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0
                                      || (name ?? "").IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0;
                            if (!hit) continue;
                        }
                        rows.Add(info);
                    }
                }

                rows.Sort((a, b) =>
                {
                    var ga = a.Metadata != null ? a.Metadata.GUID : "";
                    var gb = b.Metadata != null ? b.Metadata.GUID : "";
                    return string.Compare(ga, gb, StringComparison.OrdinalIgnoreCase);
                });

                var take = Math.Min(limit, rows.Count);
                var sb = new StringBuilder();
                for (var i = 0; i < take; i++)
                {
                    var info = rows[i];
                    var meta = info.Metadata;
                    if (i > 0) sb.Append(',');
                    sb.Append(new JsonObject()
                        .Add("guid", meta != null ? meta.GUID : "")
                        .Add("name", meta != null ? meta.Name : "")
                        .Add("version", meta != null && meta.Version != null ? meta.Version.ToString() : "")
                        .Add("typeName", info.Instance != null ? info.Instance.GetType().FullName : "")
                        .Add("location", info.Location)
                        .Add("loaded", info.Instance != null)
                        .ToString());
                }

                return new JsonObject()
                    .Add("schemaVersion", GameSnapshot.SchemaVersion)
                    .Add("available", infos != null)
                    .Add("total", infos != null ? infos.Count : 0)
                    .Add("matched", rows.Count)
                    .Add("returned", take)
                    .Add("truncated", rows.Count > take)
                    .Raw("plugins", "[" + sb + "]")
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("error", ex.GetType().Name).Add("detail", ex.Message).ToString();
            }
        }

        public static string InspectPatchesJson(DspBridge.JsonValue args)
        {
            try
            {
                var typeName = args["typeName"].AsString();
                var methodName = args["methodName"].AsString();
                var ownerContains = args["ownerContains"].AsString();
                var contains = args["contains"].AsString();
                var limit = args["limit"].AsInt(50);
                if (limit <= 0) limit = 50;
                if (limit > 200) limit = 200;

                var methods = Harmony.GetAllPatchedMethods();
                var totalPatched = 0;
                var matched = 0;
                var returned = 0;
                var truncatedCount = 0;
                var sb = new StringBuilder();
                var ownerCounts = new Dictionary<string, int>(StringComparer.Ordinal);

                foreach (var method in methods)
                {
                    if (method == null) continue;
                    totalPatched++;
                    var info = Harmony.GetPatchInfo(method);
                    if (info == null) continue;

                    var declaring = method.DeclaringType;
                    var typeFull = declaring != null ? (declaring.FullName ?? declaring.Name) : "";
                    var sig = Signature(method);

                    if (!string.IsNullOrEmpty(typeName) && typeFull.IndexOf(typeName, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (!string.IsNullOrEmpty(methodName) && method.Name.IndexOf(methodName, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (!string.IsNullOrEmpty(contains)
                        && sig.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0
                        && typeFull.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    var patchRows = new List<string>();
                    var ownersHere = new Dictionary<string, int>(StringComparer.Ordinal);
                    AddPatches(patchRows, info.Prefixes, "prefix", ownerContains, ownersHere);
                    AddPatches(patchRows, info.Postfixes, "postfix", ownerContains, ownersHere);
                    AddPatches(patchRows, info.Transpilers, "transpiler", ownerContains, ownersHere);
                    AddPatches(patchRows, info.Finalizers, "finalizer", ownerContains, ownersHere);

                    if (patchRows.Count == 0) continue;
                    matched++;

                    foreach (var kv in ownersHere)
                    {
                        int c;
                        ownerCounts.TryGetValue(kv.Key, out c);
                        ownerCounts[kv.Key] = c + kv.Value;
                    }

                    if (returned >= limit)
                    {
                        truncatedCount++;
                        continue;
                    }

                    if (returned > 0) sb.Append(',');
                    sb.Append(new JsonObject()
                        .Add("method", sig)
                        .Add("declaringType", typeFull)
                        .Add("methodName", method.Name)
                        .Add("patchCount", patchRows.Count)
                        .Raw("patches", "[" + string.Join(",", patchRows.ToArray()) + "]")
                        .ToString());
                    returned++;
                }

                var ownerSb = new StringBuilder();
                foreach (var kv in ownerCounts)
                {
                    if (ownerSb.Length > 0) ownerSb.Append(',');
                    ownerSb.Append(Json.Str(kv.Key)).Append(':').Append(kv.Value);
                }

                return new JsonObject()
                    .Add("schemaVersion", GameSnapshot.SchemaVersion)
                    .Add("patchedMethodCount", totalPatched)
                    .Add("matched", matched)
                    .Add("returned", returned)
                    .Add("truncated", truncatedCount > 0 || matched > returned)
                    .Raw("patchOwners", "{" + ownerSb + "}")
                    .Raw("methods", "[" + sb + "]")
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("error", ex.GetType().Name).Add("detail", ex.Message).ToString();
            }
        }

        private static void AddPatches(
            List<string> rows,
            IList<Patch> patches,
            string kind,
            string ownerContains,
            Dictionary<string, int> ownersHere)
        {
            if (patches == null) return;
            for (var i = 0; i < patches.Count; i++)
            {
                var p = patches[i];
                if (p == null) continue;
                if (!string.IsNullOrEmpty(ownerContains)
                    && (p.owner ?? "").IndexOf(ownerContains, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                var patchMethod = "";
                try { patchMethod = p.PatchMethod != null ? Signature(p.PatchMethod) : ""; }
                catch (Exception) { patchMethod = "?"; }

                rows.Add(new JsonObject()
                    .Add("kind", kind)
                    .Add("owner", p.owner)
                    .Add("priority", p.priority)
                    .Add("index", p.index)
                    .Add("patchMethod", patchMethod)
                    .Add("before", Join(p.before))
                    .Add("after", Join(p.after))
                    .ToString());

                var key = p.owner ?? "(unknown)";
                int c;
                ownersHere.TryGetValue(key, out c);
                ownersHere[key] = c + 1;
            }
        }

        private static string Join(string[] values)
        {
            if (values == null || values.Length == 0) return "";
            return string.Join(",", values);
        }

        public static string Signature(MethodBase method)
        {
            if (method == null) return "?";
            var sb = new StringBuilder(128);
            MethodInfo mi = method as MethodInfo;
            if (mi != null && mi.ReturnType != null)
            {
                sb.Append(mi.ReturnType.Name).Append(' ');
            }
            var declaring = method.DeclaringType;
            sb.Append(declaring != null && declaring.FullName != null ? declaring.FullName : "(global)");
            sb.Append('.').Append(method.Name);
            if (method.IsGenericMethod)
            {
                var args = method.GetGenericArguments();
                sb.Append('<');
                for (var i = 0; i < args.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(args[i].Name);
                }
                sb.Append('>');
            }
            sb.Append('(');
            var ps = method.GetParameters();
            for (var i = 0; i < ps.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(ps[i].ParameterType.Name);
            }
            sb.Append(')');
            return sb.ToString();
        }

        public static string GetPerfJson(DspBridge.JsonValue args)
        {
            return ModPerfSampler.SnapshotJson();
        }

        public static string GetExceptionsJson(DspBridge.JsonValue args)
        {
            return ModExceptionLog.QueryJson(args);
        }
    }
}
