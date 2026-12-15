using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class UpdateBgiWindow
{
    private sealed record Choice(string Label, RoomBgiTarget? Member = null, bool All = false)
    {
        // 应用的 GoldComboBox 选中区直接显示 SelectionBoxItem。
        public override string ToString() => Label;
    }
    private sealed record ResultRow(string Label, string Message);
    private readonly CancellationTokenSource _roomLifetime = new();
    private readonly ObservableCollection<ResultRow> _rows = [];
    private readonly Dictionary<RoomBgiTarget, int> _rowIndexes = [];
    private RoomBgiUpdate _roomUpdate = null!;
    private Choice? _choice;
    private bool _roomWorking;
    private string? _localSource;
    private bool IsRoomUpdate => _choice is { All: true } or { Member: not null };

    private static RoomBgiTarget Snapshot(MemberViewModel m) => new(m.PlayerUid, m.ClientInstanceId, m.MachineId,
        $"{m.PlayerName} · {m.DisplayUid} · {m.BgiVersionDisplay}", m.Online);

    private RoomBgiTarget[] RoomMembers() => _vm.Members.Where(m => m.IsActiveRoomMember && !m.IsReadOnlyView
        && !string.IsNullOrWhiteSpace(m.PlayerUid)).Select(Snapshot).ToArray();

    private void InitializeTargets(MemberViewModel? member)
    {
        _roomUpdate = _vm.CreateRoomBgiUpdate(ReportRoomProgress);
        RoomResults.ItemsSource = _rows;
        _localSource = _vm.AvailableBgiUpdateSourceId ?? _vm.Config?.BgiUpdateSourceId ?? BgiUpdateSources.LocalId;
        var local = new Choice("本机");
        var choices = new List<Choice> { local };
        var members = RoomMembers();
        bool Local(RoomBgiTarget target) => _vm.IsExecutorMode && target.Uid == _vm.Config?.PlayerUid
            && (target.Instance == _vm.Config.ClientInstanceId || string.IsNullOrEmpty(target.Instance))
            && (string.IsNullOrEmpty(target.Machine) || target.Machine == HostMachineIdentity.Current);
        foreach (var target in members.Where(t => !Local(t)))
            choices.Add(new(target.Label + (target.Online ? "" : " · 离线"), target));
        Choice selected = local;
        if (member != null && !Local(Snapshot(member)))
        {
            var clicked = Snapshot(member);
            selected = choices.FirstOrDefault(c => c.Member == clicked) ?? new Choice(clicked.Label, clicked);
            if (!choices.Contains(selected)) choices.Add(selected);
        }
        if (choices.Count > 1) choices.Add(new("当前房间全员（含本房所有执行端）", All: true));
        TargetRow.Visibility = choices.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        TargetBox.ItemsSource = choices;
        TargetBox.SelectedItem = selected;
    }

    private void TargetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TargetBox.SelectedItem is not Choice next || _busy || _roomWorking) return;
        var wasRoom = IsRoomUpdate;
        var previousSource = (SourceBox.SelectedItem as BgiUpdateSource)?.Id;
        if (_choice != null && !wasRoom)
        {
            _localSource = previousSource;
            PersistConfig();
        }
        _choice = next;
        StatusText.Text = "";
        var remote = IsRoomUpdate;
        RoomUpdateCard.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        LocationCard.Visibility = BackupCard.Visibility = SourceEditorToggle.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
        SourceEditor.IsExpanded = false;
        if (remote)
        {
            RoomTargetHint.Text = next.All ? "本次包含当前房间所有执行端，离线成员将跳过。" : next.Label;
            SetRows(SelectedTargets());
        }
        if (remote && wasRoom) { RefreshRoomActions(); return; }
        var source = remote && _localSource == BgiUpdateSources.LocalId ? BgiUpdateSources.CnbMirrorId : _localSource;
        RebuildSourceChoices(source);
        SetBusy(false);
    }

    private RoomBgiTarget[] SelectedTargets() => _choice?.Member is { } member ? [member] : RoomMembers();

    private void SetRows(RoomBgiTarget[] targets)
    {
        _rows.Clear();
        _rowIndexes.Clear();
        foreach (var target in targets)
        {
            _rowIndexes[target] = _rows.Count;
            _rows.Add(new(target.Label, target.Online ? "等待操作" : "离线"));
        }
    }

    private void ReportRoomProgress(RoomBgiTarget target, string message)
    {
        if (_roomLifetime.IsCancellationRequested || !_rowIndexes.TryGetValue(target, out var index)) return;
        _rows[index] = new(target.Label, message);
        RefreshRoomActions();
    }

    private void RefreshRoomActions()
    {
        var hasPackage = PackageList.SelectedItem is BgiUpdatePackage { Remote: not null, DownloadSource: not null };
        TargetBox.IsEnabled = RoomCheckButton.IsEnabled = RoomCloseBgi.IsEnabled = !_roomWorking;
        SourceBox.IsEnabled = RefreshPackagesButton.IsEnabled = PackageList.IsEnabled = !_roomWorking;
        UpdateButton.Content = _choice?.All == true ? "更新全员" : "更新成员";
        UpdateButton.IsEnabled = !_roomWorking && hasPackage;
        DownloadButton.Content = _roomWorking ? "取消下载" : "仅下载";
        DownloadButton.IsEnabled = _roomWorking ? _roomUpdate.CanCancel : hasPackage;
        CloseButton.IsEnabled = true;
    }

    private async void RoomCheckButton_Click(object sender, RoutedEventArgs e) => await RunRoomActionAsync(null);

    private async Task RunRoomActionAsync(bool? install)
    {
        if (_roomWorking || !IsRoomUpdate) return;
        var targets = SelectedTargets();
        if (targets.Length == 0) { StatusText.Text = "当前房间没有执行端。"; return; }
        var package = PackageList.SelectedItem as BgiUpdatePackage;
        var closeBgi = RoomCloseBgi.IsChecked == true;
        if (install != null)
        {
            if (package?.Remote == null || package.DownloadSource == null) return;
            var names = string.Join("\n", targets.Select(t => t.Label + (t.Online ? "" : "（离线）")));
            var notice = install.Value
                ? (closeBgi ? "将自动关闭目标 BGI，正在运行的任务会中断。" : "请事先退出目标 BGI。")
                    + "保留 User，按各自设置备份并覆盖安装。成功后相关助手和原先运行的 BGI 会重启。"
                : "只下载到各执行端的安装包目录，不关闭 BGI。";
            if (MessageBox.Show(this, $"{package.DownloadSource.Label} · {package.FileName}\n\n{names}\n\n{notice}\n继续操作？",
                install.Value ? "确认更新 BGI" : "确认下载安装包", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        _roomWorking = true;
        SetRows(targets);
        RefreshRoomActions();
        StatusText.Text = "正在核对成员进度。关闭窗口不会撤销已受理的操作。";
        try
        {
            if (install == null) await _roomUpdate.CheckAsync(targets, _roomLifetime.Token);
            else await _roomUpdate.RunAsync(targets, package!.DownloadSource!.Id, RoomBgiUpdate.PackageKey(package.Remote!),
                install.Value, closeBgi, _roomLifetime.Token);
            StatusText.Text = _roomUpdate.Pending ? "仍有操作待确认，可点击「核对进度」。" : "请查看各成员的执行结果。";
        }
        catch (OperationCanceledException) when (_roomLifetime.IsCancellationRequested) { }
        catch (Exception ex) { StatusText.Text = "更新结果未确认 · " + ex.Message; }
        finally { _roomWorking = false; RefreshRoomActions(); }
    }
}
