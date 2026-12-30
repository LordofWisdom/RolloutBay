using System.Globalization;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Application.Updates;

public enum UpdateStep
{
    NotChecked,
    Checking,
    UpToDate,
    Available,
    AllIgnored,
    Updating,
    ScanFailed,
    SourceNotTrusted,
    WinGetMissing
}

/// <summary>Every sentence about updates, so that wording can be tested without a window.</summary>
public sealed class UpdateTexts(ILocalizationService localization)
{
    public string Title(UpdateStep step, int count) => step == UpdateStep.Available
        ? Count("Updates.Available.Title", count)
        : Text($"Updates.{step}.Title");

    public string Detail(UpdateStep step) => Text($"Updates.{step}.Detail");

    public string Pill(int count) => Count("Updates.Pill", count);

    public string UpdateButton(int count) => Count("Updates.Action.Update", count);

    /// <summary>Why this update matters, in one or two sentences that only repeat what a source says.</summary>
    public string Why(UpdateInsight insight, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(insight);
        var sentences = new List<string>();
        if (insight.Fixed.Count > 0)
        {
            var bySeverity = insight.Fixed.GroupBy(v => v.Severity).OrderBy(g => g.Key).ToList();
            var severities = insight.Fixed.Count == 1 ? Severity(bySeverity[0].Key) : string.Join(", ", bySeverity.Select(g => $"{g.Count()} {Severity(g.Key)}"));
            sentences.Add(Format(insight.Fixed.Count == 1 ? "Updates.Why.Fixes.One" : "Updates.Why.Fixes", insight.Fixed.Count, severities));
            if (insight.Fixed.Max(v => v.Score) is > 0 and var highest) sentences.Add(Format(insight.Fixed.Count == 1 ? "Updates.Why.Score" : "Updates.Why.Highest", highest.ToString("0.0", culture)));
            if (insight.Fixed.Count(v => v.IsExploited) is > 0 and var exploited) sentences.Add(insight.Fixed.Count == 1 ? Text("Updates.Why.Exploited.Only") : Count("Updates.Why.Exploited", exploited));
        }
        else
        {
            sentences.Add(Text(insight.NotesNameSecurity ? "Updates.Why.NotesSecurity" : insight.Importance == UpdateImportance.Improvement ? "Updates.Why.Improvement" : "Updates.Why.Unknown"));
            if (insight is { IsDatabaseChecked: true, NotesNameSecurity: false, Unconfirmed.Count: 0 }) sentences.Add(Text("Updates.Why.NoneKnown"));
        }

        if (insight.Unconfirmed.Count > 0) sentences.Add(Count(insight.Fixed.Count > 0 ? "Updates.Why.UnconfirmedToo" : "Updates.Why.Unconfirmed", insight.Unconfirmed.Count));
        return string.Join(' ', sentences);
    }

    /// <summary>The closed vulnerabilities, most urgent first.</summary>
    public string FixedList(UpdateInsight insight, CultureInfo culture, int shown = 8)
    {
        ArgumentNullException.ThrowIfNull(insight);
        var lines = insight.Fixed.Take(shown).Select(v => v.Id
            + (v.Score > 0 ? $"  {v.Score.ToString("0.0", culture)} {Severity(v.Severity)}" : string.Empty)
            + (v.IsExploited ? $"  ({Text("Updates.What.Exploited")})" : string.Empty)).ToList();
        if (insight.Fixed.Count > shown) lines.Add(Format("Updates.What.More", insight.Fixed.Count - shown));
        return string.Join('\n', lines);
    }

    public string Group(UpdateImportance importance) => Text($"Updates.Group.{importance}");

    /// <summary>What puts an update into this group, and how soon to install it.</summary>
    public string Advice(UpdateImportance importance) => Text($"Updates.Advice.{importance}");

    public string SelectAll(int selected, int total) => Format("Updates.SelectAll", selected, total);

    /// <summary>What happened to one app, and what the person at the computer can do about it.</summary>
    public string Outcome(InstallOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return Text("Updates.Row." + outcome.Status switch
        {
            InstallStatus.Succeeded => "Done",
            InstallStatus.SucceededRebootRequired => "Restart",
            InstallStatus.SkippedAlreadyInstalled => "NotSuitable",
            InstallStatus.Cancelled => outcome.ErrorCategory == ErrorCategory.ElevationDenied ? "Denied" : "Stopped",
            _ => outcome.ErrorCategory switch
            {
                ErrorCategory.AppInUse => "InUse",
                ErrorCategory.NetworkInterrupted => "Network",
                ErrorCategory.IntegrityVerificationFailed => "NotTrusted",
                ErrorCategory.SecurityPolicyViolation => "NotProtected",
                ErrorCategory.Timeout => "Timeout",
                ErrorCategory.PostVerificationFailed => "Unchanged",
                _ => "Failed"
            }
        });
    }

    public string Schedule(UpdateInstruction instruction, DateTimeFormatInfo format)
    {
        ArgumentNullException.ThrowIfNull(instruction);
        ArgumentNullException.ThrowIfNull(format);
        if (instruction.Mode == UpdateMode.Off)
        {
            return Text("Updates.Schedule.Off");
        }

        var day = instruction.Day is { } d ? Format("Updates.Schedule.OnDay", format.GetDayName(d)) : Text("Updates.Schedule.EveryDay");
        var text = Format($"Updates.Schedule.{instruction.Mode}", day, $"{instruction.Hour:00}:00");
        return instruction is { Mode: UpdateMode.Automatic, WaitDays: > 0 }
            ? $"{text} {Format("Updates.Schedule.Waits", instruction.WaitDays)}"
            : text;
    }

    /// <summary>The Windows notification. Null when there is nothing worth interrupting for.</summary>
    public (string Title, string Text)? Notification(IReadOnlyList<InstallOutcome> installed, IReadOnlyList<AvailableUpdate> open)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(open);
        var done = installed.Where(o => o.VerificationPassed).Select(o => o.PackageName).ToList();
        if (open.Count > 0)
        {
            return (Count("Updates.Available.Title", open.Count), Format("Updates.Notice.Open", Names(open.Select(u => u.Name))));
        }

        return done.Count > 0 ? (Count("Updates.Notice.Done", done.Count), Names(done)) : null;
    }

    /// <summary>Shown when the window is closed while updates are running.</summary>
    public (string Title, string Text) ContinuesInBackground() => (Text("Updates.Background.Title"), Text("Updates.Background.Text"));

    /// <summary>The result of updates that ended without a window. What failed comes first: it is what needs attention.</summary>
    public (string Title, string Text) Finished(IReadOnlyList<string> done, IReadOnlyList<string> notDone, bool needsRestart)
    {
        ArgumentNullException.ThrowIfNull(done);
        ArgumentNullException.ThrowIfNull(notDone);
        var title = done.Count == 0 ? Text("Updates.Finished.None")
            : notDone.Count == 0 ? Count("Updates.Notice.Done", done.Count)
            : Format("Updates.Finished.Mixed", Count("Updates.Notice.Done", done.Count), notDone.Count);
        var text = notDone.Count > 0 ? Format("Updates.Finished.NotDone", Names(notDone)) : Names(done);
        return (title, needsRestart ? $"{text.TrimEnd('.')}. {Text("Updates.Finished.Restart")}" : text);
    }

    private string Severity(VulnerabilitySeverity severity) => Text($"Updates.Severity.{severity}");

    private string Names(IEnumerable<string> names)
    {
        var list = names.ToList();
        var shown = string.Join(", ", list.Take(3));
        return list.Count > 3 ? Format("Updates.Notice.More", shown, list.Count - 3) : shown;
    }

    private string Count(string key, int count) => Format(count == 1 ? key + ".One" : key, count);

    private string Text(string key) => localization.GetString(key);

    private string Format(string key, params object[] values) => string.Format(CultureInfo.InvariantCulture, Text(key), values);
}
