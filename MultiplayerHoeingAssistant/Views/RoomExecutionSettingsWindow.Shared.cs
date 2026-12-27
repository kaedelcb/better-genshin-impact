using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
        var scope = Hint("全房共享 · 修改影响所有成员，保存前请核对名单和参数。");
        scope.Margin = new Thickness(0, 0, 0, 12);
        _content.Children.Add(scope);
        if (_sharedReading || _sharedError != null)
        {
            _content.Children.Add(Text(_sharedError ?? "正在读取共享设置…", "RoomHelperText"));
            return;
        }
        if (_type == ControlRoomType.Pot && _room.PotSettings is { } pot)
        {
            var editor = new PotRoomEditor { IsEnabled = _saveShared != null && !_sharedUnconfirmed && !_room.Busy };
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
        if (_type != ControlRoomType.Purchase || _room.PurchaseSettings is not { } purchase)
        {
            _content.Children.Add(Text("尚未读取共享设置，请重新读取。", "RoomHelperText"));
            return;
        }
        var current = _purchaseDraft ?? purchase;
        var panel = new StackPanel { IsEnabled = _saveShared != null && !_sharedUnconfirmed };
        _content.Children.Add(panel);
        var roster = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(Card(roster));
        var count = Hint("");
        var heading = new DockPanel();
        DockPanel.SetDock(count, Dock.Right);
        heading.Children.Add(count);
        heading.Children.Add(CardTitle("占位小号"));
        roster.Children.Add(heading);
        roster.Children.Add(Hint("每轮 1 主 3 小。至少勾选 3 个小号，未勾选的是主号，至少保留 1 个。"));
        var pool = new UniformGrid { Columns = 3, Margin = new Thickness(0, 8, 0, 0) };
        pool.SizeChanged += (_, _) => pool.Columns = Math.Clamp((int)(pool.ActualWidth / 176), 1, 4);
        roster.Children.Add(pool);
        foreach (var member in _room.Members!)
        {
            var name = NameOf(member.Uid);
            var label = new StackPanel();
            label.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
            label.Children.Add(Hint("UID " + member.Uid));
            pool.Children.Add(Named(new CheckBox { Content = label, Tag = member.Uid, ToolTip = $"{name} · {member.Uid}",
                IsChecked = current.HolderUids.Contains(member.Uid), Style = StyleFor("RoomLaunchCheck"),
                Margin = new Thickness(0, 4, 10, 4) }, "占位小号 " + member.Uid));
        }
        var waitCard = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(Card(waitCard));
        waitCard.Children.Add(CardTitle("等待时间"));
        var times = new UniformGrid { Columns = 2, Margin = new Thickness(-8, 8, -8, 4) };
        times.SizeChanged += (_, _) => times.Columns = times.ActualWidth >= 530 ? 2 : 1;
        waitCard.Children.Add(times);
        var waits = _waitDraft ?? Waits(current);
        var inputs = new List<TextBox>();
        for (var i = 0; i < WaitLabels.Length; i++)
        {
            var row = new DockPanel { Margin = new Thickness(8, 4, 8, 4) };
            var input = Named(new TextBox { Text = waits[i], Height = 36, Width = 100, Margin = new Thickness(0, 0, 6, 0) }, WaitLabels[i] + "（秒）");
            inputs.Add(input);
            var label = new Label { Content = WaitLabels[i], Target = input, Width = 118, Style = StyleFor("RoomFormLabel"),
                Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(label);
            var value = new StackPanel { Orientation = Orientation.Horizontal };
            value.Children.Add(input);
            value.Children.Add(Text("秒", "RoomHelperText"));
            row.Children.Add(value);
            times.Children.Add(row);
        }
        var warning = Hint("");
        warning.Foreground = ColorFor("RoomWarning");
        waitCard.Children.Add(warning);
        var debug = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var shortRoute = Named(new CheckBox { Style = (Style)Resources["RoomSwitch"], IsChecked = current.ShortRouteMode == true,
            IsEnabled = purchase.ShortRouteMode != null, Margin = new Thickness(12, 0, 0, 0) }, "短线调试");
        DockPanel.SetDock(shortRoute, Dock.Right);
        debug.Children.Add(shortRoute);
        var description = new StackPanel();
        description.Children.Add(CardTitle("短线调试"));
        description.Children.Add(Hint(purchase.ShortRouteMode == null ? "当前服务器不支持短线调试。" : "从各主号下一轮起只跑 1 条采集线，跳过额外路线，保留占位和交接。"));
        debug.Children.Add(description);
        panel.Children.Add(Card(debug));
        void Feedback(int holders)
        {
            var mains = _room.Members.Count - holders;
            count.Text = $"{mains} 个主号 · {holders} 个小号";
            count.Foreground = ColorFor(holders < 3 || mains < 1 ? "RoomWarning" : "Accent");
            var invalid = inputs.FindIndex(input => !int.TryParse(input.Text, out var n) || n < 0);
            warning.Text = invalid < 0 ? "" : WaitLabels[invalid] + "须填写非负整数秒。";
            warning.Visibility = invalid < 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        Feedback(pool.Children.OfType<CheckBox>().Count(c => c.IsChecked == true));
        void Track()
        {
            var holders = pool.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
            var raw = inputs.Select(input => input.Text).ToArray();
            var seconds = raw.Select(s => int.TryParse(s, out var n) ? n : -1).ToArray();
            var value = new PurchaseRoomSettings(holders, seconds[0], seconds[1], seconds[2], seconds[3], purchase.ShortRouteMode == null ? null : shortRoute.IsChecked == true);
            Feedback(holders.Count);
            var unchanged = holders.ToHashSet().SetEquals(purchase.HolderUids) && value == (purchase with { HolderUids = holders });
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
        if (_chuanDraft != null)
        {
            PreviewChuanSan();
            if ((SharedIssue() ?? _sharedError) is { } error) _content.Children.Add(Hint(error));
            return;
        }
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
            for (var i = 0; i < before.Length; i++) Diff(WaitLabels[i] + "（秒）", before[i], _waitDraft![i]);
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
