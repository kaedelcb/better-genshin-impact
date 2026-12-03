using System.Runtime.CompilerServices;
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

    private static string DescribeRoomSignal(BgiRoomSignal signal)
    {
        var action = signal.Kind switch { "switch" => "切房", "online" => "上线", "switchOnline" => "切房并上线", _ => "未知房间动作" };
        var target = string.IsNullOrWhiteSpace(signal.Target) ? "" : $"，目标房间「{signal.Target.ReplaceLineEndings(" ")}」";
        return $"{action}{target}，请求ID={signal.Id}，配置组运行ID={signal.RunId}";
    }

    // Diagnostics follow the exact registration across callbacks, including PID reuse and coordinator replays.
    private sealed class RoomOnlineLogContext
    {
        public string? RequestId { get; init; }
        public HashSet<string> LoggedRestartChecks { get; } = new(StringComparer.Ordinal);
    }

    private readonly ConditionalWeakTable<OnlineIntentLifecycle.RoomChainOrigin, RoomOnlineLogContext> _roomOnlineLogs = new();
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
        async Task<BgiExternalResponse> SendMailboxCommandAsync(string operation, object? payload, CancellationToken ct, string? ackSignalId = null)
        {
            var loggedAckTimeout = false;
            while (Current())
            {
                ct.ThrowIfCancellationRequested();
                try { return await client.SendCommandAsync(operation, payload, TimeSpan.FromSeconds(2), ct); }
                catch (TimeoutException)
                {
                    if (!loggedAckTimeout && ackSignalId is not null)
                    {
                        loggedAckTimeout = true;
                        AddLog($"[切房上线] 等待 BGI 确认收件决定超时；将按同一请求重试回执，尚未将这条请求排入执行队列（请求ID={ackSignalId}）");
                    }
                    await Task.Delay(300, ct);
                }
            }
            throw new OperationCanceledException("原 BGI IPC 会话已结束", ct);
        }
        string? lastFailedStopCheck = null;
        async Task Verify(BgiRoomSignal signal, CancellationToken ct)
        {
            var reply = await SendMailboxCommandAsync("ext.execution.manualStopFence", null, ct);
            using var status = JsonDocument.Parse(reply.Data ?? "{}");
            string reason;
            if (!Current()) reason = "无法确认原 BGI 会话仍负责这条房间请求";
            else if (!reply.Success) reason = $"BGI 未确认手动停止状态（错误码={reply.ErrorCode ?? "未提供"}）";
            else if (!status.RootElement.TryGetProperty("stopVersion", out var stop) || !stop.TryGetInt64(out var version))
                reason = "BGI 回执未提供有效的手动停止版本";
            else if (version != signal.StopVersion) reason = $"BGI 的手动停止版本已变化（请求版本={signal.StopVersion}，实际版本={version}）";
            else return;
            if (Interlocked.Exchange(ref lastFailedStopCheck, signal.Id) != signal.Id)
                AddLog($"[切房上线] 房间请求的停止状态核对未通过。{reason}（{DescribeRoomSignal(signal)}）");
            throw new OperationCanceledException("F11 已停止或原房间动作授权无法核对", ct);
        }

        var outstanding = 0;
        string? admittedRun = null;
        // A suspended group may resume after another group has used this same IPC session.
        var failedRuns = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var consumer = ConsumeAsync();
        var last = "";
        string? lastUnconfirmedReceipt = null;
        var mailboxStage = "读取 BGI 的房间请求";
        try
        {
            while (!token.IsCancellationRequested && Current())
            {
                mailboxStage = "读取 BGI 的房间请求";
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
                        var refusal = "未能核对原 BGI 会话中的手动停止版本";
                        bool CheckAdmission(bool passed, string reason)
                        {
                            if (!passed) refusal = reason;
                            return passed;
                        }
                        mailboxStage = $"核对房间请求 {signal.Id} 的受理条件";
                        try
                        {
                            await Verify(signal, token);
                            var sameRun = admittedRun == signal.RunId;
                            var pending = Volatile.Read(ref outstanding);
                            const string queueFull = "本机正在处理或等待执行的房间请求已达上限（3 条）";
                            const string unknownAction = "助手不支持请求中的房间动作类型";
                            if (TryResolveRoomOrchestrationSignal(signal.SubmissionKey, signal.WorkflowRunId, out var orchestrationId))
                            {
                                // The post-switch task is already in its target room. Explicitly choosing that
                                // same room can still use the mailbox, but must not perform an independent switch.
                                refusal = "未找到该后继任务对应的房间编排记录";
                                accepted = orchestrationId is not null && CheckAdmission(pending < 3, queueFull)
                                    && CheckAdmission(signal.Kind is "switch" or "online" or "switchOnline", unknownAction)
                                    && CheckAdmission(await VerifyRoomOrchestrationMailboxSignalAsync(orchestrationId, signal.WorkflowRunId,
                                        signal.JobId, signal.SubmissionKey, signal.StopVersion, signal.Epoch, signal.Kind, signal.Target, token),
                                        "未能按原编排记录确认后继作业、目标房间和停止版本");
                                if (accepted) signal = signal with { OrchestrationId = orchestrationId };
                            }
                            else accepted = CheckAdmission(!IsStandaloneMode, "助手处于单机模式")
                                && CheckAdmission(!_roomSwitchRecordUnreadable, "助手无法读取上次切房记录")
                                && CheckAdmission(signal.Kind is "switch" or "online" or "switchOnline", unknownAction)
                                && CheckAdmission(pending < 3, queueFull)
                                && CheckAdmission(signal.Kind == "online" || !string.IsNullOrWhiteSpace(signal.Target), "请求缺少目标房间名称")
                                && (sameRun ? CheckAdmission(!RoomSwitchBlocksRoomOperations || _changingAssistantRoom && pending > 0,
                                        "助手仍有切房操作或切房结果待核对")
                                    : CheckAdmission(signal.Kind is "switch" or "switchOnline", "当前没有可供这次配置组运行沿用的前序切房请求，不能单独上线")
                                        && CheckAdmission(pending == 0, "先前受理的房间请求仍在处理中")
                                        && CheckAdmission(CanAcceptNewBgiRoomSwitch(), "已有切房请求或切房结果待核对"));
                            if (accepted && signal.OrchestrationId is null && signal.Kind == "switchOnline"
                                && item.TryGetProperty("isFinalGroupStep", out var final) && final.ValueKind == JsonValueKind.True
                                && signal.SubmissionKey is { } key && key.StartsWith("hoeing.v2/", StringComparison.Ordinal))
                            {
                                var targets = Application.Current.Dispatcher.Invoke(() => RoomSwitchChoices
                                    .Where(p => string.Equals(p.Name, signal.Target, StringComparison.OrdinalIgnoreCase))
                                    .Select(p => p.Id).Take(2).ToArray());
                                refusal = "未能将末步请求与原房间、当前联机批次及配置组作业对应";
                                lock (_batchGate)
                                {
                                    accepted = false; // An unverified coordinated request must never fall back to preemption.
                                    if (targets is [var target]
                                        && CheckAdmission(CoordinatedBatchLoop.SameEpoch(bgiEpoch, signal.Epoch), "末步请求的 BGI 进程身份与当前握手不匹配或未提供")
                                        && GetAssistantRoomIdentity() is { } source && _activeBatch is { } batch
                                        && CheckAdmission(batch.ControlContext == CurrentControlContext(), "正在执行的批次与当前房间连接不匹配")
                                        && CheckAdmission(batch.Generation > ReadCoordinatedResetFence(), "原批次代次未超过本机最近一次重置的代次")
                                        && batch.ReserveTailSwitch(key, signal.JobId, signal.Epoch) is { } release)
                                    {
                                        signal = signal with { Tail = new(release, batch.BatchId, source, target,
                                            Volatile.Read(ref _tailSwitchStopGeneration)) };
                                        accepted = true;
                                    }
                                }
                                if (targets.Length != 1) refusal = targets.Length == 0
                                    ? "未找到末步切房指定的房间档案" : "有多个同名房间档案，无法确定末步切房目标";
                            }
                        }
                        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
                        { refusal = "请求核对已中断。" + ex.Message; }
                        var chainFailed = failedRuns.ContainsKey(signal.RunId);
                        if (chainFailed) accepted = false;
                        mailboxStage = $"与 BGI 确认请求 {signal.Id} 的收件回执";
                        var ack = await SendMailboxCommandAsync("ext.roomAction.ack", new { id = signal.Id, accepted }, token, signal.Id);
                        using var ackDoc = JsonDocument.Parse(ack.Data ?? "{}");
                        var receiptConfirmed = ack.Success && ackDoc.RootElement.TryGetProperty("confirmed", out var confirmed)
                            && confirmed.ValueKind == JsonValueKind.True;
                        if (receiptConfirmed && Current())
                        {
                            last = signal.Id;
                            if (accepted)
                            {
                                admittedRun = signal.RunId;
                                Interlocked.Increment(ref outstanding);
                                mailboxStage = $"将已确认收件的房间请求 {signal.Id} 放入执行队列";
                                if (!queue.Writer.TryWrite(signal))
                                {
                                    Interlocked.Decrement(ref outstanding);
                                    throw new InvalidOperationException("本机房间动作缓冲已满，未推进后续操作");
                                }
                            }
                            else
                            {
                                var reason = chainFailed ? "同一配置组运行的前序房间动作已失败" : refusal;
                                AddLog($"[切房上线] 本机房间动作未受理。{reason}（{DescribeRoomSignal(signal)}，请求的停止版本={signal.StopVersion}）");
                            }
                        }
                        else if (lastUnconfirmedReceipt != signal.Id)
                        {
                            lastUnconfirmedReceipt = signal.Id;
                            var reason = !ack.Success ? $"BGI 未确认收件决定，错误码={ack.ErrorCode ?? "未提供"}"
                                : receiptConfirmed ? "收到回执时原 BGI 会话已失效" : "BGI 回执缺少有效的确认标记";
                            AddLog($"[切房上线] 房间动作收件回执未能核对，本机此次未将请求排入执行队列。{reason}（{DescribeRoomSignal(signal)}）");
                        }
                    }
                }
                await Task.Delay(300, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AddLog($"[切房上线] 本机房间动作通道中断，旧请求不会补跑。中断步骤为{mailboxStage}（原 BGI PID={bgiEpoch?.ProcessId.ToString() ?? "未确认"}）。{ex.GetType().Name}：{ex.Message}");
        }
        finally
        {
            queue.Writer.TryComplete();
            await lifetime.CancelAsync();
            try { await consumer; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            Interlocked.CompareExchange(ref _bgiRoomMailboxCancellation, null, lifetime);
        }

        OnlineIntentLifecycle.RoomChainOrigin OnlineOrigin(BgiRoomSignal signal, string room, BgiEpoch process, Func<CancellationToken, Task> verify)
        {
            var origin = new OnlineIntentLifecycle.RoomChainOrigin(room, process, signal.StopVersion, verify, token);
            _roomOnlineLogs.Add(origin, new() { RequestId = signal.Id });
            return origin;
        }

        async Task FinishTailAsync(BgiRoomSignal signal, DeferredTailSwitch tail)
        {
            var stage = "等待原批次完成并确认本机清理";
            var context = $"{DescribeRoomSignal(signal)}，原批次ID={tail.BatchId}";
            try
            {
                AddLog($"[切房上线] 配置组末步切房上线已收件，{stage}（{context}）");
                if (!await tail.Release.WaitAsync(token))
                {
                    AddLog($"[切房上线] 末步切房未执行。原批次没有放行这条末步请求，助手未向目标房间登记上线（{context}）");
                    return;
                }
                bool SourceStillReleased()
                {
                    lock (_batchGate) return _activeBatch is null && _lastHoeingBatchId == tail.BatchId
                        && tail.StopGeneration == Volatile.Read(ref _tailSwitchStopGeneration) && Current();
                }
                stage = "原批次已放行，正在切换目标房间";
                var switched = await SwitchAssistantRoomCoreAsync(tail.TargetProfile, ct => Verify(signal, ct),
                    tail.Source, token, stillAuthorized: SourceStillReleased); // Never preempt a newer batch.
                if (!switched.Success) throw new InvalidOperationException(switched.Message);
                async Task VerifyOnline(CancellationToken ct)
                {
                    await Verify(signal, ct);
                    if (tail.StopGeneration != Volatile.Read(ref _tailSwitchStopGeneration))
                        throw new OperationCanceledException("末步切房上线已停止", ct);
                }
                stage = switched.Identity is null ? "切房返回成功，但未取得目标房间的连接身份，上线未提交"
                    : bgiEpoch is null ? "目标房间已就绪，但未取得原 BGI 进程身份，上线未提交" : "已在目标房间，正在核对上线登记";
                if (switched.Identity is null || bgiEpoch is null || !await ReportAssistantRoomChainOnlineAsync(
                    OnlineOrigin(signal, switched.Identity, bgiEpoch, VerifyOnline), token))
                    throw new InvalidOperationException("末步上线登记未完成，原因见前面的切房上线记录");
            }
            catch (Exception ex) { AddLog($"[切房上线] 末步切房上线已停止。最后步骤为{stage}（{context}）。{ex.GetType().Name}：{ex.Message}"); }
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
                var stage = "核对原 BGI 会话的手动停止版本";
                try
                {
                    if (failedRuns.ContainsKey(signal.RunId))
                    {
                        AddLog($"[切房上线] 已收件的房间请求已取消。该配置组运行的前序房间动作已失败（{DescribeRoomSignal(signal)}）");
                        continue;
                    }
                    if (signal.Tail is null) AddLog($"[切房上线] 本机助手已开始处理收件队列中的请求（{DescribeRoomSignal(signal)}）");
                    await Verify(signal, token);
                    if (signal.Tail is { } tail)
                    {
                        // Do not hold the mailbox or switch gate while the original job finishes.
                        ObserveOnlineTask(FinishTailAsync(signal, tail), "配置组末步切房上线");
                        continue;
                    }
                    if (signal.OrchestrationId is { } orchestrationId)
                    {
                        stage = $"核对房间编排 {orchestrationId} 的后继作业、目标房间和停止版本";
                        if (!await VerifyRoomOrchestrationMailboxSignalAsync(orchestrationId, signal.WorkflowRunId,
                            signal.JobId, signal.SubmissionKey, signal.StopVersion, signal.Epoch, signal.Kind, signal.Target, token))
                            throw new InvalidOperationException("编排后继的原房间或停止授权已撤销");
                        if (signal.Kind is "online" or "switchOnline")
                        {
                            stage = $"在编排 {orchestrationId} 的目标房间登记后继作业上线";
                            if (!await ReportRoomOrchestrationMailboxOnlineAsync(orchestrationId, signal.WorkflowRunId,
                                signal.JobId!, signal.SubmissionKey!, signal.StopVersion, signal.Epoch, signal.ReceivedAt, token))
                                throw new InvalidOperationException("编排后继上线受理未确认");
                            AddLog($"[切房上线] 目标房间已确认编排后继作业的上线登记（{DescribeRoomSignal(signal)}，编排ID={orchestrationId}）");
                        }
                        else AddLog($"[切房上线] 编排后继作业已在目标房间，本次切房请求已核对（{DescribeRoomSignal(signal)}，编排ID={orchestrationId}）");
                        continue;
                    }
                    stage = "核对同一配置组前一次切房后的房间连接";
                    if (roomIdentity is not null && !IsAssistantRoomIdentityCurrent(roomIdentity))
                        throw new InvalidOperationException("前序目标房间已变化，后续房间动作未提交");
                    if (signal.Kind is "switch" or "switchOnline")
                    {
                        stage = "按名称查找目标房间档案";
                        var profileId = Application.Current.Dispatcher.Invoke(() => RoomSwitchChoices
                            .Where(p => string.Equals(p.Name, signal.Target, StringComparison.OrdinalIgnoreCase))
                            .Select(p => p.Id).SingleOrDefault());
                        if (profileId is null) throw new InvalidOperationException("找不到唯一的目标房间档案：" + signal.Target);
                        stage = "从原房间切换到目标房间";
                        var switched = await SwitchAssistantRoomCoreAsync(profileId, ct => Verify(signal, ct),
                            roomIdentity, token, preemptSourceBatch: true);
                        if (!switched.Success) throw new InvalidOperationException(switched.Message);
                        roomIdentity = switched.Identity;
                        AddLog($"[切房上线] {switched.Message}（{DescribeRoomSignal(signal)}）");
                    }
                    if (signal.Kind is "online" or "switchOnline")
                    {
                        stage = "核对目标房间连接后登记上线";
                        if (roomIdentity is null || !IsAssistantRoomIdentityCurrent(roomIdentity))
                            throw new InvalidOperationException("前序目标房间已变化，未提交上线");
                        if (bgiEpoch is null) stage = "目标房间连接已核对，但未取得原 BGI 进程身份，上线未提交";
                        if (bgiEpoch is null || !await ReportAssistantRoomChainOnlineAsync(OnlineOrigin(signal, roomIdentity, bgiEpoch,
                            ct => Verify(signal, ct)), token, allowBgiRestart: true))
                            throw new InvalidOperationException("本次上线登记未完成，原因见前面的切房上线记录");
                    }
                }
                catch (Exception ex)
                {
                    failedRuns.TryAdd(signal.RunId, 0);
                    SetRoomSwitchStatus("本机房间动作已停止：" + ex.Message);
                    AddLog($"[切房上线] 本机房间动作已停止。最后步骤为{stage}（{DescribeRoomSignal(signal)}）。{ex.GetType().Name}：{ex.Message}");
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
        var log = _roomOnlineLogs.GetValue(origin, static _ => new());
        BgiEpoch? observed = null;
        void LogCheck(string fact, string? detail = null)
        {
            // A coordinator replay can revisit the same checks on every status report.
            lock (log.LoggedRestartChecks)
                if (!log.LoggedRestartChecks.Add(fact)) return;
            static string ProcessLabel(BgiEpoch? process) => process is null ? "未核验" : $"PID={process.ProcessId} / 启动标记={process.StartTicksUtc}";
            AddLog($"[切房上线] {fact}{detail}（请求ID={log.RequestId ?? "未提供"}，上线代次={generation}，原 BGI {ProcessLabel(origin.Epoch)}，本次握手的 BGI {ProcessLabel(observed)}）");
        }
        bool StillRegistered()
        {
            string reason;
            if (origin.Registration is not { } registration) reason = "本次上线没有可用于重启接续的已确认登记";
            else if (registration.Uid != _config?.PlayerUid) reason = "本机玩家与上线登记不一致";
            else if (!string.Equals(registration.BgiPath, _config?.BgiPath, StringComparison.OrdinalIgnoreCase)) reason = "本机 BGI 路径与上线登记不一致";
            else if (!IsAssistantRoomIdentityCurrent(origin.RoomIdentity)) reason = "无法确认当前连接仍属于登记时的房间";
            else if (!ReferenceEquals(origin, _intentLifecycle.GetRoomChainOrigin(generation))) reason = "本机当前上线记录与这次登记的代次或来源不符";
            else return true;
            LogCheck("未按 BGI 重启接续。" + reason);
            return false;
        }

        if (!StillRegistered()) return default;
        if (_externalClient is not { State: BgiExternalLinkState.Ready, ServerEpoch: { } epoch } peer)
        {
            LogCheck("保留上线登记，等待 BGI 连接就绪并提供进程身份");
            return (null, true);
        }
        observed = epoch;
        var originalAlive = CommandExecutor.ProbeOriginalBgiProcess(origin.Epoch);
        if (originalAlive != false)
        {
            LogCheck(originalAlive == true ? "原 BGI 仍在运行，不能按重启接续" : "无法确认原 BGI 是否已退出，不能按重启接续");
            return default;
        }
        if (CoordinatedBatchLoop.SameEpoch(origin.Epoch, epoch))
        {
            LogCheck("原 BGI 已退出，但连接握手仍报告旧进程。保留上线登记，等待新进程身份");
            return (null, true);
        }
        var binding = InspectTaskCenterClientBinding();
        if (binding.Failure is not null)
        {
            LogCheck("新 BGI 未通过本机执行身份核验，不能接续。", binding.Failure);
            return default;
        }
        if (!ReferenceEquals(peer, binding.Client))
        {
            LogCheck("本次握手的 BGI 连接尚未确认为本机执行端，保留上线登记");
            return (null, true);
        }
        if (!peer.HasCapability("execution.manualStopFence.v1"))
        {
            LogCheck("新 BGI 未声明手动停止状态查询能力，不能接续");
            return default;
        }
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var stop = await peer.ReadStateContinuationStopVersionAsync(epoch, budget.Token);
            if (!StillRegistered()) return default;
            if (stop is null || !ReferenceEquals(peer, GetBoundTaskCenterClient())
                || !CoordinatedBatchLoop.SameEpoch(epoch, peer.ServerEpoch))
            {
                LogCheck(stop is null ? "未读到新 BGI 的有效停止版本，保留上线登记"
                    : "读取停止版本后未能再次核对同一 BGI 连接和进程，保留上线登记");
                return (null, true);
            }
            LogCheck(stop == 0 ? "原 BGI 已退出，新 BGI 身份已核对，停止版本为 0。接续条件已确认，继续核对批次"
                : "新 BGI 已有手动停止记录，不能沿用上次上线登记。", stop == 0 ? null : $"停止版本={stop}");
            return stop == 0 ? (epoch, false) : default;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or System.IO.IOException or BgiNotSentException)
        {
            var pending = StillRegistered();
            if (pending) LogCheck("查询新 BGI 停止版本时中断，保留上线登记。", ex.GetType().Name);
            return (null, pending);
        }
    }

    private async Task<bool> ReportAssistantRoomChainOnlineAsync(OnlineIntentLifecycle.RoomChainOrigin fence, CancellationToken ct,
        bool allowBgiRestart = false)
    {
        _roomOnlineLogs.TryGetValue(fence, out var log);
        var source = $"请求ID={log?.RequestId ?? "未提供"}，BGI PID={fence.Epoch.ProcessId}，请求的停止版本={fence.StopVersion}";
        bool NotSubmitted(string reason)
        {
            AddLog($"[切房上线] 本机未提交上线登记。{reason}（{source}）");
            return false;
        }
        if (!await _assistantRoomSwitchGate.WaitAsync(0, ct)) return NotSubmitted("另一个房间操作正在进行");
        try
        {
            await fence.Verify(ct);
            if (!IsAssistantRoomIdentityCurrent(fence.RoomIdentity)) return NotSubmitted("未能核对登记请求对应的目标房间连接");
            if (_signalRClient is not { } client) return NotSubmitted("助手没有目标房间的服务器连接");
            if (AssistantRoomHasBatch()) return NotSubmitted("本机联机批次、接管或清理工作尚未确认结清");
            if (!TryEnterConfigTransferOperation("online", out var transfer)) return NotSubmitted(ConfigTransferBlockedMessage);
            using var configTransfer = transfer;
            var registration = allowBgiRestart && _config is { PlayerUid: { Length: > 0 } uid, BgiPath: { Length: > 0 } path }
                ? new OnlineIntentLifecycle.ConfirmedRoomRegistration(uid, path) : null;
            var generation = _intentLifecycle.RaiseLocalIntent("command", null, null, roomChain: fence);
            if (!ReferenceEquals(_intentLifecycle.GetRoomChainOrigin(generation), fence)) return NotSubmitted($"本机上线代次 {generation} 未绑定这条切房请求");
            var target = $"房间 {client.CurrentRoomCode}，上线代次={generation}，{source}";
            var stage = "获取目标房间的上线登记回执";
            try
            {
                if (!await client.ReportRoomChainOnlineAsync(generation, ct))
                {
                    _intentLifecycle.RevokeArmedIntent(generation, "目标房间拒绝本代上线", expectedRoomChain: fence);
                    AddLog($"[切房上线] 目标房间已拒绝此次上线登记（{target}）");
                    return false;
                }
                stage = "目标房间已确认登记，复核登记对应的房间连接、BGI 会话和停止版本";
                if (!await VerifyRoomChainOnlineFenceAsync(generation, fence))
                    throw new OperationCanceledException("原房间、BGI 会话或停止授权已变化", ct);
                fence.Registration = registration;
                AddLog($"[切房上线] 已确认在房间 {client.CurrentRoomCode} 上线（登记回执，上线代次={generation}，{source}），开锄结果见联机批次记录");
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
                    catch (Exception ex) { AddLog($"[切房上线] 原房间上线撤回未确认，服务器是否保留这次登记仍待核对（{target}）。{ex.GetType().Name}：{ex.Message}"); }
                }
                AddLog($"[切房上线] 上线登记核对中断。最后步骤为{stage}（{target}）");
                throw;
            }
        }
        finally { _assistantRoomSwitchGate.Release(); }
    }
}
