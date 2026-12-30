using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Updates;

/// <summary>
/// Reads the table that <c>winget upgrade</c> prints; WinGet has no machine-readable form of it. The headings are translated,
/// so the columns are recognised by their position only.
/// </summary>
public static partial class WinGetUpgradeTable
{
    private const int IdColumn = 1;
    private const int VersionColumn = 2;
    private const int NewVersionColumn = 3;

    public static IReadOnlyList<AvailableUpdate> Parse(string output) => Read(output).Updates;

    /// <summary>"Unreadable" is how many more updates WinGet counts than were understood; they must not disappear silently.</summary>
    public static (IReadOnlyList<AvailableUpdate> Updates, int Unreadable) Read(string output)
    {
        ArgumentNullException.ThrowIfNull(output);

        // WinGet draws its progress over the same line, so only the text after the last carriage return is visible.
        var lines = output.Split('\n').Select(line => line.TrimEnd('\r')).Select(line => line[(line.LastIndexOf('\r') + 1)..]).ToList();
        var updates = new List<AvailableUpdate>();
        int[] columns = [];
        var isOnlyOnRequest = false;
        var rows = 0;
        var unreadable = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0 && lines[i].Length > 10 && lines[i].All(c => c == '-'))
            {
                columns = FindColumns(lines[i - 1]);
                rows = 0;
                // Only the second table follows a sentence: apps that need to be named for an update.
                isOnlyOnRequest = i > 1 && !string.IsNullOrWhiteSpace(lines[i - 2]) && lines[i - 2].Any(char.IsLetter);
                continue;
            }

            if (columns.Length <= NewVersionColumn)
            {
                continue;
            }

            if (ReadRow(ToCells(lines[i]), columns) is { } update)
            {
                rows++;
                var known = updates.FindIndex(u => string.Equals(u.Id, update.Id, StringComparison.OrdinalIgnoreCase));
                if (known < 0)
                {
                    updates.Add(update with { IsOnlyOnRequest = isOnlyOnRequest });
                }
                else
                {
                    updates[known] = updates[known] with { OtherNames = [.. updates[known].OtherNames, update.Name] };
                }
            }
            else if (!IsRow(ToCells(lines[i]), columns) && Count().Match(lines[i]) is { Success: true } count)
            {
                // The sentence below the table says how many rows it has.
                unreadable += Math.Max(0, int.Parse(count.Value, System.Globalization.CultureInfo.InvariantCulture) - rows);
                columns = [];
            }
        }

        return (updates, unreadable);
    }

    /// <summary>Text that runs across a column border is not a row of the table, for example the summary below it.</summary>
    private static bool IsRow(string cells, int[] columns) =>
        cells.Length > columns[NewVersionColumn] && columns.Skip(1).All(c => c > cells.Length || cells[c - 1] == ' ');

    private static AvailableUpdate? ReadRow(string cells, int[] columns)
    {
        if (!IsRow(cells, columns))
        {
            return null;
        }

        string Column(int index) => Cell(cells, columns, index);

        var id = Column(IdColumn);
        var newVersion = Column(NewVersionColumn);
        return UpdateInstruction.IsPackageId(id) && newVersion.Length > 0
            ? new AvailableUpdate(id, Column(0), Column(VersionColumn), newVersion)
            : null;
    }

    /// <summary>Empty when the line ends before this column.</summary>
    internal static string Cell(string cells, int[] columns, int index)
    {
        if (columns[index] >= cells.Length) return string.Empty;
        var end = index + 1 < columns.Length ? Math.Min(columns[index + 1], cells.Length) : cells.Length;
        return cells[columns[index]..end].Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[0-9]{1,4}(?= )")]
    private static partial System.Text.RegularExpressions.Regex Count();

    internal static int[] FindColumns(string header)
    {
        var cells = ToCells(header);
        return Enumerable.Range(0, cells.Length).Where(i => cells[i] != ' ' && (i == 0 || cells[i - 1] == ' ')).ToArray();
    }

    /// <summary>East Asian characters take two places on the screen, and WinGet aligns its columns to the screen.</summary>
    internal static string ToCells(string line)
    {
        var cells = new System.Text.StringBuilder(line.Length);
        foreach (var c in line)
        {
            cells.Append(c);
            if (c is >= '\u1100' and <= '\u115F' or >= '\u2E80' and <= '\uA4CF' or >= '\uAC00' and <= '\uD7A3' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFF60')
            {
                cells.Append('\0');
            }
        }

        return cells.ToString();
    }
}
