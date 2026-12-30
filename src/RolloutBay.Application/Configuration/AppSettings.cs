using RolloutBay.Domain.Enums;

namespace RolloutBay.Application.Configuration;

public sealed class SourceLocationConfig
{
    public string Name { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string Kind { get; set; } = "Local";

    public int Priority { get; set; } = 1;

    public bool Enabled { get; set; } = true;
}

public sealed class AppSettings
{
    public string SchemaVersion { get; set; } = "1.0";

    public string Language { get; set; } = "tr-TR";

    public string Theme { get; set; } = "System";

    public InstallMode DefaultInstallMode { get; set; } = InstallMode.HybridOfflineFirst;

    public bool RequireSha256Verification { get; set; } = true;

    public bool RequireAuthenticodeSignature { get; set; } = true;

    public bool AllowOnlineFallback { get; set; } = true;

    public bool EnableWinGetFallback { get; set; } = true;

    public int DefaultTimeoutSeconds { get; set; } = 600;

    public string CatalogFilePath { get; set; } = @"catalog\packages.sample.json";

    public string ProfilesFilePath { get; set; } = @"catalog\profiles.sample.json";

    public string? LocalOverrideCatalogPath { get; set; }

    public string LocalCacheDirectory { get; set; } = @"installers";

    public string TargetInstallDrive { get; set; } = @"C:\";

    public bool AllowCautionTargetDrive { get; set; }

    public UpdatePolicy DefaultUpdatePolicy { get; set; } = UpdatePolicy.AskBeforeDownload;

    public string LogsDirectory { get; set; } = @"logs";

    public string ReportsDirectory { get; set; } = @"reports";

    public string IssueTrackerRepoUrl { get; set; } = string.Empty;

    public List<SourceLocationConfig> SourceLocations { get; set; } =
    [
        new SourceLocationConfig
        {
            Name = "Yerel Kurulum Dizini",
            Path = @"installers",
            Kind = "Local",
            Priority = 1,
            Enabled = true
        }
    ];
}
