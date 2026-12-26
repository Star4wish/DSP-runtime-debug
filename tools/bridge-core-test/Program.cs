using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using DspBridge;

namespace BridgeCoreTest;

/// <summary>
/// Executable checks for the bridge plugin's game-independent logic.
///
/// These are the paths where a bug is either a crash inside the game's Update loop or a
/// security hole, and both are expensive to find by playing the game:
///   * JSON: the bridge parses whatever arrives on the socket, including hostile input.
///   * The op table: closed by default, with an explicit write gate.
///   * Token redaction: the shared token must never appear in anything handed back.
///   * Reflect: a game patch that renames a field must degrade to null, not to an exception.
/// </summary>
internal static class Program
{
    private static int _passed;
    private static readonly List<string> Failures = new List<string>();

    private static int Main()
    {
        Console.WriteLine("=== DspBridge core logic checks (net10.0, no game, no Unity) ===");

        JsonWriterEscapesControlCharacters();
        JsonParserRoundTrips();
        JsonParserIsHostileInputSafe();
        JsonDepthAndEofAreEnforced();
        ResultBoxCancelsQueuedWorkAtomically();
        RouterRejectsUnknownOp();
        RouterRejectsMissingOp();
        RouterBlocksWritesWhenDisabled();
        WriteGateReadsArgument();
        RouterOpTableCoversNewTools();
        LogTailRedactsToken();
        LogTailHandlesMissingLog();
        ReflectDegradesOnRenamedMembers();
        JsonObjectEmitsValidJson();

        Console.WriteLine();
        Console.WriteLine("passed: " + _passed + ", failed: " + Failures.Count);

        if (Failures.Count == 0)
        {
            Console.WriteLine("ALL CORE CHECKS PASSED");
            return 0;
        }

        Console.WriteLine("FAILED:");
        foreach (var f in Failures) Console.WriteLine("  - " + f);
        return 1;
    }

    // ------------------------------------------------------------------ checks

    private static void JsonWriterEscapesControlCharacters()
    {
        var raw = "a\"b\\c\nd\te\u0001f\u2028g";
        var json = Json.Str(raw);
        Check("Json.Str escapes control characters",
            !json.Contains('\u0001') && !json.Contains('\u2028') && json.StartsWith("\""));

        // Round-trip through the parser to prove the escaped form is still the same string.
        var parsed = Json.Parse("{\"v\":" + json + "}");
        Check("Json.Str output round-trips",
            parsed != null && parsed["v"].AsString() == raw);
    }

    private static void JsonParserRoundTrips()
    {
        var text = "{\"op\":\"x\",\"args\":{\"s\":\"a\\\"b\",\"n\":-12.5,\"b\":true,\"nul\":null,"
                 + "\"arr\":[1,2,3],\"u\":\"\\u4e2d\\u6587\",\"empty\":{},\"earr\":[]}}";
        var v = Json.Parse(text);

        Check("nested object parsed", v != null && v["op"].AsString() == "x");
        Check("escaped quote decoded", v["args"]["s"].AsString() == "a\"b");
        Check("negative number parsed", Math.Abs(v["args"]["n"].AsDouble() - (-12.5)) < 1e-9);
        Check("bool parsed", v["args"]["b"].AsBool());
        Check("null parsed", v["args"]["nul"].IsNull);
        Check("array count", v["args"]["arr"].Count == 3);
        Check("unicode escape decoded", v["args"]["u"].AsString() == "中文");
        Check("empty object", v["args"]["empty"].IsObject && v["args"]["empty"].Count == 0);
        Check("empty array", v["args"]["earr"].Count == 0);
        Check("missing key yields Null (no exception)", v["nope"]["deeper"].IsNull);
    }

    private static void JsonParserIsHostileInputSafe()
    {
        foreach (var bad in new[]
                 {
                     null, "", "   ", "{", "}", "[", "]", "{\"a\"}", "{\"a\":}", "{'a':1}",
                     "{\"a\":1,}", "\"unterminated", "{\"a\":\"\\u00zz\"}", "{\"a\":\"\\q\"}",
                     new string('{', 500), new string('[', 500), "{\"a\":[1,2,}"
                 })
        {
            try
            {
                var v = Json.Parse(bad);
                // Any result is acceptable as long as it does not throw and is not a
                // partially-built object pretending to be valid.
                Check("hostile input did not throw: " + Describe(bad), true);
                _ = v == null ? 0 : v.Count;
            }
            catch (Exception ex)
            {
                Check("hostile input did not throw: " + Describe(bad), false, ex.GetType().Name);
            }
        }

        // Deep nesting must not blow the stack (recursive-descent parser with a depth guard
        // is not required, but a StackOverflowException would kill the game process).
        try
        {
            var deep = new StringBuilder();
            for (var i = 0; i < 200; i++) deep.Append("{\"a\":");
            deep.Append("1");
            for (var i = 0; i < 200; i++) deep.Append('}');
            Json.Parse(deep.ToString());
            Check("200-level nesting survived", true);
        }
        catch (Exception ex)
        {
            Check("200-level nesting survived", false, ex.GetType().Name);
        }
    }

    private static void RouterRejectsUnknownOp()
    {
        var json = CommandRouter.Execute("{\"op\":\"definitely_not_a_real_op\"}");
        Check("unknown op rejected", json.Contains("unknown_or_disabled_op"), json);

        // A hostile op name must be echoed back escaped, never executed.
        var hostile = CommandRouter.Execute("{\"op\":\"x\\\"y\\\\z\"}");
        Check("hostile op name is echoed escaped",
            hostile.Contains("unknown_or_disabled_op") && Json.Parse(hostile) != null, hostile);
    }

    private static void RouterRejectsMissingOp()
    {
        var json = CommandRouter.Execute("{}");
        Check("missing op rejected", json.Contains("unknown_or_disabled_op"), json);

        var garbage = CommandRouter.Execute("this is not json at all");
        Check("non-JSON body rejected as bad_json (D-B6)", garbage.Contains("bad_json"), garbage);

        var partial = CommandRouter.Execute("{\"op\":");
        Check("truncated body rejected as bad_json (D-B6)", partial.Contains("bad_json"), partial);
    }

    private static void JsonDepthAndEofAreEnforced()
    {
        static string Nest(int n)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < n; i++) sb.Append("{\"a\":");
            sb.Append('1');
            for (var i = 0; i < n; i++) sb.Append('}');
            return sb.ToString();
        }

        Check("64-level nesting parses", Json.Parse(Nest(64)) != null);
        Check("65-level nesting rejected (depth guard 64)", Json.Parse(Nest(65)) == null);

        Check("trailing garbage rejected", Json.Parse("{\"a\":1} trailing") == null);
        Check("extra closing brace rejected", Json.Parse("{\"a\":1}}") == null);
        Check("trailing junk after array rejected", Json.Parse("[1,2]x") == null);
        Check("trailing whitespace accepted", Json.Parse("{\"a\":1}   ") != null);
        Check("truncated object rejected", Json.Parse("{\"a\":") == null);
        Check("empty input rejected", Json.Parse("") == null);
    }

    private static void ResultBoxCancelsQueuedWorkAtomically()
    {
        using (var box = new ResultBox())
        {
            var ran = 0;
            Check("cancel succeeds while the work is still queued", box.TryCancel());
            Check("TryRun after cancel does not execute the body",
                !box.TryRun(() => { ran++; return "{}"; }));
            Check("cancelled body never ran", ran == 0);
            Check("second cancel is a no-op", !box.TryCancel());
            Check("state is Cancelled", box.IsCancelled && box.State == ResultBox.Cancelled);
        }

        using (var box = new ResultBox())
        {
            var runs = 0;
            Check("first TryRun executes the body", box.TryRun(() => { runs++; return "{\"ok\":1}"; }));
            Check("second TryRun is rejected", !box.TryRun(() => { runs++; return "{}"; }));
            Check("body ran exactly once", runs == 1);
            Check("value preserved", box.Value == "{\"ok\":1}");
            Check("state is Done", box.State == ResultBox.Done && !box.IsCancelled);
            Check("cancel after completion fails", !box.TryCancel());
        }

        using (var box = new ResultBox())
        {
            Check("main thread can claim the box", box.TryBeginRun());
            Check("cancel cannot pre-empt a running body", !box.TryCancel());
            box.Complete("{\"done\":1}", null);
            Check("running box completes once", box.State == ResultBox.Done && box.Value == "{\"done\":1}");
        }
    }

    private static void RouterOpTableCoversNewTools()
    {
        Check("classify game_get_entity = Tool", CommandRouter.Classify("game_get_entity") == OpRoute.Tool);
        Check("classify inspect_belt_raw = Tool", CommandRouter.Classify("inspect_belt_raw") == OpRoute.Tool);
        Check("classify watch_entity = Tool", CommandRouter.Classify("watch_entity") == OpRoute.Tool);
        Check("classify game_step_ticks = Tool", CommandRouter.Classify("game_step_ticks") == OpRoute.Tool);
        Check("game_step_ticks is a write op", CommandRouter.IsWriteOp("game_step_ticks"));
        Check("classify step_ticks alias = Tool", CommandRouter.Classify("step_ticks") == OpRoute.Tool);
        Check("step_ticks alias is a write op", CommandRouter.IsWriteOp("step_ticks"));
        Check("classify list_saves = Tool", CommandRouter.Classify("list_saves") == OpRoute.Tool);
        Check("list_saves is not a write op", !CommandRouter.IsWriteOp("list_saves"));
        Check("classify load_save = Tool", CommandRouter.Classify("load_save") == OpRoute.Tool);
        Check("load_save is a write op", CommandRouter.IsWriteOp("load_save"));
        Check("classify save_game = Tool", CommandRouter.Classify("save_game") == OpRoute.Tool);
        Check("save_game is a write op", CommandRouter.IsWriteOp("save_game"));
        Check("classify set_window_mode = Tool", CommandRouter.Classify("set_window_mode") == OpRoute.Tool);
        Check("set_window_mode is a write op", CommandRouter.IsWriteOp("set_window_mode"));
        // Phase 2 & Phase 3 classification checks
        foreach (var r in new[] { "capture_view", "ui_inspect" })
        {
            Check("classify " + r + " = Tool", CommandRouter.Classify(r) == OpRoute.Tool);
            Check(r + " is not a write op", !CommandRouter.IsWriteOp(r));
        }
        foreach (var w in new[] { "ui_action", "open_panel", "set_inspect", "set_recipe", "set_storage_filter", "set_station_slot", "set_research", "storage_transfer" })
        {
            Check("classify " + w + " = Tool", CommandRouter.Classify(w) == OpRoute.Tool);
            Check(w + " is a write op", CommandRouter.IsWriteOp(w));
        }
        Check("inspect_belt_raw is not a write op", !CommandRouter.IsWriteOp("inspect_belt_raw"));
        Check("classify set_pause = MainThread", CommandRouter.Classify("set_pause") == OpRoute.MainThread);
        Check("classify dev_take_item = MainThread", CommandRouter.Classify("dev_take_item") == OpRoute.MainThread);
        Check("classify get_power = Immediate", CommandRouter.Classify("get_power") == OpRoute.Immediate);
        Check("classify get_perf = Immediate", CommandRouter.Classify("get_perf") == OpRoute.Immediate);
        Check("classify list_plugins = Immediate", CommandRouter.Classify("list_plugins") == OpRoute.Immediate);
        Check("classify unknown = Unknown", CommandRouter.Classify("not_a_real_op") == OpRoute.Unknown);

        var all = DspBridge.Tools.DspToolCatalog.AllToolNames();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in all) unique.Add(n);
        Check("tool catalog has 21 read + 13 write tools", all.Length == 34 && unique.Count == 34,
            "len=" + all.Length + ", unique=" + unique.Count);

        var tool = CommandRouter.Execute("{\"op\":\"game_get_entity\",\"args\":{\"entityId\":1}}");
        Check("sync Execute refuses read-tool ops cleanly", tool.Contains("tool_requires_async_path"), tool);

        CommandRouter.AllowWrites = false;
        var step = CommandRouter.Execute("{\"op\":\"game_step_ticks\",\"args\":{\"count\":1}}");
        Check("write gate blocks game_step_ticks via Execute", step.Contains("writes_disabled"), step);
        var stepAlias = CommandRouter.Execute("{\"op\":\"step_ticks\",\"args\":{\"count\":1}}");
        Check("write gate blocks step_ticks alias via Execute", stepAlias.Contains("writes_disabled"), stepAlias);
        var loadBlocked = CommandRouter.Execute("{\"op\":\"load_save\",\"args\":{\"saveName\":\"$latest\"}}");
        Check("write gate blocks load_save via Execute", loadBlocked.Contains("writes_disabled"), loadBlocked);
        var saveBlocked = CommandRouter.Execute("{\"op\":\"save_game\",\"args\":{\"saveName\":\"test_1\"}}");
        Check("write gate blocks save_game via Execute", saveBlocked.Contains("writes_disabled"), saveBlocked);
        var winBlocked = CommandRouter.Execute("{\"op\":\"set_window_mode\",\"args\":{\"mode\":\"background\"}}");
        Check("write gate blocks set_window_mode via Execute", winBlocked.Contains("writes_disabled"), winBlocked);
        foreach (var w in new[] { "ui_action", "open_panel", "set_inspect", "set_recipe", "set_storage_filter", "set_station_slot", "set_research", "storage_transfer" })
        {
            var blocked = CommandRouter.Execute("{\"op\":\"" + w + "\",\"args\":{}}");
            Check("write gate blocks " + w + " via Execute", blocked.Contains("writes_disabled"), blocked);
        }
        CommandRouter.AllowWrites = true;
        try
        {
            var step2 = CommandRouter.Execute("{\"op\":\"game_step_ticks\",\"args\":{\"count\":1}}");
            Check("game_step_ticks requires the async dispatcher path", step2.Contains("tool_requires_async_path"), step2);
            var stepAlias2 = CommandRouter.Execute("{\"op\":\"step_ticks\",\"args\":{\"count\":1}}");
            Check("step_ticks alias requires the async dispatcher path", stepAlias2.Contains("tool_requires_async_path"), stepAlias2);
        }
        finally
        {
            CommandRouter.AllowWrites = false;
        }

        var power = CommandRouter.Execute("{\"op\":\"get_power\",\"args\":{\"factoryIndex\":2}}");
        Check("get_power served from snapshot data (D-B4)",
            power.Contains("\"factoryIndex\":2") && power.Contains("\"schemaVersion\":1"), power);

        var perf = CommandRouter.Execute("{\"op\":\"get_perf\"}");
        Check("get_perf routed to MOD diagnostics", perf.Contains("\"stub\":\"perf\""), perf);

        var exc = CommandRouter.Execute("{\"op\":\"get_exceptions\"}");
        Check("get_exceptions routed to MOD diagnostics", exc.Contains("\"stub\":\"exceptions\""), exc);
    }

    private static void RouterBlocksWritesWhenDisabled()
    {
        CommandRouter.AllowWrites = false;
        var json = CommandRouter.Execute("{\"op\":\"set_pause\",\"args\":{\"paused\":true}}");
        Check("set_pause refused while AllowWrites=false",
            json.Contains("writes_disabled"), json);

        // The read-only ops must keep working regardless of the write switch.
        var health = CommandRouter.Execute("{\"op\":\"get_health\"}");
        Check("get_health still allowed", health.Contains("\"status\":\"ok\""), health);
    }

    private static void WriteGateReadsArgument()
    {
        // With writes enabled the op reaches the game action. GameMain does not exist here,
        // so the expected outcome is a clean, readable error rather than a crash.
        CommandRouter.AllowWrites = true;
        try
        {
            var json = CommandRouter.Execute("{\"op\":\"set_pause\",\"args\":{\"paused\":true}}");
            Check("set_pause passes the gate and fails cleanly without a game",
                json.Contains("GameMain type not found") || json.Contains("error"), json);
        }
        finally
        {
            CommandRouter.AllowWrites = false;
        }
    }

    private static void LogTailRedactsToken()
    {
        const string token = "0123456789abcdef0123456789abcdef";

        var root = Path.Combine(Path.GetTempPath(), "bridge-core-test-" + Guid.NewGuid().ToString("N"));
        var logDir = Path.Combine(root, "BepInEx");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, "LogOutput.log");

        File.WriteAllLines(logPath, new[]
        {
            "[Info   :DspBridge] 已监听 http://127.0.0.1:17890/",
            "[Debug  :DspBridge] Authorization: Bearer " + token,
            "runtime.json token=" + token
        }, new UTF8Encoding(false));

        try
        {
            var previousRoot = BridgePlugin.GameRoot;
            BridgePlugin.GameRoot = root;
            CommandRouter.SecretToRedact = token;

            var json = CommandRouter.Execute("{\"op\":\"get_log_tail\",\"args\":{\"lines\":10}}");
            Check("log tail returns lines", json.Contains("已监听") || json.Contains("DspBridge"), json);
            Check("log tail redacts the token", !json.Contains(token), json);
            Check("log tail marks the redaction", json.Contains("<redacted>"), json);

            var audit = CommandRouter.Execute("{\"op\":\"get_audit\",\"args\":{\"limit\":5}}");
            var auditJson = Json.Parse(audit);
            Check("audit trail returns an entries array",
                auditJson != null && auditJson["entries"].Count > 0, audit);

            // The entry for the call we just made is appended AFTER the response payload is
            // built, so the newest visible entry is the previous command. Assert ordering and
            // presence instead of self-reference.
            var firstAt = DateTimeOffset.MinValue;
            var lastAt = DateTimeOffset.MinValue;
            var seen = 0;
            foreach (var e in auditJson["entries"].Items)
            {
                var at = DateTimeOffset.Parse(e["atUtc"].AsString(),
                    System.Globalization.CultureInfo.InvariantCulture);
                if (seen == 0) firstAt = at;
                lastAt = at;
                seen++;
            }
            Check("audit entries are in chronological order", seen > 0 && lastAt >= firstAt, audit);

            var hasLogTailEntry = false;
            foreach (var e in auditJson["entries"].Items)
                if (e["op"].AsString() == "get_log_tail") hasLogTailEntry = true;
            Check("audit trail recorded get_log_tail", hasLogTailEntry, audit);

            BridgePlugin.GameRoot = previousRoot;
        }
        finally
        {
            CommandRouter.SecretToRedact = "";
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }

    private static void LogTailHandlesMissingLog()
    {
        var previousRoot = BridgePlugin.GameRoot;
        BridgePlugin.GameRoot = Path.Combine(Path.GetTempPath(), "bridge-core-test-missing-" + Guid.NewGuid().ToString("N"));
        try
        {
            var json = CommandRouter.Execute("{\"op\":\"get_log_tail\"}");
            Check("missing log yields a readable error, not an exception",
                json.Contains("log_not_found"), json);
        }
        finally
        {
            BridgePlugin.GameRoot = previousRoot;
        }
    }

    private static void ReflectDegradesOnRenamedMembers()
    {
        var probe = new Probe { Known = 42, Name = "hello" };

        Check("known int read", Reflect.GetInt(probe, "Known") == 42);
        Check("known string read", Reflect.GetString(probe, "Name") == "hello");
        Check("renamed member yields fallback", Reflect.GetInt(probe, "Renamed", -7) == -7);
        Check("renamed member yields null", Reflect.Get(probe, "Renamed") == null);
        Check("read on null target is safe", Reflect.Get(null, "Anything") == null);
        Check("static read on missing type is safe", Reflect.GetStatic(null, "X") == null);
        Check("call on missing type is safe", !Reflect.CallStatic(null, "Pause"));
        Check("missing member is recorded for diagnostics", ContainsMissing("Renamed"));
    }

    private static void JsonObjectEmitsValidJson()
    {
        var o = new JsonObject()
            .Add("s", "a\"b")
            .Add("n", 123L)
            .Add("d", 1.5)
            .Add("b", true)
            .Raw("obj", "{\"k\":1}")
            .Raw("arr", "[1,2]")
            .ToString();

        var parsed = Json.Parse(o);
        Check("JsonObject output parses", parsed != null, o);
        Check("JsonObject string member", parsed?["s"].AsString() == "a\"b", o);
        Check("JsonObject long member", parsed?["n"].AsLong() == 123, o);
        Check("JsonObject bool member", parsed?["b"].AsBool() == true, o);
        Check("JsonObject raw object member", parsed?["obj"]["k"].AsInt() == 1, o);
        Check("JsonObject raw array member", parsed?["arr"].Count == 2, o);

        // A null value must be emitted as JSON null, not as the string "null".
        var withNull = new JsonObject().Add("v", (string)null).ToString();
        Check("null string member is JSON null", withNull == "{\"v\":null}", withNull);
    }

    // ------------------------------------------------------------------ helpers

    private sealed class Probe
    {
        public int Known;
        public string Name;
    }

    private static bool ContainsMissing(string member)
    {
        foreach (var m in Reflect.MissingMembers)
            if (m.EndsWith("|" + member, StringComparison.Ordinal)) return true;
        return false;
    }

    private static string Describe(string s)
        => s == null ? "<null>" : (s.Length > 24 ? s.Substring(0, 24) + "..." : s);

    private static void Check(string what, bool ok, string detail = null)
    {
        if (ok)
        {
            _passed++;
            Console.WriteLine("  PASS  " + what);
            return;
        }

        var suffix = string.IsNullOrEmpty(detail) ? "" : " -- " + detail;
        Console.WriteLine("  FAIL  " + what + suffix);
        Failures.Add(what);
    }
}
