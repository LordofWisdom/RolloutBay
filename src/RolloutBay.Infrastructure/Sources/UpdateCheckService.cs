using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Sources;

/// <summary>
/// Checks official vendor HTTPS download URLs via per-hop allowlist-validated HTTP HEAD
/// (with automatic <c>Range: bytes=0-0</c> GET fallback when vendor CDNs reject HEAD with 403/405)
/// to detect new releases via ETag / Last-Modified metadata.
/// </summary>
public sealed class UpdateCheckService : IUpdateCheckService, IDisposable
{
    private const int MaxRedirects = 5;

    private readonly ISecureHttpDownloader _urlValidator;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    public UpdateCheckService(
        ISecureHttpDownloader urlValidator,
        HttpMessageHandler? messageHandler = null,
        TimeSpan? timeout = null)
    {
        _urlValidator = urlValidator ?? throw new ArgumentNullException(nameof(urlValidator));

        if (messageHandler is not null)
        {
            _httpClient = new HttpClient(messageHandler, disposeHandler: false);
            _ownsHttpClient = true;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                SslOptions =
                {
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }
            };

            _httpClient = new HttpClient(handler, disposeHandler: true);
            _ownsHttpClient = true;
        }

        _httpClient.Timeout = timeout ?? TimeSpan.FromSeconds(15);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("RolloutBay-UpdateChecker/0.9");
    }

    public async Task<PackageUpdateCheckResult> CheckForUpdateAsync(
        PackageDefinition package,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(package);

        if (!package.Source.AllowOnlineUpdateCheck)
        {
            return new PackageUpdateCheckResult(
                package.Id, false, false, null, null, null,
                "Online update check disabled by operator opt-in policy.");
        }

        if (string.IsNullOrWhiteSpace(package.Source.OfficialDownloadUrl)
            || !Uri.TryCreate(package.Source.OfficialDownloadUrl, UriKind.Absolute, out var uri))
        {
            return new PackageUpdateCheckResult(
                package.Id, false, false, null, null, null,
                "No official HTTPS URL configured.");
        }

        if (!_urlValidator.IsAllowedUrl(uri))
        {
            return new PackageUpdateCheckResult(
                package.Id, false, false, null, null, null,
                $"Official URL rejected by HTTPS/domain allowlist: '{uri.Host}'.");
        }

        try
        {
            var (response, finalUri, violation) = await ProbeWithPerHopValidationAsync(uri, HttpMethod.Head, cancellationToken)
                .ConfigureAwait(false);

            if (violation is not null)
            {
                return new PackageUpdateCheckResult(package.Id, false, false, null, null, null, violation);
            }

            // Some official CDNs reject HEAD (405/403) while supporting Range GET (0-0).
            if (response is not null && response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Forbidden)
            {
                response.Dispose();
                (response, finalUri, violation) = await ProbeWithPerHopValidationAsync(uri, HttpMethod.Get, cancellationToken)
                    .ConfigureAwait(false);

                if (violation is not null)
                {
                    return new PackageUpdateCheckResult(package.Id, false, false, null, null, null, violation);
                }
            }

            if (response is null)
            {
                return new PackageUpdateCheckResult(package.Id, false, false, null, null, null, "No response received from vendor.");
            }

            using (response)
            {
                if (!_urlValidator.IsAllowedUrl(finalUri))
                {
                    return new PackageUpdateCheckResult(
                        package.Id, false, false, null, null, null,
                        $"Redirect target rejected by allowlist: '{finalUri.Host}'.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    return new PackageUpdateCheckResult(
                        package.Id, false, false, null, null, null,
                        $"Vendor server returned HTTP {(int)response.StatusCode}.");
                }

                var etag = response.Headers.ETag?.Tag;
                var lastModified = response.Content.Headers.LastModified;
                var sizeBytes = response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength;

                var hasUpdate = false;
                if (!string.IsNullOrWhiteSpace(etag) && !string.IsNullOrWhiteSpace(package.Source.LastKnownETag))
                {
                    hasUpdate = !string.Equals(etag, package.Source.LastKnownETag, StringComparison.Ordinal);
                }
                else if (lastModified.HasValue && package.Source.LastCheckedUtc.HasValue)
                {
                    hasUpdate = lastModified.Value > package.Source.LastCheckedUtc.Value;
                }
                else if (string.IsNullOrWhiteSpace(package.Source.LastKnownETag))
                {
                    hasUpdate = true;
                }

                var sizeText = sizeBytes.HasValue ? $"{sizeBytes.Value / (1024.0 * 1024.0):F1} MB" : "unknown size";
                var msg = hasUpdate
                    ? $"New or uncached release detected on {finalUri.Host} ({sizeText})."
                    : $"Up to date with {finalUri.Host} ({sizeText}).";

                return new PackageUpdateCheckResult(
                    package.Id, true, hasUpdate, etag, lastModified, sizeBytes, msg);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new PackageUpdateCheckResult(
                package.Id, false, false, null, null, null,
                $"Update check unreachable: {ex.Message}");
        }
    }

    private async Task<(HttpResponseMessage? Response, Uri FinalUri, string? PolicyViolation)> ProbeWithPerHopValidationAsync(
        Uri initialUri,
        HttpMethod method,
        CancellationToken cancellationToken)
    {
        var currentUri = initialUri;

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!_urlValidator.IsAllowedUrl(currentUri))
            {
                return (null, currentUri, $"Redirect target rejected by allowlist: '{currentUri.Host}'.");
            }

            using var request = new HttpRequestMessage(method, currentUri);
            if (method == HttpMethod.Get)
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
            }

            var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode is not (HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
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

    public void Dispose()
    {
        if (_disposed) return;
        if (_ownsHttpClient) _httpClient.Dispose();
        _disposed = true;
    }
}
