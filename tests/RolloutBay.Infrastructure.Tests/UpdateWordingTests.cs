using System.Globalization;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Setup;
using RolloutBay.Application.Updates;
using RolloutBay.Domain.Models;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class UpdateWordingTests
{
    private static readonly KnownVulnerability Exploited = new("CVE-2026-0001", 9.8, IsExploited: true, []);
    private static readonly KnownVulnerability Unrated = new("CVE-2026-0002", 0, IsExploited: false, []);

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public void EveryStepAndGroup_HasAText(string culture)
    {
        var localization = Localization(culture);
        var texts = new UpdateTexts(localization);
        foreach (var step in Enum.GetValues<UpdateStep>())
        {
            AssertReadable(texts.Title(step, 2));
            AssertReadable(texts.Detail(step));
        }

        foreach (var importance in Enum.GetValues<UpdateImportance>()) AssertReadable(texts.Group(importance));
        // Every group says what it is based on and what to do; no two groups say the same.
        var advice = Enum.GetValues<UpdateImportance>().Select(texts.Advice).ToList();
        Assert.All(advice, AssertReadable);
        Assert.Equal(advice.Count, advice.Distinct().Count());
        AssertReadable(texts.SelectAll(1, 3));
    }

    [Theory]
    [InlineData("tr-TR", "9,8")]
    [InlineData("en-US", "9.8")]
    public void Reason_StatesTheHighestScoreInTheWritingOfTheLanguage(string culture, string score)
    {
        var texts = new UpdateTexts(Localization(culture));
        var insight = Insight(UpdateImportance.CriticalSecurity, [Exploited, Unrated]);

        var why = texts.Why(insight, CultureInfo.GetCultureInfo(culture));

        AssertReadable(why);
        Assert.Contains("2", why, StringComparison.Ordinal);
        Assert.Contains(score, why, StringComparison.Ordinal);
        var lines = texts.FixedList(insight, CultureInfo.GetCultureInfo(culture), shown: 1).Split('\n');
        Assert.StartsWith("CVE-2026-0001  " + score, lines[0], StringComparison.Ordinal);
        Assert.Equal(2, lines.Length);
        // An unrated vulnerability must not look harmless.
        Assert.Equal("CVE-2026-0002", texts.FixedList(Insight(UpdateImportance.Security, [Unrated]), CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("tr-TR", "4 bilinen güvenlik açığını kapatır: 1 kritik, 2 yüksek, 1 puanlanmamış. En yüksek CVSS puanı 9,8.", "yüksek")]
    [InlineData("en-US", "Closes 4 known vulnerabilities: 1 critical, 2 high, 1 not rated. Highest CVSS score: 9.8.", "high")]
    public void Reason_CountsTheVulnerabilitiesBySeverity(string culture, string expected, string word)
    {
        var texts = new UpdateTexts(Localization(culture));
        var high = new KnownVulnerability("CVE-2026-0003", 8.1, IsExploited: false, []);
        var insight = Insight(UpdateImportance.CriticalSecurity, [Exploited with { IsExploited = false }, high, high, Unrated]);

        Assert.Equal(expected, texts.Why(insight, CultureInfo.GetCultureInfo(culture)));
        Assert.Contains(word, texts.FixedList(insight, CultureInfo.GetCultureInfo(culture)).Split('\n')[1], StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("tr-TR", "yüksek")]
    [InlineData("en-US", "high")]
    public void Reason_ForOneVulnerability_DoesNotCountTwice(string culture, string word)
    {
        var high = new KnownVulnerability("CVE-2026-0003", 8.1, IsExploited: false, []);
        var why = new UpdateTexts(Localization(culture)).Why(Insight(UpdateImportance.Security, [high]), CultureInfo.GetCultureInfo(culture));

        AssertReadable(why);
        Assert.Contains(word, why, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, why.Count(c => c == ':'));

        // "One of them" would be odd when there is only one, and what stays open comes on top of what gets closed.
        var texts = new UpdateTexts(Localization(culture));
        var more = texts.Why(Insight(UpdateImportance.ExploitedSecurity, [Exploited]) with { Unconfirmed = [high] }, CultureInfo.GetCultureInfo(culture));
        AssertReadable(more);
        Assert.Contains(culture == "tr-TR" ? "Bu açık gerçek saldırılarda" : "It is used in real attacks", more, StringComparison.Ordinal);
        Assert.Contains(culture == "tr-TR" ? "1 bilinen açık daha" : "1 more known", more, StringComparison.Ordinal);
    }

    [Fact]
    public void Reason_WithoutAnyInformation_ClaimsNothing()
    {
        var texts = new UpdateTexts(Localization("tr-TR"));
        var unknown = texts.Why(Insight(UpdateImportance.Unknown, []), CultureInfo.InvariantCulture);
        var checkedToo = texts.Why(Insight(UpdateImportance.Unknown, [], isChecked: true), CultureInfo.InvariantCulture);

        AssertReadable(unknown);
        Assert.StartsWith(unknown, checkedToo, StringComparison.Ordinal);
        Assert.True(checkedToo.Length > unknown.Length);
    }

    [Theory]
    [InlineData("İnsan Kaynakları", "insan")]
    [InlineData("İnsan Kaynakları", "INSAN")]
    [InlineData("Bilgi İşlem", "bilgi islem")]
    [InlineData("Mühendislik", "muhendis")]
    [InlineData("Yazılım", "YAZILIM")]
    [InlineData("Sales", "sal")]
    public void Search_FindsTextAsPeopleTypeIt(string text, string query) => Assert.True(SearchText.Matches(text, query));

    [Fact]
    public void Search_DoesNotFindEverything() => Assert.False(SearchText.Matches("Muhasebe", "satış"));

    [Fact]
    public void Kind_ComesFromTags_AndHasAnEnglishName()
    {
        Assert.Equal(UpdateKinds.Games, UpdateKinds.FromTags(["fun", "Game Launcher"]));
        Assert.Equal(UpdateKinds.Other, UpdateKinds.FromTags(["something"]));
        Assert.Equal(UpdateKinds.Other, UpdateKinds.FromTags([]));
        // In Turkish "tarayıcı" is a browser and a scanner; the groups must not be mixed up.
        Assert.Equal("Web Tarayıcıları", FilterLabels.Display("Tarayıcılar", isTurkish: true));
        Assert.Equal("Belge, PDF & Tarama", FilterLabels.Display("Belge, PDF & Tarayıcı", isTurkish: true));
        foreach (var tag in new[] { "game", "browser", "password", "runtime", "cli", "chat", "video", "cad", "pdf", "vpn", "office", "utility", "something" })
        {
            var kind = UpdateKinds.FromTags([tag]);
            Assert.NotEqual(kind, FilterLabels.Display(kind, isTurkish: false));
        }
    }

    [Fact]
    public void Groups_StartWithTheMostUrgent_AndEndWithTheRest()
    {
        var updates = new[] { ("a", UpdateImportance.Unknown), ("b", UpdateImportance.CriticalSecurity), ("c", UpdateImportance.Improvement) };
        Assert.Equal(
            [UpdateImportance.CriticalSecurity, UpdateImportance.Improvement, UpdateImportance.Unknown],
            UpdateKinds.ByImportance(updates, u => Insight(u.Item2, [])).Select(g => g.Key));
        Assert.Equal(["Ağ", "Ofis", UpdateKinds.Other], UpdateKinds.ByKind([UpdateKinds.Other, "Ofis", "Ağ"], k => k, StringComparer.Ordinal).Select(g => g.Key));
    }

    [Theory]
    [InlineData("tr-TR", "internetten", "kurulum klasöründen")]
    [InlineData("en-US", "internet", "installer folder")]
    public void Setup_SaysWhereTheAppsComeFrom(string culture, string internet, string folder)
    {
        var texts = new SetupTexts(Localization(culture));

        Assert.Empty(texts.Sources(0, 0));
        Assert.Contains(internet, texts.Sources(0, 2), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(folder, texts.Sources(0, 2), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(folder, texts.Sources(1, 0), StringComparison.OrdinalIgnoreCase);
        var both = texts.Sources(3, 2);
        Assert.Contains("3", both, StringComparison.Ordinal);
        Assert.Contains("2", both, StringComparison.Ordinal);
        foreach (var text in new[] { texts.Sources(0, 1), texts.Sources(0, 2), texts.Sources(1, 0), texts.Sources(2, 0), both }) AssertReadable(text);
    }

    private static UpdateInsight Insight(UpdateImportance importance, IReadOnlyList<KnownVulnerability> closed, bool isChecked = false) =>
        new(importance, closed, [], NotesNameSecurity: false, isChecked, ReleaseNotes.None);

    private static LocalizationService Localization(string culture)
    {
        var localization = new LocalizationService();
        localization.SetCulture(culture);
        return localization;
    }

    /// <summary>A missing key is shown as the key itself.</summary>
    private static void AssertReadable(string text)
    {
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.DoesNotContain("Updates.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Setup.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("{", text, StringComparison.Ordinal);
    }
}
