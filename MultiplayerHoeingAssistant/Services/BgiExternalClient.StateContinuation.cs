using System.Text.Json;

namespace MultiplayerHoeingAssistant.Services;

internal sealed class BgiStateContinuationStoppedException(string message) : OperationCanceledException(message)
{
}

public sealed partial class BgiExternalClient
{
    public const string StateContinuationCapability = "task.stateContinuation.v1";
    internal async Task<long> EnsureCoordinatedRecoveryStopAsync(OnlineHoeingBatch batch, CancellationToken ct)
    {
        if (!HasCapability("task.coordinatedRecoveryStop.v1"))
            throw new System.IO.IOException("BGI 尚不支持跨进程停止事实，等待配套执行通道");
        batch.ObserveRecoveryStopSignal();
        batch.Cts.Token.ThrowIfCancellationRequested();
        var current = ServerEpoch ?? throw new System.IO.IOException("当前 BGI 进程暂未确认");
        var fence = await ReadStateContinuationStopFenceAsync(current, ct).ConfigureAwait(false)
            ?? throw new System.IO.IOException("等待原联机请求的停止围栏");
        ct.ThrowIfCancellationRequested();
        batch.Cts.Token.ThrowIfCancellationRequested();
        if (!ViewModels.CoordinatedBatchLoop.SameEpoch(current, ServerEpoch))
            throw new System.IO.IOException("核对停止期间 BGI 已变化，保留原请求");
        var version = batch.ConfirmRecoveryStopFence(current, fence, CommandExecutor.ProbeOriginalBgiProcess);
        batch.ObserveRecoveryStopSignal();
        batch.Cts.Token.ThrowIfCancellationRequested();
        ct.ThrowIfCancellationRequested();
        batch.PersistRecovery?.Invoke();
        return version;
    }

    private readonly SemaphoreSlim _retainedStartPayloadGate = new(1, 1);
    private readonly Dictionary<(string Key, string? Epoch), (string Input, Dictionary<string, object?> Payload)> _retainedStartPayloads = new();

    internal async Task<long?> ReadStateContinuationStopVersionAsync(BgiEpoch expected,
        CancellationToken cancellationToken = default)
        => (await ReadStateContinuationStopFenceAsync(expected, cancellationToken).ConfigureAwait(false))?.Version;

    internal async Task<ManualStopFence?> ReadStateContinuationStopFenceAsync(BgiEpoch expected, CancellationToken ct)
    {
        var expectedEpoch = WorkflowStopAuthority.Epoch(expected);
        if (!HasCapability(WorkflowStopAuthority.Capability)
            || WorkflowStopAuthority.Epoch(ServerEpoch) != expectedEpoch) return null;
        var response = await SendCommandAsync(WorkflowStopAuthority.Operation, null, CommandTimeout, ct).ConfigureAwait(false);
        return WorkflowStopAuthority.Parse(response, expectedEpoch, WorkflowStopAuthority.Epoch(ServerEpoch));
    }

    private async Task<Dictionary<string, object?>> FreezeRetainedStartPayloadAsync(
        Dictionary<string, object?> payload, string? key, CancellationToken cancellationToken,
        bool useSharedTakeoverTicket = true, string? cacheEpoch = null, Func<bool>? isUnwritten = null)
    {
        if (string.IsNullOrWhiteSpace(key) || !HasCapability(StateContinuationCapability))
            throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "原请求编号或状态续办能力缺失，未发送");
        var input = JsonSerializer.Serialize(payload);
        var cacheKey = (key, cacheEpoch);
        await _retainedStartPayloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_retainedStartPayloads.TryGetValue(cacheKey, out var frozen))
            {
                RequireRetainedStartEpoch(frozen.Payload);
                if (frozen.Input == input) return new Dictionary<string, object?>(frozen.Payload);
                // 仅团购切房在确认未发送或原入队前拒绝已结清后，允许重新定位同一目标的起点。
                // 房间、配置名称、进程、停止版本等其他原始字段仍须完全一致。
                bool SameUnwrittenTarget()
                {
                    if (cacheEpoch == null || isUnwritten?.Invoke() != true) return false;
                    var previousStart = new Dictionary<string, object?>(payload);
                    foreach (var field in new[] { "expectedConfigRevision", "startFromIndex", "startFromTaskId" })
                        previousStart[field] = frozen.Payload[field];
                    return JsonSerializer.Serialize(previousStart) == frozen.Input;
                }
                if (!SameUnwrittenTarget())
                    throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "同一请求编号的任务内容已经冻结，未发送变更内容");
            }
            var epoch = RequireRetainedStartEpoch(payload);
            var stopVersion = await ReadStateContinuationStopVersionAsync(epoch, cancellationToken).ConfigureAwait(false);
            var afterStatus = RequireRetainedStartEpoch(payload);
            if (afterStatus.ProcessId != epoch.ProcessId || afterStatus.StartTicksUtc != epoch.StartTicksUtc)
                throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "状态查询期间 BGI 已变化，未重绑定原请求");
            if (stopVersion is null)
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "原 BGI 停止状态暂不可读，未发送");
            if (payload.TryGetValue("expectedStopVersion", out var expectedFence) && expectedFence is long expectedVersion
                && expectedVersion != stopVersion.Value)
                throw new BgiStateContinuationStoppedException("BGI 已收到本批之后的停止操作，原批次不得启动新任务");
            cancellationToken.ThrowIfCancellationRequested();
            var copy = new Dictionary<string, object?>(payload)
            {
                // 编排后继是新的普通任务，显式保留 null，SendCommand 不得再补入其他批次的票据。
                ["takeoverTicket"] = useSharedTakeoverTicket ? TakeoverTicket : null,
                ["expectedStopVersion"] = expectedFence is long providedVersion ? providedVersion : stopVersion.Value
            };
            if (copy.GetValueOrDefault("bgiEpoch") is null)
                copy["bgiEpoch"] = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc };
            _retainedStartPayloads[cacheKey] = (input, copy);
            return new Dictionary<string, object?>(copy);
        }
        finally { _retainedStartPayloadGate.Release(); }
    }


    // 不经远控 AsyncLocal，也不继承其他联机批次票据。verify 在停止查询及载荷冻结之后、
    // 真实发包之前最后复核房间/批次意图；写锁等待仍可撤销，发包后保留原回执观察。
    internal async Task<BgiTaskSubmitResult> SubmitRoomOrchestrationTaskAsync(RoomOrchestrationLaunch launch,
        CommandExecutor.CompletionStart start, Func<CancellationToken, Task> verify, CancellationToken ct,
        Func<bool>? canWaitForChannel = null)
    {
        while (true)
        {
            try { return await SendRoomOrchestrationTaskAsync(launch, start, verify, ct).ConfigureAwait(false); }
            catch (BgiNotSentException ex) when (launch.BeforeWriting != null
                && (ex.EvidenceCode is BgiNotSentException.ChannelNotReady or BgiNotSentException.PipeNotConnected)
                && canWaitForChannel?.Invoke() != false)
            {
                // This delay follows proof that this attempt never reached the pipe.
                try { await Task.Delay(150, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "等待通道期间已撤销，编排后继未发送");
                }
            }
        }
    }

    private async Task<BgiTaskSubmitResult> SendRoomOrchestrationTaskAsync(RoomOrchestrationLaunch launch,
        CommandExecutor.CompletionStart start, Func<CancellationToken, Task> verify, CancellationToken ct)
    {
        var key = CommandExecutor.RoomOrchestrationTaskKey(launch.IntentId);
        var payload = new Dictionary<string, object?>
        {
            ["groupName"] = start.OneDragon ? null : start.Name,
            ["configName"] = start.OneDragon ? start.Name : null,
            ["startFromIndex"] = start.Index, ["startFromTaskId"] = start.TaskId,
            ["generation"] = 0, ["idempotencyKey"] = key,
            ["expectedConfigRevision"] = start.Revision,
            ["bgiEpoch"] = new { processId = launch.Epoch.ProcessId, startTicksUtc = launch.Epoch.StartTicksUtc },
            ["expectedStopVersion"] = launch.StopVersion,
            // 冻结切房时的身份作为发送指纹，实时连接由发包前的 verify 核对。
            ["roomOrchestrationRoomIdentity"] = launch.WireRoomIdentity ?? launch.RoomIdentity,
            ["retainUntilAcknowledged"] = true,
            // SendCommandAsync 对存在的键（包括 null）不会自动补入共享票据。
            ["takeoverTicket"] = null,
        };
        try
        {
            // The wire key is stable. A newly authorized, previously unwritten attempt can target a replacement epoch.
            var cacheEpoch = launch.IsPurchase && launch.BeforeWriting is not null ? WorkflowStopAuthority.Epoch(launch.Epoch) : null;
            payload = await FreezeRetainedStartPayloadAsync(payload, key, ct, useSharedTakeoverTicket: false,
                cacheEpoch: cacheEpoch, isUnwritten: launch.IsUnwritten).ConfigureAwait(false);
            await verify(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            RequireRetainedStartEpoch(payload);
        }
        catch (BgiStateContinuationStoppedException) { throw; }
        catch (BgiNotSentException) { throw; }
        catch (Exception ex) when (launch.BeforeWriting is not null && !ct.IsCancellationRequested
            && ex is (System.IO.IOException or TimeoutException or ObjectDisposedException))
        {
            throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "发包前核对暂不可用：" + ex.Message);
        }
        catch (Exception ex)
        {
            // 本段只有查询/冻结/复核，尚未进入 task.start 发送面。
            throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "编排后继未发送：" + ex.Message);
        }

        var pipe = _pipe;
        void MarkWriting()
        {
            if (!ReferenceEquals(pipe, _pipe) || pipe is not { IsConnected: true }
                || !ViewModels.CoordinatedBatchLoop.SameEpoch(ServerEpoch, launch.Epoch))
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "写锁等待期间原 BGI 通道已变化，未发送");
            launch.BeforeWriting!();
        }

        BgiExternalResponse response;
        try
        {
            response = await SendCommandCoreAsync(ExternalOperations.TaskStart, payload, CommandTimeout,
                CancellationToken.None, beforeWriteToken: ct, onWriting: launch.BeforeWriting is null ? null : MarkWriting,
                expectedEpoch: launch.Epoch).ConfigureAwait(false);
        }
        catch (BgiNotSentException ex) when (launch.BeforeWriting is not null && !ct.IsCancellationRequested
            && ex.EvidenceCode == BgiNotSentException.LocalRequestRejected && ServerEpoch is null)
        {
            throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, ex.Message);
        }
        if (!response.Success || response.Data is null)
        {
            return new BgiTaskSubmitResult
            {
                ErrorCode = response.ErrorCode, ErrorMessage = response.ErrorMessage,
                ServerRejectedBeforeAcceptance = IsRetainedStartRejection(response, payload, launch.Epoch, key),
            };
        }
        using var doc = JsonDocument.Parse(response.Data);
        var root = doc.RootElement;
        return new BgiTaskSubmitResult
        {
            Success = true,
            Status = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String ? status.GetString() : null,
            TaskHandle = root.TryGetProperty("taskHandle", out var handle) && handle.ValueKind == JsonValueKind.String ? handle.GetString() : null,
        };
    }

    private bool IsRetainedStartRejection(BgiExternalResponse response, Dictionary<string, object?> payload,
        BgiEpoch epoch, string key)
    {
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(payload)))[..24].ToLowerInvariant();
        return BgiServerRejectionEvidence.Verify(response, ExternalOperations.TaskStart, payload,
            WorkflowStopAuthority.Epoch(epoch)!, key, fingerprint, ServerEpoch) is not null;
    }

    private BgiEpoch RequireRetainedStartEpoch(IReadOnlyDictionary<string, object?> payload)
    {
        var current = ServerEpoch ?? throw new BgiNotSentException(BgiNotSentException.ChannelNotReady,
            "原 BGI 身份暂不可读，未发送");
        if (!payload.TryGetValue("bgiEpoch", out var rawEpoch) || rawEpoch is null) return current;
        var epoch = JsonSerializer.SerializeToElement(rawEpoch);
        if (epoch.ValueKind != JsonValueKind.Object
            || !epoch.TryGetProperty("processId", out var pid) || !pid.TryGetInt32(out var processId)
            || !epoch.TryGetProperty("startTicksUtc", out var ticks) || !ticks.TryGetInt64(out var startTicks)
            || processId != current.ProcessId || startTicks != current.StartTicksUtc)
            throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected,
                "请求目标不是原 BGI 进程，未向后继进程重放");
        return new BgiEpoch { ProcessId = processId, StartTicksUtc = startTicks };
    }

    public async Task<BgiTaskQueueStatus?> QueryTaskQueueStatusByKeyAsync(string key,
        CancellationToken cancellationToken = default)
    {
        if (!HasCapability(StateContinuationCapability)) return null;
        var response = await SendCommandAsync(ExternalOperations.TaskQueueStatus,
            new { idempotencyKey = key }, CommandTimeout, cancellationToken).ConfigureAwait(false);
        return response is { Success: true, Data: not null }
            ? ParseStateContinuationQueueStatus(response.Data) : null;
    }

    internal async Task<bool> WithdrawUnacceptedPurchaseAsync(string key, BgiEpoch epoch, CancellationToken ct)
    {
        var reply = await SendCommandCoreAsync(ExternalOperations.TaskCancel, new { withdrawUnacceptedPurchase = key,
            bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc } },
            CommandTimeout, ct, expectedEpoch: epoch).ConfigureAwait(false);
        if (reply is not { Success: true, Data: { } data } || !ViewModels.CoordinatedBatchLoop.SameEpoch(epoch, ServerEpoch)) return false;
        using var body = JsonDocument.Parse(data);
        return body.RootElement.TryGetProperty("status", out var status) && status.GetString() == "purchase_withdrawn"
            && body.RootElement.TryGetProperty("purchaseKey", out var echoed) && echoed.GetString() == key;
    }

    internal Task<BgiExternalResponse> CancelOwnedTaskAsync(string taskHandle, BgiEpoch epoch, CancellationToken ct)
        => SendCommandCoreAsync(ExternalOperations.TaskCancel, new { taskHandle, ownedOnly = "v1",
            bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc } },
            CommandTimeout, ct, expectedEpoch: epoch);

    public async Task<bool> AcknowledgeTaskResultAsync(string key, string taskHandle, BgiEpoch epoch,
        CancellationToken cancellationToken = default)
    {
        if (!HasCapability(StateContinuationCapability)) return false;
        var response = await SendCommandAsync("ext.task.acknowledge", new
        {
            submissionKey = key,
            taskHandle,
            bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
            idempotencyKey = "ack/" + key
        }, CommandTimeout, cancellationToken).ConfigureAwait(false);
        return response.Success;
    }

    private static BgiTaskQueueStatus ParseStateContinuationQueueStatus(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        static string? Text(JsonElement value, string name) => value.TryGetProperty(name, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        CoordinatedHoeingEvidence? evidence = null;
        if (root.TryGetProperty("hoeingEvidence", out var item) && item.ValueKind == JsonValueKind.Object)
        {
            try
            {
                var parsed = item.Deserialize<CoordinatedHoeingEvidence>(
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (parsed?.IsValid == true) evidence = parsed;
            }
            catch (JsonException) { }
        }
        BgiEpoch? epoch = null;
        if (root.TryGetProperty("bgiEpoch", out var epochElement)
            && epochElement.ValueKind == JsonValueKind.Object
            && epochElement.TryGetProperty("processId", out var pid) && pid.TryGetInt32(out var processId)
            && epochElement.TryGetProperty("startTicksUtc", out var ticks) && ticks.TryGetInt64(out var startTicks))
            epoch = new BgiEpoch { ProcessId = processId, StartTicksUtc = startTicks };
        return new BgiTaskQueueStatus
        {
            TaskHandle = Text(root, "taskHandle"), IdempotencyKey = Text(root, "idempotencyKey"), Epoch = epoch,
            Status = Text(root, "status"), HoeingEvidence = evidence,
            ExecutionExitConfirmed = root.TryGetProperty("executionExitConfirmed", out var exited) && exited.ValueKind == JsonValueKind.True,
            Cancelled = root.TryGetProperty("cancelled", out var cancelled) && cancelled.ValueKind == JsonValueKind.True,
            ErrorCode = Text(root, "errorCode"), ErrorMessage = Text(root, "message")
        };
    }
}
