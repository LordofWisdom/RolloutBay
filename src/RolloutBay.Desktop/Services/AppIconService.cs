using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RolloutBay.Infrastructure.Detection;

namespace RolloutBay.Desktop.Services;

/// <summary>
/// Thread-safe, security-hardened application icon loader with persistent local disk cache
/// (%LOCALAPPDATA%\RolloutBay\IconCache) and native Win32 local installer icon extraction.
/// Enforces strict HTTPS, magic-byte validation, bounded concurrency, and 192 KB size caps.
/// </summary>
public sealed class AppIconService : IDisposable
{
    private const int MaxIconBytes = 192 * 1024;
    private const int MaxIconRedirects = 3;
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;

    private static readonly string[] AllowedIconHosts =
    [
        "www.google.com",
        "www.gstatic.com",
        "t0.gstatic.com",
        "t1.gstatic.com",
        "t2.gstatic.com",
        "t3.gstatic.com",
        "encrypted-tbn0.gstatic.com",
        "icons.duckduckgo.com",
        "external-content.duckduckgo.com"
    ];

    private readonly string _cacheDir;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _gate = new(6, 6);
    private readonly ConcurrentDictionary<string, ImageSource> _memoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _failedKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public AppIconService()
    {
        _cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RolloutBay",
            "IconCache");

        try
        {
            Directory.CreateDirectory(_cacheDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Operate in memory-only mode if LocalAppData is unavailable.
        }

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            },
            PooledConnectionLifetime = TimeSpan.FromMinutes(3)
        };

        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("RolloutBay-IconLoader/0.5");
    }

    public async Task<ImageSource?> GetIconByDomainAsync(string? domain, CancellationToken cancellationToken = default)
    {
        var cleanDomain = SanitizeDomain(domain);
        if (cleanDomain is null || _disposed)
        {
            return null;
        }

        if (_memoryCache.TryGetValue(cleanDomain, out var cached))
        {
            return cached;
        }

        if (_failedKeys.ContainsKey(cleanDomain))
        {
            return null;
        }

        var diskPath = Path.Combine(_cacheDir, $"{cleanDomain}.ico.bin");
        if (File.Exists(diskPath))
        {
            var fromDisk = TryDecodeFrozenImage(await SafeReadBytesAsync(diskPath, cancellationToken).ConfigureAwait(false));
            if (fromDisk is not null)
            {
                _memoryCache[cleanDomain] = fromDisk;
                return fromDisk;
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_memoryCache.TryGetValue(cleanDomain, out cached))
            {
                return cached;
            }

            if (_failedKeys.ContainsKey(cleanDomain))
            {
                return null;
            }

            var endpoints = new[]
            {
                new Uri($"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(cleanDomain)}&sz=64"),
                new Uri($"https://icons.duckduckgo.com/ip3/{Uri.EscapeDataString(cleanDomain)}.ico")
            };

            foreach (var endpoint in endpoints)
            {
                var bytes = await TryDownloadImageBytesAsync(endpoint, cancellationToken).ConfigureAwait(false);
                if (bytes is null) continue;

                var decoded = TryDecodeFrozenImage(bytes);
                if (decoded is null) continue;

                _memoryCache[cleanDomain] = decoded;
                _ = SafeWriteBytesAsync(diskPath, bytes, cancellationToken);
                return decoded;
            }

            _failedKeys[cleanDomain] = 1;
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<ImageSource?> GetIconFromLocalFileAsync(string? fullFilePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fullFilePath) || !File.Exists(fullFilePath) || !OperatingSystem.IsWindows())
        {
            return Task.FromResult<ImageSource?>(null);
        }

        var cacheKey = "file:" + fullFilePath;
        if (_memoryCache.TryGetValue(cacheKey, out var cached))
        {
            return Task.FromResult<ImageSource?>(cached);
        }

        return Task.Run<ImageSource?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var img = TryExtractShellIcon(fullFilePath);
            if (img is not null)
            {
                _memoryCache[cacheKey] = img;
            }
            return img;
        }, cancellationToken);
    }

    /// <summary>Reads the picture from a file on this computer; the program in it is not started.</summary>
    public static ImageSource? LoadInstalledIcon(IconLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (location.IsPicture)
        {
            try
            {
                return new FileInfo(location.Path) is { Exists: true, Length: < 4 * 1024 * 1024 } ? TryDecodeFrozenImage(File.ReadAllBytes(location.Path)) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        var icons = new IntPtr[1];
        if (PrivateExtractIcons(location.Path, location.Index, 64, 64, icons, null, 1, 0) is 0 or uint.MaxValue || icons[0] == IntPtr.Zero)
        {
            return TryExtractShellIcon(location.Path);
        }

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            _ = DestroyIcon(icons[0]);
        }
    }

    public static SolidColorBrush CreateFrozenBrush(string? hexColor)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hexColor))
            {
                var parsed = ColorConverter.ConvertFromString(hexColor);
                if (parsed is Color c)
                {
                    var brush = new SolidColorBrush(c);
                    brush.Freeze();
                    return brush;
                }
            }
        }
        catch (FormatException)
        {
            // Fall through to default cobalt accent.
        }

        var fallback = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
        fallback.Freeze();
        return fallback;
    }

    public static string ComputeMonogram(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return "RB";

        var cleaned = displayName.Trim();
        if (cleaned.StartsWith('.')) cleaned = cleaned.TrimStart('.');
        var words = cleaned.Split([' ', '-', '.', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2 && words[0].Length > 0 && words[1].Length > 0)
        {
            return string.Concat(char.ToUpperInvariant(words[0][0]), char.ToUpperInvariant(words[1][0]));
        }

        return cleaned.Length >= 2
            ? cleaned[..2].ToUpperInvariant()
            : cleaned.ToUpperInvariant();
    }

    private async Task<byte[]?> TryDownloadImageBytesAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            var currentUri = uri;
            HttpResponseMessage? response = null;

            for (var hop = 0; hop <= MaxIconRedirects; hop++)
            {
                if (!IsAllowedIconUri(currentUri))
                {
                    return null;
                }

                var candidate = await _httpClient.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                var status = (int)candidate.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308 && candidate.Headers.Location is not null)
                {
                    var next = candidate.Headers.Location.IsAbsoluteUri
                        ? candidate.Headers.Location
                        : new Uri(currentUri, candidate.Headers.Location);
                    candidate.Dispose();
                    currentUri = next;
                    continue;
                }

                response = candidate;
                break;
            }

            if (response is null) return null;

            using (response)
            {
                if (response.StatusCode != HttpStatusCode.OK) return null;

                var contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value > MaxIconBytes) return null;

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var ms = new MemoryStream();
                var buffer = new byte[8192];
                int read;
                var total = 0;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxIconBytes) return null;
                    ms.Write(buffer, 0, read);
                }

                var bytes = ms.ToArray();
                return HasValidImageMagicBytes(bytes) ? bytes : null;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UriFormatException)
        {
            return null;
        }
    }

    internal static bool IsAllowedIconUri(Uri? uri)
    {
        if (uri is null
            || !uri.IsAbsoluteUri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.HostNameType != UriHostNameType.Dns
            || uri.IsLoopback)
        {
            return false;
        }

        var host = uri.Host;
        return AllowedIconHosts.Contains(host, StringComparer.OrdinalIgnoreCase)
            || host.EndsWith(".gstatic.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".googleusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasValidImageMagicBytes(byte[] bytes)
    {
        if (bytes.Length < 16) return false;

        // PNG: 89 50 4E 47
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true;
        // ICO: 00 00 01 00
        if (bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0x01 && bytes[3] == 0x00) return true;
        // JPEG: FF D8 FF
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return true;
        // BMP: 42 4D
        if (bytes[0] == 0x42 && bytes[1] == 0x4D) return true;

        return false;
    }

    private static BitmapImage? TryDecodeFrozenImage(byte[]? bytes)
    {
        if (bytes is null || !HasValidImageMagicBytes(bytes)) return null;

        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 64;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            // Skip tiny 16x16 generic placeholder globes if clearly degraded? No, 16px crisp favicons are still valid logos!
            return bmp.PixelWidth >= 16 && bmp.PixelHeight >= 16 ? bmp : null;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidOperationException or FileFormatException)
        {
            return null;
        }
    }

    private static BitmapSource? TryExtractShellIcon(string fullFilePath)
    {
        var shinfo = new ShFileInfo();
        var res = SHGetFileInfo(fullFilePath, 0, ref shinfo, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiIcon | ShgfiLargeIcon);
        if (res == IntPtr.Zero || shinfo.hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(
                shinfo.hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(32, 32));
            source.Freeze();
            return source;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            _ = DestroyIcon(shinfo.hIcon);
        }
    }

    private static string? SanitizeDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return null;
        var clean = domain.Trim().ToLowerInvariant();
        if (clean.Length is < 3 or > 120) return null;
        if (!clean.Contains('.', StringComparison.Ordinal)) return null;
        if (!clean.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-')) return null;
        if (clean.StartsWith('.') || clean.EndsWith('.') || clean.Contains("..", StringComparison.Ordinal)) return null;
        return clean;
    }

    private static async Task<byte[]?> SafeReadBytesAsync(string path, CancellationToken ct)
    {
        try
        {
            return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task SafeWriteBytesAsync(string path, byte[] bytes, CancellationToken ct)
    {
        try
        {
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-fatal cache write failure.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _httpClient.Dispose();
        _gate.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint PrivateExtractIcons(string file, int index, int width, int height, [Out] IntPtr[] icons, [Out] uint[]? ids, uint count, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref ShFileInfo psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
