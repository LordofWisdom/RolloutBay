using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace RolloutBay.Desktop.Mvvm;

/// <summary>
/// Makes a <see cref="Popup"/> behave like a menu: the first item gets the focus, Escape and a chosen command
/// close it, and the focus goes back to the button that opened it.
/// </summary>
public static class PopupMenu
{
    public static readonly DependencyProperty IsMenuProperty =
        DependencyProperty.RegisterAttached("IsMenu", typeof(bool), typeof(PopupMenu), new PropertyMetadata(false, OnIsMenuChanged));

    public static bool GetIsMenu(DependencyObject element) => (bool)element.GetValue(IsMenuProperty);

    public static void SetIsMenu(DependencyObject element, bool value) => element.SetValue(IsMenuProperty, value);

    private static void OnIsMenuChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Popup popup || e.NewValue is not true) return;
        popup.Opened += (_, _) => popup.Child?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        popup.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            Close(popup);
        };
        // Segments and lists inside the menu stay open; only a command button is a final choice.
        popup.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, args) =>
        {
            if (args.OriginalSource is Button) Close(popup);
        }));
    }

    private static void Close(Popup popup)
    {
        popup.SetCurrentValue(Popup.IsOpenProperty, false);
        popup.PlacementTarget?.Focus();
    }
}
