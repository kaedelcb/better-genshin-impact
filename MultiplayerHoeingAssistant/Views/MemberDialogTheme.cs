using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MultiplayerHoeingAssistant.Views;

internal static class MemberDialogTheme
{
    internal static void Apply(Window window)
    {
        CompositionUiTheme.ApplyCaption(window);
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/MultiplayerHoeingAssistant;component/Views/MemberDialogStyles.xaml")
        });
    }

    // 限高时只压缩中间区域。列表沿用自身滚动，避免嵌套滚动条截走滚轮。
    internal static void SetContentWithFooter(Window window, FrameworkElement body, FrameworkElement footer, Panel? heading = null)
    {
        window.SourceInitialized += (_, _) =>
        {
            if (Helpers.DpiAwarenessController.GetLogicalWorkAreaRect(window, window.Owner) is not { } work) return;
            window.MaxHeight = Math.Min(window.MaxHeight, Math.Max(240, work.Height - 24));
            window.MinHeight = Math.Min(window.MinHeight, window.MaxHeight);
            window.MaxWidth = Math.Min(window.MaxWidth, Math.Max(280, work.Width - 24));
            window.MinWidth = Math.Min(window.MinWidth, window.MaxWidth);
        };
        var layout = new Grid { Margin = new Thickness(20) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        if (heading != null) layout.Children.Add(Scrollable(heading, 108));
        var center = body is ListBox ? body : Scrollable(body, double.PositiveInfinity);
        Grid.SetRow(center, 1);
        layout.Children.Add(center);
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);
        window.Content = layout;

        static ScrollViewer Scrollable(FrameworkElement content, double limit)
        {
            var viewer = new ScrollViewer
            {
                Content = content, MaxHeight = limit, IsTabStop = false,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            viewer.ScrollChanged += (_, _) => viewer.IsTabStop = viewer.ScrollableHeight > 0;
            return viewer;
        }
    }

    // 保留各调用方原来的默认是/否选择，使用助手弹窗的视觉样式。
    internal static MessageBoxResult ShowYesNo(Window? owner, string message, string title, bool defaultYes = true, double width = 360)
    {
        var window = new Window
        {
            Title = title, Width = width, SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Max(240, SystemParameters.WorkArea.Height - 48),
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Owner = owner, ResizeMode = ResizeMode.NoResize,
            FontFamily = new FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x19, 0x43))
        };
        Apply(window);
        QuickHoeingConfirmationWindow.FitToOwnerWorkArea(window);
        var panel = new Grid { Margin = new Thickness(20) };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.Children.Add(new TextBlock
        {
            Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xC9, 0x6D)),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 16)
        });
        var body = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new TextBlock
            {
                Text = message, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB1, 0xD4)),
                HorizontalAlignment = HorizontalAlignment.Center
            }
        };
        Grid.SetRow(body, 1);
        panel.Children.Add(body);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0)
        };
        var yes = new Button
        {
            Content = new AccessText { Text = "是(_Y)" }, IsDefault = defaultYes, Width = 80, Height = 30,
            Style = (Style)window.FindResource("MemberDialogPrimaryButton")
        };
        var no = new Button { Content = new AccessText { Text = "否(_N)" }, IsDefault = !defaultYes, Width = 80, Height = 30, Margin = new Thickness(0, 0, 10, 0) };
        window.Loaded += (_, _) => (defaultYes ? yes : no).Focus();
        yes.Click += (_, _) => window.DialogResult = true;
        no.Click += (_, _) => window.DialogResult = false;
        buttons.Children.Add(no);
        buttons.Children.Add(yes);
        Grid.SetRow(buttons, 2);
        panel.Children.Add(buttons);
        window.Content = panel;
        return window.ShowDialog() == true ? MessageBoxResult.Yes : MessageBoxResult.No;
    }

    // 自定义按钮文案的确认弹窗（如清理确认），视觉沿用 ShowYesNo。
    internal static bool ShowConfirm(Window? owner, string title, string message, string confirmText, string cancelText = "取消", double width = 400)
    {
        var window = new Window
        {
            Title = title, Width = width, SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Max(240, SystemParameters.WorkArea.Height - 48),
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Owner = owner, ResizeMode = ResizeMode.NoResize,
            FontFamily = new FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x19, 0x43))
        };
        Apply(window);
        QuickHoeingConfirmationWindow.FitToOwnerWorkArea(window);
        var panel = new Grid { Margin = new Thickness(20) };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.Children.Add(new TextBlock
        {
            Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xC9, 0x6D)),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 16)
        });
        var body = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new TextBlock
            {
                Text = message, FontSize = 12, TextWrapping = TextWrapping.Wrap, LineHeight = 20,
                Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB1, 0xD4)),
                HorizontalAlignment = HorizontalAlignment.Center
            }
        };
        Grid.SetRow(body, 1);
        panel.Children.Add(body);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0)
        };
        var confirm = new Button
        {
            Content = confirmText, IsDefault = true, MinWidth = 80, Height = 30,
            Style = (Style)window.FindResource("MemberDialogPrimaryButton")
        };
        var cancel = new Button { Content = cancelText, IsCancel = true, MinWidth = 80, Height = 30, Margin = new Thickness(0, 0, 10, 0) };
        window.Loaded += (_, _) => confirm.Focus();
        confirm.Click += (_, _) => window.DialogResult = true;
        cancel.Click += (_, _) => window.DialogResult = false;
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        Grid.SetRow(buttons, 2);
        panel.Children.Add(buttons);
        window.Content = panel;
        return window.ShowDialog() == true;
    }
}
