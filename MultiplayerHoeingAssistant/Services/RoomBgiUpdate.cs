using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record RoomBgiTarget(string Uid, string Instance, string Machine, string Label, bool Online);
internal sealed record RoomBgiJob(string Id, string State, string Message, bool Done, bool CanCancel);
internal sealed record RoomBgiReply(string Status, string Message, string TargetInstanceId, JsonObject? Data)
{
    internal RoomBgiJob? Job => Data?.Deserialize<RoomBgiJob>(GatewayJson.Options);
}

// 一轮固定成员和安装包。所有调用在发起窗口的 Dispatcher 上接续，成员之间独立等待。
internal sealed class RoomBgiUpdate(
    Func<RoomBgiTarget, string, object, CancellationToken, Task<RoomBgiReply>> send,
    Action<RoomBgiTarget, string> report)
{
    private readonly Dictionary<RoomBgiTarget, string> _pending = [];
    private readonly HashSet<RoomBgiTarget> _cancellable = [];
    private bool _cancelRequested;
    internal bool CanCancel => _cancellable.Count > 0;
    internal bool Pending => _pending.Count > 0;

    // 使用下载校验的同一份身份摘要。执行端独立解析自己的源，发起人不能指定下载地址。
    internal static string PackageKey(BgiRemoteUpdateInfo info) => BgiRemoteUpdateService.DownloadIdentity(info);

    internal static string? DirectoryKey(string? path) => string.IsNullOrWhiteSpace(path) ? null
        : BgiUpdateSources.Hash(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant());

    internal async Task RunAsync(IReadOnlyList<RoomBgiTarget> targets, string sourceId, string packageKey,
        bool install, bool closeBgi, CancellationToken ct)
    {
        _cancelRequested = false;
        var directories = new HashSet<(string Machine, string Directory)>();
        // 本机安装完成会重启发起助手。先把异机操作交给各自执行端，并立即跟踪已受理的成员。
        var tracking = new List<Task>();
        async Task SubmitAsync(RoomBgiTarget target)
        {
            await PrepareAsync(target);
            if (_pending.TryGetValue(target, out var id)) tracking.Add(TrackOneAsync(target, id, ct));
        }
        var localMachine = HostMachineIdentity.Current;
        await Task.WhenAll(targets.Where(t => t.Machine != localMachine).Select(SubmitAsync));
        if (!ct.IsCancellationRequested)
            await Task.WhenAll(targets.Where(t => t.Machine == localMachine).Select(SubmitAsync));
        await Task.WhenAll(tracking);

        async Task PrepareAsync(RoomBgiTarget target)
        {
            void Show(string text) => report(target, text);
            if (!target.Online) { Show("跳过 · 成员离线"); return; }
            if (string.IsNullOrWhiteSpace(target.Machine) || string.IsNullOrWhiteSpace(target.Instance))
            { Show("跳过 · 执行端身份不完整，请更新助手"); return; }
            if (_pending.ContainsKey(target)) { Show("上次操作待确认，正在核对…"); return; }
            try
            {
                Show("正在核对安装包…");
                var catalog = await send(target, "bgi.update.catalog", new { sourceId, packageKey }, ct);
                ct.ThrowIfCancellationRequested();
                if (catalog.Status != "ok" || catalog.Data is not { } data)
                { Show("未发起 · " + catalog.Message); return; }
                if (data["job"]?.Deserialize<RoomBgiJob>(GatewayJson.Options) is { Done: false } running)
                {
                    _pending[target] = running.Id;
                    Show("已有操作 · " + running.Message);
                    return;
                }
                var directory = data[install ? "installKey" : "downloadKey"]?.GetValue<string>();
                var ticket = data["ticket"]?.GetValue<string>();
                if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(ticket))
                { Show(install ? "跳过 · 未配置有效的 BGI 目录" : "跳过 · 未配置下载目录"); return; }
                if (!directories.Add((target.Machine, directory)))
                { Show("跳过 · 同一电脑的相同目录已安排更新"); return; }
                if (_cancelRequested) { Show("已取消 · 未下发"); return; }
                var id = Guid.NewGuid().ToString("N");
                _pending[target] = id;
                Show("正在下发…");
                var reply = await send(target, "bgi.update.start", new { id, ticket, install, closeBgi = install && closeBgi }, ct);
                if (reply.Status is "denied" or "rejected")
                {
                    _pending.Remove(target);
                    Show("未发起 · " + reply.Message);
                    return;
                }
                Observe(target, id, reply);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Show((_pending.ContainsKey(target) ? "待确认 · " : "未发起 · ") + ex.Message); }
        }
    }

    private bool Observe(RoomBgiTarget target, string id, RoomBgiReply reply)
    {
        if (!_pending.TryGetValue(target, out var current) || current != id) return false;
        if (reply.Status != "ok" || reply.Job is not { } job || job.Id != id)
        {
            report(target, "结果待确认 · " + reply.Message);
            return false;
        }
        if (job.Done) _pending.Remove(target);
        if (job.CanCancel && !job.Done) _cancellable.Add(target); else _cancellable.Remove(target);
        var state = job.State switch
        {
            "done" when job.Done => "已完成", "failed" => "失败", "cancelled" => "已取消",
            "installing" => "安装中", "cancelling" => "取消中", "downloading" => "下载中", _ => "已受理"
        };
        report(target, state + " · " + job.Message);
        return true;
    }

    internal async Task CheckAsync(IReadOnlyList<RoomBgiTarget> targets, CancellationToken ct)
    {
        _cancelRequested = false;
        await Task.WhenAll(targets.Select(async target =>
        {
            if (!_pending.TryGetValue(target, out var id))
            {
                try
                {
                    var last = await send(target, "bgi.update.status", new { }, ct);
                    if (last.Status != "ok" || last.Job is not { } job) { report(target, last.Message); return; }
                    _pending[target] = id = job.Id;
                    Observe(target, id, last);
                }
                catch (Exception ex) { report(target, "无法查询 · " + ex.Message); return; }
            }
            await TrackOneAsync(target, id, ct);
        }));
    }

    private async Task TrackOneAsync(RoomBgiTarget target, string id, CancellationToken ct)
    {
        var misses = 0;
        while (!ct.IsCancellationRequested && _pending.ContainsKey(target))
        {
            try
            {
                var operation = _cancelRequested && _cancellable.Remove(target) ? "bgi.update.cancel" : "bgi.update.status";
                var reply = await send(target, operation, new { id }, ct);
                if (Observe(target, id, reply)) misses = 0; else misses++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { report(target, "结果待确认 · " + ex.Message); misses++; }
            if (misses >= 3 || !_pending.ContainsKey(target)) return;
            await Task.Delay(1500, ct);
        }
    }

    internal void CancelDownloads() => _cancelRequested = true;
}

public partial class SignalRClient
{
    internal async Task<RoomBgiReply> RequestRoomBgiAsync(RoomBgiTarget target, string operation, object payload, CancellationToken ct)
    {
        if (_gateway is not { IsConnected: true } gateway || !IsControlRoomReady)
            throw new InvalidOperationException("控制房间未连接");
        var roomCode = _roomCode;
        var requestId = Guid.NewGuid().ToString("N");
        var result = new TaskCompletionSource<RoomBgiReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Receive(GatewayEnvelope env)
        {
            if (env.Name != "mistletoe.result" || env.RoomCode != roomCode || env.GetString("requestId") != requestId) return;
            if (env.Get<RoomBgiReply>("reply") is { } reply && reply.TargetInstanceId == target.Instance)
                result.TrySetResult(reply);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _connectionLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        gateway.EnvelopeReceived += Receive;
        try
        {
            var receipt = await gateway.InvokeCommandAsync("bgi.update.request", new
            {
                roomCode, targetUid = target.Uid, targetInstanceId = target.Instance, requestId,
                request = new { operation, machineId = target.Machine, payload }
            }, ct: timeout.Token);
            if (receipt.Payload?["accepted"]?.GetValue<bool>() != true) throw new IOException("服务器未确认转发");
            return await result.Task.WaitAsync(timeout.Token);
        }
        catch (GatewayErrorException ex) when (ex.Code is "unsupported_operation" or "denied" or "target_changed" or "target_offline" or "not_in_room" or "invalid_args" or "busy")
        {
            return new("rejected", ex.Code == "unsupported_operation" ? "协调服务器尚未支持 PC 房间更新" : ex.Message, target.Instance, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("执行端未及时回复，请核对连接和助手版本"); }
        finally { gateway.EnvelopeReceived -= Receive; }
    }
}
