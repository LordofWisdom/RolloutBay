using System.Text.RegularExpressions;
using RolloutBay.Domain.Models;

namespace RolloutBay.Domain.Services;

/// <summary>Decides what an update is about. It only states what a source says; without a source the answer is "unknown".</summary>
public static partial class UpdateAssessor
{
    /// <param name="vulnerabilities">Everything known about the product; null when the database does not cover it or was not available.</param>
    public static UpdateInsight Assess(AvailableUpdate update, ReleaseNotes notes, IReadOnlyList<KnownVulnerability>? vulnerabilities)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(notes);

        var isChecked = vulnerabilities is not null
            & SoftwareVersion.TryParse(update.InstalledVersion, out var installed)
            & SoftwareVersion.TryParse(update.NewVersion, out var next);
        var present = isChecked
            ? vulnerabilities!.Where(v => v.Affects(installed!)).OrderByDescending(v => v.IsExploited).ThenByDescending(v => v.Score).ToList()
            : [];
        var closed = present.Where(v => v.IsFixedBy(installed!, next!)).ToList();
        var notesNameSecurity = NamesSecurityFix(notes.Text);
        var importance = closed.Any(v => v.IsExploited) ? UpdateImportance.ExploitedSecurity
            : closed.Any(v => v.Severity == VulnerabilitySeverity.Critical) ? UpdateImportance.CriticalSecurity
            : closed.Count > 0 || notesNameSecurity ? UpdateImportance.Security
            : notes.Text.Length > 0 ? UpdateImportance.Improvement
            : UpdateImportance.Unknown;
        return new UpdateInsight(importance, closed, present.Except(closed).ToList(), notesNameSecurity, isChecked, notes);
    }

    /// <summary>Looks for a fix, not for the word: "add SECURITY.md" or "no security fixes" say nothing about a vulnerability.</summary>
    public static bool NamesSecurityFix(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            // Line by line: no sentence goes over a line, and long notes stay far away from the time limit.
            return text.Split('\n').Any(line => SecurityFix().IsMatch(line));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    [GeneratedRegex(
        @"\b(?:CVE-[0-9]{4}-[0-9]{4,}|GHSA(?:-[a-z0-9]{4}){3})\b|(?<!(?:\b(?:no(?! longer)|not|without)|n't)\b[^.,;\n]{0,80})(?:(?<!\b(?:windows|microsoft) )\b(?:security (?:fix(?:es)?|vulnerabilit(?:y|ies)|issues?|patch(?:es)?|updates?|hole|flaw)|vulnerabilit(?:y|ies) (?:(?:has|have) been )?(?:fixed|resolved|addressed))\b|\b(?:(?:fix|address|patch)(?:es|ed)?|(?:resolve|close)[sd]?)\b[^.\n]{0,60}\b(?:vulnerabilit(?:y|ies)(?! (?:report|scan|list|page|database|check))|remote code execution|arbitrary code|privilege escalation)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex SecurityFix();
}
