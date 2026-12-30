using System.Text.Json;
using RolloutBay.Domain.Enums;
using RolloutBay.Infrastructure.Diagnostics;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class StructuredLoggingAndRedactionTests
{
    [Theory]
    [InlineData("Connecting with password=SuperSecret123! to share", "SuperSecret123!")]
    [InlineData("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig", "eyJhbGciOiJIUzI1NiJ9")]
    [InlineData("Proxy https://admin:MyP@ssw0rd@proxy.corp.local:8080/pkg", "MyP@ssw0rd")]
    [InlineData("api_key: live_9988776655", "live_9988776655")]
    public void SecretRedactor_RemovesSensitiveValues(string input, string secretFragment)
    {
        var redacted = SecretRedactor.Redact(input);

        Assert.DoesNotContain(secretFragment, redacted, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JsonlStructuredLogger_WritesRedactedSessionJsonLines()
    {
        var tempLogsDir = Path.Combine(Path.GetTempPath(), $"rolloutbay-logs-{Guid.NewGuid():N}");
        var sessionId = Guid.NewGuid();

        try
        {
            string logFilePath;
            using (var logger = new JsonlStructuredLogger(tempLogsDir, sessionId))
            {
                logFilePath = logger.LogFilePath;
                logger.LogInfo("SourceSync", "Connected using password=TopSecretPassword99");
                logger.LogSecurity("IntegrityCheck", "Hash mismatch detected", ErrorCategory.IntegrityVerificationFailed, "7zip-x64");
            }

            var lines = await File.ReadAllLinesAsync(logFilePath);
            Assert.Equal(2, lines.Length);

            using var firstDoc = JsonDocument.Parse(lines[0]);
            Assert.Equal(sessionId.ToString(), firstDoc.RootElement.GetProperty("sessionId").GetString());
            Assert.DoesNotContain("TopSecretPassword99", lines[0], StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", lines[0], StringComparison.Ordinal);

            using var secondDoc = JsonDocument.Parse(lines[1]);
            Assert.Equal("Security", secondDoc.RootElement.GetProperty("severity").GetString());
            Assert.Equal("IntegrityVerificationFailed", secondDoc.RootElement.GetProperty("errorCategory").GetString());
            Assert.Equal("7zip-x64", secondDoc.RootElement.GetProperty("packageId").GetString());
        }
        finally
        {
            if (Directory.Exists(tempLogsDir))
            {
                Directory.Delete(tempLogsDir, recursive: true);
            }
        }
    }
}
