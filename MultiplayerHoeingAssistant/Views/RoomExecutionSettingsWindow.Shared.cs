using System.Windows;
using System.Windows.Controls;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private readonly Func<PotRoomSettings?, PurchaseRoomSettings?, Task<OwnedAssistantRoom>>? _saveShared;
    private readonly Func<CancellationToken, Task<OwnedAssistantRoom>>? _readShared;
    private int _sharedRead;
    private bool _sharedReading;
    private PotRoomSettings? _potDraft;

    private async Task RefreshSharedAsync(CancellationToken token)
    {
        var id = ++_sharedRead;
        _sharedReading = true;
        try
        {
            var updated = await _readShared!(token);
            if (_closed || token.IsCancellationRequested || id != _sharedRead || _saving) return;
            _room = updated;
            _sharedError = null;
        }
        catch (Exception ex)
        {
            if (_closed || id != _sharedRead || token.IsCancellationRequested) return;
            _sharedError = ex is InvalidOperationException ? ex.Message : "共享设置读取失败，请重新读取。";
        }
        finally
        {
            if (id == _sharedRead) _sharedReading = false;
        }
        if (!_previewing && !_closed && _page is "团购共享" or "世界与上限" or "传三设置") Render();
    }
    private PurchaseRoomSettings? _purchaseDraft;
    private string[]? _waitDraft;
    private string? _sharedError;
    private bool _sharedUnconfirmed;
    private bool SharedChanged => _potDraft != null || _purchaseDraft != null || _chuanDraft != null;
    private static readonly string[] WaitLabels = ["主号未上线顺延", "主号最终上线", "小号准备上线", "集合阶段小号恢复"];
    private static string[] Waits(PurchaseRoomSettings value) => [value.MainOnlineWaitSeconds.ToString(),
        value.FinalOnlineWaitSeconds.ToString(), value.HolderPreparationWaitSeconds.ToString(), value.GatheringRecoveryWaitSeconds.ToString()];

    private void ClearSharedChanges()
    {
        if (_chuanDraft != null) _resetChuan?.Invoke();
        _chuanDraft = null;
        _potDraft = null;
        _purchaseDraft = null;
        _waitDraft = null;
        _sharedError = null;
        _sharedUnconfirmed = false;
    }

    private void RenderShared()
    {
        _content.Children.Add(Text("全房共享 · 修改影响所有成员，请核对小号名单和下一轮设置。", "RoomSectionHeading"));
        if (_sharedReading || _sharedError != null)
        {
            _content.Children.Add(Text(_sharedError ?? "正在读取共享设置…", "RoomHelperText"));
            return;
        }
        if (_room.PotSettings is { } pot)
        {
            var editor = new PotRoomEditor { IsEnabled = !_sharedUnconfirmed && !_room.Busy };
            editor.LoadMembers(_room.Members!, _potDraft ?? pot);
            editor.SettingsChanged += () =>
            {
                var value = editor.Settings;
                _potDraft = value.HolderUids.ToHashSet().SetEquals(pot.HolderUids) && value == (pot with { HolderUids = value.HolderUids }) ? null : value;
                UpdatePreviewButton();
            };
            if (_room.Busy) _content.Children.Add(Text("罐子任务正在进行，请在任务结束后重新读取。", "RoomHelperText"));
            _content.Children.Add(editor);
            return;
        }
        if (_room.PurchaseSettings is not { } purchase)
        {
            _content.Children.Add(Text("尚未读取共享设置，请重新读取。", "RoomHelperText"));
            return;
        }
        var current = _purchaseDraft ?? purchase;
        var panel = new StackPanel { IsEnabled = !_sharedUnconfirmed };
        _content.Children.Add(panel);
        panel.Children.Add(Text("占位小号 · 至少选三人，至少保留一位主号", "RoomHelperText"));
        var pool = new WrapPanel();
        panel.Children.Add(pool);
        foreach (var member in _room.Members!)
            pool.Children.Add(new CheckBox { Content = $"{member.Name} · {member.Uid}", Tag = member.Uid,
                IsChecked = current.HolderUids.Contains(member.Uid), Style = StyleFor("RoomLaunchCheck"), Margin = new Thickness(0, 5, 16, 5) });
        var waits = _waitDraft ?? Waits(current);
        var inputs = new List<TextBox>();
        for (var i = 0; i < WaitLabels.Length; i++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var input = new TextBox { Style = (Style)Owner.FindResource(typeof(TextBox)), Text = waits[i], Width = 110 };
            inputs.Add(input);
            DockPanel.SetDock(input, Dock.Right);
            row.Children.Add(input);
            row.Children.Add(Text(WaitLabels[i] + "（秒）", "RoomHelperText"));
            panel.Children.Add(row);
        }
        var shortRoute = new CheckBox { Content = "短线调试", Style = StyleFor("RoomLaunchCheck"), IsChecked = current.ShortRouteMode == true, Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(shortRoute);
        void Track()
        {
            var holders = pool.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
            var raw = inputs.Select(input => input.Text).ToArray();
            var seconds = raw.Select(s => int.TryParse(s, out var n) ? n : -1).ToArray();
            var value = new PurchaseRoomSettings(holders, seconds[0], seconds[1], seconds[2], seconds[3], shortRoute.IsChecked == true);
            var unchanged = holders.ToHashSet().SetEquals(purchase.HolderUids) && value == (purchase with { HolderUids = holders, ShortRouteMode = purchase.ShortRouteMode ?? false });
            _purchaseDraft = unchanged ? null : value;
            _waitDraft = unchanged ? null : raw;
            UpdatePreviewButton();
        }
        foreach (var check in pool.Children.OfType<CheckBox>().Append(shortRoute)) check.Click += (_, _) => Track();
        foreach (var input in inputs) input.TextChanged += (_, _) => Track();
    }

    private string? SharedIssue()
    {
        if (_sharedUnconfirmed) return _sharedError;
        if (_chuanDraft != null) return _chuanDraft.Validate(_room.Members!.Select(m => m.Uid).ToArray());
        if (_potDraft != null) return PotRoomEditor.Validate(_potDraft, _room.Members!.Select(m => m.Uid).ToArray());
        if (_purchaseDraft is not { } purchase) return null;
        if (purchase.HolderUids.Count < 3 || purchase.HolderUids.Count >= _room.Members!.Count) return "至少选择三个占位小号并保留一位主号。";
        return _waitDraft!.Any(s => !int.TryParse(s, out var n) || n < 0) ? "四项等待时间均须为非负整数秒。" : null;
    }

    private void PreviewShared()
    {
        if (_chuanDraft != null) PreviewChuanSan();
        _content.Children.Add(Text($"全房共享 · {_room.RoomCode}", "RoomSectionHeading"));
        void Diff(string name, object before, object after)
        {
            if (!Equals(before, after)) _content.Children.Add(Text($"{name}：{before} → {after}", "RoomHelperText"));
        }
        if (_potDraft is { } pot)
        {
            var old = _room.PotSettings!;
            Diff("提供世界的小号", string.Join("、", old.HolderUids), string.Join("、", pot.HolderUids));
            Diff("采集主号世界", old.MainWorlds ? "是" : "否", pot.MainWorlds ? "是" : "否");
            Diff("采集小号世界", old.HolderWorlds ? "是" : "否", pot.HolderWorlds ? "是" : "否");
            Diff("每位主号上限", old.Limit, pot.Limit);
        }
        if (_purchaseDraft is { } purchase)
        {
            var old = _room.PurchaseSettings!;
            Diff("占位小号", string.Join("、", old.HolderUids), string.Join("、", purchase.HolderUids));
            var before = Waits(old);
            for (var i = 0; i < before.Length; i++) Diff(WaitLabels[i], before[i], _waitDraft![i]);
            Diff("短线调试", old.ShortRouteMode == true ? "开启" : "关闭", purchase.ShortRouteMode == true ? "开启" : "关闭");
        }
        if ((SharedIssue() ?? _sharedError) is { } issue) _content.Children.Add(Text(issue, "RoomHelperText"));
    }

    private async Task<bool> ApplySharedAsync()
    {
        if (SharedIssue() != null) return false;
        try
        {
            if (_chuanDraft != null)
            {
                var current = _readChuan!();
                if (!current.MainUids.SequenceEqual(_chuanDraft.MainUids) || current != (_chuanDraft with { MainUids = current.MainUids }))
                    throw new InvalidOperationException("传三草稿已变化，请重新预览");
                _room = await _saveChuan!(_chuanDraft);
            }
            else _room = await _saveShared!(_potDraft, _purchaseDraft);
            ClearSharedChanges();
            return true;
        }
        catch (Exception ex)
        {
            _sharedUnconfirmed = true;
            _sharedError = (ex is InvalidOperationException ? ex.Message : "共享设置保存结果待确认") + "。请重新读取并核对原房间。";
            return false;
        }
    }
}
