namespace RolloutBay.Infrastructure.Security;

public sealed class PathSecurityException : UnauthorizedAccessException
{
    public PathSecurityException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Prevents path traversal, alternate data stream injection, Windows reserved DOS device names,
/// symlink/junction reparse-point escapes, and root escape attacks when resolving untrusted paths.
/// </summary>
public static class PathGuard
{
    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string ResolveSafePath(string rootDirectory, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (relativePath.Any(c => c < 0x20 || c == 0x7F))
        {
            throw new PathSecurityException("Relative path contains illegal control characters or null byte.");
        }

        if (Path.IsPathRooted(relativePath)
            || relativePath.StartsWith(@"\\", StringComparison.Ordinal)
            || relativePath.StartsWith("//", StringComparison.Ordinal))
        {
            throw new PathSecurityException($"Rooted, UNC, or device paths are not allowed as relative package paths: '{relativePath}'.");
        }

        if (relativePath.Contains(':', StringComparison.Ordinal))
        {
            throw new PathSecurityException($"Drive specifiers or NTFS Alternate Data Streams are not allowed: '{relativePath}'.");
        }

        var segments = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                throw new PathSecurityException($"Directory traversal segment '{segment}' is not allowed: '{relativePath}'.");
            }

            if (segment.EndsWith('.') || segment.EndsWith(' '))
            {
                throw new PathSecurityException($"Path segment with trailing dot or space is prohibited on Windows: '{relativePath}'.");
            }

            var stem = Path.GetFileNameWithoutExtension(segment);
            if (ReservedWindowsDeviceNames.Contains(segment) || ReservedWindowsDeviceNames.Contains(stem))
            {
                throw new PathSecurityException($"Windows reserved device name '{segment}' is prohibited: '{relativePath}'.");
            }
        }

        var normalizedRoot = NormalizeDirectoryPath(rootDirectory);
        var combined = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath));

        if (!IsPathUnderRoot(normalizedRoot, combined))
        {
            throw new PathSecurityException($"Resolved path escapes allowed root directory: '{relativePath}'.");
        }

        return combined;
    }

    /// <summary>
    /// Verifies that neither the target path nor any existing intermediate directory under
    /// <paramref name="rootDirectory"/> is a symlink, mount point, or NTFS junction.
    /// </summary>
    public static void EnsureNoReparsePointInPath(string rootDirectory, string candidatePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidatePath);

        var fullRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!IsPathUnderRoot(fullRoot, current) && !string.Equals(fullRoot, current, StringComparison.OrdinalIgnoreCase))
        {
            throw new PathSecurityException($"Path '{candidatePath}' is outside root '{rootDirectory}'.");
        }

        while (!string.IsNullOrWhiteSpace(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    throw new PathSecurityException($"Symlink or junction reparse point detected and blocked: '{current}'.");
                }
            }

            if (string.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }
    }

    public static bool IsPathUnderRoot(string rootDirectory, string candidatePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidatePath);

        var normalizedRoot = NormalizeDirectoryPath(rootDirectory);
        var fullCandidate = Path.GetFullPath(candidatePath);

        return fullCandidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDirectoryPath(string directoryPath)
    {
        var full = Path.GetFullPath(directoryPath);
        return full.EndsWith(Path.DirectorySeparatorChar)
            ? full
            : full + Path.DirectorySeparatorChar;
    }
}
