using RolloutBay.Application.Configuration;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;

namespace RolloutBay.Application.Deployment;

public sealed record PreFlightCheckItem(
    string CheckName,
    bool Passed,
    bool IsWarningOnly,
    string Message,
    string? PackageId = null,
    InstallerOrigin? Origin = null);

/// <summary>Where the installer of an app will come from.</summary>
public enum InstallerOrigin
{
    InstallerFolder,
    Internet
}

public sealed record PreFlightReport(
    bool CanProceed,
    IReadOnlyList<PreFlightCheckItem> Items);

/// <summary>
/// Validates system readiness, OS/architecture compatibility, dependency graph integrity,
/// target drive safety/space, and source reachability before a deployment session starts.
/// Produces fully localized user-facing messages matching <see cref="AppSettings.Language"/>.
/// </summary>
public sealed class PreFlightCheckService
{
    private const long MinimumFreeSpaceBytes = 500L * 1024L * 1024L;

    private readonly ISystemEnvironmentProvider _environmentProvider;
    private readonly ISecureHttpDownloader? _httpDownloader;
    private readonly IDriveSafetyAnalyzer? _driveSafetyAnalyzer;
    private readonly string? _workerExePath;

    public PreFlightCheckService(
        ISystemEnvironmentProvider environmentProvider,
        ISecureHttpDownloader? httpDownloader = null,
        IDriveSafetyAnalyzer? driveSafetyAnalyzer = null,
        string? workerExePath = null)
    {
        _environmentProvider = environmentProvider ?? throw new ArgumentNullException(nameof(environmentProvider));
        _httpDownloader = httpDownloader;
        _driveSafetyAnalyzer = driveSafetyAnalyzer;
        _workerExePath = workerExePath;
    }

    public PreFlightReport Evaluate(
        IReadOnlyList<PackageDefinition> catalogPackages,
        IReadOnlyList<string> selectedPackageIds,
        AppSettings settings,
        InstallMode mode)
    {
        ArgumentNullException.ThrowIfNull(catalogPackages);
        ArgumentNullException.ThrowIfNull(selectedPackageIds);
        ArgumentNullException.ThrowIfNull(settings);

        var isTr = !string.Equals(settings.Language, "en-US", StringComparison.OrdinalIgnoreCase);
        var modeLabel = FormatInstallMode(mode, isTr);

        var items = new List<PreFlightCheckItem>();
        var env = _environmentProvider.GetEnvironment();

        // 1. Dependency graph validation
        IReadOnlyList<PackageDefinition> orderedPackages;
        try
        {
            orderedPackages = DependencyResolver.ResolveExecutionOrder(catalogPackages, selectedPackageIds);
            items.Add(new PreFlightCheckItem(
                "DependencyGraph",
                Passed: true,
                IsWarningOnly: false,
                Message: isTr
                    ? $"{orderedPackages.Count} yazılım bağımlılık sırasına göre doğrulandı."
                    : $"Resolved {orderedPackages.Count} package(s) in deterministic dependency order."));
        }
        catch (Exception ex) when (ex is CircularDependencyException or MissingDependencyException)
        {
            items.Add(new PreFlightCheckItem(
                "DependencyGraph",
                Passed: false,
                IsWarningOnly: false,
                Message: ex.Message));
            return new PreFlightReport(CanProceed: false, Items: items);
        }

        // 2. Disk safety & space check on selected target install drive
        var targetDriveRoot = !string.IsNullOrWhiteSpace(settings.TargetInstallDrive)
            ? Path.GetPathRoot(settings.TargetInstallDrive)
            : Path.GetPathRoot(Path.GetFullPath(settings.LocalCacheDirectory));

        if (!string.IsNullOrWhiteSpace(targetDriveRoot) && !targetDriveRoot.StartsWith(@"\\", StringComparison.Ordinal))
        {
            if (_driveSafetyAnalyzer is not null)
            {
                var assessment = _driveSafetyAnalyzer.InspectDrive(targetDriveRoot);
                var drivePassed = assessment.SafetyLevel switch
                {
                    DriveSafetyLevel.SafeRecommended => true,
                    DriveSafetyLevel.SecondaryAllowed => true,
                    DriveSafetyLevel.Caution => settings.AllowCautionTargetDrive,
                    DriveSafetyLevel.Blocked => false,
                    _ => false
                };

                var safetyMessage = assessment.SafetyLevel switch
                {
                    DriveSafetyLevel.Blocked => isTr
                        ? $"ENGEL: '{targetDriveRoot}' güvenli kurulum hedefi değil — {assessment.SummaryReason}"
                        : $"BLOCKED: '{targetDriveRoot}' is not a safe deployment drive — {assessment.SummaryReason}",
                    DriveSafetyLevel.Caution when !settings.AllowCautionTargetDrive => isTr
                        ? $"RİSK ENGELİ: '{targetDriveRoot}' için açık risk onayı gerekli — {assessment.SummaryReason}"
                        : $"RISK BLOCK: Explicit confirmation required for '{targetDriveRoot}' — {assessment.SummaryReason}",
                    DriveSafetyLevel.Caution => isTr
                        ? $"UYARI (Onaylandı): '{targetDriveRoot}' ({assessment.FreeGb:F1} GB boş) — {assessment.SummaryReason}"
                        : $"CAUTION (Confirmed): '{targetDriveRoot}' ({assessment.FreeGb:F1} GB free) — {assessment.SummaryReason}",
                    _ => isTr
                        ? $"Hedef disk '{targetDriveRoot}' güvenli ({assessment.DriveFormat}, {assessment.FreeGb:F1} GB boş / {assessment.TotalGb:F1} GB)."
                        : $"Target drive '{targetDriveRoot}' is safe ({assessment.DriveFormat}, {assessment.FreeGb:F1} GB free / {assessment.TotalGb:F1} GB)."
                };

                items.Add(new PreFlightCheckItem(
                    "TargetDriveSafety",
                    Passed: drivePassed,
                    IsWarningOnly: assessment.SafetyLevel == DriveSafetyLevel.Caution && settings.AllowCautionTargetDrive,
                    Message: safetyMessage));
            }
            else
            {
                try
                {
                    var drive = new DriveInfo(targetDriveRoot);
                    var hasSpace = !drive.IsReady || drive.AvailableFreeSpace >= MinimumFreeSpaceBytes;
                    var freeGb = drive.IsReady ? drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0) : 0;
                    var totalGb = drive.IsReady ? drive.TotalSize / (1024.0 * 1024.0 * 1024.0) : 0;
                    items.Add(new PreFlightCheckItem(
                        "TargetDriveSpace",
                        Passed: hasSpace,
                        IsWarningOnly: false,
                        Message: hasSpace
                            ? (isTr
                                ? $"Hedef disk '{targetDriveRoot}' hazır: {freeGb:F1} GB boş / {totalGb:F1} GB toplam."
                                : $"Target drive '{targetDriveRoot}' ready: {freeGb:F1} GB free / {totalGb:F1} GB total.")
                            : (isTr
                                ? $"Hedef disk '{targetDriveRoot}' yetersiz boş alana sahip ({freeGb:F2} GB boş; en az 0.5 GB gerekli)."
                                : $"Target drive '{targetDriveRoot}' has insufficient free space ({freeGb:F2} GB free; >= 0.5 GB required).")));
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                {
                    items.Add(new PreFlightCheckItem(
                        "TargetDriveSpace",
                        Passed: true,
                        IsWarningOnly: true,
                        Message: isTr
                            ? $"'{targetDriveRoot}' boş alanı sorgulanamadı: {ex.Message}"
                            : $"Could not query free space for '{targetDriveRoot}': {ex.Message}"));
                }
            }
        }

        // 2b. Verify elevated worker binary availability whenever machine-wide elevation is required
        if (!string.IsNullOrWhiteSpace(_workerExePath)
            && orderedPackages.Any(p => p.RequiresElevation && p.Scope == InstallScope.PerMachine))
        {
            var workerExists = File.Exists(_workerExePath);
            items.Add(new PreFlightCheckItem(
                "ElevatedWorker",
                Passed: workerExists,
                IsWarningOnly: false,
                Message: workerExists
                    ? (isTr
                        ? "Yükseltilmiş kurulum motoru (RolloutBay.Worker.exe) doğrulandı."
                        : "Elevated deployment worker (RolloutBay.Worker.exe) verified.")
                    : (isTr
                        ? $"ENGEL: Yükseltilmiş kurulum motoru bulunamadı ('{Path.GetFileName(_workerExePath)}'). Antivirüs karantinasını veya dağıtım klasörünü kontrol edin."
                        : $"BLOCKED: Elevated worker binary missing ('{Path.GetFileName(_workerExePath)}'). Check antivirus quarantine or deployment folder.")));
        }

        // 3. Per-package OS build, architecture, and source availability checks
        foreach (var package in orderedPackages)
        {
            var archOk = package.Architectures.Any(a => string.Equals(a, env.Architecture, StringComparison.OrdinalIgnoreCase));
            var buildOk = env.OsVersion.Build >= package.MinOsBuild;

            if (!archOk || !buildOk)
            {
                items.Add(new PreFlightCheckItem(
                    "Compatibility",
                    Passed: false,
                    IsWarningOnly: true,
                    Message: isTr
                        ? $"'{package.DisplayName}' için Windows sürüm >= {package.MinOsBuild} ({string.Join('/', package.Architectures)}) gerekli; mevcut sistem: {env.OsVersion.Build} ({env.Architecture})."
                        : $"Package '{package.DisplayName}' requires OS build >= {package.MinOsBuild} ({string.Join('/', package.Architectures)}); current is build {env.OsVersion.Build} ({env.Architecture}).",
                    PackageId: package.Id));
            }

            var offlineFiles = InstallerSourceLayout.FindOfflineFiles(package, settings, catalogPackages);
            var hasOfflineSource = offlineFiles.Count > 0 && mode != InstallMode.OnlineOnly;

            var hasValidOnlineUrl = package.Source.OnlineSupported
                && Uri.TryCreate(package.Source.OfficialDownloadUrl, UriKind.Absolute, out var uri)
                && (_httpDownloader?.IsAllowedUrl(uri) ?? string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

            var hasWinget = settings.EnableWinGetFallback && !string.IsNullOrWhiteSpace(package.Source.WingetId);

            var sourceAvailable = mode switch
            {
                InstallMode.OfflineOnly => hasOfflineSource,
                InstallMode.OnlineOnly => hasValidOnlineUrl || hasWinget,
                InstallMode.HybridOfflineFirst => hasOfflineSource || (settings.AllowOnlineFallback && (hasValidOnlineUrl || hasWinget)),
                _ => false
            };

            var sourceChannelText = hasOfflineSource
                ? offlineFiles.All(c => c.RequiresHashMatch)
                    ? (isTr
                        ? "kurulum klasöründe aynı adlı bir dosya var; bu yazılıma ait olduğu kurulumda SHA-256 ile denetlenecek"
                        : "the installer folder has a file with this shared name; its SHA-256 is checked during installation")
                    : (isTr ? "kurulum klasöründen kurulacak" : "installs from the installer folder")
                : hasValidOnlineUrl
                    ? (isTr ? "üreticinin sitesinden (HTTPS) indirilecek" : "downloads from the publisher (HTTPS)")
                    : (isTr ? "Microsoft WinGet ile indirilecek" : "downloads with Microsoft WinGet");

            items.Add(new PreFlightCheckItem(
                "SourceAvailability",
                Passed: sourceAvailable,
                IsWarningOnly: false,
                Message: sourceAvailable
                    ? (isTr
                        ? $"'{package.DisplayName}' kuruluma hazır: {sourceChannelText}."
                        : $"'{package.DisplayName}' is ready: {sourceChannelText}.")
                    : (isTr
                        ? $"'{package.DisplayName}' için kurulum dosyası bulunamadı (Nereden kurulsun: {modeLabel})."
                        : $"No installer found for '{package.DisplayName}' (Install from: {modeLabel})."),
                PackageId: package.Id,
                Origin: !sourceAvailable ? null : hasOfflineSource ? InstallerOrigin.InstallerFolder : InstallerOrigin.Internet));
        }

        var canProceed = items.All(i => i.Passed || i.IsWarningOnly);
        return new PreFlightReport(canProceed, items);
    }

    private static string FormatInstallMode(InstallMode mode, bool isTr) =>
        (mode, isTr) switch
        {
            (InstallMode.HybridOfflineFirst, true) => "Otomatik",
            (InstallMode.OfflineOnly, true) => "Yalnızca kurulum klasörü",
            (InstallMode.OnlineOnly, true) => "Yalnızca internet",
            (InstallMode.HybridOfflineFirst, false) => "Automatic",
            (InstallMode.OfflineOnly, false) => "Installer folder only",
            (InstallMode.OnlineOnly, false) => "Internet only",
            _ => mode.ToString()
        };
}
