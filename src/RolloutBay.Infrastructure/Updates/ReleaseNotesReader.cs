using System.ComponentModel;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Execution;

namespace RolloutBay.Infrastructure.Updates;

/// <summary>Reads what the publisher wrote about the newest version. WinGet asks the same server from which it also updates.</summary>
public sealed class ReleaseNotesReader(IProcessRunner processRunner, string wingetExecutable)
{
    private const int MaxCharacters = 12_000;

    // WinGet has no Turkish translation; these are all languages it has, taken from its resource files.
    private static readonly string[] NotesLabels =
        ["Release Notes:", "Versionshinweise:", "Notas de la versión:", "Notes de publication :", "Note sulla versione:", "リリース ノート:", "릴리스 정보:", "Notas de Versão", "Заметки о выпуске:", "发行说明:", "版本資訊："];

    private static readonly string[] AddressLabels =
        ["Release Notes Url:", "URL der Versionshinweise:", "Dirección URL de notas de la versión:", "URL des notes de publication :", "URL note sulla versione:", "リリース ノート URL:", "릴리스 정보 URL:", "URL de Notas de Versão:", "URL-адрес заметок о выпуске:", "发行说明 URL:", "版本資訊 Url："];

    private static readonly string[] TagLabels =
        ["Tags:", "Markierungen:", "Etiquetas:", "Mots-clés :", "Tag:", "タグ:", "태그:", "Marcas:", "Теги:", "标记：", "標記:"];

    public async Task<ReleaseNotes> ReadAsync(AvailableUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!UpdateInstruction.IsPackageId(update.Id))
        {
            return ReleaseNotes.None;
        }

        try
        {
            var run = await processRunner.RunAsync(
                new ProcessExecutionRequest(
                    wingetExecutable,
                    ["show", "--id", update.Id, "--exact", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"],
                    TimeoutSeconds: 30,
                    Utf8Output: true),
                cancellationToken).ConfigureAwait(false);
            return run.TimedOut || run.ExitCode != 0 ? ReleaseNotes.None : Parse(run.StandardOutput);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return ReleaseNotes.None;
        }
    }

    public static ReleaseNotes Parse(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var notes = new List<string>();
        var tags = new List<string>();
        string? address = null;
        List<string>? section = null;
        foreach (var line in output.Split('\n').Select(l => l.TrimEnd('\r')).Select(l => l[(l.LastIndexOf('\r') + 1)..].Replace('\u00A0', ' ')))
        {
            // The text of the publisher is indented, so it can never be mistaken for a label.
            if (line.StartsWith("  ", StringComparison.Ordinal) || line.Length == 0)
            {
                section?.Add(line.Length == 0 ? line : line[2..]);
                continue;
            }

            section = null;
            if (After(line, AddressLabels) is { } url)
            {
                address = url;
            }
            else if (After(line, NotesLabels) is { } first)
            {
                section = notes;
                if (first.Length > 0) notes.Add(first);
            }
            else if (After(line, TagLabels) is not null)
            {
                section = tags;
            }
        }

        var text = Clean(string.Join('\n', notes)).Trim();
        return new ReleaseNotes(
            text.Length > MaxCharacters ? text[..MaxCharacters].TrimEnd() + "…" : text,
            Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null,
            tags.Select(t => t.Trim()).Where(t => t.Length > 0).ToList());
    }

    private static string? After(string line, string[] labels) =>
        labels.FirstOrDefault(label => line.StartsWith(label, StringComparison.Ordinal)) is { } found ? line[found.Length..].Trim() : null;

    /// <summary>Foreign text for the screen: control characters and characters that turn the writing direction are left out.</summary>
    private static string Clean(string text) =>
        string.Concat(text.Where(c => c == '\n' || (!char.IsControl(c) && c is not (>= '\u202A' and <= '\u202E') and not (>= '\u2066' and <= '\u2069'))))
            .Replace("__KOMAC_HEADER__ ", string.Empty, StringComparison.Ordinal);
}
