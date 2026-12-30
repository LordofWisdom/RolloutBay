<#
.SYNOPSIS
    Installs RolloutBay in Program Files, or removes it again (-Uninstall).
.DESCRIPTION
    Automatic updates need a copy that other programs cannot change, and Program Files is such a place.
    Settings, sets, logs and reports of the user are never deleted.
#>
param(
    [switch]$Uninstall,
    [switch]$Quiet
)

# Must stay first: PowerShell would otherwise look for its commands in the documents of the user, also with administrator rights.
$env:PSModulePath = "$PSHOME\Modules"
$ErrorActionPreference = "Stop"
$isTurkish = (Get-UICulture).TwoLetterISOLanguageName -eq "tr"
function Say([string]$Turkish, [string]$English) { if ($isTurkish) { $Turkish } else { $English } }

$system = [Environment]::SystemDirectory
$powershell = Join-Path $system "WindowsPowerShell\v1.0\powershell.exe"
$programFiles = [Environment]::GetFolderPath("ProgramFiles")
$target = Join-Path $programFiles "RolloutBay"
$workerFolder = Join-Path $programFiles "RolloutBay Worker"
$shortcut = Join-Path ([Environment]::GetFolderPath("CommonPrograms")) "RolloutBay.lnk"
$registryKey = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\RolloutBay"
$sumsName = "SHA256SUMS.txt"
$exitCode = 1

function Read-Checksums([string]$Folder) {
    $sums = [ordered]@{}
    foreach ($line in [IO.File]::ReadAllLines((Join-Path $Folder $sumsName))) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($line -notmatch '^([0-9a-f]{64})  ([^:*?"<>|]+)$' -or $Matches[2] -match '(^|\\)\.\.(\\|$)|^\\') { throw "$sumsName : $line" }
        $sums[$Matches[2]] = $Matches[1]
    }
    if ($sums.Count -eq 0) { throw "$sumsName" }
    $sums
}

function Assert-OrdinaryFolder([string]$Folder) {
    if ((Test-Path -LiteralPath $Folder) -and ((Get-Item -LiteralPath $Folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw (Say "'$Folder' başka bir yere yönlendiriliyor." "'$Folder' points to another place.")
    }
}

function Assert-NotRunning {
    foreach ($program in Get-ChildItem -LiteralPath $target -Filter "RolloutBay.*.exe" -File -ErrorAction SilentlyContinue) {
        try { [IO.File]::Open($program.FullName, "Open", "ReadWrite", "None").Dispose() }
        catch { throw (Say "RolloutBay açık. Kapatıp yeniden deneyin." "RolloutBay is open. Close it and try again.") }
    }
}

# Only files that an installation put there are removed; everything else belongs to the user.
function Remove-ShippedFiles {
    if (-not (Test-Path -LiteralPath (Join-Path $target $sumsName))) { return }
    # A damaged list must not block the repair; the new files and the new list replace it.
    try { $old = Read-Checksums $target } catch { return }
    foreach ($name in $old.Keys) {
        $file = Join-Path $target $name
        if ($name -like 'catalog\*.sample.json' -and (Test-Path -LiteralPath $file) -and (Get-FileHash -LiteralPath $file).Hash -ne $old[$name]) { continue }
        if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file -Force }
    }
    Remove-Item -LiteralPath (Join-Path $target $sumsName) -Force
    Get-ChildItem -LiteralPath $target -Recurse -Directory -Force | Sort-Object { $_.FullName.Length } -Descending |
        Where-Object { -not (Get-ChildItem -LiteralPath $_.FullName -Force) } | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }
}

function Install-Copy {
    $source = $PSScriptRoot
    if ([IO.Path]::GetFullPath($source).TrimEnd('\') -eq $target) { throw (Say "Bu kopya zaten kurulu." "This copy is already installed.") }
    if (-not (Test-Path -LiteralPath (Join-Path $source $sumsName))) {
        throw (Say "$sumsName bulunamadı. Bu betik, indirilen yayın klasöründen çalıştırılmalıdır." "$sumsName was not found. Run this script from the downloaded release folder.")
    }

    Assert-OrdinaryFolder $target
    Assert-NotRunning
    $sums = Read-Checksums $source
    foreach ($needed in "RolloutBay.Desktop.exe", "RolloutBay.Worker.exe") { if (-not $sums.Contains($needed)) { throw "$sumsName : $needed" } }

    # The files are checked after the copy, where no other program can change them any more.
    $staging = Join-Path $programFiles ("RolloutBay." + [Guid]::NewGuid().ToString("N"))
    [void](New-Item -ItemType Directory -Path $staging)
    try {
        foreach ($name in $sums.Keys) {
            $file = Join-Path $staging $name
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
            # Only the content: a normal copy also takes hidden data streams, which the checksum does not cover. One of them is
            # the internet mark, with which Windows would warn at every start. Windows still asks before this script runs.
            [IO.File]::WriteAllBytes($file, [IO.File]::ReadAllBytes((Join-Path $source $name)))
            if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $sums[$name]) {
                throw (Say "'$name' eksik veya değişmiş. Dosyayı yeniden indirin." "'$name' is damaged or was changed. Download the release again.")
            }
        }
        [IO.File]::WriteAllLines((Join-Path $staging $sumsName), [string[]]($sums.Keys | ForEach-Object { "$($sums[$_])  $_" }))

        Remove-ShippedFiles
        [void][IO.Directory]::CreateDirectory($target)
        # The list goes first, so that a copy that is interrupted here can still be repaired or removed.
        Copy-Item -LiteralPath (Join-Path $staging $sumsName) -Destination (Join-Path $target $sumsName) -Force
        foreach ($name in $sums.Keys) {
            $file = Join-Path $target $name
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
            # A copy in the program folder keeps its own catalog files; the application offers to take them over.
            if ((Test-Path -LiteralPath $file) -and $name -like 'catalog\*.sample.json') { continue }
            Copy-Item -LiteralPath (Join-Path $staging $name) -Destination $file -Force
        }
    }
    finally { Remove-Item -LiteralPath $staging -Recurse -Force }

    $program = Join-Path $target "RolloutBay.Desktop.exe"
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
    $link.TargetPath = $program
    $link.WorkingDirectory = $target
    $link.Description = Say "Yeni bilgisayarı işe hazırlar" "Makes a new PC ready for work"
    $link.Save()

    $command = "`"$powershell`" -NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $target 'Install-RolloutBay.ps1')`" -Uninstall"
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($program)
    [void](New-Item -Path $registryKey -Force)
    $values = @{
        DisplayName = "RolloutBay"; DisplayVersion = ($version.ProductVersion -split '\+')[0]; Publisher = $version.CompanyName
        DisplayIcon = $program; InstallLocation = $target; UninstallString = $command; QuietUninstallString = "$command -Quiet"
    }
    foreach ($name in $values.Keys) { Set-ItemProperty -LiteralPath $registryKey -Name $name -Value $values[$name] }
    foreach ($name in "NoModify", "NoRepair") { Set-ItemProperty -LiteralPath $registryKey -Name $name -Value 1 -Type DWord }
    Say "RolloutBay kuruldu. Başlat menüsünden açabilirsiniz." "RolloutBay is installed. Open it from the Start menu."
}

function Uninstall-Copy {
    Assert-OrdinaryFolder $target
    Assert-NotRunning
    Assert-OrdinaryFolder $workerFolder
    # Checked before anything is removed. Without a readable list nobody knows which files belong to the program.
    $hasProgram = "RolloutBay.Desktop.exe", "RolloutBay.Worker.exe" | Where-Object { Test-Path -LiteralPath (Join-Path $target $_) }
    try { $hasList = (Test-Path -LiteralPath (Join-Path $target $sumsName)) -and (Read-Checksums $target).Count -gt 0 } catch { $hasList = $false }
    if ($hasProgram -and -not $hasList) {
        throw (Say "Kurulum yarıda kalmış. RolloutBay'i yeniden kurun, sonra kaldırın." "The installation is incomplete. Install RolloutBay again, then remove it.")
    }

    # The tasks and the instruction go together: an instruction without its task would look like "on".
    Get-ScheduledTask -TaskPath "\" -ErrorAction SilentlyContinue |
        Where-Object { $_.TaskName -eq "RolloutBay automatic updates" -or $_.TaskName -like "RolloutBay update reminder S-1-*" } |
        Unregister-ScheduledTask -Confirm:$false
    if (Test-Path -LiteralPath $workerFolder) { Remove-Item -LiteralPath $workerFolder -Recurse -Force }
    Remove-ShippedFiles
    if ((Test-Path -LiteralPath $target) -and -not (Get-ChildItem -LiteralPath $target -Force)) { Remove-Item -LiteralPath $target -Force }
    if (Test-Path -LiteralPath $shortcut) { Remove-Item -LiteralPath $shortcut -Force }
    if (Test-Path -LiteralPath $registryKey) { Remove-Item -LiteralPath $registryKey -Force }
    Say "RolloutBay kaldırıldı. Ayarlarınız ve raporlarınız kullanıcı klasörünüzde duruyor: %LOCALAPPDATA%\RolloutBay" "RolloutBay was removed. Your settings and reports are still in your user folder: %LOCALAPPDATA%\RolloutBay"
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    if ($Uninstall) { $arguments += " -Uninstall" }
    if ($Quiet) { $arguments += " -Quiet" }
    try { exit (Start-Process -FilePath $powershell -ArgumentList $arguments -Verb RunAs -Wait -PassThru).ExitCode }
    catch { Say "Windows onayı verilmedi; hiçbir şey değişmedi." "Windows approval was not given; nothing was changed."; exit 1 }
}

try {
    if ($Uninstall) { Uninstall-Copy } else { Install-Copy }
    $exitCode = 0
}
catch { Write-Host ((Say "Tamamlanamadı: " "Not completed: ") + $_.Exception.Message) -ForegroundColor Red }
if (-not $Quiet) { [void](Read-Host (Say "Kapatmak için Enter'a basın" "Press Enter to close")) }
exit $exitCode
