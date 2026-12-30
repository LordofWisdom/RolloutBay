using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;

namespace RolloutBay.Infrastructure.Sources;

/// <summary>
/// Downloads official vendor installation packages over TLS 1.2+ with strict HTTPS
/// enforcement, per-hop redirect allowlist validation (blocking intermediate SSRF or
/// HTTPS-to-HTTP downgrade), atomic .part file writes, and incremental SHA-256 verification.
/// </summary>
public sealed class SecureHttpDownloader : ISecureHttpDownloader, IDisposable
{
    private const int BufferSize = 81920;
    private const int MaxRedirects = 5;

    private static readonly string[] DefaultAllowedDomains =
    [
        // Microsoft
        "aka.ms",
        "go.microsoft.com",
        "download.microsoft.com",
        "download.visualstudio.microsoft.com",
        "builds.dotnet.microsoft.com",
        "officecdn.microsoft.com",
        "teamsinstaller.public.onecdn.static.microsoft",
        "msedge.sf.dl.delivery.mp.microsoft.com",
        "oneclient.sfx.ms",
        "azcliprod.blob.core.windows.net",
        "code.visualstudio.com",
        "vscode.download.prss.microsoft.com",
        // Google
        "dl.google.com",
        // Mozilla
        "download.mozilla.org",
        "download-installer.cdn.mozilla.net",
        // Browsers
        "laptop-updates.brave.com",
        "referrals.brave.com",
        "net.geo.opera.com",
        "downloads.vivaldi.com",
        // Office & PDF
        "download.documentfoundation.org",
        "downloadarchive.documentfoundation.org",
        "download.onlyoffice.com",
        "ardownload2.adobe.com",
        "ardownload3.adobe.com",
        "get.adobe.com",
        "www.foxit.com",
        "cdn01.foxitsoftware.com",
        "www.sumatrapdfreader.org",
        "files.sumatrapdfreader.org",
        // Archiving & Utilities
        "7-zip.org",
        "www.win-rar.com",
        "www.voidtools.com",
        "downloads.jam-software.de",
        // Communication & Collaboration
        "zoom.us",
        "cdn.zoom.us",
        "downloads.slack-edge.com",
        "discord.com",
        "stable.dl2.discordapp.net",
        "telegram.org",
        "td.telegram.org",
        "www.notion.so",
        "desktop-release.notion-static.com",
        "www.dropbox.com",
        "edge.dropboxstatic.com",
        // Networking, Remote & Security
        "download.anydesk.com",
        "download.teamviewer.com",
        "dl.teamviewer.com",
        "the.earth.li",
        "openvpn.net",
        "packages.openvpn.net",
        "pkgs.tailscale.com",
        "download.wireguard.com",
        "filestore.fortinet.com",
        "vault.bitwarden.com",
        // Media & Dev
        "get.videolan.org",
        "download.videolan.org",
        "www.python.org",
        "nodejs.org",
        "dbeaver.io",
        "dl.pstmn.io",
        "download.sublimetext.com",
        // GitHub Official Releases
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    ];

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly HashSet<string> _allowedDomains;
    private readonly int _maxTransientRetries;
    private readonly TimeSpan _retryBaseDelay;
    private readonly long _maxDownloadBytes;
    private bool _disposed;

    public SecureHttpDownloader(
        IEnumerable<string>? allowedDomains = null,
        HttpMessageHandler? messageHandler = null,
        TimeSpan? timeout = null,
        int maxTransientRetries = 2,
        TimeSpan? retryBaseDelay = null,
        long maxDownloadBytes = 8L * 1024 * 1024 * 1024)
    {
        _allowedDomains = new HashSet<string>(
            (allowedDomains ?? DefaultAllowedDomains).Select(d => d.Trim().TrimStart('.').ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);
        _maxDownloadBytes = maxDownloadBytes;
        _maxTransientRetries = Math.Clamp(maxTransientRetries, 0, 4);
        _retryBaseDelay = retryBaseDelay ?? TimeSpan.FromSeconds(1.5);

        if (messageHandler is not null)
        {
            _httpClient = new HttpClient(messageHandler, disposeHandler: false);
            _ownsHttpClient = true;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                // Redirects are followed manually per hop so EVERY intermediate redirect target
                // is validated against HTTPS + domain allowlist BEFORE any network request is sent.
                AllowAutoRedirect = false,
                SslOptions =
                {
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }
            };

            _httpClient = new HttpClient(handler, disposeHandler: true);
            _ownsHttpClient = true;
        }

        _httpClient.Timeout = timeout ?? TimeSpan.FromMinutes(15);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("RolloutBay/0.9");
    }

    public bool IsAllowedUrl(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);

        if (!url.IsAbsoluteUri || !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(url.Host))
        {
            return false;
        }

        var host = url.Host.ToLowerInvariant();
        foreach (var allowed in _allowedDomains)
        {
            if (string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<DownloadResult> DownloadAsync(
        Uri url,
        string destinationFilePath,
        string? expectedSha256Hex = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFilePath);

        if (!IsAllowedUrl(url))
        {
            return new DownloadResult(
                Succeeded: false,
                TargetFilePath: null,
                Sha256Hex: null,
                BytesDownloaded: 0,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: $"URL rejected by HTTPS/domain allowlist policy: '{url}'.");
        }

        var fullDestination = Path.GetFullPath(destinationFilePath);
        var destinationDir = Path.GetDirectoryName(fullDestination);
        if (string.IsNullOrWhiteSpace(destinationDir))
        {
            return new DownloadResult(
                Succeeded: false,
                TargetFilePath: null,
                Sha256Hex: null,
                BytesDownloaded: 0,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: $"Invalid download destination path: '{destinationFilePath}'.");
        }

        Directory.CreateDirectory(destinationDir);
        var partPath = fullDestination + ".part";
        DownloadResult? lastFailure = null;

        for (var attempt = 0; attempt <= _maxTransientRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan? serverRetryAfter = null;

            try
            {
                var (response, finalUri, redirectViolation) = await SendWithPerHopValidationAsync(url, cancellationToken)
                    .ConfigureAwait(false);

                if (redirectViolation is not null)
                {
                    return new DownloadResult(
                        Succeeded: false,
                        TargetFilePath: null,
                        Sha256Hex: null,
                        BytesDownloaded: 0,
                        ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                        Message: redirectViolation);
                }

                if (response is null)
                {
                    lastFailure = new DownloadResult(
                        Succeeded: false,
                        TargetFilePath: null,
                        Sha256Hex: null,
                        BytesDownloaded: 0,
                        ErrorCategory: ErrorCategory.NetworkInterrupted,
                        Message: "No HTTP response received.");
                }
                else
                {
                    using (response)
                    {
                        if (!IsAllowedUrl(finalUri))
                        {
                            return new DownloadResult(
                                Succeeded: false,
                                TargetFilePath: null,
                                Sha256Hex: null,
                                BytesDownloaded: 0,
                                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                                Message: $"Redirect target rejected by HTTPS/domain allowlist policy: '{finalUri}'.");
                        }

                        if (!response.IsSuccessStatusCode)
                        {
                            lastFailure = new DownloadResult(
                                Succeeded: false,
                                TargetFilePath: null,
                                Sha256Hex: null,
                                BytesDownloaded: 0,
                                ErrorCategory: ErrorCategory.NetworkInterrupted,
                                Message: $"HTTP download failed with status {(int)response.StatusCode} ({response.ReasonPhrase}).");

                            if (!IsTransientStatusCode(response.StatusCode))
                            {
                                return lastFailure;
                            }

                            serverRetryAfter = ExtractRetryAfterDelay(response);
                        }
                        else
                        {
                            var contentLength = response.Content.Headers.ContentLength;
                            if (contentLength > _maxDownloadBytes)
                            {
                                return TooLarge(0);
                            }

                            // A server that announced a size must not send more than that.
                            var limit = contentLength ?? _maxDownloadBytes;
                            long totalRead = 0;

                            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                            await using (var networkStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                            await using (var fileStream = new FileStream(
                                partPath,
                                FileMode.Create,
                                FileAccess.Write,
                                FileShare.None,
                                BufferSize,
                                FileOptions.Asynchronous | FileOptions.WriteThrough))
                            {
                                var buffer = new byte[BufferSize];
                                int bytesRead;
                                while (totalRead <= limit
                                    && (bytesRead = await networkStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                                {
                                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                                    sha256.AppendData(buffer, 0, bytesRead);
                                    totalRead += bytesRead;

                                    if (contentLength is > 0)
                                    {
                                        progress?.Report(Math.Clamp((double)totalRead / contentLength.Value, 0.0, 1.0));
                                    }
                                }

                                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                            }

                            if (totalRead > limit)
                            {
                                TryDeleteFile(partPath);
                                return TooLarge(totalRead);
                            }

                            var computedHash = Convert.ToHexStringLower(sha256.GetHashAndReset());

                            if (!string.IsNullOrWhiteSpace(expectedSha256Hex) && !ConstantTimeHexEquals(computedHash, expectedSha256Hex))
                            {
                                TryDeleteFile(partPath);
                                return new DownloadResult(
                                    Succeeded: false,
                                    TargetFilePath: null,
                                    Sha256Hex: computedHash,
                                    BytesDownloaded: totalRead,
                                    ErrorCategory: ErrorCategory.IntegrityVerificationFailed,
                                    Message: "Downloaded file SHA-256 hash does not match manifest.");
                            }

                            File.Move(partPath, fullDestination, overwrite: true);
                            progress?.Report(1.0);

                            return new DownloadResult(
                                Succeeded: true,
                                TargetFilePath: fullDestination,
                                Sha256Hex: computedHash,
                                BytesDownloaded: totalRead,
                                ErrorCategory: ErrorCategory.None,
                                Message: $"Downloaded {totalRead} bytes successfully from '{finalUri.Host}'.");
                        }
                    }
                }
            }
            catch (HttpRequestException ex)
            {
                TryDeleteFile(partPath);
                lastFailure = new DownloadResult(
                    Succeeded: false,
                    TargetFilePath: null,
                    Sha256Hex: null,
                    BytesDownloaded: 0,
                    ErrorCategory: ErrorCategory.NetworkInterrupted,
                    Message: $"HTTPS download error: {ex.Message}");
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                TryDeleteFile(partPath);
                lastFailure = new DownloadResult(
                    Succeeded: false,
                    TargetFilePath: null,
                    Sha256Hex: null,
                    BytesDownloaded: 0,
                    ErrorCategory: ErrorCategory.Timeout,
                    Message: $"HTTPS download timed out: {ex.Message}");
            }
            catch (IOException ex)
            {
                TryDeleteFile(partPath);
                lastFailure = new DownloadResult(
                    Succeeded: false,
                    TargetFilePath: null,
                    Sha256Hex: null,
                    BytesDownloaded: 0,
                    ErrorCategory: ErrorCategory.NetworkInterrupted,
                    Message: $"Disk/network I/O error during download: {ex.Message}");
            }
            catch
            {
                TryDeleteFile(partPath);
                throw;
            }

            if (attempt < _maxTransientRetries)
            {
                var delay = serverRetryAfter ?? ComputeBackoffDelay(attempt);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return lastFailure ?? new DownloadResult(
            Succeeded: false,
            TargetFilePath: null,
            Sha256Hex: null,
            BytesDownloaded: 0,
            ErrorCategory: ErrorCategory.NetworkInterrupted,
            Message: "HTTPS download failed after transient retries.");
    }

    private static DownloadResult TooLarge(long bytesRead) => new(
        Succeeded: false,
        TargetFilePath: null,
        Sha256Hex: null,
        BytesDownloaded: bytesRead,
        ErrorCategory: ErrorCategory.SecurityPolicyViolation,
        Message: "The download was stopped because it is larger than the allowed size.");

    private static bool IsTransientStatusCode(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.RequestTimeout or
        HttpStatusCode.TooManyRequests or
        HttpStatusCode.InternalServerError or
        HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or
        HttpStatusCode.GatewayTimeout;

    private TimeSpan ComputeBackoffDelay(int attempt)
    {
        if (_retryBaseDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var factor = Math.Pow(2, attempt);
        var cappedMs = Math.Min(_retryBaseDelay.TotalMilliseconds * factor, 15_000.0);
        return TimeSpan.FromMilliseconds(cappedMs);
    }

    private static TimeSpan? ExtractRetryAfterDelay(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta && delta >= TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : delta;
        }

        return null;
    }

    private async Task<(HttpResponseMessage? Response, Uri FinalUri, string? PolicyViolation)> SendWithPerHopValidationAsync(
        Uri initialUri,
        CancellationToken cancellationToken)
    {
        var currentUri = initialUri;

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!IsAllowedUrl(currentUri))
            {
                return (null, currentUri, $"Redirect target rejected by HTTPS/domain allowlist policy: '{currentUri}'.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!IsRedirectStatus(response.StatusCode))
            {
                var actualUri = response.RequestMessage?.RequestUri ?? currentUri;
                return (response, actualUri, null);
            }

            var location = response.Headers.Location;
            response.Dispose();

            if (location is null)
            {
                return (null, currentUri, "Redirect response missing Location header.");
            }

            currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
        }

        return (null, currentUri, $"Exceeded maximum redirect hops ({MaxRedirects}).");
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.Moved or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    public void Dispose()
    {
        if (_disposed) return;
        if (_ownsHttpClient) _httpClient.Dispose();
        _disposed = true;
    }

    private static bool ConstantTimeHexEquals(string actualHex, string expectedHex)
    {
        var normalizedActual = actualHex.Trim();
        var normalizedExpected = expectedHex.Trim();

        if (normalizedActual.Length != 64 || normalizedExpected.Length != 64)
        {
            return false;
        }

        try
        {
            var a = Convert.FromHexString(normalizedActual);
            var b = Convert.FromHexString(normalizedExpected);
            return CryptographicOperations.FixedTimeEquals(a, b);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore cleanup errors.
        }
    }
}
