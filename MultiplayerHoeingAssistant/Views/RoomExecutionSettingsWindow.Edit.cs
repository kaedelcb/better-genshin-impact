using System.Windows;
using System.Windows.Controls;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

internal sealed partial class RoomExecutionSettingsWindow
{
    private sealed record DraftKey(string Uid, string Instance, string Session, string? Group, string? TaskId, string? Registration = null, bool Global = false);
    private sealed record Draft(RoomExecutionSnapshot Source, Dictionary<string, string> Changes)
    {
        internal string? Error { get; set; }
        internal bool Unconfirmed { get; set; }
        internal RoomExecutionReceiptQuery? Receipt { get; set; }
    }
    private readonly Dictionary<DraftKey, Draft> _drafts = [];
    private readonly Dictionary<DraftKey, Draft> _undo = [];
    private bool _undoing;

    private void PreviewUndo()
    {
        if (HasChanges || _saving || !_current()) return;
        foreach (var (key, draft) in _undo) _drafts.Add(key, draft);
        _undo.Clear();
        _undoing = true;
        UpdatePreviewButton();
        PreviewChanges(false);
    }

    private void RecordUndo(DraftKey key, Draft draft, RoomExecutionSnapshot result)
    {
        foreach (var previous in _undo.Keys.Where(k => k.Uid == key.Uid && k.Instance == key.Instance && k.Session == key.Session && k.Group == key.Group).ToArray())
        {
            var saved = _undo[previous];
            if (previous.Global != key.Global || previous.Registration != key.Registration)
            {
                if (RevisionFor(previous, saved.Source) != RevisionFor(previous, result)) continue;
            }
            _undo[previous] = saved with { Source = result };
        }
        if (key.Registration != null && (key.Group != null || result.Values.Personal?.Registration != key.Registration)) return;
        var old = draft.Changes.Keys.ToDictionary(f => f, f => OriginalFor(key, draft.Source, f) ?? "继承");
        if (old.Values.Any(v => v == "未单独设置")) return;
        _undo[key] = new(result, old);
    }

    private async Task VerifyPendingAsync(DraftKey key, Draft draft)
    {
        if (_saving || !_current()) return;
        _saving = true;
        var root = (DockPanel)Content;
        root.IsEnabled = false;
        try
        {
            if (draft.Receipt is not { } query) throw new InvalidOperationException();
            var current = await _read(new(_room.RoomCode, _type, key.Uid, key.Group, query), CancellationToken.None);
            if (!_current() || current.Uid != key.Uid || current.InstanceId != key.Instance || current.RoomCode != _room.RoomCode
                || current.RoomRegistration != query.Registration || !CoordinatedBatchLoop.SameEpoch(query.Epoch, current.Epoch)
                || current.Values.Group != key.Group || key.Registration != null && current.Values.Personal?.Registration != key.Registration
                || current.Values.Receipt is not { } receipt || receipt.OperationId != query.OperationId)
                throw new InvalidOperationException();
            if (receipt.Status == "saved" && !string.IsNullOrEmpty(receipt.Revision))
            {
                _drafts.Remove(key);
                if (_snapshot is { } shown && shown.Uid == key.Uid && shown.InstanceId == key.Instance && shown.Values.Group == key.Group)
                    _snapshot = current;
                _status.Text = key.Uid + (RevisionFor(key, current) == receipt.Revision ? " · 已核对原操作，保存成功" : " · 原操作已保存，之后有新修改");
            }
            else if (receipt.Status == "rejected" && current.Session == key.Session && RevisionFor(key, current) == query.ExpectedConfigRevision)
            {
                draft.Unconfirmed = false;
                draft.Error = "原操作未保存，可重新预览后提交。";
            }
            else draft.Error = receipt.Status switch
            {
                "pending" => "原操作仍在处理，请稍后核对",
                "rejected" => "原操作未保存，目标已变化，请重新读取",
                _ => "未找到原操作回执，保留草稿，不重复提交"
            };
        }
        catch (Exception) { draft.Error = "原目标暂不可核对，保留草稿"; }
        finally { _saving = false; root.IsEnabled = true; UpdatePreviewButton(); }
        if (HasChanges) PreviewChanges(false); else Render();
    }
    private readonly Func<RoomExecutionChange, Task<RoomExecutionResult>>? _save;
    private readonly Button _preview;
    private readonly Button _undoButton;
    private bool _saving;
    private bool _closing;

    private void UpdatePreviewButton()
    {
        _preview.Visibility = HasChanges ? Visibility.Visible : Visibility.Collapsed;
        _undoButton.Visibility = !HasChanges && _undo.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _preview.Content = $"预览修改（{_drafts.Values.Sum(d => d.Changes.Count) + _ruleChanges.Count + (SharedChanged ? 1 : 0)}）";
    }

    private static string? RevisionFor(DraftKey key, RoomExecutionSnapshot snapshot)
        => key.Global ? snapshot.Values.GlobalRevision : key.Registration != null ? snapshot.Values.Personal?.Revision : snapshot.Values.Revision;

    private static string? OriginalFor(DraftKey key, RoomExecutionSnapshot snapshot, string field)
        => key.Global ? snapshot.Values.Defaults[field] : key.Registration != null ? snapshot.Values.Personal!.Values.GetValueOrDefault(field) : key.TaskId == null
            ? snapshot.Values.GroupValues[field] : snapshot.Values.Tasks.Single(t => t.TaskId == key.TaskId).Values[field];

    private FrameworkElement CreateEditor(RoomExecutionSnapshot snapshot, string? taskId, string field, string value, TextBlock fallback, bool personal, bool global)
    {
        var values = snapshot.Values;
        var options = global ? values.GlobalOptions : personal ? values.Personal?.Options : taskId == null ? values.GroupOptions : values.TaskOptions;
        if (snapshot.Session == null || !personal && !global && (values.Group == null || values.Revision == null) || options == null || !options.TryGetValue(field, out var choices))
            return fallback;
        var key = new DraftKey(snapshot.Uid, snapshot.InstanceId, snapshot.Session, values.Group, taskId, personal ? values.Personal!.Registration : null, global);
        var existing = _drafts.GetValueOrDefault(key);
        var text = existing?.Changes.GetValueOrDefault(field) ?? value;
        void Track(string current)
        {
            if (!_drafts.TryGetValue(key, out var draft)) _drafts.Add(key, draft = new(snapshot, []));
            var old = OriginalFor(key, draft.Source, field) ?? "继承";
            if (old == current) draft.Changes.Remove(field);
            else draft.Changes[field] = current;
            if (draft.Changes.Count == 0) _drafts.Remove(key);
            UpdatePreviewButton();
        }
        if (existing != null && (RevisionFor(key, existing.Source) != RevisionFor(key, snapshot) || existing.Unconfirmed))
        {
            fallback.Text = $"{value} · 草稿：{text}（请核对）";
            return fallback;
        }
        if (personal && values.Group != null)
        {
            var restore = Button(text == "继承" ? "已选恢复原配置 · 撤销" : $"{text} · 恢复原配置");
            restore.Click += (_, _) => { Track(text == "继承" ? value : "继承"); Render(); };
            return restore;
        }
        if (personal && choices.Length > 0) choices = choices.Prepend("继承").ToArray();
        if (choices.Length > 0)
        {
            var combo = new ComboBox { Style = _members.Style, ItemsSource = choices, SelectedItem = text, ToolTip = text };
            if (combo.SelectedIndex < 0) combo.ItemsSource = choices.Prepend(text).ToArray();
            combo.SelectedItem = text;
            combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is string selected) Track(selected); };
            return combo;
        }
        var input = new TextBox { Style = _search.Style, Text = personal && text == "继承" ? "" : text, ToolTip = value };
        input.TextChanged += (_, _) => Track(input.Text);
        if (!personal) return input;
        var panel = new DockPanel();
        var clear = Button("恢复继承");
        clear.Click += (_, _) => { Track("继承"); Render(); };
        DockPanel.SetDock(clear, Dock.Right);
        panel.Children.Add(clear);
        panel.Children.Add(input);
        return panel;
    }

    private void PreviewChanges(bool closeAfter)
    {
        if (_saving) { _status.Text = "正在保存，等待目标端确认"; return; }
        _content.Children.Clear();
        _scroll.ScrollToTop();
        _previewing = true;
        if (SharedChanged) PreviewShared();
        if (_ruleChanges.Count > 0) PreviewRules();
        if (_drafts.Keys.Any(k => k.Registration == null && !k.Global))
            _content.Children.Add(Text("修改原配置组 · 其他使用此组的任务也会受影响", "RoomSectionHeading"));
        foreach (var (uid, reason) in _batchResults.Where(x => x.Value != "已核对"))
            _content.Children.Add(Text($"{uid} · {reason}", "RoomHelperText"));
        _content.Children.Add(Text("仅保存以下选中项，不启动任务。各项分别确认。", "RoomHelperText"));
        foreach (var (key, draft) in _drafts)
        {
            var source = draft.Source;
            var task = source.Values.Tasks.FirstOrDefault(t => t.TaskId == key.TaskId);
            var name = key.Global ? "BGI 全局 · 影响此执行端其他房间和单机任务" : key.Registration != null ? "仅本房个人设置" : task == null ? "组级设置" : $"第 {task.Index} 项 · {task.Name}";
            var block = new StackPanel();
            block.Children.Add(Text($"{key.Uid} · {key.Group} · {name}", "RoomSectionHeading"));
            if (key.Registration == null && source.RelatedRooms is { Length: > 0 } related)
                block.Children.Add(Text("同时影响：" + string.Join("、", related), "RoomHelperText"));
            foreach (var (field, current) in draft.Changes)
            {
                var old = OriginalFor(key, source, field) ?? "继承";
                block.Children.Add(Text($"{field}：{old} → {current}", "RoomHelperText"));
            }
            if (draft.Error != null) block.Children.Add(Text(draft.Error, "RoomHelperText"));
            if (draft.Unconfirmed)
            {
                var verify = Button("核对原目标");
                verify.Click += async (_, _) => await VerifyPendingAsync(key, draft);
                block.Children.Add(verify);
            }
            _content.Children.Add(new Border { Style = StyleFor("RoomCard"), Child = block, Margin = new Thickness(0, 6, 0, 0) });
        }
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var apply = Button("确认保存");
        apply.IsEnabled = HasChanges && SharedIssue() == null && !_ruleUnconfirmed && _drafts.Values.All(d => !d.Unconfirmed);
        apply.Click += async (_, _) => await ApplyChangesAsync(closeAfter);
        var discard = Button(closeAfter ? "放弃并关闭" : "放弃修改");
        discard.Click += (_, _) =>
        {
            if (_undoing) foreach (var (key, draft) in _drafts) _undo[key] = draft;
            _undoing = false;
            _drafts.Clear();
            ClearRuleChanges();
            ClearSharedChanges();
            UpdatePreviewButton();
            if (closeAfter) FinishClose(); else Reload(_groups.SelectedItem as string);
        };
        var back = Button("继续编辑");
        back.Click += (_, _) => Render();
        actions.Children.Add(apply);
        actions.Children.Add(discard);
        actions.Children.Add(back);
        _content.Children.Add(actions);
    }

    private void FinishClose() { _closing = true; Close(); }

    private async Task ApplyChangesAsync(bool closeAfter)
    {
        if (_saving || !_current()) return;
        _saving = true;
        _pending?.Cancel();
        var root = (DockPanel)Content;
        root.IsEnabled = false;
        _status.Text = "正在保存…";
        var count = 0;
        if (!_undoing) _undo.Clear();
        var revisions = new Dictionary<(string, string, string, string?, string?, bool), (string Original, string Current)>();
        try
        {
            foreach (var (key, draft) in _drafts.ToArray())
            {
                if (!_current()) break;
                var target = (key.Uid, key.Instance, key.Session, key.Group, key.Registration, key.Global);
                var rev = RevisionFor(key, draft.Source)!;
                if (revisions.TryGetValue(target, out var previous))
                {
                    if (previous.Original != rev) { draft.Error = "版本已变化，请重新核对"; continue; }
                    rev = previous.Current;
                }
                var change = new RoomExecutionChange(new(_room.RoomCode, _type, key.Uid, key.Group), key.Instance, key.Session, rev,
                    key.TaskId, draft.Changes.ToDictionary(x => x.Key, x => key.Registration != null && x.Value == "继承" ? null! : x.Value),
                    Guid.NewGuid().ToString("N"), draft.Source.RelatedRooms ?? [], key.Registration, key.Global,
                    GroupRevision: key.Registration == null ? null : draft.Source.Values.Revision);
                draft.Receipt = draft.Source is { RoomRegistration: { } registration, Epoch: { } epoch }
                    ? new(change.OperationId, key.Instance, registration, key.Global ? "global" : key.Registration == null ? "group" : "personal",
                        key.TaskId, rev, epoch) : null;
                RoomExecutionResult result;
                try { result = await _save!(change); }
                catch (Exception) { result = new("unknown", "未确认保存结果，请重新读取原目标"); }
                if (result.Status != "ok" || result.Snapshot == null || RevisionFor(key, result.Snapshot) is not { } newRevision)
                {
                    draft.Error = result.Message;
                    draft.Unconfirmed = result.Status != "rejected";
                    continue;
                }
                revisions[target] = (RevisionFor(key, draft.Source)!, newRevision);
                _drafts.Remove(key);
                if (!_undoing) RecordUndo(key, draft, result.Snapshot);
                count++;
                if (_snapshot is { } shown && shown.Uid == key.Uid && shown.InstanceId == key.Instance && shown.Values.Group == key.Group)
                    _snapshot = result.Snapshot;
            }
            if (_ruleChanges.Count > 0 && _current() && await ApplyRulesAsync()) count++;
            if (SharedChanged && _current() && await ApplySharedAsync()) count++;
        }
        finally { _saving = false; root.IsEnabled = true; UpdatePreviewButton(); }
        _status.Text = $"已确认 {count} 项保存 · 待处理 {_drafts.Count + (_ruleChanges.Count == 0 ? 0 : 1) + (SharedChanged ? 1 : 0)} 项";
        if (!HasChanges) _undoing = false;
        if (HasChanges) PreviewChanges(closeAfter);
        else if (closeAfter) FinishClose();
        else if (_refreshPending && _pending == null) RefreshAfterChange();
        else Render();
    }
}
