using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Updates;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class SecurityInsightTests
{
    internal const string OfficialSource =
        """{"Arg":"https://cdn.winget.microsoft.com/cache","Data":"Microsoft.Winget.Source_8wekyb3d8bbwe","Explicit":false,"Identifier":"Microsoft.Winget.Source_8wekyb3d8bbwe","Name":"winget","TrustLevel":["Trusted"],"Type":"Microsoft.PreIndexed.Package"}""";

    [Theory]
    [InlineData("1.2.3", "1.2.3.0", 0)]
    [InlineData("26.06", "26.6", 0)]
    [InlineData("1.9", "1.10", -1)]
    [InlineData("v153.9.0esr", "153.8", 1)]
    [InlineData("ad 9.8.4", "9.8.3", 1)]
    public void Versions_AreComparedByNumber(string left, string right, int order)
    {
        Assert.True(SoftwareVersion.TryParse(left, out var a));
        Assert.True(SoftwareVersion.TryParse(right, out var b));
        Assert.Equal(order, Math.Sign(a.CompareTo(b)));
    }

    [Theory]
    [InlineData("< 1.95.0")]
    [InlineData("2.0-beta1")]
    [InlineData("Unknown")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("1..2")]
    [InlineData("99999999999999999999")]
    public void Versions_ThatAreNotExact_AreNotCompared(string? text) => Assert.False(SoftwareVersion.TryParse(text, out _));

    private static UpdateInsight Assess(string installed, string next, string notes, params KnownVulnerability[]? known) =>
        UpdateAssessor.Assess(new AvailableUpdate("A.A", "A", installed, next), new ReleaseNotes(notes, null, []), known);

    private static KnownVulnerability Known(double score, bool isExploited, params AffectedVersions[] affected) => new("CVE-2026-0001", score, isExploited, affected);

    [Theory]
    [InlineData(9.8, false, UpdateImportance.CriticalSecurity)]
    [InlineData(9.0, false, UpdateImportance.CriticalSecurity)]
    [InlineData(8.9, false, UpdateImportance.Security)]
    [InlineData(6.5, true, UpdateImportance.ExploitedSecurity)]
    [InlineData(6.5, false, UpdateImportance.Security)]
    [InlineData(0, false, UpdateImportance.Security)]
    public void AFixedVulnerability_DecidesHowUrgentItIs(double score, bool isExploited, UpdateImportance expected)
    {
        var insight = Assess("1.0", "1.2", "", Known(score, isExploited, new AffectedVersions(Before: "1.2")));
        Assert.Equal(expected, insight.Importance);
        Assert.Single(insight.Fixed);
    }

    /// <summary>The limits are those of the CVSS rating scale; the words must not differ from what the database itself shows.</summary>
    [Theory]
    [InlineData(10, VulnerabilitySeverity.Critical)]
    [InlineData(9.0, VulnerabilitySeverity.Critical)]
    [InlineData(8.9, VulnerabilitySeverity.High)]
    [InlineData(7.0, VulnerabilitySeverity.High)]
    [InlineData(6.9, VulnerabilitySeverity.Medium)]
    [InlineData(4.0, VulnerabilitySeverity.Medium)]
    [InlineData(3.9, VulnerabilitySeverity.Low)]
    [InlineData(0.1, VulnerabilitySeverity.Low)]
    [InlineData(0, VulnerabilitySeverity.NotRated)]
    public void Severity_FollowsTheOfficialScale(double score, VulnerabilitySeverity expected) => Assert.Equal(expected, Known(score, false).Severity);

    [Fact]
    public void AVulnerability_CountsAsFixedOnlyWhenTheDatabaseSaysSo()
    {
        // The new version is still affected.
        var still = Assess("1.0", "1.2", "", Known(9.8, true, new AffectedVersions(Before: "1.3")));
        Assert.Equal((UpdateImportance.Unknown, 0, 1), (still.Importance, still.Fixed.Count, still.Unconfirmed.Count));

        // "Up to 1.0" does not say that somebody looked at 1.2.
        var open = Assess("1.0", "1.2", "", Known(9.8, true, new AffectedVersions(UpTo: "1.0")));
        Assert.Equal((UpdateImportance.Unknown, 0, 1), (open.Importance, open.Fixed.Count, open.Unconfirmed.Count));

        // Another version line.
        var other = Assess("2.0", "2.1", "Faster", Known(9.8, true, new AffectedVersions(Before: "1.2")));
        Assert.Equal((UpdateImportance.Improvement, 0, 0, true), (other.Importance, other.Fixed.Count, other.Unconfirmed.Count, other.IsDatabaseChecked));
    }

    [Fact]
    public void WithoutASource_NothingIsClaimed()
    {
        Assert.Equal((UpdateImportance.Unknown, false), (Assess("1", "2", "", null).Importance, Assess("1", "2", "", null).IsDatabaseChecked));
        var unreadable = Assess("< 1.95", "2", "", Known(9.8, true, new AffectedVersions()));
        Assert.Equal((UpdateImportance.Unknown, false, 0), (unreadable.Importance, unreadable.IsDatabaseChecked, unreadable.Fixed.Count));
    }

    [Theory]
    [InlineData("Fixes CVE-2026-1234 in the parser", true)]
    [InlineData("This release contains security fixes.", true)]
    [InlineData("Fixed a buffer overflow vulnerability", true)]
    [InlineData("No security fixes in this release", false)]
    [InlineData("This version does not contain any security fixes", false)]
    [InlineData("There aren't any known security issues", false)]
    [InlineData("Works again after the Windows security update KB5001", false)]
    [InlineData("Does not fix the vulnerability", false)]
    [InlineData("Fixed the layout of the vulnerability report", false)]
    [InlineData("No fixes for known vulnerabilities", false)]
    [InlineData("This maintenance release contains no major new features or security fixes", false)]
    [InlineData("Addresses a critical vulnerability in the parser", true)]
    [InlineData("Resolved: a flaw that allowed privilege escalation", true)]
    [InlineData("No new features\nSecurity fixes for the parser", true)]
    [InlineData("Security update.", true)]
    [InlineData("Contains important security updates", true)]
    [InlineData("Fixes a buffer overflow that allows remote code execution", true)]
    [InlineData("No longer crashes. Security fix for the parser", true)]
    [InlineData("Add SECURITY.md", false)]
    [InlineData("Improved the security settings page", false)]
    public void Notes_NameASecurityFix_OrDoNot(string text, bool expected) => Assert.Equal(expected, UpdateAssessor.NamesSecurityFix(text));

    [Fact]
    public void Notes_AreReadFromWinGet_WithoutTrustingThem()
    {
        var notes = ReleaseNotesReader.Parse(
            "Found 7-Zip [7zip.7zip]\r\nVersion: 26.03\r\nRelease Notes:\r\n  Fixed\u202E a bug\r\n  Release Notes Url: http://evil.example\r\n\r\n  Second\r\nRelease Notes Url: https://www.7-zip.org/history.txt\r\nTags:\r\n  archive\r\n  zip\r\nInstaller:\r\n  Installer Type: exe");
        Assert.Equal("Fixed a bug\nRelease Notes Url: http://evil.example\n\nSecond", notes.Text);
        Assert.Equal("https://www.7-zip.org/history.txt", notes.Url);
        Assert.Equal(["archive", "zip"], notes.Tags);
        Assert.Null(ReleaseNotesReader.Parse("Release Notes Url: file://server/share/x.exe").Url);
        Assert.Equal(string.Empty, ReleaseNotesReader.Parse("Version: 1").Text);
    }

    [Theory]
    [InlineData("cdn.winget.microsoft.com", "cdn.winget.microsoft.com", true)]
    [InlineData("cdn.winget.microsoft.com", "cdn.winget.microsoft.com.example.org", false)]
    [InlineData("https:", "http:", false)]
    [InlineData("https://", "https://x@", false)]
    [InlineData("Microsoft.PreIndexed.Package", "Microsoft.Rest", false)]
    [InlineData("8wekyb3d8bbwe", "aaaaaaaaaaaaa", false)]
    public void OnlyTheSourceOfMicrosoft_IsOfficial(string old, string replacement, bool expected) =>
        Assert.Equal(expected, WinGetSourceTrust.IsOfficial(OfficialSource.Replace(old, replacement, StringComparison.Ordinal)));

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("not json")]
    public void AnUnreadableSource_IsNotOfficial(string text) => Assert.False(WinGetSourceTrust.IsOfficial(text));

    private static string Record(string id, string product, string bounds, double score = 7.5, string extra = "", string edition = "*") =>
        $$$"""{"cve":{"id":"{{{id}}}","vulnStatus":"Analyzed","descriptions":[{"value":"a \"}{\\"}],{{{extra}}}"metrics":{"cvssMetricV31":[{"type":"Primary","cvssData":{"baseScore":{{{score.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}}}]},"configurations":[{"nodes":[{"negate":false,"cpeMatch":[{"vulnerable":true,"criteria":"cpe:2.3:a:{{{product}}}:*:*:*:*:{{{edition}}}:*:*:*",{{{bounds}}}"matchCriteriaId":"X"}]}]}]}}""";

    private static string Feed(params string[] records) => $$"""{"format":"NVD_CVE","vulnerabilities":[{{string.Join(',', records)}}]}""";

    /// <summary>Gives out a few bytes at a time, so that every record is cut somewhere.</summary>
    private sealed class DripStream(byte[] data, int step) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(step, buffer.Length)], cancellationToken);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(100_000)]
    public async Task Feed_IsReadInPieces_AndOnlyWatchedProductsAreReported(int step)
    {
        var bytes = Encoding.UTF8.GetBytes(Feed(
            Record("CVE-2026-1", "7-zip:7-zip", "\"versionEndExcluding\":\"26.03\",", 9.8, "\"cisaExploitAdd\":\"2026-01-01\","),
            Record("CVE-2026-2", "other:other", ""),
            Record("CVE-2026-3", "mozilla:firefox", "\"versionEndExcluding\":\"153.9\",", edition: "esr"),
            Record("CVE-2026-4", "mozilla:firefox", "\"versionEndExcluding\":\"160\",")));
        var found = new List<VulnerabilityRecord>();
        var hash = await new VulnerabilityFeedReader(new HashSet<string> { "7-zip:7-zip", "mozilla:firefox|esr" })
            .ReadAsync(new DripStream(bytes, step), found.Add, reportAll: false);

        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), hash);
        Assert.Equal(["CVE-2026-1", "CVE-2026-3"], found.Select(f => f.Id));
        var first = found[0].ByProduct["7-zip:7-zip"];
        Assert.Equal((9.8, true, "26.03"), (first.Score, first.IsExploited, first.Affected[0].Before));
    }

    [Fact]
    public async Task Feed_ThatStopsInTheMiddle_IsRefused()
    {
        var bytes = Encoding.UTF8.GetBytes(Feed(Record("CVE-2026-1", "a:a", "")));
        await Assert.ThrowsAsync<InvalidDataException>(() => new VulnerabilityFeedReader(new HashSet<string> { "a:a" })
            .ReadAsync(new MemoryStream(bytes[..^3]), _ => { }, reportAll: false));
    }

    private sealed class FeedServer : HttpMessageHandler
    {
        public Dictionary<string, string> Feeds { get; } = [];

        public bool IsDamaged { get; set; }

        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!.AbsoluteUri;
            lock (Asked) Asked.Add(address);
            Assert.StartsWith("https://nvd.nist.gov/feeds/json/cve/2.0/nvdcve-2.0-", address, StringComparison.Ordinal);
            var name = address[(address.LastIndexOf('-') + 1)..].Split('.')[0];
            if (!Feeds.TryGetValue(name, out var feed)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var bytes = Encoding.UTF8.GetBytes(feed);
            if (address.EndsWith(".meta", StringComparison.Ordinal))
            {
                var hash = Convert.ToHexString(SHA256.HashData(IsDamaged ? [1] : bytes));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"size:1\r\nsha256:{hash}\r\n") });
            }

            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(bytes);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(packed.ToArray()) });
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Database_IsDownloadedOnce_KeptUpToDate_AndNeverBelievesADamagedFile()
    {
        var folder = Directory.CreateTempSubdirectory("rb-nvd-").FullName;
        try
        {
            var file = Path.Combine(folder, "Security", "nvd.json");
            var products = new SecurityProducts(new Dictionary<string, IReadOnlyList<string>> { ["7zip.7zip"] = ["7-zip:7-zip"], ["Python.Python.3.*"] = ["python:python"] });
            var (server, clock) = (new FeedServer(), new Clock());
            VulnerabilityDatabase Open() => new(file, products, server, clock);

            server.Feeds["2025"] = Feed(Record("CVE-2025-1", "7-zip:7-zip", ""));
            server.Feeds["2026"] = Feed(Record("CVE-2026-1", "7-zip:7-zip", ""));
            server.IsDamaged = true;
            var database = Open();
            Assert.False(await database.RefreshAsync());
            Assert.Null(database.Find("7zip.7zip"));

            server.IsDamaged = false;
            Assert.True(await database.RefreshAsync());
            Assert.Equal(2, database.Find("7zip.7zip")!.Count);
            Assert.Empty(database.Find("Python.Python.3.14")!);
            Assert.Null(database.Find("Unknown.App"));
            // The questions do not tell what is installed.
            Assert.DoesNotContain(server.Asked, a => a.Contains("7-zip", StringComparison.OrdinalIgnoreCase));

            // Another start on the same day asks nobody.
            server.Asked.Clear();
            database = Open();
            Assert.True(await database.RefreshAsync());
            Assert.Empty(server.Asked);

            // Two days later only the changes: one entry was withdrawn, one is new.
            clock.Now = clock.Now.AddDays(2);
            server.Feeds["modified"] = Feed(
                Record("CVE-2025-1", "7-zip:7-zip", "").Replace("Analyzed", "Rejected", StringComparison.Ordinal),
                Record("CVE-2026-2", "7-zip:7-zip", ""));
            Assert.True(await database.RefreshAsync());
            Assert.Equal(["CVE-2026-1", "CVE-2026-2"], database.Find("7zip.7zip")!.Select(v => v.Id).Order());
            Assert.All(server.Asked, a => Assert.Contains("modified", a, StringComparison.Ordinal));

            // Without a connection the older copy stays in use.
            clock.Now = clock.Now.AddDays(30);
            server.Feeds.Clear();
            Assert.False(await database.RefreshAsync());
            Assert.Equal(2, database.Find("7zip.7zip")!.Count);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void WatchedProducts_AreWrittenCorrectly()
    {
        var products = SecurityProducts.BuiltIn;
        Assert.True(products.PackageIds.Count > 80);
        Assert.All(products.PackageIds, id => Assert.True(UpdateInstruction.IsPackageId(id.TrimEnd('*').TrimEnd('.')), id));
        Assert.All(products.Names, name => Assert.Matches(@"^[a-z0-9_.!-]+:([a-z0-9_.!-]|\\[+/])+(\|esr)?$", name));
        Assert.NotEmpty(products.Find("Python.Python.3.14"));
        Assert.Empty(products.Find("Nobody.Knows"));
    }
}
