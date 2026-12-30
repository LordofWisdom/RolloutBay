using System.Text.RegularExpressions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Domain.Services;

/// <summary>
/// Which files a detection rule may look at. Only looking at a network path already sends the user's sign-in data to that
/// server, and an arbitrary variable in the path would send its value too.
/// </summary>
public static partial class FileDetectionTarget
{
    public static bool IsAllowed(string? target) =>
        target is not null && LocalPath().IsMatch(target) && !target.Split('\\').Contains("..");

    public static bool IsAllowed(DetectionRule? rule) => rule?.Type != DetectionType.FileVersion || IsAllowed(rule.Target);

    [GeneratedRegex(
        @"^([A-Z]:|%(ProgramFiles|ProgramFiles\(x86\)|ProgramW6432|ProgramData|SystemRoot|windir|LocalAppData|AppData)%)\\[^%:*?""<>|/\x00-\x1F]+\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LocalPath();
}
