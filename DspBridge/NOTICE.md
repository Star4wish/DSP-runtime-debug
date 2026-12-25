# DspBridge — third-party notice

DspBridge v1.1.0 contains a **selective source-level port** of the in-game tool framework and
read-only tools from **IcarusII** (`from_dsp_bwiki-IcarusII`) **version 1.0.0**.

## Source facts

- Source package: `from_dsp_bwiki-IcarusII` v1.0.0, installed at
  `<DSP game>\BepInEx\plugins\from_dsp_bwiki-IcarusII\` (`manifest.json` version `1.0.0`).
- The package's `README.md` declares the mod **MIT licensed** (the package ships no separate
  LICENSE file). The MIT license text is reproduced in `Tools/IcarusII-MIT.txt`; the
  copyright line names the upstream author (`from_dsp_bwiki`) and contributors.
- Because the upstream source repository was not available locally, the port was produced by
  **decompiling `IcarusII\IcarusII.dll`** (v1.0.0) with `tools\decomp`; the decompiled dump is
  `tools\icarus\src\IcarusII.full.cs` (kept in the workspace for audit, not shipped in the
  plugin). Method bodies were copied/adapted from that decompilation, with decompiler
  `//IL_…` comments and the node/UI/write machinery removed.

## What was ported (selected files under `DspBridge\Tools\`)

- Infrastructure: `JsonValue.cs`, `IGameToolHandler`/`GameToolDispatcher` (TTL cache,
  concurrency limit, cancellation, L0/L1 classification), `GameToolFormat.cs`,
  `EntityToolUtil.cs`, `OneShotJob.cs`, `GameRefs.cs` (minimal subset).
- Twelve read-only L0 tools: `game_get_overview`, `game_get_player`, `game_get_planet`,
  `game_get_planets`, `game_get_power`, `game_get_production`, `game_get_research`,
  `game_get_logistics`, `game_get_entity`, `game_get_entities`, `game_trace_line`,
  `game_export_prototypes`.

Local modifications (allowed by the MIT license; these are **not** upstream code):

- Ported to `net472` for DspBridge; zero third-party dependencies.
- `GameToolDispatcher` catches `MissingMemberException` (`MissingFieldException` /
  `MissingMethodException`) per tool and reports `game_api_changed` to degrade one tool
  instead of taking the bridge down.
- Blind-spot fixes: per-slot storage details (`inc`/`filter`/`bans`/`lastEmptyItem`/
  `lastFullItem`), `StationStore.inc` no longer mislabelled `inTransit`, default entity from
  `Player.controller.actionInspect.inspectId`, `nameContains`/`iconIndex` checks in entities
  and prototype export, corrected CargoPath 10-byte cell decoding.
- Plaintext data / JSON field names are unchanged where possible for compatibility.

## What was deliberately NOT ported

- The Node.js sidecar (`icarus-ii-sidecar.exe`), API key handling and any external process.
- The in-game frontend UI (`IcarusII.UI`, input, rendering, `CaptureView`, etc.).
- All save-mutating / write tools (`set_recipe`, `feed_input`, `storage_move`, `drop_item`,
  `take_output`, `undo_last_write`, tether/goal/todo tools, etc.).
- Any arbitrary code execution, reflection-invoke or process-start capability.
