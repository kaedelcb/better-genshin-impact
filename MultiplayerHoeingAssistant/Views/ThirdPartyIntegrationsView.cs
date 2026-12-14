using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MultiplayerHoeingAssistant.Views;

/// <summary>One integration at a time, with the entire remaining area dedicated to its content.</summary>
public sealed class ThirdPartyIntegrationsView : UserControl
{
    private readonly SoulLinkWorkspacePanel _soulLink = new();
    private readonly Grid _content = new();
    private readonly StackPanel _navigation = new() { Visibility = Visibility.Collapsed, Width = 146, Margin = new Thickness(0, 0, 12, 0) };
    private readonly Dictionary<UIElement, Button> _entries = new();

    public ThirdPartyIntegrationsView()
    {
        var layout = new DockPanel();
        DockPanel.SetDock(_navigation, Dock.Left);
        AutomationProperties.SetName(_navigation, "三方接入列表");
        layout.Children.Add(_navigation);
        layout.Children.Add(_content);
        Content = layout;
        AddIntegration("SoulLink", _soulLink);
        Activate(_soulLink);
    }

    private void AddIntegration(string title, UIElement view)
    {
        // Register another assistant-side integration here; no change to the active view or host footprint is needed.
        var button = new Button { Content = title, MinHeight = 30, Margin = new Thickness(0, 0, 0, 6) };
        button.Click += (_, _) => Activate(view);
        view.Visibility = Visibility.Collapsed;
        _entries.Add(view, button);
        _navigation.Children.Add(button);
        _content.Children.Add(view);
        _navigation.Visibility = _entries.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Activate(UIElement target)
    {
        foreach (var (view, button) in _entries)
        {
            bool selected = view == target;
            view.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            button.SetResourceReference(StyleProperty, selected ? "BtnGold" : "BtnGhost");
            AutomationProperties.SetItemStatus(button, selected ? "当前接入" : "");
        }
    }

    internal async Task OpenSoulLinkAsync()
    {
        Activate(_soulLink);
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        await _soulLink.OpenFromShortcutAsync();
    }
}
