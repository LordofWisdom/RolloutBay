#Requires -Version 5.1
<#
.SYNOPSIS
    Checks the bundled online catalog against the official WinGet package index and against its own rules.

.DESCRIPTION
    Read-only: nothing is installed and the catalog file is never changed.

    The script downloads the index that WinGet itself uses (source2.msix, about 5 MB), checks that Microsoft
    signed it, and reads the SQLite database inside it with winsqlite3.dll, which is part of Windows. One download
    answers every "does this ID exist" question, so the whole catalog takes seconds. Neither WinGet nor Python nor a
    SQLite tool is needed. Microsoft Store IDs are not in that index; they are looked up in the Store service that
    WinGet uses.

    Problems (exit code 1):
      vanished     the ID is not in WinGet and the entry has no working direct download
      idCase       the ID exists with different upper/lower case, which an exact search does not find
      duplicate    two entries share an ID, a display name or the package ID derived from the WinGet ID
      field        a required field is missing or has a value that the application does not accept
      detection    a detection pattern is too broad or also matches another entry
      url          a direct download address does not answer with a file, or it leads to a server that the
                   application does not accept (only with -CheckUrls)

    Information (never changes the exit code):
      drift        WinGet offers another version than the one written in the catalog
      directOnly   the ID is not in WinGet, but the entry still installs from its direct download
      knownOverlap a detection overlap that was reviewed and accepted (see $acceptedOverlaps)

    Exit codes: 0 = no problems, 1 = at least one problem, 2 = the check could not be completed (for example offline).
    When a problem was found and another part could not be checked, the exit code is 1.

.PARAMETER IndexPath
    Uses an already downloaded source2.msix instead of downloading it.

.PARAMETER Json
    Writes one JSON object to standard output instead of text.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts/verify-winget-catalog.ps1

.EXAMPLE
    pwsh scripts/verify-winget-catalog.ps1 -Json -CheckUrls -ReportPath artifacts/catalog-report.json
#>
[CmdletBinding()]
param(
    [string]$CatalogPath,
    [string]$IndexPath,
    [string]$ReportPath,
    [switch]$Json,
    [switch]$CheckUrls,
    [ValidateRange(1, 16)]
    [int]$ThrottleLimit = 8
)

# This file is plain ASCII on purpose: Windows PowerShell 5.1 reads scripts without a BOM in the ANSI code page.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$indexUrl = 'https://cdn.winget.microsoft.com/cache/source2.msix'
$storeUrl = 'https://storeedgefd.dsx.mp.microsoft.com/v9.0/packageManifests/'

# Reviewed overlaps, "pattern owner>other entry". With a '*' behind the name, a product
# whose registered name is only the first word of another product cannot be told apart by a pattern.
$acceptedOverlaps = @{
    'Microsoft.Edge>Microsoft.EdgeWebView2Runtime'                = "Edge registers itself as just 'Microsoft Edge' and is part of Windows"
    'Microsoft.RemoteDesktopClient>Devolutions.RemoteDesktopManager' = "the client registers itself as just 'Remote Desktop'"
    'TeamViewer.TeamViewer>TeamViewer.TeamViewer.QuickSupport'    = 'QuickSupport runs without installing, so Windows never lists it'
    'Zoom.Zoom>Zoom.ZoomRooms'                                    = "the client registers itself as 'Zoom' or 'Zoom Workplace' depending on its age"
}

if (-not $CatalogPath) {
    $CatalogPath = Join-Path (Join-Path (Split-Path -Parent $PSScriptRoot) 'catalog') 'online-office-catalog.json'
}

$allowedCategories = @(
    'A\u011f, VPN & Uzak Ba\u011flant\u0131', 'Ar\u015fivleme & Dosya', 'Belge, PDF & Taray\u0131c\u0131', 'Bulut & Yedekleme',
    'CAD, Tasar\u0131m & M\u00fchendislik', 'Geli\u015ftirme & Veri', 'G\u00fcvenlik & \u015eifre Y\u00f6netimi',
    '\u0130leti\u015fim & Toplant\u0131', '\u0130\u015fletme, Muhasebe & Proje', 'Medya & Ekran G\u00f6r\u00fcnt\u00fcs\u00fc',
    'Ofis & \u00dcretkenlik', 'Sistem Bile\u015fenleri', 'Taray\u0131c\u0131lar',
    'Turizm, Otelcilik & \u00c7a\u011fr\u0131 Merkezi', 'Yard\u0131mc\u0131 Ara\u00e7lar') | ForEach-Object { [regex]::Unescape($_) }
$allowedTiers = @(
    '\u00dccretsiz (A\u00e7\u0131k Kaynak)', '\u00dccretsiz', 'Freemium', '\u00dccretli / Kurumsal Lisans') | ForEach-Object { [regex]::Unescape($_) }
$requiredFields = 'wingetId', 'wingetSource', 'displayName', 'vendor', 'version', 'category', 'sourceLabel', 'languageSupportLabel',
    'detectionDisplayName', 'pricingTier', 'shortLicense', 'licenseType', 'summary', 'iconDomain', 'brandColor', 'homepageUrl'

$problems = New-Object System.Collections.Generic.List[object]
$infos = New-Object System.Collections.Generic.List[object]
$unchecked = New-Object System.Collections.Generic.List[string]
$indexDate = $null
$indexCount = 0
$indexFamilies = @{}
$foundCount = 0
$entries = @()

function Add-Problem([string]$Kind, [string]$Id, [string]$Message) {
    $problems.Add([pscustomobject]@{ kind = $Kind; wingetId = $Id; message = $Message })
}

function Add-Info([string]$Kind, [string]$Id, [string]$Message) {
    $infos.Add([pscustomobject]@{ kind = $Kind; wingetId = $Id; message = $Message })
}

function Get-Reason($ErrorRecord) {
    $exception = $ErrorRecord.Exception
    while ($exception.InnerException) { $exception = $exception.InnerException }
    $exception.Message
}

# Same rules as InstalledSoftwareDetector: MatchesWildcard, and StartsWithName for a name without a wildcard.
function ConvertTo-DetectionRegex([string]$Pattern) {
    if (-not $Pattern.Contains('*')) {
        $boundary = if ($Pattern -match '\p{L}$') { '(?!\p{L})' } else { '' }
        return New-Object regex(('^' + [regex]::Escape($Pattern).Replace('\*', '.*') + $boundary), 'IgnoreCase, CultureInvariant')
    }
    $names = $Pattern.Split('|') | ForEach-Object { [regex]::Escape($_).Replace('\*', '.*') }
    New-Object regex(('^(?:' + ($names -join '|') + ')$'), 'IgnoreCase, CultureInvariant')
}

function Get-WinGetIndex([string]$Msix, [string]$WorkFolder) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Msix
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation(,|$)') {
        throw "The WinGet index is not signed by Microsoft (signature status: $($signature.Status))."
    }

    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $database = Join-Path $WorkFolder 'index.db'
    $archive = [System.IO.Compression.ZipFile]::OpenRead($Msix)
    try {
        $item = $archive.GetEntry('Public/index.db')
        if (-not $item) { throw 'The WinGet index has an unknown layout: Public/index.db is missing.' }
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($item, $database)
    }
    finally { $archive.Dispose() }

    if (-not ('RolloutBay.CatalogCheck.IndexReader' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace RolloutBay.CatalogCheck
{
    public static class IndexReader
    {
        const string Library = "winsqlite3.dll";
        [DllImport(Library)] static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Library)] static extern int sqlite3_close(IntPtr db);
        [DllImport(Library)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
        [DllImport(Library)] static extern int sqlite3_step(IntPtr statement);
        [DllImport(Library)] static extern int sqlite3_finalize(IntPtr statement);
        [DllImport(Library)] static extern int sqlite3_column_count(IntPtr statement);
        [DllImport(Library)] static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
        [DllImport(Library)] static extern int sqlite3_column_bytes(IntPtr statement, int column);
        [DllImport(Library)] static extern IntPtr sqlite3_errmsg(IntPtr db);

        static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }

        public static List<string[]> Query(string path, string sql)
        {
            var rows = new List<string[]>();
            IntPtr db, statement = IntPtr.Zero;
            int code = sqlite3_open_v2(Utf8(path), out db, 1 /* read-only */, IntPtr.Zero);
            try
            {
                if (code == 0) code = sqlite3_prepare_v2(db, Utf8(sql), -1, out statement, IntPtr.Zero);
                if (code != 0) throw new InvalidOperationException("SQLite error " + code + ": " + Marshal.PtrToStringAnsi(sqlite3_errmsg(db)));
                while ((code = sqlite3_step(statement)) == 100)
                {
                    var row = new string[sqlite3_column_count(statement)];
                    for (int i = 0; i < row.Length; i++)
                    {
                        IntPtr text = sqlite3_column_text(statement, i);
                        if (text == IntPtr.Zero) continue;
                        var bytes = new byte[sqlite3_column_bytes(statement, i)];
                        Marshal.Copy(text, bytes, 0, bytes.Length);
                        row[i] = Encoding.UTF8.GetString(bytes);
                    }
                    rows.Add(row);
                }
                if (code != 101) throw new InvalidOperationException("SQLite error " + code + " while reading.");
            }
            finally
            {
                if (statement != IntPtr.Zero) sqlite3_finalize(statement);
                sqlite3_close(db);
            }
            return rows;
        }
    }
}
'@
    }

    $packages = [RolloutBay.CatalogCheck.IndexReader]::Query($database, 'SELECT id, name, latest_version FROM packages')
    if ($packages.Count -lt 1000) { throw "The WinGet index looks incomplete ($($packages.Count) packages)." }
    $written = [RolloutBay.CatalogCheck.IndexReader]::Query($database, "SELECT value FROM metadata WHERE name = 'lastwritetime'")
    if ($written.Count -gt 0) {
        $script:indexDate = [DateTimeOffset]::FromUnixTimeSeconds([long]$written[0][0]).UtcDateTime.ToString('yyyy-MM-ddTHH:mm:ssZ')
    }
    $script:indexCount = $packages.Count
    $families = [RolloutBay.CatalogCheck.IndexReader]::Query($database, 'SELECT p.id, f.pfn FROM pfns2 f JOIN packages p ON p.rowid = f.package')
    foreach ($row in $families) { $script:indexFamilies[$row[0]] = @($script:indexFamilies[$row[0]]) + $row[1] | Where-Object { $_ } }
    $map = New-Object 'System.Collections.Generic.Dictionary[string,string[]]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($row in $packages) { $map[$row[0]] = $row }
    # The comma keeps PowerShell from unrolling the dictionary.
    , $map
}

# The application follows a redirect only to these servers, so an address that leads anywhere else cannot be installed.
function Get-AllowedDomain {
    $source = Join-Path (Split-Path -Parent $PSScriptRoot) 'src/RolloutBay.Infrastructure/Sources/SecureHttpDownloader.cs'
    $list = [regex]::Match([System.IO.File]::ReadAllText($source), 'DefaultAllowedDomains\s*=\s*\[(.*?)\];', 'Singleline').Groups[1].Value
    $domains = @([regex]::Matches($list, '(?m)^\s*"([a-z0-9.-]+)"') | ForEach-Object { $_.Groups[1].Value })
    if ($domains.Count -eq 0) { throw "The list of accepted servers was not found in $source" }
    $domains
}

function Test-AllowedAddress([Uri]$Address, [string[]]$Domains) {
    $Address.Scheme -eq 'https' -and @($Domains | Where-Object { $Address.Host -eq $_ -or $Address.Host.EndsWith(".$_", [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0
}

# Requests only headers, several at a time. Returns url -> error text, or an empty string when the address works.
# The client must not follow redirects itself: every step is compared with the accepted servers, as the application does.
function Test-DownloadUrl([string[]]$Urls, $Client, [int]$Parallel, [string[]]$Domains) {
    $result = @{}
    foreach ($method in 'HEAD', 'GET') {
        # Some servers reject HEAD, so a failure is tried again with GET; the body is never read.
        $queue = @($Urls | Where-Object { -not $result.ContainsKey($_) -or $result[$_] })
        for ($i = 0; $i -lt $queue.Count; $i += $Parallel) {
            $open = @($queue[$i..([Math]::Min($i + $Parallel, $queue.Count) - 1)] | ForEach-Object { [pscustomobject]@{ Url = $_; Address = [Uri]$_; Task = $null } })
            for ($hop = 0; $hop -le 5 -and $open.Count -gt 0; $hop++) {
                $allowed = foreach ($item in $open) {
                    if (Test-AllowedAddress $item.Address $Domains) { $item }
                    else { $result[$item.Url] = "leads to a server that the application does not accept ($($item.Address.Host))" }
                }
                foreach ($item in $allowed) {
                    $request = New-Object System.Net.Http.HttpRequestMessage((New-Object System.Net.Http.HttpMethod($method)), $item.Address)
                    $item.Task = $Client.SendAsync($request, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead)
                }
                $open = @(foreach ($item in $allowed) {
                    try {
                        $response = $item.Task.GetAwaiter().GetResult()
                        $code = [int]$response.StatusCode
                        $type = "$($response.Content.Headers.ContentType)"
                        $next = $response.Headers.Location
                        $response.Dispose()
                        if ($code -in 301, 302, 303, 307, 308 -and $next) {
                            $result[$item.Url] = 'redirects too often'
                            $item.Address = New-Object Uri($item.Address, $next)
                            $item
                        }
                        else { $result[$item.Url] = if ($code -ge 300) { "HTTP $code" } elseif ($type -like 'text/html*') { 'answers with a web page instead of a file' } else { '' } }
                    }
                    catch { $result[$item.Url] = "no answer: $(Get-Reason $_)" }
                })
            }
        }
    }
    $result
}

function Get-DirectUrl($Entry) {
    $urls = @($Entry.officialDownloadUrl)
    if ($Entry.localizedDownloadUrls) { $urls += @($Entry.localizedDownloadUrls.PSObject.Properties | ForEach-Object { $_.Value }) }
    @($urls | Where-Object { $_ } | Select-Object -Unique)
}

function Complete-Check([string]$Failure) {
    if ($Failure) { $unchecked.Add($Failure) }
    $exitCode = if ($problems.Count -gt 0) { 1 } elseif ($unchecked.Count -gt 0) { 2 } else { 0 }
    $drift = @($infos | Where-Object { $_.kind -eq 'drift' })
    $report = [pscustomobject]@{
        exitCode   = $exitCode
        catalog    = $CatalogPath
        entries    = $entries.Count
        found      = $foundCount
        index      = [pscustomobject]@{ packages = $indexCount; updatedAtUtc = $indexDate }
        problems   = $problems.ToArray()
        info       = $infos.ToArray()
        notChecked = $unchecked.ToArray()
    }

    $text = $report | ConvertTo-Json -Depth 5
    if ($ReportPath) {
        $fullPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReportPath)
        [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($fullPath)) | Out-Null
        [System.IO.File]::WriteAllText($fullPath, $text)
    }
    if ($Json) {
        # Escaped to ASCII, so the code page of the console or pipe cannot damage it.
        Write-Output ([regex]::Replace($text, '[^\x00-\x7F]', { param($m) '\u{0:x4}' -f [int][char]$m.Value }))
        return $exitCode
    }

    Write-Host "Entries: $($entries.Count) | Found: $foundCount | Problems: $($problems.Count) | Version drift: $($drift.Count) (information) | Not checked: $($unchecked.Count)"
    if ($indexDate) { Write-Host "WinGet index: $indexCount packages, updated $indexDate" }
    foreach ($item in $problems) { Write-Host ('  PROBLEM  {0,-12} {1}: {2}' -f $item.kind, $item.wingetId, $item.message) -ForegroundColor Red }
    foreach ($item in $unchecked) { Write-Host "  NOT CHECKED  $item" -ForegroundColor Yellow }
    foreach ($item in $infos) { Write-Host ('  info     {0,-12} {1}: {2}' -f $item.kind, $item.wingetId, $item.message) }
    if ($ReportPath) { Write-Host "Report: $ReportPath" }
    return $exitCode
}

function Invoke-CatalogCheck {
    try {
        $catalog = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $CatalogPath).ProviderPath) | ConvertFrom-Json
        $script:entries = @($catalog.entries)
        if ($entries.Count -eq 0) { throw 'it contains no entries.' }
    }
    catch {
        Add-Problem 'field' '(catalog)' "The catalog cannot be read: $(Get-Reason $_)"
        return Complete-Check
    }

    # ---------- Rules that need no network ----------
    $seen = @{ 'WinGet ID' = @{}; 'display name' = @{}; 'package ID' = @{} }
    foreach ($entry in $entries) {
        $id = "$($entry.wingetId)"
        foreach ($field in $requiredFields) {
            if ([string]::IsNullOrWhiteSpace("$($entry.$field)")) { Add-Problem 'field' $id "'$field' is missing or empty" }
        }
        foreach ($field in 'officialDownloadUrl', 'recommendedSilentArgs') {
            if (-not $entry.PSObject.Properties[$field]) { Add-Problem 'field' $id "'$field' is missing" }
        }
        if ($entry.category -and $allowedCategories -cnotcontains $entry.category) { Add-Problem 'field' $id "unknown category '$($entry.category)'" }
        if ($entry.pricingTier -and $allowedTiers -cnotcontains $entry.pricingTier) { Add-Problem 'field' $id "unknown pricingTier '$($entry.pricingTier)'" }
        if ("$($entry.shortLicense)".Length -gt 18) { Add-Problem 'field' $id 'shortLicense is longer than 18 characters' }
        if ($entry.brandColor -and $entry.brandColor -notmatch '^#[0-9A-Fa-f]{6}$') { Add-Problem 'field' $id "brandColor '$($entry.brandColor)' is not #RRGGBB" }
        if ($entry.wingetSource -and 'winget', 'msstore' -cnotcontains $entry.wingetSource) { Add-Problem 'field' $id "unknown wingetSource '$($entry.wingetSource)'" }
        if ($entry.installScope -and 'user', 'undeclared' -cnotcontains $entry.installScope) { Add-Problem 'field' $id "unknown installScope '$($entry.installScope)'" }
        foreach ($url in @($entry.homepageUrl) + (Get-DirectUrl $entry)) {
            $uri = $null
            if ($url -and (-not [Uri]::TryCreate($url, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -ne 'https')) { Add-Problem 'field' $id "not an https address: $url" }
        }

        $keys = @{ 'WinGet ID' = $id; 'display name' = "$($entry.displayName)"; 'package ID' = ($id.ToLowerInvariant() -replace '[^\p{L}\p{Nd}]', '-').Trim('-') }
        foreach ($kind in $keys.Keys) {
            $key = $keys[$kind].ToUpperInvariant()
            if (-not $key) { continue }
            if ($seen[$kind].ContainsKey($key)) { Add-Problem 'duplicate' $id "same $kind as $($seen[$kind][$key])" } else { $seen[$kind][$key] = $id }
        }
    }

    # ---------- WinGet index ----------
    Add-Type -AssemblyName System.Net.Http
    if ($PSVersionTable.PSVersion.Major -lt 6) {
        [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12
        [System.Net.ServicePointManager]::DefaultConnectionLimit = 16
    }
    $client = New-Object System.Net.Http.HttpClient
    $client.Timeout = [TimeSpan]::FromSeconds(30)
    $null = $client.DefaultRequestHeaders.TryAddWithoutValidation('User-Agent', 'Mozilla/5.0 (Windows NT 10.0; Win64; x64)')
    $workFolder = Join-Path ([System.IO.Path]::GetTempPath()) ('rolloutbay-catalog-' + [Guid]::NewGuid().ToString('N'))
    $index = $null
    try {
        [System.IO.Directory]::CreateDirectory($workFolder) | Out-Null
        try {
            if ($IndexPath) { $msix = (Resolve-Path -LiteralPath $IndexPath).ProviderPath }
            else {
                $msix = Join-Path $workFolder 'source2.msix'
                [System.IO.File]::WriteAllBytes($msix, $client.GetByteArrayAsync($indexUrl).GetAwaiter().GetResult())
            }
            $index = Get-WinGetIndex $msix $workFolder
        }
        catch { $unchecked.Add("WinGet index: $(Get-Reason $_)") }

        $gone = New-Object System.Collections.Generic.List[object]
        foreach ($entry in $entries) {
            $id = "$($entry.wingetId)"
            if ($entry.wingetSource -eq 'msstore') {
                try {
                    $response = $client.GetAsync($storeUrl + [Uri]::EscapeDataString($id)).GetAwaiter().GetResult()
                    if ($response.IsSuccessStatusCode) { $script:foundCount++ }
                    elseif ([int]$response.StatusCode -eq 404) { $gone.Add($entry) }
                    else { $unchecked.Add("$id (Microsoft Store): HTTP $([int]$response.StatusCode)") }
                }
                catch { $unchecked.Add("$id (Microsoft Store): $(Get-Reason $_)") }
            }
            elseif ($index) {
                $row = $null
                if (-not $index.TryGetValue($id, [ref]$row)) { $gone.Add($entry); continue }
                $script:foundCount++
                if ($row[0] -cne $id) { Add-Problem 'idCase' $id "WinGet writes it as $($row[0])" }
                # An MSIX app can only be recognised by its family, so a wrong one reports every installation as failed.
                $known = @($indexFamilies[$id] | Where-Object { $_ })
                if ($entry.appxPackageFamily -and $known -notcontains $entry.appxPackageFamily) { Add-Problem 'appxFamily' $id "WinGet does not know '$($entry.appxPackageFamily)' for it (known: $($known -join ', '))" }
                elseif (-not $entry.appxPackageFamily -and $known.Count -gt 0) { Add-Info 'appxFamily' $id "may also be installed as $($known -join ', '); not used for detection" }
                # 'Latest' and '15.x' are deliberate labels, and '14.52' is a short form of 14.52.37029.0.
                if ($entry.version -match '^\d' -and $entry.version -notmatch 'x$' -and
                    -not "$($row[2]).".StartsWith("$($entry.version).") -and -not "$($entry.version).".StartsWith("$($row[2]).")) {
                    Add-Info 'drift' $id "catalog $($entry.version), WinGet $($row[2])"
                }
            }
        }

        # ---------- Direct downloads: all with -CheckUrls, otherwise only those that replace a vanished ID ----------
        $toTest = if ($CheckUrls) { $entries } else { $gone }
        $urlResults = @{}
        $urls = @($toTest | ForEach-Object { Get-DirectUrl $_ } | Select-Object -Unique)
        if ($urls.Count -gt 0) {
            $handler = New-Object System.Net.Http.HttpClientHandler
            $handler.AllowAutoRedirect = $false
            $downloadClient = New-Object System.Net.Http.HttpClient($handler)
            $downloadClient.Timeout = $client.Timeout
            $null = $downloadClient.DefaultRequestHeaders.TryAddWithoutValidation('User-Agent', 'Mozilla/5.0 (Windows NT 10.0; Win64; x64)')
            try { $urlResults = Test-DownloadUrl $urls $downloadClient $ThrottleLimit (Get-AllowedDomain) }
            finally { $downloadClient.Dispose() }
        }
        foreach ($entry in $toTest) {
            foreach ($url in Get-DirectUrl $entry) {
                if ($urlResults[$url] -like 'no answer:*') { $unchecked.Add("$($entry.wingetId): $($urlResults[$url]) - $url") }
                elseif ($urlResults[$url]) { Add-Problem 'url' $entry.wingetId "$($urlResults[$url]) - $url" }
            }
        }
        foreach ($entry in $gone) {
            $direct = @(Get-DirectUrl $entry)
            $broken = @($direct | Where-Object { $urlResults[$_] })
            if ($direct.Count -eq 0) { Add-Problem 'vanished' $entry.wingetId "not in $($entry.wingetSource) and no direct download" }
            elseif ($broken.Count -eq 0) { Add-Info 'directOnly' $entry.wingetId 'not in WinGet; the direct download works' }
            elseif (@($broken | Where-Object { $urlResults[$_] -notlike 'no answer:*' }).Count -gt 0) { Add-Problem 'vanished' $entry.wingetId 'not in WinGet and the direct download is broken' }
        }
    }
    finally {
        $client.Dispose()
        Remove-Item -LiteralPath $workFolder -Recurse -Force -ErrorAction SilentlyContinue
    }

    # ---------- Detection patterns ----------
    # Each entry stands for the names Windows may show for it: its own pattern without '*', and its name in WinGet.
    $products = foreach ($entry in $entries) {
        $pattern = "$($entry.detectionDisplayName)".Trim()
        if (-not $pattern) { continue }
        $names = @(($pattern -replace '\*', ' ' -replace '\s+', ' ').Trim())
        $row = $null
        if ($index -and $index.TryGetValue("$($entry.wingetId)", [ref]$row)) { $names += $row[1] }
        [pscustomobject]@{ Id = $entry.wingetId; Pattern = $pattern; Regex = ConvertTo-DetectionRegex $pattern; Names = @($names | Select-Object -Unique) }
    }
    foreach ($product in $products) {
        $prefix = ($product.Pattern -split '\*')[0].Trim()
        if (($product.Pattern -replace '[^\p{L}\p{Nd}]', '').Length -lt 3 -or $prefix.Length -lt 2) {
            Add-Problem 'detection' $product.Id "pattern '$($product.Pattern)' is too broad"
        }
        foreach ($other in $products) {
            if ($other.Id -eq $product.Id) { continue }
            $hit = @($other.Names | Where-Object { $product.Regex.IsMatch($_) })
            if ($hit.Count -eq 0) { continue }
            $reason = $acceptedOverlaps["$($product.Id)>$($other.Id)"]
            if ($reason) { Add-Info 'knownOverlap' $product.Id "'$($product.Pattern)' also matches $($other.Id): $reason" }
            else { Add-Problem 'detection' $product.Id "'$($product.Pattern)' also matches '$($hit[0])' ($($other.Id))" }
        }
    }

    Complete-Check
}

# The last value is the exit code; anything before it is the JSON text.
$output = @(Invoke-CatalogCheck)
if ($output.Count -gt 1) { $output[0..($output.Count - 2)] | Write-Output }
exit $output[-1]
