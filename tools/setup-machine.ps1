<#
    setup-machine.ps1 -- one-time preparation after extracting this package on a new PC.

    What it does:
      1. Verifies the .NET toolchain. A full source checkout uses a portable or system
         .NET SDK to build; a slim runtime package uses the system dotnet on PATH and
         only needs the .NET 10 runtime. In the slim layout setup keeps the prebuilt
         binaries and skips rebuilding instead of failing.
      2. Locates the game install (or accepts it via -GameDir / $env:DSP_GAME_DIR) and writes
         it to tools\machine.config, which every other script reads.
      3. Rewrites .mcp.json and generates MCP-REGISTRATION.txt with THIS machine's absolute
         paths, because MCP client configs need absolute paths.
      4. In a source checkout with an SDK and references: builds both projects and runs
         the offline test suites. A slim runtime package skips this step and uses the
         prebuilt binaries.

    Usage:
        powershell -NoProfile -ExecutionPolicy Bypass -File tools\setup-machine.ps1
        ... -GameDir "D:\SteamLibrary\steamapps\common\Dyson Sphere Program"
        ... -SkipBuild      # only fix up paths
#>

param(
    [string]$GameDir = '',
    [switch]$SkipBuild,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'dspenv.ps1')

$repoRoot = Split-Path $PSScriptRoot -Parent
$problems = @()
$isPortable = Test-Path (Join-Path $DspWs 'dotnet-sdk\dotnet.exe')
$hasSdk = $false
$runtimeOk = $false

# Two layouts share these scripts:
#   * source checkout / full bundle: test-all.ps1, build-and-deploy.ps1 and the core test
#     project are present. Missing references stay a setup error until fetch-refs.ps1 runs.
#   * slim runtime package: compile/test tooling is intentionally absent and the prebuilt
#     binaries under bin\Release are what makes it self-contained (apart from .NET 10).
# Detect the layout instead of assuming it, so a developer checkout never silently skips a build.
$isSourceCheckout = (
    (Test-Path (Join-Path $PSScriptRoot 'test-all.ps1')) -and
    (Test-Path (Join-Path $PSScriptRoot 'build-and-deploy.ps1')) -and
    (Test-Path (Join-Path $DspWs 'bridge-core-test\BridgeCoreTest.csproj'))
)
$hasGameRefs = Test-Path (Join-Path $DspWs 'refs\Assembly-CSharp.dll')
$hasBepInExRefs = Test-Path (Join-Path $DspWs 'bepinex-lib\BepInEx.dll')
$buildInputsComplete = ($isSourceCheckout -and $hasGameRefs -and $hasBepInExRefs)
$prebuiltMcp = Test-Path (Join-Path $repoRoot 'DspMcpBridge\bin\Release\net10.0\DspMcpBridge.dll')
$prebuiltPlugin = Test-Path (Join-Path $repoRoot 'DspBridge\bin\Release\DspBridge.dll')
$prebuiltAvailable = ($prebuiltMcp -and $prebuiltPlugin)

Write-Host "=== DSP runtime debugging environment: machine setup ===" -ForegroundColor Cyan
Write-Host ("  repo root : " + $repoRoot)
Write-Host ("  tools     : " + $DspWs)
Write-Host ""

# ---------------------------------------------------------------- 1. toolchain
Write-Host "[1/4] toolchain" -ForegroundColor Cyan
if ($DspDotnet -and (Test-Path $DspDotnet)) {
    if ($isPortable) {
        Write-Host ("  OK    portable .NET SDK: " + $DspDotnet)
    }
    else {
        Write-Host ("  OK    system dotnet: " + $DspDotnet)
    }

    $runtimes = @(& $DspDotnet --list-runtimes 2>$null)
    $runtimeOk = (@($runtimes | Where-Object { $_ -match '^Microsoft\.NETCore\.App\s+10\.' }).Count -gt 0)
    if ($runtimeOk) {
        Write-Host "  OK    Microsoft.NETCore.App 10.x runtime is installed"
    }
    else {
        Write-Host "  FAIL  .NET 10 runtime not found (Microsoft.NETCore.App 10.x is required)" -ForegroundColor Red
        Write-Host "        Install the .NET 10 Runtime (x64) or SDK, then reopen PowerShell." -ForegroundColor Yellow
        $problems += '.NET 10 runtime missing'
    }

    $sdks = @(& $DspDotnet --list-sdks 2>$null | Where-Object { $_ -match '^\d+\.\d+' })
    $hasSdk = ($sdks.Count -gt 0)
    if ($hasSdk) {
        if ($isSourceCheckout) {
            Write-Host "  OK    .NET SDK found; this source checkout can rebuild the projects"
        }
        else {
            Write-Host "  INFO  a .NET SDK is installed; this slim runtime layout still uses the prebuilt binaries"
        }
    }
    else {
        if ($isSourceCheckout) {
            Write-Host "  INFO  no .NET SDK found: prebuilt binaries will be used if present"
        }
        else {
            Write-Host "  INFO  no .NET SDK found: using the prebuilt DspMcpBridge binaries"
        }
    }
}
else {
    Write-Host ("  FAIL  dotnet not found at " + $DspDotnet) -ForegroundColor Red
    $problems += 'dotnet not found'
}

# Keep tools\tmp because the offline MCP verification writes its probe file there.
$scratch = Join-Path $DspWs 'tmp'
if (-not (Test-Path $scratch)) { New-Item -ItemType Directory -Force -Path $scratch | Out-Null }
Write-Host "  OK    scratch directory exists under tools\tmp"

if ($isSourceCheckout) {
    if ($hasGameRefs) { Write-Host "  OK    reference assembly: refs\Assembly-CSharp.dll" }
    else {
        Write-Host "  FAIL  missing reference assembly: refs\Assembly-CSharp.dll" -ForegroundColor Red
        $problems += 'missing refs\Assembly-CSharp.dll'
    }
    if ($hasBepInExRefs) { Write-Host "  OK    reference assembly: bepinex-lib\BepInEx.dll" }
    else {
        Write-Host "  FAIL  missing reference assembly: bepinex-lib\BepInEx.dll" -ForegroundColor Red
        $problems += 'missing bepinex-lib\BepInEx.dll'
    }
    if ($buildInputsComplete) {
        Write-Host "  OK    compile-time reference assemblies and offline build scripts are present"
    }
    else {
        Write-Host "  INFO  run tools\fetch-refs.ps1 to generate the compile-time references"
    }

    # A build needs the net472 reference assemblies package in the local NuGet cache when the
    # machine is offline; warn early rather than failing deep inside MSBuild.
    $cacheHint = Join-Path $DspWs 'nuget-packages\microsoft.netframework.referenceassemblies.net472'
    if (Test-Path $cacheHint) { Write-Host "  OK    net472 reference assemblies are cached (offline build possible)" }
    else { Write-Host "  WARN  net472 reference assemblies are not cached: the first build will need internet" -ForegroundColor Yellow }
}
else {
    if ($prebuiltAvailable) {
        Write-Host "  OK    slim runtime layout: prebuilt MCP server and bridge plugin are present"
        Write-Host "  INFO  compile/test tooling is not included in this layout; rebuild/tests are skipped"
    }
    else {
        Write-Host "  FAIL  prebuilt binaries not found (need DspMcpBridge\bin\Release\net10.0\DspMcpBridge.dll and DspBridge\bin\Release\DspBridge.dll)" -ForegroundColor Red
        $problems += 'prebuilt binaries missing'
    }
}

# ---------------------------------------------------------------- 2. game directory
Write-Host ""
Write-Host "[2/4] game directory" -ForegroundColor Cyan

$resolved = ''
if (-not [string]::IsNullOrWhiteSpace($GameDir)) {
    if (Test-Path (Join-Path $GameDir 'DSPGAME.exe')) { $resolved = $GameDir }
    else { Write-Host ("  FAIL  no DSPGAME.exe under " + $GameDir) -ForegroundColor Red; $problems += 'bad -GameDir' }
}
else {
    $resolved = Resolve-DspGameDir
}

if ([string]::IsNullOrWhiteSpace($resolved)) {
    Write-Host "  WARN  game directory not found automatically." -ForegroundColor Yellow
    Write-Host "        Building/deploying the plugin needs it; the MCP server does not." -ForegroundColor Yellow
    Write-Host "        Set it later with:  `$env:DSP_GAME_DIR = '<path>'" -ForegroundColor Yellow
    $resolved = ''
}
else {
    Write-Host ("  OK    " + $resolved)
    $logPath = Join-Path $resolved 'BepInEx\LogOutput.log'
    if (Test-Path $logPath) { Write-Host "  OK    BepInEx has run here before (LogOutput.log present)" }
    else { Write-Host "  INFO  BepInEx has not run yet on this machine; the game-side files still need installing (see README.md)" -ForegroundColor Yellow }
}

# Persist the answer so other scripts and future shells agree.
$machineConfig = Join-Path $DspWs 'machine.config.ps1'
$escaped = $resolved.Replace("'", "''")
@(
    '# Generated by tools\setup-machine.ps1. Machine-specific paths live here so that',
    '# nothing else in the tree has to be edited. Delete this file to re-detect.',
    ("`$env:DSP_GAME_DIR = '" + $escaped + "'")
) | Set-Content -Path $machineConfig -Encoding ASCII
Write-Host ("  OK    wrote " + $machineConfig)

# ---------------------------------------------------------------- 3. MCP client registration
Write-Host ""
Write-Host "[3/4] MCP client registration" -ForegroundColor Cyan

$launcher = Join-Path $DspWs 'run-dsp-mcp.cmd'
$mcpJsonPath = Join-Path $repoRoot '.mcp.json'
$mcpJson = [ordered]@{
    'mcpServers' = [ordered]@{
        'dsp-bridge' = [ordered]@{
            type        = 'stdio'
            command     = $launcher
            args        = @()
            env         = @{}
            timeout     = 30000
            description = 'DSP runtime debugging bridge: read live game state and issue L0/L1 debug actions. Requires the in-game DspBridge plugin; when the game is closed the tools return a readable business error.'
        }
    }
}
$mcpJson | ConvertTo-Json -Depth 8 | Set-Content -Path $mcpJsonPath -Encoding UTF8
Write-Host ("  OK    .mcp.json rewritten with this machine's launcher path")

$registration = @"
MCP client registration -- generated by tools\setup-machine.ps1
================================================================

Server name : dsp-bridge
Transport   : stdio (the client starts and stops this process)
Command     : $launcher
Args        : (none)
Timeout     : 30000 ms

--------------------------------------------------------------------------------
Claude Code, one command
--------------------------------------------------------------------------------
claude mcp add --transport stdio dsp-bridge -- "$launcher"
claude mcp list

--------------------------------------------------------------------------------
Claude Code, project file
--------------------------------------------------------------------------------
$mcpJsonPath

    {
      "mcpServers": {
        "dsp-bridge": {
          "type": "stdio",
          "command": "$($launcher.Replace('\','\\'))",
          "args": [],
          "timeout": 30000
        }
      }
    }

--------------------------------------------------------------------------------
Codex CLI  (~/.codex/config.toml)
--------------------------------------------------------------------------------
[mcp_servers.dsp-bridge]
command = "$($launcher.Replace('\','\\'))"
args = []
startup_timeout_sec = 30
tool_timeout_sec = 120
# Hide the single write tool from the model entirely:
# disabled_tools = ["dsp_set_pause"]

--------------------------------------------------------------------------------
Any other MCP client
--------------------------------------------------------------------------------
command: $launcher
args   : none
env    : none required

NOTES
  * Do NOT point the client at "dotnet run --project ...": that needs an SDK, MSBuild and a
    NuGet restore at launch time. run-dsp-mcp.cmd runs the prebuilt dll directly, using
    the bundled portable SDK when present or the system dotnet on PATH otherwise.
  * The game writes its port and token to %LOCALAPPDATA%\DSPBridge\runtime.json. The MCP
    server reads that file on every call, so no token needs to be configured here.
  * If you move this folder, re-run tools\setup-machine.ps1 to refresh the paths.
"@
$registrationPath = Join-Path $repoRoot 'MCP-REGISTRATION.txt'
$registration | Set-Content -Path $registrationPath -Encoding UTF8
Write-Host ("  OK    wrote " + $registrationPath)

# ---------------------------------------------------------------- 4. build + tests
Write-Host ""
Write-Host "[4/4] build and offline tests" -ForegroundColor Cyan

if ($SkipBuild) {
    Write-Host "  skipped (-SkipBuild)"
}
elseif ($problems.Count -gt 0) {
    Write-Host ("  skipped: fix these first -> " + ($problems -join '; ')) -ForegroundColor Yellow
}
elseif (-not $isSourceCheckout) {
    Write-Host "  skipped: slim runtime layout uses the prebuilt binaries (no rebuild)"
}
elseif (-not $hasSdk) {
    if ($prebuiltAvailable) {
        Write-Host "  skipped: no .NET SDK on this machine; prebuilt binaries found, using runtime-only mode"
    }
    else {
        Write-Host "  FAIL  no .NET SDK found and no prebuilt binaries are available" -ForegroundColor Red
        Write-Host "        Install the .NET 10 SDK and re-run, or use a prepared runtime package." -ForegroundColor Yellow
        $problems += 'no .NET SDK and no prebuilt binaries'
    }
}
else {
    foreach ($proj in @('DspBridge\DspBridge.csproj', 'DspMcpBridge\DspMcpBridge.csproj')) {
        $full = Join-Path $repoRoot $proj
        Write-Host ("  building " + $proj)
        & $DspDotnet build $full -c Release -v quiet
        if ($LASTEXITCODE -ne 0) { $problems += "build failed: $proj" }
    }

    if (-not $SkipTests -and $problems.Count -eq 0) {
        Write-Host "  running offline suites (game not required)"
        $out = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'test-all.ps1') 2>&1 | Out-String
        if ($out -match 'ALL SUITES PASSED') { Write-Host "  OK    all offline suites passed" -ForegroundColor Green }
        else {
            Write-Host "  FAIL  offline suites reported a problem (full output below)" -ForegroundColor Red
            Write-Host $out
            $problems += 'offline test suites failed'
        }
    }
    elseif ($SkipTests) { Write-Host "  tests skipped (-SkipTests)" }
}

Write-Host ""
Write-Host "=== summary ===" -ForegroundColor Cyan
if ($problems.Count -eq 0) {
    Write-Host "MACHINE SETUP COMPLETE" -ForegroundColor Green
    Write-Host ""
    Write-Host "Next steps:" -ForegroundColor Yellow
    Write-Host "  1. make sure the in-game side is installed (see README.md)"
    Write-Host "  2. start the game, load a SAVE (not the main menu)"
    Write-Host "  3. powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-live.ps1"
    Write-Host "  4. register the MCP server using MCP-REGISTRATION.txt"
    exit 0
}

Write-Host "SETUP INCOMPLETE:" -ForegroundColor Red
$problems | ForEach-Object { Write-Host ("  - " + $_) -ForegroundColor Red }
exit 1
