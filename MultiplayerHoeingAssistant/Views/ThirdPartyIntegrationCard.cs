using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace MultiplayerHoeingAssistant.Views;

/// <summary>Shared summary and expandable settings layout for a local integration. The caller owns all operations.</summary>
internal sealed class ThirdPartyIntegrationCard : StackPanel
{
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ContentControl _details = new() { Visibility = Visibility.Collapsed, Focusable = false,
        HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly Button _settings = new() { Content = "展开设置", MinHeight = 28, Padding = new Thickness(10, 4, 10, 4) };
    private readonly Button _primary;
    private bool _hasPrimaryActionWhenExpanded;

    internal ThirdPartyIntegrationCard(string title, string description, Button primaryAction, Button cancel, UIElement details)
    {
        var heading = new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "GoldText");
        Children.Add(heading);
        var subtitle = new TextBlock { Text = description, FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "White");
        Children.Add(subtitle);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        _status.Margin = new Thickness(0, 6, 0, 12);
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Children.Add(_status);

        _primary = primaryAction;
        var actions = new WrapPanel();
        actions.Children.Add(_primary);
        _settings.SetResourceReference(StyleProperty, "BtnGhost");
        _settings.Margin = new Thickness(0, 0, 5, 5);
        _settings.Click += (_, _) => SetExpanded(!IsExpanded);
        actions.Children.Add(_settings);
        actions.Children.Add(cancel);
        Children.Add(actions);

        var section = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 12, 0, 0),
                                   Margin = new Thickness(0, 8, 0, 0), Child = details };
        section.SetResourceReference(Border.BorderBrushProperty, "CardEdge");
        _details.Content = section;
        Children.Add(_details);
        AutomationProperties.SetLabeledBy(_details, _settings);
        AutomationProperties.SetItemStatus(_settings, "已折叠");
    }

    internal bool IsExpanded => _details.Visibility == Visibility.Visible;

    internal void SetExpanded(bool expanded)
    {
        if (!expanded && _details.IsKeyboardFocusWithin) _settings.Focus();
        _details.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _settings.Content = expanded ? "收起设置" : "展开设置";
        AutomationProperties.SetItemStatus(_settings, expanded ? "已展开" : "已折叠");
        UpdatePrimaryVisibility();
    }

    internal void SetPrimaryAvailableInSettings(bool available)
    {
        _hasPrimaryActionWhenExpanded = available;
        UpdatePrimaryVisibility();
    }

    private void UpdatePrimaryVisibility() => _primary.Visibility = !IsExpanded || _hasPrimaryActionWhenExpanded
        ? Visibility.Visible : Visibility.Collapsed;

    internal void SetStatus(string text)
    {
        if (_status.Text == text) return;
        _status.Text = text;
        if (UIElementAutomationPeer.FromElement(_status) is { } peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
