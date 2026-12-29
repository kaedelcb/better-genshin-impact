using System.Windows;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class RemoteMemberLogsWindow : Window
{
    private readonly LogBrowserViewModel _browser;

    public RemoteMemberLogsWindow(LogBrowserViewModel browser)
    {
        InitializeComponent();
        MemberDialogTheme.Apply(this);
        Helpers.DpiAwarenessController.Initialize(this);
        _browser = browser;
        // 复用页面状态；关闭窗口不取消列表、下载或当前协助房间。
        DataContext = browser;
        Loaded += async (_, _) => { browser.LogPanelOpen = true; await browser.RefreshBackupsAsync(); };
        Closed += (_, _) => browser.LogPanelOpen = false;
        RemoteMemberBox.DropDownOpened += async (_, _) => await browser.RefreshBackupsAsync();
    }

    private async void Backup_Click(object sender, RoutedEventArgs e) => await _browser.BackUpAsync(false);
    private async void Notify_Click(object sender, RoutedEventArgs e) => await _browser.BackUpAsync(true);

    private async void PackRooms_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var rooms = _browser.RoomChoices();
            if (rooms.Length == 0) { _browser.RemoteStatus = "请先配置本房间或连接协助房间"; return; }
            var dialog = new LogRoomPickerWindow { Owner = this, DataContext = rooms };
            dialog.Resources.MergedDictionaries.Add(Resources);
            if (dialog.ShowDialog() == true) await _browser.DownloadRoomsAsync(rooms.Where(r => r.Selected).ToArray());
        }
        catch (Exception ex) { _browser.RemoteStatus = "无法选择房间：" + ex.Message; }
    }

    private async void PackMembers_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _browser.RefreshBackupsAsync();
            var snapshot = _browser.BuildFullLogSnapshot();
            if (snapshot == null) return;
            var dialog = new MemberLogPackPickerWindow(snapshot.Members) { Owner = this };
            dialog.Resources.MergedDictionaries.Add(Resources);
            if (dialog.ShowDialog() == true)
                await _browser.DownloadFullMemberLogsAsync(snapshot,
                    snapshot.Members.Where(member => member.Selected).ToArray(), dialog.SelectedDate);
        }
        catch (Exception ex) { _browser.RemoteStatus = "无法选择成员：" + ex.Message; }
    }

    private void AssistLogRoom_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new RemoteLogRoomWindow(_browser) { Owner = this };
        dialog.Resources.MergedDictionaries.Add(Resources);
        dialog.ShowDialog();
    }
}
