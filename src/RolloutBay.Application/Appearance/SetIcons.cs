using RolloutBay.Application.Localization;

namespace RolloutBay.Application.Appearance;

/// <param name="Words">Beginnings of words that suggest this icon, in lower case without accents.</param>
/// <param name="Shape">Path data on a 24 x 24 grid.</param>
public sealed record SetIcon(string Key, string NameTr, string NameEn, string Color, string Words, string Shape)
{
    public string Name(bool isTurkish) => isTurkish ? NameTr : NameEn;
}

public static partial class SetIcons
{
    /// <summary>A short word such as "it" must match completely, or it would be found in "italya".</summary>
    private const int MinPrefixLength = 4;

    /// <summary>Used in turn when the name says nothing, so that two unknown sets rarely look the same.</summary>
    private static readonly string[] Neutral = ["apps", "desktop", "company", "documents", "laptop", "star"];

    // Lazy: the order in which the fields of a class in two files are initialized is not defined.
    private static readonly Lazy<Dictionary<string, SetIcon>> Index = new(BuildIndex);

    private static Dictionary<string, SetIcon> ByKey => Index.Value;

    private static Dictionary<string, SetIcon> BuildIndex() => All.ToDictionary(i => i.Key, StringComparer.OrdinalIgnoreCase);

    public static bool IsKnown(string? key) => key is not null && ByKey.ContainsKey(key);

    /// <summary>The icon somebody chose, or else the one that fits the name, or else the category.</summary>
    public static SetIcon Resolve(string? chosenKey, string? name, string? category)
    {
        if (chosenKey is not null && ByKey.TryGetValue(chosenKey, out var chosen)) return chosen;
        if ((Suggest(name) ?? Suggest(category)) is { } suggested) return suggested;

        // string.GetHashCode differs from run to run; the picture of a set must not.
        var sum = Words(name).Aggregate(0, (total, word) => word.Aggregate(total, (t, c) => unchecked(t * 31 + c)));
        return ByKey[Neutral[(int)((uint)sum % Neutral.Length)]];
    }

    /// <summary>The first word of the text that means something decides: "Depo Ofisi" is a warehouse.</summary>
    private static SetIcon? Suggest(string? text)
    {
        foreach (var word in Words(text))
        {
            var match = All.FirstOrDefault(icon => icon.Words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(known =>
                known.Length < MinPrefixLength ? word == known : word.StartsWith(known, StringComparison.Ordinal)));
            if (match is not null) return match;
        }

        return null;
    }

    private static string[] Words(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return string.Concat(SearchText.Fold(text).Select(c => char.IsLetterOrDigit(c) ? c : ' ')).Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }
}
