<#
.SYNOPSIS
  End-to-end test for automatic context compaction, against a stub endpoint.

.DESCRIPTION
  Runs Glint.Cli.exe against Scripts/ContextCompactionStub.py, which scripts
  a deterministic read_file run over three ~29 KB marker files. Three scenarios:

    1. declared  - the run is forced against a small window with
                   --context-tokens 20000 (no GLINT_CONTEXT_TOKENS set), so
                   compaction must fire mid-run: the oldest file is
                   summarized away, the newest stays verbatim.
    2. metadata  - piped stdin and streamed output with the window obtained
                   from the provider's model metadata.
    3. overflow  - nothing declares a window and the stub rejects oversized
                   requests; Glint must compact once and retry.

  Assertions use the stub's request log (events JSONL) and the Glint debug
  log. Glint and OpenCode configuration, skills, memory and logs are isolated
  under a temporary directory. Quit the resident Glint.exe first if it locks
  the build output this script may need to refresh.

  Requires: pwsh 7, python on PATH, a built Glint.Cli.exe (built for you
  with `dotnet build -c Release` when missing).

.EXAMPLE
  pwsh -File Scripts\Test-ContextCompaction.ps1
#>
[CmdletBinding()]
param(
    [int] $Port = 18741,
    [string] $CliPath
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$failures = @()

function Assert-True([bool] $Condition, [string] $Message) {
    if ($Condition) { Write-Host "  PASS  $Message" }
    else { $script:failures += $Message; Write-Host "  FAIL  $Message" }
}

if (-not $IsWindows) { throw "This test is Windows-only (settings path + Glint.Cli.exe)." }
if (-not (Get-Command python -ErrorAction SilentlyContinue)) { throw "python not found on PATH." }

if (-not $CliPath) {
    $CliPath = Join-Path $repo 'Glint.Cli\bin\Release\net10.0\Glint.Cli.exe'
    if (-not (Test-Path $CliPath)) {
        Write-Host "Glint.Cli.exe missing - building (quit the resident Glint.exe first if running)..."
        dotnet build -c Release -m:1 $repo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }
    }
}

$testDir = Join-Path ([IO.Path]::GetTempPath()) ("GlintCompactionTest-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$workDir = Join-Path $testDir 'work'
New-Item -ItemType Directory -Force $workDir | Out-Null

# Three ~29 KB marker files: after two reads the context passes a forced
# 20k-token window's trigger, after three it passes the stub's overflow size.
foreach ($file in @(
        @{ Name = 'big1.txt'; Marker = 'BIGONE' },
        @{ Name = 'big2.txt'; Marker = 'BIGTWO' },
        @{ Name = 'big3.txt'; Marker = 'BIGTHREE' })) {
    $lines = 0..329 | ForEach-Object { "{0}-LINE-{1:D4} {2}" -f $file.Marker, $_, ('x' * 70) }
    Set-Content -Path (Join-Path $workDir $file.Name) -Value $lines -Encoding utf8
}

$savedEnv = @{}
foreach ($name in 'GLINT_BASE_URL', 'GLINT_MODEL', 'GLINT_CONTEXT_TOKENS', 'STUB_MODE', 'STUB_PORT', 'STUB_EVENTS',
    'GLINT_DATA_DIR', 'GLINT_API_KEY', 'GLINT_MEMORY', 'GLINT_LOG', 'XDG_CONFIG_HOME', 'XDG_DATA_HOME') {
    $savedEnv[$name] = [Environment]::GetEnvironmentVariable($name)
}

function Invoke-Scenario([string] $Name, [string] $Mode, [int] $ScenarioPort, [bool] $UseContextFlag) {
    Write-Host "`nScenario '$Name' (stub mode $Mode$(if ($UseContextFlag) { ', --context-tokens 20000' } else { ', no declared window' }))"
    $events = Join-Path $testDir "events-$Name.jsonl"
    Remove-Item $events -ErrorAction SilentlyContinue
    $log = Join-Path $testDir "glint-$Name.log"

    $env:STUB_MODE = $Mode
    $env:STUB_PORT = "$ScenarioPort"
    $env:STUB_EVENTS = $events
    $stub = Start-Process python -ArgumentList ('"' + (Join-Path $PSScriptRoot 'ContextCompactionStub.py') + '"') -PassThru -WindowStyle Hidden
    $output = ''
    $exit = 1
    try {
        Start-Sleep -Seconds 1
        if ($stub.HasExited) { throw "Stub could not start on port $ScenarioPort." }
        $env:GLINT_BASE_URL = "http://127.0.0.1:$ScenarioPort/v1"
        $env:GLINT_MODEL = 'stub-model'
        Remove-Item Env:GLINT_CONTEXT_TOKENS -ErrorAction SilentlyContinue

        $cliArgs = @('--workdir', $workDir, '--debug', '--log', $log)
        if ($UseContextFlag) { $cliArgs += @('--context-tokens', '20000') }
        $prompt = 'Read the three big files in order and report their markers.'
        if ($Name -eq 'metadata') {
            $output = $prompt | & $CliPath @cliArgs --quiet --stream - 2>&1 | Out-String
        } else {
            $output = & $CliPath @cliArgs $prompt 2>&1 | Out-String
        }
        $exit = $LASTEXITCODE
    }
    finally {
        if (!$stub.HasExited) { $stub.Kill($true) }
        $stub.Dispose()
    }

    $evts = @()
    if (Test-Path $events) { $evts = @(Get-Content $events | ForEach-Object { $_ | ConvertFrom-Json }) }
    $logText = if (Test-Path $log) { Get-Content $log -Raw } else { '' }
    return @{ Output = $output; Exit = $exit; Events = $evts; LogText = $logText }
}

try {
    $env:GLINT_DATA_DIR = Join-Path $testDir 'profile'
    $env:XDG_CONFIG_HOME = $env:XDG_DATA_HOME = $env:GLINT_DATA_DIR
    $env:GLINT_MEMORY = $env:GLINT_LOG = $env:GLINT_API_KEY = $null
    Write-Host "CLI argument checks"
    $bad = & $CliPath --context-tokens abc 'hello' 2>&1 | Out-String
    Assert-True ($LASTEXITCODE -eq 2 -and $bad -match '--context-tokens') '--context-tokens abc is a usage error (exit 2)'
    $bad = & $CliPath --context-tokens 0 'hello' 2>&1 | Out-String
    Assert-True ($LASTEXITCODE -eq 2) '--context-tokens 0 is a usage error (exit 2)'
    $help = & $CliPath --help 2>&1 | Out-String
    Assert-True ($help -match '--context-tokens') '--help documents --context-tokens'

    $r = Invoke-Scenario 'declared' 'declared' $Port $true
    Assert-True ($r.Exit -eq 0) 'declared: CLI exits 0'
    Assert-True ($r.Output -match 'DONE_AFTER_COMPACT') 'declared: run completes after compaction'
    Assert-True (@($r.Events | Where-Object { $_.is_compaction -and -not $_.tools_in_request }).Count -ge 1) 'declared: tool-less summary request was made'
    $after = @($r.Events | Where-Object { $_.has_summary_prefix })
    Assert-True ($after.Count -ge 1 -and $after[-1].bigone_lines -eq 0 -and $after[-1].bigtwo_lines -gt 0) 'declared: post-compaction request keeps the newest file verbatim and drops the summarized one'
    Assert-True ($r.LogText -match 'Declared context window: 20000 tokens') 'declared: debug log shows the forced 20000-token window'
    Assert-True ($r.LogText -match 'context compacted:') 'declared: debug log records the compaction'

    $r = Invoke-Scenario 'metadata' 'declared' ($Port + 2) $false
    Assert-True ($r.Exit -eq 0 -and $r.Output -match 'DONE_AFTER_COMPACT') 'metadata: piped stdin and streamed reply'
    Assert-True ($r.LogText -match 'Declared context window: 20000 tokens') 'metadata: context discovered from model route'

    $r = Invoke-Scenario 'overflow' 'overflow' ($Port + 1) $false
    Assert-True ($r.Exit -eq 0) 'overflow: CLI exits 0'
    Assert-True ($r.Output -match 'DONE_AFTER_COMPACT') 'overflow: run completes after compact-and-retry'
    Assert-True (@($r.Events | Where-Object { $_.kind -eq 'rejected_overflow' }).Count -ge 1) 'overflow: stub rejected an oversized request'
    Assert-True (@($r.Events | Where-Object { $_.is_compaction }).Count -ge 1) 'overflow: compaction ran after the rejection'
    Assert-True ($r.LogText -match 'provider rejected the request as too long') 'overflow: debug log records the overflow recovery'
}
finally {
    foreach ($name in $savedEnv.Keys) {
        if ($null -eq $savedEnv[$name]) { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }
        else { Set-Item "Env:$name" $savedEnv[$name] }
    }
}

Write-Host "`nTest files kept at $testDir"
if ($failures.Count -gt 0) {
    Write-Host "`n$($failures.Count) assertion(s) FAILED:"
    $failures | ForEach-Object { Write-Host "  - $_" }
    exit 1
}
Write-Host "`nAll context-compaction assertions passed."
exit 0
