<#
    verify-live.ps1 -- checks the game side of the bridge against a RUNNING game.

    This is the counterpart to verify-mcp.ps1 (which proves the MCP layer without a game).
    Run the game first, load a save, then run this. It walks the acceptance checklist from
    the runtime debugging doc section 5.6 in order and reports exactly which step fails.

    What it checks, and why each one matters:
      1. runtime.json exists in %LOCALAPPDATA%\DSPBridge (discovery works at all).
      2. /health without a token returns 401 -- the auth path is actually wired up.
      3. /health with the token returns {status:ok,pid,schemaVersion}.
      4. /state returns a snapshot with gameLoaded != false.
      5. POST /command with an unknown op is refused (closed-by-default router).
      6. The token never appears in any response body.
      7. The game process named in runtime.json is the one we are talking to.

    NOTE: this file is ASCII-only on purpose. Windows PowerShell 5.1 reads .ps1 files
    without a BOM as ANSI, which corrupts non-ASCII literals and produces parse errors
    that point at unrelated lines.

    Usage:
        powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-live.ps1
        ... -RuntimePath <path>   -SkipState   -TimeoutSec 60
#>

param(
    [string]$RuntimePath = '',
    [switch]$SkipState,
    [int]$TimeoutSec = 40
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'dspenv.ps1')

function Write-Result {
    param([string]$What, [bool]$Ok, [string]$Detail = '')
    if ($Ok) {
        Write-Host ("  PASS  " + $What) -ForegroundColor Green
        return
    }
    Write-Host ("  FAIL  " + $What + $(if ($Detail) { " -- " + $Detail } else { '' })) -ForegroundColor Red
    $script:Failed++
}

$script:Failed = 0

Write-Host "=== DspBridge live checks (game must be running) ===" -ForegroundColor Cyan

# ---------------------------------------------------------------- 1. discovery
$candidates = @()
if ($RuntimePath) { $candidates += $RuntimePath }
$candidates += (Join-Path $env:LOCALAPPDATA 'DSPBridge\runtime.json')
if ($env:USERPROFILE) { $candidates += (Join-Path $env:USERPROFILE 'AppData\Local\DSPBridge\runtime.json') }
$candidates += (Join-Path $DspWs 'localappdata\DSPBridge\runtime.json')

$runtimeFile = $null
foreach ($c in $candidates) {
    if (Test-Path $c) { $runtimeFile = $c; break }
}

if ($null -eq $runtimeFile) {
    Write-Host ""
    Write-Host "runtime.json not found. Looked in:" -ForegroundColor Yellow
    $candidates | ForEach-Object { Write-Host ("  " + $_) }
    Write-Host ""
    Write-Host "The game is probably not running, or DspBridge did not load. Check:" -ForegroundColor Yellow
    $gameDir = Resolve-DspGameDir -Quiet
    if ($null -ne $gameDir) {
        Write-Host ("  " + (Join-Path $gameDir 'BepInEx\LogOutput.log') + "   for lines containing [DspBridge]") -ForegroundColor Yellow
    }
    else {
        Write-Host "  <game>\BepInEx\LogOutput.log   for lines containing [DspBridge]" -ForegroundColor Yellow
        Write-Host "  (game directory not auto-detected; set `$env:DSP_GAME_DIR)" -ForegroundColor Yellow
    }
    exit 1
}

Write-Host ("  runtime.json: " + $runtimeFile)
$rt = Get-Content $runtimeFile -Raw -Encoding UTF8 | ConvertFrom-Json
$port = [int]$rt.port
$token = [string]$rt.token
$pidGame = [int]$rt.pid

Write-Result 'runtime.json has port/token/schemaVersion' `
             (($port -gt 0) -and ($token.Length -ge 8) -and ($rt.schemaVersion -ge 1)) `
             ("port=" + $port + " schemaVersion=" + $rt.schemaVersion)
Write-Result 'runtime.json reports writes disabled by default' ($rt.allowWrites -eq $false) `
             ("allowWrites=" + $rt.allowWrites)

$gameProc = Get-Process -Id $pidGame -ErrorAction SilentlyContinue
Write-Result ("game process " + $pidGame + " is alive") ($null -ne $gameProc) `
             ("process " + $pidGame + " not found; runtime.json may be stale")

$base = 'http://127.0.0.1:' + $port

# ---------------------------------------------------------------- 2. auth
try {
    $resp = Invoke-WebRequest -Uri ($base + '/health') -UseBasicParsing -TimeoutSec $TimeoutSec
    Write-Result '/health without token returns 401' ($resp.StatusCode -eq 401) ("got HTTP " + $resp.StatusCode)
}
catch {
    $code = -1
    if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
    Write-Result '/health without token returns 401' ($code -eq 401) ("got HTTP " + $code + " / " + $_.Exception.Message)
}

# ---------------------------------------------------------------- 3. health with token
$headers = @{ Authorization = 'Bearer ' + $token }
try {
    $health = Invoke-RestMethod -Uri ($base + '/health') -Headers $headers -TimeoutSec $TimeoutSec -Method Get
    Write-Result '/health with token returns status=ok' ($health.status -eq 'ok') ($health | ConvertTo-Json -Compress)
    Write-Result '/health reports the same pid as runtime.json' ([int]$health.pid -eq $pidGame) `
                 ("health.pid=" + $health.pid + " runtime.pid=" + $pidGame)
    Write-Result '/health carries schemaVersion' ($health.schemaVersion -ge 1)
    Write-Host ("  info  unityVersion=" + $health.unityVersion + " gameLoaded=" + $health.gameLoaded)
}
catch {
    Write-Result '/health with token returns status=ok' $false $_.Exception.Message
    Write-Host "Cannot continue without /health." -ForegroundColor Red
    exit 1
}

if (-not $health.gameLoaded) {
    Write-Host ""
    Write-Host "  NOTE  The game is running but no save is loaded (main menu)." -ForegroundColor Yellow
    Write-Host "        Load a save to exercise /state, /command and the MCP tools." -ForegroundColor Yellow
}

# ---------------------------------------------------------------- 4. state snapshot
if (-not $SkipState) {
    try {
        $state = Invoke-RestMethod -Uri ($base + '/state') -Headers $headers -TimeoutSec $TimeoutSec -Method Get
        Write-Result '/state returns a snapshot' ($null -ne $state) ($state | ConvertTo-Json -Compress -Depth 2)
        Write-Result '/state does not report a snapshot failure' ($state.error -ne 'snapshot_failed') `
                     ($state.detail)

        if ($state.gameLoaded) {
            Write-Result '/state reports a local planet or none without error' `
                         (($null -ne $state.localPlanet) -or ($state.gameLoaded -eq $true))
            Write-Result '/state includes the power roll-up' ($null -ne $state.power)
            Write-Result '/state includes the proto catalogue' ($null -ne $state.catalog)
            if ($state.unresolvedMembers) {
                Write-Host ("  warn  unresolved reflective members: " + ($state.unresolvedMembers -join ', ')) -ForegroundColor Yellow
                Write-Host "        The game build renamed fields; payloads degrade to null for those." -ForegroundColor Yellow
            }
        }
    }
    catch {
        Write-Result '/state returns a snapshot' $false $_.Exception.Message
    }
}

# ---------------------------------------------------------------- 5. closed-by-default router
$body = '{"op":"definitely_not_a_real_op"}'
try {
    $unknown = Invoke-RestMethod -Uri ($base + '/command') -Headers $headers -Method Post `
                                 -ContentType 'application/json' -Body $body -TimeoutSec $TimeoutSec
    Write-Result 'unknown op is refused' ($unknown.error -eq 'unknown_or_disabled_op') `
                 ($unknown | ConvertTo-Json -Compress)
}
catch {
    Write-Result 'unknown op is refused' $false $_.Exception.Message
}

# ---------------------------------------------------------------- 6. a real read op
try {
    $cat = Invoke-RestMethod -Uri ($base + '/command') -Headers $headers -Method Post `
                             -ContentType 'application/json' -Body '{"op":"get_catalog"}' -TimeoutSec $TimeoutSec
    if ($cat.error) {
        Write-Result 'get_catalog answers' $false ($cat | ConvertTo-Json -Compress)
    }
    else {
        $payload = $cat
        if ($cat.data) { $payload = $cat.data }
        Write-Result 'get_catalog returns proto counts' ($null -ne $payload.items) ($cat | ConvertTo-Json -Compress)
    }
}
catch {
    Write-Result 'get_catalog answers' $false $_.Exception.Message
}

# ---------------------------------------------------------------- 7. write gate
try {
    $pause = Invoke-RestMethod -Uri ($base + '/command') -Headers $headers -Method Post `
                               -ContentType 'application/json' -Body '{"op":"set_pause","args":{"paused":true}}' -TimeoutSec $TimeoutSec
    if ($rt.allowWrites) {
        Write-Result 'set_pause is honoured when AllowWrites=true' ($null -ne $pause.isPaused) `
                     ($pause | ConvertTo-Json -Compress)
        # Leave the game running again: watch_entity later needs advancing ticks. Without
        # this, a -Writes on acceptance run reported a false watch_entity failure.
        $null = Invoke-RestMethod -Uri ($base + '/command') -Headers $headers -Method Post `
                                 -ContentType 'application/json' -Body '{"op":"set_pause","args":{"paused":false}}' -TimeoutSec $TimeoutSec
    }
    else {
        Write-Result 'set_pause is refused when AllowWrites=false' ($pause.error -eq 'writes_disabled') `
                     ($pause | ConvertTo-Json -Compress)
    }
}
catch {
    Write-Result 'set_pause answers' $false $_.Exception.Message
}

# ---------------------------------------------------------------- 8. token hygiene
try {
    $all = (Invoke-WebRequest -Uri ($base + '/state') -Headers $headers -UseBasicParsing -TimeoutSec $TimeoutSec).Content
    Write-Result 'the shared token never appears in a response body' (-not $all.Contains($token))
}
catch {
    Write-Result 'the shared token never appears in a response body' $false $_.Exception.Message
}

# ---------------------------------------------------------------- 9. D-B1..D-B6 evidence + new tools
function Invoke-Cmd {
    param([string]$Json)
    return Invoke-RestMethod -Uri ($base + '/command') -Headers $headers -Method Post `
                             -ContentType 'application/json' -Body $Json -TimeoutSec $TimeoutSec
}

$script:GameLoaded = [bool]$health.gameLoaded
if (-not $SkipState -and $null -ne $state -and $null -ne $state.gameLoaded) {
    $script:GameLoaded = [bool]$state.gameLoaded
}

# D-B1: get_state must not be empty (the old bug returned {}).
try {
    $stateCmd = Invoke-Cmd '{"op":"get_state"}'
    Write-Result 'D-B1 get_state returns a non-empty snapshot' `
                 (($null -ne $stateCmd.schemaVersion) -and ($null -ne $stateCmd.gameLoaded)) `
                 (($stateCmd | ConvertTo-Json -Compress -Depth 2))
    if ($script:GameLoaded) {
        Write-Result 'D-B1 get_state snapshot carries gameTick + catalog' `
                     (($null -ne $stateCmd.gameTick) -and ($null -ne $stateCmd.catalog)) `
                     ("gameTick=" + $stateCmd.gameTick)
    }
}
catch { Write-Result 'D-B1 get_state answers' $false $_.Exception.Message }

# D-B4: read ops are served from the snapshot and do not block on the main thread.
try {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $powerCmd = Invoke-Cmd '{"op":"get_power","args":{"factoryIndex":-1}}'
    $sw.Stop()
    if ($script:GameLoaded) {
        Write-Result 'D-B4 get_power answers without main-thread timeout' `
                     (($powerCmd.error -ne 'timeout') -and ($null -ne $powerCmd.power)) `
                     (($powerCmd | ConvertTo-Json -Compress -Depth 3) + (" elapsedMs=" + $sw.ElapsedMilliseconds))
        # D-B2: satisfactionRatio = served/demand, loadRatio = served/supply
        $pw = $powerCmd.power
        if ($pw.available -eq $true) {
            $expectSat = 1.0
            if ([double]$pw.demand -gt 0) { $expectSat = [math]::Round([double]$pw.served / [double]$pw.demand, 4) }
            $expectLoad = 0.0
            if ([double]$pw.supply -gt 0) { $expectLoad = [math]::Round([double]$pw.served / [double]$pw.supply, 4) }
            Write-Result 'D-B2 satisfactionRatio = served/demand' `
                         ([math]::Abs([double]$pw.satisfactionRatio - $expectSat) -lt 0.002) `
                         ("got=" + $pw.satisfactionRatio + " expect=" + $expectSat)
            Write-Result 'D-B2 loadRatio = served/supply present and consistent' `
                         (($null -ne $pw.loadRatio) -and ([math]::Abs([double]$pw.loadRatio - $expectLoad) -lt 0.002)) `
                         ("got=" + $pw.loadRatio + " expect=" + $expectLoad)
            Write-Result 'D-B6 generatorCount present and non-negative (live slot count)' `
                         (($null -ne $pw.generatorCount) -and ([int]$pw.generatorCount -ge 0)) `
                         ("generatorCount=" + $pw.generatorCount)
        }
        else {
            Write-Result 'D-B4 get_power power block available' $false ($powerCmd | ConvertTo-Json -Compress -Depth 2)
        }
        $badPower = Invoke-Cmd '{"op":"get_power","args":{"factoryIndex":99999}}'
        Write-Result 'business errors stay at top level (for DspReadTools.Ok IsError)' `
                     (($badPower.error -eq 'bad_factory_index') -and ($null -eq $badPower.data)) `
                     (($badPower | ConvertTo-Json -Compress -Depth 2))
    }
}
catch { Write-Result 'D-B4 get_power answers' $false $_.Exception.Message }

# D-B3: find_items scans from 0 and paginates by ID cursor.
if ($script:GameLoaded) {
    try {
        $items1 = Invoke-Cmd '{"op":"find_items","args":{"fromId":0,"limit":5}}'
        Write-Result 'D-B3 find_items scans from 0 and returns items' `
                     (($items1.scannedFrom -eq 0) -and (@($items1.items).Count -ge 1)) `
                     ("scanned=" + $items1.scanned + " returned=" + @($items1.items).Count + " totalMatched=" + $items1.totalMatched)
        $ids1 = @($items1.items | ForEach-Object { [int]$_.id })
        $sorted1 = $true
        for ($i = 1; $i -lt $ids1.Count; $i++) { if ($ids1[$i] -lt $ids1[$i - 1]) { $sorted1 = $false } }
        Write-Result 'D-B3 find_items results sorted by ascending ID' $sorted1 ($ids1 -join ',')
        if ($items1.truncated -eq $true -and $items1.nextFromId -ge 0) {
            $items2 = Invoke-Cmd ('{"op":"find_items","args":{"fromId":' + [int]$items1.nextFromId + ',"limit":5}}')
            $ids2 = @($items2.items | ForEach-Object { [int]$_.id })
            Write-Result 'D-B3 nextFromId pages without overlap/gap' `
                         (($ids2.Count -ge 1) -and ($ids2[0] -gt $ids1[-1])) `
                         ("page1 last=" + $ids1[-1] + " nextFromId=" + $items1.nextFromId + " page2 first=" + $ids2[0])
        }
        else {
            Write-Result 'D-B3 nextFromId present when truncated' ($items1.nextFromId -eq -1) ("nextFromId=" + $items1.nextFromId)
        }
    }
    catch { Write-Result 'D-B3 find_items answers' $false $_.Exception.Message }
}

# D-B6: malformed JSON / trailing garbage / oversized body are rejected cleanly.
try {
    $trailing = Invoke-Cmd '{"op":"get_state"} trailing'
    Write-Result 'D-B6 trailing garbage is rejected as bad_json' ($trailing.error -eq 'bad_json') ($trailing | ConvertTo-Json -Compress)
    $deep = ('{"a":' * 70) + '1' + ('}' * 70)
    $deepResp = Invoke-Cmd $deep
    Write-Result 'D-B6 nesting depth > 64 is rejected as bad_json' ($deepResp.error -eq 'bad_json') ($deepResp | ConvertTo-Json -Compress)
    $pad = (' ' * 70000)
    $oversize = Invoke-Cmd ('{"op":"get_state"}' + $pad)
    Write-Result 'D-B6 body > 65536 bytes is rejected while streaming' ($oversize.error -eq 'payload_too_large') ($oversize | ConvertTo-Json -Compress)
}
catch { Write-Result 'D-B6 malformed-body checks answer' $false $_.Exception.Message }

# MOD-specific tools: list_plugins / inspect_patches / get_perf / get_exceptions
try {
    $plugins = Invoke-Cmd '{"op":"list_plugins"}'
    Write-Result 'list_plugins returns plugins incl. dspbridge' `
                 (($null -eq $plugins.error) -and (@($plugins.plugins | Where-Object { $_.guid -eq 'org.yourname.dspbridge' }).Count -eq 1)) `
                 ("total=" + $plugins.total)
    $patches = Invoke-Cmd '{"op":"inspect_patches","args":{"limit":5}}'
    Write-Result 'inspect_patches returns patched method records' `
                 (($null -eq $patches.error) -and ($null -ne $patches.patchedMethodCount)) `
                 ("patchedMethodCount=" + $patches.patchedMethodCount + " matched=" + $patches.matched)
    $perf = Invoke-Cmd '{"op":"get_perf"}'
    Write-Result 'get_perf returns fps/ups/gc fields' `
                 (($null -eq $perf.error) -and ($null -ne $perf.fps) -and ($null -ne $perf.ups) -and ($null -ne $perf.gcHeapBytes)) `
                 ("fps=" + $perf.fps + " ups=" + $perf.ups)
    $exc = Invoke-Cmd '{"op":"get_exceptions","args":{"limit":3}}'
    Write-Result 'get_exceptions reports installed=true and trackedDistinct' `
                 (($null -eq $exc.error) -and ($exc.installed -eq $true) -and ($null -ne $exc.trackedDistinct)) `
                 ("totalSeen=" + $exc.totalSeen + " trackedDistinct=" + $exc.trackedDistinct)
}
catch { Write-Result 'MOD diagnostics tools answer' $false $_.Exception.Message }

# Dispatcher tools (game state required)
if ($script:GameLoaded) {
    try {
        $ov = Invoke-Cmd '{"op":"game_get_overview"}'
        Write-Result 'dispatcher tool game_get_overview answers ok' ($ov.ok -eq $true -and $null -eq $ov.error) `
                     (($ov | ConvertTo-Json -Compress -Depth 2))
        $ents = Invoke-Cmd '{"op":"game_get_entities","args":{"limit":20}}'
        Write-Result 'dispatcher tool game_get_entities answers ok' ($ents.ok -eq $true) `
                     (($ents.meta | ConvertTo-Json -Compress))
        $firstId = 0
        $beltEntityId = 0
        if ($ents.ok -eq $true -and $ents.data -and @($ents.data.rows).Count -ge 1) {
            $firstId = [int]$ents.data.rows[0].id
            $beltRow = @($ents.data.rows | Where-Object { $_.category -eq 'belt' }) | Select-Object -First 1
            if ($null -ne $beltRow) { $beltEntityId = [int]$beltRow.id }
        }
        if ($firstId -gt 0) {
            $ent = Invoke-Cmd ('{"op":"game_get_entity","args":{"entityId":' + $firstId + '}}')
            Write-Result 'dispatcher tool game_get_entity answers ok' ($ent.ok -eq $true -and $null -eq $ent.error) `
                         ("entityId=" + $firstId + " category=" + $ent.data.category)
            $watch = Invoke-Cmd ('{"op":"watch_entity","args":{"entityId":' + $firstId + ',"ticks":3,"interval":1}}')
            Write-Result 'watch_entity samples across frames (non-blocking job)' `
                         (($watch.ok -eq $true) -and (@($watch.data.samples).Count -ge 2) -and ($null -ne $watch.data.samplesTaken)) `
                         ("samplesTaken=" + $watch.data.samplesTaken + " completed=" + $watch.data.completed)
            $beltTarget = $firstId
            if ($beltEntityId -gt 0) { $beltTarget = $beltEntityId }
            $belt = Invoke-Cmd ('{"op":"inspect_belt_raw","args":{"entityId":' + $beltTarget + '}}')
            $beltShapeOk = (($belt.ok -eq $true) -and ($null -ne $belt.data.cells))
            $beltNoBeltOk = (($belt.ok -eq $true) -and ($belt.data.available -eq $false) -and ($belt.data.reason -eq 'entity_has_no_belt'))
            $beltErrOk = (($belt.error -eq 'invalid_args') -and ($belt.detail -match 'belt'))
            Write-Result 'inspect_belt_raw answers with structured cells or explicit entity_has_no_belt' `
                         ($beltShapeOk -or $beltNoBeltOk -or $beltErrOk) `
                         ("beltEntityId=" + $beltEntityId + " " + ($belt | ConvertTo-Json -Compress -Depth 2))
        }
        else {
            Write-Host '  info  no entities on the local planet: entity/watch/belt checks skipped' -ForegroundColor Yellow
        }
        $export = Invoke-Cmd '{"op":"game_export_prototypes","args":{"set":"items","limit":1}}'
        Write-Result 'game_export_prototypes returns iconIndex check fields' `
                     (($export.ok -eq $true) -and ($null -ne $export.data.rows[0].iconIndex) -and ($null -ne $export.data.rows[0].iconRenderable)) `
                     (($export.data.rows[0] | ConvertTo-Json -Compress))
    }
    catch { Write-Result 'dispatcher tools answer' $false $_.Exception.Message }

    # L1 step_ticks: canonical `step_ticks` and legacy `game_step_ticks` alias share the same
    # handler and write gate. Refused when writes are off; otherwise each advances N ticks
    # and auto re-pauses.
    try {
        if ($rt.allowWrites) {
            # Ensure paused state first, then step each name and verify auto re-pause.
            $p1 = Invoke-Cmd '{"op":"set_pause","args":{"paused":true}}'
            foreach ($stepOp in @('step_ticks', 'game_step_ticks')) {
                $step = Invoke-Cmd ('{"op":"' + $stepOp + '","args":{"count":2}}')
                if ($step.ok -eq $true) {
                    Write-Result ("step_ticks (" + $stepOp + ") advances ticks in paused state and auto re-pauses") `
                                 (($step.data.advancedTicks -ge 2) -and ($step.data.pausedAfter -eq $true)) `
                                 (($step.data | ConvertTo-Json -Compress))
                }
                else {
                    Write-Result ("step_ticks (" + $stepOp + ") advances ticks in paused state and auto re-pauses") $false `
                                 (($step | ConvertTo-Json -Compress -Depth 3))
                }
            }
            if ($null -eq $p1.error) { $null = Invoke-Cmd '{"op":"set_pause","args":{"paused":false}}' }
        }
        else {
            foreach ($stepOp in @('step_ticks', 'game_step_ticks')) {
                $step = Invoke-Cmd ('{"op":"' + $stepOp + '","args":{"count":2}}')
                Write-Result ("step_ticks (" + $stepOp + ") is refused while AllowWrites=false") ($step.error -eq 'writes_disabled') `
                             (($step | ConvertTo-Json -Compress))
            }
        }
    }
    catch { Write-Result 'step_ticks answers' $false $_.Exception.Message }
}

# Phase 1: list_saves (L0, works in menu and in-game) + write-gate checks for save_game/load_save/set_window_mode
try {
    $saves = Invoke-Cmd '{"op":"list_saves"}'
    $noTmp = (@($saves.data.saves | Where-Object { $_.saveName -eq '_autosave_tmp' }).Count -eq 0)
    Write-Result 'list_saves answers ok and excludes _autosave_tmp' `
                 (($saves.ok -eq $true) -and ($null -ne $saves.data.saves) -and $noTmp) `
                 ("total=" + $saves.data.total + " latestSave=" + $saves.data.latestSave)
    if ($rt.allowWrites) {
        $badPrefix = Invoke-Cmd '{"op":"save_game","args":{"saveName":"my_main_save"}}'
        if ($script:GameLoaded) {
            Write-Result 'save_game rejects non-whitelisted prefix' ($badPrefix.error -eq 'save_prefix_forbidden') ($badPrefix | ConvertTo-Json -Compress)
            $reserved = Invoke-Cmd '{"op":"save_game","args":{"saveName":"_lastexit_"}}'
            Write-Result 'save_game rejects reserved name _lastexit_' ($reserved.error -eq 'save_name_reserved') ($reserved | ConvertTo-Json -Compress)
        }
        else {
            Write-Result 'save_game rejects main menu with not_in_game' ($badPrefix.error -eq 'not_in_game') ($badPrefix | ConvertTo-Json -Compress)
        }
    }
    else {
        foreach ($wop in @('load_save', 'save_game', 'set_window_mode', 'ui_action', 'open_panel', 'set_inspect', 'set_recipe', 'set_storage_filter', 'set_station_slot', 'set_research', 'storage_transfer')) {
            $wr = Invoke-Cmd ('{"op":"' + $wop + '","args":{"saveName":"test_gate","mode":"background","panel":"inventory","action":"click","path":"x","entityId":1,"itemId":1104,"count":1}}')
            Write-Result ($wop + ' is refused while AllowWrites=false') ($wr.error -eq 'writes_disabled') ($wr | ConvertTo-Json -Compress)
        }
    }
    # Phase 2 read-only tools work with AllowWrites=false
    $uii = Invoke-Cmd '{"op":"ui_inspect","args":{"limit":10}}'
    Write-Result 'ui_inspect answers ok and returns widgets array' (($uii.ok -eq $true) -and ($null -ne $uii.data.widgets)) ("matched=" + $uii.data.matched)
    $cap = Invoke-Cmd '{"op":"capture_view","args":{"width":320,"height":180,"fileName":"verify_live_phase2"}}'
    Write-Result 'capture_view offscreen RenderTexture produces non-empty png' (($cap.ok -eq $true) -and ($cap.data.bytes -gt 1000) -and (Test-Path $cap.data.path)) ("bytes=" + $cap.data.bytes + " method=" + $cap.data.method + " nonBlack=" + $cap.data.nonBlackRatio)
    if ($cap.data.path -and (Test-Path $cap.data.path)) { Remove-Item $cap.data.path -Force -ErrorAction SilentlyContinue }
}
catch { Write-Result 'Phase 1/2/3 checks answer' $false $_.Exception.Message }

Write-Host ""
Write-Host "=== summary ===" -ForegroundColor Cyan
if ($script:Failed -eq 0) {
    Write-Host "ALL LIVE CHECKS PASSED" -ForegroundColor Green
    exit 0
}
Write-Host ("failed checks: " + $script:Failed) -ForegroundColor Red
exit 1
