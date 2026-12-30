using System.ComponentModel;
using System.Globalization;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Updates;

/// <summary>The two entries in the Windows Task Scheduler: a reminder for the user, and the updates that run without anybody.</summary>
public static class UpdateTasks
{
    public const string AutomaticTaskName = "RolloutBay automatic updates";
    public const string ReminderArgument = "--check-updates";
    public const string AutomaticArgument = "--scheduled-update";

    private const string SystemSid = "S-1-5-18";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>One entry for each user, because a user may not change the entry of another one.</summary>
    public static string ReminderTaskName(string userSid) => $"RolloutBay update reminder {userSid}";

    /// <summary>With automatic updates it starts half an hour later, so WinGet does not run twice at the same time.</summary>
    public static string CreateReminderXml(string desktopPath, string userSid, UpdateInstruction instruction) =>
        CreateXml(desktopPath, ReminderArgument, instruction, instruction.Mode == UpdateMode.Automatic ? 30 : 0, "PT1H", new XElement(Ns + "Principal",
            new XAttribute("id", "Author"),
            new XElement(Ns + "UserId", userSid),
            new XElement(Ns + "LogonType", "InteractiveToken"),
            new XElement(Ns + "RunLevel", "LeastPrivilege")));

    public static string CreateAutomaticXml(string workerPath, UpdateInstruction instruction) =>
        CreateXml(workerPath, AutomaticArgument, instruction, 0, "PT6H", new XElement(Ns + "Principal",
            new XAttribute("id", "Author"),
            new XElement(Ns + "UserId", SystemSid),
            new XElement(Ns + "RunLevel", "HighestAvailable")));

    /// <summary>Creates or removes the reminder of the current user. Needs no administrator rights.</summary>
    public static async Task<bool> SetReminderAsync(IProcessRunner runner, string desktopPath, string workFolder, UpdateInstruction instruction)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!.Value;
        return instruction.Mode == UpdateMode.Off
            ? await DeleteAsync(runner, ReminderTaskName(sid)).ConfigureAwait(false)
            : await CreateAsync(runner, ReminderTaskName(sid), CreateReminderXml(desktopPath, sid, instruction), workFolder).ConfigureAwait(false);
    }

    /// <summary>
    /// Removing RolloutBay deletes the reminder but keeps the settings, so a new installation would show an instruction that
    /// does nothing. An existing entry is left alone, because the user may have changed it in the Task Scheduler.
    /// </summary>
    public static async Task<bool> RestoreReminderAsync(IProcessRunner runner, string desktopPath, string workFolder, UpdateInstruction instruction)
    {
        if (instruction.Mode == UpdateMode.Off) return true;
        using var identity = WindowsIdentity.GetCurrent();
        return await RunAsync(runner, "/Query", "/TN", ReminderTaskName(identity.User!.Value)).ConfigureAwait(false)
            || await SetReminderAsync(runner, desktopPath, workFolder, instruction).ConfigureAwait(false);
    }

    internal static async Task<bool> CreateAsync(IProcessRunner runner, string name, string xml, string workFolder)
    {
        Directory.CreateDirectory(workFolder);
        var file = Path.Combine(workFolder, $"task-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(file, xml, Encoding.Unicode).ConfigureAwait(false);
            return await RunAsync(runner, "/Create", "/TN", name, "/XML", file, "/F").ConfigureAwait(false);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>True when the entry does not exist afterwards.</summary>
    internal static async Task<bool> DeleteAsync(IProcessRunner runner, string name) =>
        !await RunAsync(runner, "/Query", "/TN", name).ConfigureAwait(false)
        || await RunAsync(runner, "/Delete", "/TN", name, "/F").ConfigureAwait(false);

    private static async Task<bool> RunAsync(IProcessRunner runner, params string[] arguments)
    {
        try
        {
            var schtasks = Path.Combine(System.Environment.SystemDirectory, "schtasks.exe");
            var run = await runner.RunAsync(new ProcessExecutionRequest(schtasks, arguments, TimeoutSeconds: 60)).ConfigureAwait(false);
            return run is { TimedOut: false, ExitCode: 0 };
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    private static string CreateXml(string program, string argument, UpdateInstruction instruction, int minute, string timeLimit, XElement principal)
    {
        var schedule = instruction.Day is { } day
            ? new XElement(Ns + "ScheduleByWeek", new XElement(Ns + "WeeksInterval", 1), new XElement(Ns + "DaysOfWeek", new XElement(Ns + day.ToString())))
            : new XElement(Ns + "ScheduleByDay", new XElement(Ns + "DaysInterval", 1));

        // The order of the elements is fixed by the schema of the Task Scheduler.
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" + new XElement(Ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(Ns + "RegistrationInfo", new XElement(Ns + "Author", "RolloutBay")),
            new XElement(Ns + "Triggers", new XElement(Ns + "CalendarTrigger",
                new XElement(Ns + "StartBoundary", string.Create(CultureInfo.InvariantCulture, $"2026-01-01T{instruction.Hour:00}:{minute:00}:00")),
                new XElement(Ns + "Enabled", true),
                schedule)),
            new XElement(Ns + "Principals", principal),
            new XElement(Ns + "Settings",
                new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(Ns + "DisallowStartIfOnBatteries", false),
                new XElement(Ns + "StopIfGoingOnBatteries", false),
                new XElement(Ns + "StartWhenAvailable", true),
                new XElement(Ns + "RunOnlyIfNetworkAvailable", true),
                new XElement(Ns + "ExecutionTimeLimit", timeLimit)),
            new XElement(Ns + "Actions",
                new XAttribute("Context", "Author"),
                new XElement(Ns + "Exec", new XElement(Ns + "Command", $"\"{program}\""), new XElement(Ns + "Arguments", argument))));
    }
}
