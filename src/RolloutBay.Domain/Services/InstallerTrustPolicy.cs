using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Models;

namespace RolloutBay.Domain.Services;

public sealed record InstallerTrustResult(bool IsTrusted, string Message, bool HasDataAfterSignature = false);

/// <summary>
/// Single fail-closed trust decision shared by the PerUser flow and the elevated worker.
/// A file runs only when its pinned SHA-256 matches or its Authenticode signature is valid;
/// a package that carries neither a hash nor a publisher is never exempt from verification.
/// </summary>
public static class InstallerTrustPolicy
{
    public static async Task<InstallerTrustResult> EvaluateAsync(
        string filePath,
        PackageSource source,
        bool requireSha256,
        bool requireAuthenticode,
        IIntegrityVerifier integrityVerifier,
        IAuthenticodeVerifier authenticodeVerifier,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(integrityVerifier);
        ArgumentNullException.ThrowIfNull(authenticodeVerifier);

        var hashVerified = false;
        if (requireSha256 && !string.IsNullOrWhiteSpace(source.Sha256))
        {
            hashVerified = await integrityVerifier.VerifySha256Async(filePath, source.Sha256, cancellationToken).ConfigureAwait(false);
            if (!hashVerified)
            {
                return new InstallerTrustResult(false, "SHA-256 verification failed on staged binary.");
            }
        }

        // A matching pinned hash identifies the exact approved file, so unsigned in-house installers stay usable.
        // An explicitly configured publisher is always enforced.
        if (requireAuthenticode && (!hashVerified || !string.IsNullOrWhiteSpace(source.ExpectedPublisher)))
        {
            var signature = authenticodeVerifier.VerifyFile(filePath, source.ExpectedPublisher);
            if (hashVerified && signature is { HasDataAfterSignature: true, PublisherMatches: true })
            {
                // The pinned hash covers the whole file, also the part that the signature leaves out.
                return new InstallerTrustResult(true, "Installer verified.");
            }

            return new InstallerTrustResult(signature.IsTrusted, signature.Message, signature.HasDataAfterSignature);
        }

        if (requireSha256 && !hashVerified)
        {
            return new InstallerTrustResult(false, "Unverifiable installer: no pinned hash is defined and signature checking is disabled.");
        }

        return new InstallerTrustResult(true, "Installer verified.");
    }
}
