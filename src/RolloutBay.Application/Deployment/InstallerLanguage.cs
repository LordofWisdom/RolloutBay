using System.Text.RegularExpressions;
using RolloutBay.Application.Configuration;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Application.Deployment;

/// <summary>
/// Chooses the language of an app when it is installed, not when it was added to the list.
/// Almost every app contains all languages and follows Windows. Only the publishers below offer one file or one
/// option per language. Their rules are part of the program, so no file on the disk can redirect a download.
/// </summary>
public static partial class InstallerLanguage
{
    private const string LibreOfficeOption = "UI_LANGS=";

    /// <summary>The packages as they are to be installed in this language. The saved packages do not change.</summary>
    public static IReadOnlyList<PackageDefinition> Apply(
        IReadOnlyList<PackageDefinition> packages, string culture, AppSettings settings, InstallMode mode)
    {
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(settings);

        var isTurkish = !culture.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        var mustBeInFolder = mode == InstallMode.OfflineOnly || (mode == InstallMode.HybridOfflineFirst && !settings.AllowOnlineFallback);
        return packages.Select(package =>
        {
            var inLanguage = InLanguage(package, isTurkish);
            // Without the internet an app in the other language is better than no app.
            return ReferenceEquals(inLanguage, package)
                || !mustBeInFolder
                || inLanguage.Source.RelativePath == package.Source.RelativePath
                || InstallerSourceLayout.FindOfflineFiles(inLanguage, settings, packages).Count > 0
                    ? inLanguage
                    : package;
        }).ToList();
    }

    /// <summary>Earlier versions wrote the language into the name, which is wrong as soon as another one is installed.</summary>
    public static IReadOnlyList<PackageDefinition> WithoutLanguageInNames(IReadOnlyList<PackageDefinition> packages)
    {
        ArgumentNullException.ThrowIfNull(packages);
        return packages
            .Select(p => HasChoice(p) && WithoutLanguageInName(p.DisplayName) is var name && name != p.DisplayName ? p.With(displayName: name) : p)
            .ToList();
    }

    public static string WithoutLanguageInName(string name) => LanguageInName().Replace(name, string.Empty);

    private static bool HasChoice(PackageDefinition package) =>
        IsLibreOffice(package) || InLanguage(package.Source.OfficialDownloadUrl, isTurkish: true) is not null;

    private static PackageDefinition InLanguage(PackageDefinition package, bool isTurkish)
    {
        if (IsLibreOffice(package))
        {
            var option = LibreOfficeOption + (isTurkish ? "tr,en_US" : "en_US");
            return package.SilentArguments.Contains(option)
                ? package
                : package.With(silentArguments: [.. package.SilentArguments.Select(a => IsLanguageOption(a) ? option : a)]);
        }

        var source = package.Source;
        // A pinned hash or an own folder names one approved file; that file is not exchanged.
        if (!string.IsNullOrWhiteSpace(source.Sha256)
            || !string.IsNullOrWhiteSpace(source.CustomSourceDirectory)
            || InLanguage(source.OfficialDownloadUrl, isTurkish) is not { } url
            || url == source.OfficialDownloadUrl)
        {
            return package;
        }

        return package.With(source: new PackageSource
        {
            RelativePath = Path.Combine(Path.GetDirectoryName(source.RelativePath) ?? string.Empty, FileName(url, isTurkish)),
            OfficialDownloadUrl = url,
            WingetId = source.WingetId,
            WingetScopeUndeclared = source.WingetScopeUndeclared,
            ExpectedPublisher = source.ExpectedPublisher,
            OfflineSupported = source.OfflineSupported,
            OnlineSupported = source.OnlineSupported,
            UpdatePolicy = source.UpdatePolicy,
            Origin = source.Origin,
            AllowOnlineUpdateCheck = source.AllowOnlineUpdateCheck
        });
    }

    /// <summary>Null when this address is not known to exist in both languages.</summary>
    private static string? InLanguage(string? url, bool isTurkish)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (MozillaAddress().Match(url) is { Success: true } mozilla)
        {
            return $"{mozilla.Groups[1].Value}{(isTurkish ? "tr" : "en-US")}{mozilla.Groups[2].Value}";
        }

        return WinRarAddress().Match(url) is { Success: true } winRar
            ? $"{winRar.Groups[1].Value}{(isTurkish ? "tr" : string.Empty)}.exe"
            : null;
    }

    /// <summary>The same name that an app gets when it is added, so prepared folders stay valid.</summary>
    private static string FileName(string url, bool isTurkish)
    {
        var name = Uri.UnescapeDataString(Path.GetFileName(new Uri(url).AbsolutePath));
        return $"{Path.GetFileNameWithoutExtension(name)}-{(isTurkish ? "tr" : "en")}{Path.GetExtension(name)}";
    }

    private static bool IsLibreOffice(PackageDefinition package) =>
        string.Equals(package.Source.WingetId, "TheDocumentFoundation.LibreOffice", StringComparison.OrdinalIgnoreCase)
        && package.SilentArguments.Any(IsLanguageOption);

    private static bool IsLanguageOption(string argument) => argument is LibreOfficeOption + "tr,en_US" or LibreOfficeOption + "en_US";

    [GeneratedRegex(@"^(https://download-installer\.cdn\.mozilla\.net/pub/(?:firefox|thunderbird)/releases/[0-9a-z.]+/win64/)(?:tr|en-US)(/[^/?#]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex MozillaAddress();

    [GeneratedRegex(@"^(https://www\.(?:win-rar\.com/fileadmin/winrar-versions/winrar|rarlab\.com/rar)/winrar-x64-[0-9]+)(?:tr)?\.exe$", RegexOptions.CultureInvariant)]
    private static partial Regex WinRarAddress();

    [GeneratedRegex(@" \[(?:Türkçe|English)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageInName();
}
