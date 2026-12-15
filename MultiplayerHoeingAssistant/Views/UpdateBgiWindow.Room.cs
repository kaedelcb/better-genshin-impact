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

    private sealed class ResultRow(RoomBgiTarget target, bool batch, bool blocked, bool selected) : ViewModelBase
    {
        public RoomBgiTarget Target => target;
        public string Label => target.Label;
        public bool Batch => batch;
        public bool CanSelect => !blocked;
        private bool _selected = selected && !blocked;
        public bool Selected
        {
            get => _selected;
            set { if (CanSelect && SetProperty(ref _selected, value)) OnPropertyChanged(nameof(Message)); }
        }
        private string? _progress;
        public string Message => blocked ? "本机已拒绝房间更新" : !Selected ? "未勾选" : _progress ?? (target.Online ? "等待操作" : "离线");
        public void SetProgress(string value) => SetProperty(ref _progress, value, nameof(Message));
    }

    private readonly CancellationTokenSource _roomLifetime = new();
    private readonly ObservableCollection<ResultRow> _rows = [];
    private string _selectionKey = "";
    private HashSet<string> _unchecked = [];
    private RoomBgiUpdate _roomUpdate = null!;
    private Choice? _choice;
    private bool _roomWorking;
    private string? _localSource;
    private bool IsRoomUpdate => _choice is { All: true } or { Member: not null };

    private static RoomBgiTarget Snapshot(MemberViewModel m) => new(m.PlayerUid, m.ClientInstanceId, m.MachineId,
        $"{m.PlayerName} · {m.DisplayUid} · {m.BgiVersionDisplay}", m.Online);

    private RoomBgiTarget[] RoomMembers() => _vm.Members.Where(m => m.IsActiveRoomMember && !m.IsReadOnlyView
        && !string.IsNullOrWhiteSpace(m.PlayerUid)).Select(Snapshot).ToArray();

    private bool Local(RoomBgiTarget target) => _vm.IsExecutorMode && _vm.Config is { } config && target.Uid == config.PlayerUid
        && (target.Instance == config.ClientInstanceId || string.IsNullOrEmpty(target.Instance))
        && (string.IsNullOrEmpty(target.Machine) || target.Machine == HostMachineIdentity.Current);

    private void InitializeTargets(MemberViewModel? member)
    {
        if (_vm.Config is { } config)
        {
            AllowRoomUpdates.IsChecked = config.AllowRoomBgiUpdates;
            AllowRoomUpdates.Visibility = _vm.IsExecutorMode ? Visibility.Visible : Visibility.Collapsed;
            var server = RoomServerAddress.TryNormalize(config.ServerUrl, out var normalized) ? normalized : config.ServerUrl;
            _selectionKey = System.Text.Json.JsonSerializer.Serialize(new[] { server, _vm.RoomCode, config.PlayerUid });
            _unchecked = config.BgiUpdateUncheckedMembers?.GetValueOrDefault(_selectionKey) ?? [];
        }
        _roomUpdate = _vm.CreateRoomBgiUpdate(ReportRoomProgress);
        RoomResults.ItemsSource = _rows;
        _localSource = _vm.AvailableBgiUpdateSourceId ?? _vm.Config?.BgiUpdateSourceId ?? BgiUpdateSources.LocalId;
        var local = new Choice("本机");
        var choices = new List<Choice> { local };
        var members = RoomMembers();
        foreach (var target in members.Where(t => !Local(t)))
            choices.Add(new(target.Label + (target.Online ? "" : " · 离线"), target));
        Choice selected = local;
        if (member != null && !Local(Snapshot(member)))
        {
            var clicked = Snapshot(member);
            selected = choices.FirstOrDefault(c => c.Member == clicked) ?? new Choice(clicked.Label, clicked);
            if (!choices.Contains(selected)) choices.Add(selected);
        }
        if (choices.Count > 1) choices.Add(new("当前房间全员（可勾选成员）", All: true));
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
            SetRows();
        }
        if (remote && wasRoom) { RefreshRoomActions(); return; }
        var source = remote && _localSource == BgiUpdateSources.LocalId ? BgiUpdateSources.CnbMirrorId : _localSource;
        RebuildSourceChoices(source);
        SetBusy(false);
    }

    // 下发只使用窗口中看见并勾选的成员。确认期间新加入的成员不能被自动带入。
    internal RoomBgiTarget[] SelectedTargets() => _rows.Where(row => row.Selected).Select(row => row.Target).ToArray();

    private void SetRows()
    {
        _rows.Clear();
        var batch = _choice?.All == true;
        RoomSelectionButton.Visibility = batch ? Visibility.Visible : Visibility.Collapsed;
        RoomBgiTarget[] targets = _choice?.Member is { } member ? [member] : RoomMembers();
        foreach (var target in targets)
            _rows.Add(new(target, batch, Local(target) && _vm.Config?.AllowRoomBgiUpdates == false,
                !batch || !_unchecked.Contains(target.Uid)));
    }

    private void AllowRoomUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Config is not { } config) return;
        config.AllowRoomBgiUpdates = AllowRoomUpdates.IsChecked == true;
        if (!_vm.SaveRoomBgiPreferences(config)) StatusText.Text = "本次设置仅在当前运行期间生效，未能保存。";
        if (IsRoomUpdate && !_roomWorking) { SetRows(); RefreshRoomActions(); }
    }

    private void RoomSelectionButton_Click(object sender, RoutedEventArgs e)
    {
        var select = _rows.Any(r => r.CanSelect && !r.Selected);
        foreach (var row in _rows) row.Selected = select;
        SaveSelection();
    }

    private void MemberSelection_Click(object sender, RoutedEventArgs e) => SaveSelection();

    private void SaveSelection()
    {
        if (_roomWorking || _choice?.All != true || _vm.Config is not { } config) return;
        foreach (var row in _rows.Where(r => r.CanSelect))
        {
            if (row.Selected) _unchecked.Remove(row.Target.Uid);
            else _unchecked.Add(row.Target.Uid);
        }
        config.BgiUpdateUncheckedMembers ??= [];
        if (_unchecked.Count == 0) config.BgiUpdateUncheckedMembers.Remove(_selectionKey);
        else config.BgiUpdateUncheckedMembers[_selectionKey] = _unchecked;
        StatusText.Text = _vm.SaveRoomBgiPreferences(config) ? "" : "已选成员仅在当前运行期间生效，未能保存。";
        RefreshRoomActions();
    }

    private void ReportRoomProgress(RoomBgiTarget target, string message)
    {
        if (_roomLifetime.IsCancellationRequested) return;
        _rows.FirstOrDefault(row => row.Target == target)?.SetProgress(message);
        RefreshRoomActions();
    }

    private void RefreshRoomActions()
    {
        var hasPackage = PackageList.SelectedItem is BgiUpdatePackage { Remote: not null, DownloadSource: not null };
        var count = _rows.Count(r => r.Selected);
        var all = _choice?.All == true;
        RoomTargetHint.Text = all ? $"已勾选 {count} / {_rows.Count} 人，自动记住本房间的选择。离线成员将跳过。" : _choice?.Label ?? "";
        RoomSelectionButton.Content = _rows.Any(r => r.CanSelect && !r.Selected) ? "全选" : "全不选";
        RoomSelectionButton.IsEnabled = !_roomWorking && _rows.Any(r => r.CanSelect);
        RoomResults.IsEnabled = TargetBox.IsEnabled = RoomCloseBgi.IsEnabled = !_roomWorking;
        RoomCheckButton.IsEnabled = !_roomWorking && count > 0;
        SourceBox.IsEnabled = RefreshPackagesButton.IsEnabled = PackageList.IsEnabled = !_roomWorking;
        UpdateButton.Content = !all ? "更新成员" : count == _rows.Count ? "更新全员" : "更新所选";
        UpdateButton.IsEnabled = !_roomWorking && count > 0 && hasPackage;
        DownloadButton.Content = _roomWorking ? "取消下载" : "仅下载";
        DownloadButton.IsEnabled = _roomWorking ? _roomUpdate.CanCancel : count > 0 && hasPackage;
        CloseButton.IsEnabled = true;
    }

    private async void RoomCheckButton_Click(object sender, RoutedEventArgs e) => await RunRoomActionAsync(null);

    private async Task RunRoomActionAsync(bool? install)
    {
        if (_roomWorking || !IsRoomUpdate) return;
        var targets = SelectedTargets();
        if (targets.Length == 0) { StatusText.Text = "请先勾选成员。"; return; }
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
        foreach (var row in _rows.Where(r => r.Selected)) row.SetProgress("正在核对…");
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
