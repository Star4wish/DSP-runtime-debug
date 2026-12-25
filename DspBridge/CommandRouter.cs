using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;

namespace DspBridge
{
    /// <summary>How an op is executed. See BridgePlugin.HandleCommand.</summary>
    internal enum OpRoute
    {
        /// <summary>Closed by default: unknown ops are refused.</summary>
        Unknown,
        /// <summary>Pure read / file IO: runs on the HTTP thread, never blocks the main thread.</summary>
        Immediate,
        /// <summary>Needs the Unity main thread but returns within one frame (set_pause, dev_take_item).</summary>
        MainThread,
        /// <summary>Game-tool dispatcher job (ported IcarusII read-only tools + MOD-specific tools).</summary>
        Tool
    }

    /// <summary>
    /// Maps an op name to an implementation.
    ///
    /// SECURITY MODEL (doc 5.9): the router is CLOSED BY DEFAULT -- an op that is not
    /// explicitly listed here returns <c>unknown_or_disabled_op</c>. Forgetting to
    /// register something can never turn into an exposed capability.
    ///
    /// There is deliberately NO eval / reflection-invoke / Process.Start op anywhere in
    /// this class: L4 ("arbitrary code execution") is a hard red line.
    ///
    /// Every call is appended to an in-memory audit trail (<see cref="AuditJson"/>).
    /// </summary>
    internal static class CommandRouter
    {
        private const int AuditCapacity = 200;
        private static readonly Queue<AuditEntry> Audit = new Queue<AuditEntry>();
        private static readonly object AuditGate = new object();

        private sealed class AuditEntry
        {
            public DateTime AtUtc;
            public string Op;
            public string Args;
            public string Result;
            public int ElapsedMs;
        }

        /// <summary>Set from the "AllowWrites" config entry; refreshed by the 2 s hot-reload poll.</summary>
        public static volatile bool AllowWrites;

        /// <summary>Token, scrubbed from log output that is handed back to a caller.</summary>
        public static volatile string SecretToRedact = "";

        // ------------------------------------------------------------------ classification

        public static OpRoute Classify(string op)
        {
            switch (op)
            {
                // Read-only / IO: safe to run on the HTTP thread (snapshot + cached catalogue + files).
                case "get_health":
                case "get_state":
                case "get_catalog":
                case "get_power":
                case "get_planet_power":
                case "list_planets":
                case "find_items":
                case "get_log_tail":
                case "get_audit":
                case "list_plugins":
                case "inspect_patches":
                case "get_perf":
                case "get_exceptions":
                    return OpRoute.Immediate;

                // Short main-thread actions behind the L1 write gate.
                case "set_pause":
                case "dev_take_item":
                    return OpRoute.MainThread;

                default:
                    return DspBridge.Tools.DspToolCatalog.HasTool(op) ? OpRoute.Tool : OpRoute.Unknown;
            }
        }

        /// <summary>True for every op that mutates game state (gated by AllowWrites).</summary>
        public static bool IsWriteOp(string op)
        {
            return op == "set_pause" || op == "dev_take_item" || DspBridge.Tools.DspToolCatalog.IsWriteTool(op);
        }

        // ------------------------------------------------------------------ entry points

        /// <summary>
        /// Synchronous entry point used by tests and by anything already on the main thread.
        /// Tool ops need the per-frame dispatcher and are refused here.
        /// </summary>
        public static string Execute(string payload)
        {
            var req = Json.Parse(payload);
            if (req == null || !req.IsObject)
            {
                var bad = BadJson();
                RecordCall("(invalid)", payload, bad, 0);
                return bad;
            }

            var op = req["op"].AsString();
            var args = req["args"].IsObject ? req["args"] : req;
            var sw = Stopwatch.StartNew();
            string json;

            try
            {
                var route = Classify(op);
                if (route == OpRoute.MainThread)
                {
                    if (!AllowWrites) json = Locked(op);
                    else json = BridgePlugin.InvokeOnMain(() => ExecuteMainThread(op, args), 30000);
                }
                else if (route == OpRoute.Tool)
                {
                    if (IsWriteOp(op) && !AllowWrites) json = Locked(op);
                    else json = new JsonObject()
                        .Add("error", "tool_requires_async_path")
                        .Add("op", op)
                        .Add("hint", "工具类 op 由 POST /command 的调度器执行（跨帧 / 主线程作业）")
                        .ToString();
                }
                else
                {
                    json = DispatchImmediate(op, args);
                }
            }
            catch (Exception ex)
            {
                json = HandlerException(ex);
            }

            sw.Stop();
            RecordCall(op, payload, json, (int)sw.ElapsedMilliseconds);
            return json;
        }

        /// <summary>Runs a read/IO op on the calling (HTTP) thread. Records the audit entry.</summary>
        public static string ExecuteImmediate(string op, JsonValue args, string rawPayload)
        {
            var sw = Stopwatch.StartNew();
            string json;
            try
            {
                json = DispatchImmediate(op, args);
            }
            catch (Exception ex)
            {
                json = HandlerException(ex);
            }
            sw.Stop();
            RecordCall(op, rawPayload, json, (int)sw.ElapsedMilliseconds);
            return json;
        }

        /// <summary>
        /// Runs a short main-thread op. The caller MUST be on the main thread and MUST have
        /// checked the write gate; use <see cref="Execute"/> or the plugin path otherwise.
        /// </summary>
        public static string ExecuteMainThread(string op, JsonValue args)
        {
            if (!AllowWrites) return Locked(op);
            try
            {
                switch (op)
                {
                    case "set_pause":
                        return Stamp(SetPauseJson(args));
                    case "dev_take_item":
                        return Stamp(DevTakeItemJson(args));
                    default:
                        return UnknownOp(op);
                }
            }
            catch (Exception ex)
            {
                return HandlerException(ex);
            }
        }

        private static string DispatchImmediate(string op, JsonValue args)
        {
            switch (op)
            {
                // ---------------------------------------------------------- L0 read-only
                case "get_health":
                    return GameSnapshot.HealthJson();

                case "get_state":
                    // Served from the main-thread snapshot: zero main-thread hops, so it
                    // cannot time out even while the game hitches.
                    return Stamp(GameSnapshot.SnapshotJson);

                case "get_catalog":
                    return Stamp(GameSnapshot.CatalogSummary());

                case "get_power":
                    return Stamp(GameSnapshot.LocalPowerJson(args["factoryIndex"].AsInt(-1)));

                case "get_planet_power":
                    return Stamp(GameSnapshot.PlanetPowerJson(args["planetId"].AsString(), args["planetIndex"].AsInt(-1)));

                case "list_planets":
                    return Stamp(GameSnapshot.ListPlanetsJson(args["nameContains"].AsString(), args["limit"].AsInt(50)));

                case "find_items":
                    return Stamp(GameSnapshot.QueryItems(
                        args["fromId"].AsInt(0),
                        args["limit"].AsInt(25),
                        args["nameContains"].AsString()));

                case "get_log_tail":
                    return LogTailJson(args);

                case "get_audit":
                    return AuditJson(args);

                // ---------------------------------------------------------- MOD-specific reads
                case "list_plugins":
                    return DspBridge.Tools.ModDiagnostics.ListPluginsJson(args);

                case "inspect_patches":
                    return DspBridge.Tools.ModDiagnostics.InspectPatchesJson(args);

                case "get_perf":
                    return DspBridge.Tools.ModDiagnostics.GetPerfJson(args);

                case "get_exceptions":
                    return DspBridge.Tools.ModDiagnostics.GetExceptionsJson(args);

                default:
                    return UnknownOp(op);
            }
        }

        private static string UnknownOp(string op) => new JsonObject()
            .Add("error", "unknown_or_disabled_op")
            .Add("op", op)
            .Add("hint", "see the op table in DspBridge\\README.md; the router is closed by default")
            .ToString();

        private static string BadJson() => new JsonObject()
            .Add("error", "bad_json")
            .Add("hint", "body must be one JSON object (<=65536 bytes, nesting <=64, no trailing data)")
            .ToString();

        private static string HandlerException(Exception ex) => new JsonObject()
            .Add("error", "handler_exception")
            .Add("detail", ex.GetType().Name + ": " + ex.Message)
            .ToString();

        private static string Locked(string op) => new JsonObject()
            .Add("error", "writes_disabled")
            .Add("op", op)
            .Add("hint", "L1 write ops are off by default; set [Bridge] AllowWrites = true in "
                       + "BepInEx\\config\\org.yourname.dspbridge.cfg (hot-reloaded within ~2 s, no restart needed)")
            .ToString();

        /// <summary>
        /// Every successful payload carries schemaVersion so the MCP layer can detect drift.
        /// Business errors stay at the TOP LEVEL (doc 8.2: DspReadTools.Ok detects a top-level
        /// "error" and marks IsError) instead of being hidden under "data".
        /// </summary>
        private static string Stamp(string json)
        {
            if (string.IsNullOrEmpty(json)) return "{\"error\":\"empty_payload\"}";
            if (json.IndexOf("\"schemaVersion\"", StringComparison.Ordinal) >= 0) return json;
            if (json.IndexOf("\"error\"", StringComparison.Ordinal) >= 0
                && json.TrimStart().StartsWith("{\"error\"", StringComparison.Ordinal)) return json;
            return "{\"schemaVersion\":" + GameSnapshot.SchemaVersion + ",\"data\":" + json + "}";
        }

        // ------------------------------------------------------------------ main-thread ops

        private static string SetPauseJson(JsonValue args)
        {
            try
            {
                var gm = FindType("GameMain");
                if (gm == null) return new JsonObject().Add("error", "GameMain type not found").ToString();

                var paused = args["paused"].AsBool(!args.Has("paused"));
                // Only these two whitelisted, verified methods are ever invoked.
                var ok = paused ? Reflect.CallStatic(gm, "Pause") : Reflect.CallStatic(gm, "Resume");
                if (!ok)
                    return new JsonObject().Add("error", "call_failed")
                        .Add("hint", "GameMain.Pause/Resume signature changed in this game build").ToString();

                return new JsonObject()
                    .Add("schemaVersion", GameSnapshot.SchemaVersion)
                    .Add("requested", paused)
                    .Add("isPaused", Reflect.GetStaticLong(gm, "isPaused") != 0)
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("error", ex.GetType().Name).Add("detail", ex.Message).ToString();
            }
        }

        /// <summary>
        /// dev_take_item { planetId?, planetIndex?, entityId, itemId, count }:
        /// move items out of a building's storage the same way a hand pick does. Two verified
        /// vanilla entries only -- <c>StorageComponent.TakeItem(int,int,out int)</c> and
        /// <c>Player.TryAddItemToPackage(int,int,int,bool,int,bool)</c> -- so the grid keeps vanilla
        /// point splitting and the inventory receives the matching points. Everything else in the
        /// payload is a read-only report (taken / points / per-item level / grid totals after).
        /// </summary>
        private static string DevTakeItemJson(JsonValue args)
        {
            try
            {
                var gm = FindType("GameMain");
                var data = Reflect.GetStatic(gm, "data");
                if (data == null)
                    return new JsonObject().Add("error", "game_not_loaded").ToString();

                var factoryIndex = FindFactoryIndex(args["planetId"].AsString(), args["planetIndex"].AsInt(-1));
                var factories = Reflect.Get(data, "factories") as Array;
                if (factories == null)
                    return new JsonObject().Add("error", "factories_unavailable").ToString();
                if (factoryIndex < 0 || factoryIndex >= factories.Length)
                    return new JsonObject().Add("error", "bad_factory_index")
                        .Add("factoryIndex", factoryIndex).Add("factoryCount", factories.Length).ToString();

                var factory = factories.GetValue(factoryIndex);
                if (factory == null)
                    return new JsonObject().Add("error", "factory_not_loaded").Add("factoryIndex", factoryIndex).ToString();

                var entityId = args["entityId"].AsInt(0);
                var itemId = args["itemId"].AsInt(0);
                var want = args["count"].AsInt(1);
                if (entityId <= 0 || itemId <= 0 || want <= 0)
                    return new JsonObject().Add("error", "bad_args")
                        .Add("hint", "entityId, itemId and count must be positive").ToString();

                var entityPool = Reflect.Get(factory, "entityPool") as Array;
                if (entityPool == null || entityId >= entityPool.Length)
                    return new JsonObject().Add("error", "entity_not_found").Add("entityId", entityId).ToString();
                var entity = entityPool.GetValue(entityId);
                // D-B5: verify the slot still holds this entity (recycled/empty slots otherwise
                // read as a different building and TakeItem would hit the wrong storage).
                if (Reflect.GetInt(entity, "id", 0) != entityId || Reflect.GetInt(entity, "protoId", 0) <= 0)
                    return new JsonObject().Add("error", "entity_not_found").Add("entityId", entityId)
                        .Add("detail", "slot is empty or recycled (entity.id != entityId)").ToString();
                var storageId = Reflect.GetInt(entity, "storageId", 0);
                if (storageId <= 0)
                    return new JsonObject().Add("error", "entity_has_no_storage").Add("entityId", entityId).ToString();

                var storagePool = Reflect.Get(Reflect.Get(factory, "factoryStorage"), "storagePool") as Array;
                if (storagePool == null || storageId >= storagePool.Length)
                    return new JsonObject().Add("error", "storage_not_found").Add("storageId", storageId).ToString();
                var storage = storagePool.GetValue(storageId);
                if (storage == null)
                    return new JsonObject().Add("error", "storage_not_found").Add("storageId", storageId).ToString();

                var take = storage.GetType().GetMethod("TakeItem",
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[] { typeof(int), typeof(int), typeof(int).MakeByRefType() }, null);
                if (take == null)
                    return new JsonObject().Add("error", "take_item_not_found").ToString();

                var takeArgs = new object[] { itemId, want, 0 };
                var taken = (int)take.Invoke(storage, takeArgs);
                var inc = (int)takeArgs[2];

                var player = Reflect.GetStatic(gm, "mainPlayer");
                var added = 0;
                if (player != null && taken > 0)
                {
                    var add = FindMethod(player.GetType(), "TryAddItemToPackage",
                        typeof(int), typeof(int), typeof(int), typeof(bool), typeof(int), typeof(bool));
                    if (add != null)
                        added = (int)add.Invoke(player, new object[] { itemId, taken, inc, true, 0, false });
                }
                if (added < 0) added = 0;
                if (added > taken) added = taken;

                // D-B5: if the inventory could not take everything (full), return the remainder
                // WITH its proportional quality points to the storage instead of destroying it.
                var remaining = taken - added;
                var remainingInc = taken > 0 ? (int)((long)inc * remaining / taken) : 0;
                var playerPoints = inc - remainingInc;
                var returned = 0;
                var lostInc = 0;
                if (remaining > 0)
                {
                    var addBack = FindMethod(storage.GetType(), "AddItem",
                        typeof(int), typeof(int), typeof(int), typeof(int).MakeByRefType(), typeof(bool));
                    if (addBack != null)
                    {
                        var backArgs = new object[] { itemId, remaining, remainingInc, 0, false };
                        try
                        {
                            returned = (int)addBack.Invoke(storage, backArgs);
                            lostInc = (int)backArgs[3];
                        }
                        catch (Exception)
                        {
                            returned = 0;
                            lostInc = remainingInc;
                        }
                    }
                    else
                    {
                        lostInc = remainingInc;
                    }
                    if (returned < 0) returned = 0;
                    if (returned > remaining) returned = remaining;
                }
                var lost = remaining - returned;

                // Grid totals for this item after the take, so the caller sees the split effect.
                var gridCount = 0;
                var gridInc = 0;
                var grids = Reflect.Get(storage, "grids") as Array;
                var size = Reflect.GetInt(storage, "size", 0);
                if (grids != null)
                {
                    var n = Math.Min(size <= 0 ? grids.Length : size, grids.Length);
                    for (var i = 0; i < n; i++)
                    {
                        var g = grids.GetValue(i);
                        if (Reflect.GetInt(g, "itemId", 0) != itemId) continue;
                        gridCount += Reflect.GetInt(g, "count", 0);
                        gridInc += Reflect.GetInt(g, "inc", 0);
                    }
                }

                return new JsonObject()
                    .Add("schemaVersion", GameSnapshot.SchemaVersion)
                    .Add("factoryIndex", factoryIndex)
                    .Add("entityId", entityId)
                    .Add("storageId", storageId)
                    .Add("itemId", itemId)
                    .Add("requested", want)
                    .Add("taken", taken)
                    .Add("points", inc)
                    .Add("perItem", taken > 0 ? inc / taken : 0)
                    .Add("playerAdded", added)
                    .Add("playerPoints", playerPoints)
                    .Add("remaining", remaining)
                    .Add("remainingInc", remainingInc)
                    .Add("returned", returned)
                    .Add("lost", lost)
                    .Add("lostInc", lostInc)
                    .Add("gridCount", gridCount)
                    .Add("gridPoints", gridInc)
                    .Add("gridPerItem", gridCount > 0 ? (double)gridInc / gridCount : 0d)
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("error", ex.GetType().Name).Add("detail", ex.Message).ToString();
            }
        }

        private static MethodInfo FindMethod(Type type, string name, params Type[] signature)
        {
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (!string.Equals(m.Name, name, StringComparison.Ordinal)) continue;
                var ps = m.GetParameters();
                if (ps.Length != signature.Length) continue;
                var ok = true;
                for (var i = 0; i < ps.Length; i++)
                {
                    if (ps[i].ParameterType != signature[i]) { ok = false; break; }
                }
                if (ok) return m;
            }
            return null;
        }

        // ------------------------------------------------------------------ log tail (D-B4: seek from EOF)

        private static string LogTailJson(JsonValue args)
        {
            try
            {
                var lines = args["lines"].AsInt(120);
                if (lines <= 0) lines = 120;
                if (lines > 1000) lines = 1000;

                var path = Path.Combine(BridgePlugin.GameRoot, "BepInEx", "LogOutput.log");
                if (!File.Exists(path))
                    return new JsonObject().Add("error", "log_not_found").Add("path", path).ToString();

                // The log is open for writing by BepInEx; share delete too so rotation never trips us.
                string text;
                long fileLength;
                long readFrom;
                const int MaxTailBytes = 1024 * 1024;   // 1 MiB covers >>1000 lines
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    fileLength = fs.Length;
                    readFrom = Math.Max(0, fileLength - MaxTailBytes);
                    fs.Seek(readFrom, SeekOrigin.Begin);
                    var buf = new byte[fileLength - readFrom];
                    var off = 0;
                    while (off < buf.Length)
                    {
                        var n = fs.Read(buf, off, buf.Length - off);
                        if (n <= 0) break;
                        off += n;
                    }
                    text = Encoding.UTF8.GetString(buf, 0, off);
                }

                var all = text.Split('\n');
                var startIndex = 0;
                if (readFrom > 0 && all.Length > 0) startIndex = 1;   // first line is partial
                var end = all.Length;
                if (end > startIndex && all[end - 1].Length == 0) end--;   // trailing newline
                var take = Math.Min(lines, end - startIndex);

                var sb = new StringBuilder();
                for (var i = end - take; i < end; i++)
                {
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(Json.Str(Redact(all[i].TrimEnd('\r'))));
                }

                return new JsonObject()
                    .Add("schemaVersion", GameSnapshot.SchemaVersion)
                    .Add("path", path)
                    .Add("fileBytes", fileLength)
                    .Add("readFromByte", readFrom)
                    .Add("returned", take)
                    .Raw("lines", "[" + sb + "]")
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("error", ex.GetType().Name).Add("detail", ex.Message).ToString();
            }
        }

        private static string AuditJson(JsonValue args)
        {
            var limit = args["limit"].AsInt(50);
            if (limit <= 0) limit = 50;
            if (limit > AuditCapacity) limit = AuditCapacity;

            lock (AuditGate)
            {
                var entries = new List<AuditEntry>(Audit);
                var take = Math.Min(limit, entries.Count);
                var sb = new StringBuilder();

                for (var i = entries.Count - take; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(new JsonObject()
                        .Add("atUtc", e.AtUtc.ToString("o"))
                        .Add("op", e.Op)
                        .Add("verdict", e.Result)
                        .Add("ms", e.ElapsedMs)
                        .Raw("args", Truncate(e.Args, 400)));
                }

                return new JsonObject()
                    .Add("schemaVersion", GameSnapshot.SchemaVersion)
                    .Add("buffered", entries.Count)
                    .Add("returned", take)
                    .Raw("entries", "[" + sb + "]")
                    .ToString();
            }
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "null";
            var clipped = s.Length <= max ? s : s.Substring(0, max) + "...";
            return Json.Str(Redact(clipped));
        }

        /// <summary>Never let the shared token reach a log file or an LLM context.</summary>
        public static string Redact(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var secret = SecretToRedact;
            if (string.IsNullOrEmpty(secret) || secret.Length < 8) return s;
            return s.Replace(secret, "<redacted>");
        }

        // ------------------------------------------------------------------ audit

        /// <summary>Infers the verdict from the payload and records the call.</summary>
        public static void RecordCall(string op, string args, string resultJson, int ms)
        {
            string verdict;
            if (string.IsNullOrEmpty(resultJson)) verdict = "empty";
            else if (resultJson.IndexOf("\"error\"", StringComparison.Ordinal) >= 0) verdict = "error";
            else verdict = "ok";
            Record(op, args, verdict, ms);
        }

        private static void Record(string op, string args, string result, int ms)
        {
            var at = DateTime.UtcNow;
            lock (AuditGate)
            {
                if (Audit.Count >= AuditCapacity) Audit.Dequeue();
                Audit.Enqueue(new AuditEntry
                {
                    AtUtc = at,
                    Op = op ?? "(missing)",
                    Args = args,
                    Result = result,
                    ElapsedMs = ms
                });
            }

            // Full audit trail on disk too (doc 5.9: "who, when, what args, what result").
            BridgePlugin.AppendAuditFile($"{at:o} op={op ?? "(missing)"} verdict={result} ms={ms} args={TruncateRaw(args)}");
        }

        private static string TruncateRaw(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var oneLine = s.Replace("\r", " ").Replace("\n", " ");
            return oneLine.Length <= 400 ? oneLine : oneLine.Substring(0, 400) + "...";
        }

        // ------------------------------------------------------------------ helpers

        private static Type FindType(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name, false);
                if (t != null) return t;
            }
            return null;
        }

        /// <summary>
        /// Resolve a planet selector to a factory index (live, reflective). Used by the
        /// main-thread dev helper only; read ops resolve against the snapshot instead.
        /// </summary>
        private static int FindFactoryIndex(string planetId, int planetIndex)
        {
            var gm = FindType("GameMain");
            var data = Reflect.GetStatic(gm, "data");
            if (data == null) return -1;

            var factories = Reflect.Get(data, "factories") as Array;
            if (factories == null) return -1;

            if (!string.IsNullOrEmpty(planetId))
            {
                int targetId;
                var digits = planetId.Replace("-", "").Replace("_", "").Trim();
                if (int.TryParse(digits, out targetId))
                {
                    for (var i = 0; i < factories.Length; i++)
                    {
                        var f = factories.GetValue(i);
                        if (f == null) continue;
                        if (Reflect.GetInt(f, "planetId", -1) == targetId) return i;
                    }
                }
                else
                {
                    for (var i = 0; i < factories.Length; i++)
                    {
                        var f = factories.GetValue(i);
                        if (f == null) continue;
                        var planet = Reflect.Get(f, "planet");
                        var name = planet == null ? null : Reflect.GetString(planet, "name");
                        if (name != null && name.Equals(planetId, StringComparison.OrdinalIgnoreCase)) return i;
                    }
                }
                return -1;
            }

            if (planetIndex >= 0) return planetIndex;

            var localPlanet = Reflect.GetStatic(gm, "localPlanet");
            if (localPlanet != null) return Reflect.GetInt(localPlanet, "factoryIndex", -1);

            return -1;
        }
    }
}
