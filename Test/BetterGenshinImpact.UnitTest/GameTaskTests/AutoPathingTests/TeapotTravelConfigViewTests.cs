using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.View.Pages.View;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;
using Xunit.Abstractions;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

[Collection("GlobalUserRoot")]
public sealed class TeapotTravelConfigViewTests(ITestOutputHelper output)
{
    // 与现有要求独占 WPF Application 的 HomeTriggerStopTests 一样，使用新测试宿主。
    [IsolatedTeapotWpfFact]
    public void ActualViewKeepsBothRolesInlineAndReflowsCompleteGroups()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                try
                {
                    var theme = new ThemesDictionary { Theme = ApplicationTheme.Dark };
                    app.Resources.MergedDictionaries.Add(theme);
                    app.Resources.MergedDictionaries.Add(new ControlsDictionary());
                    app.Resources.MergedDictionaries.Add(new Wpf.Ui.Violeta.Markup.ControlsDictionary());
                    ApplicationThemeManager.Apply(ApplicationTheme.Dark);
                    app.Resources["TextThemeFontFamily"] = new FontFamily(new Uri("pack://application:,,,/BetterGI;component/"), "./Resources/Fonts/MiSans-Regular.ttf#MiSans");
                    app.Resources["ControlCornerRadius"] = new CornerRadius(6);
                    app.Resources[typeof(TextBox)] = new Style(typeof(TextBox), (Style)app.FindResource("DefaultTextBoxStyle"));
                    var config = new PathingPartyConfig
                    {
                        TeapotHurryOnAvatar = "瓦雷莎", TeapotRelayAvatar = "安娜丝塔夏",
                        TeapotVaresaDistance = 60, TeapotAnastasyaDistance = 30, TravelMode = "连续赶路"
                    };
                    var view = new TeapotTravelConfigView { DataContext = config, Width = 632, VerticalAlignment = VerticalAlignment.Top };
                    view.SetResourceReference(Control.BackgroundProperty, "ApplicationBackgroundBrush");
                    // 正式配置页使用垂直 StackPanel；不用窗口的最小高度强制拉伸待测控件。
                    var host = new StackPanel { Orientation = Orientation.Vertical };
                    host.Children.Add(view);
                    var window = new Window
                    {
                        Content = host, Width = 700, Height = 480,
                        WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
                        WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
                        FontSize = 14
                    };
                    window.SetResourceReference(Control.BackgroundProperty, "ApplicationBackgroundBrush");
                    window.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
                    window.Show();
                    try
                    {
                        T Find<T>(string name) where T : FrameworkElement => (T)view.FindName(name);
                        void Arrange(double width)
                        {
                            view.Width = width;
                            view.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                            window.UpdateLayout();
                        }
                        var toggle = Find<ToggleButton>("MoreSettings");
                        var primary = Find<ComboBox>("PrimaryRole");
                        var secondary = Find<ComboBox>("SecondaryRole");
                        var pd = Find<TextBox>("PrimaryDistance");
                        var sd = Find<TextBox>("SecondaryDistance");
                        var firstGroup = Find<StackPanel>("PrimaryGroup");
                        var secondGroup = Find<StackPanel>("SecondaryGroup");
                        var advanced = Find<StackPanel>("AdvancedSettings");
                        Arrange(632);
                        Assert.False(advanced.IsVisible);
                        Assert.Equal("60", pd.Text);
                        Assert.Equal("30", sd.Text);
                        double Y(FrameworkElement element) => element.TranslatePoint(new Point(), view).Y;
                        Assert.Equal(Y(firstGroup), Y(secondGroup), 1);
                        output.WriteLine($"632 DIP collapsed: {view.ActualHeight:F1}, desired {view.DesiredSize.Height:F1}");
                        Save(view, "teapot-travel-wpf-dark-collapsed.png");
                        Assert.InRange(view.ActualHeight, 64, 90);
                        toggle.IsChecked = true;
                        Arrange(632);
                        Assert.True(advanced.IsVisible);
                        var distances = new[] { "Mavuika", "Varesa", "Xilonen", "Anastasya" }
                            .Select(role => Find<TextBox>(role + "Distance")).ToArray();
                        var arrivals = new[] { "Mavuika", "Varesa", "Xilonen", "Anastasya" }
                            .Select(role => Find<TextBox>(role + "ArrivalDistance")).ToArray();
                        double X(FrameworkElement element) => element.TranslatePoint(new Point(), view).X;
                        Assert.All(distances.Concat(arrivals), field => Assert.True(field.IsVisible));
                        Assert.Equal(new[] { "45", "60", "45", "30" }, distances.Select(field => field.Text));
                        Assert.Equal(new[] { "8", "10", "6", "6" }, arrivals.Select(field => field.Text));
                        for (int i = 0; i < distances.Length; i++)
                        {
                            Assert.Equal(X(distances[0]), X(distances[i]), 1);
                            Assert.Equal(X(arrivals[0]), X(arrivals[i]), 1);
                            Assert.Equal(Y(distances[i]), Y(arrivals[i]), 1);
                            if (i > 0) Assert.True(Y(distances[i]) > Y(distances[i - 1]));
                        }
                        Assert.Equal(Y(distances[0]), Y(Find<WrapPanel>("MavuikaOptions")), 1);
                        Assert.Equal(Y(distances[3]), Y(Find<StackPanel>("AnastasyaOptions")), 1);
                        Assert.InRange(view.ActualHeight, 230, 320);
                        output.WriteLine($"632 DIP expanded: {view.ActualHeight:F1}");
                        Save(view, "teapot-travel-wpf-dark-expanded.png");
                        pd.Text = "65";
                        pd.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                        Assert.Equal(65, config.TeapotVaresaDistance);
                        Assert.Equal("65", distances[1].Text);
                        distances[3].Text = "25";
                        distances[3].GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                        Assert.Equal("25", sd.Text);
                        arrivals[1].Text = "15";
                        arrivals[1].GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                        Assert.Equal(15, config.TeapotVaresaArrivalDistance);
                        Assert.Equal(8, config.TeapotMavuikaArrivalDistance);
                        arrivals[1].Text = "0";
                        arrivals[1].GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                        Assert.True(Validation.GetHasError(arrivals[1]));
                        Assert.Equal(15, config.TeapotVaresaArrivalDistance);
                        arrivals[1].GetBindingExpression(TextBox.TextProperty)!.UpdateTarget();
                        pd.Text = "-1";
                        pd.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                        Assert.True(Validation.GetHasError(pd));
                        Assert.Equal(65, config.TeapotVaresaDistance);
                        pd.GetBindingExpression(TextBox.TextProperty)!.UpdateTarget();
                        primary.SelectedItem = "玛薇卡";
                        Arrange(632);
                        Assert.Equal("45", pd.Text);
                        Assert.Equal("安娜丝塔夏", config.TeapotRelayAvatar);
                        Assert.Equal("25", sd.Text);
                        Assert.DoesNotContain("玛薇卡", secondary.Items.Cast<string>());
                        Assert.True(Find<WrapPanel>("MavuikaOptions").IsVisible);
                        primary.SelectedItem = "自动";
                        Arrange(632);
                        Assert.False(pd.IsEnabled);
                        Assert.True(advanced.IsVisible);
                        Assert.True(Find<TextBox>("VaresaDistance").IsVisible);
                        primary.SelectedItem = "瓦雷莎";
                        Arrange(632);
                        Assert.Equal("65", pd.Text);
                        Assert.Equal("25", sd.Text);
                        foreach (var width in new[] { 480d, 375d, 320d })
                        {
                            Arrange(width);
                            Assert.True(Y(secondGroup) > Y(firstGroup));
                            foreach (var element in new FrameworkElement[] { toggle, Find<ComboBox>("TravelMode"), firstGroup, secondGroup, pd, sd,
                                         Find<WrapPanel>("MavuikaOptions"), Find<StackPanel>("AnastasyaOptions") }.Concat(distances).Concat(arrivals))
                            {
                                var left = element.TranslatePoint(new Point(), view).X;
                                Assert.True(left + element.ActualWidth <= width + 0.5, $"{element.Name} overflows {width}: {left + element.ActualWidth}");
                            }
                            output.WriteLine($"{width} DIP expanded: {view.ActualHeight:F1}");
                        }
                        Save(view, "teapot-travel-wpf-dark-narrow.png");
                        var dark = ((SolidColorBrush)window.Background).Color;
                        ApplicationThemeManager.Apply(ApplicationTheme.Light);
                        Arrange(632);
                        var light = ((SolidColorBrush)window.Background).Color;
                        Assert.True(dark.R < light.R && dark.G < light.G && dark.B < light.B);
                        Save(view, "teapot-travel-wpf-light-expanded.png");
                        primary.SelectedItem = "";
                        Arrange(632);
                        Assert.False(pd.IsEnabled);
                        Assert.False(sd.IsEnabled);
                        Assert.False(secondary.IsEnabled);
                        Assert.Equal(PathingPartyConfig.NoTeapotRelay, config.TeapotRelayAvatar);
                        Assert.All(distances.Concat(arrivals), field => Assert.True(field.IsVisible && field.IsEnabled));
                    }
                    finally { window.Close(); }
                }
                finally { app.Shutdown(); }
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)), "WPF layout check timed out");
        failure?.Throw();
    }

    private static void Save(FrameworkElement element, string name)
    {
        var directory = Environment.GetEnvironmentVariable("BGI_TEAPOT_UI_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
            context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.Fill }, null,
                new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        bitmap.Render(drawing);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, name));
        encoder.Save(stream);
    }
}

// WPF Application 在同一 AppDomain 中只能创建一次。默认测试集合不启动它；
// 以 BGI_TEAPOT_WPF_TEST=1 在单独的 testhost 中运行本真实窗口测试。
public sealed class IsolatedTeapotWpfFactAttribute : FactAttribute
{
    public IsolatedTeapotWpfFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("BGI_TEAPOT_WPF_TEST") != "1")
            Skip = "需要独立 WPF Application 测试宿主（BGI_TEAPOT_WPF_TEST=1）";
    }
}
