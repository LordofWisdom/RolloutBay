using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using RolloutBay.Domain.Abstractions;

namespace RolloutBay.Infrastructure.Security;

/// <summary>
/// Manages an isolated, ACL-hardened staging directory for TOCTOU-resistant
/// verification and execution of installation binaries.
/// </summary>
public sealed class StagingManager : IStagingManager
{
    internal const string ElevatedDirectoryPrefix = "RolloutBay-Worker-";

    private const int BufferSize = 81920;
    private bool _disposed;

    public string SessionStagingDirectory { get; }

    public StagingManager(Guid sessionId, string? baseStagingRoot = null, bool enforceAdminOnlyAcl = true)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("SessionId must not be empty.", nameof(sessionId));
        }

        if (enforceAdminOnlyAcl && string.IsNullOrWhiteSpace(baseStagingRoot) && OperatingSystem.IsWindows())
        {
            SessionStagingDirectory = ProtectedFolders.CreateStaging();
            return;
        }

        var root = string.IsNullOrWhiteSpace(baseStagingRoot)
            // Only this user can write here; under ProgramData another standard user could own the parent folder first.
            ? Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "RolloutBay",
                "Staging")
            : Path.GetFullPath(baseStagingRoot);

        SessionStagingDirectory = Path.Combine(root, sessionId.ToString("N"));
        InitializeProtectedDirectory(root, SessionStagingDirectory, enforceAdminOnlyAcl);
    }

    public async Task<StagedFileResult> StageFileAsync(
        string sourceFilePath,
        string packageId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        var fullSource = Path.GetFullPath(sourceFilePath);
        if (!File.Exists(fullSource))
        {
            throw new FileNotFoundException("Source file to stage does not exist.", fullSource);
        }

        EnsureNotReparsePoint(fullSource);

        var sanitizedPackageId = SanitizeSegment(packageId);
        var fileName = Path.GetFileName(fullSource);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new PathSecurityException($"Invalid source file name: '{sourceFilePath}'.");
        }

        // Its own folder per file: installers load DLLs from their folder, so a rejected file must never lie next to one.
        var relativeTarget = Path.Combine(sanitizedPackageId, Guid.NewGuid().ToString("N")[..8], fileName);
        var finalPath = PathGuard.ResolveSafePath(SessionStagingDirectory, relativeTarget);
        var packageDir = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(packageDir);

        EnsureNotReparsePoint(SessionStagingDirectory);
        EnsureNotReparsePoint(packageDir);

        var partPath = finalPath + ".part";
        long totalBytes = 0;

        try
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var sourceStream = new FileStream(
                fullSource,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var targetStream = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var buffer = new byte[BufferSize];
                int bytesRead;
                while ((bytesRead = await sourceStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await targetStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                    sha256.AppendData(buffer, 0, bytesRead);
                    totalBytes += bytesRead;
                }

                await targetStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(partPath, finalPath, overwrite: true);
            var hashHex = Convert.ToHexStringLower(sha256.GetHashAndReset());

            return new StagedFileResult(finalPath, hashHex, totalBytes);
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }

    public void CleanupSession()
    {
        if (!Directory.Exists(SessionStagingDirectory))
        {
            return;
        }

        try
        {
            EnsureNotReparsePoint(SessionStagingDirectory);
            Directory.Delete(SessionStagingDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; files may still be briefly locked by antivirus or installer teardown.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CleanupSession();
        _disposed = true;
    }

    public static string CreateElevatedDirectoryName() =>
        ElevatedDirectoryPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Full control for SYSTEM and Administrators only; Administrators own the folder.</summary>
    public static DirectorySecurity CreateAdminOnlySecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.SetOwner(adminsSid);
        foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), adminsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        return security;
    }

    private static void InitializeProtectedDirectory(string root, string sessionDir, bool enforceAdminOnlyAcl)
    {
        Directory.CreateDirectory(root);
        EnsureNotReparsePoint(root);

        Directory.CreateDirectory(sessionDir);
        EnsureNotReparsePoint(sessionDir);

        if (!OperatingSystem.IsWindows() || !enforceAdminOnlyAcl)
        {
            return;
        }

        var dirInfo = new DirectoryInfo(sessionDir);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        security.AddAccessRule(new FileSystemAccessRule(
            systemSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        security.AddAccessRule(new FileSystemAccessRule(
            adminsSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        try
        {
            dirInfo.SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
            // When running non-elevated (e.g., unit tests or PerUser flow), fall back to current-user exclusive ACL.
            var userSecurity = new DirectorySecurity();
            userSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not null)
            {
                userSecurity.AddAccessRule(new FileSystemAccessRule(
                    identity.User,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            userSecurity.AddAccessRule(new FileSystemAccessRule(
                systemSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            dirInfo.SetAccessControl(userSecurity);
        }
    }

    private static void EnsureNotReparsePoint(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new PathSecurityException($"Reparse points, symlinks, and junctions are prohibited in staging paths: '{path}'.");
        }
    }

    private static string SanitizeSegment(string value)
    {
        var chars = value.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray();
        var sanitized = new string(chars);
        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
        {
            throw new PathSecurityException($"Invalid staging package segment: '{value}'.");
        }

        return sanitized;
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
