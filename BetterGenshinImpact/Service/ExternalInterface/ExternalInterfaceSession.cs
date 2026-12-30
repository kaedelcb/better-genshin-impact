using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoOnline;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.Instance.MessageHandlers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

/// <summary>
/// L2 会话层：每个命名管道连接一个 ext.* 会话。
/// 职责：ext.hello 握手、请求路由（按操作分发到控制/查询/事件三个平面）、
/// 幂等窗口（§3.5：命中重复键直接重放缓存响应，不再执行）。
/// 会话随连接自然消亡（ConditionalWeakTable），事件订阅由 ExternalInterfaceEventHub 按连接存活状态清理。
/// </summary>
internal sealed class ExternalInterfaceSession
{
    private static readonly ConditionalWeakTable<InstanceConnection, ExternalInterfaceSession> Sessions = new();

    /// <summary>取（或建）指定连接对应的 ext.* 会话。连接对象被回收后会话随之回收，无泄漏。</summary>
    public static ExternalInterfaceSession GetOrCreate(InstanceConnection connection)
        => Sessions.GetValue(connection, static c => new ExternalInterfaceSession(c));

    private readonly InstanceConnection _connection;
    private readonly ILogger _logger;
    private bool _helloCompleted;

    // [A3.4] 幂等窗口已上移到 JobRegistry（进程级、跨连接存活，总计划 §4.1）——
    // 断线重连后新会话重发同 key 写操作也能命中缓存响应，不再重复执行。

    /// <summary>握手响应与事件帧共用的会话 ID（GUID），重连去重挂在它上面。</summary>
    public Guid SessionId { get; } = Guid.NewGuid();

    /// <summary>本会话所属的命名管道连接（事件推送写目标）。</summary>
    public InstanceConnection Connection => _connection;

    private readonly IReadOnlyList<Core.Script.Group.ScriptGroup>? _isolatedGroups;

    internal ExternalInterfaceSession(InstanceConnection connection, IReadOnlyList<Core.Script.Group.ScriptGroup>? isolatedGroups = null)
    {
        _connection = connection;
        _isolatedGroups = isolatedGroups;
        try
        {
            _logger = System.Windows.Application.Current is App
                ? App.GetService<ILogger<ExternalInterfaceSession>>() ?? (Microsoft.Extensions.Logging.ILogger)NullLogger.Instance
                : NullLogger.Instance;
        }
        catch
        {
            _logger = NullLogger.Instance;
        }
    }

    /// <summary>路由 ext.* 请求。所有可预期的请求错误都被转换为失败响应，绝不抛出。</summary>
    public async Task<InstanceIpcEnvelope> RouteAsync(
        InstanceRequestHandler handler,
        InstanceIpcEnvelope request,
        CancellationToken cancellationToken)
    {
        try
        {
            switch (request.Operation)
            {
                case ExternalInterfaceOperations.Hello:
                    var hello = HandleHello(request);
                    _helloCompleted = true;
                    return hello;
                case ExternalInterfaceOperations.AssistantPresentation:
                    return await HandleAssistantPresentationAsync(request, cancellationToken).ConfigureAwait(false);
                case ExternalInterfaceOperations.RoomActionPeek:
                case ExternalInterfaceOperations.RoomActionAck:
                    if (!_helloCompleted)
                        return InstanceIpcEnvelope.Failure(request, "room_action_handshake_required", "房间信号需要先在本连接完成 ext.hello");
                    return HandleRoomAction(request, SessionId, cancellationToken);
                case ExternalInterfaceOperations.RoomSettingsWrite:
                    if (!RoomExecutionSettings.WritesEnabled)
                        return InstanceIpcEnvelope.Failure(request, "room_settings_rejected", "房间设置写入已停用");
                    if (!_helloCompleted || !RoomActionMailbox.IsPeerCurrent(SessionId))
                        return InstanceIpcEnvelope.Failure(request, "room_settings_peer_required", "请先连接当前执行端的 BGI");
                    break;
                case ExternalInterfaceOperations.RoomSettingsRead:
                    if (!RoomExecutionSettings.OverridesEnabled)
                        return InstanceIpcEnvelope.Failure(request, "unsupported_operation", "已切回原配置入口");
                    if (!_helloCompleted || !RoomActionMailbox.IsPeerCurrent(SessionId))
                        return InstanceIpcEnvelope.Failure(request, "room_settings_peer_required", "请先连接当前执行端的 BGI");
                    var settings = await RoomExecutionSettings.ReadAsync(request, cancellationToken).ConfigureAwait(false);
                    return RoomActionMailbox.IsPeerCurrent(SessionId) ? settings
                        : InstanceIpcEnvelope.Failure(request, "room_settings_peer_changed", "执行端连接已变化，请重新读取");
                case ExternalInterfaceOperations.HolderActionExchange:
                    if (!_helloCompleted || !RoomActionMailbox.IsPeerCurrent(SessionId))
                        return InstanceIpcEnvelope.Failure(request, "holder_action_peer_required", "仅当前本机助手连接可接收小号管理请求");
                    return HolderActionMailbox.Exchange(request, SessionId, cancellationToken);
                case ChuanSanAccountIpc.Operation:
                    if (!_helloCompleted || !RoomActionMailbox.IsPeerCurrent(SessionId))
                        return InstanceIpcEnvelope.Failure(request, "handshake_required", "请先连接当前执行端的 BGI");
                    return ChuanSanAccountIpc.Exchange(request);
                case PotRoomIpc.StartOperation:
                case PotRoomIpc.ExchangeOperation:
                case PotRoomIpc.SoloOperation:
                    if (!_helloCompleted)
                        return InstanceIpcEnvelope.Failure(request, "handshake_required", "罐子任务需要先完成 ext.hello");
                    if (request.Operation == PotRoomIpc.SoloOperation)
                        return await PotRoomIpc.SoloAsync(request, cancellationToken).ConfigureAwait(false);
                    // 同一个派工键用于启动、查询及撤销；交换不能重放首次启动响应。
                    return request.Operation == PotRoomIpc.StartOperation
                        ? PotRoomIpc.Instance.Start(request)
                        : await PotRoomIpc.Instance.ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
                case "ext.artifactsGroupPurchasing.exchange":
                case "ext.artifactsGroupPurchasing.bulkRoute":
                case ArtifactsGroupPurchasingIpc.SoloOperation:
                case ArtifactsGroupPurchasingIpc.ReleaseOperation:
                    if (!_helloCompleted)
                        return InstanceIpcEnvelope.Failure(request, "handshake_required", "团购状态需要先完成 ext.hello");
                    return request.Operation switch
                    {
                        "ext.artifactsGroupPurchasing.exchange" => ArtifactsGroupPurchasingIpc.Exchange(request),
                        ArtifactsGroupPurchasingIpc.SoloOperation => await ArtifactsGroupPurchasingIpc.SoloAsync(request, cancellationToken).ConfigureAwait(false),
                        ArtifactsGroupPurchasingIpc.ReleaseOperation => await ArtifactsGroupPurchasingIpc.ReleaseAfterManualActionAsync(request, cancellationToken).ConfigureAwait(false),
                        _ => ArtifactsGroupPurchasingIpc.BulkRoute(request)
                    };
                case ExternalInterfaceOperations.EventSubscribe:
                    return await ExternalInterfaceEventPlane.HandleSubscribeAsync(this, request, cancellationToken)
                        .ConfigureAwait(false);
                case ExternalInterfaceOperations.EventUnsubscribe:
                    return ExternalInterfaceEventPlane.HandleUnsubscribe(this, request);
            }

            // §3.5：写操作可携带 data.idempotencyKey；缺省按 requestId 自然幂等（同一信封重发去重）。
            // [A3.4] 判定在注册表（进程级，跨连接存活），TTL 30min（JobRegistry.IdempotencyWindowTtl）。
            if (ExternalInterfaceOperations.IsWriteOperation(request.Operation))
            {
                // Expiry prevents a NEW execution, not retrieval of an existing outcome.
                if (Execution.ExecutionRequestContract.Validate(request, allowExpiredReplay: true) is { } rejection) return rejection;
                if (ExternalInterfaceCommandPlane.ValidateStateContinuationRequest(request) is { } invalidContinuation)
                    return invalidContinuation;
                // 原目标已经取消过；同票据只重读其退出状态，不缓存最初的 quiesce=false。
                if (request.Operation == ExternalInterfaceOperations.TaskSuspend
                    && request.Data?["retainUntilAcknowledged"]?.Value<bool>() == true)
                    return await DispatchToPlaneAsync(handler, request, cancellationToken).ConfigureAwait(false);
                var idempotencyKey = request.Data?["idempotencyKey"]?.ToString();
                if (request.Operation == ExternalInterfaceOperations.TaskStart
                    && request.Data?["retainUntilAcknowledged"]?.Value<bool>() == true
                    && idempotencyKey is { Length: > 0 } && BgiTaskCoordinator.IsCreated
                    && BgiTaskCoordinator.Instance.TryReplayRetainedStart(idempotencyKey,
                        Execution.ExecutionRequestContract.Fingerprint(request), out var existing))
                    return ExternalInterfaceCommandPlane.MapTaskStartQueueResult(request, existing,
                        request.Data?["generation"]?.Value<int>() ?? 0);
                var windowKey = idempotencyKey is { Length: > 0 }
                    ? $"key:{idempotencyKey}"
                    : $"rid:{request.RequestId}";
                return await Execution.JobRegistry.Instance.ExecuteRequestOnceAsync(windowKey,
                    Execution.ExecutionRequestContract.Fingerprint(request), request,
                    async () => Execution.ExecutionRequestContract.Validate(request)
                        ?? await DispatchToPlaneAsync(handler, request, CancellationToken.None), cancellationToken).ConfigureAwait(false);
            }
            return await DispatchToPlaneAsync(handler, request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ArgumentException
                                          or InvalidOperationException
                                          or IOException
                                          or TimeoutException
                                          or JsonException or FormatException or OverflowException)
        {
            _logger.LogWarning(exception, "处理 ext.* 请求失败：{Operation}", request.Operation);
            return InstanceIpcEnvelope.Failure(
                request,
                "invalid_request",
                exception.GetBaseException().Message);
        }
    }

    private async Task<InstanceIpcEnvelope> HandleAssistantPresentationAsync(InstanceIpcEnvelope request, CancellationToken token)
    {
        var epoch = Execution.JobRegistry.CurrentEpoch;
        if (!_helloCompleted || _connection.ClientProcessId is not int pid
            || request.Data?["bgiEpoch"]?["processId"]?.Value<int>() != epoch.ProcessId
            || request.Data?["bgiEpoch"]?["startTicksUtc"]?.Value<long>() != epoch.StartTicksUtc
            || !InstanceBootstrap.Current.Context.IsRoot)
            return InstanceIpcEnvelope.Failure(request, "presentation_peer_changed", "请重新连接当前桌面 BGI");
        var action = request.Data?["action"]?.Value<string>() ?? "";
        return await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            return InstanceIpcEnvelope.Response(request, AssistantPresentation.Apply(pid, action));
        }, System.Windows.Threading.DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
    }

    private InstanceIpcEnvelope HandleHello(InstanceIpcEnvelope request)
    {
        // windowsSessionId/processId 报 BGI 进程自身的端点信息（与 ping 响应的 InstanceEndpoint 语义一致）。
        // 切片1审查修复：原先误传 _connection.ClientSessionId/ClientProcessId（对端助手进程的），
        // 助手 SDK 拿它与自己比对恒等 → 跨会话自检形同虚设（幸有 BGI 侧接收端守卫 fail-closed 兜底）。
        // 修正后助手侧自检真正生效，与服务端守卫形成双保险。
        var data = ExternalInterfaceProtocol.BuildHelloData(
            SessionId,
            System.Diagnostics.Process.GetCurrentProcess().SessionId,
            Environment.ProcessId);
        return InstanceIpcEnvelope.Response(request, data);
    }

    internal static InstanceIpcEnvelope HandleRoomAction(InstanceIpcEnvelope request, Guid sessionId, CancellationToken lifetime)
    {
        if (request.Operation == ExternalInterfaceOperations.RoomActionPeek)
        {
            if (!RoomActionMailbox.TryPeek(sessionId, lifetime, out var signal))
                return InstanceIpcEnvelope.Failure(request, "room_action_peer_conflict", "房间信号已有另一条本机 IPC 连接负责接收");

            var payload = signal is null ? JValue.CreateNull() : (JToken)new JObject
            {
                ["id"] = signal.Id.ToString("N"),
                ["runId"] = signal.RunId.ToString("N"),
                ["kind"] = signal.Kind,
                ["targetRoomName"] = signal.TargetRoomName is { } name ? new JValue(name) : JValue.CreateNull(),
                ["isFinalGroupStep"] = signal.IsFinalGroupStep,
                ["stopVersion"] = signal.StopVersion,
                ["jobId"] = signal.JobId is { } job ? new JValue(job.ToString("N")) : JValue.CreateNull(),
                ["submissionKey"] = signal.SubmissionKey is { } key ? new JValue(key) : JValue.CreateNull(),
                ["workflowRunId"] = signal.WorkflowRunId is { } run ? new JValue(run.ToString("N")) : JValue.CreateNull(),
                ["bgiEpoch"] = new JObject
                {
                    ["processId"] = BetterGenshinImpact.Service.Execution.JobRegistry.CurrentEpoch.ProcessId,
                    ["startTicksUtc"] = BetterGenshinImpact.Service.Execution.JobRegistry.CurrentEpoch.StartTicksUtc,
                },
            };
            return InstanceIpcEnvelope.Response(request, new JObject { ["signal"] = payload });
        }

        if (request.Data?["id"] is not { Type: JTokenType.String } idToken
            || !Guid.TryParse(idToken.Value<string>(), out var id) || id == Guid.Empty
            || request.Data?["accepted"] is not { Type: JTokenType.Boolean } acceptedToken)
            return InstanceIpcEnvelope.Failure(request, "invalid_request", "房间信号确认需要 id 与布尔值 accepted");

        return RoomActionMailbox.Acknowledge(sessionId, id, acceptedToken.Value<bool>())
            ? InstanceIpcEnvelope.Response(request, new { confirmed = true })
            : InstanceIpcEnvelope.Failure(request, "room_action_receipt_not_current", "原房间信号、接收决定或 IPC 会话已失效，未确认");
    }

    private async Task<InstanceIpcEnvelope> DispatchToPlaneAsync(
        InstanceRequestHandler handler,
        InstanceIpcEnvelope request,
        CancellationToken cancellationToken)
    {
        if (request.Operation == ExternalInterfaceOperations.RoomSettingsWrite)
            return await RoomExecutionSettings.WriteAsync(request, () => RoomExecutionSettings.WritesEnabled && RoomActionMailbox.IsPeerCurrent(SessionId),
                _isolatedGroups).ConfigureAwait(false);
        if (ExternalInterfaceQueryPlane.TryDispatch(
                handler,
                _connection,
                request,
                out var queryResponse))
        {
            return queryResponse;
        }

        return await ExternalInterfaceCommandPlane.DispatchAsync(
                handler,
                _connection,
                request,
                cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// 事件平面：订阅/退订。订阅表挂在 ExternalInterfaceEventHub（进程级单例），
/// 事件推送只在存在订阅者时运行观察器（A1：单机零感知）。
/// 切片4：订阅可携带 data.lastKnownRevision（断线重连恢复）——服务端从近因环形缓冲
/// 补发缺失事件（可续），或告知 resyncRequired 由客户端拉 ext.task.status 快照校准（不可续）。
/// </summary>
internal static class ExternalInterfaceEventPlane
{
    public static async Task<InstanceIpcEnvelope> HandleSubscribeAsync(
        ExternalInterfaceSession session,
        InstanceIpcEnvelope request,
        CancellationToken cancellationToken)
    {
        var events = ParseEventList(request);
        var hub = ExternalInterfaceEventHub.Instance;

        // 断线续传（§4.6 模块一对应实现）：先取缓冲快照并补发，再注册订阅者——
        // 与实时推送零交叠（不重）；补发快照到注册之间的新事件由客户端跳号检测 + 基线快照兜底（不丢）。
        var replayCount = 0;
        var resyncRequired = false;
        if (request.Data?["lastKnownRevision"] is { Type: JTokenType.Integer } lastKnownToken)
        {
            var lastKnown = lastKnownToken.ToObject<long>();
            bool Interested(string name) => events.Count == 0 || events.Contains(name, StringComparer.Ordinal);
            var (replayEvents, resync) = hub.GetReplayEvents(lastKnown, Interested);
            resyncRequired = resync;
            foreach (var eventData in replayEvents)
            {
                await session.Connection
                    .WriteJsonAsync(
                        InstanceIpcEnvelope.Request(ExternalInterfaceOperations.EventPush, eventData),
                        cancellationToken)
                    .ConfigureAwait(false);
                replayCount++;
            }
        }

        hub.Subscribe(session.SessionId, session.Connection, events);
        return InstanceIpcEnvelope.Response(
            request,
            new
            {
                subscribed = events.Count == 0
                    ? ExternalInterfaceEventNames.All
                    : events.ToArray(),
                currentRevision = hub.CurrentRevision,
                replayed = replayCount,
                resyncRequired,
            });
    }

    public static InstanceIpcEnvelope HandleUnsubscribe(
        ExternalInterfaceSession session,
        InstanceIpcEnvelope request)
    {
        var events = ParseEventList(request);
        ExternalInterfaceEventHub.Instance.Unsubscribe(session.SessionId, events);
        return InstanceIpcEnvelope.Response(request, new { ok = true });
    }

    /// <summary>解析 data.events；空/缺失表示"全部已知事件"。未知事件名直接忽略（宽松语义）。</summary>
    private static List<string> ParseEventList(InstanceIpcEnvelope request)
    {
        var result = new List<string>();
        if (request.Data?["events"] is not JArray array)
        {
            return result;
        }

        foreach (var token in array)
        {
            if (token.Type == JTokenType.String
                && token.ToString() is { } name
                && ExternalInterfaceEventNames.IsKnown(name)
                && !result.Contains(name, StringComparer.Ordinal))
            {
                result.Add(name);
            }
        }

        return result;
    }
}
