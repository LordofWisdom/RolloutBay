using System.Globalization;
using System.Text;

namespace RolloutBay.Application.Localization;

/// <summary>Search as people type it: "insan" finds "İnsan Kaynakları", and "muhendis" finds "Mühendislik".</summary>
public static class SearchText
{
    public static bool Matches(string text, string query)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(query);
        return text.Contains(query, StringComparison.OrdinalIgnoreCase) || Fold(text).Contains(Fold(query), StringComparison.Ordinal);
    }

    /// <summary>Lower case without accents; the four Turkish forms of the letter i become one.</summary>
    public static string Fold(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var plain = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) plain.Append(c is 'ı' or 'I' ? 'i' : char.ToLowerInvariant(c));
        }

        return plain.ToString();
    }
}
