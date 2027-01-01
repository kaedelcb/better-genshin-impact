# Called by Browser preview through validate_command.py. Uses only loopback and disposable data.
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Artifacts, [ValidateRange(1024,65535)][int] $Port = 8969, [switch] $WpfSmoke)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$output = [IO.Path]::GetFullPath($Artifacts)
if ((Split-Path $output -Leaf) -ne 'artifacts' -or
    (Split-Path (Split-Path $output -Parent) -Parent) -ne (Join-Path $root 'Build/validation-runs') -or
    -not (Test-Path -LiteralPath $output -PathType Container)) { throw 'Must use a fresh validate_command.py artifacts directory.' }
$data = Join-Path $output 'team-preview'
[IO.Directory]::CreateDirectory($data) | Out-Null
$env:DOTNET_ENVIRONMENT = 'Development'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = "http://127.0.0.1:$Port"
$env:ADMIN_MONITOR_PASSWORD = 'team-preview-local-admin-2027' # disposable fixture only
$env:ADMIN_MONITOR_KEY_ROOT = Join-Path $data 'cookie-keys'
$env:ROOM_LOG_ROOT = Join-Path $data 'logs'
$env:CONTROL_ROOM_REGISTRY_ROOT = Join-Path $data 'control-rooms'
$env:ROUTE_PACKAGE_ROOT = Join-Path $data 'routes'
$env:ROUTE_TRUSTED_PROXY_IPS = ''
$env:BGI_UPDATE_ROOT = Join-Path $data 'updates'
$env:TEAM_ENABLED = 'true'
$env:TEAM_REGISTRATION_READY = 'true' # disposable empty store, never inherited from a deployment
$env:TEAM_DATA_ROOT = Join-Path $data 'store'
$env:TEAM_EMAIL_KEY = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$env:TEMP = Join-Path $output 'tmp'
$env:TMP = $env:TEMP
[IO.Directory]::CreateDirectory($env:TEMP) | Out-Null
$env:NEXUSBGI_DATA_ROOT = Join-Path $data 'assistant'
$env:NEXUS_TEAM_DEV_ORIGIN = $env:ASPNETCORE_URLS
$env:TEAM_SQUARE_TEST_ROOT = Join-Path $data 'tests'

Push-Location $root
try {
    dotnet test BgiCoordinatorServer.Tests/BgiCoordinatorServer.Tests.csproj --artifacts-path $output --disable-build-servers `
        --filter 'FullyQualifiedName~TeamSquare|FullyQualifiedName~AdminMonitor' -p:DeployToBgiTools=false -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw "Server validation exited $LASTEXITCODE" }
    dotnet build MultiplayerHoeingAssistant/MultiplayerHoeingAssistant.csproj --artifacts-path $output --disable-build-servers `
        -p:Platform=x64 -p:DeployToBgiTools=false -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw "Assistant build exited $LASTEXITCODE" }
    $assembly = Join-Path $output 'bin/BgiCoordinatorServer/debug/BgiCoordinatorServer.dll'
    if (-not (Test-Path -LiteralPath $assembly -PathType Leaf)) { throw 'No isolated coordinator DLL; refusing to load other binaries.' }
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $info.WorkingDirectory = Join-Path $root 'BgiCoordinatorServer'
    @($assembly,'--contentRoot',$info.WorkingDirectory,'--urls',$env:ASPNETCORE_URLS) | ForEach-Object { $info.ArgumentList.Add($_) }
    $process = [Diagnostics.Process]::Start($info)
    try {
        if ($WpfSmoke) {
            $ready = $false
            for ($attempt = 0; $attempt -lt 30 -and -not $process.HasExited; $attempt++) {
                try { $ready = (Invoke-RestMethod -Uri "$env:ASPNETCORE_URLS/health" -TimeoutSec 1).status -eq 'BgiCoordinatorServer running' } catch { }
                if ($ready) { break }
                Start-Sleep -Milliseconds 250
            }
            if (-not $ready) { throw 'Team preview did not reach the health endpoint.' }
            powershell.exe -NoProfile -STA -File (Join-Path $PSScriptRoot 'assistant-smoke.ps1') -Artifacts $output -Port $Port
            Write-Output "WPF smoke exit code: $LASTEXITCODE"
        }
        $deadline = [DateTimeOffset]::UtcNow.AddMinutes(40)
        while (-not $process.WaitForExit(250)) {
            if (Test-Path -LiteralPath (Join-Path $output 'team-preview.stop')) { break }
            if ([DateTimeOffset]::UtcNow -ge $deadline) { throw 'Team preview timed out.' }
        }
        if ($process.HasExited) { throw "Team preview server exited $($process.ExitCode)" }
    } finally {
        if (-not $process.HasExited) { $process.Kill($true); if (-not $process.WaitForExit(10000)) { throw 'Team preview did not stop.' } }
        $process.Dispose()
    }
} finally { Pop-Location }
