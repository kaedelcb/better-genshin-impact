using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using BetterGenshinImpact.View;
using Vanara.PInvoke;
using Xunit;

namespace BetterGenshinImpact.UnitTest.ServiceTests;

public class AssistantWindowStartupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstLayoutIsCloakedUntilHiddenOrRequestedByUser(bool showDuringStartup)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { VerifyWindow(showDuringStartup); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "后台窗口初始化超时");
        failure?.Throw();
    }

    private static void VerifyWindow(bool showDuringStartup)
    {
        var window = new Window
        {
            Width = 480, Height = 320, Left = -20000, Top = -20000,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        try
        {
            var startup = new HiddenWindowStartup(window);
            var handle = new WindowInteropHelper(window);
            int Cloaked()
            {
                DwmApi.DwmGetWindowAttribute<DwmApi.DWM_CLOAKED>(handle.Handle, DwmApi.DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, out var flags).ThrowIfFailed();
                return (int)(flags & DwmApi.DWM_CLOAKED.DWM_CLOAKED_APP);
            }
            var cloakedAtSource = false;
            window.SourceInitialized += (_, _) => cloakedAtSource = Cloaked() != 0;
            var loaded = false;
            window.Loaded += (_, _) => loaded = true;
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Assert.True(cloakedAtSource);
            Assert.True(loaded);
            Assert.Equal(1, Cloaked());
            Assert.False(window.IsActive);
            Assert.False(window.ShowInTaskbar);
            if (!showDuringStartup) window.Hide();
            startup.Restore();
            Assert.Equal(0, Cloaked());
            Assert.Equal(showDuringStartup, window.IsVisible);
            Assert.True(window.ShowInTaskbar);
            Assert.True(window.IsHitTestVisible);
            Assert.Equal(1d, window.Opacity);
            if (!showDuringStartup) window.Show();
            Assert.True(window.IsVisible);
            Assert.Equal(0, Cloaked());
        }
        finally
        {
            window.Close();
            window.Dispatcher.InvokeShutdown();
        }
    }
}
