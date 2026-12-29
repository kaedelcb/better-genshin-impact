using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Mistletoe.Shared;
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
    private readonly Func<RoomExecutionChange, Task<RoomExecutionResult>>? _save;
    private bool _copying;
    private bool NewTask => TaskOf(_snapshot)?.NewTask == true && _snapshot?.CanWrite == true;
    private static string? RevisionFor(DraftKey key, RoomExecutionSnapshot snapshot)
        => key.Global ? snapshot.Values.GlobalRevision : key.Registration != null ? snapshot.Values.Personal?.Revision : snapshot.Values.Revision;
    private static string? OriginalFor(DraftKey key, RoomExecutionSnapshot snapshot, string field)
        => key.Global ? snapshot.Values.Defaults[field] : key.Registration != null ? snapshot.Values.Personal!.Values.GetValueOrDefault(field) : key.TaskId == null
            ? snapshot.Values.GroupValues[field] : snapshot.Values.Tasks.Single(t => t.TaskId == key.TaskId).Values[field];

    private void UpdatePreviewButton()
    {
        _saveButton.IsEnabled = !_saving && _save != null && (HasChanges || NewTask) && !_drafts.Values.Any(d => d.Unconfirmed);
        _cancel.IsEnabled = !_saving && HasChanges && !_drafts.Values.Any(d => d.Unconfirmed);
        _copy.IsEnabled = !_saving && _save != null && _snapshot is { CanWrite: true, Session: not null } source && !IsHolder(source.Uid)
            && (TaskOf(source) != null || source.Values.Group == null && source.Values.Personal != null);
        if (_previewing) _saveButton.IsEnabled = _copy.IsEnabled = false;
        if (HasChanges && !_saving)
        {
            var count = _drafts.Values.Sum(d => d.Changes.Count) + _ruleChanges.Count + (SharedChanged ? 1 : 0);
            _status.Text = $"已修改 {count} 项" + (_snapshot == null ? " · 成员设置未读取" : "");
        }
        else if (!_saving && _status.Text.StartsWith("已修改 ", StringComparison.Ordinal)) _status.Text = _memberStatus;
        else if (NewTask && !_saving) _status.Text = "首次配置 · 待保存";
        if (SharedChanged || _ruleChanges.Count > 0) _saveButton.IsEnabled = !_saving && !_previewing
            && !_sharedUnconfirmed && !_ruleUnconfirmed && !_drafts.Values.Any(d => d.Unconfirmed);
    }

    private void Prompt(string title, FrameworkElement content, params Button[] actions)
    {
        _promptTitle.Text = title;
        _prompt.Width = title.Contains("复制") ? 730 : 540;
        _promptContent.Children.Clear();
        _promptActions.Children.Clear();
        _promptContent.Children.Add(content);
        foreach (var button in actions) _promptActions.Children.Add(button);
        _overlay.Visibility = Visibility.Visible;
        _body.IsEnabled = false;
        actions.FirstOrDefault()?.Focus();
    }

    private void Dismiss() => Dismiss(false);

    private void Dismiss(bool keepCopy)
    {
        _overlay.Visibility = Visibility.Collapsed;
        _promptContent.Children.Clear();
        _promptActions.Children.Clear();
        _body.IsEnabled = !_saving;
        _previewing = false;
        if (_copying && !keepCopy && !_saving && !_drafts.Values.Any(d => d.Unconfirmed)) { _copying = false; _drafts.Clear(); }
        UpdatePreviewButton();
        if (_refreshPending && !HasChanges && !_saving) RefreshAfterChange();
    }

    private void Guard(Action next)
    {
        if (_saving || IsPrompt || _copying) return;
        if (_page == "传三设置") StageChuan();
        if (!HasChanges) { next(); return; }
        var message = $"{NameOf(_selected)} · {_snapshot?.Values.Group ?? "本房设置"} 有未保存的修改。切换前要先保存吗？";
        var save = ActionButton("保存并切换", () => { Dismiss(); Save(next); }, true);
        save.IsEnabled = !_drafts.Values.Any(d => d.Unconfirmed) && !_ruleUnconfirmed && !_sharedUnconfirmed;
        Prompt("还有未保存的修改", Hint(message), ActionButton("继续编辑", Dismiss),
            ActionButton("放弃并切换", () => { Dismiss(); ClearDrafts(); next(); }), save);
    }

    private void ClearDrafts()
    {
        _drafts.Clear();
        _previewing = false;
        _copying = false;
        ClearRuleChanges();
        ClearSharedChanges();
        _status.Text = "已取消本次修改";
    }

    private void Discard()
    {
        ClearDrafts();
        if (_refreshPending) RefreshAfterChange(); else Render();
    }

    private void FinishClose() { _closing = true; Close(); }

    private void StageInitial(RoomExecutionSnapshot source, Dictionary<string, string>? selected = null)
    {
        if (TaskOf(source) is not { NewTask: true } task) return;
        foreach (var item in FieldsFor(source).Where(i => !i.Group && !i.Global && (!i.Host || (selected?.GetValueOrDefault("角色") ?? CurrentValue("角色")) == "房主")))
        {
            if (task.Missing != null && !task.Missing.Contains(item.Key) || item.Key == "执行线路" && (task.RouteNotice != null || string.IsNullOrWhiteSpace(task.Values[item.Key]))) continue;
            if (item.Key is "联机服务器地址" or "线路下载地址" && string.IsNullOrEmpty(task.Values[item.Key])) continue;
            var key = KeyFor(source, item);
            if (!_drafts.TryGetValue(key, out var draft)) _drafts[key] = draft = new(source, []);
            draft.Changes.TryAdd(item.Key, task.Values[item.Key]);
        }
    }

    private void Save(Action? after = null)
    {
        if (_saving || _drafts.Values.Any(d => d.Unconfirmed)) return;
        if (!_current())
        {
            _status.Text = "房间或执行端已变化，未保存。请重新打开设置。";
            return;
        }
        if (_page == "传三设置") StageChuan();
        if (_snapshot is { } source && NewTask && !_copying && (_drafts.Count == 0 || _drafts.Keys.Any(k => !k.Global && k.Registration == null))) StageInitial(source);
        if (!HasChanges) return;
        if (_drafts.Any(x => x.Key.Group != null && !x.Key.Global && x.Key.Registration == null && x.Value.Source.Values.Personal?.Values.Count > 0))
        { _status.Text = "请先核对旧个人设置，解除后再修改原配置。"; return; }
        if (_drafts.Keys.Any(k => k.Registration != null && k.Group != null) && _drafts.Keys.Any(k => k.Registration == null && !k.Global))
        { _status.Text = "请先单独保存旧设置的解除操作，再修改原配置。"; return; }
        if (_drafts.Keys.Any(k => k.Global) || SharedChanged || _ruleChanges.Count != 0) PreviewChanges(false, after);
        else _ = ApplyChangesAsync(after);
    }

    private void PreviewChanges(bool closeAfter, Action? after = null)
    {
        if (_saving) return;
        _previewing = true;
        _tabs.IsEnabled = _people.IsEnabled = _groups.IsEnabled = _copy.IsEnabled = _saveButton.IsEnabled = false;
        _content.Children.Clear();
        if (SharedChanged) PreviewShared();
        if (_ruleChanges.Count > 0) PreviewRules();
        foreach (var (key, draft) in _drafts)
        {
            var source = draft.Source;
            var title = key.Global ? "BGI 全局 · 影响此执行端其他房间和单机任务" : key.Registration != null ? "仅本房个人设置" : key.TaskId == null ? "组级设置" : "独立任务";
            var block = new StackPanel();
            block.Children.Add(Text($"{NameOf(key.Uid)} · {key.Group} · {title}", "RoomSectionHeading"));
            if (!key.Global && key.Registration == null && source.RelatedRooms is { Length: > 0 } related)
                block.Children.Add(Hint("同时影响：" + string.Join("、", related)));
            foreach (var (field, value) in draft.Changes)
            {
                var old = OriginalFor(key, source, field);
                block.Children.Add(Hint($"{field}：{Display(field, old)} → {Display(field, value)}"));
            }
            if (draft.Error != null) block.Children.Add(Warning(draft.Error));
            if (draft.Unconfirmed && (draft.Receipt == null || key.TaskId == draft.Receipt.TaskId))
                block.Children.Add(ActionButton("核对原目标", () => _ = VerifyPendingAsync(key, draft)));
            _content.Children.Add(Card(block));
        }
        _scroll.ScrollToTop();
        var buttons = new WrapPanel();
        var confirm = ActionButton("确认保存", () => { _previewing = false; _ = ApplyChangesAsync(closeAfter ? FinishClose : after); }, true);
        confirm.IsEnabled = SharedIssue() == null && !_ruleUnconfirmed && _drafts.Values.All(d => !d.Unconfirmed);
        buttons.Children.Add(confirm);
        if (!_copying && !_drafts.Values.Any(d => d.Unconfirmed)) buttons.Children.Add(ActionButton("返回编辑", () => { _previewing = false; Render(); }));
        else if (_copying) buttons.Children.Add(ActionButton("结束复制", Discard));
        _content.Children.Add(buttons);
    }

    private async Task VerifyPendingAsync(DraftKey key, Draft draft)
    {
        if (_saving || !_current()) return;
        _saving = true;
        _body.IsEnabled = false;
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
                foreach (var pair in _drafts.Where(p => p.Value.Receipt == query).ToArray()) _drafts.Remove(pair.Key);
                if (_snapshot is { } shown && shown.Uid == key.Uid && shown.InstanceId == key.Instance && shown.Values.Group == key.Group)
                    _snapshot = current;
                _status.Text = key.Uid + (RevisionFor(key, current) == receipt.Revision ? " · 已核对原操作，保存成功" : " · 原操作已保存，之后有新修改");
            }
            else if (receipt.Status == "rejected" && current.Session == key.Session && RevisionFor(key, current) == query.ExpectedConfigRevision)
            {
                foreach (var pending in _drafts.Values.Where(d => d.Receipt == query))
                {
                    pending.Unconfirmed = false;
                    pending.Error = "原操作未保存，可重新预览后提交。";
                }
            }
            else draft.Error = receipt.Status switch
            {
                "pending" => "原操作仍在处理，请稍后核对",
                "rejected" => "原操作未保存，目标已变化，请重新读取",
                _ => "未找到原操作回执，保留草稿，不重复提交"
            };
        }
        catch (Exception) { draft.Error = "原目标暂不可核对，保留草稿"; }
        finally { _saving = false; _body.IsEnabled = true; UpdatePreviewButton(); }
        if (HasChanges) PreviewChanges(false); else { _copying = false; _previewing = false; Render(); }
    }

    private async Task ApplyChangesAsync(Action? after)
    {
        if (_saving) return;
        if (!_current())
        {
            _status.Text = "房间或执行端已变化，未保存。请重新打开设置。";
            Render();
            return;
        }
        _saving = true;
        _pending?.Cancel();
        _body.IsEnabled = false;
        _status.Text = "正在保存…";
        var results = new List<string>();
        var failed = new HashSet<string>();
        var revisions = new Dictionary<(string, string, string, string?), (string Original, string Current)>();
        try
        {
            foreach (var (key, draft) in _drafts.OrderBy(x => x.Key.Global).ThenBy(x => x.Key.TaskId == null).ToArray())
            {
                if (!_current()) break;
                if (failed.Contains(key.Uid) || !_drafts.ContainsKey(key)) continue;
                var groupKey = key with { TaskId = null };
                Draft? groupDraft = null;
                if (key.TaskId != null && (_type == ControlRoomType.Hoeing || _type == ControlRoomType.Pot))
                    _drafts.TryGetValue(groupKey, out groupDraft);
                var target = (key.Uid, key.Instance, key.Session, key.Group);
                var rev = RevisionFor(key, draft.Source)!;
                if (!key.Global && key.Registration == null && revisions.TryGetValue(target, out var previous))
                {
                    if (previous.Original != rev) { draft.Error = "版本已变化，请重新核对"; failed.Add(key.Uid); continue; }
                    rev = previous.Current;
                }
                var change = new RoomExecutionChange(new(_room.RoomCode, _type, key.Uid, key.Group), key.Instance, key.Session, rev,
                    key.TaskId, draft.Changes.ToDictionary(x => x.Key, x => key.Registration != null && x.Value == "继承" ? null! : x.Value),
                    Guid.NewGuid().ToString("N"), draft.Source.RelatedRooms ?? [], key.Registration, key.Global,
                    GroupRevision: key.Registration == null ? null : draft.Source.Values.Revision, GroupChanges: groupDraft?.Changes);
                draft.Receipt = draft.Source is { RoomRegistration: { } registration, Epoch: { } epoch }
                    ? new(change.OperationId, key.Instance, registration, key.Global ? "global" : key.Registration == null ? "group" : "personal",
                        key.TaskId, rev, epoch) : null;
                RoomExecutionResult result;
                try { result = await _save!(change); }
                catch (Exception) { result = new("unknown", "未确认保存结果，请核对原目标"); }
                if (result.Status != "ok" || result.Snapshot is not { } snapshot || RevisionFor(key, snapshot) is not { } newRevision
                    || snapshot.Uid != key.Uid || snapshot.InstanceId != key.Instance || snapshot.RoomCode != _room.RoomCode || snapshot.Values.Group != key.Group)
                {
                    draft.Error = result.Message;
                    draft.Unconfirmed = result.Status != "rejected";
                    if (groupDraft != null && draft.Unconfirmed)
                    {
                        groupDraft.Unconfirmed = true;
                        groupDraft.Receipt = draft.Receipt;
                        groupDraft.Error = draft.Error;
                    }
                    failed.Add(key.Uid);
                    continue;
                }
                if (!key.Global && key.Registration == null) revisions[target] = (RevisionFor(key, draft.Source)!, newRevision);
                _drafts.Remove(key);
                if (groupDraft != null) _drafts.Remove(groupKey);
                results.Add($"{NameOf(key.Uid)} · {key.Group} · {result.Message}");
                _checks[key.Uid] = CheckMember(snapshot);
                if (_snapshot is { } shown && shown.Uid == key.Uid && shown.InstanceId == key.Instance && shown.Values.Group == key.Group)
                    _snapshot = snapshot;
            }
            if (failed.Count == 0 && _ruleChanges.Count > 0 && _current() && await ApplyRulesAsync()) results.Add("房间规则已保存");
            if (failed.Count == 0 && SharedChanged && _current() && await ApplySharedAsync()) results.Add("共享设置已保存");
        }
        finally { _saving = false; _body.IsEnabled = true; UpdatePreviewButton(); }
        _status.Text = $"已确认 {results.Count} 项保存 · 待处理 {_drafts.Count + (_ruleChanges.Count == 0 ? 0 : 1) + (SharedChanged ? 1 : 0)} 项";
        if (HasChanges)
        {
            PreviewChanges(false);
            foreach (var message in results) _content.Children.Insert(0, Hint(message));
            return;
        }
        _previewing = false;
        if (after != null) after();
        else if (_refreshPending && _pending == null) RefreshAfterChange();
        else Render();
        if (_copying)
        {
            _copying = false;
            var info = new StackPanel();
            foreach (var message in results.Concat(_batchResults.Values)) info.Children.Add(Hint(message));
            Prompt("复制结果", info, ActionButton("完成", Dismiss, true));
        }
    }
}
