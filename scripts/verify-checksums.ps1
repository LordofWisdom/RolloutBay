param(
    [Parameter(Mandatory = $true)]
    [string]$PackageDirectory
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $PackageDirectory -PathType Container)) {
    throw "Package directory not found: $PackageDirectory"
}

$fullRoot = (Resolve-Path -LiteralPath $PackageDirectory).Path
$sumsFile = Join-Path $fullRoot "SHA256SUMS.txt"
if (-not (Test-Path -LiteralPath $sumsFile -PathType Leaf)) {
    throw "SHA256SUMS.txt not found inside: $fullRoot"
}

$lines = Get-Content -LiteralPath $sumsFile -Encoding UTF8 | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
if ($lines.Count -eq 0) {
    throw "SHA256SUMS.txt is empty."
}

$verified = 0
$failed = 0
$listed = @{}

foreach ($line in $lines) {
    if ($line -notmatch '^([0-9a-fA-F]{64})\s+(.+)$') {
        Write-Host "[FAIL] Malformed checksum line: $line" -ForegroundColor Red
        $failed++
        continue
    }

    $expected = $Matches[1].ToLowerInvariant()
    $relPath = $Matches[2].Trim()

    if ($relPath.Contains("..") -or [System.IO.Path]::IsPathRooted($relPath)) {
        Write-Host "[FAIL] Unsafe path rejected: $relPath" -ForegroundColor Red
        $failed++
        continue
    }

    $target = [System.IO.Path]::GetFullPath((Join-Path $fullRoot $relPath))
    $listed[$target] = $true
    $normalizedRoot = if ($fullRoot.EndsWith('\')) { $fullRoot } else { "$fullRoot\" }
    if (-not $target.StartsWith($normalizedRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        Write-Host "[FAIL] Path escape rejected: $relPath" -ForegroundColor Red
        $failed++
        continue
    }

    if (-not (Test-Path -LiteralPath $target -PathType Leaf)) {
        Write-Host "[FAIL] Missing file: $relPath" -ForegroundColor Red
        $failed++
        continue
    }

    $actual = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected) {
        Write-Host "[FAIL] SHA-256 mismatch: $relPath" -ForegroundColor Red
        Write-Host "       Expected: $expected" -ForegroundColor DarkRed
        Write-Host "       Actual:   $actual" -ForegroundColor DarkRed
        $failed++
    }
    else {
        $verified++
    }
}

# An added file is as dangerous as a changed one: Windows would load a foreign DLL from the program folder.
# Data that RolloutBay or its user creates is not part of the package.
$userDataFolders = @("config", "logs", "reports", "installers")
foreach ($file in Get-ChildItem -LiteralPath $fullRoot -Recurse -File -Force) {
    if ($file.FullName -eq $sumsFile -or $listed.ContainsKey($file.FullName)) { continue }
    $relPath = $file.FullName.Substring($fullRoot.TrimEnd('\').Length + 1)
    if ($relPath.Contains('\') -and $userDataFolders -contains $relPath.Split('\')[0]) { continue }
    if ($relPath -match '^catalog\\[^\\]+\.json$') {
        Write-Host "[INFO] Own catalog file, not checked: $relPath" -ForegroundColor Yellow
        continue
    }
    Write-Host "[FAIL] File is not in SHA256SUMS.txt: $relPath" -ForegroundColor Red
    $failed++
}

if ($failed -gt 0) {
    Write-Host "==> Verification FAILED: $failed error(s), $verified verified." -ForegroundColor Red
    exit 1
}

Write-Host "==> Verification PASSED: $verified / $($lines.Count) files match SHA256SUMS.txt." -ForegroundColor Green
exit 0
