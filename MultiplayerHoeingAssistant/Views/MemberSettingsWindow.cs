using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MultiplayerHoeingAssistant.Views;

internal sealed class MemberSettingsWindow : Window
{
    internal AssistantRoomProfilesWindow? RoomEditor { get; private set; }

    internal MemberSettingsWindow(Window owner, string memberName, string roomName, bool canEdit, string? roomUnavailable,
        Func<CancellationToken, Task<AssistantRoomProfilesWindow>> prepareRoom)
    {
        Title = "成员与房间设置";
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 360;
        FontFamily = new FontFamily("HarmonyOS Sans SC, Microsoft YaHei");
        Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x19, 0x43));
        Foreground = new SolidColorBrush(Color.FromRgb(0xF4, 0xF2, 0xFA));
        var muted = new SolidColorBrush(Color.FromRgb(0xB8, 0xB1, 0xD4));
        MemberDialogTheme.Apply(this);
        CompositionUiTheme.ApplyEditor(this);
        QuickHoeingConfirmationWindow.FitToOwnerWorkArea(this);

        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = Title, FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xC9, 0x6D)), Margin = new Thickness(0, 0, 0, 16)
        });
        var identity = new StackPanel();
        identity.Children.Add(new TextBlock { Text = memberName, FontSize = 14, FontWeight = FontWeights.SemiBold,
            Foreground = Foreground, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = memberName });
        identity.Children.Add(new TextBlock { Text = $"所属房间：{roomName}", FontSize = 12, Foreground = muted,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = roomName, Margin = new Thickness(0, 4, 0, 0) });
        panel.Children.Add(new Border { Style = (Style)FindResource("MemberDialogCard"), Child = identity, Margin = new Thickness(0, 0, 0, 14) });

        var edit = new Button { Content = "远程编辑配置组", FontSize = 14, Height = 42, IsEnabled = canEdit,
            Style = (Style)FindResource("MemberDialogPrimaryButton") };
        var room = new Button { Content = "房间执行设置", FontSize = 14, Height = 42, IsEnabled = roomUnavailable == null,
            Margin = new Thickness(0, 8, 0, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, Width = 80, Height = 30,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var status = new TextBlock { Foreground = muted, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        void ShowStatus(string? text)
        {
            status.Text = text ?? "";
            status.Margin = new Thickness(0, string.IsNullOrEmpty(text) ? 0 : 10, 0, 0);
        }
        ShowStatus(roomUnavailable ?? (canEdit ? null : "当前成员无法远程编辑配置组，可查看房间执行设置。"));
        panel.Children.Add(edit);
        panel.Children.Add(room);
        panel.Children.Add(status);
        panel.Children.Add(cancel);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Loaded += (_, _) => (edit.IsEnabled ? edit : room.IsEnabled ? room : cancel).Focus();
        edit.Click += (_, _) => DialogResult = true;
        var loading = new CancellationTokenSource();
        Closed += (_, _) => { loading.Cancel(); loading.Dispose(); };
        room.Click += async (_, _) =>
        {
            if (!room.IsEnabled) return;
            var token = loading.Token;
            edit.IsEnabled = room.IsEnabled = false;
            ShowStatus("正在读取房间成员和设置…");
            try
            {
                var editor = await prepareRoom(token);
                if (token.IsCancellationRequested) return;
                RoomEditor = editor;
                DialogResult = true;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                ShowStatus(ex is InvalidOperationException ? ex.Message : "读取房间设置失败，请检查连接后重试。");
                edit.IsEnabled = canEdit;
                room.IsEnabled = true;
                room.Focus();
            }
            catch (Exception) when (token.IsCancellationRequested) { }
        };
    }
}
