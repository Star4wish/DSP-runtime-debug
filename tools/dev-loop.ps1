<#
    dev-loop.ps1 -- hands-off launch / log-capture / live-verify harness for the DSP bridge.

    WHY THIS EXISTS
      The package ships everything EXCEPT automation of the two steps a human was expected to
      do by hand every iteration: start the game, and look at the log. This script closes that
      loop so a debugging session is one command instead of "click Steam, wait, alt-tab to the
      log, copy lines". Together with the bridge (which exposes live game state over localhost)
      it is what makes the loop seconds long instead of minutes.

    NOT ASCII-OPTIONAL: every tools\*.ps1 in this package is pure ASCII. Windows PowerShell 5.1
    reads a BOM-less .ps1 as ANSI and corrupts non-ASCII literals, producing parse errors that
    point at unrelated lines (manual pitfall 5). Keep this file ASCII-only.

    MODES
      status   (default) show game process + bridge discovery + /health + log tail
      doctor   preflight the INSTALLED files against the shipped payload (no game needed)
      up       launch the game (via Steam) and wait until the bridge answers /health
      down     stop the game process and archive its log
      restart  down, then up
      cycle    restart -> wait ready -> verify-live -> archive log  (the full hands-off loop)
      log      print the newest (or Nth newest) BepInEx log; -Follow to stream
      verify   run tools\verify-live.ps1 against the running game
      watch    heartbeat loop; with -AutoRestart, relaunch the game when it exits
      shot     save a PNG of the game window to <repo>\logs\shot-<stamp>.png
      click    synthetic mouse click at -X/-Y (physical screen pixels)
      key      synthetic key press: -Key escape, or -VK <virtual-key code>
      silent   windowed + move the window off-screen: the game keeps running, out of sight
      show     move the game window back on screen and activate it
      fullscreen  restore borderless fullscreen (Alt+Enter inside the game)
      icarus   inspect the IcarusII sidecar (127.0.0.1:8765); with -Fix clear orphans

    EXAMPLES
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode cycle
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode doctor
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode up -RequireSave
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode log -Lines 200 -Filter DspBridge
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode log -Follow -Filter 'error|Exception'
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode watch -AutoRestart -DurationSec 3600
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode shot
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode click -X 310 -Y 854
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode key -Key escape
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode silent
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode show
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode icarus
      powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode icarus -Fix

    NOTES
      * Launching goes through Steam (`steam.exe -applaunch 1366540`), NOT DSPGAME.exe directly:
        the game is Steam-DRM protected and a direct launch is not guaranteed to work.
      * BepInEx overwrites BepInEx\LogOutput.log on every start, so each run's log is archived
        to <repo>\logs\LogOutput-<stamp>-<tag>-pid<N>.log before/after a launch. That is what
        lets you diff "the run that failed" against "the run that worked" without a human
        copying files.
      * Reading the log here is deliberately independent of the bridge: if the plugin fails to
        load, the bridge cannot answer get_log_tail, and this is the only way to see why.
      * shot / click / key are the GUI fallback, not the main road. They need a visible, actually
        rendering game window; a synthetic click goes wherever the cursor is, so nothing verifies
        that you hit the intended control. Use the bridge for state and this script for the log;
        reach for pixels only for what only the rendered window can show - layout, native dialogs,
        and the case where BepInEx did not load at all.
      * These modes make the process DPI-aware on purpose. On a scaled desktop a non-DPI-aware
        process sees virtual coordinates (2560x1600 at 200% looks like 1280x800) and its clicks
        land in the wrong place; that mismatch is the usual cause of "I can see it but cannot
        click it". Coordinates here are always PHYSICAL pixels, the same ones the PNG uses.
      * Synthetic input takes the real mouse and keyboard for the duration. Do not run these while
        a human is using the machine.
#>

param(
    [ValidateSet('status', 'doctor', 'up', 'down', 'restart', 'cycle', 'log', 'verify', 'watch', 'shot', 'click', 'key', 'silent', 'show', 'fullscreen', 'icarus')]
    [string]$Mode = 'status',

    [string]$GameDir = '',
    [int]$SteamAppId = 1366540,

    [int]$Lines = 80,
    [int]$Back = 0,
    [string]$Filter = '',
    [switch]$Follow,

    [int]$TimeoutSec = 300,
    [int]$GraceSec = 90,
    [switch]$RequireSave,

    [switch]$NoArchive,
    [switch]$AutoRestart,
    [int]$IntervalSec = 10,
    [int]$DurationSec = 0,

    [ValidateSet('keep', 'on', 'off')]
    [string]$Writes = 'keep',

    # Auto-load save target for -Mode up / restart / cycle (latest | continue | <name> | none).
    [string]$LoadSave = '',

    # Enable BackgroundOnStartup + KeepRunningInBackground + MuteInBackground before launching.
    [switch]$Background,

    # -Mode icarus -Fix: stop orphan IcarusII sidecars and drop a stale runtime.json.
    [switch]$Fix,

    # ---- GUI fallback (shot / click / key) ----
    # X/Y are PHYSICAL screen pixels (the same coordinates as the saved PNG).
    [int]$X = -1,
    [int]$Y = -1,
    [ValidateSet('left', 'right', 'double')]
    [string]$Button = 'left',
    [string]$Key = '',
    [int]$VK = 0,
    [int]$Repeat = 1,
    [switch]$Foreground,
    [string]$Out = ''
)

$ErrorActionPreference = 'Stop'

# Capture the REAL profile path before dspenv.ps1 redirects LOCALAPPDATA into tools\.
$realLocalAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
# Same for APPDATA: r2modman keeps its profiles there, and dspenv.ps1 redirects it too.
$realAppData = [Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData)

. (Join-Path $PSScriptRoot 'dspenv.ps1')

$repoRoot = Split-Path $PSScriptRoot -Parent
$logArchiveDir = Join-Path $repoRoot 'logs'

function Info($m) { Write-Host $m }
function Good($m) { Write-Host ("  OK    " + $m) -ForegroundColor Green }
function Warn($m) { Write-Host ("  WARN  " + $m) -ForegroundColor Yellow }
function Bad($m) { Write-Host ("  FAIL  " + $m) -ForegroundColor Red }
function Head($m) { Write-Host ""; Write-Host ("=== " + $m + " ===") -ForegroundColor Cyan }

# ------------------------------------------------------------------ game directory
if ([string]::IsNullOrWhiteSpace($GameDir)) { $GameDir = Resolve-DspGameDir -Quiet }
if ([string]::IsNullOrWhiteSpace($GameDir) -or -not (Test-Path (Join-Path $GameDir 'DSPGAME.exe'))) {
    Bad ("game directory not found; pass -GameDir or run tools\setup-machine.ps1. Tried: " + $GameDir)
    exit 2
}
$gameLogPath = Join-Path $GameDir 'BepInEx\LogOutput.log'
$bridgeCfgPath = Join-Path $GameDir 'BepInEx\config\org.yourname.dspbridge.cfg'

# ------------------------------------------------------------------ bridge discovery
function Get-RuntimeCandidates {
    $c = @()
    if ($env:DSP_BRIDGE_RUNTIME) { $c += $env:DSP_BRIDGE_RUNTIME }
    if ($realLocalAppData) { $c += (Join-Path $realLocalAppData 'DSPBridge\runtime.json') }
    if ($env:USERPROFILE) { $c += (Join-Path $env:USERPROFILE 'AppData\Local\DSPBridge\runtime.json') }
    $c += (Join-Path $DspWs 'localappdata\DSPBridge\runtime.json')
    @($c | Where-Object { $_ } | Select-Object -Unique)
}

function Get-RuntimeInfo {
    foreach ($path in (Get-RuntimeCandidates)) {
        if (-not (Test-Path $path)) { continue }
        try {
            $rt = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
            if (-not $rt.port) { continue }
            Add-Member -InputObject $rt -NotePropertyName __path -NotePropertyValue $path -Force
            return $rt
        }
        catch { }
    }
    return $null
}

function Test-GameProcess {
    param([int]$ProcessId = 0)
    if ($ProcessId -gt 0) {
        return [bool](Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)
    }
    return [bool](Get-Process -Name 'DSPGAME' -ErrorAction SilentlyContinue)
}

function Invoke-Bridge {
    param([string]$Url, [hashtable]$Headers, [string]$Method = 'Get', [string]$Body = '')
    if ($Method -eq 'Post') {
        return Invoke-RestMethod -Uri $Url -Headers $Headers -Method Post -ContentType 'application/json' -Body $Body -TimeoutSec 40
    }
    return Invoke-RestMethod -Uri $Url -Headers $Headers -Method Get -TimeoutSec 40
}

function Get-BridgeHealth {
    param($RuntimeInfo)
    if ($null -eq $RuntimeInfo) { return $null }
    $base = 'http://127.0.0.1:' + [int]$RuntimeInfo.port
    $headers = @{ Authorization = 'Bearer ' + [string]$RuntimeInfo.token }
    try { return Invoke-Bridge -Url ($base + '/health') -Headers $headers -Method Get }
    catch { return $null }
}

# ------------------------------------------------------------------ log helpers
function Get-LogFiles {
    $files = @()
    if (Test-Path $logArchiveDir) {
        $files += @(Get-ChildItem $logArchiveDir -Filter 'LogOutput-*.log' -File -ErrorAction SilentlyContinue)
    }
    if (Test-Path $gameLogPath) { $files += @(Get-Item $gameLogPath) }
    @($files | Sort-Object LastWriteTime -Descending)
}

function Archive-Log {
    param([string]$Tag = 'run', [int]$GameProcessId = 0)
    if ($NoArchive) { return $null }
    if (-not (Test-Path $gameLogPath)) { return $null }
    if ((Get-Item $gameLogPath).Length -le 0) { return $null }
    if (-not (Test-Path $logArchiveDir)) { New-Item -ItemType Directory -Force -Path $logArchiveDir | Out-Null }
    $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
    $pidTag = ''
    if ($GameProcessId -gt 0) { $pidTag = '-pid' + $GameProcessId }
    $dst = Join-Path $logArchiveDir ("LogOutput-" + $stamp + "-" + $Tag + $pidTag + ".log")
    Copy-Item $gameLogPath $dst -Force
    return $dst
}

function Show-Log {
    param([int]$WantLines = 80, [string]$Pattern = '', [int]$Index = 0, [bool]$Stream = $false)

    $files = Get-LogFiles
    if ($files.Count -eq 0) {
        Warn "no BepInEx log found yet (game never ran with BepInEx installed?)"
        Warn ("expected: " + $gameLogPath)
        return
    }
    if ($Index -ge $files.Count) { $Index = $files.Count - 1 }
    $file = $files[$Index]

    Info ("  log   : " + $file.FullName + "   (" + $file.Length + " bytes, written " + $file.LastWriteTime + ")")

    if ($Stream) {
        Info "  streaming (Ctrl+C to stop)..."
        # D-B6: filter FIRST, then take the last N matching lines, then follow new lines.
        $existing = @(Get-Content -Path $file.FullName -Encoding UTF8)
        if ($Pattern -ne '') { $existing = @($existing | Where-Object { $_ -match $Pattern }) }
        $existing | Select-Object -Last $WantLines | ForEach-Object { Write-Host $_ }
        Get-Content -Path $file.FullName -Wait -Tail 0 -Encoding UTF8 | ForEach-Object {
            if ($Pattern -eq '' -or $_ -match $Pattern) { Write-Host $_ }
        }
        return
    }

    # D-B6: count matching lines, not raw lines (an error line earlier than the raw tail was lost).
    $all = @(Get-Content -Path $file.FullName -Encoding UTF8)
    if ($Pattern -ne '') { $all = @($all | Where-Object { $_ -match $Pattern }) }
    $tail = @($all | Select-Object -Last $WantLines)
    if ($tail.Count -eq 0) { Warn "no matching lines (pattern: '$Pattern') in the log"; return }
    $tail | ForEach-Object { Write-Host $_ }
    Info ("  (" + $tail.Count + " line(s) shown)")
}

function Show-StartupDiagnosis {
    if (-not (Test-Path $gameLogPath)) {
        Warn ("no log at " + $gameLogPath + " -- BepInEx/Doorstop probably did not load at all")
        Warn "check: BepInEx\core\BepInEx.Preloader.dll, and that doorstop_config.ini matches the shipped Doorstop format (tools\install-game-side.ps1)"
        return
    }
    $all = @(Get-Content -Path $gameLogPath -Encoding UTF8)
    if (-not ($all | Where-Object { $_ -match '\[DspBridge\]' })) {
        Warn "no [DspBridge] line in the log: the plugin did not load"
        $all | Select-Object -Last 20 | ForEach-Object { Write-Host ("    " + $_) }
        return
    }
    $bad = @($all | Where-Object { $_ -match 'MissingMethodException|MissingFieldException|MissingMemberException|Exception|Error' })
    if ($bad.Count -gt 0) {
        Warn ("exceptions/missing members in the log (" + $bad.Count + " line(s)); last few:")
        $bad | Select-Object -Last 10 | ForEach-Object { Write-Host ("    " + $_) }
    }
    else { Good "no MissingMethod/Field or Exception lines in the log" }
}

# ------------------------------------------------------------------ game process control
function Get-SteamExe {
    foreach ($key in @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam')) {
        if (-not (Test-Path $key)) { continue }
        $p = Get-ItemProperty $key -ErrorAction SilentlyContinue
        $candidates = @()
        if ($p.SteamExe) { $candidates += ($p.SteamExe -replace '/', '\') }
        if ($p.SteamPath) { $candidates += (Join-Path ($p.SteamPath -replace '/', '\') 'steam.exe') }
        if ($p.InstallPath) { $candidates += (Join-Path $p.InstallPath 'steam.exe') }
        foreach ($c in $candidates) { if ($c -and (Test-Path $c)) { return $c } }
    }
    return $null
}

function Start-Game {
    if (Test-GameProcess) { Good ("game already running (pid " + (@(Get-Process -Name 'DSPGAME')[0].Id) + ")"); return $true }

    $steam = Get-SteamExe
    if ($steam) {
        Info ("  launch: " + $steam + " -applaunch " + $SteamAppId)
        Start-Process -FilePath $steam -ArgumentList '-applaunch', ([string]$SteamAppId) | Out-Null
        return $true
    }
    Warn "Steam not found in the registry; falling back to a direct DSPGAME.exe launch (may fail DRM checks)"
    Start-Process -FilePath (Join-Path $GameDir 'DSPGAME.exe') -WorkingDirectory $GameDir | Out-Null
    return $true
}

function Stop-Game {
    $procs = @(Get-Process -Name 'DSPGAME' -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) { Good "game is not running"; return $true }
    foreach ($p in $procs) {
        Info ("  stopping pid " + $p.Id + " ...")
        try { $p.CloseMainWindow() | Out-Null } catch { }
    }
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and (Test-GameProcess)) { Start-Sleep -Milliseconds 500 }
    if (Test-GameProcess) {
        Warn "game did not exit on its own after 30s; forcing"
        Get-Process -Name 'DSPGAME' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
    }
    if (Test-GameProcess) { Bad "could not stop DSPGAME"; return $false }
    Good "game stopped"
    return $true
}

# ------------------------------------------------------------------ icarus sidecar
# IcarusII ships a Node sidecar (icarus-ii-sidecar.exe) that owns 127.0.0.1:8765 and
# talks to the plugin over WebSocket. A forced game exit (crash, Stop-Process, task
# manager) leaves that process alive; the next launch then cannot bind 8765
# (EADDRINUSE), the in-game chat says "not connected / model not configured", and a
# perfectly good API key looks broken. These helpers diagnose that state and clear it.

function Get-IcarusDataDir {
    if ($realAppData) { return (Join-Path $realAppData 'icarus-ii') }
    return (Join-Path $env:APPDATA 'icarus-ii')
}

function Get-IcarusRuntime {
    $path = Join-Path (Get-IcarusDataDir) 'runtime.json'
    if (-not (Test-Path $path)) { return $null }
    try {
        $j = Get-Content -Path $path -Raw -Encoding UTF8 | ConvertFrom-Json
        return [pscustomobject]@{
            Path      = $path
            Pid       = [int]$j.pid
            Port      = [int]$j.port
            Token     = [string]$j.token
            StartedAt = [string]$j.startedAt
            Version   = [string]$j.version
        }
    }
    catch { return $null }
}

function Get-IcarusSidecars {
    $items = @(Get-CimInstance Win32_Process -Filter "Name='icarus-ii-sidecar.exe'" -ErrorAction SilentlyContinue)
    $out = @()
    foreach ($i in $items) {
        $out += [pscustomobject]@{
            Pid         = [int]$i.ProcessId
            ParentPid   = [int]$i.ParentProcessId
            Creation    = $i.CreationDate
            CommandLine = [string]$i.CommandLine
        }
    }
    return $out
}

function Get-IcarusLogFacts {
    $facts = [pscustomobject]@{
        ConfigReady  = ''
        Provider     = ''
        Model        = ''
        SidecarReady = $false
        AddrInUse    = $false
        PrepFailed   = $false
    }
    if (-not (Test-Path $gameLogPath)) { return $facts }
    foreach ($line in @(Get-Content -Path $gameLogPath -Encoding UTF8 -ErrorAction SilentlyContinue)) {
        $m = [regex]::Match($line, 'ready \(provider=([^,]+), model=([^)]*)\)')
        if ($m.Success) {
            $facts.ConfigReady = 'ready'
            $facts.Provider = $m.Groups[1].Value.Trim()
            $facts.Model = $m.Groups[2].Value.Trim()
        }
        if ($line -match '\[sidecar\] READY') { $facts.SidecarReady = $true }
        if ($line -match 'EADDRINUSE') { $facts.AddrInUse = $true }
        if ($line -match 'sidecar.*exit=1') { $facts.PrepFailed = $true }
    }
    return $facts
}

function Test-IcarusParentAlive {
    param([int]$ParentPid)
    if ($ParentPid -le 0) { return $false }
    $p = Get-Process -Id $ParentPid -ErrorAction SilentlyContinue
    return ($null -ne $p -and $p.ProcessName -eq 'DSPGAME')
}

function Get-IcarusState {
    $gamePids = @(Get-Process -Name 'DSPGAME' -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    $items = @()
    foreach ($s in @(Get-IcarusSidecars)) {
        $items += [pscustomobject]@{
            Pid       = $s.Pid
            ParentPid = $s.ParentPid
            Attached  = (Test-IcarusParentAlive -ParentPid $s.ParentPid)
        }
    }
    $rt = Get-IcarusRuntime
    $rtAlive = $false
    if ($null -ne $rt -and $rt.Pid -gt 0) { $rtAlive = [bool](Get-Process -Id $rt.Pid -ErrorAction SilentlyContinue) }
    $portOwner = 0
    try {
        $conn = Get-NetTCPConnection -LocalPort 8765 -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -ne $conn) { $portOwner = [int]$conn.OwningProcess }
    }
    catch { }
    [pscustomobject]@{
        GamePids     = $gamePids
        Sidecars     = $items
        Runtime      = $rt
        RuntimeAlive = $rtAlive
        PortOwner    = $portOwner
        Log          = (Get-IcarusLogFacts)
    }
}

function Show-IcarusStatus {
    param($State)
    Head "IcarusII sidecar (127.0.0.1:8765)"
    if ($State.GamePids.Count -gt 0) { Good ("game running: pid " + ($State.GamePids -join ', ')) }
    else { Warn "the game is not running (no game to attach the sidecar to)" }

    if ($State.Sidecars.Count -eq 0) { Warn "no icarus-ii-sidecar.exe process" }
    foreach ($s in $State.Sidecars) {
        if ($s.Attached) { Good ("sidecar pid " + $s.Pid + ": attached to live game pid " + $s.ParentPid) }
        else { Bad ("sidecar pid " + $s.Pid + ": ORPHAN (parent pid " + $s.ParentPid + " is gone)") }
    }

    if ($null -eq $State.Runtime) { Warn "no runtime.json under %APPDATA%\icarus-ii" }
    else {
        $tail = "pid=" + $State.Runtime.Pid + " port=" + $State.Runtime.Port + " startedAt=" + $State.Runtime.StartedAt
        if ($State.RuntimeAlive) { Good ("runtime.json: " + $tail + " (alive)") }
        else { Warn ("runtime.json: " + $tail + " (STALE: that process is gone)") }
    }

    if ($State.PortOwner -gt 0) {
        $isSidecar = @($State.Sidecars | Where-Object { $_.Pid -eq $State.PortOwner }).Count -gt 0
        if ($isSidecar) { Info ("port 8765: held by sidecar pid " + $State.PortOwner) }
        else { Bad ("port 8765: held by pid " + $State.PortOwner + ", which is not an icarus sidecar") }
    }
    else { Info "port 8765: free" }

    $f = $State.Log
    if ($f.ConfigReady) { Good ("game log: config ready (provider=" + $f.Provider + ", model=" + $f.Model + ") -> the API key is in effect") }
    else { Warn "game log: no 'ready (provider=..., model=...)' line yet (open the IcarusII model page in game once)" }
    if ($f.AddrInUse -or $f.PrepFailed) { Warn "game log: the sidecar failed to start (EADDRINUSE / exit=1) - clear the orphan, then restart the game" }

    $orphans = @($State.Sidecars | Where-Object { -not $_.Attached })
    if ($orphans.Count -gt 0) {
        Info ""
        Info "  fix: tools\dev-loop.ps1 -Mode icarus -Fix   (stop the orphan, drop stale runtime.json)"
    }
}

function Clear-IcarusOrphans {
    $killed = @()
    $failed = @()
    foreach ($s in @(Get-IcarusSidecars)) {
        if (Test-IcarusParentAlive -ParentPid $s.ParentPid) { continue }
        try {
            Stop-Process -Id $s.Pid -Force -ErrorAction Stop
            $killed += $s.Pid
        }
        catch { $failed += $s.Pid }
    }
    $removed = $false
    $present = $false
    $rt = Get-IcarusRuntime
    if ($null -ne $rt) {
        $present = $true
        $alive = [bool](Get-Process -Id $rt.Pid -ErrorAction SilentlyContinue)
        if (-not $alive) {
            try { Remove-Item -Path $rt.Path -Force -ErrorAction Stop; $removed = $true; $present = $false } catch { }
        }
    }
    [pscustomobject]@{ Killed = $killed; Failed = $failed; RuntimeRemoved = $removed; RuntimePresent = $present }
}

function Wait-Bridge {
    param([int]$WaitSeconds = 300, [bool]$NeedSave = $false, [int]$GraceSec = 90)

    $start = Get-Date
    $deadline = $start.AddSeconds($WaitSeconds)
    $sawProcess = $false
    $nextProgress = 0

    while ((Get-Date) -lt $deadline) {
        $elapsed = [int]((Get-Date) - $start).TotalSeconds
        $alive = Test-GameProcess
        if ($alive) { $sawProcess = $true }
        elseif ($sawProcess) {
            Bad ("the game process exited after " + $elapsed + "s (crash, or it was closed)")
            Show-StartupDiagnosis
            return $false
        }
        elseif ($elapsed -ge $GraceSec) {
            Bad ("DSPGAME.exe never appeared within " + $GraceSec + "s")
            Warn "Steam may have shown a dialog (update / first run / cloud conflict) or refused the launch"
            return $false
        }

        if ($alive) {
            $rt = Get-RuntimeInfo
            if ($null -ne $rt -and (Test-GameProcess -ProcessId ([int]$rt.pid))) {
                $health = Get-BridgeHealth -RuntimeInfo $rt
                if ($null -ne $health -and $health.status -eq 'ok') {
                    if (-not $NeedSave -or $health.gameLoaded) {
                        Good ("ready after " + $elapsed + "s: port " + $rt.port + " pid " + $rt.pid + " gameLoaded=" + $health.gameLoaded + " unity=" + $health.unityVersion)
                        return $true
                    }
                    if ($elapsed -ge $nextProgress) {
                        Info ("  bridge is up but no save is loaded yet (" + $elapsed + "s); load a save in the game, or run without -RequireSave")
                        $nextProgress = $elapsed + 15
                    }
                }
                elseif ($elapsed -ge $nextProgress) {
                    Info ("  runtime.json found (port " + $rt.port + "), waiting for /health to answer (" + $elapsed + "s)")
                    $nextProgress = $elapsed + 10
                }
            }
            elseif ($elapsed -ge $nextProgress) {
                Info ("  game is up (pid " + (@(Get-Process -Name 'DSPGAME')[0].Id) + "), waiting for the bridge's first frame (" + $elapsed + "s)")
                $nextProgress = $elapsed + 10
            }
        }
        elseif ($elapsed -ge $nextProgress) {
            Info ("  waiting for DSPGAME.exe to appear (" + $elapsed + "s)")
            $nextProgress = $elapsed + 5
        }

        Start-Sleep -Seconds 2
    }

    Bad ("the bridge did not become ready within " + $WaitSeconds + "s")
    Show-StartupDiagnosis
    Info "  last 30 log lines:"
    Show-Log -WantLines 30
    return $false
}

# ------------------------------------------------------------------ window capture / input injection
# The bridge is the primary road for state; these helpers are the GUI fallback for the few things
# only the rendered window can show (layout, native dialogs, and "the plugin did not load at all").
# They use the same Win32 primitives any GUI automation plugin would: PrintWindow/BitBlt to read
# pixels and mouse_event/keybd_event to act. No third-party tool or injection is involved, so this
# keeps working even when BepInEx did not load.
function Initialize-DspWin32 {
    if ('DspWin32' -as [type]) { return }
    $cs = @'
using System;
using System.Runtime.InteropServices;
public class DspWin32 {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint f, IntPtr e);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] public static extern bool ClipCursor(IntPtr r);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }
}
'@
    Add-Type -TypeDefinition $cs -ErrorAction Stop
    Add-Type -AssemblyName System.Drawing -ErrorAction Stop
    # Physical pixels from here on. Without this, a 2560x1600 @200% desktop looks like 1280x800 to
    # this process, every coordinate is scaled, and a click lands somewhere else - the classic
    # "I can see the control but cannot click it" failure.
    [void][DspWin32]::SetProcessDPIAware()
}

function Get-GameWindow {
    param([switch]$Activate)
    $procs = @(Get-Process -Name 'DSPGAME' -ErrorAction SilentlyContinue | Sort-Object StartTime -Descending)
    if ($procs.Count -eq 0) { return $null }
    $proc = $procs[0]
    $hwnd = $proc.MainWindowHandle
    if ($hwnd -eq [IntPtr]::Zero) { return $null }
    if ($Activate) {
        if ([DspWin32]::IsIconic($hwnd)) { [void][DspWin32]::ShowWindow($hwnd, 9) }   # SW_RESTORE
        [void][DspWin32]::SetForegroundWindow($hwnd)
        Start-Sleep -Milliseconds 400
    }
    $r = New-Object 'DspWin32+RECT'
    [void][DspWin32]::GetWindowRect($hwnd, [ref]$r)
    [pscustomobject]@{
        Hwnd    = $hwnd
        Pid     = $proc.Id
        Left    = $r.Left
        Top     = $r.Top
        Width   = ($r.Right - $r.Left)
        Height  = ($r.Bottom - $r.Top)
        Visible = [DspWin32]::IsWindowVisible($hwnd)
        Iconic  = [DspWin32]::IsIconic($hwnd)
    }
}

function Measure-NonBlack {
    param($Bitmap)
    $nonBlack = 0
    $total = 0
    for ($y = 0; $y -lt $Bitmap.Height; $y += 16) {
        for ($x = 0; $x -lt $Bitmap.Width; $x += 16) {
            $c = $Bitmap.GetPixel($x, $y)
            $total++
            if (($c.R + $c.G + $c.B) -gt 24) { $nonBlack++ }
        }
    }
    if ($total -eq 0) { return 0.0 }
    return ($nonBlack / [double]$total)
}

function Save-GameShot {
    param([string]$Path, [switch]$Foreground)
    $w = Get-GameWindow -Activate:$Foreground
    if ($null -eq $w) { Warn 'the game is not running (no DSPGAME main window to capture)'; return $null }
    if ($w.Width -le 0 -or $w.Height -le 0) {
        Warn ('the game window has no usable size (' + $w.Width + 'x' + $w.Height + '); is it minimised?')
        return $null
    }

    $bmp = New-Object Drawing.Bitmap $w.Width, $w.Height
    $g = [Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    $ok = [DspWin32]::PrintWindow($w.Hwnd, $hdc, 2)     # 2 = PW_RENDERFULLCONTENT, needed for DirectX
    $g.ReleaseHdc($hdc)
    $g.Dispose()
    $method = 'PrintWindow'
    $ratio = Measure-NonBlack -Bitmap $bmp

    if ($ratio -lt 0.02) {
        # PrintWindow cannot always read a DirectX swap chain; capture what is on the screen instead.
        if (-not $Foreground) { Warn 'PrintWindow returned a black frame; falling back to a desktop capture (the window has to be visible)' }
        $g2 = [Drawing.Graphics]::FromImage($bmp)
        $g2.CopyFromScreen($w.Left, $w.Top, 0, 0, (New-Object Drawing.Size $w.Width, $w.Height))
        $g2.Dispose()
        $method = 'desktop-BitBlt'
        $ratio = Measure-NonBlack -Bitmap $bmp
    }

    $dir = Split-Path $Path -Parent
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $bmp.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    [pscustomobject]@{
        Path          = $Path
        Width         = $w.Width
        Height        = $w.Height
        Method        = $method
        NonBlackRatio = $ratio
        PrintWindowOk = $ok
        Pid           = $w.Pid
    }
}

function Invoke-GameClick {
    param([int]$X, [int]$Y, [string]$Button = 'left')
    $w = Get-GameWindow -Activate
    if ($null -eq $w) { Warn 'the game is not running'; return $false }
    # A synthetic click goes wherever the cursor is, so the cursor IS the target: there is no widget
    # lookup and nothing checks what was hit. That is why a -Mode shot first is the workflow.
    [void][DspWin32]::SetCursorPos($X, $Y)
    Start-Sleep -Milliseconds 150
    switch ($Button) {
        'left' {
            [DspWin32]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero)    # LEFTDOWN
            Start-Sleep -Milliseconds 70
            [DspWin32]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero)    # LEFTUP
        }
        'right' {
            [DspWin32]::mouse_event(0x0008, 0, 0, 0, [IntPtr]::Zero)    # RIGHTDOWN
            Start-Sleep -Milliseconds 70
            [DspWin32]::mouse_event(0x0010, 0, 0, 0, [IntPtr]::Zero)    # RIGHTUP
        }
        'double' {
            [DspWin32]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 50
            [DspWin32]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 90
            [DspWin32]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero); Start-Sleep -Milliseconds 50
            [DspWin32]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero)
        }
    }
    Start-Sleep -Milliseconds 300
    return $true
}

function Resolve-VirtualKey {
    param([string]$Name, [int]$Code)
    if ($Code -gt 0) { return $Code }
    if ([string]::IsNullOrWhiteSpace($Name)) { return -1 }
    $map = @{
        'escape' = 27; 'esc' = 27; 'enter' = 13; 'return' = 13; 'tab' = 9; 'space' = 32;
        'backspace' = 8; 'delete' = 46; 'insert' = 45; 'home' = 36; 'end' = 35;
        'pageup' = 33; 'pagedown' = 34; 'up' = 38; 'down' = 40; 'left' = 37; 'right' = 39;
        'shift' = 16; 'ctrl' = 17; 'control' = 17; 'alt' = 18;
        'f1' = 112; 'f2' = 113; 'f3' = 114; 'f4' = 115; 'f5' = 116; 'f6' = 117;
        'f7' = 118; 'f8' = 119; 'f9' = 120; 'f10' = 121; 'f11' = 122; 'f12' = 123
    }
    $key = $Name.Trim().ToLowerInvariant()
    if ($map.ContainsKey($key)) { return [int]$map[$key] }
    if ($key -match '^0x([0-9a-f]{1,2})$') { return [Convert]::ToInt32($Matches[1], 16) }
    if ($key -match '^\d{1,3}$') { return [int]$key }
    return -1
}

function Invoke-GameKey {
    param([int]$Code, [int]$Repeat = 1, [int]$HoldMs = 60)
    $w = Get-GameWindow -Activate
    if ($null -eq $w) { Warn 'the game is not running'; return $false }
    $times = 1
    if ($Repeat -gt 1) { $times = $Repeat }
    for ($i = 0; $i -lt $times; $i++) {
        [DspWin32]::keybd_event([byte]$Code, 0, 0, [IntPtr]::Zero)          # key down
        Start-Sleep -Milliseconds $HoldMs
        [DspWin32]::keybd_event([byte]$Code, 0, 2, [IntPtr]::Zero)          # key up
        Start-Sleep -Milliseconds 120
    }
    return $true
}

function Get-GameWindowShape {
    param($Window)
    $style = [DspWin32]::GetWindowLong($Window.Hwnd, -16)
    # Borderless fullscreen (Unity FullScreenWindow) is a WS_POPUP window: no WS_CAPTION bits.
    $captioned = (($style -band 0x00C00000) -ne 0)
    [pscustomobject]@{
        Hwnd      = $Window.Hwnd
        Style     = $style
        Captioned = $captioned
        Left      = $Window.Left
        Top       = $Window.Top
        Width     = $Window.Width
        Height    = $Window.Height
    }
}

function Invoke-GameToggleMode {
    param($Window)
    [void][DspWin32]::SetForegroundWindow($Window.Hwnd)
    Start-Sleep -Milliseconds 500
    [DspWin32]::keybd_event(0x12, 0, 0, [IntPtr]::Zero)     # Alt down
    Start-Sleep -Milliseconds 80
    [DspWin32]::keybd_event(0x0D, 0, 0, [IntPtr]::Zero)     # Enter down
    Start-Sleep -Milliseconds 120
    [DspWin32]::keybd_event(0x0D, 0, 2, [IntPtr]::Zero)     # Enter up
    Start-Sleep -Milliseconds 80
    [DspWin32]::keybd_event(0x12, 0, 2, [IntPtr]::Zero)     # Alt up
    Start-Sleep -Milliseconds 1800
}

function Invoke-Silent {
    Head 'silent mode: keep the game running off-screen'
    $win = Get-GameWindow
    if ($null -eq $win) { Bad 'the game is not running (start it with -Mode up first)'; exit 2 }
    $shape = Get-GameWindowShape -Window $win
    if (-not $shape.Captioned) {
        Info '  the game is in borderless fullscreen; asking it to switch to windowed with Alt+Enter'
        Invoke-GameToggleMode -Window $win
        $win = Get-GameWindow
        if ($null -eq $win) { Bad 'the game window disappeared after Alt+Enter'; exit 2 }
        $shape = Get-GameWindowShape -Window $win
    }
    if (-not $shape.Captioned) {
        Bad 'still borderless fullscreen: this build did not accept Alt+Enter'
        Info '  switch it once by hand: Settings -> Picture -> Display mode -> Windowed, then rerun -Mode silent'
        exit 2
    }
    # D-B6: place the window left of the WHOLE virtual desktop (SM_XVIRTUALSCREEN), so a
    # secondary monitor to the left of the primary does not keep it visible.
    $vx = [DspWin32]::GetSystemMetrics(76)   # SM_XVIRTUALSCREEN
    $vy = [DspWin32]::GetSystemMetrics(77)   # SM_YVIRTUALSCREEN
    $x = $vx - $shape.Width - 60
    $y = $vy + 40
    [void][DspWin32]::SetWindowPos($win.Hwnd, [IntPtr]::Zero, $x, $y, 0, 0, 0x0001 -bor 0x0004 -bor 0x0010)
    # Silent mode must never trap the cursor: drop any OS-level clip held by the game.
    [void][DspWin32]::ClipCursor([IntPtr]::Zero)
    Start-Sleep -Milliseconds 700
    $after = Get-GameWindow
    if ($null -eq $after) { Bad 'the game window disappeared after moving it'; exit 2 }
    if ($after.Left -gt ($vx - 50)) { Warn ('the window did not move fully off-screen; it is at ' + $after.Left + ',' + $after.Top) }
    Good ('silent: the game window is off-screen at ' + $after.Left + ',' + $after.Top + ' (' + $after.Width + 'x' + $after.Height + ')')
    Info '  the game keeps running and the bridge keeps answering: use the MCP tools or -Mode status'
    Info '  restore with: -Mode show   (pixel click/key need the window back on screen)'
}

function Invoke-Show {
    Head 'show mode: bring the game window back on screen'
    $win = Get-GameWindow
    if ($null -eq $win) { Bad 'the game is not running'; exit 2 }
    $sw = [DspWin32]::GetSystemMetrics(0)
    $sh = [DspWin32]::GetSystemMetrics(1)
    $x = [int](($sw - $win.Width) / 2)
    $y = [int](($sh - $win.Height) / 2)
    [void][DspWin32]::SetWindowPos($win.Hwnd, [IntPtr]::Zero, $x, $y, 0, 0, 0x0001 -bor 0x0004)
    [void][DspWin32]::SetForegroundWindow($win.Hwnd)
    Start-Sleep -Milliseconds 600
    $after = Get-GameWindow
    Good ('shown: the game window is at ' + $after.Left + ',' + $after.Top + ' (' + $after.Width + 'x' + $after.Height + ')')
    Info '  run -Mode fullscreen to go back to borderless fullscreen'
}

function Invoke-Fullscreen {
    Head 'fullscreen mode: restore borderless fullscreen'
    $win = Get-GameWindow
    if ($null -eq $win) { Bad 'the game is not running'; exit 2 }
    $shape = Get-GameWindowShape -Window $win
    if ($shape.Captioned) {
        Invoke-GameToggleMode -Window $win
        $win = Get-GameWindow
        if ($null -eq $win) { Bad 'the game window disappeared after Alt+Enter'; exit 2 }
        $shape = Get-GameWindowShape -Window $win
    }
    if ($shape.Captioned) {
        Bad 'still windowed: this build did not accept Alt+Enter'
        Info '  switch it by hand: Settings -> Picture -> Display mode -> Borderless fullscreen'
        exit 2
    }
    Good ('fullscreen: borderless fullscreen restored (' + $shape.Width + 'x' + $shape.Height + ')')
}

function Invoke-Shot {
    Head "screenshot the game window"
    $path = $Out
    if ([string]::IsNullOrWhiteSpace($path)) {
        if (-not (Test-Path $logArchiveDir)) { New-Item -ItemType Directory -Force -Path $logArchiveDir | Out-Null }
        $path = Join-Path $logArchiveDir ('shot-' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.png')
    }
    $s = Save-GameShot -Path $path -Foreground:$Foreground
    if ($null -eq $s) { exit 2 }
    Good ("saved   : " + $s.Path)
    Info ("          " + $s.Width + "x" + $s.Height + " via " + $s.Method + ", non-black " + ('{0:P1}' -f $s.NonBlackRatio) + ", pid " + $s.Pid)
    if ($s.NonBlackRatio -lt 0.02) { Warn 'the frame is almost entirely black: the window may be minimised or not rendering (retry with -Foreground)' }
}

function Invoke-Click {
    Head "synthetic mouse click"
    if ($X -lt 0 -or $Y -lt 0) {
        Bad 'click needs -X and -Y (physical screen pixels; take a -Mode shot first to pick them)'
        exit 2
    }
    if (-not (Invoke-GameClick -X $X -Y $Y -Button $Button)) { exit 2 }
    Good ("clicked " + $Button + " at " + $X + "," + $Y + " (physical pixels; the cursor stays there)")
    Info '  check the result with: -Mode shot'
}

function Invoke-Keystroke {
    Head "synthetic key press"
    $code = Resolve-VirtualKey -Name $Key -Code $VK
    if ($code -le 0) {
        Bad 'key needs -Key <name> (escape, enter, tab, space, f1..f12, up/down/left/right, 0x1B) or -VK <code>'
        exit 2
    }
    if (-not (Invoke-GameKey -Code $code -Repeat $Repeat)) { exit 2 }
    $times = 1
    if ($Repeat -gt 1) { $times = $Repeat }
    Good ("sent virtual key " + $code + " x" + $times)
}

# ------------------------------------------------------------------ modes
function Show-Status {
    Head "DSP runtime bridge status"
    Info ("  repo  : " + $repoRoot)
    Info ("  game  : " + $GameDir)

    $procs = @(Get-Process -Name 'DSPGAME' -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) { Warn "DSPGAME.exe is not running" }
    else {
        foreach ($p in $procs) {
            Info ("  game  : pid " + $p.Id + ", started " + $p.StartTime + ", uptime " + [int]((Get-Date) - $p.StartTime).TotalSeconds + "s")
        }
    }

    $gamePids = @($procs | ForEach-Object { $_.Id })
    $sidecarOrphans = @(Get-IcarusSidecars | Where-Object { $gamePids -notcontains $_.ParentPid })
    if ($sidecarOrphans.Count -gt 0) {
        Warn ("IcarusII sidecar pid " + (($sidecarOrphans | ForEach-Object { $_.Pid }) -join ', ') + " is orphaned and holds 127.0.0.1:8765 - fix: dev-loop.ps1 -Mode icarus -Fix")
    }

    $rt = Get-RuntimeInfo
    if ($null -eq $rt) {
        Warn "no runtime.json found (the in-game bridge has not started)"
        foreach ($c in (Get-RuntimeCandidates)) { Info ("        looked in: " + $c) }
    }
    else {
        Good ("runtime.json: " + $rt.__path)
        Info ("        port=" + $rt.port + " pid=" + $rt.pid + " schemaVersion=" + $rt.schemaVersion + " allowWrites=" + $rt.allowWrites + " startedAt=" + $rt.startedAt)
        if (Test-GameProcess -ProcessId ([int]$rt.pid)) { Good ("process " + $rt.pid + " is alive") }
        else { Warn ("process " + $rt.pid + " is NOT alive: stale runtime.json (the game probably exited)") }

        $health = Get-BridgeHealth -RuntimeInfo $rt
        if ($null -eq $health) { Bad ("/health did not answer (port " + $rt.port + ")") }
        else {
            Good ("/health -> status=" + $health.status + " gameLoaded=" + $health.gameLoaded + " unityVersion=" + $health.unityVersion + " snapshotTick=" + $health.snapshotTick)
            if (-not $health.gameLoaded) { Warn "no save is loaded (main menu): /state will be mostly empty - load a save to debug" }
        }
    }

    $cfgExists = Test-Path $bridgeCfgPath
    Info ("  cfg   : " + $bridgeCfgPath + "   (" + $(if ($cfgExists) { "present" } else { "not written yet - the game has never run with the plugin" }) + ")")

    Head "log"
    $files = Get-LogFiles
    if ($files.Count -eq 0) { Warn ("no log yet at " + $gameLogPath) }
    else {
        Info ("  archives: " + @(Get-ChildItem $logArchiveDir -Filter 'LogOutput-*.log' -File -ErrorAction SilentlyContinue).Count + " file(s) under " + $logArchiveDir)
        Show-StartupDiagnosis
        Info ""
        Info "  last $Lines line(s) of the newest log:"
        Show-Log -WantLines $Lines -Pattern $Filter -Index $Back
    }
}

function Invoke-Verify {
    Head "live verification (tools\verify-live.ps1)"
    $out = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'verify-live.ps1') 2>&1 | Out-String
    Write-Host $out
    if ($out -match 'ALL LIVE CHECKS PASSED') { Good "live verification passed"; return $true }
    Bad "live verification did not pass (see the output above; exit code $LASTEXITCODE)"
    return $false
}

function Set-BridgeCfgKey {
    param([string]$Key, [string]$Value)
    $dir = Split-Path $bridgeCfgPath -Parent
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    if (-not (Test-Path $bridgeCfgPath)) {
        $init = "[Bridge]`r`n`r`n" + $Key + " = " + $Value + "`r`n"
        [System.IO.File]::WriteAllText($bridgeCfgPath, $init, $utf8NoBom)
        Good ("created cfg with [Bridge] " + $Key + " = " + $Value)
        return
    }
    $text = Get-Content $bridgeCfgPath -Raw -Encoding UTF8
    $pattern = '(?m)^(\s*' + [regex]::Escape($Key) + '\s*=)[^\r\n]*'
    if ([regex]::IsMatch($text, $pattern)) {
        $new = [regex]::Replace($text, $pattern, ('${1} ' + $Value))
    }
    elseif ($text -match '(?m)^\s*\[Bridge\]\s*\r?$') {
        $new = [regex]::Replace($text, '(?m)^(\s*\[Bridge\]\s*\r?\n)', ('${1}' + $Key + ' = ' + $Value + "`r`n"), 1)
    }
    else {
        $new = $text.TrimEnd() + "`r`n`r`n[Bridge]`r`n" + $Key + " = " + $Value + "`r`n"
    }
    if ($new -ne $text) {
        [System.IO.File]::WriteAllText($bridgeCfgPath, $new, $utf8NoBom)
    }
    Good ("set [Bridge] " + $Key + " = " + $Value)
}

function Apply-LaunchCfg {
    if ($Background) {
        Set-BridgeCfgKey -Key 'KeepRunningInBackground' -Value 'true'
        Set-BridgeCfgKey -Key 'MuteInBackground' -Value 'true'
        Set-BridgeCfgKey -Key 'BackgroundOnStartup' -Value 'true'
    }
    if (-not [string]::IsNullOrWhiteSpace($LoadSave)) {
        $val = $LoadSave.Trim()
        if ($val -eq 'none' -or $val -eq 'off' -or $val -eq 'clear') { $val = '' }
        Set-BridgeCfgKey -Key 'AutoLoadSave' -Value $val
        Set-BridgeCfgKey -Key 'AutoLoadOnce' -Value 'true'
    }
}

function Invoke-Up {
    param([bool]$NeedSave = $false)
    Head "bring up the debug environment"
    Apply-LaunchCfg
    if (Test-Path $gameLogPath) {
        $a = Archive-Log -Tag 'previous'
        if ($a) { Info ("  archived previous log: " + $a) }
    }
    $icarus = Clear-IcarusOrphans
    if ($icarus.Killed.Count -gt 0) { Warn ("cleared orphan IcarusII sidecar(s): " + ($icarus.Killed -join ', ')) }
    if ($icarus.RuntimeRemoved) { Info "  removed stale %APPDATA%\icarus-ii\runtime.json" }
    if (-not (Start-Game)) { return $false }
    $ok = Wait-Bridge -WaitSeconds $TimeoutSec -NeedSave $NeedSave -GraceSec $GraceSec
    $rt = Get-RuntimeInfo
    $gamePid = 0
    if ($null -ne $rt) { $gamePid = [int]$rt.pid }
    elseif (Test-GameProcess) { $gamePid = @(Get-Process -Name 'DSPGAME')[0].Id }
    $a = Archive-Log -Tag $(if ($ok) { 'ready' } else { 'failed' }) -GameProcessId $gamePid
    if ($a) { Info ("  archived this run's log: " + $a) }
    if ($ok) {
        Info ""
        Info "  the game stays running; use the MCP tools or -Mode verify / -Mode log from here."
    }
    return $ok
}

function Set-WritesMode {
    param([string]$Setting)
    if ($Setting -eq 'keep') { return }
    if (-not (Test-Path $bridgeCfgPath)) {
        Warn "-Writes ignored: the bridge config does not exist yet (start the game once)"
        return
    }
    $want = 'false'
    if ($Setting -eq 'on') { $want = 'true' }
    $text = Get-Content $bridgeCfgPath -Raw -Encoding UTF8
    $new = $text -replace '(?m)^(\s*AllowWrites\s*=\s*)(true|false)', ('${1}' + $want)
    if ($new -eq $text) { Warn ("AllowWrites was already " + $want + " (or the key was not found)") ; return }
    # D-B6: PS 5.1 "-Encoding UTF8" writes a BOM; BepInEx's INI parser did not like it. Use
    # .NET UTF8Encoding($false) so the cfg stays BOM-less.
    [System.IO.File]::WriteAllText($bridgeCfgPath, $new, (New-Object System.Text.UTF8Encoding($false)))
    Good ("set [Bridge] AllowWrites = " + $want + " (hot-reloaded within ~2 s, no restart needed)")
}

# ------------------------------------------------------------------ doctor
# Offline preflight: everything here is answerable without the game running, and every
# check points at the same failure this package already hit once (a loader/core rollback
# that made BepInEx silently not inject, or the plugin silently not load).

function Get-FileVersionText([string]$Path) {
    try { return (Get-Item $Path).VersionInfo.FileVersion } catch { return '' }
}

function Test-PortInUse([int]$Port) {
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $iar = $client.BeginConnect('127.0.0.1', $Port, $null, $null)
        if (-not $iar.AsyncWaitHandle.WaitOne(300)) { return $false }
        try { $client.EndConnect($iar) } catch { return $false }
        return $true
    }
    catch { return $false }
    finally { $client.Close() }
}

function Get-BridgeConfigValue([string]$Text, [string]$Key) {
    $m = [regex]::Match($Text, '(?mi)^\s*' + [regex]::Escape($Key) + '\s*=\s*(.+?)\s*$')
    if ($m.Success) { return $m.Groups[1].Value }
    return ''
}

function Show-Doctor {
    Head "doctor: installed environment (no game required)"
    $payload = Join-Path $repoRoot 'game-side-patch'
    $payloadCore = Join-Path $payload 'BepInEx\core'
    $installedCore = Join-Path $GameDir 'BepInEx\core'
    $fail = 0
    $advisory = 0

    Info ("  game    : " + $GameDir)
    Info ("  payload : " + $payload)

    # ---- 1. the game itself
    $exe = Join-Path $GameDir 'DSPGAME.exe'
    if (Test-Path $exe) {
        Good ("DSPGAME.exe present (file version " + (Get-FileVersionText $exe) + ")")
    }
    else { Bad "DSPGAME.exe is missing from the game directory"; $fail++ }

    # ---- 2. the Doorstop loader files must equal the shipped payload
    # The payload ships ONE loader generation (currently Doorstop 3.4.0 + BepInEx 5.4.17);
    # a mixed set (e.g. Doorstop 4 winhttp.dll with a Doorstop 3 ini) fails SILENTLY on
    # Unity 2022 -- the game starts vanilla and no log is written at all.
    $payloadIni = Join-Path $payload 'doorstop_config.ini'
    $payloadDialect = ''
    if (Test-Path $payloadIni) {
        $pi = Get-Content $payloadIni -Raw
        if ($pi -match '(?m)^\s*\[UnityDoorstop\]') { $payloadDialect = '3' }
        elseif ($pi -match 'target_assembly') { $payloadDialect = '4' }
    }
    $loaderBad = @()
    foreach ($name in @('winhttp.dll', 'doorstop_config.ini', 'changelog.txt')) {
        $inst = Join-Path $GameDir $name
        $want = Join-Path $payload $name
        if (-not (Test-Path $inst)) {
            $loaderBad += $name
            Bad ($name + " is missing (the Doorstop loader was never installed)")
            continue
        }
        if (-not (Test-Path $want)) { continue }
        $hInst = (Get-FileHash $inst -Algorithm SHA256).Hash
        $hWant = (Get-FileHash $want -Algorithm SHA256).Hash
        if ($hInst -eq $hWant) {
            Good ($name + " matches the shipped Doorstop payload (" + (Get-Item $inst).Length + " bytes)")
        }
        else {
            $loaderBad += $name
            Bad ($name + " differs from the payload (" + (Get-Item $inst).Length + " bytes): the loader was replaced or rolled back")
        }
    }
    if ($loaderBad.Count -gt 0) {
        $fail++
        Info "        fix: run tools\install-game-side.ps1 (it backs up the current files first)"
    }

    # ---- 3. the doorstop config must speak the payload's dialect (Doorstop 3 vs 4)
    $ini = Join-Path $GameDir 'doorstop_config.ini'
    if (Test-Path $ini) {
        $iniText = Get-Content $ini -Raw
        $instDialect = ''
        if ($iniText -match '(?m)^\s*\[UnityDoorstop\]') { $instDialect = '3' }
        elseif ($iniText -match 'target_assembly') { $instDialect = '4' }
        if ($instDialect -and $payloadDialect -and ($instDialect -ne $payloadDialect)) {
            Bad ("doorstop_config.ini is Doorstop " + $instDialect + " format but the shipped payload is Doorstop " + $payloadDialect + ": loader and config are from different generations, injection fails silently")
            $fail++
        }
        elseif ($instDialect) { Good ("doorstop_config.ini is Doorstop " + $instDialect + " format (matches the shipped payload)") }
        else { Warn "doorstop_config.ini has no recognisable Doorstop section: unexpected format"; $advisory++ }
        if (($iniText -match 'targetAssembly\s*=\s*BepInEx\\core\\BepInEx\.Preloader\.dll') -or
            ($iniText -match 'target_assembly\s*=\s*BepInEx\\core\\BepInEx\.Preloader\.dll')) {
            Good "the config points at BepInEx\core\BepInEx.Preloader.dll"
        }
        else {
            Warn "doorstop_config.ini does not point at BepInEx\core\BepInEx.Preloader.dll"
            $advisory++
        }
        $dv = Join-Path $GameDir '.doorstop_version'
        if (Test-Path $dv) { Info ("        .doorstop_version: " + ((Get-Content $dv -Raw).Trim()) + " (leftover marker, ignored by the Doorstop 3 loader)") }
    }

    # ---- 4. the BepInEx core must match the payload (5.4.x)
    if (Test-Path $installedCore) {
        $payloadFiles = @(Get-ChildItem $payloadCore -File -ErrorAction SilentlyContinue)
        $missing = @()
        foreach ($f in $payloadFiles) {
            if (-not (Test-Path (Join-Path $installedCore $f.Name))) { $missing += $f.Name }
        }
        if ($missing.Count -eq 0) { Good ("all " + $payloadFiles.Count + " payload core files are present") }
        else {
            Bad ("the installed BepInEx core is missing " + $missing.Count + " payload file(s): " + ($missing -join ', '))
            $fail++
        }

        $coreDll = Join-Path $installedCore 'BepInEx.dll'
        $payloadDll = Join-Path $payloadCore 'BepInEx.dll'
        if ((Test-Path $coreDll) -and (Test-Path $payloadDll)) {
            $v = Get-FileVersionText $coreDll
            $same = ((Get-FileHash $coreDll -Algorithm SHA256).Hash -eq (Get-FileHash $payloadDll -Algorithm SHA256).Hash)
            if ($same) { Good ("BepInEx core matches the payload (version " + $v + ")") }
            else { Warn ("BepInEx core differs from the payload (installed version " + $v + "): mixed versions can fail silently on Unity 2022"); $advisory++ }
        }
    }
    else { Bad "BepInEx\core is missing (BepInEx is not installed in the game directory)"; $fail++ }

    # ---- 5. the bridge plugin: installed dll vs local build vs payload
    $pluginDll = Join-Path $GameDir 'BepInEx\plugins\DspBridge\DspBridge.dll'
    $buildDll = Join-Path $repoRoot 'DspBridge\bin\Release\DspBridge.dll'
    $payloadPlugin = Join-Path $payload 'BepInEx\plugins\DspBridge\DspBridge.dll'
    if (Test-Path $pluginDll) {
        $hInst = (Get-FileHash $pluginDll -Algorithm SHA256).Hash
        $hBuild = ''
        if (Test-Path $buildDll) { $hBuild = (Get-FileHash $buildDll -Algorithm SHA256).Hash }
        $hPayload = ''
        if (Test-Path $payloadPlugin) { $hPayload = (Get-FileHash $payloadPlugin -Algorithm SHA256).Hash }
        if ($hBuild -and $hInst -eq $hBuild) {
            Good ("DspBridge.dll matches the local Release build (" + (Get-Item $pluginDll).Length + " bytes)")
        }
        elseif ($hPayload -and $hInst -eq $hPayload) {
            Warn "DspBridge.dll matches the shipped payload but not the local build: run tools\build-and-deploy.ps1 to redeploy the current source"
            $advisory++
        }
        else { Bad "DspBridge.dll matches neither the local build nor the payload (stale or hand-edited)"; $fail++ }
    }
    else {
        Bad "BepInEx\plugins\DspBridge\DspBridge.dll is missing (the bridge will not load)"
        Info "        fix: run tools\build-and-deploy.ps1"
        $fail++
    }

    $mcpDll = Join-Path $repoRoot 'DspMcpBridge\bin\Release\net10.0\DspMcpBridge.dll'
    $launcher = Join-Path $PSScriptRoot 'run-dsp-mcp.cmd'
    if ((Test-Path $mcpDll) -and (Test-Path $launcher)) {
        Good "MCP server built (DspMcpBridge.dll) and launcher present (run-dsp-mcp.cmd)"
    }
    else { Bad "the MCP server build and/or tools\run-dsp-mcp.cmd is missing; run tools\setup-machine.ps1"; $fail++ }

    # ---- 6. bridge config + port
    $port = 17890
    if (Test-Path $bridgeCfgPath) {
        $cfgText = Get-Content $bridgeCfgPath -Raw
        $cfgPort = Get-BridgeConfigValue -Text $cfgText -Key 'Port'
        $cfgWrites = Get-BridgeConfigValue -Text $cfgText -Key 'AllowWrites'
        if ($cfgPort -match '^\d+$') { $port = [int]$cfgPort }
        Good ("bridge config present: Port=" + $port + " AllowWrites=" + $cfgWrites)
        if ($cfgWrites -eq 'true') { Warn "AllowWrites=true: /command is armed (fine while debugging, switch it back to false afterwards)"; $advisory++ }
    }
    else { Warn "no bridge config yet (written on the first start; defaults: Port=17890, AllowWrites=false)"; $advisory++ }
    # ---- 7. runtime.json freshness (checked before the port so a live game is not flagged as a conflict)
    $rt = Get-RuntimeInfo
    $runtimeLive = ($null -ne $rt) -and (Test-GameProcess -ProcessId ([int]$rt.pid))
    if ($null -eq $rt) { Good "no runtime.json (nothing stale; the bridge writes it once the game is up)" }
    elseif ($runtimeLive) {
        Good ("runtime.json describes the live game: pid=" + $rt.pid + " port=" + $rt.port)
    }
    else { Warn ("runtime.json is stale: pid " + $rt.pid + " is not running (a clean exit now deletes it)"); $advisory++ }

    if (Test-PortInUse -Port $port) {
        if ($runtimeLive -and ([int]$rt.port -eq $port)) {
            Good ("port " + $port + " is in use by the live game described by runtime.json")
        }
        else {
            Bad ("port " + $port + " is already in use (another game instance or a leftover process)")
            Info "        fix: tools\dev-loop.ps1 -Mode down, then -Mode up"
            $fail++
        }
    }
    else { Good ("port " + $port + " is free") }

    # ---- 8. log evidence from previous runs (a loaded bridge used to be visible only here)
    $evidence = ''
    $candidates = @()
    if (Test-Path $gameLogPath) { $candidates += (Get-Item $gameLogPath) }
    $candidates += @(Get-ChildItem $logArchiveDir -Filter 'LogOutput-*.log' -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1)
    foreach ($c in $candidates) {
        $all = Get-Content $c.FullName -Raw
        if ($all -match '\[DspBridge\].*http://127\.0\.0\.1:') { $evidence = $c.FullName + " (bridge listened)"; break }
        if ($all -match '\[DspBridge\]') { $evidence = $c.FullName + " ([DspBridge] lines present)"; break }
    }
    if ($evidence) { Good ("log evidence: " + $evidence) }
    else { Warn "no log with a [DspBridge] line yet: start the game once (tools\dev-loop.ps1 -Mode up)"; $advisory++ }

    # ---- 9. r2modman profiles would overwrite the game directory on Start modded
    $profilesRoot = Join-Path $realAppData 'r2modmanPlus-local\DysonSphereProgram\profiles'
    if (Test-Path $profilesRoot) {
        $profiles = @(Get-ChildItem $profilesRoot -Directory -ErrorAction SilentlyContinue)
        Info ("  r2modman: " + $profiles.Count + " profile(s) under " + $profilesRoot)
        foreach ($p in $profiles) {
            $pWinhttp = Join-Path $p.FullName 'winhttp.dll'
            $pCore = Join-Path $p.FullName 'BepInEx\core\BepInEx.dll'
            $pPlugin = Join-Path $p.FullName 'BepInEx\plugins\DspBridge\DspBridge.dll'
            $pVer = '?'
            if (Test-Path $pCore) { $pVer = Get-FileVersionText $pCore }
            $pSize = 0
            if (Test-Path $pWinhttp) { $pSize = (Get-Item $pWinhttp).Length }
            if (Test-Path $pPlugin) {
                # D-B6: $pluginDll may be missing (bridge not deployed); do not let Get-FileHash
                # throw and abort Show-Doctor midway.
                if (Test-Path $pluginDll) {
                    $same = ((Get-FileHash $pPlugin -Algorithm SHA256).Hash -eq (Get-FileHash $pluginDll -Algorithm SHA256).Hash)
                    if ($same) { Good ("profile '" + $p.Name + "' carries the same DspBridge.dll (safe for r2modman launches)") }
                    else { Warn ("profile '" + $p.Name + "' carries a different DspBridge.dll: run tools\install-r2modman-profile.ps1 -Profile '" + $p.Name + "'"); $advisory++ }
                }
                else {
                    Warn ("profile '" + $p.Name + "' carries DspBridge.dll but the game directory has none: run tools\build-and-deploy.ps1"); $advisory++
                }
            }
            else {
                Warn ("profile '" + $p.Name + "' has no DspBridge plugin (BepInEx " + $pVer + ", winhttp " + $pSize + " bytes): Start modded rebuilds the game directory from this profile and the bridge disappears")
                $advisory++
            }
        }
    }
    else { Info "  r2modman: no DSP profile directory found (Steam launches only)" }

    Info ""
    if ($fail -eq 0) {
        if ($advisory -eq 0) { Good "DOCTOR OK: environment matches the shipped layout, no advisories." }
        else { Good ("DOCTOR OK: no blocking problems (" + $advisory + " advisory item(s) above).") }
        return $true
    }
    Bad ("DOCTOR FAILED: " + $fail + " blocking problem(s) above.")
    return $false
}

# ------------------------------------------------------------------ dispatch
switch ($Mode) {
    'status' { Show-Status }
    'doctor' { if (-not (Show-Doctor)) { exit 1 } }
    'log' {
        Head "BepInEx log"
        Show-Log -WantLines $Lines -Pattern $Filter -Index $Back -Stream ([bool]$Follow)
    }
    'up' {
        Set-WritesMode -Setting $Writes
        Show-Status
        if (-not (Invoke-Up -NeedSave ([bool]$RequireSave))) { exit 1 }
    }
    'down' {
        Head "stop the game"
        $rt = Get-RuntimeInfo
        $gamePid = 0
        if ($null -ne $rt) { $gamePid = [int]$rt.pid }
        if (-not (Stop-Game)) { exit 1 }
        $a = Archive-Log -Tag 'final' -GameProcessId $gamePid
        if ($a) { Info ("  archived final log: " + $a) }
        $icarus = Clear-IcarusOrphans
        if ($icarus.Killed.Count -gt 0) { Info ("  cleared IcarusII sidecar(s) left behind: " + ($icarus.Killed -join ', ')) }
        if ($icarus.RuntimeRemoved) { Info "  removed stale %APPDATA%\icarus-ii\runtime.json" }
    }
    'restart' {
        Set-WritesMode -Setting $Writes
        & $PSCommandPath -Mode down -GameDir $GameDir -NoArchive:$NoArchive
        if (-not (Invoke-Up -NeedSave ([bool]$RequireSave))) { exit 1 }
    }
    'cycle' {
        Set-WritesMode -Setting $Writes
        & $PSCommandPath -Mode down -GameDir $GameDir -NoArchive:$NoArchive
        if (-not (Invoke-Up -NeedSave ([bool]$RequireSave))) { exit 1 }
        if (-not (Invoke-Verify)) { exit 1 }
        Head "log tail after verification"
        Show-Log -WantLines $Lines -Pattern $Filter -Index $Back
    }
    'verify' { if (-not (Invoke-Verify)) { exit 1 } }
    'shot' { Initialize-DspWin32; Invoke-Shot }
    'click' { Initialize-DspWin32; Invoke-Click }
    'key' { Initialize-DspWin32; Invoke-Keystroke }
    'silent' { Initialize-DspWin32; Invoke-Silent }
    'show' { Initialize-DspWin32; Invoke-Show }
    'fullscreen' { Initialize-DspWin32; Invoke-Fullscreen }
    'icarus' {
        Show-IcarusStatus -State (Get-IcarusState)
        if ($Fix) {
            Head "clear orphan IcarusII sidecar(s)"
            $c = Clear-IcarusOrphans
            if ($c.Killed.Count -gt 0) { Good ("stopped pid " + ($c.Killed -join ', ')) } else { Info "  nothing to stop" }
            if ($c.Failed.Count -gt 0) { Warn ("could not stop pid " + ($c.Failed -join ', ') + " (access denied?)") }
            if ($c.RuntimeRemoved) { Good "removed stale runtime.json" }
            elseif ($c.RuntimePresent) { Info "  runtime.json describes a live sidecar (left as is)" }
            else { Info "  no runtime.json to remove" }
            Show-IcarusStatus -State (Get-IcarusState)
            if (Test-GameProcess) { Info "  the game is running: run -Mode restart so IcarusII spawns a fresh sidecar on 8765" }
        }
        else {
            Info ""
            Info "  add -Fix to stop orphan sidecar(s) and remove a stale runtime.json"
        }
    }
    'watch' {
        Set-WritesMode -Setting $Writes
        Head "watchdog (Ctrl+C to stop)"
        $stopAt = $null
        if ($DurationSec -gt 0) { $stopAt = (Get-Date).AddSeconds($DurationSec) }
        while ($true) {
            $stamp = Get-Date -Format 'HH:mm:ss'
            $rt = Get-RuntimeInfo
            $alive = Test-GameProcess
            if ($alive -and $null -ne $rt -and (Test-GameProcess -ProcessId ([int]$rt.pid))) {
                $health = Get-BridgeHealth -RuntimeInfo $rt
                if ($null -ne $health) {
                    Info ("[" + $stamp + "] pid " + $rt.pid + " port " + $rt.port + " status=" + $health.status + " gameLoaded=" + $health.gameLoaded + " tick=" + $health.snapshotTick)
                }
                else { Warn ("[" + $stamp + "] pid " + $rt.pid + " alive but /health is not answering") }
            }
            elseif ($alive) { Warn ("[" + $stamp + "] DSPGAME is running but the bridge has not started yet") }
            else {
                Warn ("[" + $stamp + "] the game is not running")
                if ($AutoRestart) {
                    Info ("[" + $stamp + "] -AutoRestart: bringing it back up")
                    Invoke-Up -NeedSave ([bool]$RequireSave) | Out-Null
                }
            }
            if ($null -ne $stopAt -and (Get-Date) -ge $stopAt) { Info ("[" + $stamp + "] duration reached; stopping the watchdog (the game keeps running)"); break }
            Start-Sleep -Seconds $IntervalSec
        }
    }
}
