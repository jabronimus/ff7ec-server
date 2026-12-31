<#
.SYNOPSIS
    One-click FF7EC offline mode: starts the replay server (so it generates/loads its
    certs), installs the CA + hosts redirects with a single UAC prompt, then optionally
    launches the game via Steam.

.PARAMETER LaunchGame
    Also start FF7EC through Steam once offline mode is active.

.PARAMETER SkipAssetOverrides
    Restore any tracked overrides and start offline mode using original assets.
#>
param(
    [switch]$LaunchGame,
    [switch]$SkipAssetOverrides
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$serverProject = Join-Path $root "src\Ff7ec.Server"
$appsettings = Get-Content -LiteralPath (Join-Path $serverProject "appsettings.json") -Raw | ConvertFrom-Json
$certDir = [IO.Path]::GetFullPath([IO.Path]::Combine($serverProject, $appsettings.Ff7ec.CertDirectory))
$hostnames = $appsettings.Ff7ec.Hostnames
$caCerPath = Join-Path $certDir "ff7ec-offline-ca.cer"

Write-Host "=== FF7EC Offline Server launcher ===" -ForegroundColor Cyan

# An earlier server (Stop-Ff7ecOffline.ps1 leaves its window open) would answer the
# readiness check below while the new one fails to bind, so old captures and code
# would keep being served with no visible error.
$listenPort = $appsettings.Ff7ec.ListenPort
if (Get-NetTCPConnection -LocalPort $listenPort -State Listen -ErrorAction SilentlyContinue) {
    throw "Port $listenPort is already in use. Close the earlier replay server window (or mitmdump), then run this again."
}

$overrideManager = Join-Path $PSScriptRoot "Set-Ff7ecAssetOverride.ps1"
$newlyAppliedOverrides = [System.Collections.Generic.List[string]]::new()
$serverProc = $null
$hostsSetupStarted = $false
$offlineActive = $false
try {
    if (-not $SkipAssetOverrides) {
        $status = @(& $overrideManager Status)
        $previouslyApplied = @($status | Where-Object { $_ -like "APPLIED:*" } |
            ForEach-Object { $_.Substring("APPLIED: ".Length) })
        $status | ForEach-Object { Write-Host "  $_" }
        & $overrideManager Apply | ForEach-Object {
            Write-Host $_
            if ($_ -cmatch "^(?:Applied override|Applied server-only override|Asset override is already applied): (.+)$") {
                $asset = $Matches[1]
                if ($previouslyApplied -cnotcontains $asset -and -not $newlyAppliedOverrides.Contains($asset)) {
                    $newlyAppliedOverrides.Add($asset)
                }
            }
        }
    } else {
        & $overrideManager Restore
    }

# 1. Start the replay server in its own visible window (so REPLAY/GAP log lines are
#    visible while you play), which also generates the CA/leaf certs on first run.
Write-Host "Starting replay server..."
$serverCommand = "Set-Location -LiteralPath '$($serverProject.Replace("'", "''"))'; dotnet run --no-launch-profile"
$encodedCommand = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($serverCommand))
$serverProc = Start-Process powershell.exe -ArgumentList @(
    "-NoExit", "-EncodedCommand", $encodedCommand
) -PassThru

# 2. Wait for the server to bind. Checking only for the certificate is insufficient once
#    it already exists: dotnet may fail to start while the launcher still redirects all
#    game traffic to an empty port.
Write-Host "Waiting for replay server on port $($appsettings.Ff7ec.ListenPort)..." -NoNewline
$serverReady = $false
for ($waited = 0; $waited -lt 60; $waited++) {
    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $connect = $client.BeginConnect("127.0.0.1", $appsettings.Ff7ec.ListenPort, $null, $null)
        if ($connect.AsyncWaitHandle.WaitOne(500) -and $client.Connected) {
            $client.EndConnect($connect)
            $serverReady = $true
            break
        }
    } catch {
        # The server is still starting; retry below.
    } finally {
        $client.Dispose()
    }
    Start-Sleep -Milliseconds 500
    Write-Host "." -NoNewline
}
Write-Host ""
if (-not $serverReady -or -not (Test-Path -LiteralPath $caCerPath)) {
    throw "Replay server did not become ready - check the server window for startup errors."
}

# 3. Elevated setup: install CA + hosts redirect, single UAC prompt.
Write-Host "Requesting elevation to install CA cert + hosts redirect (one UAC prompt)..."
$logPath = Join-Path $env:TEMP "ff7ec-elevated-setup.log"
$scriptPath = Join-Path $PSScriptRoot "elevated-setup.ps1"
$hostArg = ($hostnames -join ",")
Remove-Item -LiteralPath $logPath -Force -ErrorAction SilentlyContinue
$hostsSetupStarted = $true
Start-Process powershell.exe -Verb RunAs -ArgumentList @(
    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$scriptPath`"",
    "-CaCerPath", "`"$caCerPath`"",
    "-HostnamesCsv", $hostArg,
    "-LogPath", "`"$logPath`""
) -Wait

if (-not (Test-Path -LiteralPath $logPath)) {
    throw "Elevated setup produced no log; elevation may have been cancelled."
}
$result = Get-Content -LiteralPath $logPath
$result | ForEach-Object { Write-Host "  $_" }
if ($result -notcontains "SUCCESS") {
    throw "Elevated setup failed - check the log above."
}

$hostsPath = "$env:SystemRoot\System32\drivers\etc\hosts"
$hostsLines = Get-Content $hostsPath
$missingHosts = @($hostnames | Where-Object { $hostsLines -notcontains "127.0.0.1 $_" })
if ($missingHosts.Count -gt 0) {
    throw "Hosts redirect verification failed for: $($missingHosts -join ', ')"
}
$offlineActive = $true

Write-Host ""
Write-Host "FF7EC offline mode is active. Server window PID: $($serverProc.Id)" -ForegroundColor Green
Write-Host "Run Stop-Ff7ecOffline.ps1 when you're done to remove the hosts redirect."

if ($LaunchGame) {
    Write-Host "Launching FF7 Ever Crisis via Steam..."
    Start-Process "steam://rungameid/2484110"
}
}
catch {
    # Undo what this launch set up, unless offline mode was already active and only a
    # later step (launching the game) failed.
    if (-not $offlineActive) {
        $hostsFile = "$env:SystemRoot\System32\drivers\etc\hosts"
        if ($hostsSetupStarted -and
            (Get-Content -LiteralPath $hostsFile -ErrorAction SilentlyContinue) -contains "# FF7EC-Offline-Server") {
            Write-Warning "Offline startup failed; removing the hosts redirect (one more UAC prompt)."
            try {
                $teardownLog = Join-Path $env:TEMP "ff7ec-elevated-teardown.log"
                Remove-Item -LiteralPath $teardownLog -Force -ErrorAction SilentlyContinue
                Start-Process powershell.exe -Verb RunAs -ArgumentList @(
                    "-NoProfile", "-ExecutionPolicy", "Bypass",
                    "-File", "`"$(Join-Path $PSScriptRoot "elevated-teardown.ps1")`"",
                    "-LogPath", "`"$teardownLog`""
                ) -Wait
                if (-not (Test-Path -LiteralPath $teardownLog) -or
                    (Get-Content -LiteralPath $teardownLog) -notcontains "SUCCESS") {
                    Write-Warning "Hosts redirect removal failed; run Stop-Ff7ecOffline.ps1."
                }
            }
            catch { Write-Warning "Hosts redirect removal failed; run Stop-Ff7ecOffline.ps1: $_" }
        }
        if ($serverProc -and -not $serverProc.HasExited) {
            Write-Warning "Stopping the replay server started by this launch."
            # The window's PowerShell hosts dotnet run, which hosts the server: end the tree.
            & taskkill.exe /PID $serverProc.Id /T /F | Out-Null
        }
        if ($newlyAppliedOverrides.Count -gt 0) {
            Write-Warning "Offline startup failed; restoring only the asset overrides applied by this launch."
            for ($i = $newlyAppliedOverrides.Count - 1; $i -ge 0; $i--) {
                try { & $overrideManager Restore -AssetName $newlyAppliedOverrides[$i] }
                catch { Write-Warning "Automatic asset restoration also failed: $_" }
            }
        }
    }
    throw
}
