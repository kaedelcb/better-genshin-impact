using System.Windows;
using System.Windows.Controls;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

public partial class AssistantRoomProfilesWindow
{
    internal Func<ChuanSanPoolRequest, CancellationToken, Task<ChuanSanPoolReply>>? PoolExchange { get; set; }
    private CancellationTokenSource? _poolRead;
    private bool _poolBusy;
    private string? _poolRevision;

    private void ShowPoolStatus(string message, bool warning = false)
    {
        ChuanSanPoolStatus.SetResourceReference(TextBlock.ForegroundProperty, warning ? "RoomWarning" : "RoomMuted");
        ChuanSanPoolStatus.Text = message;
    }

    private void ClearChuanSanPool()
    {
        _poolRead?.Cancel();
        _poolRead = null;
        _poolRevision = null;
        ChuanSanImport.Clear();
        ChuanSanAccounts.ItemsSource = null;
        ChuanSanEnvironment.ItemsSource = null;
        ShowPoolStatus("");
    }

    private void LoadChuanSanPool(OwnedAssistantRoom room)
    {
        if (room.ChuanSanSettings == null) return;
        var choices = new List<OwnedAssistantRoomMember> { new("", "自动分配") };
        choices.AddRange((room.Members ?? []).Where(m => !room.ChuanSanSettings.MainUids.Contains(m.Uid))
            .Select(m => new OwnedAssistantRoomMember(m.Uid, string.IsNullOrEmpty(m.Name) ? m.Uid : m.Name + " · " + m.Uid)));
        ChuanSanEnvironment.ItemsSource = choices;
        ChuanSanEnvironment.SelectedIndex = 0;
        ShowPoolStatus("请点击刷新账号读取本房账号池。");
        if (PoolExchange != null) _ = ExchangeChuanSanPoolAsync();
    }

    internal static ChuanSanAccount[] ParseChuanSanImport(string text, string? environment)
    {
        var result = new List<ChuanSanAccount>();
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var sep = line.IndexOf("----", StringComparison.Ordinal);
            if (sep <= 0 || sep + 4 >= line.Length || string.IsNullOrWhiteSpace(line[..sep]))
                throw new InvalidOperationException($"第 {result.Count + 1} 项格式不正确，请使用账号----密码。");
            var login = line[..sep].Trim();
            if (result.Any(a => a.Login == login)) throw new InvalidOperationException($"第 {result.Count + 1} 项账号重复。");
            var input = line[(sep + 4)..];
            var marker = input.IndexOf('\t');
            var password = marker < 0 ? input : input[..marker];
            var nickname = marker < 0 ? null : input[(marker + 1)..].Trim();
            if (string.IsNullOrEmpty(password)) throw new InvalidOperationException($"第 {result.Count + 1} 项缺少密码。");
            result.Add(new(login, password, environment, string.IsNullOrEmpty(nickname) ? null : nickname));
        }
        if (result.Count == 0) throw new InvalidOperationException("请先粘贴小号账号和密码。");
        return result.ToArray();
    }

    private string? PoolEnvironment => ChuanSanEnvironment.SelectedValue is string { Length: > 0 } uid ? uid : null;
    private async void ImportChuanSanClick(object sender, RoutedEventArgs e)
    {
        try { await ExchangeChuanSanPoolAsync(import: ParseChuanSanImport(ChuanSanImport.Text, PoolEnvironment)); }
        catch (InvalidOperationException ex) { ShowPoolStatus(ex.Message, warning: true); }
    }

    private async void RefreshChuanSanClick(object sender, RoutedEventArgs e) => await ExchangeChuanSanPoolAsync();
    private async void BindChuanSanClick(object sender, RoutedEventArgs e) => await ChangeSelectedAccountsAsync(remove: false);
    private async void RemoveChuanSanClick(object sender, RoutedEventArgs e) => await ChangeSelectedAccountsAsync(remove: true);

    private async Task ChangeSelectedAccountsAsync(bool remove)
    {
        var ids = ChuanSanAccounts.SelectedItems.OfType<ChuanSanAccountView>().Select(a => a.Id).ToArray();
        if (ids.Length == 0) { ShowPoolStatus("请先选择要操作的小号。", warning: true); return; }
        if (remove && MessageBox.Show(this, $"从本房账号池移除选中的 {ids.Length} 个小号？", "移除小号",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ExchangeChuanSanPoolAsync(remove: remove ? ids : null, bind: remove ? null : ids);
    }

    private async Task ExchangeChuanSanPoolAsync(ChuanSanAccount[]? import = null, string[]? remove = null, string[]? bind = null)
    {
        if (_poolBusy || _saving || _memberRoom is not { ChuanSanSettings: not null } room || PoolExchange == null
            || !_remoteChuanSan && (_monitorOnly || _savedTarget == null || CurrentNicknameTarget() != _savedTarget)) return;
        var write = import != null || remove != null || bind != null;
        if (write && _poolRevision == null) { ShowPoolStatus("请先刷新账号池。", warning: true); return; }
        using var query = new CancellationTokenSource();
        _poolRead?.Cancel();
        _poolRead = query;
        _poolBusy = write;
        ChuanSanPoolPanel.IsEnabled = false;
        ShowPoolStatus(write ? "正在保存账号池…" : "正在读取账号池…");
        try
        {
            var request = new ChuanSanPoolRequest(room.RoomCode, _selfUid, _remoteChuanSan ? "" : _savedTarget!.Password,
                import, remove, _poolRevision, bind, PoolEnvironment);
            var reply = await PoolExchange(request, query.Token);
            if (query != _poolRead || _memberRoom != room || SelectedRoomType != ControlRoomType.ChuanSan) return;
            if (!reply.Accepted || reply.Accounts == null) { ShowPoolStatus(reply.Reason ?? "账号池未确认", warning: true); return; }
            _poolRevision = reply.Revision;
            ChuanSanAccounts.ItemsSource = reply.Accounts;
            ShowPoolStatus($"已导入 {reply.Accounts.Length} 个小号 · {reply.Accounts.Count(a => a.Uid != null)} 个已核对 UID");
            if (import != null) ChuanSanImport.Clear();
        }
        catch (Exception ex) when (query == _poolRead) { ShowPoolStatus(ex.Message, warning: true); }
        catch (Exception) when (query != _poolRead) { }
        finally
        {
            if (query == _poolRead) _poolRead = null;
            _poolBusy = false;
            ChuanSanPoolPanel.IsEnabled = true;
        }
    }
}
