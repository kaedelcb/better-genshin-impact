using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MultiplayerHoeingAssistant.Views;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

[Collection("RegisterBankWpf")]
public sealed class RemoteConfigGroupSelectWindowTests
{
    [Fact]
    public async Task ScrollControlsAndBlankSpace_DoNotConfirm_OnlySelectedRowLeftDoubleClickDoes()
    {
        await WithDialog(Enumerable.Range(1, 30).Select(i => $"配置组{i:00}"), (dialog, list, scroll) =>
        {
            var bar = Assert.Single(Descendants(scroll).OfType<ScrollBar>());
            var arrows = Descendants(bar).OfType<RepeatButton>().ToList();
            Assert.Contains(arrows, button => button.Command == ScrollBar.LineUpCommand);
            Assert.Contains(arrows, button => button.Command == ScrollBar.LineDownCommand);
            foreach (var target in arrows.Cast<DependencyObject>().Append(bar)
                         .Concat(Descendants(bar).OfType<Thumb>()).Append(scroll).Append(list))
            {
                DoubleClick(list, target, MouseButton.Left);
                Assert.True(dialog.IsVisible);
                Assert.Null(dialog.DialogResult);
            }

            // 保留滚动条箭头的逐项滚动能力。
            ScrollBar.LineDownCommand.Execute(null, bar);
            Pump(dialog);
            Assert.Equal(1, scroll.VerticalOffset);
            ScrollBar.LineUpCommand.Execute(null, bar);
            Pump(dialog);
            Assert.Equal(0, scroll.VerticalOffset);

            var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(2));
            list.SelectedIndex = 2;
            var text = Assert.Single(Descendants(row).OfType<TextBlock>());
            DoubleClick(list, text, MouseButton.Right);
            Assert.Null(dialog.DialogResult);
            DoubleClick(list, text, MouseButton.Left);
            Assert.True(dialog.DialogResult);
            Assert.Equal("配置组03", dialog.SelectedGroup);
        }, expectedResult: true);
    }

    [Fact]
    public async Task Wheel_ScrollsOneItemPerNotch_AccumulatesPartialDeltas_AndKeepsSelection()
    {
        await WithDialog(Enumerable.Range(1, 30).Select(i => $"配置组{i:00}"), (dialog, list, scroll) =>
        {
            void Wheel(int delta)
            {
                var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                { RoutedEvent = UIElement.PreviewMouseWheelEvent };
                list.RaiseEvent(args);
                Assert.True(args.Handled);
                Pump(dialog);
            }

            Assert.True(scroll.ScrollableHeight > 0);
            Wheel(-120);
            Assert.Equal(1, scroll.VerticalOffset);
            Wheel(-60);
            Assert.Equal(1, scroll.VerticalOffset);
            Wheel(-60);
            Assert.Equal(2, scroll.VerticalOffset);
            Wheel(-240);
            Assert.Equal(4, scroll.VerticalOffset);
            Wheel(120);
            Assert.Equal(3, scroll.VerticalOffset);
            for (int i = 0; i < 8; i++) Wheel(-120);
            Assert.Equal(11, scroll.VerticalOffset);
            var middle = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(14));
            var top = middle.TranslatePoint(new Point(), list).Y;
            Assert.InRange(top, 0, list.ActualHeight - middle.ActualHeight);
            for (int i = 0; i < 30; i++) Wheel(-120);
            Assert.Equal(scroll.ScrollableHeight, scroll.VerticalOffset);
            Assert.Equal("配置组01", dialog.SelectedGroup);
            Assert.Null(dialog.DialogResult);
            ((Button)dialog.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }, expectedResult: false);
    }

    [Fact]
    public async Task Confirm_ReturnsSelectedGroup_AndEmptyListCannotConfirm()
    {
        await WithDialog(["配置组甲", "配置组乙"], (dialog, list, _) =>
        {
            list.SelectedIndex = 1;
            var ok = (Button)dialog.FindName("OkButton");
            Assert.True(ok.IsEnabled);
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("配置组乙", dialog.SelectedGroup);
        }, expectedResult: true);

        await WithDialog([], (dialog, _, _) =>
        {
            var ok = (Button)dialog.FindName("OkButton");
            Assert.False(ok.IsEnabled);
            Assert.Null(dialog.SelectedGroup);
            Assert.Null(dialog.DialogResult);
            ((Button)dialog.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }, expectedResult: false);
    }

    [Theory]
    [InlineData("配置组", false, "确定")]
    [InlineData("一条龙", true, "确定")]
    [InlineData("快捷键", false, "执行")]
    public async Task ExecutionPicker_UsesSharedTheme_AndRequiresExplicitConfirmation(string type, bool isCached, string confirmText)
    {
        await WithDialog(Enumerable.Range(1, 30).Select(i => $"任务{i:00}"), (dialog, list, scroll) =>
        {
            Assert.Equal($"选择{type}", dialog.Title);
            Assert.Equal(dialog.Title, ((TextBlock)dialog.FindName("HeadingText")).Text);
            Assert.Equal(Visibility.Collapsed, ((TextBlock)dialog.FindName("FooterHint")).Visibility);
            Assert.Equal(isCached, ((TextBlock)dialog.FindName("HintText")).Text.Contains("缓存"));
            Assert.Equal("任务01", dialog.SelectedGroup);
            var bar = Assert.Single(Descendants(scroll).OfType<ScrollBar>());
            ScrollBar.LineDownCommand.Execute(null, bar);
            Pump(dialog);
            Assert.Equal(1, scroll.VerticalOffset);
            list.SelectedIndex = 2;
            var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(2));
            DoubleClick(list, Assert.Single(Descendants(row).OfType<TextBlock>()), MouseButton.Left);
            Assert.Null(dialog.DialogResult);
            Assert.Equal("任务03", dialog.SelectedGroup);
            Assert.Equal(2, dialog.SelectedIndex);
            var ok = (Button)dialog.FindName("OkButton");
            Assert.Equal(confirmText, ok.Content);
            Assert.False(ok.IsDefault);
            Assert.Equal(Color.FromRgb(0xE8, 0xC9, 0x6D), Assert.IsType<SolidColorBrush>(ok.Background).Color);
            ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }, expectedResult: true, createDialog: groups => RemoteConfigGroupSelectWindow.CreateForExecution(groups, type, isCached, confirmText));
    }

    private static void DoubleClick(ListBox list, DependencyObject source, MouseButton button)
        => list.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button)
        { RoutedEvent = Control.MouseDoubleClickEvent, Source = source });

    private static void Pump(Window dialog)
    {
        dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        dialog.UpdateLayout();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static async Task WithDialog(IEnumerable<string> groups,
        Action<RemoteConfigGroupSelectWindow, ListBox, ScrollViewer> check, bool expectedResult,
        Func<IEnumerable<string>, RemoteConfigGroupSelectWindow>? createDialog = null)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var dialog = createDialog?.Invoke(groups) ?? new RemoteConfigGroupSelectWindow(groups, "测试成员");
                dialog.ShowActivated = false;
                Exception? failure = null;
                dialog.Loaded += (_, _) => dialog.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    try
                    {
                        dialog.UpdateLayout();
                        var list = (ListBox)dialog.FindName("GroupList");
                        var scroll = Assert.IsType<ScrollViewer>(list.Template.FindName("GroupScroll", list));
                        check(dialog, list, scroll);
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }));
                var result = dialog.ShowDialog();
                if (failure != null) throw failure;
                Assert.Equal(expectedResult, result);
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(thread.Join(TimeSpan.FromSeconds(3)));
    }
}
