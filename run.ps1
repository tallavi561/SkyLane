<#
.SYNOPSIS
  Unified launcher for the synthetic-monitoring-systems .NET mono-repo.
.USAGE
  .\run.ps1 -System fleetstream
  .\run.ps1 -System intellipipe
  .\run.ps1 -System skylane
  .\run.ps1 -System all
#>
param(
    [ValidateSet("all", "fleetstream", "intellipipe", "skylane")]
    [string]$System = "fleetstream",
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

$moculiKey = $env:MOCULI_API_KEY
if (-not $moculiKey) { $moculiKey = [Environment]::GetEnvironmentVariable("MOCULI_API_KEY", "User") }
$moculiUrl = $env:MOCULI_URL
if (-not $moculiUrl) { $moculiUrl = [Environment]::GetEnvironmentVariable("MOCULI_URL", "User") }
if (-not $moculiUrl) { $moculiUrl = "https://api.moculi.com" }

$tabEnv = ""
if ($moculiKey) {
    $tabEnv += "`$env:MOCULI_API_KEY = '$($moculiKey.Replace("'", "''"))'; "
}
else {
    Write-Host "MOCULI_API_KEY is not set - services will run normally with Moculi reporting disabled." -ForegroundColor Yellow
}
$tabEnv += "`$env:MOCULI_URL = '$($moculiUrl.Replace("'", "''"))'; "

$buildFlag = if ($NoBuild) { " --no-build" } else { "" }

$skylaneServices = @(
    @{ Title = "sky-drone-fleet"; Path = "skyLane\drone-fleet-service" },
    @{ Title = "sky-pricing";     Path = "skyLane\pricing-service" },
    @{ Title = "sky-order-api";   Path = "skyLane\order-service" }
)

$fleetstreamServices = @(
    @{ Title = "fs-broker";       Path = "fleetstream\FleetStream.Broker" },
    @{ Title = "fs-geofence";     Path = "fleetstream\FleetStream.GeoFenceWorker" },
    @{ Title = "fs-state";        Path = "fleetstream\FleetStream.StateWorker" },
    @{ Title = "fs-ingest-ui";    Path = "fleetstream\FleetStream.IngestApi" },
    @{ Title = "fs-telemetry-gen";Path = "fleetstream\FleetStream.TelemetryGen" }
)

$intellipipeServices = @(
    @{ Title = "ip-algo";         Path = "intellipipe\IntelliPipe.AlgoEngine" },
    @{ Title = "ip-ai-mock";      Path = "intellipipe\IntelliPipe.AiGatewayMock" },
    @{ Title = "ip-orchestrator"; Path = "intellipipe\IntelliPipe.Orchestrator" },
    @{ Title = "ip-api-gateway";  Path = "intellipipe\IntelliPipe.ApiGateway" },
    @{ Title = "ip-load-gen";     Path = "intellipipe\IntelliPipe.LoadGen" }
)

$selected = switch ($System) {
    "skylane"     { $skylaneServices }
    "fleetstream" { $fleetstreamServices }
    "intellipipe" { $intellipipeServices }
    "all"         { $skylaneServices + $fleetstreamServices + $intellipipeServices }
}

if (-not $NoBuild) {
    Write-Host "Building SyntheticMonitoring.sln ..." -ForegroundColor Cyan
    dotnet build "$root\SyntheticMonitoring.sln" --nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
    $buildFlag = " --no-build"
}

$wt = (Get-Command wt.exe -ErrorAction SilentlyContinue).Source
if (-not $wt) {
    $candidate = Join-Path $env:LOCALAPPDATA "Microsoft\WindowsApps\wt.exe"
    if (Test-Path $candidate) { $wt = $candidate }
}

if ($wt) {
    $tabs = foreach ($svc in $selected) {
        $projPath = Join-Path $root $svc.Path
        $cmd = "${tabEnv}dotnet run --project `"$projPath`"$buildFlag"
        $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($cmd))
        "new-tab --title `"$($svc.Title)`" --suppressApplicationTitle -d `"$projPath`" powershell -NoExit -EncodedCommand $encoded"
    }
    Start-Process $wt -ArgumentList ("-w new " + ($tabs -join " ; "))
}
else {
    foreach ($svc in $selected) {
        $projPath = Join-Path $root $svc.Path
        Start-Process powershell -ArgumentList "-NoExit", "-Command", "cd '$projPath'; ${tabEnv}dotnet run$buildFlag"
    }
}

Write-Host ""
if ($System -in @("skylane", "all")) {
    Write-Host "SkyLane     UI -> http://localhost:4000  (4000 order, 4001 drone-fleet, 4002 pricing)" -ForegroundColor Green
}
if ($System -in @("fleetstream", "all")) {
    Write-Host "FleetStream UI -> http://localhost:4100/ui  (4100 ingest, 4101 geofence, 4102 state, 4103 broker)" -ForegroundColor Cyan
}
if ($System -in @("intellipipe", "all")) {
    Write-Host "IntelliPipe UI -> http://localhost:4201/ui  (4200 gateway, 4201 orchestrator, 4202 algo, 4203 ai-mock)" -ForegroundColor Magenta
}
Write-Host "Ground Truth files -> $root\ground-truth\" -ForegroundColor DarkGray
