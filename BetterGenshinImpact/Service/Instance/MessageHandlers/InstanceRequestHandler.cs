using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoOnline;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.Service.Execution;
using FriendshipProgress = BetterGenshinImpact.GameTask.AutoFriendship.FriendshipProgress;
using TaskRunResult = BetterGenshinImpact.GameTask.TaskRunResult;

namespace BetterGenshinImpact.Service.Instance.MessageHandlers;

/// <summary>
/// 负责分发和处理 JSON 格式的实例 IPC 请求。
/// 连接建立、重连与关闭仍由 <see cref="InstanceService"/> 编排，本类只处理消息语义。
/// </summary>
internal sealed class InstanceRequestHandler
{
    private static readonly TimeSpan ForwardRequestTimeout = TimeSpan.FromSeconds(5);

    private readonly InstanceContext _context;
    private readonly InstanceMessageState _state;
    private readonly RelativeMouseMessageHandler _relativeMouseMessageHandler;
    private readonly Action<string[]> _enqueueActivation;
    private readonly Action<WebViewMessage> _dispatchWebViewMessage;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, InstanceIpcEnvelope> _activationResponses = new();
    /// <summary>最近一次执行过的独立任务名（30 秒内保留，用于助手检测"联机锄地上线"等轻量任务）。</summary>
    private string? _recentTaskName;
    private DateTime _recentTaskNameTime = DateTime.MinValue;
    // [切片7] _lastExecutedTask（task.start generation+name 幂等去重）已迁入 BgiTaskCoordinator
    // （进程级单例，v2 handler 查询/登记改走协调器，检查与登记的位置、时机、语义逐字等价）。

    internal InstanceRequestHandler(
        InstanceContext context,
        InstanceMessageState state,
        RelativeMouseMessageHandler relativeMouseMessageHandler,
        Action<string[]> enqueueActivation,
        Action<WebViewMessage> dispatchWebViewMessage,
        ILogger logger)
    {
        _context = context;
        _state = state;
        _relativeMouseMessageHandler = relativeMouseMessageHandler;
        _enqueueActivation = enqueueActivation;
        _dispatchWebViewMessage = dispatchWebViewMessage;
        _logger = logger;
    }

    /// <summary>
    /// 将请求路由到对应处理方法，并把可预期的请求错误转换为失败响应。
    /// </summary>
    internal async Task<InstanceIpcEnvelope?> HandleAsync(
        InstanceConnection connection,
        InstanceIpcEnvelope request,
        CancellationToken cancellationToken)
    {
        try
        {
            // [跨会话守卫] 命名管道按用户 SID 隔离，同 SID 多 Windows 会话时其他会话的
            // 助手/脚本也能连上本实例的管道。控制类与查询类操作只允许同一 Windows 会话
            // 的客户端（连接建立时已通过 GetNamedPipeClientProcessId + ProcessIdToSessionId
            // 捕获 ClientSessionId）；捕获失败（null）时 fail-closed，与助手端 Unknown 降级语义一致。
            if (IsSessionGuardedOperation(request.Operation)
                && !IsTrustedSessionClient(connection))
            {
                _logger.LogWarning(
                    "拒绝跨会话实例 IPC 请求：op={Operation} clientSession={ClientSession} serverSession={ServerSession}",
                    request.Operation,
                    connection.ClientSessionId,
                    _context.WindowsSessionId);
                return InstanceIpcEnvelope.Failure(
                    request,
                    "cross_session_rejected",
                    $"跨会话请求被拒绝（clientSession={connection.ClientSessionId?.ToString() ?? "unknown"}，serverSession={_context.WindowsSessionId}）");
            }

            CoordinatedAssistantRecovery.ObserveCheckpoint(connection.ClientProcessId, connection.ClientSessionId,
                request.Data?["assistantRecovery"] as JObject);

            // [切片1·挂载点①] ext.* 统一分发到模块一 ExternalInterfaceSession（v2 的 22 个操作走原 switch，逐字节不变）
            if (request.Operation.StartsWith(ExternalInterfaceOperations.Prefix, StringComparison.Ordinal))
            {
                var response = await ExternalInterfaceSession.GetOrCreate(connection)
                    .RouteAsync(this, request, cancellationToken)
                    .ConfigureAwait(false);
                if (response.Success == false && request.Operation == ExternalInterfaceOperations.TaskStart
                    && request.Data?["hoeingBatchId"] is JValue { Value: string batchId })
                {
                    var disposition = response.Data?["executionDisposition"] is JValue { Value: "server_rejected_before_acceptance" }
                        ? "启动请求在入队前被拒绝，本次没有执行" : "启动请求未获受理确认";
                    _logger.LogWarning("[联机锄地] 批次 {BatchId} 的{Disposition:l}。原因：{Reason}（错误码 {Code}，请求 {RequestId:N}）。",
                        batchId, disposition, response.ErrorMessage, response.ErrorCode, request.RequestId);
                }
                return response;
            }

            return request.Operation switch
            {
                InstanceOperations.Ping => InstanceIpcEnvelope.Response(
                    request,
                    _context.ToEndpoint()),
                InstanceOperations.ConnectionOpen =>
                    await HandleConnectionOpenAsync(
                        connection,
                        request,
                        cancellationToken).ConfigureAwait(false),
                InstanceOperations.ActivationDispatch => HandleActivationDispatch(
                    connection,
                    request),
                InstanceOperations.RelativeMouseSubscribe =>
                    _relativeMouseMessageHandler.HandleSubscribe(connection, request),
                InstanceOperations.RelativeMouseUnsubscribe =>
                    _relativeMouseMessageHandler.HandleUnsubscribe(connection, request),
                InstanceOperations.WebViewList => HandleWebViewList(connection, request),
                InstanceOperations.WebViewSend =>
                    await HandleWebViewSendAsync(
                        connection,
                        request,
                        cancellationToken).ConfigureAwait(false),
                InstanceOperations.WebViewMessage => HandleWebViewMessage(connection, request),
                InstanceOperations.TaskStop => HandleTaskStop(connection, request),
                InstanceOperations.TaskStart => await HandleTaskStart(connection, request),
                InstanceOperations.TaskStatus => HandleTaskStatus(connection, request),

                InstanceOperations.ConfigList => HandleConfigList(connection, request),
                InstanceOperations.ExecuteHotkey => await HandleExecuteHotkey(connection, request),
                InstanceOperations.CloseGame => HandleCloseGame(connection, request),
                InstanceOperations.SetTaskEnabled => await HandleSetTaskEnabled(connection, request),
                InstanceOperations.TaskSuspend => await HandleTaskSuspend(connection, request),
                InstanceOperations.TaskResume => await HandleTaskResume(connection, request),
                // 远程配置组编辑（remote-config-group-edit 契约 §2）
                InstanceOperations.ConfigPullGroup => HandleConfigPullGroup(connection, request),
                InstanceOperations.ConfigOpenRemoteEditor => HandleConfigOpenRemoteEditor(connection, request),
                InstanceOperations.ConfigRemoteEditorResult => HandleConfigRemoteEditorResult(connection, request),
                InstanceOperations.ConfigApplyGroup => await HandleConfigApplyGroup(connection, request),
                InstanceOperations.ConfigAbortRemoteEditor => HandleConfigAbortRemoteEditor(connection, request),
                _ => InstanceIpcEnvelope.Failure(
                    request,
                    "unsupported_operation",
                    $"不支持的实例 IPC 操作：{request.Operation}")
            };

            // TODO: 多实例独立任务入口预留。
            // 后续在此增加目标实例选择、任务下发与状态回传。
            // 当前版本不注册任何 task.* 操作。
        }
        catch (Exception exception) when (exception is ArgumentException
                                          or InvalidOperationException
                                          or IOException
                                          or TimeoutException
                                          or JsonException)
        {
            _logger.LogWarning(exception, "处理实例 IPC 请求失败：{Operation}", request.Operation);
            return InstanceIpcEnvelope.Failure(
                request,
                "invalid_request",
                exception.GetBaseException().Message);
        }
    }

    /// <summary>
    /// 跨会话守卫拦截的操作集合：控制类指令（任务/热键/关游戏/配置下发）+ 状态查询。
    /// 实例间内部通信（connection.open / activation.dispatch / webview.* / relativeMouse.*）不在此列。
    /// </summary>
    private static bool IsSessionGuardedOperation(string operation) =>
        operation.StartsWith(ExternalInterfaceOperations.Prefix, StringComparison.Ordinal)
        || operation is
        InstanceOperations.TaskStart
        or InstanceOperations.TaskStop
        or InstanceOperations.TaskSuspend
        or InstanceOperations.TaskResume
        or InstanceOperations.ExecuteHotkey
        or InstanceOperations.CloseGame
        or InstanceOperations.SetTaskEnabled
        or InstanceOperations.ConfigApplyGroup
        or InstanceOperations.ConfigOpenRemoteEditor
        or InstanceOperations.ConfigPullGroup
        or InstanceOperations.ConfigAbortRemoteEditor
        or InstanceOperations.TaskStatus
        or InstanceOperations.ConfigList
        or InstanceOperations.Ping;

    /// <summary>客户端 SessionId 已捕获且与本实例一致才可信；null（P/Invoke 失败）视为不可信，fail-closed。</summary>
    private bool IsTrustedSessionClient(InstanceConnection connection) =>
        connection.ClientSessionId is { } clientSessionId
        && clientSessionId == _context.WindowsSessionId;

    /// <summary>
    /// 激活消息按 RequestId 去重，避免管道重试导致主窗口被重复激活。
    /// </summary>
    internal InstanceIpcEnvelope HandleActivationDispatch(
        InstanceConnection connection,
        InstanceIpcEnvelope request)
    {
        if (_context.InstanceType == BetterGiInstanceType.Primary
            || connection.RemoteEndpoint?.InstanceType != BetterGiInstanceType.Primary)
        {
            throw new InvalidOperationException("只有根实例可以向 BetterGI 客户端分发激活消息。");
        }

        if (_activationResponses.TryGetValue(request.RequestId, out var cachedResponse))
        {
            return cachedResponse;
        }

        var activation =
            request.Data?.ToObject<ActivationDispatchRequest>(InstanceIpcProtocol.Serializer)
            ?? throw new ArgumentException("激活请求缺少命令行参数。");
        _enqueueActivation(activation.Arguments);
        return CacheActivationResponse(
            request.RequestId,
            InstanceIpcEnvelope.Response(request));
    }

    /// <summary>
    /// 校验子实例身份和启动记录后，将当前连接登记为有效子连接。
    /// v2 不再校验父实例 ID 或启动记录，而是使用根管道客户端的真实 PID 和 Session。
    /// </summary>
    internal async Task<InstanceIpcEnvelope> HandleConnectionOpenAsync(
        InstanceConnection connection,
        InstanceIpcEnvelope request,
        CancellationToken cancellationToken)
    {
        if (_context.InstanceType != BetterGiInstanceType.Primary)
        {
            throw new InvalidOperationException("只有根实例可以接受客户端连接登记。");
        }
        if (connection.RemoteEndpoint is not null)
        {
            throw new InvalidOperationException("当前管道连接已经完成登记。");
        }
        if (connection.ClientProcessId is not { } processId
            || connection.ClientSessionId is not { } sessionId)
        {
            throw new InvalidOperationException("无法取得命名管道客户端的进程或 Session 信息。");
        }

        var open =
            request.Data?.ToObject<ConnectionOpenRequest>(InstanceIpcProtocol.Serializer)
            ?? throw new ArgumentException("连接登记请求缺少数据。");
        if (open.RequestedType == BetterGiInstanceType.WebView)
        {
            // 实例名只用于识别和展示，不在这里判重：同名互斥由实例名互斥体保证。
            // 应用内重启时旧连接可能还没被清理，在这里判重会误拒新进程
            var instanceName = WebViewInstanceStore.TryNormalizeName(open.InstanceName, out var normalizedName, out _)
                ? normalizedName
                : null;
            var endpoint = CreateEndpoint(
                BetterGiInstanceType.WebView,
                processId,
                sessionId,
                instanceName);
            connection.RemoteEndpoint = endpoint;
            RegisteredInstanceConnection? replaced = null;
            lock (_state.RegistrationLock)
            {
                if (_state.WebViewConnectionsByProcessId.TryGetValue(
                        processId,
                        out var existing)
                    && !ReferenceEquals(existing.Connection, connection))
                {
                    replaced = existing;
                }
                _state.WebViewConnectionsByProcessId[processId] =
                    new RegisteredInstanceConnection(endpoint, connection);
            }
            if (replaced is not null)
            {
                _ = replaced.Connection.DisposeAsync().AsTask();
            }

            _logger.LogInformation(
                "WebView 已连接根实例：名称 {InstanceName}，进程 {ProcessId}，Session {SessionId}",
                instanceName ?? "(无)",
                processId,
                sessionId);
            return CreateOpenResponse(
                request,
                ConnectionOpenDisposition.Accepted,
                BetterGiInstanceType.WebView);
        }

        if (open.RequestedType == BetterGiInstanceType.ChildSession
            && sessionId == _context.WindowsSessionId)
        {
            throw new InvalidOperationException(
                "ChildSession 不能与根实例位于相同 Windows Session。");
        }

        if (sessionId == _context.WindowsSessionId)
        {
            if (_activationResponses.TryGetValue(request.RequestId, out var cachedResponse))
            {
                return cachedResponse;
            }

            _enqueueActivation(open.Arguments);
            return CacheActivationResponse(
                request.RequestId,
                CreateOpenResponse(
                    request,
                    ConnectionOpenDisposition.ActivationForwarded,
                    BetterGiInstanceType.Primary));
        }

        RegisteredInstanceConnection? duplicate;
        RegisteredInstanceConnection? replacedConnection = null;
        var childEndpoint = CreateEndpoint(
            BetterGiInstanceType.ChildSession,
            processId,
            sessionId);
        lock (_state.RegistrationLock)
        {
            _state.BetterGiConnectionsBySession.TryGetValue(sessionId, out duplicate);
            var canReplace = duplicate is null
                             || duplicate.Endpoint.ProcessId == processId
                             || open.RestartFromProcessId == duplicate.Endpoint.ProcessId;
            if (canReplace)
            {
                if (duplicate is not null
                    && !ReferenceEquals(duplicate.Connection, connection))
                {
                    replacedConnection = duplicate;
                }
                connection.RemoteEndpoint = childEndpoint;
                _state.BetterGiConnectionsBySession[sessionId] =
                    new RegisteredInstanceConnection(childEndpoint, connection);
                duplicate = null;
            }
        }

        if (duplicate is not null)
        {
            if (_activationResponses.TryGetValue(request.RequestId, out var cachedResponse))
            {
                return cachedResponse;
            }

            try
            {
                var activationResponse = await duplicate.Connection.SendRequestAsync(
                    InstanceOperations.ActivationDispatch,
                    new ActivationDispatchRequest { Arguments = open.Arguments },
                    ForwardRequestTimeout,
                    cancellationToken).ConfigureAwait(false);
                EnsureSuccessfulResponse(activationResponse);
                return CacheActivationResponse(
                    request.RequestId,
                    CreateOpenResponse(
                        request,
                        ConnectionOpenDisposition.ActivationForwarded,
                        BetterGiInstanceType.ChildSession));
            }
            catch (Exception exception) when (exception is IOException
                                              or TimeoutException
                                              or OperationCanceledException)
            {
                _logger.LogDebug(
                    exception,
                    "向 Session {SessionId} 的现有 BetterGI 转发激活失败，改为接纳新连接",
                    sessionId);
                lock (_state.RegistrationLock)
                {
                    if (_state.BetterGiConnectionsBySession.TryGetValue(
                            sessionId,
                            out var current)
                        && ReferenceEquals(current.Connection, duplicate.Connection))
                    {
                        connection.RemoteEndpoint = childEndpoint;
                        _state.BetterGiConnectionsBySession[sessionId] =
                            new RegisteredInstanceConnection(childEndpoint, connection);
                        replacedConnection = duplicate;
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"Session {sessionId} 的 BetterGI 连接已发生变化。");
                    }
                }
            }
        }

        if (replacedConnection is not null)
        {
            _ = replacedConnection.Connection.DisposeAsync().AsTask();
        }

        _logger.LogInformation(
            "桌面分身 BetterGI 已连接根实例：进程 {ProcessId}，Session {SessionId}",
            processId,
            sessionId);
        return CreateOpenResponse(
            request,
            ConnectionOpenDisposition.Accepted,
            BetterGiInstanceType.ChildSession);
    }

    internal InstanceIpcEnvelope HandleWebViewList(
        InstanceConnection connection,
        InstanceIpcEnvelope request)
    {
        var requester = RequireRegisteredEndpoint(connection);
        if (requester.InstanceType == BetterGiInstanceType.WebView)
        {
            throw new InvalidOperationException("WebView 不能枚举其他 WebView。");
        }

        var endpoints = _state.WebViewConnectionsByProcessId.Values
            .Where(x => requester.InstanceType == BetterGiInstanceType.Primary
                        || x.Endpoint.WindowsSessionId == requester.WindowsSessionId)
            .Select(x => x.Endpoint)
            .OrderBy(x => x.InstanceName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.ProcessId)
            .ToArray();
        return InstanceIpcEnvelope.Response(
            request,
            new WebViewListResponse { Endpoints = endpoints });
    }

    internal async Task<InstanceIpcEnvelope> HandleWebViewSendAsync(
        InstanceConnection connection,
        InstanceIpcEnvelope request,
        CancellationToken cancellationToken)
    {
        var requester = RequireRegisteredEndpoint(connection);
        if (requester.InstanceType == BetterGiInstanceType.WebView)
        {
            throw new InvalidOperationException("WebView 不能通过根实例向其他 WebView 转发消息。");
        }

        var send = request.Data?.ToObject<WebViewSendRequest>(InstanceIpcProtocol.Serializer)
                   ?? throw new ArgumentException("WebView 转发请求缺少数据。");
        if (string.IsNullOrWhiteSpace(send.Operation))
        {
            throw new ArgumentException("WebView 转发请求缺少操作名称。");
        }
        if (!_state.WebViewConnectionsByProcessId.TryGetValue(
                send.TargetProcessId,
                out var target))
        {
            throw new InvalidOperationException(
                $"WebView 进程 {send.TargetProcessId} 当前不在线。");
        }
        if (requester.InstanceType == BetterGiInstanceType.ChildSession
            && target.Endpoint.WindowsSessionId != requester.WindowsSessionId)
        {
            throw new InvalidOperationException("桌面分身不能访问其他 Session 中的 WebView。");
        }

        var targetResponse = await target.Connection.SendRequestAsync(
            InstanceOperations.WebViewMessage,
            new WebViewMessage
            {
                SourceProcessId = requester.ProcessId,
                Operation = send.Operation,
                Data = send.Data
            },
            ForwardRequestTimeout,
            cancellationToken).ConfigureAwait(false);
        EnsureSuccessfulResponse(targetResponse);
        return InstanceIpcEnvelope.Response(request);
    }

    internal InstanceIpcEnvelope HandleWebViewMessage(
        InstanceConnection connection,
        InstanceIpcEnvelope request)
    {
        if (_context.InstanceType != BetterGiInstanceType.WebView
            || connection.RemoteEndpoint?.InstanceType != BetterGiInstanceType.Primary)
        {
            throw new InvalidOperationException("只有根实例可以向 WebView 分发消息。");
        }

        var message = request.Data?.ToObject<WebViewMessage>(InstanceIpcProtocol.Serializer)
                      ?? throw new ArgumentException("WebView 消息缺少数据。");
        _dispatchWebViewMessage(message);
        return InstanceIpcEnvelope.Response(request);
    }

    private InstanceIpcEnvelope CreateOpenResponse(
        InstanceIpcEnvelope request,
        ConnectionOpenDisposition disposition,
        BetterGiInstanceType assignedType)
    {
        return InstanceIpcEnvelope.Response(
            request,
            new ConnectionOpenResponse
            {
                Disposition = disposition,
                AssignedType = assignedType,
                RootProcessId = _context.ProcessId,
                RootSessionId = _context.WindowsSessionId
            });
    }

    private static InstanceEndpoint CreateEndpoint(
        BetterGiInstanceType instanceType,
        int processId,
        int sessionId,
        string? instanceName = null)
    {
        var startedAt = DateTimeOffset.UtcNow;
        long? processStartTicks = null;
        try
        {
            using var process = Process.GetProcessById(processId);
            startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime());
            processStartTicks = process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception exception) when (exception is ArgumentException
                                          or InvalidOperationException
                                          or System.ComponentModel.Win32Exception)
        {
            // 连接已经证明进程存在；读取启动时间失败不影响连接登记。
        }

        return new InstanceEndpoint
        {
            InstanceType = instanceType,
            ProcessId = processId,
            WindowsSessionId = sessionId,
            ProcessStartTicks = processStartTicks,
            StartedAt = startedAt,
            InstanceName = instanceName
        };
    }

    private static InstanceEndpoint RequireRegisteredEndpoint(InstanceConnection connection)
    {
        return connection.RemoteEndpoint
               ?? throw new InvalidOperationException("当前管道连接尚未完成登记。");
    }

    private InstanceIpcEnvelope CacheActivationResponse(
        Guid requestId,
        InstanceIpcEnvelope response)
    {
        _activationResponses.TryAdd(requestId, response);
        if (_activationResponses.Count > 512)
        {
            _activationResponses.Clear();
            _activationResponses.TryAdd(requestId, response);
        }
        return response;
    }

    private static void EnsureSuccessfulResponse(InstanceIpcEnvelope response)
    {
        if (response.Success == true)
        {
            return;
        }

        throw new InvalidOperationException(
            response.ErrorMessage ?? response.ErrorCode ?? "实例 IPC 请求失败。");
    }

    /// <summary>
    /// [R5 A4 第一步] task.stop 支持**带执行身份的定向停止**（新增可选字段；旧形状请求行为不变，
    /// 但**已经带身份键**的请求不再被忽略——兼容边界见下）。
    /// <c>executionInstanceId</c> 或 <c>executionStateRevision</c> 任一键出现时，请求只作用于
    /// "当时那一颗执行根"（身份取 `task.status` 的 `executionInstanceId`／`executionStateRevision`／`bgiEpoch`）：
    ///   ①身份与修订号都匹配 ⇒ 登记让位请求并回 <c>stop_requested</c>，**不构成退出凭证**
    ///     （真实退出由执行体收尾，`task.status` 在退出前不得报 <c>executionIdle</c>）；
    ///   ②目标已不是当前活动根 ⇒ <c>not_current</c>（未知、已结束或被其他根取代）或 <c>identity_unavailable</c>
    ///     （有任务槽占用但没有可绑定的执行根身份），零副作用，不波及继任执行；
    ///   ③进程纪元不匹配或身份形状不合法 ⇒ <c>stale_epoch</c>／<c>invalid_request</c>，零副作用；
    ///   ④定向身份键（`executionInstanceId`／`executionStateRevision`）**部分出现**（含显式 null／空串）
    ///     一律按形状错误拒绝，绝不降级为全量停止；单独的 `bgiEpoch` 只是公共元数据，仍按旧协议处理。
    /// 上述失败码只声明"请求未绑定到当前执行根"，**均不构成退出证据**，消费方不得据此释放执行权。
    /// 定向停止**不**武装"全部停止"语义（不改 <c>WasCancelled</c>／<c>LastManualCancelAtUtc</c> 手动停止冷却、
    /// 不清恢复意图、不撤销接管票据）——那些仍属于无身份旧协议的全量停止。
    /// 兼容边界（精确）：两个定向身份键都**不存在**时——含只带公共 `bgiEpoch` 的请求——逐字节保留旧协议行为
    /// （ManualCancel + status=stopped）。反之，**任一身份键出现即进入严格定向校验**：此前发送过这些键
    /// 却依赖服务端忽略它们的调用方，行为确实改变（这也正是本批要关掉"旧键被静默忽略"的缺口）。
    /// </summary>
    internal InstanceIpcEnvelope HandleTaskStop(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        try
        {
            if (HasDirectionalStopIntent(request))
            {
                // 形状先于取值比较：三个字段（含 bgiEpoch 子字段）必须完整且类型合法，
                // 否则一律 invalid_request；只有形状合法但进程纪元不匹配才回 stale_epoch。
                if (!TryReadDirectionalIdentity(request,
                        out var executionInstanceId, out var stateRevision,
                        out var epochProcessId, out var epochStartTicksUtc))
                {
                    return InstanceIpcEnvelope.Failure(request, "invalid_request",
                        "定向停止需要合法的 executionInstanceId／executionStateRevision／bgiEpoch；身份键部分出现或形状错误时不得退回全量停止");
                }

                if (epochProcessId != JobRegistry.CurrentEpoch.ProcessId
                    || epochStartTicksUtc != JobRegistry.CurrentEpoch.StartTicksUtc)
                {
                    return InstanceIpcEnvelope.Failure(request, "stale_epoch",
                        "BGI 进程身份已改变或未知，不能重放旧执行实例的停止请求");
                }

                // 单次 CAS：不再"先读快照预检再调用"，避免预检与 CAS 之间的重复窗口；
                // 失败原因一律由**请求之后**的观测分类，因此"快照通过后换根"的结果也是确定的。
                if (!BetterGenshinImpact.Service.Execution.ExecutionScope.TryRequestPreempt(
                        executionInstanceId, stateRevision))
                {
                    var after = BetterGenshinImpact.Service.Execution.ExecutionScope.GetActiveSnapshot();
                    if (after is null)
                    {
                        // 槽占用但无执行身份：身份不可用，既不授权停止也不当作空闲。
                        return BetterGenshinImpact.GameTask.Common.TaskControl.TaskSemaphore.CurrentCount == 0
                            ? InstanceIpcEnvelope.Failure(request, "identity_unavailable",
                                "任务槽被占用但没有可用的执行根身份，停止请求无法绑定到执行实例；未产生任何副作用")
                            : InstanceIpcEnvelope.Failure(request, "not_current",
                                "没有与请求身份匹配的活动执行根（未知或已结束）；未产生任何副作用，也不构成退出证据");
                    }

                    return InstanceIpcEnvelope.Failure(request, "not_current",
                        after.ExecutionInstanceId == executionInstanceId
                            ? "调用方携带的执行状态修订号已过期，须重新读取执行身份后再请求停止"
                            : "当前活动执行根不是请求的执行实例；未产生任何副作用，也不构成退出证据");
                }

                return InstanceIpcEnvelope.Response(request, new
                {
                    status = "stop_requested",
                    executionInstanceId = executionInstanceId.ToString("N"),
                    // 请求时匹配到的修订号（不是停止后的当前版本）；请求本身不等于退出。
                    matchedExecutionStateRevision = stateRevision,
                    stopRequested = true,
                    exitConfirmed = false,
                });
            }

            if (request.Data?["stopScope"]?.ToString() == "all" && BgiTaskCoordinator.IsCreated)
                BgiTaskCoordinator.Instance.StopAll();
            var cancellationContext = BetterGenshinImpact.Core.Script.CancellationContext.Instance;
            cancellationContext.ManualCancel();
            var fence = ExecutionScope.GetManualStopFence();
            _logger.LogInformation("[人工停止] IPC {Operation}，调用进程={ClientPid}，停止版本={Version}，停止时间={Timestamp}",
                request.Operation, connection?.ClientProcessId, fence.StopVersion, fence.LastManualStopTimestamp);
            return InstanceIpcEnvelope.Response(request, new { status = "stopped" });
        }
        catch (Exception ex)
        {
            return InstanceIpcEnvelope.Failure(request, "task_stop_failed", $"停止任务失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 定向停止**意图**探测（只看键存在性，不看值：显式 null／空串也算出现）。
    /// 出现 `executionInstanceId` 或 `executionStateRevision` 即表示调用方意图使用定向停止协议：
    /// 此时身份必须完整合法，缺项或形状错误一律拒绝，不得静默降级为全量停止。
    /// 单独的 `bgiEpoch` **不算**定向意图——它是 v2/ext 各操作共用的进程元数据字段，
    /// 只带它的请求保持旧协议（全量停止）语义。
    /// </summary>
    internal static bool HasDirectionalStopIntent(InstanceIpcEnvelope request)
        => request.Data is { } data
           && (data.ContainsKey("executionInstanceId")
               || data.ContainsKey("executionStateRevision"));

    /// <summary>
    /// 严格读取定向停止身份：GUID 形状、修订号与进程纪元都必须是 JSON 整数且取值范围合法
    /// （`bgiEpoch` 本身必须是对象）。任何形状／解析异常一律返回 false，由调用方映射为
    /// <c>invalid_request</c>（不落进通用 <c>task_stop_failed</c>，也不降级为全量停止）。
    /// </summary>
    private static bool TryReadDirectionalIdentity(
        InstanceIpcEnvelope request,
        out Guid executionInstanceId,
        out long stateRevision,
        out int epochProcessId,
        out long epochStartTicksUtc)
    {
        executionInstanceId = Guid.Empty;
        stateRevision = 0;
        epochProcessId = 0;
        epochStartTicksUtc = 0;
        try
        {
            // 必须是 JSON 字符串：不做 Newtonsoft 的隐式文本化，避免对象／数组／数字被"读成" GUID。
            if (request.Data?["executionInstanceId"] is not { Type: Newtonsoft.Json.Linq.JTokenType.String } instanceToken
                || !Guid.TryParse(instanceToken.ToObject<string>(), out executionInstanceId))
            {
                return false;
            }

            if (!TryReadJsonInteger(request.Data?["executionStateRevision"], out stateRevision) || stateRevision <= 0)
            {
                return false;
            }

            return TryReadEpochIdentity(request.Data, out epochProcessId, out epochStartTicksUtc);
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidOperationException
                                      or FormatException or OverflowException or InvalidCastException)
        {
            // 任何形状异常都归形状错误，不落进通用 task_stop_failed，也不降级为全量停止。
            return false;
        }
    }

    /// <summary>
    /// 严格读取进程纪元（task.stop 定向停止与 task.status 退出查询共用）：`bgiEpoch` 必须是对象，
    /// `processId`／`startTicksUtc` 必须是 JSON 整数且在取值范围内。任何形状／类型问题一律返回 false，
    /// **不抛异常**，由调用方映射成各自的形状错误码（不得落进通用失败码）。
    /// </summary>
    private static bool TryReadEpochIdentity(
        Newtonsoft.Json.Linq.JObject? data, out int processId, out long startTicksUtc)
    {
        processId = 0;
        startTicksUtc = 0;
        var epoch = data?["bgiEpoch"];
        if (epoch is not { Type: Newtonsoft.Json.Linq.JTokenType.Object })
        {
            return false;
        }

        if (!TryReadJsonInteger(epoch["processId"], out var rawProcessId)
            || !TryReadJsonInteger(epoch["startTicksUtc"], out startTicksUtc)
            || rawProcessId is < int.MinValue or > int.MaxValue)
        {
            return false;
        }

        processId = (int)rawProcessId;
        return true;
    }

    /// <summary>JSON 整数读取（字符串数字／浮点／布尔一律视为形状错误）。</summary>
    private static bool TryReadJsonInteger(Newtonsoft.Json.Linq.JToken? token, out long value)
    {
        value = 0;
        if (token is null || token.Type != Newtonsoft.Json.Linq.JTokenType.Integer)
        {
            return false;
        }

        try
        {
            value = token.ToObject<long>();
            return true;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
        {
            return false;
        }
    }

    /// <summary>
    /// [批次名单 2026-09-13] 解析逗号分隔的批次绑定名单（助手批次下发 task.start 时携带，
    /// ext/v2 两通道共用）。空/缺失返回 null——无名单路径（手动/老助手）不跳过任何组。
    /// </summary>
    internal static List<string>? ParseBatchGroupNames(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var list = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return list.Length > 0 ? list.ToList() : null;
    }

    /// <summary>
    /// [手动停止冷却 2026-09-14] F11/停止热键后 30s 内拒绝无严格停止围栏的外部 task.start（v2/ext 共用）。
    /// 用户 F12 的语义是"全部停止"，但批次驱动端可能在 cancelled 后立即重发把任务又拉起来
    /// （实机事故：成员模式 F12 停止后一条龙被反复重启，用户连按 6 次 F12）。
    /// 窗口取 30s：足够吸收 +0.1s/+2.6s 量级的立即重发循环，又不至于让"F12 后房间才开好"的
    /// 合法批次广播长期失效；每次 ManualCancel 重新起算（滑动窗口）。
    /// </summary>
    internal static readonly TimeSpan ManualStopCooldownWindow = TimeSpan.FromSeconds(30);

    /// <summary>冷却窗口内返回无损拒绝信封；窗口外返回 null（调用方继续原流程）。拒绝零副作用：不 Cancel、不污染幂等登记、不占队列位。</summary>
    internal static InstanceIpcEnvelope? CheckManualStopCooldown(InstanceIpcEnvelope request, string channelTag)
    {
        // 严格任务中心请求已绑定原意图的停止版本。停止后的新意图可立即重新启动，
        // 旧意图仍由 Validate 和建根时的原子围栏拒绝；不得给旧请求补签当前版本。
        // 无严格合同的兼容入口（包括 task.suspend）继续保留原来的冷却保护。
        if (request.Operation == ExternalInterfaceOperations.TaskStart
            && request.Data?["executionContractVersion"] is { Type: JTokenType.Integer } version
            && ExecutionRequestContract.Validate(request) is null && version.Value<long>() == 1)
            return null;

        var cancellationContext = BetterGenshinImpact.Core.Script.CancellationContext.Instance;
        if (!cancellationContext.IsInManualStopCooldown(ManualStopCooldownWindow, out var remainingSeconds))
        {
            return null;
        }

        return InstanceIpcEnvelope.Failure(request, "manual_stop_cooldown",
            $"检测到手动停止（F11/停止热键），{remainingSeconds:F0}s 冷却期内拒绝外部 task.start（{channelTag}）");
    }

    internal static InstanceIpcEnvelope? ValidateCoordinatedHoeingRequest(InstanceIpcEnvelope request)
    {
        var data = request.Data;
        var flag = data?["coordinatedHoeing"];
        if (data?["executionRulesJson"] is { } rules && (flag?.ToString() != "v1" || rules.Type != JTokenType.String
            || !RoomExecutionSettings.TryReadRules(rules.ToString(), "hoeing", out _)))
            return InstanceIpcEnvelope.Failure(request, "invalid_request", "本轮房间设置或批次身份无效");
        if (flag is null or { Type: JTokenType.Null })
            return data?.Property("hoeingBatchId") != null || data?.Property("hoeingParticipantUids") != null
                ? InstanceIpcEnvelope.Failure(request, "invalid_request", "协调批次身份必须与 coordinatedHoeing=v1 一起提供") : null;
        if (flag.Type != JTokenType.String || flag.Value<string>() != "v1")
            return InstanceIpcEnvelope.Failure(request, "capability_required", "不支持的协调锄地合同版本");
        if (data?.Property("hoeingBatchId") is null || data.Property("hoeingParticipantUids") is null)
            return InstanceIpcEnvelope.Failure(request, "capability_required", "协调锄地要求 hoeing.coordinatedStart.v1 的批次及固定参与成员身份");
        var batchId = data["hoeingBatchId"];
        var participants = data["hoeingParticipantUids"] as JArray;
        if (batchId?.Type != JTokenType.String || string.IsNullOrWhiteSpace(batchId.Value<string>())
            || participants is null || participants.Count == 0
            || participants.Any(uid => uid.Type != JTokenType.String || string.IsNullOrWhiteSpace(uid.Value<string>()))
            || participants.Values<string>().Select(uid => uid!.Trim()).Distinct(StringComparer.Ordinal).Count() != participants.Count)
            return InstanceIpcEnvelope.Failure(request, "invalid_request", "协调锄地必须提供非空批次身份及无重复的固定参与 UID 列表");
        return null;
    }

    internal async Task<InstanceIpcEnvelope> HandleTaskStart(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        try
        {
            if (ExecutionRequestContract.Validate(request) is { } rejected) return rejected;
            if (ValidateCoordinatedHoeingRequest(request) is { } invalidHoeing) return invalidHoeing;
            // 显式 "key":null 归一化为 C# null（否则 taskName 被 "" 短路、幂等去重误判，见 GetStringOrNull 注释）
            var groupName = InstanceIpcProtocol.GetStringOrNull(request.Data, "groupName");
            var configName = InstanceIpcProtocol.GetStringOrNull(request.Data, "configName");
            var startFromIndex = request.Data?["startFromIndex"]?.ToObject<int>() ?? 0;
            var startFromTaskId = InstanceIpcProtocol.GetStringOrNull(request.Data, "startFromTaskId"); // R3：一条龙起点切换为字符串任务 ID
            // 幂等保护：task.start 携带 generation 时，同一 generation 只执行一次
            var generation = request.Data?["generation"]?.ToObject<int>() ?? 0;
            // [批次名单] 批次绑定列表（纯加法协议字段）：一条龙据此判断内部哪些配置组由批次逐项驱动
            var batchGroupNames = ParseBatchGroupNames(request.Data?["batchGroupNames"]?.ToString());

            // [手动停止冷却] 先于幂等检查/幂等登记/Cancel：被拒绝的请求零副作用（同 task_already_running 无损拒绝纪律）
            if (CheckManualStopCooldown(request, "v2") is { } cooldownRejection)
            {
                return cooldownRejection;
            }

            // 幂等检查：同一 generation + 同一配置组名已执行过则跳过（避免 OnAllReady 重复广播导致配置组重复启动）
            // 注意：允许同一 generation 执行不同配置组（OnAllReady 依次执行多个配置组的场景）
            // [切片7] 去重状态查询 BgiTaskCoordinator（_lastExecutedTask 迁入，单一事实源）
            var lastExecuted = BgiTaskCoordinator.Instance.LastExecutedTask;
            var taskName = groupName ?? configName;
            if (generation > 0
                && generation == lastExecuted.Generation
                && taskName == lastExecuted.Name)
            {
                _logger.LogInformation("[IPC task.start] BGI 已处理过任务 {Name}，本次跳过重复执行（generation={Gen}）。", taskName, generation);
                return InstanceIpcEnvelope.Response(request, new { status = "already_executed", generation });
            }

            // 通过全局服务容器获取 IScriptService
            var scriptService = App.ServiceProvider.GetService<BetterGenshinImpact.Service.Interface.IScriptService>();
            if (scriptService == null)
                return InstanceIpcEnvelope.Failure(request, "service_unavailable", "脚本服务不可用");

            // [先问再杀] 有任务在跑时直接无损拒绝，绝不做 Cancel——
            // 旧逻辑无条件 Cancel 再等待，跨会话注入的 task.start 会杀死正在执行的任务。
            if (BetterGenshinImpact.GameTask.Common.TaskControl.TaskSemaphore.CurrentCount == 0)
            {
                _logger.LogWarning("[IPC task.start] BGI 拒绝启动 {Name}，当前执行位置已被其他任务占用（task_already_running，请求 {RequestId:N}）。",
                    taskName, request.RequestId);
                return InstanceIpcEnvelope.Failure(request, "task_already_running", "当前存在正在运行中的独立任务，请不要重复执行任务！");
            }

            // 幂等登记移到这里（切片1审查修复）：只有通过"无损拒绝"检查、真正进入启动流程才登记。
            // 原先登记在拒绝检查之前——被拒绝的请求也会污染 _lastExecutedTask，
            // 客户端按 task_already_running 重试时会被幂等检查吞掉（返回 already_executed 但任务从未启动）。
            // [切片7] 执行段已抽为 ExecuteTaskStartCoreAsync：v2 handler 与 BgiTaskCoordinator
            // 共用单一事实源，行为逐字节等价。返回 true = 配置组在 RunMulti 执行中被取消（F11 停止等）。
            var configGroupCancelled = await ExecuteTaskStartCoreAsync(scriptService, groupName, configName, startFromIndex, startFromTaskId, batchGroupNames, generation,
                takeoverTicket: InstanceIpcProtocol.GetStringOrNull(request.Data, "takeoverTicket"),
                executionRequest: request, executionIdentity: ExecutionRequestContract.ReadIdentity(request.Data));

            if (configGroupCancelled)
            {
                return InstanceIpcEnvelope.Response(request, new { status = "cancelled", message = "配置组 " + groupName + " 执行中被取消", groupName, configName, startFromIndex });
            }
            if (generation > 0) BgiTaskCoordinator.Instance.RegisterExecuted(generation, taskName);
            return InstanceIpcEnvelope.Response(request, new { status = "started", groupName, configName, startFromIndex });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[IPC task.start] BGI 处理启动请求时出现异常。原因：{Reason}（请求 {RequestId:N}）。", ex.GetBaseException().Message, request.RequestId);
            return InstanceIpcEnvelope.Failure(request, "task_start_failed", $"启动任务失败: {ex.Message}");
        }
    }

    /// <summary>显式起点只作用于本次执行副本，不消费或改写用户保存的其他起点。</summary>
    internal static List<BetterGenshinImpact.Core.Script.Group.ScriptGroupProject> SelectExplicitGroupStart(
        BetterGenshinImpact.Core.Script.Group.ScriptGroup group, int startFromIndex, bool isResume = false)
    {
        var matches = group.Projects.Where(project => project.Index == startFromIndex).ToArray();
        // 恢复游标可以指向刚完成任务后的禁用项目，由执行器跳过；用户选点则必须启用。
        if (startFromIndex <= 0 || matches.Length != 1 || !isResume && matches[0].Status != "Enabled")
            throw new InvalidOperationException("指定起点已不存在、被禁用或身份有歧义");
        var start = group.Projects.IndexOf(matches[0]);
        for (var i = 0; i < group.Projects.Count; i++)
        {
            group.Projects[i].NextFlag = false;
            group.Projects[i].SkipFlag = i < start;
        }
        return group.Projects.ToList();
    }

    /// <summary>
    /// [切片7] task.start 执行段（从 HandleTaskStart 原样抽出，v2 handler 与 BgiTaskCoordinator
    /// pump 共用的单一事实源，行为逐字节等价）：先在主线程 Cancel()+CancelTokenOnly() 中断当前任务，
    /// 只读轮询等任务锁释放（200ms/15s 兜底），再走 Dispatcher.InvokeAsync 启动配置组（RunMulti）或
    /// 一条龙（OnOneKeyExecute）并同步等执行完。
    /// 返回 true = 配置组在 RunMulti 执行中被取消（F11 停止等），调用方据此返回 cancelled 状态。
    /// 前置条件（幂等检查、无损拒绝、幂等登记、scriptService 非空）由调用方负责。
    /// </summary>
    internal async Task<bool> ExecuteTaskStartCoreAsync(
        BetterGenshinImpact.Service.Interface.IScriptService scriptService,
        string? groupName, string? configName, int startFromIndex, string? startFromTaskId = null,
        IReadOnlyList<string>? batchGroupNames = null, int generation = 0, Guid? jobId = null,
        bool preempt = false, string? takeoverTicket = null,
        CancellationToken cancellationToken = default, Action? onAdmitted = null,
        JobSource source = JobSource.V2, Guid? workflowRunId = null,
        JobExecutionIdentity? executionIdentity = null, InstanceIpcEnvelope? executionRequest = null,
        string? resumeIdempotencyKey = null, bool acceptedStateContinuation = false,
        string? acceptedRequestFingerprint = null, string? acceptedRequestOperation = null)
    {
        if (executionRequest != null && ExecutionRequestContract.Validate(executionRequest, allowExpiredReplay: acceptedStateContinuation) is { } rejected)
            throw new ExecutionNotStartedException(jobId, rejected.ErrorCode + ": " + rejected.ErrorMessage, rejected.ErrorCode ?? "invalid_request");
        if (executionRequest != null && ValidateCoordinatedHoeingRequest(executionRequest) is { } invalidHoeing)
            throw new ExecutionNotStartedException(jobId, invalidHoeing.ErrorMessage!, invalidHoeing.ErrorCode!);
        var purchaseAssignment = PurchaseGroupExecution.Assignment(executionRequest?.Data);
        if (executionRequest?.Data?["artifactsGroupPurchasing"] is { Type: not JTokenType.Null } && purchaseAssignment == null)
            throw new ExecutionNotStartedException(jobId, "团购缺少本轮派工或账号身份", "invalid_request");
        workflowRunId ??= executionIdentity?.WorkflowRunId;
        if (cancellationToken.IsCancellationRequested)
            throw new ExecutionNotStartedException(jobId, "启动前已取消");
        var stopVersion = ExecutionRequestContract.ReadExpectedStopVersion(executionRequest?.Data)
            ?? ExecutionScope.StopVersionNow;
        if (!PreemptionGate.Authorize(takeoverTicket))
            throw new ExecutionNotStartedException(jobId, "takeover_conflict: 批次票据无效或需升级助手", "takeover_conflict");
        if (ExecutionScope.HasActive || BetterGenshinImpact.GameTask.Common.TaskControl.TaskSemaphore.CurrentCount == 0)
            throw new ExecutionNotStartedException(jobId, "task_busy: 原流程尚未退出", JobErrorCodes.TaskBusy);
        var completion = new TaskCompletionSource<BetterGenshinImpact.GameTask.TaskRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatch = Application.Current!.Dispatcher.InvokeAsync(async () =>
        {
            using var coordinatedHoeing = CreateCoordinatedHoeingScope(executionRequest, jobId);
            using var artifactsGroupPurchasing = BetterGenshinImpact.Service.ExternalInterface.ArtifactsGroupPurchasingIpc.Enter(executionRequest);
            void FinishCoordinated(BetterGenshinImpact.GameTask.TaskRunResult result, OperationCanceledException? cancellation = null)
            {
                var recoveredExit = result == BetterGenshinImpact.GameTask.TaskRunResult.Cancelled
                    && !cancellationToken.IsCancellationRequested && stopVersion == ExecutionScope.StopVersionNow
                    && coordinatedHoeing.RecoveredGameIsReady?.Invoke() == true;
                if (recoveredExit) result = BetterGenshinImpact.GameTask.TaskRunResult.Failed;
                var evidence = coordinatedHoeing.Seal(result);
                if (coordinatedHoeing.BatchId is { } batchId)
                {
                    var outcome = result switch
                    {
                        TaskRunResult.Ran => "正常返回",
                        TaskRunResult.Cancelled => "被取消",
                        TaskRunResult.Preempted => "已让位给其他任务",
                        TaskRunResult.RejectedSlotBusy => "因执行位置被占用而未运行",
                        TaskRunResult.Skipped => "被跳过",
                        TaskRunResult.Failed when recoveredExit => "执行中断，游戏已恢复，本次锄地仍未完成",
                        TaskRunResult.Failed => "执行失败",
                        _ => result.ToString()
                    };
                    _logger.LogInformation("[联机锄地] 本机任务 {Name} {Outcome}。内置锄地任务启动 {Started} 次，联机完成 {Completed} 次，失败 {Failed} 次，取消 {Cancelled} 次，仍在执行 {Active} 次（批次 {BatchId}，作业 {JobId}）。",
                        groupName ?? configName, outcome, evidence.Started, evidence.Completed, evidence.Failed, evidence.Cancelled, evidence.Active,
                        batchId, jobId?.ToString("N") ?? "本次未分配");
                }
                if (result == BetterGenshinImpact.GameTask.TaskRunResult.Failed && (coordinatedHoeing.Incomplete || recoveredExit))
                    completion.TrySetException(new HoeingIncompleteException());
                else if (cancellation != null) completion.TrySetException(cancellation);
                else completion.TrySetResult(result);
            }
            ExecutionScope? admittedRoot = null;
            using var cancellationRegistration = cancellationToken.Register(() => admittedRoot?.Cancel());
            try
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new ExecutionNotStartedException(jobId, "启动前已取消");
                if (stopVersion != ExecutionScope.StopVersionNow) throw new ExecutionNotStartedException(jobId, "启动前已被用户停止");
                if (ExecutionScope.HasActive) throw new ExecutionNotStartedException(jobId, "task_busy", JobErrorCodes.TaskBusy);
                if (executionRequest != null && ExecutionRequestContract.Validate(executionRequest, allowExpiredReplay: acceptedStateContinuation) is { } expired)
                    throw new ExecutionNotStartedException(jobId, expired.ErrorCode + ": " + expired.ErrorMessage, expired.ErrorCode ?? "invalid_request");
                var independent = configName == Mistletoe.Shared.IndependentTaskCatalog.ResourceName;
                var descriptor = new JobDescriptor(independent ? JobKind.Solo : string.IsNullOrEmpty(groupName) ? JobKind.OneDragon : JobKind.Group,
                    independent ? Mistletoe.Shared.IndependentTaskCatalog.Names[executionIdentity!.TaskId!]
                        : groupName ?? configName ?? throw new ArgumentException("缺少任务名"),
                    jobId.HasValue && source != JobSource.Resume ? JobSource.Ext : source,
                    generation > 0 ? generation : null,
                    IdempotencyKey: resumeIdempotencyKey ?? InstanceIpcProtocol.GetStringOrNull(executionRequest?.Data, "idempotencyKey"),
                    JobId: jobId, TakeoverTicket: takeoverTicket,
                    OnAdmitted: () =>
                    {
                        admittedRoot = ExecutionScope.Current!;
                        cancellationToken.ThrowIfCancellationRequested();
                        onAdmitted?.Invoke();
                        if (coordinatedHoeing.BatchId is { } batchId)
                        {
                            _logger.LogInformation("[联机锄地] 本机任务 {Name} 已进入启动流程。本批次指定 {Count} 名成员（批次 {BatchId}，作业 {JobId}）。",
                                groupName ?? configName, coordinatedHoeing.ExpectedParticipantUids.Count, batchId, jobId?.ToString("N") ?? "本次未分配");
                        }
                    }, ResumeTaskId: startFromTaskId, WorkflowRunId: workflowRunId,
                    NodeId: executionIdentity?.NodeId, Iteration: executionIdentity?.Iteration,
                    TaskId: InstanceIpcProtocol.GetStringOrNull(executionRequest?.Data, "taskId"),
                    ConfigRevision: InstanceIpcProtocol.GetStringOrNull(executionRequest?.Data, "expectedConfigRevision"),
                    Occurrence: executionIdentity?.Occurrence, Attempt: executionIdentity?.Attempt, // R4.6 B1
                    ExpectedStopVersion: stopVersion,
                    // R4.6 E2-9/E4'：期望 UID 复验 + 收尾抑制（仅严格合同请求携带；旧入口 null/false 零变化）
                    ExpectedUid: artifactsGroupPurchasing != null ? ArtifactsGroupPurchasingScope.Current!.Context.LocalUid
                        : ExecutionRequestContract.ReadExpectedUid(executionRequest?.Data),
                    SuppressConfigCompletionAction: executionRequest != null && ExecutionRequestContract.ReadSuppressConfigCompletionAction(executionRequest.Data),
                    RequestFingerprint: acceptedRequestFingerprint ?? (executionRequest == null ? null : ExecutionRequestContract.Fingerprint(executionRequest)),
                    RequestOperation: acceptedRequestOperation ?? executionRequest?.Operation,
                    RetainUntilAcknowledged: acceptedStateContinuation);
                if (independent)
                {
                    var page = App.GetService<ViewModel.Pages.TaskSettingsPageViewModel>()
                        ?? throw new ExecutionNotStartedException(jobId, "独立任务页未就绪", "service_unavailable");
                    GameTask.ISoloTask task;
                    try
                    {
                        task = page.CreateIndependentTask(descriptor.TaskId!, descriptor.ConfigRevision!)
                            ?? throw new InvalidOperationException("请先在执行端独立任务页配置策略");
                    }
                    catch (InvalidOperationException ex) when (ex.Message == "configuration_changed")
                    {
                        throw new ExecutionNotStartedException(jobId, "独立任务设置已改变，请重新核对后添加", ex.Message);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or FormatException)
                    {
                        throw new ExecutionNotStartedException(jobId, ex.Message, "configuration_failed");
                    }
                    using var root = ExecutionScope.Start(descriptor);
                    await OneDragon.ExpectedUidGate.VerifyOrThrowAsync(descriptor.ExpectedUid, root.Token);
                    root.ThrowIfStopped();
                    await new GameTask.TaskRunner().RunSoloTaskAsync(task, JobSource.Ext, descriptor);
                    FinishCoordinated(root.Result);
                    return;
                }
                var prepared = executionRequest == null ? (Snapshot: (TaskConfigurationContract.Snapshot?)null, SingleIndex: (int?)null)
                    : await PrepareExecutionBeforeRootAsync(executionRequest, jobId);
                if (executionRequest != null && ExecutionRequestContract.Validate(executionRequest, allowExpiredReplay: acceptedStateContinuation) is { } staleBeforeExecution)
                    throw new ExecutionNotStartedException(jobId, staleBeforeExecution.ErrorCode + ": " + staleBeforeExecution.ErrorMessage, staleBeforeExecution.ErrorCode ?? "invalid_request");
                if (!string.IsNullOrEmpty(groupName))
                {
                    var path = Path.Combine(BetterGenshinImpact.Core.Config.Global.UserRoot, "ScriptGroup", groupName + ".json");
                    var group = BetterGenshinImpact.Core.Script.Group.ScriptGroup.FromJson(
                        prepared.Snapshot?.Document.ToString() ?? await File.ReadAllTextAsync(path));
                    if (cancellationToken.IsCancellationRequested || stopVersion != ExecutionScope.StopVersionNow)
                        throw new ExecutionNotStartedException(jobId, "启动前已停止");
                    for (var i = 0; i < group.Projects.Count; i++) group.Projects[i].Index = i + 1;
                    if (group.Projects.Count == 0) throw new InvalidOperationException("no_work: 配置组为空");
                    var explicitProjects = purchaseAssignment != null ? PurchaseGroupExecution.SelectProjects(group, startFromIndex)
                        : startFromIndex > 0 ? SelectExplicitGroupStart(group, startFromIndex, isResume: source == JobSource.Resume) : null;
                    using var root = ExecutionScope.Start(descriptor);
                    using var purchase = purchaseAssignment == null ? null : new PurchaseGroupExecution(root,
                        App.GetService<BetterGenshinImpact.GameTask.Runtime.GameRuntimeService>()!, PurchaseGroupProgress.Open(purchaseAssignment));
                    // 团购的账号闸门在冷启动就绪、原窗口交接之后，由 TaskRunner 在组内任何任务前执行。
                    if (purchase == null)
                        await BetterGenshinImpact.Service.OneDragon.ExpectedUidGate.VerifyOrThrowAsync(descriptor.ExpectedUid, cancellationToken);
                    else
                        await purchase.WaitForInputAsync(root.Token);
                    var progress = new BetterGenshinImpact.GameTask.TaskProgress.TaskProgress { CurrentScriptGroupName = groupName };
                    BetterGenshinImpact.GameTask.RunnerContext.Instance.taskProgress = progress;
                    var projects = prepared.SingleIndex is { } only
                        ? group.Projects.Where(p => p.Index == only).ToList()
                        : explicitProjects ?? BetterGenshinImpact.ViewModel.Pages.ScriptControlViewModel.GetNextProjects(group);
                    if (projects.Count == 0) throw new InvalidOperationException("no_work");
                    var groupResult = await scriptService.RunMulti(projects, groupName, progress, descriptor);
                    if (purchase != null)
                    {
                        if (purchase.Stopped) groupResult = TaskRunResult.Cancelled;
                        else if (purchase.EnvironmentLost) throw new PurchaseEnvironmentLostException();
                        else if (groupResult == TaskRunResult.Ran && ArtifactsGroupPurchasingScope.Current?.Preparing != false)
                            throw new InvalidOperationException("原生狗粮团购未实际执行，不能按配置组完成结算");
                    }
                    FinishCoordinated(groupResult);
                }
                else
                {
                    var vm = App.ServiceProvider.GetService<BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel>()
                        ?? throw new InvalidOperationException("一条龙执行器不可用");
                    vm.InitConfigList(readOnly: descriptor.ConfigRevision != null);
                    var config = vm.ConfigList.FirstOrDefault(c => c.Name == configName)
                        ?? throw new FileNotFoundException("一条龙配置不存在: " + configName);
                    if (descriptor.TaskId is null && !config.TaskEnabledList.Any(p => p.Value))
                        throw new InvalidOperationException("no_work: 一条龙没有启用的任务");
                    if (startFromIndex > 0)
                        throw new InvalidOperationException("legacy_start_index_not_supported: 一条龙任务起点已切换为字符串任务 ID（startFromTaskId），不再接受数字索引");
                    if (!string.IsNullOrEmpty(startFromTaskId) && !config.TaskEnabledList.ContainsKey(startFromTaskId))
                        throw new InvalidOperationException("恢复位置已不存在");
                    vm.SelectedConfig = config;
                    BetterGenshinImpact.GameTask.TaskContext.Instance().Config.SelectedOneDragonFlowConfigName = configName!;
                    BetterGenshinImpact.GameTask.RunnerContext.Instance.BatchGroupNames =
                        batchGroupNames == null ? null : new List<string>(batchGroupNames);
                    FinishCoordinated(await vm.ExecuteOneDragonAsync(descriptor));
                }
            }
            catch (ExecutionNotStartedException ex)
            {
                coordinatedHoeing.Seal(BetterGenshinImpact.GameTask.TaskRunResult.Failed);
                completion.TrySetException(ex);
            }
            catch (OperationCanceledException ex)
            {
                FinishCoordinated(BetterGenshinImpact.GameTask.TaskRunResult.Cancelled, ex);
            }
            catch (Exception ex)
            {
                coordinatedHoeing.Seal(BetterGenshinImpact.GameTask.TaskRunResult.Failed);
                completion.TrySetException(ex);
            }
        });
        // Await the dispatcher delegate too: its root scope and cancellation registration
        // must be disposed before the queue can expose a terminal result to the team.
        await dispatch.Task.Unwrap();
        var result = await completion.Task;
        if (result == BetterGenshinImpact.GameTask.TaskRunResult.Ran) return false;
        if (result == BetterGenshinImpact.GameTask.TaskRunResult.Cancelled) return true;
        throw new InvalidOperationException(result == BetterGenshinImpact.GameTask.TaskRunResult.Preempted
            ? "preempted: 原流程已让位" : "task_start_failed: 任务未成功完成: " + result);
    }

    internal static CoordinatedHoeingScope CreateCoordinatedHoeingScope(InstanceIpcEnvelope? request,
        Guid? jobId, Action<Guid, CoordinatedHoeingEvidence>? observe = null)
        => new(request != null && InstanceIpcProtocol.GetStringOrNull(request.Data, "coordinatedHoeing") == "v1",
            InstanceIpcProtocol.GetStringOrNull(request?.Data, "hoeingBatchId"),
            (request?.Data?["hoeingParticipantUids"] as Newtonsoft.Json.Linq.JArray)?.Values<string>()!,
            jobId is { } handle ? evidence =>
            {
                if (observe != null) observe(handle, evidence);
                else if (BgiTaskCoordinator.IsCreated) BgiTaskCoordinator.Instance.RecordHoeingEvidence(handle, evidence);
            } : null)
        {
            RoomRules = RoomExecutionSettings.ReadRules(request?.Data?["executionRulesJson"]?.ToString(), "hoeing")
        };

    // This configuration read happens before ExecutionScope.Start. A rejection here has
    // exact never-started proof for this job; an untyped failure would leave its exit unconfirmed.
    internal static async Task<(TaskConfigurationContract.Snapshot? Snapshot, int? SingleIndex)> PrepareExecutionBeforeRootAsync(
        InstanceIpcEnvelope request, Guid? jobId, TaskConfigurationContract? store = null)
    {
        try
        {
            return await ExternalInterfaceConfigurationPlane.PrepareExecutionAsync(request, store);
        }
        catch (Exception ex) when (jobId.HasValue)
        {
            var reason = ex.Message is "configuration_changed" or "configuration_revision_required"
                or "configuration_not_found" or "task_not_found" or "task_disabled"
                or "ambiguous_configuration" or "invalid_configuration_name"
                ? ex.Message : "configuration_failed";
            throw new ExecutionNotStartedException(jobId, ex.Message, reason);
        }
    }

    internal InstanceIpcEnvelope HandleTaskStatus(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        PreemptionGate.Renew(InstanceIpcProtocol.GetStringOrNull(request.Data, "takeoverTicket"));
        try
        {
            var isCancelled = !BetterGenshinImpact.Core.Script.CancellationContext.Instance.IsDisposed
                && BetterGenshinImpact.Core.Script.CancellationContext.Instance.IsCancellationRequested;

            var hoeing = AutoHoeingProgress.IsRunning;
            var executionSnapshot = BetterGenshinImpact.Service.Execution.ExecutionScope.GetActiveSnapshot();
            var hoeingMultiplayer = executionSnapshot?.AutoHoeingMultiplayer;
            var taskSlotOccupied = BetterGenshinImpact.GameTask.Common.TaskControl.TaskSemaphore.CurrentCount == 0;

            // 从 RunnerContext 获取当前脚本项目信息
            string? taskName = null;
            string? groupName = null;
            try
            {
                var ctx = BetterGenshinImpact.GameTask.RunnerContext.Instance;
                if (!string.IsNullOrEmpty(ctx?.SoloTaskName))
                {
                    // 独立任务/一条龙默认条目：RunCurrentAsync 拿锁时写入，身份以此为准。
                    // 必须优先于 taskProgress——后者在配置组跑完后残留旧项目名（RunMulti 只写不清），
                    // 一条龙混合执行（先配置组后默认条目）时残留会盖住当前条目名。
                    taskName = ctx!.SoloTaskName;
                }
                else if (ctx?.taskProgress != null)
                {
                    groupName = ctx.taskProgress.CurrentScriptGroupName;
                    taskName = ctx.taskProgress.CurrentScriptGroupProjectInfo?.Name;
                }
                taskName ??= BetterGenshinImpact.GameTask.TaskContext.Instance()?.CurrentScriptProject?.Name;
            }
            catch
            {
                // 忽略
            }

            // 任务已取消时，taskName 可能有残留值，必须清空避免下游误报
            if (isCancelled || (executionSnapshot is null && !taskSlotOccupied))
            {
                taskName = null;
                groupName = null;
            }
            else if (!string.IsNullOrEmpty(taskName))
            {
                // 记录最近执行过的任务名（用于"联机锄地上线"等轻量任务检测）
                _recentTaskName = taskName;
                _recentTaskNameTime = DateTime.UtcNow;
            }

            // [A3.3] 注册表只读视图（原则 5：派生视图向唯一事实源收敛）：
            // 既有链路（RunnerContext/taskProgress）为空时用在跑作业名兜底；
            // running/slotOccupied 做注册表并集。并集而非替换——龙内前导步骤、计划表等待等
            // 持锁路径尚未登记作业（A2.6 边界），纯读注册表会漏掉它们的占用。
            BetterGenshinImpact.Service.Execution.BgiJob? registryRunningJob = null;
            try
            {
                if (BetterGenshinImpact.Service.Execution.JobRegistry.IsCreated)
                {
                    registryRunningJob = BetterGenshinImpact.Service.Execution.JobRegistry.Instance.CurrentRunningJob();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[JobRegistry] task.status 注册表读数失败（回退既有链路）");
            }
            if (!isCancelled && taskName == null && groupName == null && registryRunningJob != null)
            {
                // 格式与既有语义对齐：Group 作业名是组名，其余作业名是任务名
                if (registryRunningJob.Kind == BetterGenshinImpact.Service.Execution.JobKind.Group)
                {
                    groupName = registryRunningJob.Name;
                }
                else
                {
                    taskName = registryRunningJob.Name;
                }
            }

            // 原生团购复用现有线路字段，不置联机锄地运行标记。
            string? currentRouteDisplay = isCancelled ? null : ArtifactsGroupPurchasingRouteProgress.Current;
            // 联机锄地进度
            string? hoeingProgress = null;
            lock (AutoHoeingProgress.Sync)
            {
                if (hoeing)
                {
                    var tsRoute = TimeSpan.FromSeconds(Math.Max(0, AutoHoeingProgress.RouteEstimatedSeconds));
                    var tsRemain = TimeSpan.FromSeconds(Math.Max(0, AutoHoeingProgress.RoundRemainingSeconds));
                    hoeingProgress = $"{AutoHoeingProgress.RoundPrefix}当前进度：开始第 {AutoHoeingProgress.CurrentRouteIndex}/{AutoHoeingProgress.TotalRoutes} 条线路: {AutoHoeingProgress.RouteFileName}，本线路预计用时 {(int)tsRoute.TotalHours}时{tsRoute.Minutes}分{tsRoute.Seconds}秒，本轮预计剩余 {(int)tsRemain.TotalHours}时{tsRemain.Minutes}分{tsRemain.Seconds}秒";
                    if (AutoHoeingProgress.TotalRoutes > 0)
                    {
                        currentRouteDisplay = $"{AutoHoeingProgress.RoundPrefix}第{AutoHoeingProgress.CurrentRouteIndex}/{AutoHoeingProgress.TotalRoutes}条线路: {AutoHoeingProgress.RouteFileName}";
                    }
                }
            }

            // 配置组内脚本任务（JS/地图追踪）当前执行的具体线路名：
            // JS 脚本逐条跑路线时 taskName 恒为脚本名，只有 ScriptRouteProgress（AutoPathingScript 写入、
            // 项目边界清空）能给出线路名。与上面的 currentRouteDisplay（联机锄地进度）互不覆盖——
            // 联机锄地原生任务不经 AutoPathingScript，脚本线路名为 null；两者在助手端各占一个显示位。
            var scriptRouteName = isCancelled ? null : BetterGenshinImpact.Core.Script.ScriptRouteProgress.CurrentRouteName;
            var scriptTaskProgress = isCancelled ? null : BetterGenshinImpact.Core.Script.ScriptRouteProgress.ProgressText;

            // JS 脚本任务进度合成（纯增量）：原生联机锄地不在跑、但脚本任务正在跑路线时，
            // 优先取 JS 显式上报或 BGI 宿主适配器生成的进度文本，退化为仅线路名。
            // 原先「锄地进度」只由 AutoHoeingProgress 生产，JS 锄地一条龙等脚本任务此位恒空。
            // ProgressText 单独有值也可用（脚本尚未 runFile 到路线时也能显示 N/M 计数）。
            if (!hoeing && (scriptRouteName != null || scriptTaskProgress != null))
            {
                // 兼容旧监控端：新版本使用 scriptTaskProgress；旧版本仍可从 autoHoeingProgress 看到同一文本。
                hoeingProgress = scriptTaskProgress
                                 ?? $"脚本任务：当前线路 {scriptRouteName}";
            }

            // 好感任务进度合成（纯增量）：AutoFriendshipTask 主循环写 FriendshipProgress，
            // 文本与 ext 观察器共用 BuildDisplayText 单一口径（第X/Y轮 + 预计剩余 + 预计完成时刻）。
            string? friendshipProgress = isCancelled ? null : FriendshipProgress.BuildDisplayText();

            // 检查 _recentTaskName 是否在 30 秒内
            string? recentTaskName = null;
            if (_recentTaskName != null && (DateTime.UtcNow - _recentTaskNameTime).TotalSeconds < 30)
            {
                recentTaskName = _recentTaskName;
            }

            // 工作流身份、代序号和时间是同一次普通上线的快照，兼容轮询也不能混读。
            var onlineSignal = NotifyOnlineTask.ReadSignal();
            if (recentTaskName == null && onlineSignal.TriggeredAt != DateTime.MinValue
                && (DateTime.UtcNow - onlineSignal.TriggeredAt).TotalSeconds < 30)
            {
                recentTaskName = NotifyOnlineTask.TaskName;
            }

            // 检查是否有已保存的中断上下文
            var suspendedCtx = BetterGenshinImpact.GameTask.TaskContext.Instance()?.Config?.SuspendedTaskContext;
            var hasSuspendedTaskContext = suspendedCtx != null;
            // [协议加法] 中断上下文身份（纯增量可选字段，旧助手忽略新字段，无兼容风险）：
            // 助手端用它做最后一道防线——若被中断的是「联机锄地上线」信号任务本身，恢复会重复触发上线，退化为停止。
            string? suspendedTaskType = suspendedCtx?.TaskType;
            string? suspendedTaskName = suspendedCtx?.TaskType switch
            {
                "group" or "onedragon" => suspendedCtx.GroupName,
                "solo" => !string.IsNullOrEmpty(suspendedCtx.ProjectName) ? suspendedCtx.ProjectName : suspendedCtx.GroupName,
                _ => null
            };

            // [切片7] 协调器字段（纯增量，老客户端忽略未知字段）：
            // IsCreated 守卫——从未使用过协调器（单机/纯 v2）时不为查询而创建单例，零感知。
            var coordinatorCreated = BgiTaskCoordinator.IsCreated;
            var queueDepth = coordinatorCreated ? BgiTaskCoordinator.Instance.QueueDepth : 0;
            var currentTaskHandle = coordinatorCreated
                ? BgiTaskCoordinator.Instance.CurrentTaskHandle?.ToString("N")
                : null;
            var taskStatusEpoch = BetterGenshinImpact.Service.Execution.JobRegistry.CurrentEpoch;

            // [R5 A4 第二步] 退出凭证按**执行身份**查询（纯增量字段）。口径（形状先于取值，全部不抛异常）：
            // ①身份键不存在 ⇒ identity_required（不允许消费方用 executionIdle 推断"已退出"）；
            // ②身份或纪元**形状非法** ⇒ invalid_identity；③形状合法但进程纪元不同 ⇒ stale_epoch；
            // ④只有台账里存在**同一执行实例**的凭证才 confirmed=true；否则按当前活动根区分 not_exited／unknown_instance。
            string? exitReason;
            DateTime? exitAtUtc = null;
            bool? exitObservedOutcome = null;
            string? exitResult = null;
            bool? exitStopRequested = null;
            string? exitStopSource = null;
            long? exitOrder = null;
            // [R5 批次 7] 已登记派生作业证据（只覆盖 JobRegistry 里 ParentJobId 链可达的作业；
            // **不覆盖**未登记叶子与逃逸任务，见 §24.103）。
            int? exitDescendantsAtExit = null;
            int? exitDescendantsStillOpen = null;
            var exitConfirmed = false;
            Guid? exitQueryInstanceId = null;
            var exitIdentityKeyPresent = request.Data?.ContainsKey("executionInstanceId") == true;
            var exitQueryRaw = InstanceIpcProtocol.GetStringOrNull(request.Data, "executionInstanceId");
            if (!exitIdentityKeyPresent)
            {
                exitReason = "identity_required";
            }
            else if (exitQueryRaw is null || !Guid.TryParse(exitQueryRaw, out var parsedExitInstanceId))
            {
                exitReason = "invalid_identity";
            }
            else if (!TryReadEpochIdentity(request.Data, out var exitQueryProcessId, out var exitQueryStartTicks))
            {
                exitReason = "invalid_identity";
            }
            else if (exitQueryProcessId != JobRegistry.CurrentEpoch.ProcessId
                     || exitQueryStartTicks != JobRegistry.CurrentEpoch.StartTicksUtc)
            {
                exitReason = "stale_epoch";
            }
            else
            {
                exitQueryInstanceId = parsedExitInstanceId;
                if (BetterGenshinImpact.Service.Execution.ExecutionExitLedger.TryGet(parsedExitInstanceId, out var exitReceipt))
                {
                    exitConfirmed = true;
                    exitReason = "confirmed";
                    exitAtUtc = exitReceipt!.ExitedAtUtc;
                    exitObservedOutcome = exitReceipt.ObservedOutcome;
                    exitResult = exitReceipt.Result?.ToString();
                    exitStopRequested = exitReceipt.StopRequested;
                    exitStopSource = exitReceipt.StopAttribution;
                    exitOrder = exitReceipt.Order;
                    if (exitReceipt.DescendantScanAvailable)
                    {
                        exitDescendantsAtExit = exitReceipt.OutstandingRegisteredDescendantJobIds.Count;
                        var stillOpen = 0;
                        foreach (var descendantJobId in exitReceipt.OutstandingRegisteredDescendantJobIds)
                        {
                            var job = JobRegistry.IsCreated ? JobRegistry.Instance.Query(descendantJobId) : null;
                            if (job is not null && !job.IsTerminal) stillOpen++;
                        }

                        exitDescendantsStillOpen = stillOpen;
                    }
                }
                else
                {
                    exitReason = executionSnapshot?.ExecutionInstanceId == parsedExitInstanceId
                        ? "not_exited"
                        : "unknown_instance";
                }
            }

            return InstanceIpcEnvelope.Response(request, new
            {
                // [A3.3] 并集：逻辑执行根 ∨ 信号量占用 ∨ 注册表在跑作业；
                // 执行身份只来自原子作用域快照。裸锁持有但没有作用域时仍是占用，身份不可用。
                executionIdle = executionSnapshot is null && !taskSlotOccupied,
                running = executionSnapshot is not null || taskSlotOccupied
                          || registryRunningJob != null,
                // 暂停仍占用任务槽；只增加展示事实，不把 running 改成 false。
                taskPaused = (executionSnapshot is not null || taskSlotOccupied || registryRunningJob != null)
                             && (BetterGenshinImpact.GameTask.RunnerContext.Instance.IsSuspend
                                 || BetterGenshinImpact.GameTask.Common.TaskControl.IsSuspendedByNetwork),
                // 说明：用单任务锁权威判断“是否有任务在跑”，不再依赖 taskName 是否残留。
                // 任务运行期间 TaskRunner.RunCurrentAsync 持有锁（CurrentCount==0），结束释放（CurrentCount==1）。
                // taskName 仅作展示名（ExecuteProject/P0 已清空残留）。防止任务正常结束后 running 恒 true → 任务名残留。
                // 暴露 wasCancelled：最近一次任务是否被用户手动取消（F11 BgiEnabledHotkey 走
                // CancellationContext.Cancel()，'取消当前脚本'热键走 ManualCancel()，两者都置 WasCancelled=true）。
                // Set()（任务启动）清 false，Clear() 不清，所以 F11 停止后即使 Cts 被 Dispose，
                // wasCancelled 仍是 true，助手端能稳定检测到"配置组被手动取消"，从而停止执行后续配置组。
                wasCancelled = BetterGenshinImpact.Core.Script.CancellationContext.Instance.WasCancelled,
                status = isCancelled ? "stopped" : "running",
                taskName,
                groupName,
                autoHoeingRunning = hoeing,
                autoHoeingMultiplayer = hoeingMultiplayer,
                autoHoeingProgress = hoeingProgress,
                // SignalR 房间当前人数（0=未知/未在房间）；桌宠"已联机"chip 显示用
                roomPlayerCount = AutoHoeingProgress.RoomPlayerCount,
                currentRouteDisplay,
                currentScriptRouteName = scriptRouteName,
                // JS 显式上报或 BGI 宿主适配器生成的通用任务进度；与原生锄地进度分开。
                scriptTaskProgress,
                // 好感任务进度文本（纯增量字段，旧助手忽略）；null=好感任务不在跑
                friendshipProgress,
                recentTaskName,
                recentTaskNameTime = _recentTaskNameTime, // 仅当 recentTaskName != null 时有效；null 时忽略
                onlineGeneration = onlineSignal.Generation, // 无任务时返回 0
                onlineTriggeredAt = onlineSignal.TriggeredAt,
                onlineWorkflowRunId = onlineSignal.WorkflowRunId?.ToString("N"),
                onlineJobId = onlineSignal.JobId?.ToString("N"),
                onlineSubmissionKey = onlineSignal.SubmissionKey,
                onlineStopVersion = onlineSignal.StopVersion,
                onlineMonotonicTimestamp = onlineSignal.MonotonicTimestamp,
                hasSuspendedTaskContext,
                takeoverActive = PreemptionGate.IsArmed,
                suspendedTakeoverTicket = suspendedCtx?.TakeoverTicket,
                assistantRecovery = CoordinatedAssistantRecovery.ReadCheckpoint(
                    InstanceIpcProtocol.GetStringOrNull(request.Data, "recoveryBatchId"),
                    InstanceIpcProtocol.GetStringOrNull(request.Data, "recoveryControlIdentity")),
                suspendedTaskType,
                suspendedTaskName,
                // [切片7] 任务协调层扩展（spec §4.4，纯增量字段）
                slotOccupied = taskSlotOccupied
                               || registryRunningJob != null, // [A3.3] 与 running 同并集口径
                queueDepth,        // 协调器在队任务数（未协商 task.queue 的老客户端不受影响）
                currentTaskHandle, // 在跑任务的 handle（协调器派发时登记，手动任务为 null）
                bgiEpoch = new { processId = taskStatusEpoch.ProcessId, startTicksUtc = taskStatusEpoch.StartTicksUtc },
                executionIdentityAvailable = executionSnapshot is not null,
                executionInstanceId = executionSnapshot?.ExecutionInstanceId.ToString("N"),
                executionStateRevision = executionSnapshot?.StateRevision,
                planCheckpointPhase = executionSnapshot?.PlanCheckpointPhase,
                executionRunId = executionSnapshot?.RunId.ToString("N"),
                executionJobId = executionSnapshot?.JobId?.ToString("N"),
                executionSubmissionKey = executionSnapshot?.SubmissionKey,
                executionKind = executionSnapshot?.Kind.ToString(),
                executionSource = executionSnapshot?.Source.ToString(),
                executionName = executionSnapshot?.Name,
                executionStopRequested = executionSnapshot?.StopRequested,
                // [R5 A4 第二步] 退出凭证查询结果：只按身份回答，绝不由 executionIdle 反推。
                // executionExitQueryInstanceId 明确回答"这条 confirmed 说的是哪一颗执行根"——
                // 它与本响应里的 executionInstanceId（当前活动根）可能不同，消费方不得混用。
                executionExitConfirmed = exitConfirmed,
                executionExitReason = exitReason,
                executionExitQueryInstanceId = exitQueryInstanceId?.ToString("N"),
                executionExitAtUtc = exitAtUtc,
                executionExitObservedOutcome = exitObservedOutcome,
                executionExitResult = exitResult,
                executionExitStopRequested = exitStopRequested,
                // 停止来源归属（manual_stop／directional_stop_requested／lease_expired 等）；未发起停止时为 null。
                executionExitStopSource = exitStopSource,
                executionExitOrder = exitOrder,
                // **同一 run 身份**的已登记派生作业证据（null＝不可判定：注册表未创建/读取失败/无根作业 ID/
                // 无 run 身份/链不完整；**不是**"没有派生任务"）。不覆盖未登记叶子、逃逸任务与 run 身份缺失的作业。
                // 只暴露**观测事实**，不给任何肯定结论：`AtExit=0` 仅表示本次采样未观察到可达且未终局的派生作业，
                // **不得**据此宣称叶子/逃逸任务已退出，也不得作为放行条件（见 §24.103）。
                executionExitRegisteredSameRunDescendantsAtExit = exitDescendantsAtExit,
                executionExitRegisteredSameRunDescendantsStillOpenNow = exitDescendantsStillOpen
            });
        }
        catch (Exception ex)
        {
            return InstanceIpcEnvelope.Failure(request, "task_status_failed", $"查询任务状态失败: {ex.Message}");
        }
    }

    internal object CreateReadOnlyStatusSnapshot()
    {
        var request = InstanceIpcEnvelope.Request(InstanceOperations.TaskStatus);
        var response = HandleTaskStatus(null!, request);
        if (response.Success != true || response.Data is null)
            throw new InvalidOperationException(response.ErrorMessage ?? "任务状态读取失败");
        var data = response.Data;
        using var currentProcess = Process.GetCurrentProcess();
        var taskStatusEpoch = BetterGenshinImpact.Service.Execution.JobRegistry.CurrentEpoch;
        return new
        {
            windowsSessionId = _context.WindowsSessionId,
            processId = _context.ProcessId,
            startedAt = _context.StartedAt,
            processStartTicks = currentProcess.StartTime.ToUniversalTime().Ticks,
            bgiEpoch = new { processId = taskStatusEpoch.ProcessId, startTicksUtc = taskStatusEpoch.StartTicksUtc },
            running = data["running"]?.ToObject<bool>() ?? false,
            taskPaused = data["taskPaused"]?.ToObject<bool>() ?? false,
            taskName = data["taskName"]?.ToObject<string>(),
            groupName = data["groupName"]?.ToObject<string>(),
            executionIdentityAvailable = data["executionIdentityAvailable"]?.ToObject<bool>() ?? false,
            executionInstanceId = data["executionInstanceId"]?.ToObject<string>(),
            executionStateRevision = data["executionStateRevision"]?.ToObject<long?>(),
            executionRunId = data["executionRunId"]?.ToObject<string>(),
            executionJobId = data["executionJobId"]?.ToObject<string>(),
            executionKind = data["executionKind"]?.ToObject<string>(),
            executionSource = data["executionSource"]?.ToObject<string>(),
            executionName = data["executionName"]?.ToObject<string>(),
            executionStopRequested = data["executionStopRequested"]?.ToObject<bool?>(),
            // 任务详情字段（监控端桌宠面板按执行端显示完整信息用；旧客户端忽略未知字段无兼容风险）
            wasCancelled = data["wasCancelled"]?.ToObject<bool>() ?? false,
            autoHoeingRunning = data["autoHoeingRunning"]?.ToObject<bool>() ?? false,
            autoHoeingMultiplayer = data["autoHoeingMultiplayer"]?.ToObject<bool?>(),
            autoHoeingProgress = data["autoHoeingProgress"]?.ToObject<string>(),
            roomPlayerCount = data["roomPlayerCount"]?.ToObject<int>() ?? 0,
            currentRouteDisplay = data["currentRouteDisplay"]?.ToObject<string>(),
            currentScriptRouteName = data["currentScriptRouteName"]?.ToObject<string>(),
            scriptTaskProgress = data["scriptTaskProgress"]?.ToObject<string>(),
            // 好感任务进度文本（监控端桌宠"好感进度"行数据源；缺它监控模式永远看不到好感进度）
            friendshipProgress = data["friendshipProgress"]?.ToObject<string>()
        };
    }


    internal InstanceIpcEnvelope HandleConfigList(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        try
        {
            var basePath = AppContext.BaseDirectory;
            var scriptGroupPath = Path.Combine(BetterGenshinImpact.Core.Config.Global.UserRoot, "ScriptGroup");
            var oneDragonPath = Path.Combine(BetterGenshinImpact.Core.Config.Global.UserRoot, "OneDragon");

            // 房间编辑器仅查询本房显式绑定的组。普通目录请求仍走原逻辑。
            if (request.Data?["roomGroups"] is JArray bound)
            {
                var names = new List<string>();
                var tasks = new Dictionary<string, List<string>>();
                foreach (var value in bound)
                {
                    var name = value.Type == JTokenType.String ? value.Value<string>() : null;
                    if (!GroupConfigWriteContract.IsValidGroupName(name))
                        return InstanceIpcEnvelope.Failure(request, "invalid_group", "绑定组名称无效");
                    if (tasks.ContainsKey(name!)) continue;
                    var path = Path.Combine(scriptGroupPath, name + ".json");
                    if (!File.Exists(path)) continue;
                    if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                        return InstanceIpcEnvelope.Failure(request, "invalid_group", "绑定组文件不可用");
                    var document = JObject.Parse(File.ReadAllText(path));
                    names.Add(name!);
                    tasks[name!] = (TaskConfigurationContract.Property(document, "projects") as JArray ?? [])
                        .OfType<JObject>().Where(item => TaskConfigurationContract.Property(item, "type")?.ToString() == "SoloTask")
                        .Select(item => TaskConfigurationContract.Property(item, "name")?.ToString() ?? "").ToList();
                }
                // 组名是数据而不是协议属性。避免 IPC 的 camelCase 将 G 或首字母大写的实际组名改掉。
                return InstanceIpcEnvelope.Response(request, new { configGroups = names, configGroupTasks = JObject.FromObject(tasks) });
            }

            // 读取配置组列表
            var configGroupNames = new List<string>();
            var configGroupTasks = new Dictionary<string, List<string>>();
            var configGroupTasksWithStatus = new Dictionary<string, List<object>>();
            if (Directory.Exists(scriptGroupPath))
            {
                foreach (var file in Directory.GetFiles(scriptGroupPath, "*.json"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (name == null) continue;
                    configGroupNames.Add(name);

                    try
                    {
                        var json = File.ReadAllText(file);
                        using var doc = System.Text.Json.JsonDocument.Parse(json);
                        var root = doc.RootElement;
                        var tasks = new List<string>();
                        var tasksWithStatus = new List<object>();
                        if (root.TryGetProperty("projects", out var projects))
                        {
                            foreach (var project in projects.EnumerateArray())
                            {
                                var pName = project.TryGetProperty("name", out var taskName)
                                    ? taskName.GetString() ?? ""
                                    : "";
                                var pIndex = project.TryGetProperty("index", out var idx)
                                    ? idx.GetInt32() : tasks.Count + 1;
                                var pStatus = project.TryGetProperty("status", out var statusEl)
                                    ? statusEl.GetString() ?? "Enabled" : "Enabled";
                                tasks.Add(pName);
                                var pType = project.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                                tasksWithStatus.Add(new { name = pName, index = pIndex, status = pStatus, type = pType });
                            }
                        }
                        configGroupTasks[name] = tasks;
                        configGroupTasksWithStatus[name] = tasksWithStatus;
                    }
                    catch
                    {
                        // 单个文件解析失败不影响其他
                    }
                }
            }

            // 读取一条龙列表
            var oneClickConfigNames = new List<string>();
            var oneClickTasks = new Dictionary<string, List<string>>();
            var oneClickTasksWithStatus = new Dictionary<string, List<object>>();
            if (Directory.Exists(oneDragonPath))
            {
                foreach (var file in Directory.GetFiles(oneDragonPath, "*.json"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (name == null) continue;
                    oneClickConfigNames.Add(name);

                    try
                    {
                        var json = BetterGenshinImpact.Core.Config.OneDragonCompatibility
                            .Project(File.ReadAllBytes(file), file).ToString();
                        using var doc = System.Text.Json.JsonDocument.Parse(json);
                        var root = doc.RootElement;
                        var tasks = new List<string>();
                        var tasksWithStatus = new List<object>();
                        // R3 原生形状：TaskEnabledList {任务Id:bool} + TaskDefinitions {任务Id:名称} + TaskOrder [任务Id]
                        if (root.TryGetProperty("TaskEnabledList", out var taskList)
                            || root.TryGetProperty("taskEnabledList", out taskList))
                        {
                            var orderedKeys = new List<string>();
                            if ((root.TryGetProperty("TaskOrder", out var orderEl) || root.TryGetProperty("taskOrder", out orderEl))
                                && orderEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                            {
                                foreach (var idEl in orderEl.EnumerateArray())
                                {
                                    if (idEl.ValueKind == System.Text.Json.JsonValueKind.String && idEl.GetString() is { } idStr)
                                        orderedKeys.Add(idStr);
                                }
                            }
                            else
                            {
                                foreach (var entry in taskList.EnumerateObject()) orderedKeys.Add(entry.Name);
                            }

                            foreach (var key in orderedKeys)
                            {
                                if (!taskList.TryGetProperty(key, out var enabledEl) || enabledEl.ValueKind != System.Text.Json.JsonValueKind.True && enabledEl.ValueKind != System.Text.Json.JsonValueKind.False)
                                    continue;
                                var tName = (root.TryGetProperty("TaskDefinitions", out var defsEl) || root.TryGetProperty("taskDefinitions", out defsEl))
                                    && defsEl.ValueKind == System.Text.Json.JsonValueKind.Object
                                    && defsEl.TryGetProperty(key, out var nameEl) && nameEl.ValueKind == System.Text.Json.JsonValueKind.String
                                    ? nameEl.GetString() ?? key : key;
                                var tEnabled = enabledEl.GetBoolean();
                                tasks.Add(tName);
                                // R3 原生身份：任务键为 GUID 字符串 taskId（旧数字 index 键退出）
                                tasksWithStatus.Add(new { name = tName, taskId = key, enabled = tEnabled });
                            }
                        }
                        oneClickTasks[name] = tasks;
                        oneClickTasksWithStatus[name] = tasksWithStatus;
                    }
                    catch
                    {
                        // 单个文件解析失败不影响其他
                    }
                }
            }

            // 读取快捷键列表（用栈遍历避免递归方法定义）
            var hotkeys = new List<object>();
            try
            {
                var hotkeyVm = System.Windows.Application.Current is App
                    ? App.ServiceProvider.GetService<BetterGenshinImpact.ViewModel.Pages.HotKeyPageViewModel>() : null;
                if (hotkeyVm != null)
                {
                    var stack = new Stack<BetterGenshinImpact.Model.HotKeySettingModel>();
                    foreach (var m in hotkeyVm.HotKeySettingModels) stack.Push(m);
                    while (stack.Count > 0)
                    {
                        var current = stack.Pop();
                        if (!current.IsDirectory && !current.HotKey.IsEmpty)
                        {
                            hotkeys.Add(new { configName = current.ConfigPropertyName, functionName = current.FunctionName, hotkeyText = current.HotKey.ToString() });
                        }
                        if (current.Children != null)
                            foreach (var child in current.Children) stack.Push(child);
                    }
                }
            }
            catch
            {
                // 快捷键读取失败不影响其他功能
            }

            return InstanceIpcEnvelope.Response(request, new
            {
                configGroups = configGroupNames,
                configGroupTasks,
                configGroupTasksWithStatus,
                oneClickConfigs = oneClickConfigNames,
                oneClickTasks,
                oneClickTasksWithStatus,
                independentTasks = ViewModel.Pages.TaskSettingsPageViewModel.IndependentTasks(GameTask.TaskContext.Instance().Config.AutoArtifactSalvageConfig),
                hotkeys
            });
        }
        catch (Exception ex)
        {
            return InstanceIpcEnvelope.Failure(request, "config_list_failed", $"读取配置列表失败: {ex.Message}");
        }
    }

    /// <summary>执行指定快捷键：通过 HotKeyPageViewModel 的 HotKeySettingModels 找到匹配模型并触发其 Action。</summary>
    internal async Task<InstanceIpcEnvelope> HandleExecuteHotkey(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        try
        {
            var hotkeyConfigName = request.Data?["hotkeyConfigName"]?.ToString();
            if (string.IsNullOrEmpty(hotkeyConfigName))
                return InstanceIpcEnvelope.Failure(request, "invalid_param", "hotkeyConfigName 为空");

            var hotkeyVm = App.ServiceProvider.GetService<BetterGenshinImpact.ViewModel.Pages.HotKeyPageViewModel>();
            if (hotkeyVm == null)
                return InstanceIpcEnvelope.Failure(request, "vm_unavailable", "快捷键服务不可用");

            var model = FindModelByConfigName(hotkeyVm.HotKeySettingModels, hotkeyConfigName);
            if (model == null || model.IsDirectory)
                return InstanceIpcEnvelope.Failure(request, "not_found", $"快捷键 {hotkeyConfigName} 未找到");

            var action = model.OnKeyPressAction ?? model.OnKeyDownAction ?? model.OnKeyUpAction;
            if (action == null)
                return InstanceIpcEnvelope.Failure(request, "no_action", $"快捷键 {hotkeyConfigName} 无执行回调");

            // 暂停/继续在 UI 队列里也可能迟到。以接收时的团购作业为目标，不把切换动作交给下一轮。
            Guid? PurchasePauseTarget() => hotkeyConfigName == "SuspendHotkey" && BgiTaskCoordinator.IsCreated
                ? BgiTaskCoordinator.Instance.PurchasePauseHandle : null;
            var pauseTarget = PurchasePauseTarget();
            if (hotkeyConfigName == "SuspendHotkey" && request.Data?["expectedPurchaseJob"]?.Value<string>() is { } expected
                && (expected.Length == 0 ? pauseTarget != null : !Guid.TryParse(expected, out var job) || job != pauseTarget))
                return InstanceIpcEnvelope.Failure(request, "not_current", "团购作业已变化，未切换其他任务的暂停状态");
            var executed = await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (pauseTarget != PurchasePauseTarget()) return false;
                if (pauseTarget is { } purchaseHandle)
                    return BgiTaskCoordinator.Instance.TryTogglePurchasePause(purchaseHandle);
                using var authority = hotkeyConfigName is "CancelTaskHotkey" or "BgiEnabledHotkey" or "SuspendHotkey"
                    ? null : ExecutionScope.UseTakeoverTicket(InstanceIpcProtocol.GetStringOrNull(request.Data, "takeoverTicket"));
                action(null, new Fischless.HotkeyCapture.KeyPressedEventArgs(0, System.Windows.Forms.Keys.None));
                return true;
            });
            if (!executed) return InstanceIpcEnvelope.Failure(request, "not_current", "原团购任务已经结束或被停止，暂停或继续未执行");
            return InstanceIpcEnvelope.Response(request, new { status = "executed", hotkeyConfigName });
        }
        catch (Exception ex)
        {
            return InstanceIpcEnvelope.Failure(request, "execute_failed", $"执行快捷键失败: {ex.Message}");
        }
    }

    private static BetterGenshinImpact.Model.HotKeySettingModel? FindModelByConfigName(
        System.Collections.ObjectModel.ObservableCollection<BetterGenshinImpact.Model.HotKeySettingModel> models,
        string configName)
    {
        foreach (var m in models)
        {
            if (!m.IsDirectory && m.ConfigPropertyName == configName)
                return m;
            if (m.Children != null)
            {
                var child = FindModelByConfigName(m.Children, configName);
                if (child != null)
                    return child;
            }
        }
        return null;
    }

    /// <summary>关闭游戏：调用 BGI 已有的 SystemControl.CloseGame()。</summary>
    /// <summary>R4.6 E1'：前置/收尾操作面入口（作业化生命周期；经 CommandPlane 派发，审计项目由桩替代）。</summary>
    internal InstanceIpcEnvelope HandlePrerequisiteOperation(InstanceConnection connection, InstanceIpcEnvelope request)
        => BetterGenshinImpact.Service.ExternalInterface.ExternalInterfacePrerequisitePlane.Dispatch(request);

    internal InstanceIpcEnvelope HandleCloseGame(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        try
        {
            BetterGenshinImpact.GameTask.SystemControl.CloseGame();
            return InstanceIpcEnvelope.Response(request, new { status = "closed" });
        }
        catch (Exception ex)
        {
            return InstanceIpcEnvelope.Failure(request, "close_failed", $"关闭游戏失败: {ex.Message}");
        }
    }

    /// <summary>设置任务启用状态：改 ScriptGroup.json（配置组）或 OneDragon 配置（一条龙）并写回。</summary>
    internal async Task<InstanceIpcEnvelope> HandleSetTaskEnabled(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        var response = await ExternalInterfaceConfigurationPlane.DispatchAsync(request);
        if (response.Success == true && BetterGenshinImpact.GameTask.Common.TaskControl.TaskSemaphore.CurrentCount > 0)
            _ = Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (InstanceIpcProtocol.GetStringOrNull(request.Data, "groupName") != null)
                        App.ServiceProvider.GetService<BetterGenshinImpact.ViewModel.Pages.ScriptControlViewModel>()?.ReloadScriptGroups();
                    else
                        App.ServiceProvider.GetService<BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel>()?.InitConfigList();
                }
                catch (Exception ex) { _logger.LogWarning(ex, "配置已应用，页面刷新失败"); }
            });
        return response;
    }

    /// <summary>任务中心保存 BGI 内部任务后刷新原生编辑器，避免旧内存覆盖刚写入的配置。</summary>
    internal void RefreshResourceEditorsAfterLayout(InstanceIpcEnvelope request)
    {
        if (BetterGenshinImpact.GameTask.Common.TaskControl.TaskSemaphore.CurrentCount <= 0) return;
        _ = Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (InstanceIpcProtocol.GetStringOrNull(request.Data, "groupName") != null)
                {
                    App.ServiceProvider.GetService<BetterGenshinImpact.ViewModel.Pages.ScriptControlViewModel>()?.ReloadScriptGroups();
                    App.ServiceProvider.GetService<BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel>()?.ReadScriptGroup();
                }
                else App.ServiceProvider.GetService<BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel>()?.InitConfigList();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "内部任务配置已保存，BGI 页面刷新失败"); }
        });
    }

    /// <summary>
    /// 判定"当前在跑的项目"是否为「联机锄地上线」信号任务（供 task.suspend 的独立/配置组分流使用）。
    /// 按项目内容识别：任务注册名（<see cref="NotifyOnlineTask.TaskName"/>）+ 独立任务项目恒为空的 FolderName
    /// （<c>ScriptGroupProject.BuildSoloTaskProject</c> 构造时 FolderName=""），不按组名——用户可以把组叫任何名字。
    /// JS/Pathing/KeyMouse 项目的 FolderName 均非空，不会误判；Shell 项目 FolderName 虽为空但 Name 是命令串，也不会撞名。
    /// </summary>
    internal static bool IsOnlineSignalTask(string? projectName, string? folderName)
        => BetterGenshinImpact.Service.Execution.SuspendContextCapture.IsOnlineSignalTask(projectName, folderName);

    private sealed record TargetedSuspendReceipt(Guid? InstanceId, long? StateRevision, long StopVersion,
        Newtonsoft.Json.Linq.JObject Data, ExecutionScope.TargetedSuspendTarget? Target = null);
    private static readonly SemaphoreSlim TargetedSuspendGate = new(1, 1);
    private static readonly Dictionary<string, TargetedSuspendReceipt> TargetedSuspendReceipts = new();
    private static readonly Queue<string> TargetedSuspendReceiptOrder = new();

    internal async Task<InstanceIpcEnvelope> HandleTaskSuspend(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        try
        {
            var ticket = InstanceIpcProtocol.GetStringOrNull(request.Data, "takeoverTicket");
            if (string.IsNullOrWhiteSpace(ticket))
                return InstanceIpcEnvelope.Failure(request, "capability_required", "可靠接管需要升级助手并提供 takeoverTicket");
            if (request.Data?.Property("expectedExecutionInstanceId") is null
                || request.Data.Property("expectedStateRevision") is null)
                return InstanceIpcEnvelope.Failure(request, "capability_required",
                    "可靠接管需要 execution.targetedSuspend.v1；必须显式提供目标执行实例及修订号，空闲目标使用 null/null");
            if (!TryReadSuspendTarget(request, out var expectedInstanceId, out var expectedRevision)
                || !TryReadEpochIdentity(request.Data, out var processId, out var startTicksUtc))
                return InstanceIpcEnvelope.Failure(request, "invalid_request", "接管目标或 bgiEpoch 形状错误，未执行接管");
            if (processId != JobRegistry.CurrentEpoch.ProcessId
                || startTicksUtc != JobRegistry.CurrentEpoch.StartTicksUtc)
                return InstanceIpcEnvelope.Failure(request, "stale_epoch", "BGI 进程身份已改变或未知，不能重放旧接管意图");
            var stopVersion = ExecutionScope.StopVersionNow;
            if (request.Data?["retainUntilAcknowledged"]?.Value<bool>() == true)
            {
                if (request.Data?["expectedStopVersion"] is not { Type: JTokenType.Integer } frozenStop)
                    return InstanceIpcEnvelope.Failure(request, "invalid_request", "状态接续接管必须冻结首次请求的 expectedStopVersion");
                if (frozenStop.Value<long>() != stopVersion)
                    return InstanceIpcEnvelope.Failure(request, "manual_stop_fence", "用户已停止原批次，迟到接管不得重新执行");
                stopVersion = frozenStop.Value<long>();
            }
            if (!await TargetedSuspendGate.WaitAsync(PreemptionGate.QuiesceBound))
                return InstanceIpcEnvelope.Failure(request, "takeover_busy", "另一接管请求尚未完成，本请求未产生副作用");
            try
            {
                if (CheckManualStopCooldown(request, "task.suspend") is { } stopped) return stopped;
                if (InstanceIpcProtocol.GetStringOrNull(request.Data, "recoveryStopSignal") is { } stopSignal)
                {
                    if (!ExecutionScope.RegisterCoordinatedStopSignal(stopSignal, stopVersion, out var stopError))
                        return InstanceIpcEnvelope.Failure(request, stopError!, "原批次停止事实已撤销或不可确认，不能重放");
                    CoordinatedAssistantRecovery.Register(connection?.ClientProcessId, connection?.ClientSessionId,
                        stopSignal, InstanceIpcProtocol.GetStringOrNull(request.Data, "recoveryDataRoot"));
                }
                var receiptOnly = request.Data?["receiptOnly"]?.Value<bool>() == true;
                if (TargetedSuspendReceipts.TryGetValue(ticket, out var previous))
                {
                    // A read does not bind this ticket to the caller's current root, cancel it,
                    // or replace the recovery context. Actual suspend still requires the original identity.
                    if (!receiptOnly && (previous.InstanceId != expectedInstanceId || previous.StateRevision != expectedRevision))
                        return InstanceIpcEnvelope.Failure(request, "takeover_identity_mismatch", "同一接管票据不能改绑另一执行目标");
                    if (previous.StopVersion != ExecutionScope.StopVersionNow)
                        return InstanceIpcEnvelope.Failure(request, "stale_ticket", "用户已停止原接管，不能重放旧回执");
                    if (!PreemptionGate.Renew(ticket))
                        return InstanceIpcEnvelope.Failure(request, "stale_ticket", "接管票据已撤销或过期，不能重放旧回执");
                    var replay = (Newtonsoft.Json.Linq.JObject)previous.Data.DeepClone();
                    if (PreemptionGate.WasRetained(ticket) && previous.Target != null)
                        replay["quiesceConfirmed"] = previous.Target.ObserveQuiescence();
                    replay["replayed"] = true;
                    replay["receiptOnly"] = receiptOnly;
                    return InstanceIpcEnvelope.Response(request, replay);
                }
                if (receiptOnly)
                    return InstanceIpcEnvelope.Failure(request, "receipt_not_found", "原票据暂无接管回执；查询不会建立或更改接管");
                var config = BetterGenshinImpact.GameTask.TaskContext.Instance().Config;
                BetterGenshinImpact.Core.Config.SuspendedTaskContext? context = null;
                if (!ExecutionScope.TrySuspendTarget(ticket, expectedInstanceId, expectedRevision, stopVersion, ManualStopCooldownWindow,
                    (snapshot, capturedStopVersion) =>
                    {
                        config.SuspendedTaskContext = null;
                        if (snapshot != null && SuspendContextCapture.Save(_logger, snapshot, "IPC task.suspend"))
                        {
                            context = config.SuspendedTaskContext!;
                            context.TakeoverTicket = ticket;
                            context.StopVersion = capturedStopVersion;
                        }
                    }, out var target, out var refusal,
                    continueOnRecoveryFailure: request.Data?["retainUntilAcknowledged"]?.Value<bool>() == true))
                {
                    var reason = refusal switch
                    {
                        "manual_stop_cooldown" => "BGI 刚收到手动停止操作，仍在停止保护期内",
                        "manual_stop_version_conflict" => "助手发出请求后，BGI 已收到新的停止操作",
                        "execution_identity_unavailable" => "执行位置正被占用，BGI 无法确认占用它的任务",
                        "not_current" => "当前执行的任务或其状态与助手指定的目标不符",
                        "takeover_identity_mismatch" => "已有接管记录，无法将这次请求绑定到原目标",
                        _ => "无法核对原任务的身份或状态"
                    };
                    _logger.LogWarning("[IPC task.suspend] BGI 拒绝了本次接管请求。原因：{Reason}（错误码 {Code}，请求 {RequestId:N}）。",
                        reason, refusal, request.RequestId);
                    return InstanceIpcEnvelope.Failure(request, refusal!, "接管目标已经变化或身份不可用；未取消当前任务，也不构成退出证明");
                }
                if (request.Data?["retainUntilAcknowledged"]?.Value<bool>() == true
                    && !PreemptionGate.RetainUntilReleased(ticket))
                    return InstanceIpcEnvelope.Failure(request, "stale_ticket", "接管已经明确撤销，不能继续原动作");
                var confirmed = await WaitSuspendTargetReleasedBoundedAsync(target!);
                if (!PreemptionGate.Authorize(ticket) || stopVersion != ExecutionScope.StopVersionNow)
                    return InstanceIpcEnvelope.Failure(request, "stale_ticket", "接管期间票据已被停止或撤销，未授权启动新任务");
                if (target!.RecoveryWarning is { } warning)
                {
                    _logger.LogWarning("[IPC task.suspend] 保存原任务的恢复位置时出现异常，本次接管继续。原因：{Reason}（请求 {RequestId:N}）。", warning, request.RequestId);
                }
                if (confirmed)
                {
                    _logger.LogInformation("[IPC task.suspend] {Result:l}。BGI 正在准备接管回执（请求 {RequestId:N}）。",
                        expectedInstanceId.HasValue ? "原任务已退出并释放执行位置" : "接管时本机没有正在执行的任务", request.RequestId);
                }
                var data = Newtonsoft.Json.Linq.JObject.FromObject(new
                {
                    status = context == null && target!.RecoverySnapshot is null ? "no_task" : "suspended",
                    liveTask = expectedInstanceId != null, quiesceConfirmed = confirmed, takeoverTicket = ticket,
                    recoveryWarning = target!.RecoveryWarning,
                    recoverySnapshot = target.RecoverySnapshot,
                    expectedExecutionInstanceId = expectedInstanceId?.ToString("N"), expectedStateRevision = expectedRevision,
                    replayed = false,
                    taskType = context?.TaskType, groupName = context?.GroupName, taskIndex = context?.TaskIndex,
                    workflowRunId = context?.RootRunId, nodeId = context?.NodeId,
                    occurrence = context?.Occurrence, iteration = context?.Iteration,
                    attempt = context?.Attempt, originalJobId = context?.AttemptId,
                    configRevision = context?.ConfigRevision,
                    planNextTaskIndex = context?.PlanNextTaskIndex,
                    planCheckpointPhase = context?.PlanCheckpointPhase,
                    planNextFolderName = context?.PlanNextFolderName,
                    planNextProjectName = context?.PlanNextProjectName,
                    planNextDragonTaskId = context?.PlanNextDragonTaskId,
                    planPreExecution = context?.PlanPreExecution
                });
                TargetedSuspendReceipts[ticket] = new(expectedInstanceId, expectedRevision, stopVersion, (JObject)data.DeepClone(), target);
                TargetedSuspendReceiptOrder.Enqueue(ticket);
                var suspendEvictions = TargetedSuspendReceiptOrder.Count;
                while (TargetedSuspendReceiptOrder.Count > 256 && suspendEvictions-- > 0)
                {
                    var old = TargetedSuspendReceiptOrder.Dequeue();
                    if (PreemptionGate.WasRetained(old)) { TargetedSuspendReceiptOrder.Enqueue(old); continue; }
                    TargetedSuspendReceipts.Remove(old);
                }
                return InstanceIpcEnvelope.Response(request, data);
            }
            finally { TargetedSuspendGate.Release(); }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[IPC task.suspend] BGI 处理助手接管请求时出现异常，本次未返回原任务的退出确认。原因：{Reason}（请求 {RequestId:N}）。",
                ex.GetBaseException().Message, request.RequestId);
            return InstanceIpcEnvelope.Failure(request,
                ex.Message is "stale_ticket" or "takeover_conflict" ? ex.Message : "task_suspend_failed", ex.Message);
        }
    }

    private static bool TryReadSuspendTarget(InstanceIpcEnvelope request, out Guid? instanceId, out long? revision)
    {
        instanceId = null;
        revision = null;
        var rawId = request.Data?["expectedExecutionInstanceId"];
        var rawRevision = request.Data?["expectedStateRevision"];
        if (rawId?.Type == Newtonsoft.Json.Linq.JTokenType.Null
            && rawRevision?.Type == Newtonsoft.Json.Linq.JTokenType.Null) return true;
        if (rawId?.Type != Newtonsoft.Json.Linq.JTokenType.String
            || !Guid.TryParse(rawId.Value<string>(), out var parsedId) || parsedId == Guid.Empty
            || !TryReadJsonInteger(rawRevision, out var parsedRevision) || parsedRevision <= 0) return false;
        instanceId = parsedId;
        revision = parsedRevision;
        return true;
    }

    private async Task<bool> WaitSuspendTargetReleasedBoundedAsync(ExecutionScope.TargetedSuspendTarget target)
    {
        var deadline = DateTime.UtcNow + PreemptionGate.QuiesceBound;
        while (DateTime.UtcNow < deadline)
        {
            if (target.ObserveQuiescence()) return true;
            await Task.Delay(100);
        }
        _logger.LogWarning("[IPC task.suspend] 等待原任务让位已达 {Seconds} 秒，BGI 仍未确认原任务退出并释放执行位置（原任务 {TaskName}）。",
            PreemptionGate.QuiesceBound.TotalSeconds, target.RecoverySnapshot?.GroupName ?? target.RecoverySnapshot?.ProjectName ?? "名称未记录");
        return false;
    }

    private readonly SemaphoreSlim _resumeGate = new(1, 1);
    private readonly object _resumeReceiptsSync = new();
    private readonly Dictionary<string, (Guid AttemptId, string Status, string? SubmissionKey)> _resumeReceipts = new();

    private bool TryGetResumeReceipt(string ticket, out (Guid AttemptId, string Status, string? SubmissionKey) receipt)
    {
        lock (_resumeReceiptsSync) return _resumeReceipts.TryGetValue(ticket, out receipt);
    }

    internal static int ResumeGroupStartIndex(BetterGenshinImpact.Core.Config.SuspendedTaskContext context,
        bool planContinuation)
        => planContinuation && context.PlanCheckpointPhase == "between"
            ? context.PlanNextTaskIndex ?? 0 : context.TaskIndex + 1;

    internal static string? ResumeDragonStartTaskId(BetterGenshinImpact.Core.Config.SuspendedTaskContext context,
        bool planContinuation)
        => planContinuation && context.PlanCheckpointPhase == "betweenDragon"
            ? context.PlanNextDragonTaskId : context.OneDragonTaskId;

    private static readonly object NativeRetrySnapshotGate = new();
    private static readonly Dictionary<string, JObject> NativeRetrySnapshots = new();

    internal static void ReleaseUnadmittedResume(string ticket,
        BetterGenshinImpact.Core.Config.SuspendedTaskContext context, bool admitted)
    {
        if (admitted) return;
        if (PreemptionGate.Release(ticket))
        {
            var config = BetterGenshinImpact.GameTask.TaskContext.Instance().Config;
            if (ReferenceEquals(config.SuspendedTaskContext, context)) config.SuspendedTaskContext = null;
        }
        lock (NativeRetrySnapshotGate) NativeRetrySnapshots.Remove(ticket);
    }

    internal static string? RestoreNativeRetrySnapshot(string ticket, JObject raw, long expectedStopVersion,
        string recoveryStopSignal)
    {
        if (!PreemptionGate.WasRetained(ticket) || !PreemptionGate.Authorize(ticket)) return "stale_ticket";
        if (expectedStopVersion != ExecutionScope.StopVersionNow) return "manual_stop_fence";
        if (!ExecutionScope.RegisterCoordinatedStopSignal(recoveryStopSignal, expectedStopVersion, out var signalError))
            return signalError;
        SuspendContextCapture.Snapshot? snapshot;
        try { snapshot = raw.ToObject<SuspendContextCapture.Snapshot>(); }
        catch (Exception) { return "invalid_recovery_snapshot"; }
        if (snapshot is null || raw.GetValue("ManagedByWorkflow", StringComparison.OrdinalIgnoreCase)?.Type != JTokenType.Boolean
            || snapshot.ManagedByWorkflow || snapshot.NodeId is not null) return "managed_resume_required";
        if (snapshot.TaskType is not ("group" or "onedragon" or "solo")
            || string.IsNullOrWhiteSpace(snapshot.TaskType == "solo" ? snapshot.ProjectName : snapshot.GroupName))
            return "invalid_recovery_snapshot";
        lock (NativeRetrySnapshotGate)
        {
            var config = BetterGenshinImpact.GameTask.TaskContext.Instance().Config;
            if (NativeRetrySnapshots.TryGetValue(ticket, out var previous))
            {
                if (!JToken.DeepEquals(previous, raw)) return "recovery_snapshot_conflict";
            }
            else if (config.SuspendedTaskContext is not null) return "recovery_context_conflict";
            if (!ExecutionScope.RestoreRecoveryIfStillOwned(ticket, expectedStopVersion, () =>
                {
                    if (config.SuspendedTaskContext is null && SuspendContextCapture.Save(
                        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, snapshot, "原生恢复重试")
                        && config.SuspendedTaskContext is { } restored)
                    { restored.TakeoverTicket = ticket; restored.StopVersion = expectedStopVersion; }
                    NativeRetrySnapshots[ticket] = (JObject)raw.DeepClone();
                })) return "task_busy";
            return null;
        }
    }

    internal async Task<string?> RestoreLostOriginalSuspendContextAsync(string ticket)
    {
        await TargetedSuspendGate.WaitAsync();
        try
        {
            var config = BetterGenshinImpact.GameTask.TaskContext.Instance().Config;
            if (config.SuspendedTaskContext is not null) return null;
            if (!TargetedSuspendReceipts.TryGetValue(ticket, out var original)
                || original.Target?.RecoverySnapshot is not { } snapshot) return null;
            if (original.StopVersion != ExecutionScope.StopVersionNow || !PreemptionGate.Authorize(ticket))
                return "stale_ticket";
            if (!original.Target.ObserveQuiescence()) return "task_busy";
            if (!ExecutionScope.RestoreRecoveryIfStillOwned(ticket, original.StopVersion, () =>
                {
                    // The retained original snapshot is independent of auxiliary save/log callbacks.
                    if (SuspendContextCapture.Save(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                        snapshot, "原票据接续") && config.SuspendedTaskContext is { } restored)
                    { restored.TakeoverTicket = ticket; restored.StopVersion = original.StopVersion; }
                })) return "task_busy";
            return null;
        }
        finally { TargetedSuspendGate.Release(); }
    }

    internal async Task<InstanceIpcEnvelope> HandleTaskResume(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        await _resumeGate.WaitAsync();
        try
        {
            var ticket = InstanceIpcProtocol.GetStringOrNull(request.Data, "takeoverTicket");
            if (ticket != null && TryGetResumeReceipt(ticket, out var receipt))
                return InstanceIpcEnvelope.Response(request, new { status = receipt.Status, attemptId = receipt.AttemptId,
                    idempotencyKey = receipt.SubmissionKey });
            if (!PreemptionGate.Authorize(ticket))
                return InstanceIpcEnvelope.Failure(request, "stale_ticket", "恢复/释放票据无效");
            var config = BetterGenshinImpact.GameTask.TaskContext.Instance().Config;
            if (request.Data?["recoverySnapshot"] is JObject retrySnapshot)
            {
                if (request.Data?["planContinuation"] is JObject || ticket is null
                    || request.Data?["expectedStopVersion"] is not { Type: JTokenType.Integer } expectedStop
                    || InstanceIpcProtocol.GetStringOrNull(request.Data, "recoveryStopSignal") is not { } stopSignal)
                    return InstanceIpcEnvelope.Failure(request, "invalid_recovery_snapshot", "原生重跑必须保留具体快照及停止围栏，不能替代计划接续");
                if (RestoreNativeRetrySnapshot(ticket, retrySnapshot, expectedStop.Value<long>(), stopSignal) is { } retryError)
                    return InstanceIpcEnvelope.Failure(request, retryError, "原生恢复重跑尚未取得原快照与当前执行条件");
            }
            if (config.SuspendedTaskContext is null && ticket is not null
                && request.Data?["cancel"]?.Value<bool>() != true
                && await RestoreLostOriginalSuspendContextAsync(ticket) is { } restoreError)
                return InstanceIpcEnvelope.Failure(request, restoreError, "原任务恢复现场仍待核对，未跳过或重跑其他任务");
            var context = config.SuspendedTaskContext;
            if (context != null && (context.TakeoverTicket != ticket || context.StopVersion != ExecutionScope.StopVersionNow))
                return InstanceIpcEnvelope.Failure(request, "stale_context", "恢复现场不属于本次接管或已被用户停止");
            var planContinuation = request.Data?["planContinuation"] as Newtonsoft.Json.Linq.JObject;
            string? planResumeKey = null;
            int? planResumeAttempt = null;
            if (planContinuation != null)
            {
                planResumeKey = InstanceIpcProtocol.GetStringOrNull(planContinuation, "idempotencyKey");
                var expectedRun = InstanceIpcProtocol.GetStringOrNull(planContinuation, "workflowRunId");
                var expectedNode = InstanceIpcProtocol.GetStringOrNull(planContinuation, "nodeId");
                var expectedOriginalJob = InstanceIpcProtocol.GetStringOrNull(planContinuation, "originalJobId");
                planResumeAttempt = planContinuation["resumeAttempt"]?.ToObject<int?>();
                if (context is null || string.IsNullOrWhiteSpace(planResumeKey)
                    || context.TaskType is not ("group" or "onedragon")
                    || !Guid.TryParse(expectedRun, out var runId) || context.RootRunId != runId
                    || string.IsNullOrWhiteSpace(expectedNode) || context.NodeId != expectedNode
                    || !Guid.TryParse(expectedOriginalJob, out var oldJob) || context.AttemptId != oldJob
                    || context.Occurrence != planContinuation["occurrence"]?.ToObject<int?>()
                    || context.Iteration != planContinuation["iteration"]?.ToObject<int?>()
                    || context.Attempt is null || planResumeAttempt != context.Attempt + 1
                    || context.PlanCheckpointPhase == "between" && context.PlanNextTaskIndex is null
                    || context.TaskType == "onedragon" && context.PlanCheckpointPhase == "between"
                        && (context.PlanNextFolderName is null
                            || string.IsNullOrEmpty(context.PlanNextProjectName))
                    || context.PlanCheckpointPhase == "betweenDragon"
                        && string.IsNullOrEmpty(context.PlanNextDragonTaskId)
                    || context.PlanPreExecution
                    || context.PlanCheckpointPhase is "groupComplete" or "dragonComplete")
                    return InstanceIpcEnvelope.Failure(request, "plan_resume_identity_mismatch",
                        "任务中心恢复身份或组内剩余位置不可确认，保留恢复现场");
            }
            if (request.Data?["cancel"]?.ToObject<bool?>() == true || context == null)
            {
                if (ExecutionScope.HasActive) return InstanceIpcEnvelope.Failure(request, "task_busy", "流程尚未结束，不能释放执行权");
                config.SuspendedTaskContext = null;
                PreemptionGate.Release(ticket);
                RememberResume(ticket, Guid.Empty, "cleared_not_resumed");
                return InstanceIpcEnvelope.Response(request, new { status = "cleared_not_resumed" });
            }
            if (ExecutionScope.HasActive || BetterGenshinImpact.GameTask.Common.TaskControl.TaskSemaphore.CurrentCount == 0)
                return InstanceIpcEnvelope.Failure(request, "task_busy", "原流程尚未退出，恢复现场保留");
            if (context.ConfigurationRevisions != null)
                foreach (var revision in context.ConfigurationRevisions)
                    if (!File.Exists(revision.Key) || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(revision.Key))) != revision.Value)
                        return InstanceIpcEnvelope.Failure(request, "configuration_changed", "恢复配置已删除或修改，现场保留，请核实后重新启动");
            var admitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var admissionSync = new object();
            var expired = false;
            var attempt = Guid.NewGuid();
            string? acceptedResumeKey = null;
            void OnAdmitted()
            {
                lock (admissionSync)
                {
                    if (expired) throw new InvalidOperationException("resume_admission_timeout");
                    if (ReferenceEquals(config.SuspendedTaskContext, context))
                        config.SuspendedTaskContext = null;
                    PreemptionGate.Release(ticket);
                    RememberResume(ticket, attempt, "resumed", acceptedResumeKey);
                    if (ticket is not null) lock (NativeRetrySnapshotGate) NativeRetrySnapshots.Remove(ticket);
                    admitted.TrySetResult(true);
                }
            }
            var service = App.ServiceProvider.GetRequiredService<BetterGenshinImpact.Service.Interface.IScriptService>();
            var resumeIndex = ResumeGroupStartIndex(context, planContinuation is not null);
            if (context.TaskType == "group" && IsOnlineSignalTask(context.ProjectName, context.FolderName))
            {
                // 项目名不是房间动作已收件的证据；配置组会在执行该游标时核对进程内的原链路。
                _logger.LogInformation("[IPC task.resume] 配置组 {GroupName} 在上线步骤中断，正在尝试恢复（记录位置={TaskIndex}，请求起点={StartIndex}）。",
                    context.GroupName, context.TaskIndex, resumeIndex);
            }
            Task execution;
            if (planContinuation is not null && context.TaskType is ("group" or "onedragon") && resumeIndex <= 0)
                return InstanceIpcEnvelope.Failure(request, "plan_resume_position_unknown", "组内恢复位置不可考，现场保留");
            var resumeExecutionIdentity = context.RootRunId is { } run && context.NodeId is { } node
                && context.Iteration is { } iteration
                ? new JobExecutionIdentity(run, node, iteration, context.TaskId, context.ConfigRevision,
                    context.Occurrence, planResumeAttempt ?? context.Attempt) : null;
            if (ticket != null && PreemptionGate.WasRetained(ticket) && context.TaskType is "group" or "onedragon" or "solo")
            {
                acceptedResumeKey = planResumeKey ?? "resume/" + ticket;
                var fingerprint = ExecutionRequestContract.Fingerprint(request);
                var originalStopVersion = context.StopVersion;
                var queued = BgiTaskCoordinator.Instance.Submit(new BgiTaskCoordinator.TaskSubmission(
                    0, context.TaskType == "group" ? context.GroupName : null,
                    context.TaskType == "onedragon" ? context.GroupName : null,
                    context.TaskType == "group" ? resumeIndex : 0,
                    async (handle, token) =>
                    {
                        try
                        {
                        attempt = handle;
                        if (originalStopVersion != ExecutionScope.StopVersionNow)
                            throw new ExecutionNotStartedException(handle, "恢复排队后已被用户停止");
                        if (context.TaskType == "solo")
                        {
                            var settings = string.IsNullOrEmpty(context.SoloSettingsJson) ? null
                                : JsonConvert.DeserializeObject<Dictionary<string, object?>>(context.SoloSettingsJson);
                            var solo = BetterGenshinImpact.GameTask.SoloTaskRegistry.CreateTask(
                                context.ProjectName, null, settings, context.GroupName)
                                ?? throw new InvalidOperationException("恢复任务已不存在");
                            var descriptor = new JobDescriptor(JobKind.Solo, context.ProjectName, JobSource.Resume,
                                IdempotencyKey: acceptedResumeKey, JobId: handle, TakeoverTicket: ticket,
                                OnAdmitted: OnAdmitted, WorkflowRunId: context.RootRunId, NodeId: context.NodeId,
                                Iteration: context.Iteration, Occurrence: context.Occurrence,
                                Attempt: planResumeAttempt ?? context.Attempt, ExpectedUid: context.ExpectedUid,
                                ExpectedStopVersion: originalStopVersion, RequestFingerprint: fingerprint,
                                RequestOperation: request.Operation, RetainUntilAcknowledged: true);
                            return await ExecuteRetainedSoloResumeAsync(descriptor, async job =>
                            {
                                await BetterGenshinImpact.Service.OneDragon.ExpectedUidGate.VerifyOrThrowAsync(job.ExpectedUid, token);
                                await new BetterGenshinImpact.GameTask.TaskRunner().RunSoloTaskAsync(solo, JobSource.Resume, job);
                            }, token).ConfigureAwait(false);
                        }
                        if (context.TaskType == "onedragon" && !string.IsNullOrEmpty(context.SubTaskGroupName)
                            && !(planContinuation is not null && context.PlanCheckpointPhase == "betweenDragon"))
                            config.NextScheduledTask = [(context.SubTaskGroupName, resumeIndex,
                                planContinuation is not null && context.PlanCheckpointPhase == "between"
                                    ? context.PlanNextFolderName ?? "" : context.FolderName,
                                planContinuation is not null && context.PlanCheckpointPhase == "between"
                                    ? context.PlanNextProjectName ?? "" : context.ProjectName)];
                        return await ExecuteTaskStartCoreAsync(service,
                            context.TaskType == "group" ? context.GroupName : null,
                            context.TaskType == "onedragon" ? context.GroupName : null,
                            context.TaskType == "group" ? resumeIndex : 0,
                            startFromTaskId: context.TaskType == "onedragon"
                                ? ResumeDragonStartTaskId(context, planContinuation is not null) : null,
                            jobId: handle, takeoverTicket: ticket, cancellationToken: token,
                            onAdmitted: OnAdmitted, source: JobSource.Resume, workflowRunId: context.RootRunId,
                            executionIdentity: resumeExecutionIdentity,
                            executionRequest: InstanceIpcEnvelope.Request("task.start", new
                            {
                                groupName = context.TaskType == "group" ? context.GroupName : null,
                                configName = context.TaskType == "onedragon" ? context.GroupName : null,
                                taskId = context.TaskId, expectedConfigRevision = context.ConfigRevision,
                                suppressConfigCompletionAction = context.SuppressCompletionAction,
                                expectedUid = context.ExpectedUid, expectedStopVersion = originalStopVersion,
                                bgiEpoch = new { processId = JobRegistry.CurrentEpoch.ProcessId,
                                    startTicksUtc = JobRegistry.CurrentEpoch.StartTicksUtc },
                            }), resumeIdempotencyKey: acceptedResumeKey, acceptedStateContinuation: true,
                            acceptedRequestFingerprint: fingerprint, acceptedRequestOperation: request.Operation).ConfigureAwait(false);
                        }
                        finally
                        {
                            // A queued resume can fail before OnAdmitted. It has still exited;
                            // do not strand its ticket and prevent the verified next attempt.
                            ReleaseUnadmittedResume(ticket, context, admitted.Task.IsCompletedSuccessfully);
                        }
                    })
                {
                    IdempotencyKey = acceptedResumeKey, PayloadFingerprint = fingerprint,
                    RequestOperation = request.Operation, Identity = resumeExecutionIdentity,
                    RegistryKind = context.TaskType == "solo" ? JobKind.Solo : null,
                    RegistryName = context.TaskType == "solo" ? context.ProjectName : null,
                    RegistrySource = JobSource.Resume, ExpectedStopVersion = originalStopVersion,
                    TakeoverTicket = ticket,
                    RetainUntilAcknowledged = true,
                    OnCancelledBeforeStart = handle =>
                    {
                        lock (admissionSync)
                        {
                            if (ReferenceEquals(config.SuspendedTaskContext, context)) config.SuspendedTaskContext = null;
                            PreemptionGate.Release(ticket);
                            RememberResume(ticket, handle, "cleared_not_resumed", acceptedResumeKey);
                        }
                    },
                });
                if (queued.Status is not (BgiTaskCoordinator.SubmitStatus.Queued or BgiTaskCoordinator.SubmitStatus.Adopted))
                    return ExternalInterfaceCommandPlane.MapTaskStartQueueResult(request, queued, 0);
                lock (admissionSync)
                {
                    if (!TryGetResumeReceipt(ticket, out var current) || current.AttemptId != queued.TaskHandle)
                        RememberResume(ticket, queued.TaskHandle, "queued", acceptedResumeKey);
                }
                return InstanceIpcEnvelope.Response(request, new { status = "queued", attemptId = queued.TaskHandle,
                    idempotencyKey = acceptedResumeKey });
            }
            Guid? planResumeJobId = null;
            if (planContinuation is not null)
            {
                if (resumeExecutionIdentity is null || string.IsNullOrWhiteSpace(planResumeKey))
                    return InstanceIpcEnvelope.Failure(request, "plan_resume_identity_unknown", "计划恢复作业身份不可考，现场保留");
                // 先登记再交付执行根：task.resume 的回执交给任务中心后，同一 jobId 必须可查询。
                // 仅计划续跑走此路径，BGI 原生一条龙恢复保持原行为。
                if (!TryRegisterPlanResumeJob(JobRegistry.Instance, context, attempt,
                        planResumeKey, resumeExecutionIdentity))
                    return InstanceIpcEnvelope.Failure(request, "plan_resume_job_collision", "计划恢复作业登记冲突，现场保留");
                planResumeJobId = attempt;
            }
            if (context.TaskType is "group" or "onedragon")
            {
                if (context.TaskType == "onedragon" && !string.IsNullOrEmpty(context.SubTaskGroupName)
                    && !(planContinuation is not null && context.PlanCheckpointPhase == "betweenDragon"))
                    config.NextScheduledTask = [(context.SubTaskGroupName, resumeIndex,
                        planContinuation is not null && context.PlanCheckpointPhase == "between"
                            ? context.PlanNextFolderName ?? "" : context.FolderName,
                        planContinuation is not null && context.PlanCheckpointPhase == "between"
                            ? context.PlanNextProjectName ?? "" : context.ProjectName)];
                execution = ExecuteTaskStartCoreAsync(service,
                    context.TaskType == "group" ? context.GroupName : null,
                    context.TaskType == "onedragon" ? context.GroupName : null,
                    context.TaskType == "group" ? resumeIndex : 0, // 组内游标保持 int；一条龙起点走 startFromTaskId
                    startFromTaskId: context.TaskType == "onedragon"
                        ? ResumeDragonStartTaskId(context, planContinuation is not null) : null,
                    jobId: attempt, takeoverTicket: ticket, onAdmitted: OnAdmitted, source: JobSource.Resume, workflowRunId: context.RootRunId,
                    executionIdentity: resumeExecutionIdentity, // R4.6 B1
                    executionRequest: InstanceIpcEnvelope.Request("task.start", new {
                        groupName = context.TaskType == "group" ? context.GroupName : null,
                        configName = context.TaskType == "onedragon" ? context.GroupName : null,
                        taskId = context.TaskId, expectedConfigRevision = context.ConfigRevision,
                        suppressConfigCompletionAction = context.SuppressCompletionAction,
                        expectedUid = context.ExpectedUid }),
                    resumeIdempotencyKey: planResumeKey); // R4.6 B6：抑制权限随恢复携带
            }
            else if (context.TaskType == "solo")
            {
                var settings = string.IsNullOrEmpty(context.SoloSettingsJson) ? null
                    : JsonConvert.DeserializeObject<Dictionary<string, object?>>(context.SoloSettingsJson);
                var task = BetterGenshinImpact.GameTask.SoloTaskRegistry.CreateTask(context.ProjectName, null, settings, context.GroupName)
                    ?? throw new InvalidOperationException("恢复任务已不存在");
                execution = Task.Run(async () =>
                {
                    using var root = ExecutionScope.Start(new JobDescriptor(JobKind.Solo, context.ProjectName, JobSource.Resume,
                        IdempotencyKey: planResumeKey, JobId: attempt, TakeoverTicket: ticket,
                        OnAdmitted: OnAdmitted, WorkflowRunId: context.RootRunId,
                        NodeId: context.NodeId, Iteration: context.Iteration,
                        Occurrence: context.Occurrence, Attempt: planResumeAttempt ?? context.Attempt,
                        ExpectedUid: context.ExpectedUid));
                    await new BetterGenshinImpact.GameTask.TaskRunner().RunSoloTaskAsync(task, JobSource.Resume);
                });
            }
            else throw new InvalidOperationException("未知恢复类型");
            // Track this exact admission. An unrelated task taking the semaphore proves nothing.
            _ = ObserveResumeAsync(execution, admitted, planResumeJobId);
            var first = await Task.WhenAny(admitted.Task, execution, Task.Delay(TimeSpan.FromSeconds(30)));
            lock (admissionSync)
            {
                if (!admitted.Task.IsCompleted && !execution.IsCompleted)
                {
                    expired = true;
                    return InstanceIpcEnvelope.Failure(request, "resume_admission_timeout", "恢复未在期限内受理，现场保留，迟到启动已撤销");
                }
            }
            if (first == execution) await execution; // propagate missing config/admission failure
            if (!admitted.Task.IsCompletedSuccessfully)
                return InstanceIpcEnvelope.Failure(request, "resume_not_admitted", "恢复未受理，现场保留");
            return InstanceIpcEnvelope.Response(request, new { status = "resumed", attemptId = attempt });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[IPC task.resume] BGI 处理原任务的恢复请求时出现异常，本次未能向助手确认恢复结果。原因：{Reason}（请求 {RequestId:N}）。",
                ex.GetBaseException().Message, request.RequestId);
            return InstanceIpcEnvelope.Failure(request, "task_resume_failed", ex.Message);
        }
        finally { _resumeGate.Release(); }
    }

    private void RememberResume(string? ticket, Guid attempt, string status, string? submissionKey = null)
    {
        if (ticket == null) return;
        lock (_resumeReceiptsSync)
        {
            _resumeReceipts[ticket] = (attempt, status, submissionKey);
            if (_resumeReceipts.Count > 256)
            {
                var removable = _resumeReceipts.Keys.FirstOrDefault(key => !PreemptionGate.WasRetained(key));
                if (removable != null) _resumeReceipts.Remove(removable);
            }
        }
    }

    internal static bool TryRegisterPlanResumeJob(JobRegistry registry,
        BetterGenshinImpact.Core.Config.SuspendedTaskContext context, Guid jobId,
        string resumeKey, JobExecutionIdentity identity)
    {
        var kind = context.TaskType switch
        {
            "group" => JobKind.Group,
            "onedragon" => JobKind.OneDragon,
            _ => (JobKind?)null,
        };
        var name = context.GroupName;
        if (kind is null || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(resumeKey)) return false;
        var registered = registry.Submit(kind.Value, name, JobSource.Resume,
            idempotencyKey: resumeKey, jobId: jobId, identity: identity);
        return !registered.Adopted && registered.Job.JobId == jobId;
    }

    internal static void FinalizePlanResumeJob(JobRegistry registry, Guid jobId,
        bool admitted, Exception? executionError, bool slotFree, bool anyRootActive)
    {
        // 正常业务终态由 TaskRunner 登记；异常短路时保守标失败或拒绝，不补造成功。
        if (registry.Query(jobId) is { IsTerminal: false })
            registry.TryMarkTerminal(jobId, admitted ? JobState.Failed : JobState.Rejected,
                JobErrorCodes.TaskStartFailed,
                executionError?.GetBaseException().Message ?? "恢复执行未形成可确认终态");
        registry.RecordExecutorCleanupCompleted(jobId);
        if (admitted) registry.TryConfirmExecutionExited(jobId, slotFree, anyRootActive);
        else registry.TryConfirmNeverStarted(jobId, typedBeforeRootRejection: true);
    }

    private async Task ObserveResumeAsync(Task execution, TaskCompletionSource<bool> admitted, Guid? planResumeJobId)
    {
        Exception? executionError = null;
        try { await execution; }
        catch (Exception ex)
        {
            executionError = ex;
            _logger.LogError(ex, "[IPC task.resume] 原任务的恢复执行出现异常。原因：{Reason}", ex.GetBaseException().Message);
            admitted.TrySetException(ex);
        }
        finally
        {
            if (planResumeJobId is { } jobId)
            {
                try
                {
                    // 执行根已退出后，先补齐异常路径的作业终态，再公布执行器清理完成。
                    // 正常配置组/一条龙的业务终态由 TaskRunner 写入，不在此覆盖。
                    FinalizePlanResumeJob(JobRegistry.Instance, jobId,
                        admitted.Task.IsCompletedSuccessfully, executionError,
                        BetterGenshinImpact.GameTask.Common.TaskControl.TaskSemaphore.CurrentCount != 0,
                        ExecutionScope.HasActive);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[IPC task.resume] BGI 记录原任务是否完全退出时出现异常，后续仍需核对该作业。原因：{Reason}（作业 {JobId:N}）。",
                        ex.GetBaseException().Message, jobId);
                }
            }
        }
    }

    // ===== 远程配置组编辑（remote-config-group-edit 契约 §2）=====

    /// <summary>config.pull_group：读取指定配置组文件原文 + 全局 AutoHoeingConfig + 策略文件清单 + 版本 + 运行状态 + MD5。</summary>
    internal InstanceIpcEnvelope HandleConfigPullGroup(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        try
        {
            // 显式 "key":null 归一化为 C# null（见 InstanceIpcProtocol.GetStringOrNull 注释）
            var groupName = InstanceIpcProtocol.GetStringOrNull(request.Data, "groupName");
            if (string.IsNullOrEmpty(groupName))
            {
                return InstanceIpcEnvelope.Response(request, new { ok = false, error = "groupName 为空" });
            }

            // [安全] 组名直接拼路径，拒绝路径穿越/非法字符（ASTRA 会诊安全项）
            if (!BetterGenshinImpact.Service.Execution.GroupConfigWriteContract.IsValidGroupName(groupName))
            {
                return InstanceIpcEnvelope.Response(request, new { ok = false, error = "groupName 含非法字符（仅允许配置组文件名，禁止路径分隔符）" });
            }

            var groupPath = Path.Combine(BetterGenshinImpact.Core.Config.Global.UserRoot, "ScriptGroup", $"{groupName}.json");
            if (!File.Exists(groupPath))
            {
                return InstanceIpcEnvelope.Response(request, new { ok = false, error = $"配置组 {groupName} 不存在" });
            }

            var fileBytes = File.ReadAllBytes(groupPath);
            var scriptGroupJson = Encoding.UTF8.GetString(fileBytes);
            var fileMd5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(fileBytes)).ToLowerInvariant();
            // [R2.2] 修订号与文件字节绑定（SHA256，同 TaskConfigurationContract），供整组写入强制校验
            var configRevision = BetterGenshinImpact.Service.Execution.TaskConfigurationContract.Revision(fileBytes);

            // AutoHoeingConfig 随 AllConfig 走 System.Text.Json（ConfigService.JsonOptions）序列化
            var autoHoeingConfigJson = System.Text.Json.JsonSerializer.Serialize(
                BetterGenshinImpact.GameTask.TaskContext.Instance().Config.AutoHoeingConfig,
                BetterGenshinImpact.Service.ConfigService.JsonOptions);

            // 策略清单过滤规则与 AutoFightViewModel.LoadCustomScript 一致（*.txt + *.json，去扩展名相对路径）
            var autoFightFiles = ListStrategyFiles(Path.Combine(BetterGenshinImpact.Core.Config.Global.UserRoot, "AutoFight"));
            var autoGeniusFiles = ListStrategyFiles(Path.Combine(BetterGenshinImpact.Core.Config.Global.UserRoot, "AutoGeniusInvokation"));

            var groupRunning = IsGroupRunning(groupName);

            return InstanceIpcEnvelope.Response(request, new
            {
                ok = true,
                package = new
                {
                    groupName,
                    scriptGroupJson,
                    autoHoeingConfigJson,
                    autoFightStrategyFiles = autoFightFiles,
                    autoGeniusFiles,
                    bgiVersion = BetterGenshinImpact.Core.Config.Global.Version,
                    groupRunning,
                    fileMd5,
                    configRevision
                }
            });
        }
        catch (Exception ex)
        {
            return InstanceIpcEnvelope.Failure(request, "pull_group_failed", $"拉取配置组失败: {ex.Message}");
        }
    }

    /// <summary>与 AutoFightViewModel.LoadCustomScript 相同的过滤规则（只读，不创建目录）。</summary>
    private static List<string> ListStrategyFiles(string folder)
    {
        var list = new List<string>();
        if (!Directory.Exists(folder))
        {
            return list;
        }

        foreach (var file in Directory.GetFiles(folder, "*.*", SearchOption.AllDirectories))
        {
            var extLower = Path.GetExtension(file).ToLowerInvariant();
            if (extLower != ".txt" && extLower != ".json")
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(folder, file);
            var strategyName = Path.ChangeExtension(relativePath, null);
            if (strategyName.StartsWith('\\') || strategyName.StartsWith('/'))
            {
                strategyName = strategyName[1..];
            }

            if (!string.IsNullOrWhiteSpace(strategyName))
            {
                list.Add(strategyName);
            }
        }

        return list;
    }

    /// <summary>任务运行状态判断：TaskSemaphore.CurrentCount==0 且 RunnerContext 组名匹配（同 HandleTaskStatus 口径）。</summary>
    private static bool IsGroupRunning(string groupName)
    {
        try
        {
            if (BetterGenshinImpact.GameTask.Common.TaskControl.TaskSemaphore.CurrentCount != 0)
            {
                return false;
            }

            var ctx = BetterGenshinImpact.GameTask.RunnerContext.Instance;
            return ctx?.taskProgress?.CurrentScriptGroupName == groupName;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>config.open_remote_editor：Dispatcher 上弹 RemoteConfigEditWindow，单会话拒绝第二个。立即返回。</summary>
    internal InstanceIpcEnvelope HandleConfigOpenRemoteEditor(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        try
        {
            // 显式 "key":null 归一化为 C# null（见 InstanceIpcProtocol.GetStringOrNull 注释）；?? "" 兜底形态不变
            var targetName = InstanceIpcProtocol.GetStringOrNull(request.Data, "targetName") ?? "";
            var targetUid = InstanceIpcProtocol.GetStringOrNull(request.Data, "targetUid") ?? "";
            var groupName = InstanceIpcProtocol.GetStringOrNull(request.Data, "groupName") ?? "";
            var packageJson = InstanceIpcProtocol.GetStringOrNull(request.Data, "packageJson") ?? "";

            if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(packageJson))
            {
                return InstanceIpcEnvelope.Response(request, new { state = "rejected", error = "groupName/packageJson 为空" });
            }

            if (!RemoteEditSession.TryBegin(targetName, targetUid, groupName, packageJson))
            {
                // 同目标同组的重复开单（ext 通道已执行但响应丢失→v2 兜底重发/用户连点/重试）：
                // 现有会话就是这次请求创建的，采用它并回报 editing，避免误报"会话被占用"
                if (RemoteEditSession.IsSameInFlightSession(targetUid, groupName))
                {
                    return InstanceIpcEnvelope.Response(request, new { state = "editing", adopted = true });
                }
                // 拒绝必须带占用详情（哪个会话、什么状态、占了多久），否则助手/用户只能盲猜；
                // saved/cancelled 尸体已在 TryBegin 内回收放行，走到这里的一定是真实 editing 占用。
                var occ = RemoteEditSession.GetOccupyingInfo();
                return InstanceIpcEnvelope.Response(request, new
                {
                    state = "rejected",
                    error = $"已有进行中的远程编辑会话（正在编辑 {occ.TargetUid} 的「{occ.GroupName}」，已持续 {(int)occ.AgeSeconds} 秒；请先完成/关闭该编辑窗口，或由助手发送 config.abort_remote_editor 强制中止）",
                    occupying = new { state = occ.State, targetUid = occ.TargetUid, groupName = occ.GroupName, ageSeconds = occ.AgeSeconds }
                });
            }

            try
            {
                // 同步 Invoke：窗口创建/解析失败可立即回滚会话并告知助手
                Application.Current.Dispatcher.Invoke(() =>
                {
                    var window = new BetterGenshinImpact.View.Windows.RemoteConfigEditWindow(
                        targetName, targetUid, groupName, packageJson);
                    window.Show();
                    // 登记窗口引用：助手主动中止（config.abort_remote_editor）时强制关窗用
                    RemoteEditSession.RegisterWindow(window);
                });
            }
            catch (Exception ex)
            {
                RemoteEditSession.AbortToIdle();
                _logger.LogWarning(ex, "[IPC config.open_remote_editor] 弹出远程编辑窗口失败");
                return InstanceIpcEnvelope.Response(request, new { state = "rejected", error = $"弹出编辑窗口失败: {ex.GetBaseException().Message}" });
            }

            return InstanceIpcEnvelope.Response(request, new { state = "editing" });
        }
        catch (Exception ex)
        {
            return InstanceIpcEnvelope.Failure(request, "open_editor_failed", $"打开远程编辑器失败: {ex.Message}");
        }
    }

    /// <summary>config.abort_remote_editor：助手主动中止当前远程编辑会话（含强制关窗），幂等——idle 时返回 aborted=false 不报错。</summary>
    internal InstanceIpcEnvelope HandleConfigAbortRemoteEditor(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        try
        {
            var aborted = RemoteEditSession.AbortActiveSession("助手请求中止（config.abort_remote_editor）");
            return InstanceIpcEnvelope.Response(request, new { state = "idle", aborted });
        }
        catch (Exception ex)
        {
            return InstanceIpcEnvelope.Failure(request, "abort_editor_failed", $"中止远程编辑会话失败: {ex.Message}");
        }
    }

    /// <summary>config.remote_editor_result：助手轮询编辑结果；saved/cancelled 读取后会话关闭回 idle。</summary>
    internal InstanceIpcEnvelope HandleConfigRemoteEditorResult(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        var snapshot = RemoteEditSession.SnapshotAndConsumeIfDone();
        return snapshot.State switch
        {
            // editing 响应携带会话归属（targetUid/groupName）：助手在开窗响应丢失后的探测接管时核对，
            // 避免接管到上一轮遗留的别的配置组僵尸窗（[实机修复] 2026-09-05）
            "editing" => InstanceIpcEnvelope.Response(request, new
            {
                state = "editing",
                targetUid = snapshot.TargetUid,
                groupName = snapshot.GroupName
            }),
            "saved" => InstanceIpcEnvelope.Response(request, new
            {
                state = "saved",
                scriptGroupConfigJson = snapshot.ScriptGroupConfigJson,
                soloTaskName = snapshot.SoloTaskName,
                soloTaskSettingsJson = snapshot.SoloTaskSettingsJson
            }),
            "cancelled" => InstanceIpcEnvelope.Response(request, new { state = "cancelled" }),
            _ => InstanceIpcEnvelope.Response(request, new { state = "idle" })
        };
    }

    /// <summary>config.apply_group：合并远程编辑结果 → 原子写盘 → 刷新内存（全部在 Dispatcher 上执行）。</summary>
    internal async Task<InstanceIpcEnvelope> HandleConfigApplyGroup(InstanceConnection connection, InstanceIpcEnvelope request)
    {
        try
        {
            if (ExecutionRequestContract.Validate(request) is { } invalid) return invalid;
            if (!PreemptionGate.Authorize(InstanceIpcProtocol.GetStringOrNull(request.Data, "takeoverTicket")))
                return InstanceIpcEnvelope.Failure(request, "takeover_conflict", "当前接管所有者不允许此次配置写入");
            // [R2.2] 声明写入合同的请求强制 expectedConfigRevision；未声明的旧请求兼容可选（兼容清单 W2）
            if (BetterGenshinImpact.Service.Execution.GroupConfigWriteContract.ValidateApplyGroup(request) is { } writeContractInvalid)
                return writeContractInvalid;
            // 显式 "key":null 归一化为 C# null（见 InstanceIpcProtocol.GetStringOrNull 注释）
            var groupName = InstanceIpcProtocol.GetStringOrNull(request.Data, "groupName");
            var baseMd5 = InstanceIpcProtocol.GetStringOrNull(request.Data, "baseMd5");
            var scriptGroupConfigJson = InstanceIpcProtocol.GetStringOrNull(request.Data, "scriptGroupConfigJson");
            var soloTaskName = InstanceIpcProtocol.GetStringOrNull(request.Data, "soloTaskName");
            var soloTaskSettingsJson = InstanceIpcProtocol.GetStringOrNull(request.Data, "soloTaskSettingsJson");

            if (string.IsNullOrEmpty(groupName))
            {
                return InstanceIpcEnvelope.Response(request, new { ok = false, message = "groupName 为空", md5Changed = false, groupRunning = false });
            }

            // [安全] 组名直接拼路径，拒绝路径穿越/非法字符（ASTRA 会诊安全项）
            if (!BetterGenshinImpact.Service.Execution.GroupConfigWriteContract.IsValidGroupName(groupName))
            {
                return InstanceIpcEnvelope.Response(request, new { ok = false, message = "groupName 含非法字符（仅允许配置组文件名，禁止路径分隔符）", md5Changed = false, groupRunning = false });
            }

            if (request.Data?["pathingChanges"] is { } pathingChanges)
            {
                var revision = InstanceIpcProtocol.GetStringOrNull(request.Data, "expectedConfigRevision");
                if (pathingChanges is not JObject changes || string.IsNullOrWhiteSpace(revision) || revision == "new"
                    || !string.IsNullOrEmpty(scriptGroupConfigJson) || !string.IsNullOrEmpty(soloTaskSettingsJson))
                    return InstanceIpcEnvelope.Failure(request, "invalid_request", "网页配置组修改需要当前配置修订，且不得混合整组写入");
                return await ApplyPathingGroupPatchAsync(request, groupName, revision, changes);
            }

            if (string.IsNullOrEmpty(scriptGroupConfigJson) && string.IsNullOrEmpty(soloTaskSettingsJson))
            {
                return InstanceIpcEnvelope.Response(request, new { ok = false, message = "无可应用内容（scriptGroupConfigJson 与 soloTaskSettingsJson 均为空）", md5Changed = false, groupRunning = false });
            }

            return await TaskConfigurationContract.Default.ExecuteLockedAsync(groupName, false, async () =>
                await Application.Current.Dispatcher.InvokeAsync(() =>
                    ApplyRemoteGroup(request, groupName, baseMd5, scriptGroupConfigJson, soloTaskName, soloTaskSettingsJson)));
        }
        catch (Exception ex)
        {
            return InstanceIpcEnvelope.Failure(request, "apply_group_failed", $"应用远程配置失败: {ex.Message}");
        }
    }

    private async Task<InstanceIpcEnvelope> ApplyPathingGroupPatchAsync(InstanceIpcEnvelope request,
        string groupName, string revision, JObject changes)
    {
        var written = false;
        try
        {
            var next = await TaskConfigurationContract.Default.PatchRoomGroupAsync(groupName, revision,
                snapshot => TaskConfigurationContract.PatchWebPathingFields(snapshot.Document, changes),
                action => Application.Current.Dispatcher.InvokeAsync(action).Task,
                (before, after, publish) =>
                {
                    if (ExecutionRequestContract.Validate(request) != null || !PreemptionGate.Authorize(null))
                        throw new InvalidOperationException("请求已过期或 BGI 的接管状态已变化");
                    if (RemoteEditSession.State != "idle" || Application.Current.Windows.OfType<Window>()
                        .Any(w => w.IsVisible && w != Application.Current.MainWindow && w is not (BetterGenshinImpact.View.MaskWindow or BetterGenshinImpact.View.HtmlMaskWindow)))
                        throw new InvalidOperationException("BGI 正在编辑，请先完成本机操作");
                    if (IsGroupRunning(groupName)) throw new InvalidOperationException("此组正在运行，请在本轮结束后保存");
                    var saved = BetterGenshinImpact.Core.Script.Group.ScriptGroup.FromJson(before.Document.ToString());
                    var updated = BetterGenshinImpact.Core.Script.Group.ScriptGroup.FromJson(after.Document.ToString());
                    var view = App.GetService<BetterGenshinImpact.ViewModel.Pages.ScriptControlViewModel>();
                    var found = view?.ScriptGroups?.Where(item => item.Name == groupName).Take(2).ToArray() ?? [];
                    if (saved.Name != groupName || found.Length > 1 || found.Any(item =>
                        !JToken.DeepEquals(JObject.Parse(item.ToJson()), JObject.Parse(saved.ToJson()))))
                        throw new InvalidOperationException("BGI 组内有未保存修改或组名不一致，请重新读取");
                    publish();
                    written = true;
                    if (found.SingleOrDefault() is { } live) live.Config.PathingConfig = updated.Config.PathingConfig;
                    App.GetService<BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel>()?.ReadScriptGroup();
                });
            if (written) RoomExecutionSettings.NotifyChanged();
            return InstanceIpcEnvelope.Response(request, new { ok = true, message = "配置组行走设置已保存", configRevision = next.Revision });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (written) return InstanceIpcEnvelope.Failure(request, "room_settings_unconfirmed", "配置已写入但刷新未确认，请核对原目标");
            return InstanceIpcEnvelope.Failure(request, ex.Message == "configuration_changed" ? "configuration_changed" : "configuration_rejected",
                ex.Message == "configuration_changed" ? "配置已改变，未保存" : ex is InvalidOperationException ? ex.Message : "配置组未保存，请核对执行端状态");
        }
    }

    /// <summary>apply_group 的 UI 线程主体：合并而非整文件覆盖，写盘后刷新 ScriptControlViewModel / OneDragonFlowViewModel 内存。</summary>
    private InstanceIpcEnvelope ApplyRemoteGroup(
        InstanceIpcEnvelope request,
        string groupName,
        string? baseMd5,
        string? scriptGroupConfigJson,
        string? soloTaskName,
        string? soloTaskSettingsJson)
    {
        var groupPath = Path.Combine(BetterGenshinImpact.Core.Config.Global.UserRoot, "ScriptGroup", $"{groupName}.json");

        if (ExecutionRequestContract.Validate(request) is { } invalid) return invalid;
        if (!PreemptionGate.Authorize(InstanceIpcProtocol.GetStringOrNull(request.Data, "takeoverTicket")))
            return InstanceIpcEnvelope.Failure(request, "takeover_conflict", "配置写入前接管所有权已改变");
        var expectedRevision = InstanceIpcProtocol.GetStringOrNull(request.Data, "expectedConfigRevision");
        if (expectedRevision != null
            && (!File.Exists(groupPath) || TaskConfigurationContract.Revision(File.ReadAllBytes(groupPath)) != expectedRevision))
            return InstanceIpcEnvelope.Failure(request, "configuration_changed", "配置已改变，未应用远程编辑");

        // 乐观并发提示：比较当前文件 MD5 与 pull 时的 baseMd5
        var md5Changed = false;
        if (File.Exists(groupPath) && !string.IsNullOrEmpty(baseMd5))
        {
            var currentMd5 = Convert.ToHexString(
                    System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(groupPath)))
                .ToLowerInvariant();
            md5Changed = !string.Equals(currentMd5, baseMd5, StringComparison.OrdinalIgnoreCase);
        }

        // 1. 组对象来源：revision 守卫路径必须用刚校验过的磁盘快照构造（VM 缓存可能落后于锁外改动，
        //    用缓存合并会丢锁外新增项目——会诊发现 #1）；无 revision 的旧请求保持 VM 优先的既有行为。
        var scVm = App.GetService<BetterGenshinImpact.ViewModel.Pages.ScriptControlViewModel>();
        BetterGenshinImpact.Core.Script.Group.ScriptGroup? group = null;
        var loadedFromFile = false;
        if (expectedRevision != null)
        {
            group = BetterGenshinImpact.Core.Script.Group.ScriptGroup.FromJson(File.ReadAllText(groupPath));
            loadedFromFile = true;
        }
        else
        {
            try
            {
                group = scVm?.ScriptGroups?.FirstOrDefault(g => g.Name == groupName);
            }
            catch
            {
                // ScriptGroups 未加载等异常时回退文件加载
            }

            if (group == null)
            {
                if (!File.Exists(groupPath))
                {
                    return InstanceIpcEnvelope.Response(request, new { ok = false, message = $"配置组 {groupName} 不存在", md5Changed, groupRunning = false });
                }

                group = BetterGenshinImpact.Core.Script.Group.ScriptGroup.FromJson(File.ReadAllText(groupPath));
                loadedFromFile = true;
            }
        }

        // 2. 组级设置：反序列化 ScriptGroupConfig 替换 group.Config
        if (!string.IsNullOrEmpty(scriptGroupConfigJson))
        {
            var cfg = System.Text.Json.JsonSerializer.Deserialize<BetterGenshinImpact.Core.Script.Group.ScriptGroupConfig>(
                          scriptGroupConfigJson,
                          BetterGenshinImpact.Service.ConfigService.JsonOptions)
                      ?? throw new InvalidOperationException("scriptGroupConfigJson 反序列化失败");
            using var configDocument = System.Text.Json.JsonDocument.Parse(scriptGroupConfigJson);
            if (!configDocument.RootElement.TryGetProperty("autoPickConfig", out _))
            {
                // 旧端编辑其他组级设置时不会传新字段，保留接收端已有模板拾取名单。
                cfg.AutoPickConfig = group.Config.AutoPickConfig;
            }
            group.Config = cfg;
        }

        // 3. 锄地一条龙：SoloTaskSettingsObject 整体替换 + JsonElement→CLR 归一化（参考 ScriptGroup.NormalizeSoloTaskSettings）
        if (!string.IsNullOrEmpty(soloTaskSettingsJson))
        {
            if (string.IsNullOrEmpty(soloTaskName))
            {
                return InstanceIpcEnvelope.Response(request, new { ok = false, message = "缺少 soloTaskName", md5Changed, groupRunning = false });
            }

            var project = group.Projects?.FirstOrDefault(p => p.Name == soloTaskName);
            if (project == null)
            {
                return InstanceIpcEnvelope.Response(request, new { ok = false, message = $"组内未找到任务 {soloTaskName}", md5Changed, groupRunning = false });
            }

            var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(
                           soloTaskSettingsJson,
                           BetterGenshinImpact.Service.ConfigService.JsonOptions)
                       ?? new Dictionary<string, object?>();
            NormalizeSettingsDictionary(dict);
            project.SoloTaskSettingsObject = dict;
        }

        string? newRevision = null;

        // [会诊发现 #1 补强] 写前复检：revision 校验到真正写盘之间，文件仍可能被不走合同的写方改动
        // （本机 UI 直写不在 TaskConfigurationContract 锁内）。写盘前再比对一次，失配即放弃，杜绝静默覆盖。
        if (expectedRevision != null
            && (!File.Exists(groupPath) || TaskConfigurationContract.Revision(File.ReadAllBytes(groupPath)) != expectedRevision))
            return InstanceIpcEnvelope.Failure(request, "configuration_changed", "配置在写盘前已改变，未应用远程编辑");

        // 4. 原子写盘（WriteToFileAtomically）。
        // 内存组（来自 ScriptGroups，组名与文件名一致）走 TryWriteScriptGroupToDisk 以拿到成败；
        // 兜底从文件加载的组不走它——它按 group.Name（文件内 name）拼文件名，与请求 groupName（实际文件名）
        // 不一致时会写错文件，故直接按请求 groupName 拼出的实际路径写。
        string? writeError = null;
        if (!loadedFromFile && scVm != null)
        {
            if (!scVm.TryWriteScriptGroupToDisk(group, out writeError))
            {
                _logger.LogWarning("[IPC config.apply_group] 写盘失败（VM 路径）: {Error}", writeError);
                return InstanceIpcEnvelope.Response(request, new
                {
                    ok = false,
                    message = $"配置组 {groupName} 写盘失败: {writeError}",
                    md5Changed,
                    groupRunning = IsGroupRunning(groupName)
                });
            }
        }
        else
        {
            try
            {
                // [会诊第三轮] 修订绑定本次提交字节：先算修订，再把同一份字节原子落盘
                // （同目录临时文件 + Move 替换，与 ScriptGroup.WriteToFileAtomically 同纪律），
                // 杜绝「算修订的序列化」与「实际写入的序列化」不一致的可能，回执修订绝不属于写后外部改动。
                var submittedBytes = new System.Text.UTF8Encoding(false).GetBytes(group.ToJson());
                newRevision = TaskConfigurationContract.Revision(submittedBytes);
                var directory = Path.GetDirectoryName(groupPath)!;
                var tempPath = Path.Combine(directory, $".{Path.GetFileName(groupPath)}.{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllBytes(tempPath, submittedBytes);
                    File.Move(tempPath, groupPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
            }
            catch (Exception writeEx)
            {
                _logger.LogWarning(writeEx, "[IPC config.apply_group] 写盘失败（文件路径）: {Path}", groupPath);
                return InstanceIpcEnvelope.Response(request, new
                {
                    ok = false,
                    message = $"配置组 {groupName} 写盘失败: {writeEx.Message}",
                    md5Changed,
                    groupRunning = IsGroupRunning(groupName)
                });
            }
        }

        // 5. 刷新内存，防止旧内存覆盖新文件
        try
        {
            scVm?.ReloadScriptGroups();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[IPC config.apply_group] 刷新 ScriptControlViewModel 失败");
        }

        try
        {
            var oneDragonVm = App.GetService<BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel>();
            oneDragonVm?.ReadScriptGroup();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[IPC config.apply_group] 刷新 OneDragonFlowViewModel 失败");
        }

        var groupRunning = IsGroupRunning(groupName);

        // 6. message 组装（契约 §1.4：覆盖期间变化 / 正在运行提示）
        var parts = new List<string> { "远程配置已应用" };
        if (md5Changed)
        {
            parts.Add("对方配置在编辑期间有变化，已按远程版本覆盖");
        }
        if (groupRunning)
        {
            parts.Add("该组正在运行，下次启动生效");
        }
        var message = string.Join("；", parts);

        // [R2.2] 写入路径衔接：返回写后真实修订，调用方据此链式发起 revision 守卫的后续操作。
        // 声明合同的请求走文件路径，修订已在写盘前绑定提交字节；此处仅兜底 VM 旧路径
        // （未声明合同的兼容请求），写后即读存在对不合作外部写入者的残余竞态（见兼容矩阵页首声明）。
        if (newRevision == null)
        {
            try
            {
                newRevision = File.Exists(groupPath)
                    ? BetterGenshinImpact.Service.Execution.TaskConfigurationContract.Revision(File.ReadAllBytes(groupPath))
                    : null;
            }
            catch (Exception revEx)
            {
                _logger.LogWarning(revEx, "[IPC config.apply_group] 读取写后修订失败（不影响已完成的写入）");
            }
        }

        return InstanceIpcEnvelope.Response(request, new { ok = true, message, md5Changed, groupRunning, configRevision = newRevision });
    }

    /// <summary>SoloTaskSettingsObject 的 JsonElement→CLR 归一化（与 ScriptGroup.NormalizeSoloTaskSettings 同逻辑）。</summary>
    private static void NormalizeSettingsDictionary(Dictionary<string, object?> dict)
    {
        try
        {
            var keys = new List<string>(dict.Keys);
            foreach (var key in keys)
            {
                if (dict[key] is System.Text.Json.JsonElement element)
                {
                    dict[key] = element.ValueKind switch
                    {
                        System.Text.Json.JsonValueKind.True => true,
                        System.Text.Json.JsonValueKind.False => false,
                        // UI 的 NumberBox.Value 为 double?，统一转 double（同 ScriptGroup.ConvertJsonNumber）
                        System.Text.Json.JsonValueKind.Number => element.GetDouble(),
                        System.Text.Json.JsonValueKind.String => element.GetString(),
                        System.Text.Json.JsonValueKind.Null => null,
                        _ => element // Array/Object 保留为 JsonElement
                    };
                }
            }
        }
        catch
        {
            // 规范化失败不影响使用，保留原始值
        }
    }
    internal static async Task<bool> ExecuteRetainedSoloResumeAsync(JobDescriptor descriptor,
        Func<JobDescriptor, Task> execute, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            throw new ExecutionNotStartedException(descriptor.JobId, "恢复启动前已取消");
        using var root = ExecutionScope.Start(descriptor);
        using var cancellation = token.Register(root.Cancel);
        root.ThrowIfStopped();
        try { await execute(descriptor).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested
            || root.Result is BetterGenshinImpact.GameTask.TaskRunResult.Cancelled or BetterGenshinImpact.GameTask.TaskRunResult.Preempted)
        { root.Observe(BetterGenshinImpact.GameTask.TaskRunResult.Cancelled); }
        if (token.IsCancellationRequested) root.Cancel();
        if (root.Result is BetterGenshinImpact.GameTask.TaskRunResult.Failed
            or BetterGenshinImpact.GameTask.TaskRunResult.RejectedSlotBusy)
            throw new InvalidOperationException("独立任务恢复执行失败：" + root.Result);
        return root.Result is BetterGenshinImpact.GameTask.TaskRunResult.Cancelled
            or BetterGenshinImpact.GameTask.TaskRunResult.Preempted;
    }

}

