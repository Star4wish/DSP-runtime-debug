# DspMcpBridge

MCP server that turns the in-game `DspBridge` HTTP endpoint into MCP tools and resources,
so an LLM client (Claude Code, Codex, ...) can read live Dyson Sphere Program state and issue
a small, audited set of debug actions. Version **1.2.0** (43 tools, 6 resources).

**Docs: see [`../docs/使用说明.md`](../docs/使用说明.md) (usage),
[`../docs/踩坑与排查.md`](../docs/踩坑与排查.md) (troubleshooting), and
[`../docs/IcarusII-工具参考.md`](../docs/IcarusII-工具参考.md) (IcarusII tools).**

## Why it is a separate process

The MCP C# SDK 2.x requires modern .NET, while the in-game plugin is pinned to `net472` by
BepInEx 5 / CommonAPI. The two cannot share an assembly, so this server:
`net10.0` + `ModelContextProtocol` 2.2.0, talking to the game over loopback HTTP.

## Build and register

```powershell
. '..\tools\dspenv.ps1'
& $DspDotnet build '..\DspMcpBridge\DspMcpBridge.csproj' -c Release
```

Point your client at the launcher, not at `dotnet run`:

```json
{
  "mcpServers": {
    "dsp-bridge": {
      "type": "stdio",
      "command": "C:\\XCM\\DSP MOD\\tools\\run-dsp-mcp.cmd",
      "args": [],
      "timeout": 30000
    }
  }
}
```

`tools\run-dsp-mcp.cmd` sets the workspace-local SDK/package directories and runs the built
dll, so startup needs no MSBuild, no restore and no writable user profile.

## Tool map (HTTP op <-> MCP tool)

All bridge calls go through `DspClient.CommandAsync(op, args)` -> `POST /command`.
Every MCP wrapper uses `DspReadTools.Ok`, which sets `IsError = true` when the bridge payload
has a top-level `"error"` field (or dispatcher `"ok": false`), so business errors are never
presented as success.

### Snapshot / housekeeping

| MCP tool | HTTP op | Key args | Notes / key result fields |
|---|---|---|---|
| `dsp_health` | `GET /health` | - | `status,pid,schemaVersion,gameLoaded,snapshotTick,unityVersion,typedReader` |
| `dsp_get_state` | `GET /state` | - | snapshot: `gameLoaded,gameTick,paused,tickPerSec,factoryCount,localPlanet,power,research,catalog` |
| `dsp_get_catalog` | `get_catalog` | - | `items,recipes,techs,models` (cached LDB counts) |
| `dsp_get_planet_power` | `get_planet_power` | `planetId?` (string like "1-3-2"/"132"), `planetIndex?` | `power{supply,demand,served,satisfactionRatio,loadRatio,deficit,...}`; snapshot-served |
| `dsp_list_planets` | `list_planets` | `nameContains?, limit?` | `planets[factoryIndex,planetId,planetName,isLocal,loaded,entityCount,veinCount,power]` |
| `dsp_find_items` | `find_items` | `fromId=0, limit=25, nameContains?` | `items[id,name,sid,stackSize,type,isFluid,isEntity,canBuild,gridIndex]`, `nextFromId`; scans from 0 by ID |
| `dsp_tail_log` | `get_log_tail` | `lines?` | `path,returned,lines[]` (tail-seek; token redacted) |
| `dsp_get_audit` | `get_audit` | `limit?` | `entries[atUtc,op,verdict,ms,args]` |
| `dsp_get_perf` | `get_perf` | - | `fps,ups,tickPerSec,frameCount,maxUpdateGapMs,gcHeapBytes,gcCollectionsGen0/1/2` |
| `dsp_get_exceptions` | `get_exceptions` | `kind?` (exception/error/assert), `contains?, limit?` | `installed,trackedDistinct,totalSeen,droppedDistinct,entries[kind,message,stack,count,firstAtUtc,lastAtUtc]` |
| `dsp_list_plugins` | `list_plugins` | `contains?, limit?` | `plugins[guid,name,version,typeName,location,loaded]` |
| `dsp_inspect_patches` | `inspect_patches` | `typeName?,methodName?,ownerContains?,contains?,limit?` | `patchedMethodCount,methods[method,declaringType,patches[kind,owner,priority,index,patchMethod]]`, `patchOwners` |

### Ported IcarusII read-only tools (L0)

| MCP tool | HTTP op | Key args | Notes / key result fields |
|---|---|---|---|
| `dsp_game_get_overview` | `game_get_overview` | - | game/save/tick/player/power/factory summary |
| `dsp_game_get_player` | `game_get_player` | `offset?, limit?` | mecha energy/shield/location + paged inventory |
| `dsp_game_get_planet` | `game_get_planet` | `planetId?(int,0=local), veins?, veinOffset?, veinLimit?` | planet environment, power summary, veins, factory stats |
| `dsp_game_get_planets` | `game_get_planets` | `includeVeins?` | galaxy planet list |
| `dsp_game_get_power` | `game_get_power` | `planetId?(int)` | per-planet power networks/detail |
| `dsp_game_get_production` | `game_get_production` | `itemFilter?` | production summary grouped by recipe/item |
| `dsp_game_get_research` | `game_get_research` | - | tech queue/progress |
| `dsp_game_get_logistics` | `game_get_logistics` | `itemFilter?, offset?, limit?` | stations inventory (with `inc/perItem`), inserters, belts |
| `dsp_game_get_entity` | `game_get_entity` | `planetId?(int), entityId?(0=current inspect), entityIds?[], fields?, expectProtoId?` | `available,protoId,protoName,category,power,assembler/storage/station...`; storage: `gridCells[slot,itemId,count,inc,perItem,filter,filterName]` + `bans,lastEmptyItem,lastFullItem`; station storage uses `inc`/`perItem` (not `inTransit`) |
| `dsp_game_get_entities` | `game_get_entities` | `planetId?(int), offset?, limit?, protoId?, recipeId?, nameContains?` | `rows[id,protoId,protoName,iconTag,iconRenderable,iconIndex,iconMappingIndex,category,...]` |
| `dsp_game_trace_line` | `game_trace_line` | `planetId?(int), entityId?, depth?, maxNodes?` | supply-chain trace from an entity |
| `dsp_game_export_prototypes` | `game_export_prototypes` | `set` (items/recipes/techs/models/veins/signals), `offset?, limit?, nameContains?, itemId?, iconCheck?` | `rows[...]` plus icon check fields `iconRenderable/iconIndex(IconConfig.key)/iconMappingIndex` |

### MOD-specific tools

| MCP tool | HTTP op | Key args | Notes / key result fields |
|---|---|---|---|
| `dsp_inspect_belt_raw` | `inspect_belt_raw` | `planetId?(int), beltId?, entityId?(0=current inspect), maxCells?, ghostOnly?` | `beltId,bufferLength,cargoCount,ghostCount,cells[slot,bufferIndex,markerIndex,cargoId,itemId,itemName,stack,inc,perItem,ghost]`; `ghost=true` marks `item==0` ghost cargo |
| `dsp_watch_entity` | `watch_entity` | `planetId?(int), entityId?, ticks?(1..600), interval?(1..60)` | multi-frame samples: `samples[index,tick,storageCount,storageInc,stationCount,stationInc,assemblerServed,assemblerProduced,assemblerTime,powerKw,delta{...}]`, `samplesTaken,completed,reason?` |
| `dsp_get_perf` / `dsp_get_exceptions` / `dsp_list_plugins` / `dsp_inspect_patches` | same name without `dsp_` | see table above | see table above |

### Write tools (L1, reversible; need game-side `[Bridge] AllowWrites = true`)

| MCP tool | HTTP op | Key args | Notes / key result fields |
|---|---|---|---|
| `dsp_set_pause` | `set_pause` | `paused` | `requested,isPaused,error?` |
| `dsp_dev_take_item` | `dev_take_item` | `planetId?(string), planetIndex?, entityId, itemId, count?` | `taken,points,perItem,playerAdded,playerPoints,remaining,remainingInc,returned,lost,lostInc,gridCount,gridPoints`; remainder is put back with proportional `inc`; validates `entity.id == entityId` |
| `dsp_step_ticks` | `step_ticks` (legacy alias `game_step_ticks` still accepted by the bridge) | `count` (1..60) | paused-state only: `advancedTicks,startTick,endTick,pausedAfter,elapsedMs,completed`; auto re-pause (also on abort/timeout) |
| `dsp_list_saves` | `list_saves` | `includeErrored?, nameContains?, limit?` | **L0 read-only** (menu & in-game): `latestSave,saves[...]` |
| `dsp_load_save` | `load_save` | `saveName="$latest", waitReady=true, discardCurrent=false, sandboxOverride?` | menu & in-game cross-frame load; `discardCurrent=true` skips overwriting `_lastexit_` |
| `dsp_save_game` | `save_game` | `saveName, overwrite=true` | **in-game only**; rejects reserved names and enforces `[Bridge] AllowedSavePrefixes` |
| `dsp_set_window_mode` | `set_window_mode` | `mode="background", width=0, height=0, activate=false` | menu & in-game no-activate window mode (`windowed`/`offscreen`/`background`/`show`/`fullscreen`) |
| `dsp_capture_view` | `capture_view` | `width=1280, height=720, includeUi=false, entityId=0, distance=18, pitchDeg=45, yawDeg=0, fileName?, returnBase64=false` | **L0 read-only** off-screen `RenderTexture` capture (optional `PrintWindow` UI capture) |
| `dsp_ui_inspect` | `ui_inspect` | `rootContains?, nameContains?, textContains?, kind="all", interactableOnly=true, limit=100` | **L0 read-only** active UGUI canvas widget scanner |
| `dsp_ui_action` | `ui_action` | `action="click", path?, nameContains?, textContains?, kind="all", index=-1, text?, boolValue=false, numValue=0, submit=true` | menu & in-game focusless UGUI interaction (`click`/`set_toggle`/`set_text`/`set_value`) |
| `dsp_open_panel` | `open_panel` | `panel, open=true` | in-game vanilla panel control (`inventory`/`tech_tree`/`starmap`/`replicator`/`production`/`blueprints`/`mecha`/`mech_lab`/`control_panel`/`dashboard`/`dyson_editor`/`globemap`/`close_all`) |
| `dsp_set_inspect` | `set_inspect` | `entityId=0, objectType="Entity", clear=false` | in-game `actionInspect` target setter |
| `dsp_set_recipe` | `set_recipe` | `planetId=0, entityId, recipeId=0` | in-game assembler/lab recipe switch with `inc` refund |
| `dsp_set_storage_filter` | `set_storage_filter` | `planetId=0, entityId, bans?, slotIndex=-1, filterItemId=0` | in-game storage `bans` & slot filter (`slot_not_empty` guard) |
| `dsp_set_station_slot` | `set_station_slot` | `planetId=0, entityId, slotIndex=0, itemId=0, max=0, localLogic="None", remoteLogic="None"` | in-game logistics station slot config via `SetStationStorage` |
| `dsp_set_research` | `set_research` | `action="enqueue", techId=0` | in-game tech queue control (`start`/`enqueue`/`remove`/`dequeue`/`clear_queue`) |
| `dsp_storage_transfer` | `storage_transfer` | `planetId=0, entityId, direction="take", itemId, count=1` | in-game bidirectional storage/station <-> player transfer with `inc` conservation |

`AllowWrites` is hot-reloaded by the game side within ~2 s (runtime.json is rewritten), so
`DspWriteTools` re-reads `runtime.json` on every call. In `DSP_BRIDGE_STUB` mode the
client-side `AllowWrites` pre-check is **skipped** so offline verification can exercise the
write path and its error semantics (D-B5); the stub file's response is authoritative.

### Resources

| Resource | Source |
|---|---|
| `dsp://health` | `GET /health` |
| `dsp://state` | `GET /state` |
| `dsp://catalog` | `get_catalog` |
| `dsp://planets` | `list_planets` (limit 50) |
| `dsp://plugins` | `list_plugins` (limit 200) |
| `dsp://exceptions` | `get_exceptions` (limit 20) |

Not implemented, on purpose: anything L2+ (bulk build/demolish, global recipe rewrite),
L3 (delete/overwrite save, quit game, arbitrary file writes) and L4 (eval / reflection
invoke / `Process.Start`). Exposing L4 would make every other guard meaningless.

## Two rules that matter more than anything else here

1. **stdout is the JSON-RPC channel.** Logging is configured with
   `LogToStandardErrorThreshold = Trace`, the console logger is the only provider, and
   `Console.WriteLine` is banned in this project. A single stray line makes the client fail
   with an error that points nowhere near the cause.
2. **The game is optional.** Every game-dependent call degrades into a readable tool error
   (`game_unavailable` + how to fix it), never a protocol exception. Most of the time the
   game will be closed, and the session must still behave.

## DspClient behaviour (v1.1.0, D-B5)

* Discovery candidates are de-duplicated by full path and **all** are inspected; a candidate
  whose PID is alive wins over a stale file (a dead runtime.json no longer shadows a live one).
* All HTTP calls go through `SendAuthorizedAsync`: `using` request/response disposal, one
  retry after a 401 following a fresh `runtime.json` read, non-2xx JSON reported as a readable
  `DspUnavailableException` (with body snippet), non-JSON/empty/truncated bodies rejected.
* Error mapping: top-level `"error"` or `"ok": false` in a bridge payload -> MCP
  `CallToolResult { IsError = true }` with the payload text preserved.

## SDK details worth remembering (verified against 2.2.0)

* **Optional tool parameters need a C# default value.** The SDK treats parameters without a
  default as required and throws `ArgumentException: The arguments dictionary is missing a
  value for the required parameter 'x'` *before* the method body runs; the client only sees
  `An error occurred invoking '...'`.
* **Do not throw `McpException` for expected errors.** It is flattened to
  `{"error":{"code":-32603,"message":"An error occurred."}}` and the message never reaches
  the model. Return `CallToolResult { IsError = true, Content = [...] }` instead.
* **`Host.CreateApplicationBuilder` needs `Microsoft.Extensions.Hosting`** as an explicit
  package reference (the MCP package only brings `Hosting.Abstractions`).
* **Set `MimeType` on resources**, otherwise they advertise `application/octet-stream`.
* Only constructor *dependencies* need `AddSingleton`; tool/resource classes are constructed
  by the SDK via `ActivatorUtilities.CreateInstance(scope.ServiceProvider, type)`.

## Offline / stub mode

`DSP_BRIDGE_STUB=<json file>` makes every call answer from a canned payload instead of the
game. It exists so the whole MCP layer can be verified without launching the game; see
`tools\stub-runtime.json` and `tools\verify-mcp.ps1` (covers all 43 tools).

## Tests

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ..\tools\verify-mcp.ps1            # stub mode
powershell -NoProfile -ExecutionPolicy Bypass -File ..\tools\verify-mcp.ps1 -Offline   # game absent
powershell -NoProfile -ExecutionPolicy Bypass -File ..\tools\verify-mcp.ps1 -UseCmdLauncher
powershell -NoProfile -ExecutionPolicy Bypass -File ..\tools\verify-mcp-malformed.ps1   # malformed upstream
powershell -NoProfile -ExecutionPolicy Bypass -File ..\tools\test-all.ps1              # everything (-RequireLive with a save loaded)
```
