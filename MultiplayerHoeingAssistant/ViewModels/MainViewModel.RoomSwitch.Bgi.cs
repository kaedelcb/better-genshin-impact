using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private static string? ReadBgiOnlineWorkflowRunId(JsonElement data, string property)
        => !data.TryGetProperty(property, out var run) || run.ValueKind == JsonValueKind.Null ? null
            : run.ValueKind == JsonValueKind.String ? run.GetString() ?? "" : "";

    private async Task<Func<CancellationToken, Task>?> CaptureManualRoomSwitchStopGuardAsync(CancellationToken ct)
    {
        if (_externalClient is not { State: BgiExternalLinkState.Ready } client
            || !client.HasCapability("execution.manualStopFence.v1")) return null;
        var epoch = client.ServerEpoch;
        async Task<long> ReadStopVersion(CancellationToken token)
        {
            if (!ReferenceEquals(client, _externalClient) || client.ServerEpoch != epoch)
                throw new OperationCanceledException("原 BGI 进程已变化", token);
            var fence = await client.SendCommandAsync("ext.execution.manualStopFence", timeout: TimeSpan.FromSeconds(2), cancellationToken: token);
            using var doc = JsonDocument.Parse(fence.Data ?? "{}");
            if (!fence.Success || !doc.RootElement.TryGetProperty("stopVersion", out var version) || !version.TryGetInt64(out var stop))
                throw new OperationCanceledException("本机停止状态无法确认", token);
            return stop;
        }
        var version = await ReadStopVersion(ct);
        return async token =>
        {
            if (await ReadStopVersion(token) != version)
                throw new OperationCanceledException("F11 已停止，未继续切房", token);
        };
    }

    private sealed record WorkflowOnlineOrigin(int Generation, string RunId, string ControlContext);
    private WorkflowOnlineOrigin? _workflowOnlineOrigin;
    private sealed record BgiRoomSignal(string Id, string RunId, string Kind, string? Target, long StopVersion,
        string? JobId, string? SubmissionKey, string? WorkflowRunId, BgiEpoch? Epoch, DateTime ReceivedAt, string? OrchestrationId = null,
        DeferredTailSwitch? Tail = null);
    private sealed record DeferredTailSwitch(Task<bool> Release, string BatchId, string Source, string TargetProfile, long StopGeneration);
    private long _tailSwitchStopGeneration;
    private readonly object _bgiRoomMailboxGate = new();
    private CancellationTokenSource? _bgiRoomMailboxCancellation;
    private BgiExternalClient? _bgiRoomMailboxPeer;
    private string? _bgiRoomMailboxSession;
    private int _bgiRoomMailboxEpoch;

    private void StartBgiRoomMailbox(BgiExternalClient client)
    {
        if (!client.HasCapability("roomAction.mailbox.v1") || client.SessionId is not { } session) return;
        CancellationTokenSource? previous;
        CancellationTokenSource cancellation;
        int epoch;
        lock (_bgiRoomMailboxGate)
        {
            if (_disposing || !ReferenceEquals(client, _externalClient) || client.State != BgiExternalLinkState.Ready) return;
            if (_bgiRoomMailboxCancellation is not null && ReferenceEquals(_bgiRoomMailboxPeer, client)
                && _bgiRoomMailboxSession == session) return;
            previous = _bgiRoomMailboxCancellation;
            cancellation = new CancellationTokenSource();
            _bgiRoomMailboxPeer = client;
            _bgiRoomMailboxSession = session;
            _bgiRoomMailboxCancellation = cancellation;
            epoch = Interlocked.Increment(ref _bgiRoomMailboxEpoch);
        }
        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { }
        ObserveOnlineTask(RunBgiRoomMailboxAsync(client, session, epoch, cancellation), "本机房间动作通道");
    }

    private void StopBgiRoomMailbox()
    {
        CancellationTokenSource? previous;
        lock (_bgiRoomMailboxGate)
        {
            Interlocked.Increment(ref _bgiRoomMailboxEpoch);
            previous = Interlocked.Exchange(ref _bgiRoomMailboxCancellation, null);
            _bgiRoomMailboxPeer = null;
            _bgiRoomMailboxSession = null;
        }
        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private bool CanAcceptNewBgiRoomSwitch()
    {
        if (RoomSwitchBlocksRoomOperations) return false;
        if (!RoomSwitchHasPendingRequest) return true;
        lock (_roomOrchestrationExecutionGate) return _pendingRoomOrchestration is not null;
    }

    private async Task RunBgiRoomMailboxAsync(BgiExternalClient client, string session, int epoch, CancellationTokenSource lifetime)
    {
        using var pumpLifetime = lifetime;
        var token = lifetime.Token;
        var bgiEpoch = client.ServerEpoch;
        var queue = Channel.CreateBounded<BgiRoomSignal>(new BoundedChannelOptions(3)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
        });
        bool Current() => !_disposing && IsExecutorMode && ReferenceEquals(_externalClient, client)
            && epoch == Volatile.Read(ref _bgiRoomMailboxEpoch) && client.ServerEpoch == bgiEpoch
            && client.SessionId == session && client.State == BgiExternalLinkState.Ready;
        // Peek and fence are reads. BGI deduplicates ACK by signal ID, session and stop version.
        async Task<BgiExternalResponse> SendMailboxCommandAsync(string operation, object? payload, CancellationToken ct)
        {
            while (Current())
            {
                ct.ThrowIfCancellationRequested();
                try { return await client.SendCommandAsync(operation, payload, TimeSpan.FromSeconds(2), ct); }
                catch (TimeoutException) { await Task.Delay(300, ct); }
            }
            throw new OperationCanceledException("原 BGI IPC 会话已结束", ct);
        }
        async Task Verify(long expected, CancellationToken ct)
        {
            var reply = await SendMailboxCommandAsync("ext.execution.manualStopFence", null, ct);
            using var status = JsonDocument.Parse(reply.Data ?? "{}");
            if (!Current() || !reply.Success || !status.RootElement.TryGetProperty("stopVersion", out var stop)
                || !stop.TryGetInt64(out var version) || version != expected)
                throw new OperationCanceledException("F11 已停止或原房间动作授权无法核对", ct);
        }

        var outstanding = 0;
        string? admittedRun = null;
        // A suspended group may resume after another group has used this same IPC session.
        var failedRuns = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var consumer = ConsumeAsync();
        var last = "";
        try
        {
            while (!token.IsCancellationRequested && Current())
            {
                var reply = await SendMailboxCommandAsync("ext.roomAction.peek", null, token);
                if (!reply.Success) throw new InvalidOperationException(reply.ErrorMessage ?? "不能读取本机房间动作");
                using var doc = JsonDocument.Parse(reply.Data ?? "{}");
                if (doc.RootElement.TryGetProperty("signal", out var item) && item.ValueKind == JsonValueKind.Object)
                {
                    string? Field(string name) => item.TryGetProperty(name, out var property)
                        && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
                    BgiEpoch? signalEpoch = CommandExecutor.TryParseEpoch(item.GetRawText(), out var pid, out var ticks)
                        ? new BgiEpoch { ProcessId = pid, StartTicksUtc = ticks } : null;
                    var signal = new BgiRoomSignal(item.GetProperty("id").GetString()!, item.GetProperty("runId").GetString()!,
                        item.GetProperty("kind").GetString()!, Field("targetRoomName"), item.GetProperty("stopVersion").GetInt64(),
                        Field("jobId"), Field("submissionKey"), Field("workflowRunId"), signalEpoch, DateTime.UtcNow);
                    if (signal.Id != last)
                    {
                        var accepted = false;
                        try
                        {
                            await Verify(signal.StopVersion, token);
                            var sameRun = admittedRun == signal.RunId;
                            var pending = Volatile.Read(ref outstanding);
                            if (TryResolveRoomOrchestrationSignal(signal.SubmissionKey, signal.WorkflowRunId, out var orchestrationId))
                            {
                                // The post-switch task is already in its target room. Explicitly choosing that
                                // same room can still use the mailbox, but must not perform an independent switch.
                                accepted = orchestrationId is not null && pending < 3
                                    && signal.Kind is "switch" or "online" or "switchOnline"
                                    && await VerifyRoomOrchestrationMailboxSignalAsync(orchestrationId, signal.WorkflowRunId,
                                        signal.JobId, signal.SubmissionKey, signal.StopVersion, signal.Epoch, signal.Kind, signal.Target, token);
                                if (accepted) signal = signal with { OrchestrationId = orchestrationId };
                            }
                            else accepted = !IsStandaloneMode && !_roomSwitchRecordUnreadable
                                && signal.Kind is "switch" or "online" or "switchOnline" && pending < 3
                                && (signal.Kind == "online" || !string.IsNullOrWhiteSpace(signal.Target))
                                && (sameRun ? !RoomSwitchBlocksRoomOperations || _changingAssistantRoom && pending > 0
                                    : signal.Kind is "switch" or "switchOnline" && pending == 0 && CanAcceptNewBgiRoomSwitch());
                            if (accepted && signal.OrchestrationId is null && signal.Kind == "switchOnline"
                                && item.TryGetProperty("isFinalGroupStep", out var final) && final.ValueKind == JsonValueKind.True
                                && signal.SubmissionKey is { } key && key.StartsWith("hoeing.v2/", StringComparison.Ordinal))
                            {
                                var targets = Application.Current.Dispatcher.Invoke(() => RoomSwitchChoices
                                    .Where(p => string.Equals(p.Name, signal.Target, StringComparison.OrdinalIgnoreCase))
                                    .Select(p => p.Id).Take(2).ToArray());
                                lock (_batchGate)
                                {
                                    accepted = false; // An unverified coordinated request must never fall back to preemption.
                                    if (targets is [var target] && CoordinatedBatchLoop.SameEpoch(bgiEpoch, signal.Epoch)
                                        && GetAssistantRoomIdentity() is { } source && _activeBatch is { } batch
                                        && batch.ControlContext == CurrentControlContext() && batch.Generation > ReadCoordinatedResetFence()
                                        && batch.ReserveTailSwitch(key, signal.JobId, signal.Epoch) is { } release)
                                    {
                                        signal = signal with { Tail = new(release, batch.BatchId, source, target,
                                            Volatile.Read(ref _tailSwitchStopGeneration)) };
                                        accepted = true;
                                    }
                                }
                            }
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                        var chainFailed = failedRuns.ContainsKey(signal.RunId);
                        if (chainFailed) accepted = false;
                        var ack = await SendMailboxCommandAsync("ext.roomAction.ack", new { id = signal.Id, accepted }, token);
                        using var ackDoc = JsonDocument.Parse(ack.Data ?? "{}");
                        if (ack.Success && ackDoc.RootElement.TryGetProperty("confirmed", out var confirmed)
                            && confirmed.ValueKind == JsonValueKind.True && Current())
                        {
                            last = signal.Id;
                            if (accepted)
                            {
                                admittedRun = signal.RunId;
                                Interlocked.Increment(ref outstanding);
                                if (!queue.Writer.TryWrite(signal))
                                {
                                    Interlocked.Decrement(ref outstanding);
                                    throw new InvalidOperationException("本机房间动作缓冲已满，未推进后续操作");
                                }
                            }
                            if (!accepted) AddLog(chainFailed ? "本机房间动作未受理：同一配置组运行的前序房间动作已失败"
                                : "本机房间动作未受理：连接、停止状态或缓冲不可用");
                        }
                        else
                        {
                            AddLog("房间动作收件回执未能核对，本机未执行该请求");
                        }
                    }
                }
                await Task.Delay(300, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { AddLog("本机房间动作通道中断，旧请求不会补跑：" + ex.Message); }
        finally
        {
            queue.Writer.TryComplete();
            await lifetime.CancelAsync();
            try { await consumer; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            Interlocked.CompareExchange(ref _bgiRoomMailboxCancellation, null, lifetime);
        }

        async Task FinishTailAsync(BgiRoomSignal signal, DeferredTailSwitch tail)
        {
            try
            {
                AddLog("配置组末步切房上线已收件，等待原批次完成并确认本机清理");
                if (!await tail.Release.WaitAsync(token))
                {
                    AddLog("末步切房未执行：原批次未确认成功、请求已替换或已有完成后切房设置");
                    return;
                }
                bool SourceStillReleased()
                {
                    lock (_batchGate) return _activeBatch is null && _lastHoeingBatchId == tail.BatchId
                        && tail.StopGeneration == Volatile.Read(ref _tailSwitchStopGeneration) && Current();
                }
                var switched = await SwitchAssistantRoomCoreAsync(tail.TargetProfile, ct => Verify(signal.StopVersion, ct),
                    tail.Source, token, stillAuthorized: SourceStillReleased); // Never preempt a newer batch.
                if (!switched.Success) throw new InvalidOperationException(switched.Message);
                async Task VerifyOnline(CancellationToken ct)
                {
                    await Verify(signal.StopVersion, ct);
                    if (tail.StopGeneration != Volatile.Read(ref _tailSwitchStopGeneration))
                        throw new OperationCanceledException("末步切房上线已停止", ct);
                }
                if (switched.Identity is null || bgiEpoch is null || !await ReportAssistantRoomChainOnlineAsync(
                    new(switched.Identity, bgiEpoch, signal.StopVersion, VerifyOnline, token), token))
                    throw new InvalidOperationException("目标房间未确认末步上线");
            }
            catch (Exception ex) { AddLog("末步切房上线已停止：" + ex.Message); }
        }

        async Task ConsumeAsync()
        {
            string? runId = null, roomIdentity = null;
            await foreach (var signal in queue.Reader.ReadAllAsync(token))
            {
                if (runId != signal.RunId)
                {
                    runId = signal.RunId;
                    roomIdentity = null;
                }
                try
                {
                    if (failedRuns.ContainsKey(signal.RunId))
                    {
                        AddLog($"本机已收件的房间动作 {signal.Kind} 已取消：同一配置组的前序动作失败");
                        continue;
                    }
                    await Verify(signal.StopVersion, token);
                    if (signal.Tail is { } tail)
                    {
                        // Do not hold the mailbox or switch gate while the original job finishes.
                        ObserveOnlineTask(FinishTailAsync(signal, tail), "配置组末步切房上线");
                        continue;
                    }
                    if (signal.OrchestrationId is { } orchestrationId)
                    {
                        if (!await VerifyRoomOrchestrationMailboxSignalAsync(orchestrationId, signal.WorkflowRunId,
                            signal.JobId, signal.SubmissionKey, signal.StopVersion, signal.Epoch, signal.Kind, signal.Target, token))
                            throw new InvalidOperationException("编排后继的原房间或停止授权已撤销");
                        if (signal.Kind is "online" or "switchOnline")
                        {
                            if (!await ReportRoomOrchestrationMailboxOnlineAsync(orchestrationId, signal.WorkflowRunId,
                                signal.JobId!, signal.SubmissionKey!, signal.StopVersion, signal.Epoch, signal.ReceivedAt, token))
                                throw new InvalidOperationException("编排后继上线受理未确认");
                        }
                        continue;
                    }
                    if (roomIdentity is not null && !IsAssistantRoomIdentityCurrent(roomIdentity))
                        throw new InvalidOperationException("前序目标房间已变化，后续房间动作未提交");
                    if (signal.Kind is "switch" or "switchOnline")
                    {
                        var profileId = Application.Current.Dispatcher.Invoke(() => RoomSwitchChoices
                            .Where(p => string.Equals(p.Name, signal.Target, StringComparison.OrdinalIgnoreCase))
                            .Select(p => p.Id).SingleOrDefault());
                        if (profileId is null) throw new InvalidOperationException("找不到唯一的目标房间档案：" + signal.Target);
                        var switched = await SwitchAssistantRoomCoreAsync(profileId, ct => Verify(signal.StopVersion, ct),
                            roomIdentity, token, preemptSourceBatch: true);
                        if (!switched.Success) throw new InvalidOperationException(switched.Message);
                        roomIdentity = switched.Identity;
                    }
                    if (signal.Kind is "online" or "switchOnline")
                    {
                        if (roomIdentity is null || !IsAssistantRoomIdentityCurrent(roomIdentity))
                            throw new InvalidOperationException("前序目标房间已变化，未提交上线");
                        if (bgiEpoch is null || !await ReportAssistantRoomChainOnlineAsync(new(roomIdentity, bgiEpoch, signal.StopVersion,
                            ct => Verify(signal.StopVersion, ct), token), token, allowBgiRestart: true))
                            throw new InvalidOperationException("目标房间未受理上线");
                    }
                }
                catch (Exception ex)
                {
                    failedRuns.TryAdd(signal.RunId, 0);
                    SetRoomSwitchStatus("本机房间动作已停止：" + ex.Message);
                    AddLog(RoomSwitchStatus);
                }
                finally { Interlocked.Decrement(ref outstanding); }
            }
        }
    }

    private async Task<bool> VerifyRoomChainOnlineFenceAsync(int generation, OnlineIntentLifecycle.RoomChainOrigin fence)
    {
        if (fence.Lifetime.IsCancellationRequested || !IsAssistantRoomIdentityCurrent(fence.RoomIdentity)) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(fence.Lifetime);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await fence.Verify(budget.Token);
            return !budget.IsCancellationRequested && IsAssistantRoomIdentityCurrent(fence.RoomIdentity)
                && ReferenceEquals(fence, _intentLifecycle.GetRoomChainOrigin(generation));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or System.IO.IOException or InvalidOperationException or JsonException)
        { return false; }
    }

    // A pending registration is replayed by the coordinator on member status reports.
    // Only a confirmed room intent can wait across BGI restarts. Never refresh a stop
    // version in a live process, or carry a stopped replacement into batch preparation.
    private async Task<(BgiEpoch? Replacement, bool Pending)> CheckRoomOnlineRestartAsync(
        int generation, OnlineIntentLifecycle.RoomChainOrigin origin)
    {
        bool StillRegistered() => origin.Registration is { } registration && registration.Uid == _config?.PlayerUid
            && string.Equals(registration.BgiPath, _config?.BgiPath, StringComparison.OrdinalIgnoreCase)
            && IsAssistantRoomIdentityCurrent(origin.RoomIdentity)
            && ReferenceEquals(origin, _intentLifecycle.GetRoomChainOrigin(generation));

        if (!StillRegistered()) return default;
        if (_externalClient is not { State: BgiExternalLinkState.Ready, ServerEpoch: { } epoch } peer)
            return (null, true);
        if (CommandExecutor.ProbeOriginalBgiProcess(origin.Epoch) != false) return default;
        if (CoordinatedBatchLoop.SameEpoch(origin.Epoch, epoch)) return (null, true); // stale handshake
        var binding = InspectTaskCenterClientBinding();
        if (binding.Failure is not null) return default;
        if (!ReferenceEquals(peer, binding.Client)) return (null, true);
        if (!peer.HasCapability("execution.manualStopFence.v1")) return default;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var stop = await peer.ReadStateContinuationStopVersionAsync(epoch, budget.Token);
            if (!StillRegistered()) return default;
            if (stop is null || !ReferenceEquals(peer, GetBoundTaskCenterClient())
                || !CoordinatedBatchLoop.SameEpoch(epoch, peer.ServerEpoch)) return (null, true);
            return stop == 0 ? (epoch, false) : default;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or System.IO.IOException or BgiNotSentException)
        {
            return (null, StillRegistered());
        }
    }

    private async Task<bool> ReportAssistantRoomChainOnlineAsync(OnlineIntentLifecycle.RoomChainOrigin fence, CancellationToken ct,
        bool allowBgiRestart = false)
    {
        if (!await _assistantRoomSwitchGate.WaitAsync(0, ct)) return false;
        try
        {
            await fence.Verify(ct);
            if (!IsAssistantRoomIdentityCurrent(fence.RoomIdentity) || _signalRClient is not { } client || AssistantRoomHasBatch()) return false;
            if (!TryEnterConfigTransferOperation("online", out var transfer)) return false;
            using var configTransfer = transfer;
            var registration = allowBgiRestart && _config is { PlayerUid: { Length: > 0 } uid, BgiPath: { Length: > 0 } path }
                ? new OnlineIntentLifecycle.ConfirmedRoomRegistration(uid, path) : null;
            var generation = _intentLifecycle.RaiseLocalIntent("command", null, null, roomChain: fence);
            if (!ReferenceEquals(_intentLifecycle.GetRoomChainOrigin(generation), fence)) return false;
            try
            {
                if (!await client.ReportRoomChainOnlineAsync(generation, ct))
                {
                    _intentLifecycle.RevokeArmedIntent(generation, "目标房间拒绝本代上线", expectedRoomChain: fence);
                    return false;
                }
                if (!await VerifyRoomChainOnlineFenceAsync(generation, fence))
                    throw new OperationCanceledException("原房间、BGI 会话或停止授权已变化", ct);
                fence.Registration = registration;
                AddLog("已确认在房间 " + client.CurrentRoomCode + " 上线（登记回执），开锄结果见联机批次记录");
                return true;
            }
            catch
            {
                // Never clear a newer generation or a batch that already accepted this one.
                if (_intentLifecycle.RevokeArmedIntent(generation, "本代切房上线回执或授权未确认", expectedRoomChain: fence)
                    && IsAssistantRoomIdentityCurrent(fence.RoomIdentity) && ReferenceEquals(client, _signalRClient))
                {
                    // Withdraw only this connection's original generation, never a new generation or room.
                    using var withdraw = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    try { await client.WithdrawRoomChainOnlineAsync(fence.RoomIdentity, generation, withdraw.Token); }
                    catch (Exception ex) { AddLog("原房间上线撤回未确认：" + ex.Message); }
                }
                throw;
            }
        }
        finally { _assistantRoomSwitchGate.Release(); }
    }
}
