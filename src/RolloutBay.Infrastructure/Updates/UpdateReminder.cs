using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Updates;

/// <summary>What the reminder of the user does. It has no administrator rights, so it can update only the apps of this user.</summary>
/// <remarks>The state folder keeps the last result, so that an update which changes nothing is not repeated every day.</remarks>
public static class UpdateReminder
{
    public static async Task<(IReadOnlyList<InstallOutcome> Installed, IReadOnlyList<AvailableUpdate> Open)> RunAsync(
        UpdateInstruction instruction,
        UpdateScanner scanner,
        WinGetUpdater updater,
        string? stateFolder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instruction);
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(updater);
        if (instruction.Mode == UpdateMode.Off)
        {
            return ([], []);
        }

        var scan = await scanner.ScanAsync(cancellationToken).ConfigureAwait(false);
        var previous = stateFolder is null ? null : AutomaticUpdateService.LoadReport(stateFolder);
        var now = DateTimeOffset.UtcNow;
        var seen = UpdateDelay.Remember(scan.Updates.Where(u => !instruction.Excludes(u.Id)), previous?.FirstSeen, now);
        var tried = new List<InstallOutcome>();
        var kept = new List<InstallOutcome>();
        var open = new List<AvailableUpdate>();
        foreach (var update in scan.Updates.Where(u => !u.IsOnlyOnRequest && !instruction.Excludes(u.Id)))
        {
            var isDue = UpdateDelay.IsDue(update, instruction.WaitDays, seen, now, instruction.Day is not null);
            if (instruction.Mode == UpdateMode.Automatic && update.IsPerUser)
            {
                if (AutomaticUpdateService.WasTriedInVain(previous, update))
                {
                    kept.Add(AutomaticUpdateService.Refusal(update, ErrorCategory.PostVerificationFailed, "The last run did not change the version."));
                    continue;
                }

                if (!isDue)
                {
                    continue;
                }

                tried.Add(await updater.UpdateAsync(update.Id, update.Name, update.NewVersion, cancellationToken).ConfigureAwait(false));
            }
            else if (instruction.Mode != UpdateMode.Automatic || isDue)
            {
                // An invitation to install a version by hand would defeat the wait.
                open.Add(update);
            }
        }

        var installed = await AutomaticUpdateService.ConfirmAsync(scanner, scan.Updates, tried, cancellationToken).ConfigureAwait(false);
        if (stateFolder is not null && instruction.Mode == UpdateMode.Automatic && scan.Succeeded)
        {
            AutomaticUpdateService.SaveReport(stateFolder, new AutomaticUpdateReport(DateTimeOffset.UtcNow, true, [.. installed, .. kept], UpdateDelay.WithoutTried(seen, [.. installed, .. kept])));
        }

        return (installed, open);
    }
}
