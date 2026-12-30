using System.Globalization;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Application.Setup;

public sealed record SetupTextFacts(
    string SetName,
    int ToInstall = 0,
    int Installed = 0,
    int Missing = 0,
    int Finished = 0,
    int Total = 0,
    string CurrentName = "",
    double? Fraction = null);

/// <summary>Every sentence of the setup screen, so that wording can be tested without a window.</summary>
public sealed class SetupTexts(ILocalizationService localization)
{
    public string Title(SetupStep step, SetupTextFacts facts) => step switch
    {
        SetupStep.Ready or SetupStep.NothingToInstall => facts.SetName,
        SetupStep.SomeFailed => Count("Setup.SomeFailed.Title", facts.Missing),
        _ => Text($"Setup.{step}.Title")
    };

    public string Detail(SetupStep step, SetupTextFacts facts) => step switch
    {
        SetupStep.Ready => Count("Setup.Ready.Detail", facts.ToInstall),
        SetupStep.Preparing when facts.CurrentName.Length > 0 => Format("Setup.Preparing.Current", facts.CurrentName),
        SetupStep.Installing => Format("Setup.Installing.Detail", facts.Finished, facts.Total),
        SetupStep.Done or SetupStep.RestartNeeded => Count($"Setup.{step}.Detail", facts.Installed),
        SetupStep.ApprovalDenied => Count("Setup.ApprovalDenied.Detail", facts.Missing),
        SetupStep.SomeFailed or SetupStep.Stopped => Format("Setup.Result.Detail", facts.Installed, facts.Missing),
        _ => Text($"Setup.{step}.Detail")
    };

    /// <summary>What the chosen source means for this setup; empty when nothing is left to install.</summary>
    public string Sources(int fromFolder, int fromInternet) => (fromFolder, fromInternet) switch
    {
        (0, 0) => string.Empty,
        (0, _) => Count("Setup.Source.Internet", fromInternet),
        (_, 0) => Count("Setup.Source.Folder", fromFolder),
        _ => Format("Setup.Source.Both", fromFolder, fromInternet)
    };

    public string Row(SetupRowState state, double? fraction = null) =>
        state == SetupRowState.Preparing && fraction is { } f
            ? Format("Setup.Row.Downloading", (int)Math.Floor(Math.Clamp(f, 0, 1) * 100))
            : Text($"Setup.Row.{state}");

    /// <summary>What a failed check means for the person in front of the computer; the technical message stays in the details.</summary>
    public string? Blocked(string checkName, string appName, bool driveNeedsConsent, double? lowSpaceGb = null) => checkName switch
    {
        "SourceAvailability" => Format("Setup.Blocked.NoFile", appName),
        "ElevatedWorker" => Text("Setup.Blocked.Incomplete"),
        "TargetDriveSafety" when driveNeedsConsent && lowSpaceGb is { } free => Format("Setup.Blocked.LowSpace", (int)Math.Floor(free), (int)DriveSafetyAssessment.RecommendedFreeGb),
        "TargetDriveSafety" => Text(driveNeedsConsent ? "Setup.Blocked.DriveConsent" : "Setup.Blocked.Drive"),
        "TargetDriveSpace" => Text("Setup.Blocked.Space"),
        "DependencyGraph" => Text("Setup.Blocked.Definition"),
        _ => null
    };

    /// <summary>What the person in front of the computer can do about a package that was not installed.</summary>
    public string Advice(InstallOutcome outcome) => SetupScreen.RowState(outcome) switch
    {
        SetupRowState.Interrupted => Text("Setup.Advice.Interrupted"),
        SetupRowState.NotInstalled when outcome.ErrorCategory == ErrorCategory.None => Text("Setup.Advice.NotStarted"),
        SetupRowState.WaitsForOther => Text("Setup.Advice.DependencyFailed"),
        SetupRowState.Incompatible => Text("Setup.Advice.IncompatibleEnvironment"),
        _ => Text(outcome.ErrorCategory switch
        {
            ErrorCategory.SourceNotFound when outcome.Message == InstallOutcome.WinGetMissingMessage => "Setup.Advice.WinGetMissing",
            ErrorCategory.SourceNotFound => "Setup.Advice.SourceNotFound",
            ErrorCategory.NetworkInterrupted => "Setup.Advice.NetworkInterrupted",
            ErrorCategory.ElevationDenied => "Setup.Advice.ElevationDenied",
            ErrorCategory.IntegrityVerificationFailed or ErrorCategory.SecurityPolicyViolation => "Setup.Advice.NotTrusted",
            ErrorCategory.IncompatibleEnvironment => "Setup.Advice.IncompatibleEnvironment",
            ErrorCategory.DependencyFailed => "Setup.Advice.DependencyFailed",
            ErrorCategory.Timeout => "Setup.Advice.Timeout",
            ErrorCategory.PostVerificationFailed => "Setup.Advice.PostVerificationFailed",
            ErrorCategory.UnexpectedError => "Setup.Advice.Unexpected",
            _ => "Setup.Advice.Other"
        })
    };

    public string Count(string key, int count) => Format(count == 1 ? key + ".One" : key, count);

    private string Text(string key) => localization.GetString(key);

    private string Format(string key, params object[] values) => string.Format(CultureInfo.InvariantCulture, Text(key), values);
}
