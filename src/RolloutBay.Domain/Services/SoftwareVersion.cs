using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RolloutBay.Domain.Services;

/// <summary>A version made of numbers and dots, of any length: 159.0.8154.113 as well as 26.06.</summary>
public sealed partial class SoftwareVersion
{
    private readonly long[] _parts;

    private SoftwareVersion(long[] parts) => _parts = parts;

    /// <summary>
    /// Fails for everything that does not name exactly one version, such as "&lt; 1.95.0" or "2.0-beta1": a wrong comparison would
    /// become a wrong statement about security.
    /// </summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out SoftwareVersion? version)
    {
        version = null;
        if (text is null || Pattern().Match(text.Trim()) is not { Success: true } match)
        {
            return false;
        }

        var parts = new List<long>();
        foreach (var part in match.Groups[1].Value.Split('.'))
        {
            if (!long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return false;
            }

            parts.Add(number);
        }

        version = new SoftwareVersion([.. parts]);
        return true;
    }

    /// <summary>Missing parts count as zero, so 26.6 equals 26.6.0.</summary>
    public int CompareTo(SoftwareVersion other)
    {
        ArgumentNullException.ThrowIfNull(other);
        for (var i = 0; i < Math.Max(_parts.Length, other._parts.Length); i++)
        {
            var order = (i < _parts.Length ? _parts[i] : 0).CompareTo(i < other._parts.Length ? other._parts[i] : 0);
            if (order != 0)
            {
                return order;
            }
        }

        return 0;
    }

    // A short prefix as in "v1.2" or "ad 9.8.4"; Mozilla writes "153.9.0esr".
    [GeneratedRegex(@"\A(?:[a-z]{1,2} ?)?([0-9]{1,12}(?:\.[0-9]{1,12}){0,7})(?:esr)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
