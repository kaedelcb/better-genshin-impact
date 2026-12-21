using System.Collections.Concurrent;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>
/// 完成后动作及狗粮团购主号等待期间任务的远程互改通道（复用 RemoteConfigEditService 的模式）：
/// 发起方发 task_policy.pull → 等 task_policy.data（拉取执行端当前房间设置）；
/// 编辑后发 task_policy.push → 等 task_policy.push_result（对方应用并持久化）。
/// 等待回复用 ConcurrentDictionary 按 CommandId 关联，由 MainViewModel.OnRemoteCommand 调 TryComplete 喂入。
/// Params 值一律 string（取值兼容 string/JsonElement，用 GetStringParam 写法）。
/// </summary>
public class TaskPolicySyncService
{
    // 以 JSON 字符串携带本房间个人等待策略；字段缺失=旧端不支持，字符串 null=尚未配置。
    internal const string PurchaseWaitingTaskField = "artifactsPurchaseWaitingTask";
    internal const string ReadPurchaseBulkRouteField = "readArtifactsPurchaseBulkRoute";
    internal const string PurchaseBulkRouteField = "artifactsPurchaseBulkRoute";
    internal const string PurchaseCompletionDescriptionField = "artifactsPurchaseCompletionDescription";
    /// <summary>pull 回复（task_policy.data）超时。</summary>
    private static readonly TimeSpan PullTimeout = TimeSpan.FromSeconds(8);
    /// <summary>显式目录刷新覆盖执行端共享确保门的 150 秒冷启动预算。</summary>
    internal static TimeSpan CatalogRefreshTimeout => TimeSpan.FromSeconds(180);
    internal static TimeSpan GetPullTimeout(bool ensureBgiReady) => ensureBgiReady ? CatalogRefreshTimeout : PullTimeout;
    /// <summary>push 回复（task_policy.push_result）超时。</summary>
    private static readonly TimeSpan PushResultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>按 CommandId 关联的回复等待表（task_policy.data / task_policy.push_result）。</summary>
    private sealed record PendingReply(TaskCompletionSource<RemoteCommand> Completion, RemoteCommand Request, MemberBindingTarget? Target);
    private readonly ConcurrentDictionary<string, PendingReply> _pendingReplies = new();
    private readonly ConcurrentDictionary<string, bool> _completionStartPeers = new();

    /// <summary>发送 RemoteCommand；返回 false 表示 SignalR 未连接未能发出。</summary>
    private readonly Func<RemoteCommand, Task<bool>> _sendAsync;
    private readonly Func<string> _getSelfUid;
    private readonly Func<string> _getSelfName;

    public TaskPolicySyncService(
        Func<RemoteCommand, Task<bool>> sendAsync,
        Func<string> getSelfUid,
        Func<string> getSelfName)
    {
        _sendAsync = sendAsync;
        _getSelfUid = getSelfUid;
        _getSelfName = getSelfName;
    }

    /// <summary>
    /// 供 MainViewModel.OnRemoteCommand 把 task_policy.data / task_policy.push_result 转进来。
    /// 有等待中的会话且 CommandId 匹配时完成等待并返回 true，否则返回 false。
    /// </summary>
    public bool TryComplete(string commandId, RemoteCommand cmd)
    {
        if (string.IsNullOrEmpty(commandId)) return false;
        if (_pendingReplies.TryGetValue(commandId, out var pending)
            && pending.Target?.AcceptsReply(pending.Request, cmd) != false)
            return pending.Completion.TrySetResult(cmd);
        return false;
    }

    /// <summary>
    /// 拉取对方上线锄地「完成后动作」配置。返回 null = 超时/发送失败/对方应答失败；
    /// 否则为对方回传的键值表（policy/specifiedType/specifiedName）。
    /// </summary>
    public Task<Dictionary<string, string>?> PullAsync(string targetUid, string? catalogType = null,
        string? catalogName = null, string? catalogWorkflowId = null, bool ensureBgiReady = false)
        => PullAsync(targetUid, catalogType, catalogName, catalogWorkflowId, CancellationToken.None, ensureBgiReady);

    public Task<Dictionary<string, string>?> PullAsync(string targetUid, string? catalogType,
        string? catalogName, string? catalogWorkflowId, CancellationToken cancellationToken, bool ensureBgiReady = false)
        => PullMemberAsync(targetUid, null, catalogType, catalogName, catalogWorkflowId, cancellationToken, ensureBgiReady);

    internal async Task<Dictionary<string, string>?> PullMemberAsync(string targetUid, MemberBindingTarget? member,
        string? catalogType = null, string? catalogName = null, string? catalogWorkflowId = null,
        CancellationToken cancellationToken = default, bool ensureBgiReady = false, bool readPurchaseBulkRoute = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (member != null && member.Uid != targetUid) return null;
        var parameters = new Dictionary<string, object>();
        if ((member?.HasIdentity == true || readPurchaseBulkRoute) && catalogType == null) parameters["memberBindingSettingsOnly"] = "true";
        if (readPurchaseBulkRoute) parameters[ReadPurchaseBulkRouteField] = "true";
        if (catalogType != null) parameters["catalogType"] = catalogType;
        if (catalogName != null) parameters["catalogName"] = catalogName;
        if (catalogWorkflowId != null) parameters["catalogWorkflowId"] = catalogWorkflowId;
        // 计划表目录来自执行端本地保存；普通查询和计划表刷新都没有启动副作用。
        var ensure = ensureBgiReady && catalogType is ("group" or "onedragon");
        if (ensure) parameters["ensureBgiReady"] = "true";
        var pull = NewCommand("task_policy.pull", targetUid, parameters);
        member?.Address(pull, requestCatalog: true);
        if (ensure) pull.ExpiresAtUtc = DateTimeOffset.UtcNow.Add(CatalogRefreshTimeout);
        var (reply, sent) = await SendAndWaitReplyAsync(pull, GetPullTimeout(ensure), cancellationToken,
            ensure ? () => { _ = CancelCatalogRefreshAsync(pull, member); } : null, member);
        if (!sent || reply == null || GetStringParam(reply.Params, "ok") != "true")
        {
            _completionStartPeers.TryRemove(targetUid, out _);
            return null;
        }
        _completionStartPeers[targetUid] = GetStringParam(reply.Params, "completionStartVersion") == CompletionTargetCatalogService.Version;
        var result = new Dictionary<string, string>();
        if (reply.Params != null)
        {
            foreach (var (k, v) in reply.Params)
            {
                var s = GetStringParam(reply.Params, k);
                if (s != null) result[k] = s;
            }
        }
        return result;
    }

    /// <summary>
    /// 回传编辑后的任务策略配置给对方应用。返回 null = 超时/发送失败；
    /// 否则为对方应用结果（ok/message）。
    /// </summary>
    public Task<(bool ok, string message)?> PushAsync(string targetUid, Dictionary<string, object> prms,
        IReadOnlyDictionary<string, object>? expectedCompletion = null) => PushMemberAsync(targetUid, null, prms, expectedCompletion);

    internal async Task<(bool ok, string message)?> PushMemberAsync(string targetUid, MemberBindingTarget? member,
        Dictionary<string, object> prms, IReadOnlyDictionary<string, object>? expectedCompletion)
    {
        var room = CompletionPolicyFields.RoomSwitchFromParameters(k => GetStringParam(prms, k));
        var editsWaiting = prms.ContainsKey(PurchaseWaitingTaskField);
        var editsCompletion = !editsWaiting || prms.ContainsKey("policy");
        if (member != null && member.Uid != targetUid || room != null && (member is not { HasIdentity: true, ProfileId.Length: > 0 }
            || !room.IsValid || room.SourceProfileId != member.ProfileId || room.SourceRoomCode != member.RoomCode || expectedCompletion == null))
            return (false, "未确认所选成员的执行端和源房间，未发送设置；请重新打开绑定");
        if (editsWaiting && (member is not { HasIdentity: true, ProfileId.Length: > 0 }
            || expectedCompletion?.ContainsKey(PurchaseWaitingTaskField) != true))
            return (false, "未读取执行端本房间的等待期间任务，未发送设置；请重新打开绑定");
        var expectedRevision = expectedCompletion == null ? null : CompletionEditRevision(
            k => expectedCompletion.GetValueOrDefault(k)?.ToString(), editsCompletion, editsWaiting);
        var usesStartFields = editsWaiting || GetStringParam(prms, "completionStartVersion") != null
            || GetStringParam(prms, "specifiedType") == "workflow"
            || prms.Keys.Any(k => k is "specifiedStartMode" or "specifiedStartTaskId" or "specifiedStartTaskName" or "specifiedConfigRevision" or "specifiedWorkflowId");
        if (usesStartFields && (GetStringParam(prms, "completionStartVersion") != CompletionTargetCatalogService.Version
            || !_completionStartPeers.TryGetValue(targetUid, out var supported) || !supported))
            return (false, "执行端尚未确认执行起点协议，未发送新设置；请更新执行端并重新读取配置");
        if (usesStartFields)
        {
            // 弹窗打开期间执行端可能重连或被替换；不能凭之前同 UID 的能力缓存写入新字段。
            var current = await PullMemberAsync(targetUid, member);
            if (current == null || !current.TryGetValue("completionStartVersion", out var version)
                || version != CompletionTargetCatalogService.Version)
                return (false, "执行端当前未确认执行起点协议，未发送新设置；请重新读取配置");
            if (room != null)
            {
                member!.AdoptRoomChoices(current, out var choices);
                if (choices?.Any(c => c.TargetProfileId == room.TargetProfileId && c.TargetRoomCode == room.TargetRoomCode
                    && RoomServerAddress.Same(c.SourceServerUrl, room.SourceServerUrl)
                    && RoomServerAddress.Same(c.TargetServerUrl, room.TargetServerUrl)) != true)
                    return (false, "执行端的源或目标房间已变化，未发送设置；请重新打开绑定");
            }
            if (editsWaiting && !current.ContainsKey(PurchaseWaitingTaskField))
                return (false, "执行端未确认等待期间任务设置，未发送；请更新执行端并重新打开绑定");
            if ((editsCompletion && current.GetValueOrDefault("policy") == "switchRoom" || expectedRevision != null)
                && expectedRevision != CompletionEditRevision(k => current.GetValueOrDefault(k), editsCompletion, editsWaiting))
                return (false, editsWaiting ? "执行端等待期间任务或完成后动作已变化，请重新打开绑定。"
                    : "执行端的完成后动作已变化或未经确认，未发送设置；请重新打开绑定");
        }
        var parameters = new Dictionary<string, object>(prms);
        if (expectedRevision != null) parameters["expectedCompletionRevision"] = expectedRevision;
        var push = NewCommand("task_policy.push", targetUid, parameters);
        member?.Address(push);
        var (reply, sent) = await SendAndWaitReplyAsync(push, PushResultTimeout, member: member);
        if (!sent) return (false, "SignalR 未连接，无法发送");
        if (reply == null) return null;
        if (usesStartFields)
        {
            if (GetStringParam(reply.Params, "completionStartVersion") != CompletionTargetCatalogService.Version)
                return (false, "对方未确认起点协议版本，未证明已保存；请更新执行端并重新读取配置");
            if (GetStringParam(reply.Params, "ok") == "true"
                && push.Params!.Any(pair => pair.Key is not ("expectedCompletionRevision" or "expectedBindingRevision")
                    && !SameSavedField(pair.Key, GetStringParam(push.Params, pair.Key), GetStringParam(reply.Params, pair.Key))))
                return (false, "对方未完整确认保存值，请重新读取配置核对；未更新本机镜像");
        }
        return (GetStringParam(reply.Params, "ok") == "true", GetStringParam(reply.Params, "message") ?? "");
    }

    private static bool SameSavedField(string key, string? expected, string? actual)
    {
        if (expected == actual) return true;
        if (key is not ("memberBindingNames" or "memberBindingTypes") || expected == null || actual == null) return false;
        // 绑定列表的 JSON 转义/空白可能不同，确认实际名称与顺序，而非序列化字符串外观。
        try
        {
            var requested = System.Text.Json.JsonSerializer.Deserialize<string[]>(expected);
            var saved = System.Text.Json.JsonSerializer.Deserialize<string[]>(actual);
            return requested != null && saved != null && requested.SequenceEqual(saved, StringComparer.Ordinal);
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    /// <summary>沿用任务策略的读取修订；仅纳入本次编辑的完成动作/等待任务。</summary>
    internal static string CompletionEditRevision(Func<string, string?> get, bool editsCompletion = true, bool editsWaiting = false)
    {
        IEnumerable<string> keys = editsCompletion ? CompletionPolicyFields.Parameters(new TaskConflictPolicySettings()).Keys : [];
        if (editsWaiting) keys = keys.Append(PurchaseWaitingTaskField);
        var fields = keys.OrderBy(k => k, StringComparer.Ordinal).Select(k => new[] { k, get(k) ?? "" }).ToArray();
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(fields)));
    }

    private async Task CancelCatalogRefreshAsync(RemoteCommand original, MemberBindingTarget? member)
    {
        try
        {
            var cancel = new RemoteCommand
            {
                Cmd = "task_policy.pull", Sender = original.Sender, SenderUid = original.SenderUid,
                Target = original.Target?.ToList(), CommandId = Guid.NewGuid().ToString("N"),
                Params = new() { ["cancelCatalogRefresh"] = original.CommandId }
            };
            member?.Address(cancel, requestCatalog: true);
            await _sendAsync(cancel);
        }
        catch { /* Cancellation is best effort on disconnect; the executor still has its own bounded budget. */ }
    }

    internal const string MemberRoomSwitchField = "memberRoomSwitchV1";

    // 复用成员实例定向的读取通道。旧执行端只会走原有的设置读取，不会执行切房或写入设置。
    internal async Task<MemberRoomSwitchReply> RequestMemberRoomSwitchAsync(MemberBindingTarget member,
        RoomSwitchCompletion? room = null, bool online = false, CancellationToken ct = default)
    {
        var request = NewCommand("task_policy.pull", member.Uid, new()
        {
            [MemberRoomSwitchField] = System.Text.Json.JsonSerializer.Serialize(new MemberRoomSwitchRequest(room, online)),
            ["memberBindingSettingsOnly"] = "true"
        });
        member.Address(request, requestCatalog: true);
        request.ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(15);
        var (reply, sent) = await SendAndWaitReplyAsync(request, room is null ? PullTimeout : TimeSpan.FromSeconds(115),
            ct, member: member);
        if (!sent) return new("rejected", "原房间连接不可用，未发送请求");
        if (reply is null) return room is null ? new("rejected", "未收到执行端的房间列表")
            : new("unknown", "切房结果待核对，请查看执行端当前房间及上线状态");
        var payload = GetStringParam(reply.Params, MemberRoomSwitchField);
        if (payload is null) return new("rejected", "执行端未确认支持成员切房，请核对执行端版本及连接");
        var invalid = new MemberRoomSwitchReply("unknown", "执行端回执无法核对，请查看执行端当前房间及上线状态");
        if (reply.TargetInstanceId != member.InstanceId || GetStringParam(reply.Params, MemberBindingTarget.VersionField) != MemberBindingTarget.Version
            || GetStringParam(reply.Params, MemberBindingTarget.MachineField) != member.MachineId
            || GetStringParam(reply.Params, MemberBindingTarget.ProfileField) is not { Length: > 0 } sourceProfileId
            || (member.ProfileId.Length > 0 && sourceProfileId != member.ProfileId)) return invalid;
        try
        {
            var result = System.Text.Json.JsonSerializer.Deserialize<MemberRoomSwitchReply>(payload);
            if (result is null || result.Message is null || result.Status is not ("ok" or "partial" or "unknown" or "rejected")) return invalid;
            if (room is null && result.Status == "ok" && (result.Choices is not { } choices
                || choices.Any(choice => choice is null || !choice.IsValid || choice.HasPostAction
                    || choice.SourceProfileId != sourceProfileId || choice.SourceRoomCode != member.RoomCode))) return invalid;
            return result;
        }
        catch (System.Text.Json.JsonException) { return invalid; }
    }

    private RemoteCommand NewCommand(string cmdName, string targetUid, Dictionary<string, object> prms) => new()
    {
        Cmd = cmdName,
        Sender = _getSelfName(),
        SenderUid = _getSelfUid(),
        Target = [targetUid],
        CommandId = Guid.NewGuid().ToString("N"),
        Params = prms
    };

    /// <summary>注册等待与撤销 → 发送 → 等回复；发送和回复共用原预算。sent=false 表示未能发出。</summary>
    private async Task<(RemoteCommand? reply, bool sent)> SendAndWaitReplyAsync(RemoteCommand cmd, TimeSpan timeout,
        CancellationToken cancellationToken = default, Action? cancelRemote = null, MemberBindingTarget? member = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tcs = new TaskCompletionSource<RemoteCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingReplies[cmd.CommandId] = new(tcs, cmd, member);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waiting.CancelAfter(timeout);
        var cancellationGate = new object();
        var finishedOrRevoked = false;
        void RevokeRemoteOnce()
        {
            lock (cancellationGate)
            {
                if (finishedOrRevoked) return;
                finishedOrRevoked = true;
                // 先发起原 key 撤销，再结束本地等待；无需等原发送回执，也不等待撤销的网络回执。
                cancelRemote?.Invoke();
            }
        }
        using var registration = cancelRemote == null ? default : waiting.Token.Register(RevokeRemoteOnce);
        try
        {
            waiting.Token.ThrowIfCancellationRequested();
            if (!await _sendAsync(cmd).WaitAsync(waiting.Token))
                return (null, false);
            var reply = await tcs.Task.WaitAsync(waiting.Token);
            waiting.Token.ThrowIfCancellationRequested();
            return (reply, true);
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested)
        {
            RevokeRemoteOnce();
            cancellationToken.ThrowIfCancellationRequested();
            return (null, true);
        }
        finally
        {
            lock (cancellationGate) finishedOrRevoked = true;
            _pendingReplies.TryRemove(cmd.CommandId, out _);
        }
    }

    /// <summary>
    /// 从 Params 字典安全取出字符串值。
    /// SignalR 反序列化后 value 可能是 string 或 JsonElement，需分别处理（同 CommandExecutor.GetStringParam）。
    /// </summary>
    internal static string? GetStringParam(Dictionary<string, object>? dict, string key)
    {
        if (dict == null || !dict.TryGetValue(key, out var val) || val == null) return null;
        if (val is string s) return s;
        if (val is System.Text.Json.JsonElement je)
        {
            return je.ValueKind == System.Text.Json.JsonValueKind.String ? je.GetString() : je.ToString();
        }
        return val.ToString();
    }
}
