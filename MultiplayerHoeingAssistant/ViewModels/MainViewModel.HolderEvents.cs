using System.Collections.Concurrent;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private sealed record HolderSource(SignalRClient Client, string Room, string Kind, string Name, string Id);
    private readonly ConcurrentDictionary<string, HolderSource> _holderSources = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _holderEventGate = new(1, 1);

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
            HolderSource? source;
            if (phase == "start")
            {
                if (_disposing || !IsExecutorMode || _signalRClient is not { IsControlRoomReady: true } client) return;
                source = new(client, client.CurrentRoomCode, kind, name, id);
                if (!_holderSources.TryAdd(id, source)) return;
            }
            else if (!_holderSources.TryRemove(id, out source) || phase == "cancel") return;
            _ = SendHolderEventAsync(source, phase);
        }
        catch (Exception ex) { AddLog("[小号管理] 任务通知未发送：" + ex.GetType().Name); }
    }

    private async Task SendHolderEventAsync(HolderSource source, string phase)
    {
        await _holderEventGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposing || !IsExecutorMode || !ReferenceEquals(_signalRClient, source.Client)
                || !source.Client.IsControlRoomReady || source.Room != source.Client.CurrentRoomCode) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var result = await source.Client.ManageHolderLaunchAsync(new(source.Room, "task", Managed: true,
                TaskEvent: new(source.Kind, source.Name, source.Id, phase)), timeout.Token).ConfigureAwait(false);
            if (!result.Accepted && result.SupportsManagement) AddLog("[小号管理] " + result.Message);
        }
        catch (Exception ex) { AddLog("[小号管理] 任务通知待确认：" + ex.GetType().Name); }
        finally { _holderEventGate.Release(); }
    }
}
