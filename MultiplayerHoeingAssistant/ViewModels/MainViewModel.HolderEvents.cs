using System.Collections.Concurrent;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private volatile HolderEventFilter? _holderTaskRules;
    private readonly SemaphoreSlim _holderEventGate = new(1, 1);

    internal sealed class HolderEventFilter
    {
        private readonly string _identity;
        private readonly HashSet<HolderRule> _rules;
        private readonly ConcurrentDictionary<string, HolderTaskEvent> _sources = new(StringComparer.Ordinal);
        internal string Room { get; }

        private HolderEventFilter(string identity, string room, HashSet<HolderRule> rules)
        {
            _identity = identity;
            Room = room;
            _rules = rules;
        }

        // 同一连接的周期同步保留在途任务。规则变化或重新入房时，旧关联和排队中的通知一起失效。
        internal static HolderEventFilter? Sync(HolderEventFilter? current, string identity, string room,
            IReadOnlyList<HolderRule>? rules)
        {
            if (rules is not { Count: > 0 }) return null;
            var active = rules.Where(r => r is { Operation: "start" or "stop", TaskType: "group" or "dragon" or "workflow",
                    When: "taskStart" or "taskSuccess" or "taskEnd" })
                .Select(r => new HolderRule(r.When, r.Operation, TaskType: r.TaskType, TaskName: r.TaskName)).ToHashSet();
            if (active.Count == 0) return null;
            return current != null && current._identity == identity && current.Room == room && current._rules.SetEquals(active)
                ? current : new HolderEventFilter(identity, room, active);
        }

        internal bool IsCurrent(HolderEventFilter? current, string? identity) =>
            ReferenceEquals(this, current) && identity == _identity;

        private bool Matches(HolderTaskEvent task, string when) => _rules.Any(r => r.When == when && r.TaskType == task.Type
            && (string.IsNullOrWhiteSpace(r.TaskName) || r.TaskName == task.Name));

        internal HolderTaskEvent? Observe(string kind, string name, string id, string phase)
        {
            if (id is not { Length: > 0 and <= 128 }) return null;
            if (phase == "start")
            {
                if (name is not { Length: > 0 and <= 256 }) return null;
                var task = new HolderTaskEvent(kind, name, id, phase);
                var sendStart = Matches(task, "taskStart");
                if (!sendStart && !Matches(task, "taskSuccess") && !Matches(task, "taskEnd")) return null;
                // 仅配置终态时也要在本地关联运行编号，开始事件不出机。
                return _sources.TryAdd(id, task) && sendStart ? task : null;
            }
            if (!_sources.TryRemove(id, out var source) || phase is not ("success" or "failed")) return null;
            return Matches(source, "taskEnd") || phase == "success" && Matches(source, "taskSuccess")
                ? source with { Phase = phase } : null;
        }
    }

    private void UpdateHolderTaskRules(SignalRClient client, string room, IReadOnlyList<HolderRule>? rules)
    {
        if (!ReferenceEquals(client, _signalRClient) || client.CurrentRoomCode != room
            || GetAssistantRoomIdentity() is not { } identity) return;
        _holderTaskRules = HolderEventFilter.Sync(_holderTaskRules, identity, room, rules);
    }

    private bool CanReportHolderTask(SignalRClient client, HolderEventFilter filter) =>
        !_disposing && IsExecutorMode && ReferenceEquals(client, _signalRClient)
        && filter.IsCurrent(_holderTaskRules, GetAssistantRoomIdentity());

    private void ObserveHolderBgiEvent(BgiExternalEvent evt)
    {
        if (evt.Payload.ValueKind != JsonValueKind.Object || evt.Epoch is not { } epoch) return;
        var job = evt.Name is BgiExternalEventNames.JobStarted or BgiExternalEventNames.JobCompleted
            or BgiExternalEventNames.JobFailed or BgiExternalEventNames.JobCancelled;
        if (!job && evt.Name is not (BgiExternalEventNames.TaskStarted or BgiExternalEventNames.TaskCompleted
            or BgiExternalEventNames.TaskFailed or BgiExternalEventNames.TaskQueueCancelled)) return;
        if (ReadBgiOnlineString(evt.Payload, job ? "jobId" : "taskHandle") is not { Length: > 0 } handle) return;
        // 桌面原生入口由 job.* 通知，协调器同时发送 task.*。二者沿用同一运行编号，重复事件只消费一次。
        var id = $"bgi/{epoch.ProcessId}/{epoch.StartTicksUtc}/{handle}";
        if (evt.Name is BgiExternalEventNames.JobStarted or BgiExternalEventNames.TaskStarted)
        {
            if (job)
            {
                if (ReadBgiOnlineString(evt.Payload, "parentJobId") is { Length: > 0 }
                    || ReadBgiOnlineString(evt.Payload, "taskId") is { Length: > 0 }
                    || ReadBgiOnlineString(evt.Payload, "name") is not { Length: > 0 } name) return;
                var kind = ReadBgiOnlineString(evt.Payload, "kind");
                if (kind is "Group" or "OneDragon") ObserveHolderTask(kind == "Group" ? "group" : "dragon", name, id, "start");
                return;
            }
            var group = ReadBgiOnlineString(evt.Payload, "groupName");
            var dragon = ReadBgiOnlineString(evt.Payload, "configName");
            if (!string.IsNullOrEmpty(group)) ObserveHolderTask("group", group, id, "start");
            else if (!string.IsNullOrEmpty(dragon)) ObserveHolderTask("dragon", dragon, id, "start");
            return;
        }
        var cancelled = evt.Name is BgiExternalEventNames.TaskQueueCancelled or BgiExternalEventNames.JobCancelled
            || evt.Payload.TryGetProperty(job ? "wasCancelled" : "cancelled", out var c) && c.ValueKind == JsonValueKind.True;
        var completed = evt.Name is BgiExternalEventNames.TaskCompleted or BgiExternalEventNames.JobCompleted;
        ObserveHolderTask("", "", id, cancelled ? "cancel" : completed ? "success" : "failed");
    }

    // 仅匹配带有运行编号的开始和终态，普通状态刷新、掉线、人工停止都不推断为完成。
    private void ObserveHolderTask(string kind, string name, string id, string phase)
    {
        try
        {
            if (_holderTaskRules is not { } filter || _signalRClient is not { } client || !CanReportHolderTask(client, filter)) return;
            if (filter.Observe(kind, name, id, phase) is { } task) _ = SendHolderEventAsync(client, filter, task);
        }
        catch (Exception ex) { AddLog("[小号管理] 任务通知未发送：" + ex.GetType().Name); }
    }

    private async Task SendHolderEventAsync(SignalRClient client, HolderEventFilter filter, HolderTaskEvent task)
    {
        await _holderEventGate.WaitAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (!CanReportHolderTask(client, filter)) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var result = await client.ManageHolderLaunchAsync(new(filter.Room, "task", Managed: true,
                TaskEvent: task), timeout.Token).ConfigureAwait(false);
            if (!result.Accepted && result.SupportsManagement) AddLog("[小号管理] " + result.Message);
        }
        catch (Exception ex) { AddLog("[小号管理] 任务通知待确认：" + ex.GetType().Name); }
        finally { _holderEventGate.Release(); }
    }
}
