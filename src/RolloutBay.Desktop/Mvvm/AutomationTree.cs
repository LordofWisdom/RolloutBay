using System.Windows;
using System.Windows.Automation.Peers;

namespace RolloutBay.Desktop.Mvvm;

/// <summary>
/// WPF remembers the children of an automation peer. When the same item is put into a list again, or a page is
/// shown again, the remembered children belong to elements that are gone, and a screen reader finds nothing.
/// </summary>
public static class AutomationTree
{
    /// <summary>Does nothing while no screen reader or test tool has asked for the tree.</summary>
    public static void Refresh(UIElement root)
    {
        if (UIElementAutomationPeer.FromElement(root) is { } peer) Refresh(peer);
    }

    private static void Refresh(AutomationPeer peer)
    {
        peer.ResetChildrenCache();
        foreach (var child in peer.GetChildren() ?? []) Refresh(child);
    }
}
