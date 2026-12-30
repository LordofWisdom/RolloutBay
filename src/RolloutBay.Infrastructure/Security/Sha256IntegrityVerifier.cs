using System.Security.Cryptography;
using RolloutBay.Domain.Abstractions;

namespace RolloutBay.Infrastructure.Security;

public sealed class Sha256IntegrityVerifier : IIntegrityVerifier
{
    private const int BufferSize = 81920;

    public async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("Target file for SHA-256 verification does not exist.", filePath);
        }

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var hashBytes = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hashBytes);
    }

    public async Task<bool> VerifySha256Async(
        string filePath,
        string expectedSha256Hex,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSha256Hex);

        var normalizedExpected = expectedSha256Hex.Trim();
        if (normalizedExpected.Length != 64)
        {
            return false;
        }

        byte[] expectedBytes;
        try
        {
            expectedBytes = Convert.FromHexString(normalizedExpected);
        }
        catch (FormatException)
        {
            return false;
        }

        var actualHex = await ComputeSha256Async(filePath, cancellationToken).ConfigureAwait(false);
        var actualBytes = Convert.FromHexString(actualHex);

        return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }
}
