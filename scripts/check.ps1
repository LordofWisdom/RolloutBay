<#
.SYNOPSIS
    Runs every check that must pass before a commit: build without warnings, all tests, valid catalog.

.DESCRIPTION
    CI runs the same script. Nothing is installed on this computer and no program is started with administrator rights.

.EXAMPLE
    ./scripts/check.ps1
.EXAMPLE
    ./scripts/check.ps1 -Filter SetEditor
#>
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    # Runs only the tests whose name contains this text.
    [string]$Filter
)

$ErrorActionPreference = "Stop"
Push-Location (Split-Path -Parent $PSScriptRoot)

function Invoke-Step([string]$Name, [string[]]$Arguments) {
    Write-Host "==> $Name" -ForegroundColor Cyan
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Name failed with exit code $LASTEXITCODE" }
}

try {
    Invoke-Step "Build" @("build", "RolloutBay.sln", "-c", $Configuration, "-v", "q", "-nologo")

    $testArguments = @("test", "RolloutBay.sln", "-c", $Configuration, "--no-build", "-nologo")
    if ($Filter) { $testArguments += @("--filter", "FullyQualifiedName~$Filter") }
    Invoke-Step "Tests" $testArguments

    Invoke-Step "Catalog" @("run", "--project", "src/RolloutBay.Cli", "-c", $Configuration, "--no-build", "--", "validate", "--folder", ".")
    Write-Host "==> All checks passed." -ForegroundColor Green
}
finally {
    Pop-Location
}
