<#
.SYNOPSIS
  Builds the solution and starts the whole PayFlow system, each service in its own window:
    - Primary acquirer simulator    http://localhost:5101
    - Secondary acquirer simulator  http://localhost:5102
    - PayFlow.Api + dashboard       http://localhost:5100
.PARAMETER NoBreaker
  Start the API with circuit breakers disabled, to compare behaviour.
#>
param([switch]$NoBreaker)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

Write-Host 'Building...' -ForegroundColor Cyan
dotnet build "$root\PayFlow.slnx" -nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

function Start-PayFlowService([string]$title, [string]$project, [string]$launchProfile) {
    $command = "`$Host.UI.RawUI.WindowTitle = '$title'; dotnet run --no-build --project '$root\src\$project' --launch-profile $launchProfile"
    Start-Process powershell -ArgumentList '-NoExit', '-Command', $command | Out-Null
}

Start-PayFlowService 'Acquirer Primary :5101'   'PayFlow.AcquirerSimulator' 'Primary'
Start-PayFlowService 'Acquirer Secondary :5102' 'PayFlow.AcquirerSimulator' 'Secondary'
Start-PayFlowService 'PayFlow.Api :5100'        'PayFlow.Api' ($(if ($NoBreaker) { 'no-breaker' } else { 'http' }))

Write-Host 'Waiting for services...' -ForegroundColor Cyan
foreach ($url in 'http://localhost:5101/health', 'http://localhost:5102/health', 'http://localhost:5100/health') {
    $deadline = (Get-Date).AddSeconds(45)
    while ($true) {
        try { Invoke-RestMethod $url -TimeoutSec 2 | Out-Null; Write-Host "  up: $url" -ForegroundColor Green; break }
        catch { if ((Get-Date) -gt $deadline) { throw "$url did not start" }; Start-Sleep -Milliseconds 500 }
    }
}

Start-Process 'http://localhost:5100'
Write-Host ''
Write-Host 'Dashboard: http://localhost:5100' -ForegroundColor Green
Write-Host 'Scripted incident:  dotnet run --project src\PayFlow.TrafficSimulator'
Write-Host 'Steady load:        dotnet run --project src\PayFlow.TrafficSimulator -- load --rate 5 --seconds 120'
