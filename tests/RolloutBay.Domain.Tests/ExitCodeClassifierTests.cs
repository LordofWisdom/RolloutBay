using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using Xunit;

namespace RolloutBay.Domain.Tests;

public sealed class ExitCodeClassifierTests
{
    [Theory]
    [InlineData(0, ExitCodeOutcome.Success, ErrorCategory.None)]
    [InlineData(3010, ExitCodeOutcome.SuccessRebootRequired, ErrorCategory.None)]
    [InlineData(1641, ExitCodeOutcome.SuccessRebootRequired, ErrorCategory.None)]
    [InlineData(1618, ExitCodeOutcome.RetryableBusy, ErrorCategory.InstallerError)]
    [InlineData(1638, ExitCodeOutcome.AlreadyInstalled, ErrorCategory.AlreadyInstalled)]
    [InlineData(1602, ExitCodeOutcome.Cancelled, ErrorCategory.InstallerError)]
    [InlineData(1603, ExitCodeOutcome.Failure, ErrorCategory.InstallerError)]
    [InlineData(1625, ExitCodeOutcome.Failure, ErrorCategory.SecurityPolicyViolation)]
    public void Classify_MsiCodes_ReturnsExpectedOutcome(int exitCode, ExitCodeOutcome expectedOutcome, ErrorCategory expectedCategory)
    {
        var pkg = new PackageDefinition
        {
            Id = "test-msi",
            DisplayName = "Test MSI",
            InstallerType = InstallerType.Msi,
            SuccessExitCodes = [0],
            RebootRequiredExitCodes = [3010, 1641]
        };

        var result = ExitCodeClassifier.Classify(pkg, exitCode);

        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Equal(expectedCategory, result.ErrorCategory);
    }

    [Fact]
    public void Classify_NsisAbortCode_ReturnsCancelled()
    {
        var pkg = new PackageDefinition
        {
            Id = "vlc",
            DisplayName = "VLC",
            InstallerType = InstallerType.ExeNsis
        };

        var result = ExitCodeClassifier.Classify(pkg, 1);

        Assert.Equal(ExitCodeOutcome.Cancelled, result.Outcome);
    }

    [Fact]
    public void Classify_WixBurnAlreadyInstalledCode_ReturnsAlreadyInstalled()
    {
        var pkg = new PackageDefinition
        {
            Id = "vc-redist",
            DisplayName = "VC++",
            InstallerType = InstallerType.ExeWixBurn,
            SuccessExitCodes = [0]
        };

        var result = ExitCodeClassifier.Classify(pkg, 1638);

        Assert.Equal(ExitCodeOutcome.AlreadyInstalled, result.Outcome);
    }
}
