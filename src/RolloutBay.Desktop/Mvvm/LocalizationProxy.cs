using RolloutBay.Application.Localization;

namespace RolloutBay.Desktop.Mvvm;

/// <summary>
/// Observable WPF indexer proxy (<c>{Binding L[Key]}</c>) that refreshes every bound UI string
/// instantly whenever the operator switches between Turkish and English.
/// </summary>
public sealed class LocalizationProxy : ObservableObject
{
    private readonly LocalizationService _localization;

    public LocalizationProxy(LocalizationService localization)
    {
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
    }

    public string this[string key] => string.IsNullOrWhiteSpace(key) ? string.Empty : _localization.GetString(key);

    public void Refresh() => OnPropertyChanged("Item[]");
}
