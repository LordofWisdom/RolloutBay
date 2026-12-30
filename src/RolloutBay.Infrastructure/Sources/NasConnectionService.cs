using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RolloutBay.Infrastructure.Sources;

public sealed record NasConnectionTestResult(bool Connected, long LatencyMs, string Message);

/// <summary>
/// Opens network shares with a user name and password that are kept neither on disk nor in a log.
/// The connections belong to the signed-in Windows user. They stay open while the program runs, also when the
/// administrator lock is closed, because the apps are installed from the share; <see cref="DisconnectAll"/> closes
/// them when the program ends, so the share does not stay open on the employee's computer.
/// </summary>
public static class NasConnectionService
{
    private const int ResourceTypeDisk = 1;
    private const int ErrorSessionCredentialConflict = 1219;

    private static readonly ConcurrentDictionary<string, byte> OpenedShares = new(StringComparer.OrdinalIgnoreCase);

    public static NasConnectionTestResult TestAndConnect(
        string uncOrFolderPath,
        string? username = null,
        string? password = null,
        bool turkish = true)
    {
        if (string.IsNullOrWhiteSpace(uncOrFolderPath))
        {
            return Failure(turkish ? "Ağ veya klasör yolu boş olamaz." : "Enter the address of the network folder.");
        }

        var path = uncOrFolderPath.Trim();
        if (path.Any(char.IsControl))
        {
            return Failure(turkish ? "Yolda geçersiz karakter var." : "The address contains an invalid character.");
        }

        var watch = Stopwatch.StartNew();
        var share = GetShareRoot(path);
        var conflict = false;
        if (share is not null && !string.IsNullOrWhiteSpace(username))
        {
            var resource = new NetResource { ResourceType = ResourceTypeDisk, RemoteName = share };
            var openedByUser = !OpenedShares.ContainsKey(share) && IsConnected(share);
            var error = WNetAddConnection2W(ref resource, password ?? string.Empty, username.Trim(), 0);
            conflict = error == ErrorSessionCredentialConflict;
            if (error == 0)
            {
                if (!openedByUser)
                {
                    OpenedShares.TryAdd(share, 0);
                }
            }
            else if (!conflict)
            {
                return Failure(DescribeError(error, turkish), watch.ElapsedMilliseconds);
            }
        }

        try
        {
            // Unlike Directory.Exists this also fails when the folder can be seen but not opened.
            using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            _ = entries.MoveNext();
            return new NasConnectionTestResult(true, watch.ElapsedMilliseconds, turkish ? "Bağlantı kuruldu." : "Connected.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
        {
            // Windows allows one user name per server, so an open connection with another name wins.
            var code = conflict ? ErrorSessionCredentialConflict : ex.HResult & 0xFFFF;
            return Failure(DescribeError(code, turkish), watch.ElapsedMilliseconds);
        }
    }

    /// <summary>Closes the connections that this program opened; connections of the user stay.</summary>
    public static void DisconnectAll()
    {
        foreach (var share in OpenedShares.Keys)
        {
            if (OpenedShares.TryRemove(share, out _))
            {
                _ = WNetCancelConnection2W(share, 0, force: true);
            }
        }
    }

    /// <summary>True when the signed-in user already has a connection to exactly this share.</summary>
    public static bool IsConnected(string share)
    {
        var error = NetUseGetInfo(null, share, 0, out var buffer);
        if (buffer != IntPtr.Zero)
        {
            _ = NetApiBufferFree(buffer);
        }

        return error == 0;
    }

    /// <summary>\\server\share of a network path, or null when the path is not on a share.</summary>
    public static string? GetShareRoot(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2 || parts[0] is "?" or "." ? null : $@"\\{parts[0]}\{parts[1]}";
    }

    public static string DescribeError(int error, bool turkish) => error switch
    {
        5 or 65 => turkish ? "Bu klasörü açma izniniz yok." : "You are not allowed to open this folder.",
        86 or 1326 or 2202 => turkish ? "Kullanıcı adı veya parola yanlış." : "The user name or password is wrong.",
        2 or 3 or 67 => turkish ? "Sunucuda böyle bir klasör yok. Adresi denetleyin." : "This folder does not exist on the server. Check the address.",
        53 or 1203 or 1231 => turkish ? "Sunucuya ulaşılamıyor. Adresi ve ağ bağlantısını denetleyin." : "The server cannot be reached. Check the address and the network connection.",
        1219 => turkish
            ? "Windows bu sunucuya başka bir kullanıcı adıyla bağlı. O bağlantıyı kapatıp yeniden deneyin."
            : "Windows is connected to this server with another user name. Close that connection and try again.",
        1327 or 1331 or 1907 or 1909 => turkish
            ? "Bu hesapla şu anda oturum açılamıyor (boş parola, devre dışı, kilitli ya da parolası değişmeli)."
            : "This account cannot sign in now (empty password, disabled, locked or the password must be changed).",
        _ => turkish ? $"Klasör açılamadı (Windows hata kodu {error})." : $"The folder could not be opened (Windows error {error})."
    };

    private static NasConnectionTestResult Failure(string message, long latencyMs = 0) => new(false, latencyMs, message);

    [DllImport("netapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetUseGetInfo(string? server, string useName, int level, out IntPtr buffer);

    [DllImport("netapi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NetApiBufferFree(IntPtr buffer);

    [DllImport("mpr.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WNetCancelConnection2W(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);

    [DllImport("mpr.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WNetAddConnection2W(
        ref NetResource lpNetResource,
        string lpPassword,
        string lpUserName,
        int dwFlags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope;
        public int ResourceType;
        public int DisplayType;
        public int Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }
}
