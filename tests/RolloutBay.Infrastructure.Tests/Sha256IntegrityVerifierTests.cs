using System.Text;
using RolloutBay.Infrastructure.Security;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class Sha256IntegrityVerifierTests
{
    [Fact]
    public async Task VerifySha256Async_ValidatesExactContentAndRejectsTampering()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"rolloutbay-hash-{Guid.NewGuid():N}.bin");

        try
        {
            await File.WriteAllTextAsync(tempFile, "RolloutBay Verified Payload", Encoding.UTF8);
            var verifier = new Sha256IntegrityVerifier();

            var hash = await verifier.ComputeSha256Async(tempFile);
            Assert.Equal(64, hash.Length);
            Assert.True(await verifier.VerifySha256Async(tempFile, hash));
            Assert.True(await verifier.VerifySha256Async(tempFile, hash.ToUpperInvariant()));
            Assert.False(await verifier.VerifySha256Async(tempFile, new string('0', 64)));
            Assert.False(await verifier.VerifySha256Async(tempFile, "not-a-valid-hex-hash"));

            // Simulate post-download tampering
            await File.AppendAllTextAsync(tempFile, "TAMPERED", Encoding.UTF8);
            Assert.False(await verifier.VerifySha256Async(tempFile, hash));
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }
}
