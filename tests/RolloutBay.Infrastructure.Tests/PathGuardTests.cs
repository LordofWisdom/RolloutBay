using RolloutBay.Infrastructure.Security;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class PathGuardTests
{
    [Fact]
    public void ResolveSafePath_AllowsValidNestedRelativePath()
    {
        var root = Path.Combine(Path.GetTempPath(), "RolloutBayTestRoot");
        var resolved = PathGuard.ResolveSafePath(root, @"Office Deployment Tool 2024\setup.exe");

        Assert.True(PathGuard.IsPathUnderRoot(root, resolved));
        Assert.EndsWith(@"Office Deployment Tool 2024\setup.exe", resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(@"..\outside.exe")]
    [InlineData(@"sub\..\..\Windows\System32\cmd.exe")]
    [InlineData(@"C:\Windows\System32\calc.exe")]
    [InlineData(@"\\malicious-host\share\payload.exe")]
    [InlineData(@"installer.exe:hiddenstream")]
    [InlineData("installer\0.exe")]
    public void ResolveSafePath_BlocksTraversalAndInjectionVectors(string maliciousRelativePath)
    {
        var root = Path.Combine(Path.GetTempPath(), "RolloutBayTestRoot");

        Assert.Throws<PathSecurityException>(() => PathGuard.ResolveSafePath(root, maliciousRelativePath));
    }
}
