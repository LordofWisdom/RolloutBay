using System.Diagnostics;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Infrastructure.Execution;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>NSIS uninstallers and bootstrappers exit at once and finish the work in a child process.</summary>
public sealed class ProcessJobRunnerHandOffTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rb-handoff-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task WaitsForTheChildThatFinishesTheWork()
    {
        var result = await new ProcessJobRunner().RunAsync(ParentThatHandsOffTo("Start-Sleep 3; Set-Content done.txt ok"));

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(Path.Combine(_dir, "done.txt")));
    }

    [Fact]
    public async Task ChildStillRunningAfterTheGracePeriod_IsLeftAlone()
    {
        var watch = Stopwatch.StartNew();
        await new ProcessJobRunner(TimeSpan.FromSeconds(1)).RunAsync(ParentThatHandsOffTo("Set-Content started.txt ok; Start-Sleep 8; Set-Content done.txt ok"));

        Assert.False(File.Exists(Path.Combine(_dir, "done.txt")));
        Assert.True(await AppearsAsync("done.txt", TimeSpan.FromSeconds(30)), $"Child was killed after {watch.Elapsed}.");
    }

    [Fact]
    public async Task CancellingDuringTheHandOff_StopsTheChild()
    {
        using var cts = new CancellationTokenSource();
        var run = new ProcessJobRunner().RunAsync(ParentThatHandsOffTo("Set-Content started.txt ok; Start-Sleep 5; Set-Content done.txt ok"), cts.Token);
        Assert.True(await AppearsAsync("started.txt", TimeSpan.FromSeconds(30)));

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(await AppearsAsync("done.txt", TimeSpan.FromSeconds(7)));
    }

    private ProcessExecutionRequest ParentThatHandsOffTo(string childScript)
    {
        File.WriteAllText(Path.Combine(_dir, "child.ps1"), childScript);
        return new ProcessExecutionRequest(
            "powershell.exe",
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", "Start-Process powershell.exe -WindowStyle Hidden -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File child.ps1'"],
            WorkingDirectory: _dir,
            TimeoutSeconds: 60);
    }

    private async Task<bool> AppearsAsync(string fileName, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (File.Exists(Path.Combine(_dir, fileName)))
            {
                return true;
            }

            await Task.Delay(100);
        }

        return false;
    }
}
