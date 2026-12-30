using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Mask;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.View;
using BetterGenshinImpact.View.Converters;
using BetterGenshinImpact.View.Mask;
using BetterGenshinImpact.ViewModel;
using BetterGenshinImpact.ViewModel.Pages;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Serilog.Sinks.RichTextBox.Abstraction;
using Xunit;

namespace BetterGenshinImpact.UnitTest.ServiceTests;

public class AssistantMaskWindowTests
{
    // 独立 testhost 运行，不注册系统热键，不读取实际用户配置，不操作游戏窗口。
    [IsolatedMaskFact]
    public void HiddenMainWindowStillAllowsLogHotkeyAndGameRestore()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { VerifyWindow(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "遮罩窗口验证超时");
        failure?.Throw();
    }

    private static void VerifyWindow()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
        app.Resources["BooleanToVisibilityRevertConverter"] = new BooleanToVisibilityRevertConverter();
        app.Resources["FgiIconFontFamily"] = new FontFamily("Segoe UI");
        app.Resources["DigitalThemeFontFamily"] = new FontFamily("Consolas");
        var config = new AllConfig();
        config.MaskWindowConfig.ShowLogBox = true;
        config.MaskWindowConfig.ShowStatus = true;
        var service = new Mock<IConfigService>();
        service.Setup(x => x.Get()).Returns(config);
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Static;
        var hidden = typeof(AssistantPresentation).GetField("_hidden", fields)!;
        var settings = typeof(ConfigService).GetProperty(nameof(ConfigService.Config))!;
        var oldConfig = settings.GetValue(null);
        var oldHidden = hidden.GetValue(null);
        MaskWindow? mask = null;
        // 用内存配置加载正式遮罩 XAML，只验证显示绑定，不启动地图和硬件采样服务。
        var host = new MaskWindowHost(() =>
        {
            var vm = new MaskWindowViewModel(service.Object, null!, null!, new MaskWindowDrawingBoard(),
                new MaskWindowMapState(), NullLogger<MaskWindowViewModel>.Instance);
            mask = new MaskWindow(vm, Mock.Of<IRichTextBox>(), NullLogger<MaskWindow>.Instance)
            {
                Left = -20000, Top = -20000, Width = 800, Height = 500, Topmost = false,
                DataContext = new { Config = config, IsClickThrough = true, MiniMapViewport = new Rect(), BigMapViewport = new Rect() }
            };
            return mask;
        }, service.Object, NullLogger<MaskWindowHost>.Instance);
        try
        {
            settings.SetValue(null, config);
            hidden.SetValue(null, true);
            // 只构建生产配置列表并调用其回调，不向系统注册键盘钩子。
            var keys = (HotKeyPageViewModel)RuntimeHelpers.GetUninitializedObject(typeof(HotKeyPageViewModel));
            keys.Config = config;
            keys.HotKeySettingModels = [];
            typeof(HotKeyPageViewModel).GetMethod("BuildHotKeySettingModelList", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(keys, null);
            var toggle = Assert.Single(HotKeyPageViewModel.GetAllNonDirectoryHotkey(keys.HotKeySettingModels),
                key => key.ConfigPropertyName == nameof(HotKeyConfig.LogBoxDisplayHotkey)).OnKeyPressAction!;
            var game = new Window { Left = -20000, Top = -20000, Width = 800, Height = 500, ShowActivated = false, ShowInTaskbar = false };
            app.MainWindow = game;
            game.Show();
            host.Attach(new WindowInteropHelper(game).Handle);
            void Check(bool windowVisible, bool panelsVisible)
            {
                app.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Assert.True(AssistantPresentation.Hidden);
                Assert.Equal(windowVisible, host.State.IsVisible);
                Assert.NotNull(mask);
                Assert.Equal(windowVisible, mask.IsVisible);
                foreach (var name in new[] { "LogTextBoxWrapper", "StatusWrapper" })
                    Assert.Equal(panelsVisible, Assert.IsAssignableFrom<FrameworkElement>(mask.FindName(name)).IsVisible);
            }
            Check(true, true);
            toggle(null, null!);
            Check(true, false);
            toggle(null, null!);
            Check(true, true);
            host.ReportGameWindow(new(true, false, true, true, default));
            Check(false, false);
            host.ReportGameWindow(new(true, true, false, true, default));
            Check(true, true);
            host.ReportGameWindow(new(false, false, false, false, default));
            Check(false, false);
            host.Detach();
            Check(false, false);
        }
        finally
        {
            hidden.SetValue(null, oldHidden);
            settings.SetValue(null, oldConfig);
            host.Close();
            app.Shutdown();
        }
    }

    public sealed class IsolatedMaskFactAttribute : FactAttribute
    {
        public IsolatedMaskFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("BGI_MASK_WPF_TEST") != "1"
                || Environment.GetEnvironmentVariable("BGI_UNIT_TEST_ISOLATED_INSTANCE") != "1")
                Skip = "需在独立宿主中设置 BGI_MASK_WPF_TEST=1 和 BGI_UNIT_TEST_ISOLATED_INSTANCE=1";
        }
    }
}
