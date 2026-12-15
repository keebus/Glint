param([string]$Distribution = 'Ubuntu-24.04')

$ErrorActionPreference = 'Stop'
if ($Distribution -notmatch '^[A-Za-z0-9._-]+$') { throw 'Enter a WSL distribution name.' }
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$endpoint = [uri]'ws://127.0.0.1:8765/ws'

function Test-DexterSocket {
    $socket = [System.Net.WebSockets.ClientWebSocket]::new()
    $timeout = [System.Threading.CancellationTokenSource]::new(900)
    try { $socket.ConnectAsync($endpoint, $timeout.Token).GetAwaiter().GetResult(); return $true }
    catch { return $false }
    finally { $socket.Dispose(); $timeout.Dispose() }
}

if (Test-DexterSocket) { "Dexter is already reachable at $endpoint"; return }

$logs = Join-Path $repo 'artifacts\dexter-live'
New-Item -ItemType Directory -Force -Path $logs | Out-Null
$output = Join-Path $logs 'server.stdout.log'
$errors = Join-Path $logs 'server.stderr.log'
$arguments = @('-d', $Distribution, '--cd', ('"' + $repo + '"'), '--', 'bash', './Scripts/start-dexter-wsl.sh')
$server = Start-Process -FilePath 'wsl.exe' -ArgumentList $arguments -WindowStyle Hidden -PassThru `
    -RedirectStandardOutput $output -RedirectStandardError $errors

for ($attempt = 0; $attempt -lt 24; $attempt++) {
    if (Test-DexterSocket) { "Dexter is reachable at $endpoint"; return }
    if ($server.HasExited) {
        if ($server.ExitCode -eq 0) { "Dexter startup is already in progress. See $errors"; return }
        throw "Dexter exited with code $($server.ExitCode). See $errors"
    }
    Start-Sleep -Seconds 1
}
"Dexter is still starting. First-time downloads can take several minutes. See $errors"
