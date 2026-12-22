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
        FontFamily = new FontFamily("HarmonyOS Sans SC, Microsoft YaHei");
        Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x19, 0x43));
        Foreground = new SolidColorBrush(Color.FromRgb(0xF4, 0xF2, 0xFA));
        var muted = new SolidColorBrush(Color.FromRgb(0xB8, 0xB1, 0xD4));
        var gold = new SolidColorBrush(Color.FromRgb(0xE8, 0xC9, 0x6D));
        MemberDialogTheme.Apply(this);
        QuickHoeingConfirmationWindow.FitToOwnerWorkArea(this);

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = "切换房间", FontSize = 15, FontWeight = FontWeights.SemiBold,
            Foreground = gold, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 16)
        });
        var identity = new StackPanel();
        identity.Children.Add(new TextBlock { Text = member, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Foreground, TextWrapping = TextWrapping.Wrap });
        identity.Children.Add(new TextBlock { Text = $"当前房间：{source}", FontSize = 12, Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        panel.Children.Add(new Border { Style = (Style)FindResource("MemberDialogCard"), Child = identity, Margin = new Thickness(0, 0, 0, 14) });
        var label = new Label { Content = "目标房间", FontSize = 12, Padding = new Thickness(0, 0, 0, 6), Target = rooms, Foreground = muted };
        AutomationProperties.SetLabeledBy(rooms, label);
        panel.Children.Add(label);
        rooms.DisplayMemberPath = nameof(Choice.Label);
        rooms.MinHeight = 30;
        rooms.IsEnabled = false;
        panel.Children.Add(rooms);
        var online = new CheckBox { Content = "切换后上线", FontSize = 13, IsChecked = false, Foreground = Foreground, Margin = new Thickness(0, 14, 0, 8) };
        var all = new CheckBox { Content = "同步给所有成员", FontSize = 13, IsChecked = false, Foreground = Foreground, Margin = new Thickness(0, 0, 0, 4),
            ToolTip = "切换这张卡片所在房间的全体成员" };
        panel.Children.Add(online);
        panel.Children.Add(all);
        var scope = new TextBlock { Foreground = muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(23, 0, 0, 0) };
        void UpdateScope() => scope.Text = all.IsChecked == true ? $"应用给「{source}」的所有成员" : $"仅应用给 {member}";
        all.Checked += (_, _) => UpdateScope();
        all.Unchecked += (_, _) => UpdateScope();
        UpdateScope();
        panel.Children.Add(scope);
        var status = new TextBlock { Text = "正在读取执行端的房间列表…", FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = muted };
        var statusScroll = new ScrollViewer { MaxHeight = 180, Margin = new Thickness(0, 10, 0, 12),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = status };
        panel.Children.Add(statusScroll);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var confirm = new Button { Content = "确认", IsDefault = true, IsEnabled = false, Width = 80, Height = 30,
            Style = (Style)FindResource("MemberDialogPrimaryButton") };
        var close = new Button { Content = "取消", Width = 80, Height = 30, Margin = new Thickness(0, 0, 10, 0) };
        close.Click += (_, _) => Close();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        buttons.Children.Add(close);
        buttons.Children.Add(confirm);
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
