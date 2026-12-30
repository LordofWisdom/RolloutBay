using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;

namespace RolloutBay.Infrastructure.Sources;

/// <summary>
/// Downloads next to the approved installer and replaces it only after the new file proved its origin,
/// so that a rejected update never costs the user the working file.
/// </summary>
public static class ApprovedInstallerDownload
{
    public static async Task<DownloadResult> DownloadAsync(
        ISecureHttpDownloader downloader,
        IAuthenticodeVerifier authenticode,
        Uri url,
        string targetPath,
        string? expectedSha256,
        string? expectedPublisher,
        bool requireSignature,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(downloader);
        ArgumentNullException.ThrowIfNull(authenticode);

        var targetDirectory = Path.GetDirectoryName(Path.GetFullPath(targetPath))!;
        var incomingDirectory = Path.Combine(targetDirectory, ".incoming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(incomingDirectory);
        try
        {
            var incomingPath = Path.Combine(incomingDirectory, Path.GetFileName(targetPath));
            var result = await downloader.DownloadAsync(url, incomingPath, expectedSha256, progress, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return result;
            }

            if (requireSignature)
            {
                var signature = await Task.Run(() => authenticode.VerifyFile(incomingPath, expectedPublisher), cancellationToken).ConfigureAwait(false);
                if (!signature.IsTrusted)
                {
                    return result with { Succeeded = false, TargetFilePath = null, ErrorCategory = ErrorCategory.IntegrityVerificationFailed, Message = signature.Message };
                }
            }

            File.Move(incomingPath, targetPath, overwrite: true);
            return result with { TargetFilePath = targetPath };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DownloadResult(false, null, null, 0, ErrorCategory.UnexpectedError, $"The downloaded file could not be saved: {ex.Message}");
        }
        finally
        {
            try
            {
                Directory.Delete(incomingDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup; antivirus may still hold the rejected file.
            }
        }
    }
}
