param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

try {
    Write-Host "==> Restoring RolloutBay.sln..." -ForegroundColor Cyan
    dotnet restore RolloutBay.sln
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed with exit code $LASTEXITCODE" }

    Write-Host "==> Building RolloutBay.sln ($Configuration)..." -ForegroundColor Cyan
    dotnet build RolloutBay.sln -c $Configuration --no-restore -m:1
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

    if (-not $SkipTests) {
        Write-Host "==> Running tests..." -ForegroundColor Cyan
        dotnet test RolloutBay.sln -c $Configuration --no-build --verbosity normal
        if ($LASTEXITCODE -ne 0) { throw "dotnet test failed with exit code $LASTEXITCODE" }
    }

    Write-Host "==> Build succeeded." -ForegroundColor Green
}
finally {
    Pop-Location
}
