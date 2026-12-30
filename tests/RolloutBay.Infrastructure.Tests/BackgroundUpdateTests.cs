using RolloutBay.Application.Localization;
using RolloutBay.Application.Updates;
using RolloutBay.Infrastructure.Execution;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class BackgroundUpdateTests
{
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public void ClosingWhileUpdating_IsAnnouncedAndNeverAsksToKeepTheWindowOpen(string culture)
    {
        var texts = Texts(culture);

        var (title, text) = texts.ContinuesInBackground();

        Assert.DoesNotContain("Updates.", title + text, StringComparison.Ordinal);
        Assert.InRange(title.Length, 5, 63); // Windows cuts longer titles.
        Assert.InRange(text.Length, 5, 255);
        Assert.DoesNotContain(culture == "tr-TR" ? "açık bırakın" : "Keep this window open", texts.Detail(UpdateStep.Updating), StringComparison.Ordinal);
    }

    [Fact]
    public void FinishedNotice_NamesWhatFailedBeforeWhatWorked()
    {
        var texts = Texts("en-US");

        Assert.Equal(("2 apps were updated", "A, B"), texts.Finished(["A", "B"], [], needsRestart: false));
        Assert.Equal("A. Restart the computer to finish.", texts.Finished(["A"], [], needsRestart: true).Text);

        var mixed = texts.Finished(["A"], ["C"], needsRestart: false);
        Assert.Equal("1 app was updated, 1 failed", mixed.Title);
        Assert.StartsWith("Not updated: C.", mixed.Text, StringComparison.Ordinal);

        Assert.Equal("No app could be updated", texts.Finished([], ["C", "D"], needsRestart: false).Title);
    }

    [Fact]
    public void SecondStart_ShowsTheRunningWindow()
    {
        var program = NewProgram();
        Assert.False(RunningInstance.TryShow(program));
        Assert.False(RunningInstance.Exists(program));

        var shown = 0;
        using (RunningInstance.Listen(program, () => ++shown > 0))
        {
            Assert.True(RunningInstance.Exists(program));
            Assert.False(RunningInstance.TryShow(@"C:\Other\RolloutBay.Desktop.exe"));
            Assert.True(RunningInstance.TryShow(program.ToUpperInvariant()));
            Assert.True(RunningInstance.TryShow(program));
        }

        Assert.Equal(2, shown);
        Assert.False(RunningInstance.TryShow(program));
    }

    /// <summary>A program that hangs, or another one that took the name, must not keep RolloutBay from starting.</summary>
    [Fact]
    public void SecondStart_DoesNotRelyOnAWindowThatDoesNotAnswer()
    {
        var program = NewProgram();
        using (RunningInstance.Listen(program, () => false)) Assert.False(RunningInstance.TryShow(program, TimeSpan.FromMilliseconds(300)));

        program = NewProgram();
        using (new Mutex(false, RunningInstance.NameFor(program)))
        {
            Assert.False(RunningInstance.TryShow(program));
            using var none = RunningInstance.Listen(program, () => true); // Does not throw.
        }
    }

    [Fact]
    public async Task StartsAtTheSameMoment_OpenOneWindow()
    {
        var program = NewProgram();
        using var first = RunningInstance.TryClaim(program);
        Assert.NotNull(first);
        Assert.Null(RunningInstance.TryClaim(program));

        // The other starts ask before the first one has a window; their question waits for it.
        var others = Enumerable.Range(0, 5).Select(_ => Task.Factory.StartNew(() => RunningInstance.TryShow(program, TimeSpan.FromSeconds(6)), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToList();
        await Task.Delay(200);
        using var window = RunningInstance.Listen(program, () => true);
        Assert.All(await Task.WhenAll(others), Assert.True);
    }

    /// <summary>For example a window that is just closing. An error there would end the program during an installation.</summary>
    [Fact]
    public void ErrorWhileShowingTheWindow_DoesNotEndTheProgram()
    {
        var program = NewProgram();
        using var window = RunningInstance.Listen(program, () => throw new InvalidOperationException("closing"));
        Assert.False(RunningInstance.TryShow(program, TimeSpan.FromMilliseconds(300)));
        Assert.True(RunningInstance.Exists(program));
    }

    private static string NewProgram() => $@"C:\Test\{Guid.NewGuid():N}\RolloutBay.Desktop.exe";

    private static UpdateTexts Texts(string culture)
    {
        var localization = new LocalizationService();
        localization.SetCulture(culture);
        return new UpdateTexts(localization);
    }
}
