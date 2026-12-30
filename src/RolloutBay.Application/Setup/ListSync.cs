using System.Collections.ObjectModel;

namespace RolloutBay.Application.Setup;

/// <summary>Changes a shown list only where it differs, so that unchanged entries keep their place, focus and screen reader data.</summary>
public static class ListSync
{
    public static void Apply<T>(ObservableCollection<T> shown, IReadOnlyList<T> wanted) where T : class
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(wanted);

        for (var i = shown.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(shown[i])) shown.RemoveAt(i);
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            var at = shown.IndexOf(wanted[i]);
            if (at < 0) shown.Insert(i, wanted[i]);
            else if (at != i) shown.Move(at, i);
        }
    }
}
