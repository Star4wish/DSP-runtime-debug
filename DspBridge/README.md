# DspBridge

In-game BepInEx 5 plugin that exposes a loopback HTTP endpoint for LLM-driven runtime
debugging of Dyson Sphere Program. Version **1.2.0**.

**Docs: see [`../docs/使用说明.md`](../docs/使用说明.md) (usage),
[`../docs/踩坑与排查.md`](../docs/踩坑与排查.md) (troubleshooting), and
[`../docs/IcarusII-工具参考.md`](../docs/IcarusII-工具参考.md) (IcarusII tools).**

This file is ASCII-only on purpose: it is the quick reference for the component itself.

## What it is

```
HTTP (127.0.0.1 only, bearer token)
  GET  /health   <- liveness from cached values (no Unity access on the HTTP thread)
  GET  /state    <- main-thread snapshot (rebuilt ~0.5 s while HTTP is active)
  POST /command  <- {"op":"...","args":{...}}
```

Since v1.1.0 (`D-B4`) `/command` is **not** wrapped in one big `InvokeOnMain`. Instead:

| Route | Runs on | Ops |
|---|---|---|
| Immediate | HTTP thread (snapshot/cached data/file IO) | `get_health`, `get_state`, `get_catalog`, `get_power`, `get_planet_power`, `list_planets`, `find_items`, `get_log_tail`, `get_audit`, `list_plugins`, `inspect_patches`, `get_perf`, `get_exceptions` |
| MainThread | Unity main thread via `ResultBox` (atomic cancel, no late re-enqueue) | `set_pause`, `dev_take_item` |
| Tool | Unity main thread, per-frame `GameToolDispatcher` jobs (TTL cache, timeout, cancel; `IMenuCapableTool` allowed outside a save) | `game_get_overview`, `game_get_player`, `game_get_planet`, `game_get_planets`, `game_get_power`, `game_get_production`, `game_get_research`, `game_get_logistics`, `game_get_entity`, `game_get_entities`, `game_trace_line`, `game_export_prototypes`, `inspect_belt_raw`, `watch_entity`, `list_saves`, `capture_view`, `ui_inspect`, `load_save` (L1, menu-capable), `save_game` (L1, in-game only + prefix whitelist), `set_window_mode` (L1, menu-capable), `ui_action` (L1, menu-capable), `open_panel` (L1), `set_inspect` (L1), `set_recipe` (L1), `set_storage_filter` (L1), `set_station_slot` (L1), `set_research` (L1), `storage_transfer` (L1), `step_ticks` (L1, canonical) / `game_step_ticks` (L1, legacy alias, same handler + gate) |

The listener thread only parses HTTP and queues work; every Unity/game access happens on
the main thread (in `Update()` for tools/jobs, or inline for short write ops).

### Behaviour guarantees (v1.1.0)

* **Snapshot gating (doc 8.2):** snapshots are rebuilt at most every `SnapshotEveryFrames`
  frames **and only while authenticated HTTP traffic happened within the last 30 s**
  (`GameSnapshot.ActivityWindowMs`). One initial build + a build when a save finishes loading
  keep the first request useful. `get_state` / `get_power` / `get_planet_power` /
  `list_planets` / `find_items` read the published snapshot/caches, so read ops never block on
  the main thread and cannot time out while the game hitches.
* **Typed fast path:** the snapshot hot path uses strongly typed field/property reads
  (no per-read reflection/boxing). If a game patch removes a member, the whole snapshot
  builder falls back to the version-tolerant reflective path and stays available
  (`/health` reports `typedReader`).
* **Catalog cache:** LDB item list + counts are built once (`EnsureCatalog`), then
  `find_items` scans that immutable list from index 0, filters `id >= fromId` + `nameContains`,
  sorts by ascending ID and paginates with `nextFromId` (D-B3).
* **Power semantics (D-B2, D-B6):** `satisfactionRatio = served / demand` (or 1.0 when
  demand is 0), `loadRatio = served / supply`; generator/consumer/node counts count live
  slots (`id > 0`), not `cursor - 1`.
* **AllowWrites hot reload (doc 8.2):** the config file is polled every ~2 s; changing
  `[Bridge] AllowWrites` takes effect without restarting the game and `runtime.json` is
  rewritten atomically. (Measured live: 0.44 s / 1.64 s in this workspace.)
* **Runtime file:** written as `runtime.json.<pid>.tmp` then `File.Replace` (fallback
  delete+move) - never a half-written discovery file.
* **Audit log:** `BepInEx\DspBridge-audit.log`, rotated to `.1` at 5 MB. Token is redacted.
* **JSON (D-B6):** hand-written parser guards nesting depth **64** (containers only) and
  rejects trailing data; malformed bodies answer `{"error":"bad_json"}`.
* **Request size (D-B6):** `/command` streams the request body and aborts at 65536 **bytes**
  (`payload_too_large`), instead of buffering a whole string first.
* **Errors at top level:** business errors are emitted as `{"error":"..."}` at the top level
  (never wrapped inside `"data"`), so `DspMcpBridge` maps them to `IsError` uniformly.
* **Exception log:** `Application.logMessageReceivedThreaded` is subscribed once in `Awake`
  and unsubscribed in `Shutdown` (paired, idempotent); distinct-ish entries are aggregated by
  kind + message + first stack frame.
* **Perf sampler:** FPS/UPS/GC counters are sampled on the main thread once per second and
  served from `get_perf` without touching Unity API on the HTTP thread.

## Build and deploy

```powershell
# Close the game first: Windows locks a loaded DspBridge.dll (deploy would fail with
# "user-mapped section open").
powershell -NoProfile -ExecutionPolicy Bypass -File ..\tools\dev-loop.ps1 -Mode down
powershell -NoProfile -ExecutionPolicy Bypass -File ..\tools\build-and-deploy.ps1
```

Produces `bin\Release\DspBridge.dll` and copies it to
`<game>\BepInEx\plugins\DspBridge\DspBridge.dll`.

Offline build: the project references the game assemblies from `..\tools\refs` and
BepInEx from `..\tools\bepinex-lib` via `HintPath` with `Private=false`, so nothing but
`DspBridge.dll` ends up in the plugin directory. It also references `UnityEngine.UI.dll`
for the ported IcarusII icon-mapping lookup (`TextIconMapping`).

Override with `-p:RefsDir=<game>\DSPGAME_Data\Managed` and
`-p:BepInExLibDir=<game>\BepInEx\core` if the local copies are missing.

## Hard constraints (do not "clean these up")

| Constraint | Why |
|---|---|
| `net472` | BepInEx 5 / CommonAPI constraint; the plugin must load in Unity Mono (the ported IcarusII code used netstandard 2.1; only APIs available in net472 are used) |
| Zero third-party dependencies | BepInEx loads every dll under `plugins` at any depth, so a bundled `Newtonsoft.Json.dll` collides with other mods |
| Hand-written JSON (`Json.cs`) | `System.Text.Json` fails under Unity Mono (dotnet/runtime#80525); `JsonUtility` cannot do dictionaries |
| Never touch Unity API off the main thread | BepInEx source: "Most of Unity API can not be accessed while running on another thread!" |
| Listener + first dispatch deferred to `Update()` | `ThreadingHelper` assigns its main thread in its own `Update`; and the HTTP/status plumbing must work before that |
| `http://127.0.0.1:PORT/` prefix only | avoids URL ACL, admin rights, firewall rules and LAN exposure |
| `Thread.Abort` is never used | `Stop()` + `Close()` makes the blocking `GetContext()` throw and end the loop |
| No arbitrary reflection-invoke / process-start op | L4 red line; there is deliberately no eval op |

## Files

| File | Responsibility |
|---|---|
| `BridgePlugin.cs` | BepInEx entry, config, HTTP listener, `/command` routing, pending tool calls, hot reload, audit rotation, atomic `runtime.json` |
| `CommandRouter.cs` | Closed-by-default op table, classification (`Immediate`/`MainThread`/`Tool`), write gate, audit trail, log tail, `dev_take_item` |
| `GameSnapshot.cs` | Main-thread snapshot builder (typed fast path + reflective fallback), snapshot view, catalogue cache, item search, old read-op helpers |
| `ResultBox.cs` | Atomic one-shot hand-off + cancel state machine for main-thread work |
| `Json.cs` | Hand-written JSON writer and recursive-descent parser (depth 64 + EOF check) |
| `Reflect.cs` | Version-tolerant reflective member access, `MissingMembers` snapshot, `JsonObject` writer |
| `Tools\` | Ported IcarusII v1.0.0 read-only tool core + new MOD-specific tools (see below) |

### `Tools\` (ported from IcarusII v1.0.0, MIT)

`NOTICE.md` + `Tools\IcarusII-MIT.txt` carry the attribution and the decompilation fact
(source package `from_dsp_bwiki-IcarusII` 1.0.0; its README declares MIT; ported from a
decompilation of `IcarusII.dll`). Only the dispatcher infrastructure and 12 L0 read-only
tools were ported; the Node sidecar, frontend UI and write/undo tools were NOT ported.

* `JsonValue.cs`, `IGameToolHandler`/`GameToolDispatcher` (TTL cache, max 4 active calls,
  cancellation, L0/L1 classification), `GameToolFormat.cs`, `EntityToolUtil.cs`,
  `OneShotJob.cs`, `GameRefs.cs` (minimal subset), 12 tools:
  `game_get_overview`, `game_get_player`, `game_get_planet`, `game_get_planets`,
  `game_get_power`, `game_get_production`, `game_get_research`, `game_get_logistics`,
  `game_get_entity`, `game_get_entities`, `game_trace_line`, `game_export_prototypes`.
* Dispatcher catches `MissingMemberException` (`MissingFieldException` /
  `MissingMethodException`) per call and reports `game_api_changed` - one renamed game
  member degrades one tool instead of taking the bridge down.
* Blind-spot fixes (vs. upstream): per-slot storage `gridCells` with `inc`/`filter`,
  `bans`/`lastEmptyItem`/`lastFullItem`; `StationStore.inc` is named `inc` (and `perItem`,
  `keepMode`, `keepIncRatio`), never `inTransit`; omitting `entityId` defaults to
  `GameMain.mainPlayer.controller.actionInspect.inspectId`; `game_get_entities` and
  `game_export_prototypes` accept `nameContains` and expose icon-atlas check fields
  (`iconRenderable`, `iconIndex` = `IconConfig.key`, `iconMappingIndex`); belt decoding
  follows the real 10-byte `CargoPath` cell layout instead of the old 246 scan.
* New MOD-specific tools:
  * `list_plugins` (Immediate) - `Chainloader.PluginInfos` (GUID/name/version/location).
  * `inspect_patches` (Immediate) - `Harmony.GetAllPatchedMethods` + `GetPatchInfo`:
    target method signature + Prefix/Postfix/Transpiler/Finalizer entries with owner,
    priority, index, patch-method signature.
  * `inspect_belt_raw` (Tool, L0) - `planetId?`, `beltId?`/`entityId?` (default: inspect),
    `maxCells?`, `ghostOnly?`; per-cell `slot`/`bufferIndex`/`markerIndex`/`cargoId`/
    `itemId`/`itemName`/`stack`/`inc`/`perItem`/`ghost`; flags `item==0` ghost cargo.
  * `watch_entity` (Tool, L0, multi-frame job) - `planetId?`, `entityId?`, `ticks` (1..600),
    `interval` (1..60); samples storage/station/assembler/power per logical frame and emits
    per-frame deltas; aborts with `completed=false, reason="paused"` if ticks stop for 5 s.
  * `step_ticks` (Tool, **L1**, canonical since v1.1.0) and its legacy alias
    `game_step_ticks` (kept for existing scripts) - both names share one handler and one
    write gate; `count` 1..60; only valid while the game is paused. Un-pauses, waits for
    `gameTick - startTick >= count`, then re-pauses; abort/timeout hook re-pauses too
    (`IGameToolAbortable`); returns `startTick/endTick/advancedTicks/pausedAfter/elapsedMs/
    completed`.
  * `get_perf` / `get_exceptions` (Immediate) - see behaviour guarantees above
    (`get_exceptions` args: `kind?`, `contains?`, `limit?`).
* Dispatcher tool op response shape: success
  `{"schemaVersion":1,"ok":true,"tool":"...","callId":"...","elapsedMs":n,"data":{...},"meta":{...}}`;
  failure `{"schemaVersion":1,"ok":false,"tool":"...","callId":"...","error":"code","detail":"...","meta":{...}}`.

## Config

`<game>\BepInEx\config\org.yourname.dspbridge.cfg`

```ini
[Bridge]
Port = 17890
Token = <generated on first run; do not hand-edit>
AllowWrites = false
SnapshotEveryFrames = 30
AuditLogToFile = true
KeepRunningInBackground = true
MuteInBackground = true
BackgroundOnStartup = false
AutoLoadSave =
AutoLoadOnce = true
AllowedSavePrefixes = test_,qs_,mh_,pse_,mut_,py_,rs_,md_,_bridge_
```

`runtime.json` is written to `%LOCALAPPDATA%\DSPBridge\runtime.json` (atomically) and
contains port, token, pid, schemaVersion, gameRoot, allowWrites, unityVersion,
bridgeVersion, startedAt, updatedAt. It is the only discovery mechanism the MCP server needs.

## Tests

```powershell
# Pure logic, no game required (JSON depth/EOF, ResultBox cancel machine, op table, write
# gate, audit, redaction): 101 checks
dotnet run --project ..\tools\bridge-core-test

# Full automated suite (offline; live checks are skipped when the game is not running)
powershell -NoProfile -ExecutionPolicy Bypass -File ..\tools\test-all.ps1

# Full suite including live checks (requires a loaded save)
powershell -NoProfile -ExecutionPolicy Bypass -File ..\tools\test-all.ps1 -RequireLive
```
