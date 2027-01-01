using BgiCoordinatorServer.Gateway;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private readonly object _batchGate = new();
    private readonly Dictionary<string, CoordinatedBatchState> _controlBatches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CoordinatedBatchResetResult> _processedResetResults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _resetCleanupExecutors = new(StringComparer.Ordinal);
    // 补报只允许当前连接确认原授权。它没有发送 reset_state 的执行端授权，也不能顶替新重置。
    private readonly Dictionary<string, (string OriginalResetId, string ConnectionId)> _resetCleanupRepairs = new(StringComparer.Ordinal);

    private static int _nextBatchGeneration = checked((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private readonly Dictionary<string, CoordinatedBatchState> _batchRequests = new(StringComparer.Ordinal);

    private bool ReleaseOfflineCompletionWaits(string group, CoordinatedBatchState state)
    {
        if (state.Phase != "completed") return false;
        var revision = state.Revision;
        var changed = false;
        foreach (var uid in state.ParticipantUids)
            changed |= _roomManager.ReleaseOfflineCompletionWait(group, uid, state.BatchId,
                () => state.ReleaseOfflineCompletionWait(uid));
        return changed || state.Revision != revision;
    }

    public CoordinatedBatchSnapshot? CurrentCoordinatedBatch(GatewayHandlerContext ctx, string? batchId = null)
    {
        lock (_batchGate)
        {
            var group = _roomManager.GetControlRoomGroupOrRemote(ctx.ConnectionId)
                ?? throw new InvalidOperationException("batch_control_room_required");
            if (!_controlBatches.TryGetValue(group, out var state)) return null;
            if (!string.IsNullOrEmpty(batchId) && state.BatchId != batchId)
                throw new InvalidOperationException("batch_not_found");
            return state.Snapshot();
        }
    }

    public async Task<CoordinatedBatchSnapshot> BeginManualCoordinatedBatchAsync(GatewayHandlerContext ctx,
        string requestId, IReadOnlyList<string> targetUids, DateTimeOffset? expiresAtUtc,
        bool useCompletionActions = false, string quickCommandKey = "",
        IReadOnlyDictionary<string, CoordinatedCompletionAction>? confirmedCompletionActions = null)
    {
        if (quickCommandKey is not ("" or "一键传奇" or "一键次数盾" or "一键精英" or "一键小怪" or "一键自定义"))
            throw new InvalidOperationException("batch_quick_command_key");
        if (_capabilityLookup?.Supports(ctx.ConnectionId, GatewayProtocol.HoeingStartCapability) != true)
            throw new InvalidOperationException("hoeing_start_capability_required");
        if (useCompletionActions && _capabilityLookup?.Supports(ctx.ConnectionId, GatewayProtocol.CompletionChoiceCapability) != true)
            throw new InvalidOperationException("hoeing_completion_choice_capability_required");
        if (quickCommandKey.Length > 0
            && _capabilityLookup?.Supports(ctx.ConnectionId, GatewayProtocol.QuickCommandCompletionCapability) != true)
            throw new InvalidOperationException("hoeing_quick_command_completion_capability_required");
        string group;
        CoordinatedBatchState batch;
        CoordinatedBatchState? superseded;
        CoordinatedBatchSnapshot? supersededSnapshot;
        bool created;
        lock (_batchGate)
        {
            group = _roomManager.GetControlRoomGroupOrRemote(ctx.ConnectionId)
                ?? throw new InvalidOperationException("batch_control_room_required");
            var senderUid = _roomManager.GetUidByConnectionId(group, ctx.ConnectionId)
                ?? _roomManager.GetRemoteUidByConnectionId(group, ctx.ConnectionId)
                ?? throw new InvalidOperationException("batch_identity_required");
            if (IsChuanSanRoom(group)) throw new InvalidOperationException("hoeing_room_type_chuansan");
            if (quickCommandKey.Length == 0 && IsPotRoom(group))
                throw new InvalidOperationException("hoeing_room_type_pot");
            if (quickCommandKey.Length == 0 && group.StartsWith("CTRL_", StringComparison.Ordinal))
            {
                // 与监控端一致，自动房间在首次同步前也按在线执行端实际绑定的原生节点识别。
                var room = _controlRoomAuth.GetPurchaseRoom(group[5..]);
                if (room.Settings != null || !room.ExplicitlyDisabled && _roomManager.GetControlRoomPlayers(group).Any(HasActualPurchaseBinding))
                    throw new InvalidOperationException("hoeing_room_type_purchase");
            }
            _roomManager.ExpireOnlineIntents(group, _roomManager.ControlUtcNow);
            batch = BeginCoordinatedBatch(group, "manual", senderUid + "\0" + requestId,
                requestId, targetUids, null, expiresAtUtc, out created, out superseded, useCompletionActions, quickCommandKey,
                confirmedCompletionActions);
            supersededSnapshot = superseded?.Snapshot();
            if (created) _roomManager.DisarmOnlineEvents(group, batch.ParticipantUids);
        }
        if (superseded is not null && supersededSnapshot is not null)
            await PublishBatchSnapshotAsync(group, superseded, supersededSnapshot, GatewayProtocol.Events.ControlBatchState);
        if (created) await PublishBatchStartAsync(group, batch);
        lock (_batchGate) return batch.Snapshot();
    }

    // Cancelling an accepted Begin is not a physical reset. Only the original sender's
    // exact request may be revoked; registered executors still owe their real cleanup.
    public async Task<CoordinatedBatchSnapshot> CancelCoordinatedBeginAsync(GatewayHandlerContext ctx,
        string requestId, string batchId, int generation)
    {
        string group;
        CoordinatedBatchState state;
        CoordinatedBatchSnapshot snapshot;
        lock (_batchGate)
        {
            group = _roomManager.GetControlRoomGroupOrRemote(ctx.ConnectionId)
                ?? throw new InvalidOperationException("batch_control_room_required");
            var senderUid = _roomManager.GetUidByConnectionId(group, ctx.ConnectionId)
                ?? _roomManager.GetRemoteUidByConnectionId(group, ctx.ConnectionId)
                ?? throw new InvalidOperationException("batch_identity_required");
            if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 128
                || !_batchRequests.TryGetValue(group + "\0manual\0" + senderUid + "\0" + requestId, out state!)
                || state.BatchId != batchId || state.Generation != generation)
                throw new InvalidOperationException("batch_request_identity_mismatch");
            // A replay is answered from its original request, never from a successor.
            if (!_controlBatches.TryGetValue(group, out var current) || !ReferenceEquals(current, state)
                || state.IsTerminal) return state.Snapshot();
            state.CancelBegin();
            snapshot = state.Snapshot();
            _roomManager.DisarmOnlineEvents(group, state.ParticipantUids);
            _roomManager.MarkExhausted(group);
        }
        await PublishBatchSnapshotAsync(group, state, snapshot, GatewayProtocol.Events.ControlBatchState);
        await BroadcastControlRoomPlayersAsync(group, forceFull: true);
        return snapshot;
    }

    // 只负责受理。拒绝新请求不得修改旧批次，包括尚未完成清理的终态批次。
    private CoordinatedBatchState BeginCoordinatedBatch(string group, string source, string requestKey,
        string requestId, IReadOnlyList<string> uids, IReadOnlyDictionary<string, int>? intentGenerations,
        DateTimeOffset? expiresAtUtc, out bool created, out CoordinatedBatchState? superseded,
        bool useCompletionActions = false, string quickCommandKey = "",
        IReadOnlyDictionary<string, CoordinatedCompletionAction>? confirmedCompletionActions = null)
    {
        created = false;
        superseded = null;
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 128)
            throw new InvalidOperationException("batch_request_id");
        if (uids.Count is < 1 or > 4 || uids.Any(string.IsNullOrWhiteSpace)
            || uids.Distinct(StringComparer.Ordinal).Count() != uids.Count)
            throw new InvalidOperationException("batch_roster");
        var key = group + "\0" + source + "\0" + requestKey;
        if (_batchRequests.TryGetValue(key, out var repeated))
        {
            if (!repeated.ParticipantUids.Order(StringComparer.Ordinal).SequenceEqual(uids.Order(StringComparer.Ordinal)))
                throw new InvalidOperationException("batch_request_identity_mismatch");
            var prior = repeated.Snapshot();
            if (prior.UseCompletionActions != useCompletionActions || prior.QuickCommandKey != quickCommandKey)
                throw new InvalidOperationException("batch_request_identity_mismatch");
            if (source == "manual" && useCompletionActions)
                RequireConfirmedRoomSwitchActions(uids, prior.ConfirmedCompletionActions, confirmedCompletionActions);
            return repeated;
        }
        if (expiresAtUtc is { } expiry && expiry <= _roomManager.ControlUtcNow)
            throw new InvalidOperationException("request_expired");
        if (uids.Any(PotMemberBusy)) throw new InvalidOperationException("participant_pot_active");
        if (_controlBatches.Any(pair => pair.Key != group && !pair.Value.IsTerminal && uids.Any(pair.Value.BlocksAdmissionInOtherRoom)))
            throw new InvalidOperationException("participant_batch_active_in_another_room");
        _controlBatches.TryGetValue(group, out var old);
        if (old is { IsTerminal: false }
            && !(source == "manual" && quickCommandKey.Length == 0 && old.CanYieldToManualStart))
            throw new InvalidOperationException("previous_batch_active");
        if (old is null && _controlBatches.Count >= 4096)
            throw new InvalidOperationException("batch_capacity");
        if (_batchRequests.Count >= 16384) throw new InvalidOperationException("batch_request_capacity");
        // Only hoeing admission depends on the official route catalog; unrelated quick commands keep working.
        if (quickCommandKey.Length == 0) _routePackagePolicy?.RequireConfigured();
        var players = _roomManager.GetCoordinatedStartPlayers(group);
        var selected = new List<Models.ControlRoomPlayer>();
        foreach (var uid in uids)
        {
            var matches = players.Where(p => p.PlayerUid == uid && p.Online).ToArray();
            if (matches.Length != 1) throw new InvalidOperationException("batch_participant_unavailable_or_ambiguous:" + uid);
            var player = matches[0];
            // Control connections belong to the assistant, whose hello version is not the BGI version.
            if (quickCommandKey.Length == 0) _routePackagePolicy?.RequireVersion(player.BgiVersion);
            if (_capabilityLookup?.Supports(player.ConnectionId, GatewayProtocol.HoeingStartCapability) != true)
                throw new InvalidOperationException("hoeing_start_capability_required:" + uid);
            if (_capabilityLookup?.Supports(player.ConnectionId, GatewayProtocol.LocalFinishCapability) != true)
                throw new InvalidOperationException("hoeing_local_finish_capability_required:" + uid);
            if (_capabilityLookup?.Supports(player.ConnectionId, GatewayProtocol.LocalTaskFailureCapability) != true)
                throw new InvalidOperationException("hoeing_local_task_failure_capability_required:" + uid);
            if (quickCommandKey.Length > 0)
            {
                if (_capabilityLookup?.Supports(player.ConnectionId, GatewayProtocol.QuickCommandCompletionCapability) != true)
                    throw new InvalidOperationException("hoeing_quick_command_completion_capability_required:" + uid);
            }
            else if (player.OnlineHoeingGroupNames.Count == 0)
                throw new InvalidOperationException("batch_binding_missing:" + uid);
            if (useCompletionActions)
            {
                if (_capabilityLookup?.Supports(player.ConnectionId, GatewayProtocol.CompletionChoiceCapability) != true)
                    throw new InvalidOperationException("hoeing_completion_choice_capability_required:" + uid);
            }
            selected.Add(player);
        }
        Dictionary<string, IReadOnlyList<CoordinatedBatchBinding>> bindings;
        if (quickCommandKey.Length > 0)
        {
            // 快捷指令允许每人各自绑定配置组或一条龙；只冻结这次所选指令，不回落到联机锄地绑定。
            bindings = selected.ToDictionary(p => p.PlayerUid,
                p => (IReadOnlyList<CoordinatedBatchBinding>)[ParseQuickCommandBinding(p, quickCommandKey)],
                StringComparer.Ordinal);
        }
        else
        {
            var bindingIssue = RoomManager.ValidateCoordinatedBindingLayout(selected);
            if (bindingIssue is not null) throw new InvalidOperationException(bindingIssue);
            bindings = selected.ToDictionary(p => p.PlayerUid,
                p => (IReadOnlyList<CoordinatedBatchBinding>)p.OnlineHoeingGroupNames.Select((name, i) =>
                    new CoordinatedBatchBinding(name, p.OnlineHoeingGroupTypes.Count == 0 ? "group" : p.OnlineHoeingGroupTypes[i])).ToArray(),
                StringComparer.Ordinal);
        }
        // 不从确认请求替执行端设置动作。以受理时的成员状态为准，冻结有效动作的摘要。
        // 自动上线沿用绑定动作，即使 UseCompletionActions 为 false；手动未勾选才不使用。
        var actions = new Dictionary<string, CoordinatedCompletionAction>(StringComparer.Ordinal);
        if (source != "manual" || useCompletionActions)
        {
            foreach (var player in selected)
            {
                var action = player.HoeingCompletionAction;
                if ((useCompletionActions || action?.Policy == "switchRoom") && action?.IsValid() != true)
                    throw new InvalidOperationException("hoeing_completion_action_invalid:" + player.PlayerUid);
                if (action != null) actions[player.PlayerUid] = action;
            }
            if (source == "manual")
                RequireConfirmedRoomSwitchActions(uids, actions, confirmedCompletionActions);
        }
        var instances = selected.ToDictionary(p => p.PlayerUid, p => p.ClientInstanceId, StringComparer.Ordinal);
        var generation = Interlocked.Increment(ref _nextBatchGeneration);
        if (generation <= 0) throw new InvalidOperationException("batch_generation_exhausted");
        var supportsRules = selected.All(p => _capabilityLookup?.Supports(p.ConnectionId, Mistletoe.Shared.RoomExecutionRules.Capability) == true);
        var rules = _controlRoomAuth.FreezeExecutionRules(group[5..], "hoeing", supportsRules);
        if (rules != null && !supportsRules)
            throw new InvalidOperationException("本房已设置统一参数，请先更新不支持房间设置的成员助手");
        var batch = new CoordinatedBatchState(generation, uids, DateTime.UtcNow, source, requestId,
            bindings, intentGenerations, instances, useCompletionActions, quickCommandKey, stateContinuation: true,
            priorityRecovery: selected.All(p => _capabilityLookup?.Supports(p.ConnectionId,
                GatewayProtocol.HoeingPriorityRecoveryCapability) == true), confirmedCompletionActions: actions,
            earlyHoeingCompletion: selected.All(p => _capabilityLookup?.Supports(p.ConnectionId,
                GatewayProtocol.EarlyHoeingCompletionCapability) == true))
        {
            RequestLookupKey = key,
            ExecutionRulesJson = rules == null ? null : System.Text.Json.JsonSerializer.Serialize(rules)
        };
        // The same lock also guards registration. The old batch can only yield after
        // the new request is fully validated and before any old preparation is allowed.
        if (old is { IsTerminal: false })
        {
            old.YieldRegistrationToManualStart();
            superseded = old;
        }
        if (RestartWindowOpen()) _restartVotes.Remove(group);
        _controlBatches[group] = batch;
        _batchRequests[key] = batch;
        created = true;
        return batch;
    }

    private static void RequireConfirmedRoomSwitchActions(IEnumerable<string> uids,
        IReadOnlyDictionary<string, CoordinatedCompletionAction> actual,
        IReadOnlyDictionary<string, CoordinatedCompletionAction>? confirmed)
    {
        foreach (var uid in uids)
            if (!CoordinatedCompletionAction.MatchesRoomSwitchConfirmation(
                    confirmed?.GetValueOrDefault(uid), actual.GetValueOrDefault(uid)))
                throw new InvalidOperationException("hoeing_completion_action_changed:" + uid);
    }

    private static CoordinatedBatchBinding ParseQuickCommandBinding(Models.ControlRoomPlayer player, string key)
    {
        var value = player.QuickCommands.GetValueOrDefault(key) ?? "";
        var type = value.StartsWith("GROUP:", StringComparison.Ordinal) ? "group"
            : value.StartsWith("ONEDRAGON:", StringComparison.Ordinal) ? "onedragon" : "";
        var name = type == "group" ? value["GROUP:".Length..]
            : type == "onedragon" ? value["ONEDRAGON:".Length..] : "";
        if (type.Length == 0 || string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.Length > 1024)
            throw new InvalidOperationException("batch_quick_binding_invalid:" + player.PlayerUid);
        return new CoordinatedBatchBinding(name, type);
    }

    private async Task PublishBatchStartAsync(string group, CoordinatedBatchState state)
    {
        CoordinatedBatchSnapshot snapshot;
        lock (_batchGate) snapshot = state.Snapshot();
        ObserveRoomLog(context => context.RegisterBatch(group, snapshot.BatchId, snapshot.ParticipantUids));
        await PublishBatchSnapshotAsync(group, state, snapshot, GatewayProtocol.Events.ControlBatchStart);
    }

    private async Task ReplayPendingBatchStartAsync(string group, string connectionId)
    {
        if (_capabilityLookup?.Supports(connectionId, GatewayProtocol.HoeingStartCapability) != true) return;
        CoordinatedBatchSnapshot? snapshot;
        lock (_batchGate)
        {
            var player = _roomManager.GetControlRoomPlayers(group)
                .SingleOrDefault(p => p.ConnectionId == connectionId && p.Online);
            snapshot = player is not null && _controlBatches.TryGetValue(group, out var state)
                ? state.TryReplayRegistration(player.PlayerUid, player.ClientInstanceId, DateTime.UtcNow) : null;
        }

        // 状态续接保留原批次。仍未登记的执行端可以借状态上报补收一次开始通知。
        if (snapshot is not null)
            await _broadcaster.SendEventOnlyToConnectionAsync(connectionId,
                GatewayProtocol.Events.ControlBatchStart, snapshot, group[5..]);
    }

    private async Task PublishBatchSnapshotAsync(string group, CoordinatedBatchState state,
        CoordinatedBatchSnapshot snapshot, string eventName)
    {
        ObserveHoeingBatch(group, snapshot);
        foreach (var uid in snapshot.ParticipantUids)
        {
            var player = _roomManager.GetControlRoomPlayers(group).SingleOrDefault(p => p.PlayerUid == uid && p.Online
                && state.MatchesExecutor(uid, p.ClientInstanceId));
            if (player is not null)
                await _broadcaster.SendEventOnlyToConnectionAsync(player.ConnectionId,
                    eventName, snapshot, group[5..]);
        }
    }

    private void ValidateGameBatch(string? batchId, IReadOnlyList<string> expected, string hostUid)
    {
        // 控制与游戏协调器允许不同部署。授权在助手/BGI外部开始合同完成，
        // 此处只冻结本游戏房间身份，不能要求控制批次存在于本进程。
        if (string.IsNullOrWhiteSpace(batchId) || batchId.Length > 128 || expected.Count is < 1 or > 4
            || expected.Any(string.IsNullOrWhiteSpace) || expected.Distinct(StringComparer.Ordinal).Count() != expected.Count
            || !expected.Contains(hostUid, StringComparer.Ordinal))
            throw new InvalidOperationException("hoeing_start_identity_mismatch");
    }

    public async Task<CoordinatedBatchSnapshot> UpdateCoordinatedBatchAsync(GatewayHandlerContext ctx, int generation,
        string token, string batchId, string layout, int index, int attempt, string result,
        string stage = "", string reason = "", bool restartEligible = false, string restartProof = "", string restartEvidence = "")
    {
        string? proof = null;
        if (_capabilityLookup?.Supports(ctx.ConnectionId, GatewayProtocol.HoeingStartCapability) != true)
            throw new InvalidOperationException("hoeing_start_capability_required");
        if (result == "local_tasks_failed"
            && _capabilityLookup?.Supports(ctx.ConnectionId, GatewayProtocol.LocalTaskFailureCapability) != true)
            throw new InvalidOperationException("hoeing_local_task_failure_capability_required");
        string group;
        CoordinatedBatchState state;
        CoordinatedBatchSnapshot snapshot;
        bool notifyTerminal;
        bool completionWaitsChanged;
        lock (_batchGate)
        {
            group = _roomManager.GetControlRoomGroup(ctx.ConnectionId)
                ?? throw new InvalidOperationException("batch_control_room_required");
            var player = _roomManager.GetControlRoomPlayers(group).SingleOrDefault(p => p.ConnectionId == ctx.ConnectionId)
                ?? throw new InvalidOperationException("batch_identity_required");
            if (!_controlBatches.TryGetValue(group, out state!))
            {
                if (restartProof.Length == 0 || reason.Length > 512)
                {
                    // 本人完成、撤销或释放原项后，迟到的其他成员不能再使用之前的确认。
                    if (_restartVotes.TryGetValue(group, out var votes)
                        && votes.TryGetValue(player.PlayerUid, out var prior) && prior.Connection == ctx.ConnectionId
                        && prior.Grant.Original.BatchId == batchId && prior.Grant.Token == token)
                        votes.Remove(player.PlayerUid);
                    throw new InvalidOperationException("batch_not_found");
                }
                state = ConfirmInterruptedBatch(group, player, token, batchId, generation, index, attempt, layout,
                    result, stage, restartProof, restartEvidence);
            }
            if (state.Generation != generation || state.BatchId != batchId)
                throw new InvalidOperationException("batch_not_found");
            if (!state.MatchesExecutor(player.PlayerUid, player.ClientInstanceId))
                throw new InvalidOperationException("batch_executor_instance_mismatch");
            var previousPhase = state.Phase;
            snapshot = state.Apply(player.PlayerUid, token, batchId, layout, index, attempt, result, DateTime.UtcNow, stage, reason);
            // 兼容先离线、后由最后一个队友完成共同锄地的顺序。
            completionWaitsChanged = ReleaseOfflineCompletionWaits(group, state);
            if (completionWaitsChanged) snapshot = state.Snapshot();
            notifyTerminal = previousPhase != snapshot.Phase && snapshot.Phase is ("completed" or "aborted");
            if (restartEligible && state.CanIssueRestartProof(player.PlayerUid, index, attempt))
                proof = IssueRestartProof(group, player, token, state, snapshot);
        }
        ObserveHoeingBatch(group, snapshot);
        if (completionWaitsChanged) await BroadcastControlRoomPlayersAsync(group, forceFull: true);
        if (notifyTerminal) await PublishBatchSnapshotAsync(group, state, snapshot, GatewayProtocol.Events.ControlBatchState);
        return proof is null ? snapshot : snapshot with { RestartProof = proof };
    }
    public async Task<CoordinatedBatchSnapshot> ConfirmCoordinatedResetCleanedAsync(
        GatewayHandlerContext ctx, string resetId, string batchId)
    {
        string group;
        CoordinatedBatchState state;
        CoordinatedBatchSnapshot snapshot;
        lock (_batchGate)
        {
            group = _roomManager.GetControlRoomGroup(ctx.ConnectionId)
                ?? throw new InvalidOperationException("batch_control_room_required");
            var players = _roomManager.GetControlRoomPlayers(group);
            var player = players.SingleOrDefault(p => p.ConnectionId == ctx.ConnectionId)
                ?? throw new InvalidOperationException("batch_identity_required");
            var resetKey = group + "\0" + resetId;
            var repairing = _resetCleanupRepairs.TryGetValue(resetKey, out var repair);
            var originalId = repairing ? repair.OriginalResetId : resetId;
            if (!_processedResetResults.TryGetValue(resetKey, out var reset)
                || !reset.Found || reset.Reason == "stale_reset" || reset.BatchId != batchId
                || !reset.TargetUids.Contains(player.PlayerUid, StringComparer.Ordinal)
                || !_controlBatches.TryGetValue(group, out state!) || state.BatchId != batchId
                || state.Generation != reset.Generation || !state.MatchesResetCleanup(player.PlayerUid, originalId)
                || !(repairing ? repair.ConnectionId == ctx.ConnectionId && player.Online
                        && players.Count(p => p.Online && p.PlayerUid == player.PlayerUid) == 1
                    : state.MatchesExecutor(player.PlayerUid, player.ClientInstanceId)
                        || _resetCleanupExecutors.TryGetValue(resetKey, out var executors)
                            && executors.TryGetValue(player.PlayerUid, out var instance)
                            && instance == player.ClientInstanceId))
                throw new InvalidOperationException("batch_reset_cleanup_not_authorized");
            // 离线时原授权可能没有建立清理屏障。收到本人实际清理回执后才按原编号补齐并结清。
            if (repairing && state.HasUnsettledParticipant(player.PlayerUid))
                state.BeginResetCleanup(originalId, [player.PlayerUid], [player.PlayerUid]);
            snapshot = state.ConfirmResetCleaned(player.PlayerUid, originalId);
            // 混合批次的离线成员可收到补发重置，但原授权可能没建立本机清理屏障。
            // 未结清时返回未授权，由当前执行端重新确认同一个旧批次的清理，不把空操作报成功。
            if (state.HasUnsettledParticipant(player.PlayerUid) && IsPurchaseRoom(group))
                throw new InvalidOperationException("batch_reset_cleanup_not_authorized");
        }
        await PublishBatchSnapshotAsync(group, state, snapshot, GatewayProtocol.Events.ControlBatchState);
        return snapshot;
    }

    // reset_cleanup_* 是执行端补报已完成的本机清理，不能作为第二次人工重置投递或撤销后续上线。
    private CoordinatedBatchResetResult AuthorizeCleanupRepair(string group, string connectionId,
        string resetId, string[] requested, int? expectedGeneration, string? expectedBatchId)
    {
        if (requested.Length != 1 || requested[0] == "*")
            throw new InvalidOperationException("batch_reset_cleanup_not_authorized");
        var uid = requested[0];
        var executors = _roomManager.GetControlRoomPlayers(group).Where(p => p.Online && p.PlayerUid == uid).ToArray();
        if (executors.Length != 1 || executors[0].ConnectionId != connectionId)
            throw new InvalidOperationException("batch_reset_cleanup_not_authorized");
        if (!_controlBatches.TryGetValue(group, out var state) || state.BatchId != expectedBatchId
            || state.Generation != expectedGeneration || !state.ParticipantUids.Contains(uid, StringComparer.Ordinal))
            return new() { ResetId = resetId, Reason = "stale_reset" };
        if (!state.HasUnsettledParticipant(uid))
            return new() { ResetId = resetId, Reason = "no_active_batch" };
        // 普通房补报携带原重置编号。旧回执不能再次发起人工重置、覆盖后来的清理责任。
        var repairParts = resetId.Split('_', 4);
        var originalId = IsPurchaseRoom(group)
            ? GetPurchaseRuntime(group)?.ResetOnline.GetValueOrDefault(uid)?.ResetId
            : repairParts.Length == 4 && Guid.TryParseExact(repairParts[2], "N", out _) ? repairParts[3] : null;
        if (!state.ExecutionEnded || originalId == null || !state.MatchesResetCleanup(uid, originalId))
            throw new InvalidOperationException("batch_reset_cleanup_not_authorized");

        var key = group + "\0" + resetId;
        if (_processedResetResults.TryGetValue(key, out var processed))
        {
            if (!_resetCleanupRepairs.TryGetValue(key, out var repair) || repair != (originalId, connectionId)
                || processed.BatchId != state.BatchId || !processed.TargetUids.Contains(uid, StringComparer.Ordinal))
                throw new InvalidOperationException("batch_reset_cleanup_not_authorized");
            return processed;
        }
        var result = new CoordinatedBatchResetResult
        {
            ResetId = resetId, Found = true, BatchId = state.BatchId, Generation = state.Generation,
            Phase = state.Phase, Reason = state.Reason, TargetUids = requested
        };
        _resetCleanupRepairs[key] = (originalId, connectionId);
        RememberResetResult(key, result);
        return result;
    }

    private void RememberResetResult(string key, CoordinatedBatchResetResult result)
    {
        // 先腾出位置，防止 Dictionary 复用首个空槽时把刚签发的补报授权立即淘汰。
        if (_processedResetResults.Count >= 1024)
        {
            var expiredKey = _processedResetResults.Keys.First();
            _processedResetResults.Remove(expiredKey);
            _memberCardResetGrants.Remove(expiredKey);
            _resetCleanupExecutors.Remove(expiredKey);
            _resetCleanupRepairs.Remove(expiredKey);
        }
        _processedResetResults[key] = result;
    }

    /// <summary>
    /// 手动“重置状态”的服务端第一步：以 resetId 幂等地终止当前控制房间批次，
    /// 让所有参与者收到同一个失效边界。它不等待客户端回执，也不把 SignalR 在线
    /// 当成执行成功；目标助手随后仍需执行本地 takeover/epoch 清理。
    /// </summary>
    public Task<CoordinatedBatchResetResult> ResetCoordinatedBatchAsync(
        GatewayHandlerContext ctx, string resetId, IReadOnlyList<string> requestedTargets,
        int? expectedGeneration = null, string? expectedBatchId = null, bool onlineAfterReset = false) =>
        ResetCoordinatedBatchCoreAsync(ctx, resetId, requestedTargets, expectedGeneration, expectedBatchId, onlineAfterReset, null);

    private async Task<CoordinatedBatchResetResult> ResetCoordinatedBatchCoreAsync(
        GatewayHandlerContext ctx, string resetId, IReadOnlyList<string> requestedTargets,
        int? expectedGeneration, string? expectedBatchId, bool onlineAfterReset, MemberCardResetGrant? memberCardGrant)
    {
        if (string.IsNullOrWhiteSpace(resetId) || resetId.Length > 128)
            throw new InvalidOperationException("reset_id");

        var requested = requestedTargets?.Where(static uid => !string.IsNullOrWhiteSpace(uid))
            .Distinct(StringComparer.Ordinal).ToArray() ?? [];
        CoordinatedBatchSnapshot? snapshot = null;
        CoordinatedBatchState? resetBatch = null;
        IReadOnlyList<string> participants = [];
        var wasActive = false;
        var stale = false;
        string group;
        CoordinatedBatchResetResult result;
        IReadOnlyList<string> targetUids;
        lock (_batchGate)
        {
            group = _roomManager.GetControlRoomGroupOrRemote(ctx.ConnectionId)
                ?? throw new InvalidOperationException("batch_control_room_required");
            var resetKey = group + "\0" + resetId;
            if (resetId.StartsWith("reset_cleanup_", StringComparison.Ordinal))
                return AuthorizeCleanupRepair(group, ctx.ConnectionId, resetId, requested, expectedGeneration, expectedBatchId);
            if (_processedResetResults.TryGetValue(resetKey, out var processed))
                return processed;
            _controlBatches.TryGetValue(group, out var state);
            var purchaseRoom = IsPurchaseRoom(group);
            var potRoom = IsPotRoom(group);
            if (potRoom && CurrentPot(group[5..])?.Stops.Contains("reset:" + resetId) == true)
                return new() { ResetId = resetId, Reason = "stale_reset" };
            // 全房复位按当前执行端授权。旧批次名单只决定哪些人还要确认该批次的清理。
            var players = _roomManager.GetControlRoomPlayers(group);
            targetUids = requested.Contains("*", StringComparer.Ordinal)
                ? (purchaseRoom || potRoom ? _controlRoomAuth.GetPurchaseRoom(group[5..]).Uids
                    : players.Where(p => p.Online).Select(p => p.PlayerUid).Concat(state?.ParticipantUids ?? [])
                        .Concat(_roomManager.RecoverablePendingUids(group))
                        .Where(static uid => !string.IsNullOrWhiteSpace(uid)).Distinct(StringComparer.Ordinal).ToArray())
                : requested;
            // Bind the physical barrier to executors that can actually receive this
            // reset. An offline target is not silently considered physically reset.
            var cleanupExecutors = memberCardGrant is { } card
                ? card.Executors.ToDictionary(pair => pair.Key, pair => pair.Value.InstanceId, StringComparer.Ordinal)
                : players.Where(p => p.Online && targetUids.Contains(p.PlayerUid, StringComparer.Ordinal))
                    .GroupBy(p => p.PlayerUid, StringComparer.Ordinal)
                    .Where(players => players.Count() == 1)
                    .ToDictionary(players => players.Key, players => players.First().ClientInstanceId, StringComparer.Ordinal);
            // Resetting an unrelated executor (or an empty selection) must not abort,
            // disarm or acquire cleanup ownership over the room's current batch.
            // 团购可能仍有历史普通联机批次。只有实际尚未结清的普通占用需要原批次授权，不能在重置时重建已清理的屏障。
            if (state is not null && (purchaseRoom || potRoom ? targetUids.Any(state.HasUnsettledParticipant)
                : state.ParticipantUids.Intersect(targetUids, StringComparer.Ordinal).Any()))
            {
                resetBatch = state;
                participants = state.ParticipantUids;
                snapshot = state.Snapshot();
                stale = string.IsNullOrWhiteSpace(expectedBatchId)
                    || expectedGeneration.HasValue && expectedGeneration.Value != state.Generation
                    || !string.Equals(expectedBatchId, state.BatchId, StringComparison.Ordinal);
                if (!stale)
                {
                    wasActive = !state.IsTerminal;
                    state.BeginResetCleanup(resetId, targetUids, cleanupExecutors.Keys);
                    snapshot = state.Snapshot();
                }
            }

            // A replaced assistant may not continue an old batch. An explicit new reset
            // can authorize its unique, currently connected executor to attest physical
            // cleanup, without changing the old batch's execution identity or tokens.
            // Even an independent reset needs a trusted fence for a local orphan batch.
            // Later Begin allocations use the same monotonic source and remain newer.
            var resetGeneration = snapshot?.Generation ?? Interlocked.Increment(ref _nextBatchGeneration);
            if (resetGeneration <= 0) throw new InvalidOperationException("batch_generation_exhausted");
            result = new CoordinatedBatchResetResult
            {
                ResetId = resetId,
                OnlineAfterReset = onlineAfterReset && !stale,
                Found = snapshot != null,
                BatchId = snapshot?.BatchId ?? "",
                Generation = resetGeneration,
                Phase = snapshot?.Phase ?? "none",
                Reason = stale ? "stale_reset" : snapshot?.Reason ?? "no_active_batch",
                TargetUids = targetUids,
                MissingRegistrationUids = snapshot?.MissingRegistrationUids ?? []
            };
            if (!stale)
            {
                // 同一房间仅撤销重叠成员的旧投递资格，保留其余成员和已记录的幂等回执。
                if (!purchaseRoom)
                {
                    var prefix = group + "\0";
                    foreach (var (key, executors) in _resetCleanupExecutors)
                        if (key.StartsWith(prefix, StringComparison.Ordinal))
                            foreach (var uid in targetUids) executors.Remove(uid);
                }
                _resetCleanupExecutors[resetKey] = cleanupExecutors;
            }
            RememberResetResult(resetKey, result);
            if (memberCardGrant is not null) _memberCardResetGrants[resetKey] = memberCardGrant;
            if (state is null) RevokeRestart(group, requested);
            if (stale) return result;

            // 与批次核对共用锁，不能在核对旧批次后清掉并发新一轮的就绪边沿。
            // 共享批次被任一成员重置后，整轮参与者均解除服务端就绪边沿。
            var disarmUids = wasActive && participants.Count > 0
                ? purchaseRoom || potRoom ? participants : participants.Union(targetUids, StringComparer.Ordinal).ToArray()
                : targetUids;
            if (!purchaseRoom && !potRoom)
                _roomManager.RecordRecoverableOnlineStop(group, disarmUids, _roomManager.ControlUtcNow);
            if (disarmUids.Count > 0 && (!purchaseRoom || wasActive))
                _roomManager.DisarmOnlineEvents(group, disarmUids);
            if (wasActive) _roomManager.MarkExhausted(group);
            if (purchaseRoom)
                ResetPurchaseTargets(group, result, memberCardGrant);
            if (ChuanSanBusy(group))
                ResetChuanSan(group, result, cleanupExecutors);
            if (potRoom && targetUids.Count > 0)
            {
                StopPotTargets(group, targetUids, "reset:" + resetId, preserveResetId: resetId);
                CancelHolderRequestsOnStop(group, requested.Contains("*") ? null : targetUids);
            }
        }

        if (resetBatch is not null && snapshot is not null)
            await PublishBatchSnapshotAsync(group, resetBatch, snapshot, GatewayProtocol.Events.ControlBatchState);
        await BroadcastControlRoomPlayersAsync(group, forceFull: true);

        _logger.LogInformation(
            "联机批次手动重置：group={Group}, resetId={ResetId}, found={Found}, active={Active}, targets={Targets}, missing={Missing}",
            group, resetId, result.Found, wasActive, string.Join(",", result.TargetUids),
            string.Join(",", result.MissingRegistrationUids));
        return result;
    }
}
