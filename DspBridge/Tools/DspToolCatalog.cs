using System;

namespace DspBridge.Tools
{
    /// <summary>
    /// Central registry of tool classification. The dispatcher uses it to invalidate its
    /// TTL cache after a write tool; CommandRouter enforces the AllowWrites gate with it.
    ///
    /// L0 = read-only (safe, idempotent). L1 = reversible write (off by default).
    /// </summary>
    internal static class DspToolCatalog
    {
        public static bool IsWriteTool(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            for (var i = 0; i < WriteToolNames.Length; i++)
            {
                if (string.Equals(WriteToolNames[i], name, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>
        /// All tool names offered through HTTP /command (single source of truth for the tests
        /// and the MCP layer). Keep in sync with the handlers registered by DspToolRuntime.
        /// </summary>
        public static readonly string[] ReadToolNames =
        {
            // Ported IcarusII v1.0.0 L0 read-only core (12).
            "game_get_overview",
            "game_get_player",
            "game_get_planet",
            "game_get_planets",
            "game_get_power",
            "game_get_production",
            "game_get_research",
            "game_get_logistics",
            "game_get_entity",
            "game_get_entities",
            "game_trace_line",
            "game_export_prototypes",
            // DspBridge MOD-development specific (L0).
            "list_plugins",
            "inspect_patches",
            "inspect_belt_raw",
            "get_perf",
            "get_exceptions",
            "watch_entity",
            "list_saves",
            // Phase 2: off-screen capture & UGUI inspection (L0).
            "capture_view",
            "ui_inspect",
        };

        public static readonly string[] WriteToolNames =
        {
            "game_step_ticks",
            "step_ticks",
            "load_save",
            "save_game",
            "set_window_mode",
            // Phase 2: UGUI action (L1).
            "ui_action",
            // Phase 3: structured factory / panel / research writes (L1).
            "open_panel",
            "set_inspect",
            "set_recipe",
            "set_storage_filter",
            "set_station_slot",
            "set_research",
            "storage_transfer",
        };

        public static string[] AllToolNames()
        {
            var all = new string[ReadToolNames.Length + WriteToolNames.Length];
            Array.Copy(ReadToolNames, all, ReadToolNames.Length);
            Array.Copy(WriteToolNames, 0, all, ReadToolNames.Length, WriteToolNames.Length);
            return all;
        }

        /// <summary>True when one of the dispatcher-jobs owns this op name.</summary>
        public static bool HasTool(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            for (var i = 0; i < ReadToolNames.Length; i++)
                if (string.Equals(ReadToolNames[i], name, StringComparison.Ordinal)) return true;
            for (var i = 0; i < WriteToolNames.Length; i++)
                if (string.Equals(WriteToolNames[i], name, StringComparison.Ordinal)) return true;
            return false;
        }
    }
}
