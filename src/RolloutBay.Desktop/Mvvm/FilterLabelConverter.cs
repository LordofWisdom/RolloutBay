using System.Globalization;
using System.Windows.Data;
using RolloutBay.Application.Localization;

namespace RolloutBay.Desktop.Mvvm;

/// <summary>Shows a filter option in the interface language: option text, then whether the interface is Turkish.</summary>
public sealed class FilterLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [string text, bool isTurkish] ? FilterLabels.Display(text, isTurkish) : string.Empty;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
