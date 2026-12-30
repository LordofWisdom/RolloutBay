using System.Net;
using System.Security.Cryptography;
using System.Text;
using RolloutBay.Domain.Enums;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class Phase4SecurityAndSourcesTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase4SecurityAndSourcesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RolloutBay-P4-Tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void AuthenticodeVerifier_RejectsUnsignedFile()
    {
        var unsignedFile = Path.Combine(_tempRoot, "unsigned.exe");
        File.WriteAllText(unsignedFile, "not a signed PE binary");

        var verifier = new AuthenticodeVerifier();
        var result = verifier.VerifyFile(unsignedFile, "Microsoft Corporation");

        Assert.False(result.IsTrusted);
        Assert.NotEqual(0, result.WinTrustStatusCode);
    }

    [Fact]
    public void AuthenticodeVerifier_VerifiesSignedWindowsSystemBinary()
    {
        var candidates = new[]
        {
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"),
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "ntdll.dll"),
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "kernel32.dll")
        };

        var signedBinary = candidates.FirstOrDefault(File.Exists);
        if (signedBinary is null)
        {
            return;
        }

        var verifier = new AuthenticodeVerifier();
        var validResult = verifier.VerifyFile(signedBinary, "Microsoft Corporation");
        var wrongPublisherResult = verifier.VerifyFile(signedBinary, "NonExistentVendorXYZ");

        Assert.True(validResult.IsTrusted, validResult.Message);
        Assert.True(validResult.PublisherMatches);
        Assert.False(wrongPublisherResult.IsTrusted);
        Assert.False(wrongPublisherResult.PublisherMatches);
    }

    [Fact]
    public async Task StagingManager_StagesAtomicallyAndCleansUpOnDispose()
    {
        var sourceFile = Path.Combine(_tempRoot, "sample.msi");
        var content = "installer-payload-" + Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(sourceFile, content);
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

        var stagingRoot = Path.Combine(_tempRoot, "staging");
        string sessionDir;

        using (var manager = new StagingManager(Guid.NewGuid(), stagingRoot, enforceAdminOnlyAcl: false))
        {
            sessionDir = manager.SessionStagingDirectory;
            var staged = await manager.StageFileAsync(sourceFile, "pkg-sample");

            Assert.True(File.Exists(staged.StagedFilePath));
            Assert.Equal(expectedHash, staged.Sha256Hex);
            Assert.NotEqual(sourceFile, staged.StagedFilePath);
            Assert.False(File.Exists(staged.StagedFilePath + ".part"));
        }

        Assert.False(Directory.Exists(sessionDir));
    }

    [Fact]
    public async Task SourceSyncService_CopiesAtomically_SkipsWhenUnchanged_AndRejectsBadHash()
    {
        var sourceFile = Path.Combine(_tempRoot, "src.bin");
        var destFile = Path.Combine(_tempRoot, "cache", "dest.bin");
        var payload = "rolloutbay-sync-payload";
        await File.WriteAllTextAsync(sourceFile, payload);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

        var syncService = new SourceSyncService();

        var first = await syncService.SyncFileAsync(sourceFile, destFile, hash);
        Assert.True(first.Succeeded);
        Assert.False(first.SkippedAlreadySynced);
        Assert.Equal(hash, first.Sha256Hex);

        var second = await syncService.SyncFileAsync(sourceFile, destFile, hash);
        Assert.True(second.Succeeded);
        Assert.True(second.SkippedAlreadySynced);

        var badDest = Path.Combine(_tempRoot, "cache", "bad.bin");
        var wrongHash = new string('0', 64);
        var failed = await syncService.SyncFileAsync(sourceFile, badDest, wrongHash);
        Assert.False(failed.Succeeded);
        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, failed.ErrorCategory);
        Assert.False(File.Exists(badDest));
        Assert.False(File.Exists(badDest + ".part"));
    }

    [Fact]
    public async Task SecureHttpDownloader_EnforcesHttpsAndAllowlist_AndVerifiesSha256()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("official-installer-bytes");
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));

        using var handler = new StubHttpMessageHandler(req =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payloadBytes),
                RequestMessage = req
            };
            response.Content.Headers.ContentLength = payloadBytes.Length;
            return response;
        });

        using var downloader = new SecureHttpDownloader(messageHandler: handler);

        Assert.False(downloader.IsAllowedUrl(new Uri("http://dl.google.com/chrome.msi")));
        Assert.False(downloader.IsAllowedUrl(new Uri("https://untrusted.example.com/setup.exe")));
        Assert.True(downloader.IsAllowedUrl(new Uri("https://dl.google.com/chrome.msi")));
        Assert.True(downloader.IsAllowedUrl(new Uri("https://www.7-zip.org/a/7z.exe")));

        var dest = Path.Combine(_tempRoot, "downloads", "chrome.msi");
        var ok = await downloader.DownloadAsync(new Uri("https://dl.google.com/chrome.msi"), dest, expectedHash);
        Assert.True(ok.Succeeded);
        Assert.Equal(expectedHash, ok.Sha256Hex);
        Assert.True(File.Exists(dest));

        var rejectedUrl = await downloader.DownloadAsync(new Uri("https://evil.invalid/payload.exe"), dest);
        Assert.False(rejectedUrl.Succeeded);
        Assert.Equal(ErrorCategory.SecurityPolicyViolation, rejectedUrl.ErrorCategory);

        var badHashDest = Path.Combine(_tempRoot, "downloads", "corrupt.msi");
        var badHash = await downloader.DownloadAsync(new Uri("https://dl.google.com/chrome.msi"), badHashDest, new string('f', 64));
        Assert.False(badHash.Succeeded);
        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, badHash.ErrorCategory);
        Assert.False(File.Exists(badHashDest));
        Assert.False(File.Exists(badHashDest + ".part"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore temp cleanup races.
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
