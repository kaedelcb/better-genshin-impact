using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Views;

internal sealed class MemberRoomSwitchWindow : Window
{
    private sealed record Choice(RoomSwitchCompletion Room, string Label)
    {
        // GoldComboBox 的收起状态直接显示 SelectionBoxItem 的文本。
        public override string ToString() => Label;
    }
    private readonly CancellationTokenSource _loading = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _submission;

    internal MemberRoomSwitchWindow(Window owner, string member, string source, ComboBox rooms,
        Func<CancellationToken, Task<MemberRoomSwitchReply>> load,
        Func<RoomSwitchCompletion, bool, bool, CancellationToken, Task<string[]>> submit)
    {
        Title = "切换房间";
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 410;
        Background = (Brush)owner.FindResource("Card");
        Foreground = (Brush)owner.FindResource("White");

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = $"成员：{member}\n当前房间：{source}", TextWrapping = TextWrapping.Wrap,
            FontSize = 13, Foreground = Foreground, Margin = new Thickness(0, 0, 0, 12)
        });
        var label = new Label { Content = "目标房间", Padding = new Thickness(0, 0, 0, 4), Target = rooms, Foreground = Foreground };
        AutomationProperties.SetLabeledBy(rooms, label);
        panel.Children.Add(label);
        rooms.DisplayMemberPath = nameof(Choice.Label);
        rooms.MinHeight = 30;
        rooms.IsEnabled = false;
        panel.Children.Add(rooms);
        var online = new CheckBox { Content = "切换后上线", IsChecked = false, Foreground = Foreground, Margin = new Thickness(0, 12, 0, 6) };
        var all = new CheckBox { Content = "同步给所有成员", IsChecked = false, Foreground = Foreground, Margin = new Thickness(0, 0, 0, 4),
            ToolTip = "切换这张卡片所在房间的全体成员" };
        panel.Children.Add(online);
        panel.Children.Add(all);
        var scope = new TextBlock { Foreground = (Brush)owner.FindResource("Dim"), TextWrapping = TextWrapping.Wrap };
        void UpdateScope() => scope.Text = all.IsChecked == true ? $"应用给「{source}」的所有成员" : $"仅应用给 {member}";
        all.Checked += (_, _) => UpdateScope();
        all.Unchecked += (_, _) => UpdateScope();
        UpdateScope();
        panel.Children.Add(scope);
        var status = new TextBlock { Text = "正在读取执行端的房间列表…", TextWrapping = TextWrapping.Wrap, Foreground = Foreground };
        var statusScroll = new ScrollViewer { MaxHeight = 180, Margin = new Thickness(0, 10, 0, 12),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = status };
        panel.Children.Add(statusScroll);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var confirm = new Button { Content = "确认", IsDefault = true, IsEnabled = false, MinWidth = 72,
            Style = (Style)owner.FindResource("BtnGold"), Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "取消", MinWidth = 72, Style = (Style)owner.FindResource("BtnGhost") };
        close.Click += (_, _) => Close();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        buttons.Children.Add(confirm);
        buttons.Children.Add(close);
        panel.Children.Add(buttons);
        Content = panel;

        rooms.SelectionChanged += (_, _) => confirm.IsEnabled = _submission is null && rooms.SelectedItem is Choice;
        confirm.Click += (_, _) =>
        {
            if (_submission is not null || rooms.SelectedItem is not Choice choice) return;
            confirm.IsEnabled = rooms.IsEnabled = online.IsEnabled = all.IsEnabled = false;
            close.Content = "关闭";
            status.Text = $"正在切换到「{choice.Room.TargetName}」，等待执行端回执…";
            _submission = SubmitAsync(choice.Room, online.IsChecked == true, all.IsChecked == true);
        };
        async Task SubmitAsync(RoomSwitchCompletion room, bool afterSwitch, bool everyMember)
        {
            try { status.Text = string.Join('\n', await submit(room, afterSwitch, everyMember, CancellationToken.None)); }
            catch (Exception) { status.Text = "未能确认切房结果，请查看执行端当前房间及上线状态"; }
        }

        Loaded += async (_, _) =>
        {
            var token = _loading.Token;
            try
            {
                var result = await load(token);
                if (token.IsCancellationRequested) return;
                if (result.Choices is not { Length: > 0 } choices)
                {
                    status.Text = result.Status == "ok" ? "执行端没有其他可切换的房间档案" : result.Message;
                    return;
                }
                rooms.ItemsSource = choices.Select(p => new Choice(p, $"{p.TargetName}（{p.TargetRoomCode}）"
                    + (choices.Count(other => other.TargetName == p.TargetName && other.TargetRoomCode == p.TargetRoomCode) > 1
                        ? $" · {p.TargetServerUrl}" : ""))).ToArray();
                rooms.IsEnabled = true;
                status.Text = "请选择目标房间";
                rooms.Focus();
            }
            catch (Exception) when (!token.IsCancellationRequested) { status.Text = "读取执行端房间失败，请核对连接后重新打开"; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        };
        Closed += (_, _) =>
        {
            _loading.Cancel();
            _loading.Dispose();
            _closed.TrySetResult();
        };
    }

    internal async Task ShowAsync()
    {
        Show();
        await _closed.Task;
        if (_submission is not null) await _submission;
    }
}
