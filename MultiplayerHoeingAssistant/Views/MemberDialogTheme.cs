using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MultiplayerHoeingAssistant.Views;

internal static class MemberDialogTheme
{
    internal static void Apply(Window window)
    {
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/MultiplayerHoeingAssistant;component/Views/MemberDialogStyles.xaml")
        });
    }

    // 保留是/否确认及默认肯定按钮，使用助手弹窗的视觉样式。
    internal static MessageBoxResult ShowYesNo(Window? owner, string message, string title)
    {
        var window = new Window
        {
            Title = title, Width = 360, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Owner = owner, ResizeMode = ResizeMode.NoResize,
            FontFamily = new FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x19, 0x43))
        };
        Apply(window);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xC9, 0x6D)),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 16)
        });
        panel.Children.Add(new TextBlock
        {
            Text = message, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB1, 0xD4)),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0)
        };
        var yes = new Button
        {
            Content = new AccessText { Text = "是(_Y)" }, IsDefault = true, Width = 80, Height = 30,
            Style = (Style)window.FindResource("MemberDialogPrimaryButton")
        };
        var no = new Button { Content = new AccessText { Text = "否(_N)" }, Width = 80, Height = 30, Margin = new Thickness(0, 0, 10, 0) };
        yes.Click += (_, _) => window.DialogResult = true;
        no.Click += (_, _) => window.DialogResult = false;
        buttons.Children.Add(no);
        buttons.Children.Add(yes);
        panel.Children.Add(buttons);
        window.Content = panel;
        return window.ShowDialog() == true ? MessageBoxResult.Yes : MessageBoxResult.No;
    }
}
