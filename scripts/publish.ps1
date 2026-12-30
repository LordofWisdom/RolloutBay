<#
.SYNOPSIS
    Builds the program folder in dist.

.DESCRIPTION
    Without -Release the folder in dist is updated and the user's data in it (config, logs, reports, installers and own
    catalog files) is kept. With -Release a new folder dist\release\RolloutBay-<version>-<runtime> is built from program files
    only, together with a ZIP file and its SHA-256. Only that ZIP may be given to other people.

.EXAMPLE
    ./scripts/publish.ps1 -Release
#>
param(
    [ValidateSet("SelfContained", "FrameworkDependent")]
    [string]$Profile = "SelfContained",

    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    # Builds a clean package to give to others; stops when its folder is not empty.
    [switch]$Release
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$selfContainedFlag = if ($Profile -eq "SelfContained") { "true" } else { "false" }
$outputDir = Join-Path $repoRoot "dist\RolloutBay-$Runtime-$Profile"
if ($Release) {
    $version = ([xml](Get-Content -LiteralPath (Join-Path $repoRoot "Directory.Build.props") -Raw -Encoding UTF8)).SelectSingleNode("//Version").InnerText
    $releaseName = "RolloutBay-$version-$Runtime"
    if ($Profile -ne "SelfContained") { $releaseName += "-$Profile" }
    $outputDir = Join-Path $repoRoot "dist\release\$releaseName"
    $zipFile = "$outputDir.zip"
}
$buildDir = "$outputDir.new"

Push-Location $repoRoot
try {
    if ($Release) {
        if ((Test-Path -LiteralPath $outputDir) -and (Get-ChildItem -LiteralPath $outputDir -Force | Select-Object -First 1)) {
            throw "The release folder is not empty: '$outputDir'. Move it away or raise the version."
        }
        foreach ($file in @($zipFile, "$zipFile.sha256")) {
            if (Test-Path -LiteralPath $file) { throw "The release file already exists: '$file'. Move it away or raise the version." }
        }

        # A development copy saves the user's own catalog into the tracked files; it must not reach other people.
        $changedCatalog = git status --porcelain --ignored -- catalog
        if ($LASTEXITCODE -ne 0) { throw "git could not check the catalog folder." }
        if ($changedCatalog) { throw "The catalog folder differs from the last commit: $($changedCatalog -join ', ')" }
    }

    # These folders are created by the running application and belong to the user.
    $userDataFolders = @("config", "logs", "reports", "installers")
    # The application also saves the user's own catalog and profiles into these two shipped files.
    $userCatalogFiles = @("catalog\packages.sample.json", "catalog\profiles.sample.json")

    # Everything is built in a separate folder first: a failed build must not touch the existing copy.
    # An interrupted earlier run may have left the only copy of the user's catalog there.
    if (Test-Path -LiteralPath $outputDir) {
        foreach ($file in $userCatalogFiles) {
            $kept = Join-Path $buildDir $file
            $target = Join-Path $outputDir $file
            if ((Test-Path -LiteralPath $kept) -and -not (Test-Path -LiteralPath $target)) {
                New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
                Copy-Item -LiteralPath $kept -Destination $target
            }
        }
    }
    if (Test-Path -LiteralPath $buildDir) { Remove-Item -LiteralPath $buildDir -Recurse -Force }
    New-Item -ItemType Directory -Path $buildDir -Force | Out-Null

    Write-Host "==> Publishing RolloutBay.Desktop ($Runtime / $Profile)..." -ForegroundColor Cyan
    dotnet publish src\RolloutBay.Desktop\RolloutBay.Desktop.csproj `
        -c $Configuration `
        -r $Runtime `
        --self-contained $selfContainedFlag `
        -o $buildDir `
        -m:1
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish Desktop failed with exit code $LASTEXITCODE" }

    Write-Host "==> Publishing RolloutBay.Worker ($Runtime / $Profile)..." -ForegroundColor Cyan
    dotnet publish src\RolloutBay.Worker\RolloutBay.Worker.csproj `
        -c $Configuration `
        -r $Runtime `
        --self-contained $selfContainedFlag `
        -o $buildDir `
        -m:1
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish Worker failed with exit code $LASTEXITCODE" }

    Write-Host "==> Publishing RolloutBay.Cli ($Runtime / $Profile)..." -ForegroundColor Cyan
    dotnet publish src\RolloutBay.Cli\RolloutBay.Cli.csproj `
        -c $Configuration `
        -r $Runtime `
        --self-contained $selfContainedFlag `
        -o $buildDir `
        -m:1
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish Cli failed with exit code $LASTEXITCODE" }

    Write-Host "==> Copying catalog schemas, sample manifests, and legal docs..." -ForegroundColor Cyan
    Copy-Item -Path (Join-Path $repoRoot "catalog") -Destination (Join-Path $buildDir "catalog") -Recurse -Force
    foreach ($file in $userCatalogFiles) {
        $existing = Join-Path $outputDir $file
        if (Test-Path -LiteralPath $existing) {
            Copy-Item -LiteralPath $existing -Destination (Join-Path $buildDir $file) -Force
        }
    }
    foreach ($doc in @("README.md", "README_TR.md", "LICENSE", "NOTICE", "SECURITY.md", "PRIVACY.md", "SUPPORT.md", "AI_DISCLOSURE.md", "CHANGELOG.md", "THIRD_PARTY_NOTICES.md")) {
        $src = Join-Path $repoRoot $doc
        if (Test-Path $src) {
            Copy-Item -Path $src -Destination $buildDir -Force
        }
    }

    Copy-Item -Path (Join-Path $PSScriptRoot "install\*") -Destination $buildDir -Force

    if ($Release) {
        foreach ($folder in $userDataFolders) {
            if (Test-Path -LiteralPath (Join-Path $buildDir $folder)) { throw "The release contains a user data folder: '$folder'." }
        }
    }

    Write-Host "==> Generating SHA256SUMS.txt..." -ForegroundColor Cyan
    $checksumLines = Get-ChildItem -LiteralPath $buildDir -Recurse -File |
        Sort-Object FullName |
        ForEach-Object {
            $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            $rel = $_.FullName.Substring($buildDir.Length).TrimStart('\')
            "$hash  $rel"
        }

    Set-Content -LiteralPath (Join-Path $buildDir "SHA256SUMS.txt") -Value $checksumLines -Encoding UTF8

    if (Test-Path -LiteralPath $outputDir) {
        # A running application locks its files; stop before anything is removed.
        foreach ($program in Get-ChildItem -LiteralPath $outputDir -Filter "RolloutBay.*.exe" -File) {
            try { [System.IO.File]::Open($program.FullName, "Open", "ReadWrite", "None").Dispose() }
            catch { throw "Close RolloutBay and run this script again; '$($program.Name)' is in use. The new build is in '$buildDir'." }
        }

        # Only files that an earlier build put there are removed. Everything else, for example an override catalog or a
        # cache folder, was added by the user and stays.
        $oldChecksums = Join-Path $outputDir "SHA256SUMS.txt"
        $shipped = @{}
        if (Test-Path -LiteralPath $oldChecksums) {
            foreach ($line in Get-Content -LiteralPath $oldChecksums -Encoding UTF8) {
                if ($line -match '^[0-9a-f]{64}  (.+)$') { $shipped[$Matches[1]] = $true }
            }
        }
        foreach ($file in $userCatalogFiles) { $shipped.Remove($file) }
        foreach ($file in Get-ChildItem -LiteralPath $outputDir -Recurse -File -Force) {
            $relative = $file.FullName.Substring($outputDir.Length).TrimStart('\')
            if ($shipped.ContainsKey($relative) -and $userDataFolders -notcontains $relative.Split('\')[0]) {
                Remove-Item -LiteralPath $file.FullName -Force
            }
        }
    }

    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
    # The user's catalog files are never written over, not even with their own copy: an interruption would damage them.
    foreach ($file in $userCatalogFiles) {
        $kept = Join-Path $buildDir $file
        if ((Test-Path -LiteralPath (Join-Path $outputDir $file)) -and (Test-Path -LiteralPath $kept)) { Remove-Item -LiteralPath $kept -Force }
    }
    Get-ChildItem -LiteralPath $buildDir -Force | Copy-Item -Destination $outputDir -Recurse -Force
    Remove-Item -LiteralPath $buildDir -Recurse -Force
    Write-Host "==> Publish complete: $outputDir" -ForegroundColor Green

    if ($Release) {
        Write-Host "==> Creating $zipFile..." -ForegroundColor Cyan
        Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
        $zip = [System.IO.Compression.ZipFile]::Open($zipFile, "Create")
        try {
            foreach ($file in Get-ChildItem -LiteralPath $outputDir -Recurse -File -Force) {
                # Windows PowerShell would write "\" into the names, which other ZIP programs do not understand.
                $entry = $releaseName + $file.FullName.Substring($outputDir.Length).Replace('\', '/')
                [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $entry, "Optimal")
            }
        }
        finally { $zip.Dispose() }
        $zipHash = (Get-FileHash -LiteralPath $zipFile -Algorithm SHA256).Hash.ToLowerInvariant()
        Set-Content -LiteralPath "$zipFile.sha256" -Value "$zipHash  $releaseName.zip`n" -NoNewline -Encoding ASCII
        Write-Host "==> Release complete: $zipFile" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
