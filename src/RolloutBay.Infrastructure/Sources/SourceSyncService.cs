using System.Security.Cryptography;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Infrastructure.Security;

namespace RolloutBay.Infrastructure.Sources;

/// <summary>
/// Performs atomic, integrity-verified synchronization of installer files
/// from local disks, USB media, or NAS/UNC shares into local cache directories.
/// </summary>
public sealed class SourceSyncService : ISourceSyncService
{
    private const int BufferSize = 81920;
    private const long SafetyMarginBytes = 10L * 1024L * 1024L;

    private readonly IIntegrityVerifier _integrityVerifier;

    public SourceSyncService(IIntegrityVerifier? integrityVerifier = null)
    {
        _integrityVerifier = integrityVerifier ?? new Sha256IntegrityVerifier();
    }

    public async Task<SourceSyncResult> SyncFileAsync(
        string sourceFilePath,
        string destinationFilePath,
        string? expectedSha256Hex = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFilePath);

        if (!File.Exists(sourceFilePath))
        {
            return new SourceSyncResult(
                Succeeded: false,
                TargetFilePath: null,
                Sha256Hex: null,
                SkippedAlreadySynced: false,
                ErrorCategory: ErrorCategory.SourceNotFound,
                Message: $"Source file not found: '{sourceFilePath}'.");
        }

        try
        {
            var sourceAttributes = File.GetAttributes(sourceFilePath);
            if ((sourceAttributes & FileAttributes.ReparsePoint) != 0)
            {
                return new SourceSyncResult(
                    Succeeded: false,
                    TargetFilePath: null,
                    Sha256Hex: null,
                    SkippedAlreadySynced: false,
                    ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                    Message: $"Reparse points/symlinks are not allowed as sync sources: '{sourceFilePath}'.");
            }

            var fullDestination = Path.GetFullPath(destinationFilePath);
            var destinationDir = Path.GetDirectoryName(fullDestination);
            if (string.IsNullOrWhiteSpace(destinationDir))
            {
                return new SourceSyncResult(
                    Succeeded: false,
                    TargetFilePath: null,
                    Sha256Hex: null,
                    SkippedAlreadySynced: false,
                    ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                    Message: $"Invalid destination file path: '{destinationFilePath}'.");
            }

            Directory.CreateDirectory(destinationDir);

            // Check if destination already satisfies expected hash or matches source hash.
            if (File.Exists(fullDestination))
            {
                if (!string.IsNullOrWhiteSpace(expectedSha256Hex))
                {
                    var destMatchesExpected = await _integrityVerifier
                        .VerifySha256Async(fullDestination, expectedSha256Hex, cancellationToken)
                        .ConfigureAwait(false);

                    if (destMatchesExpected)
                    {
                        var normalizedExpected = expectedSha256Hex.Trim().ToLowerInvariant();
                        return new SourceSyncResult(
                            Succeeded: true,
                            TargetFilePath: fullDestination,
                            Sha256Hex: normalizedExpected,
                            SkippedAlreadySynced: true,
                            ErrorCategory: ErrorCategory.None,
                            Message: "Destination file already matches expected SHA-256; copy skipped.");
                    }
                }
                else
                {
                    var sourceHash = await _integrityVerifier.ComputeSha256Async(sourceFilePath, cancellationToken).ConfigureAwait(false);
                    var destHash = await _integrityVerifier.ComputeSha256Async(fullDestination, cancellationToken).ConfigureAwait(false);

                    if (ConstantTimeHexEquals(sourceHash, destHash))
                    {
                        return new SourceSyncResult(
                            Succeeded: true,
                            TargetFilePath: fullDestination,
                            Sha256Hex: destHash,
                            SkippedAlreadySynced: true,
                            ErrorCategory: ErrorCategory.None,
                            Message: "Destination file is already identical to source; copy skipped.");
                    }
                }
            }

            // Free disk space check on destination volume.
            var sourceInfo = new FileInfo(sourceFilePath);
            if (!HasSufficientDiskSpace(fullDestination, sourceInfo.Length))
            {
                return new SourceSyncResult(
                    Succeeded: false,
                    TargetFilePath: null,
                    Sha256Hex: null,
                    SkippedAlreadySynced: false,
                    ErrorCategory: ErrorCategory.IncompatibleEnvironment,
                    Message: $"Insufficient free disk space to sync '{sourceInfo.Name}' ({sourceInfo.Length} bytes).");
            }

            var partPath = fullDestination + ".part";
            try
            {
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                await using (var sourceStream = new FileStream(
                    sourceFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var partStream = new FileStream(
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
                        await partStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                        sha256.AppendData(buffer, 0, bytesRead);
                    }

                    await partStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                var computedHash = Convert.ToHexStringLower(sha256.GetHashAndReset());

                if (!string.IsNullOrWhiteSpace(expectedSha256Hex)
                    && !ConstantTimeHexEquals(computedHash, expectedSha256Hex))
                {
                    TryDeleteFile(partPath);
                    return new SourceSyncResult(
                        Succeeded: false,
                        TargetFilePath: null,
                        Sha256Hex: computedHash,
                        SkippedAlreadySynced: false,
                        ErrorCategory: ErrorCategory.IntegrityVerificationFailed,
                        Message: $"SHA-256 mismatch during sync of '{sourceInfo.Name}'.");
                }

                File.Move(partPath, fullDestination, overwrite: true);

                return new SourceSyncResult(
                    Succeeded: true,
                    TargetFilePath: fullDestination,
                    Sha256Hex: computedHash,
                    SkippedAlreadySynced: false,
                    ErrorCategory: ErrorCategory.None,
                    Message: $"Synchronized '{sourceInfo.Name}' atomically.");
            }
            catch
            {
                TryDeleteFile(partPath);
                throw;
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            return new SourceSyncResult(
                Succeeded: false,
                TargetFilePath: null,
                Sha256Hex: null,
                SkippedAlreadySynced: false,
                ErrorCategory: ErrorCategory.AccessDenied,
                Message: $"Access denied while syncing source file: {ex.Message}");
        }
        catch (IOException ex)
        {
            return new SourceSyncResult(
                Succeeded: false,
                TargetFilePath: null,
                Sha256Hex: null,
                SkippedAlreadySynced: false,
                ErrorCategory: ErrorCategory.NetworkInterrupted,
                Message: $"I/O or network interruption while syncing source file: {ex.Message}");
        }
    }

    private static bool HasSufficientDiskSpace(string destinationPath, long requiredBytes)
    {
        var root = Path.GetPathRoot(destinationPath);
        if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            var drive = new DriveInfo(root);
            return !drive.IsReady || drive.AvailableFreeSpace >= requiredBytes + SafetyMarginBytes;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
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
