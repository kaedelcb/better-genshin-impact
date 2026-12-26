using System.Globalization;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;

namespace BgiCoordinatorServer.Services;

/// <summary>
/// 同步点+战斗+心跳族（自 CoordinatorHub 逐字搬迁：ReportArrival/ReportArrivalWithExpectedCount/
/// WaitForAllPlayers/ReportFightDone/ReportFightParticipant/Heartbeat/HeartbeatWithProgress，
/// 及 CollectSatisfiedSyncsLocked/ShouldBroadcastAllArrived(实例+static)/AllOnlineMembersReportedStatic/
/// AllNormalOnlineMembersReported/IsCollectiveStuckLocked/ArrivalSnapshotEquals/
/// EvaluateCollectiveStuckPiggybackAsync/EvaluateCollectiveStuckTimerCallbackAsync 私有辅助）。
/// 仅做 ctx 参数化与双发改造，业务逻辑不变。
/// 集体卡死 Timer 回调由 Hub 实例改为本服务方法（singleton，与原捕获 transient Hub 实例语义等价：
/// 原 Hub 被 Timer rooting，行为一致）。
/// MemberStatusChanged/ReportMemberProgress 已于 F6 迁入 RoomOperations.Anomaly.cs，
/// OnDisconnectedAsync 已于 F9 迁入 RoomOperations.Disconnect.cs，
/// 全部调用方与本文件辅助同属一个 partial 类，直接调用（不再经 _ops）。
/// </summary>
public sealed partial class RoomOperations
{
    // World transitions wait for the physical party, including players excluded from route coordination.
    private async Task<bool> TryReportStandbyRoundEndAsync(GatewayHandlerContext ctx, Room room, string syncId)
    {
        const string prefix = "round_end_";
        if (!syncId.StartsWith(prefix, StringComparison.Ordinal)
            || (syncId != "round_end_-1" && !int.TryParse(syncId.AsSpan(prefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out _))) return false;

        bool replay, release;
        lock (room)
        {
            if (room.HostWorld is not { } state || room.HostConfig is not { MultiWorldEnabled: true }) return false;
            var allowed = syncId == "round_end_-1"
                ? state.Snapshot.Phase == "ready" && room.CurrentWorldRound <= 1
                : syncId == $"round_end_{Math.Max(1, room.CurrentWorldRound) - 1}" && state.Snapshot.Phase is "completed" or "noRoutes";
            if (!room.IsStarted || !allowed
                || !_roomManager.CanUseHostWorldRoomLocked(room, ctx.ConnectionId)
                || room.Players.SingleOrDefault(p => p.ConnectionId == ctx.ConnectionId) is not { } member) return true;

            replay = room.BroadcastedSyncIds.Contains(syncId);
            release = !replay && state.RecordRoundEnd(syncId, member.PlayerUid);
            if (release) room.BroadcastedSyncIds.Add(syncId);
        }

        if (replay)
            await _broadcaster.SendToCallerAsync(ctx, "AllArrived", new { syncPointId = syncId },
                new object?[] { syncId }, roomCode: room.Code);
        else if (release)
            await _broadcaster.BroadcastGroupAsync(room.Code, "AllArrived", new { syncPointId = syncId }, syncId);
        return true;
    }

    /// <summary>上报到达集合点，全员到达时广播 AllArrived</summary>
    public async Task ReportArrivalAsync(GatewayHandlerContext ctx, string syncPointId)
    {
        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (room == null || roomCode == null) return;
        if (await TryReportStandbyRoundEndAsync(ctx, room, syncPointId)) return;
        if (await TryReportPositionRendezvousArrivalAsync(ctx, room, roomCode, syncPointId, -1)) return;
        lock (room)
            if (!room.AllowsRouteReport(ctx.ConnectionId)) return;
        ObservePhase(room, roomCode, "sync.reportArrival");

        if (await TrySendBarrierFailureAsync(ctx, room, roomCode, syncPointId)) return;

        _roomManager.UpdateHeartbeat(ctx.ConnectionId);
        var allArrived = _roomManager.RecordArrival(roomCode, syncPointId, ctx.ConnectionId, 0);

        if (allArrived)
        {
            _logger.LogInformation("房间 {Code} 同步点 {SyncId} 全员到达", roomCode, syncPointId);
            await _broadcaster.BroadcastGroupAsync(roomCode, "AllArrived", new { syncPointId }, syncPointId);
            lock (room)
            {
                room.BroadcastedSyncIds.Add(syncPointId);
                ResetConsecutiveCollectiveSkipCount(room, "normal-arrival-all-arrived");
            }
        }

        // === 集体卡死监测 piggyback（multiplayer-mutual-wait-collective-skip §8.4 改动 1）===
        if (room != null)
        {
            await EvaluateCollectiveStuckPiggybackAsync(room, roomCode);
        }
    }

    /// <summary>
    /// 上报到达集合点（带预期人数），指定人数到达时广播 AllArrived
    /// </summary>
    /// <param name="syncPointId">同步点ID</param>
    /// <param name="expectedCount">预期到达人数，0表示使用房间总人数</param>
    public async Task ReportArrivalWithExpectedCountAsync(GatewayHandlerContext ctx, string syncPointId, int expectedCount)
    {
        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (room == null || roomCode == null) return;
        if (await TryReportStandbyRoundEndAsync(ctx, room, syncPointId)) return;
        if (await TryReportPositionRendezvousArrivalAsync(ctx, room, roomCode, syncPointId, -1)) return;
        lock (room)
            if (!room.AllowsRouteReport(ctx.ConnectionId)) return;
        ObservePhase(room, roomCode, "sync.reportArrival");

        if (await TrySendBarrierFailureAsync(ctx, room, roomCode, syncPointId)) return;

        _roomManager.UpdateHeartbeat(ctx.ConnectionId);
        var allArrived = _roomManager.RecordArrival(roomCode, syncPointId, ctx.ConnectionId, expectedCount);

        if (allArrived)
        {
            _logger.LogInformation("房间 {Code} 同步点 {SyncId} 到达人数达到预期 {Expected}，触发 AllArrived",
                roomCode, syncPointId, expectedCount);
            await _broadcaster.BroadcastGroupAsync(roomCode, "AllArrived", new { syncPointId }, syncPointId);
            lock (room)
            {
                room.BroadcastedSyncIds.Add(syncPointId);
                ResetConsecutiveCollectiveSkipCount(room, "normal-arrival-expected-count-all-arrived");
            }
        }

        // === 集体卡死监测 piggyback（multiplayer-mutual-wait-collective-skip §8.4 改动 1）===
        if (room != null)
        {
            await EvaluateCollectiveStuckPiggybackAsync(room, roomCode);
        }
    }

    /// <summary>
    /// 记录轮末神像门禁失败并广播给全房间。失败状态先写入 Room，再发送事件，
    /// 这样事件早于某个成员订阅时，后续到达上报仍会收到同一失败结果，不会被人数判定放行。
    /// </summary>
    public async Task ReportBarrierFailureAsync(GatewayHandlerContext ctx, string syncPointId, string reason)
    {
        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (room == null || roomCode == null || string.IsNullOrWhiteSpace(syncPointId)) return;
        if (!syncPointId.StartsWith("round_rerun_statue_", StringComparison.Ordinal)) return;

        _roomManager.UpdateHeartbeat(ctx.ConnectionId);
        var safeReason = string.IsNullOrWhiteSpace(reason) ? "七天神像门禁失败" : reason.Trim();
        if (safeReason.Length > 256) safeReason = safeReason[..256];

        bool first;
        lock (room)
        {
            if (!room.AllowsRouteReport(ctx.ConnectionId)) return;
            first = !room.BarrierFailures.ContainsKey(syncPointId);
            if (first) room.BarrierFailures[syncPointId] = safeReason;
        }

        if (!first) return;

        _logger.LogWarning("房间 {Code} 轮末神像门禁失败: {SyncId}, 原因={Reason}, 报告连接={ConnectionId}",
            roomCode, syncPointId, safeReason, ctx.ConnectionId);
        await _broadcaster.BroadcastGroupAsync(
            roomCode,
            "SyncBarrierFailed",
            new { syncPointId, reason = safeReason },
            syncPointId,
            safeReason);
    }

    private async Task<bool> TrySendBarrierFailureAsync(
        GatewayHandlerContext ctx, Room room, string roomCode, string syncPointId)
    {
        string? reason;
        lock (room)
            room.BarrierFailures.TryGetValue(syncPointId, out reason);

        if (reason == null) return false;

        await _broadcaster.SendToCallerAsync(
            ctx,
            "SyncBarrierFailed",
            new { syncPointId, reason },
            new object?[] { syncPointId, reason },
            roomCode: roomCode);
        _logger.LogInformation("房间 {Code} 向迟到门禁调用方补发失败: {SyncId}", roomCode, syncPointId);
        return true;
    }

    /// <summary>
    /// 等待所有玩家到达指定同步点（非阻塞模式：记录到达 → 检查条件 → 广播 → 立即返回）
    /// 客户端通过本地 TCS + AllArrived 事件等待，服务端不阻塞 SignalR 连接。
    ///
    /// 判定规则（基于全局进度值）：
    ///   对每个异常玩家 P：
    ///     P.TargetProgress == syncProgress → P 正要去 X → 等他
    ///     P.TargetProgress != syncProgress → P 跳过了 X 或不会到 X → 不等他
    ///   对每个正常玩家 P（multiplayer-sync-skip-by-progress §2.1）：
    ///     P.CurrentProgress > syncProgress → P 已穿过此同步点 → 不等他
    ///     否则 → 等他
    ///
    /// 进度更新后回头重评估（multiplayer-sync-skip-by-progress §2.3）：
    ///   syncProgress >= 0 时 caller.CurrentProgress 被刷新，房间内其他历史 ArrivalSets
    ///   可能因 caller 被新豁免逻辑剔除而满足放行条件，需用 CollectSatisfiedSyncsLocked
    ///   全量评估后批量广播 AllArrived。
    /// </summary>
    public async Task WaitForAllPlayersAsync(GatewayHandlerContext ctx, string syncId, long syncProgress = -1)
    {
        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (room == null || roomCode == null) return;
        if (await TryReportStandbyRoundEndAsync(ctx, room, syncId)) return;
        if (await TryReportPositionRendezvousArrivalAsync(ctx, room, roomCode, syncId, syncProgress)) return;
        lock (room)
            if (!room.AllowsRouteReport(ctx.ConnectionId)) return;
        ObservePhase(room, roomCode, "sync.waitForAllPlayers");

        _logger.LogDebug("[WaitForAllPlayers] 房间={RoomCode}, 同步点={SyncId}, 进度={Progress}, 连接={ConnId}",
            roomCode, syncId, syncProgress, ctx.ConnectionId);

        // 更新当前玩家的进度 + 记录该同步点的全局进度快照
        if (syncProgress >= 0)
        {
            lock (room)
            {
                var caller = room.RouteExecutors.FirstOrDefault(p => p.ConnectionId == ctx.ConnectionId);
                if (caller != null)
                {
                    caller.CurrentProgress = syncProgress;
                    caller.FightingAtSync = false;
                    // route-anchor 阶段 5：到达同步点属于"真实推进"，刷新锚点侧有效活动时间
                    // （不改变锚点成员状态：状态只由完成/就绪/战斗/复苏等语义事件决定）
                    ObserveRouteAnchorActivityLocked(room, caller.PlayerUid, null, DateTime.UtcNow);
                }
                // collective-stuck-orphan-arrivalset fix：存该 syncId 的真实全局进度，
                // 供放行/卡死判定使用，避免孤儿集合被成员归约 sp 卡死（见 Room.ArrivalSetProgress 注释）
                room.ArrivalSetProgress[syncId] = syncProgress;
            }
        }

        // 记录当前连接已到达
        _roomManager.RecordArrival(roomCode, syncId, ctx.ConnectionId, 0);

        // === 到达同步点时自动清理异常状态（multiplayer-mutual-wait-collective-skip fix）===
        // 条件与 WillBroadcastHere 的清理逻辑完全对称：
        //   异常玩家 + TargetProgress > 0 + syncProgress >= 0 + TargetProgress <= syncProgress
        // 这样即使 CollectiveSkip 标记了异常，玩家到达目标同步点后也能自动恢复正常，
        // 不会因为 IsAbnormal 残留而导致后续同步点判定异常（requiredPlayers 为空 → 不广播）。
        // 只清理调用方自己（caller），不清理其他玩家（比 WillBroadcastHere 更保守）。
        lock (room)
        {
            var caller = room.RouteExecutors.FirstOrDefault(p => p.ConnectionId == ctx.ConnectionId);
            if (caller != null && caller.IsAbnormal && caller.TargetProgress > 0 && syncProgress >= 0 && caller.TargetProgress <= syncProgress)
            {
                _logger.LogInformation("[WaitForAllPlayers] 异常玩家 {Uid} 到达同步点 {SyncId}（progress={SP}），清除异常状态（Target={T}）",
                    caller.PlayerUid, syncId, syncProgress, caller.TargetProgress);
                caller.IsAbnormal = false;
                caller.TargetProgress = -1;
            }
        }

        // fastsync-claim-short-circuit-premature-release-fix（OQ-1=a）：
        // 若该 syncId 本轮已广播过 AllArrived（说明已全员放行、ArrivalSet 已清空），
        // 则对晚到的本调用方单独补发 AllArrived 解锁——它错过了 Clients.Group 广播，
        // 删短路后会订阅一个不会再触发的事件而死等到 120s（bugfix.md 组合 7）。
        bool alreadyBroadcasted;
        bool releaseLaggingCaller;
        lock (room)
        {
            alreadyBroadcasted = room.BroadcastedSyncIds.Contains(syncId);

            // falling-behind-fix 方案 B：判定 caller 是否为孤立落后者。
            // 取除 caller 外、所有在线（心跳<2min）正常玩家的 CurrentProgress；
            // 若 syncProgress 严格小于它们全部，则 caller 落后于所有人、其它人不会再以此 syncId 到达。
            // 异常玩家（IsAbnormal）不纳入比较，保持其分支现状不受影响。
            var others = room.RouteExecutors
                .Where(p => p.ConnectionId != ctx.ConnectionId
                            && !p.IsAbnormal
                            && (room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2)))
                .Select(p => p.CurrentProgress)
                .ToList();
            releaseLaggingCaller = !room.BlocksRegularRoomAdvance
                && LaggingMemberReleaseDecisions.ShouldReleaseLaggingCaller(syncProgress, others);
        }
        if (SyncReplayDecisions.ShouldReplayAllArrived(alreadyBroadcasted))
        {
            _logger.LogInformation("[WaitForAllPlayers] 该同步点本轮已放行，补发 AllArrived 给晚到调用方: 房间={RoomCode}, 同步点={SyncId}, 连接={ConnId}",
                roomCode, syncId, ctx.ConnectionId);
            await _broadcaster.SendToCallerAsync(ctx, "AllArrived", new { syncPointId = syncId },
                new object?[] { syncId }, roomCode: roomCode);
            // collective-stuck-orphan-arrivalset fix：补发即放行，清掉刚才 RecordArrival 写入的到达记录，
            // 避免在已广播过的 syncId 上留下孤儿集合（该点本轮不会再全量广播，残留永不消）
            _roomManager.RemoveArrival(roomCode, syncId, ctx.ConnectionId);
            // 补发后仍继续走全量重评估（幂等：不改 BroadcastedSyncIds 状态），
            // 保证其他历史 syncId 的放行不被跳过。
        }
        else if (releaseLaggingCaller)
        {
            // 孤立落后者补发（方案 B）：该 syncId 未被全员广播过（alreadyBroadcasted=false），
            // 但 caller 已严格落后所有其他在线玩家，它们不会再以此 syncId 到达 → ArrivalSet 永不齐。
            // 直接对 caller 补发 AllArrived（等价"你落后了，别等了，放你走"），避免死等满 120s。
            // 严格小于(<)防误放：进度相等的正常碰头玩家不会触发本分支（ShouldReleaseLaggingCaller 返回 false）。
            // 仅对 caller 补发，不改 BroadcastedSyncIds、不动其他玩家。
            // collective-stuck-orphan-arrivalset fix：补发后清掉 caller 的到达记录——
            // 集合内只剩 caller 一人且其他玩家不会再到达，残留即孤儿，会虚增集体卡死判定的 C1 计数。
            _logger.LogInformation("[WaitForAllPlayers] caller 为孤立落后者，补发 AllArrived 放行: 房间={RoomCode}, 同步点={SyncId}, 进度={Progress}, 连接={ConnId}",
                roomCode, syncId, syncProgress, ctx.ConnectionId);
            await _broadcaster.SendToCallerAsync(ctx, "AllArrived", new { syncPointId = syncId },
                new object?[] { syncId }, roomCode: roomCode);
            _roomManager.RemoveArrival(roomCode, syncId, ctx.ConnectionId);
        }

        // 全量重评估：当前 syncId 与所有历史 ArrivalSets 一并判定
        List<(string syncId, long progress)> satisfiedSyncs;
        lock (room)
        {
            satisfiedSyncs = CollectSatisfiedSyncsLocked(room);
        }

        bool willBroadcastHere = satisfiedSyncs.Any(t => t.syncId == syncId);

        // 在 lock 外逐个广播 + 清 ArrivalSet
        foreach (var (sid, sp) in satisfiedSyncs)
        {
            _logger.LogInformation("[WaitForAllPlayers] 满足放行条件，广播 AllArrived: 房间={RoomCode}, 同步点={SyncId}, 进度={Progress}",
                roomCode, sid, sp);
            await _broadcaster.BroadcastGroupAsync(roomCode, "AllArrived", new { syncPointId = sid }, sid);
            _roomManager.ClearArrivalSet(roomCode, sid);
            lock (room)
            {
                room.BroadcastedSyncIds.Add(sid);
                ResetConsecutiveCollectiveSkipCount(room, "normal-sync-all-arrived");
            }
        }

        // 保留：caller 是异常玩家、刚汇合到 syncProgress 的"恢复"清理（与现状一致）
        // 仅在当前 syncId 触发广播时执行（与改动前条件一致）
        if (willBroadcastHere)
        {
            // 汇合后清理异常状态：所有 TargetProgress ≤ syncProgress 的异常玩家恢复正常
            lock (room)
            {
                foreach (var p in room.RouteExecutors)
                {
                    if (p.IsAbnormal && p.TargetProgress > 0 && syncProgress >= 0 && p.TargetProgress <= syncProgress)
                    {
                        _logger.LogInformation("[WaitForAllPlayers] 异常玩家 {Uid} 已汇合，清除异常状态", p.PlayerUid);
                        p.IsAbnormal = false;
                        p.TargetProgress = -1;
                    }
                }
            }

            // route_sync_done 完成后重置所有玩家的异常状态（防止跨 JSON 残留）
            if (syncId == "route_sync_done")
            {
                lock (room)
                {
                    foreach (var p in room.RouteExecutors)
                    {
                        p.IsAbnormal = false;
                        p.TargetProgress = -1;
                    }
                }
                _logger.LogDebug("[WaitForAllPlayers] route_sync_done 完成，已重置所有玩家异常状态");
            }
        }
        // 非阻塞：不满足条件时直接返回，客户端通过 AllArrived 事件等待

        // === hoeing-multiplayer-lagging-member-catchup（改动 8）：刷新 CurrentProgress 后广播玩家列表 ===
        // 使客户端 CurrentPlayerList 缓存的段级 CurrentProgress 随同步点推进刷新（落后追赶判定数据源，避免 BUG-C）。
        // lock 外 await，复用已有 PlayerListUpdated 事件，无新增协议；旧客户端忽略多余字段/推送。
        await _broadcaster.BroadcastGroupAsync(roomCode, "PlayerListUpdated", new { players = room.Players }, room.Players);

        // === 集体卡死监测 piggyback（multiplayer-mutual-wait-collective-skip §8.4 改动 1）===
        await EvaluateCollectiveStuckPiggybackAsync(room, roomCode);
    }

    /// <summary>上报战斗完成，达到配额时广播 AllFightDone。</summary>
    public async Task<bool> ReportFightDoneAsync(GatewayHandlerContext ctx, string syncPointId)
    {
        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (roomCode == null) return false;
        ObservePhase(room, roomCode, "fight.reportDone");

        _roomManager.UpdateHeartbeat(ctx.ConnectionId);
        var allDone = _roomManager.RecordFightDone(roomCode, syncPointId, ctx.ConnectionId);

        if (allDone)
        {
            _logger.LogInformation("房间 {Code} 同步点 {SyncId} 全员战斗完成", roomCode, syncPointId);
            await _broadcaster.BroadcastGroupAsync(roomCode, "AllFightDone", new { syncPointId }, syncPointId);
        }

        return allDone;
    }

    /// <summary>
    /// 查询战斗终态并在查询发现配额已满足时补发 AllFightDone。
    /// 这是广播丢失、成员晚到后的幂等恢复入口。
    /// </summary>
    public async Task<BgiCoordinatorServer.Models.FightDoneStatus> GetFightDoneStatusAsync(
        GatewayHandlerContext ctx, string syncKey)
    {
        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (roomCode == null)
            return new(false, 0, 0, 0, false);

        _roomManager.UpdateHeartbeat(ctx.ConnectionId);
        var status = _roomManager.GetFightDoneStatus(roomCode, syncKey);
        if (status.ShouldBroadcast)
        {
            _logger.LogInformation("房间 {Code} 查询发现战斗配额已满足，补发 AllFightDone syncKey={SyncId}",
                roomCode, syncKey);
            await _broadcaster.BroadcastGroupAsync(roomCode, "AllFightDone",
                new { syncPointId = syncKey }, syncKey);
        }

        return status;
    }

    /// <summary>上报战斗参与者（multiplayer-shared-fight-end-quorum-sync spec，配额分母）</summary>
    public Task ReportFightParticipantAsync(GatewayHandlerContext ctx, string syncKey)
    {
        var (_, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (roomCode == null) return Task.CompletedTask;

        _roomManager.UpdateHeartbeat(ctx.ConnectionId);
        _roomManager.RecordFightParticipant(roomCode, syncKey, ctx.ConnectionId);
        return Task.CompletedTask;
    }

    /// <summary>心跳，更新 LastHeartbeat</summary>
    public Task HeartbeatAsync(GatewayHandlerContext ctx)
    {
        _roomManager.UpdateHeartbeat(ctx.ConnectionId);
        return Task.CompletedTask;
    }

    /// <summary>带路线进度信息的心跳（需求 6）</summary>
    public Task HeartbeatWithProgressAsync(GatewayHandlerContext ctx, int routeIndex, DateTime routeStartTime, double routeEstimatedSeconds)
    {
        _roomManager.UpdateHeartbeatWithProgress(ctx.ConnectionId, routeIndex, routeStartTime, routeEstimatedSeconds);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 在 lock(room) 内枚举 room.ArrivalSets，收集所有满足 ShouldBroadcastAllArrived=true 的 (syncId, syncProgress) 对。
    /// syncProgress 推断规则（与 MemberStatusChanged 现有推断保持一致）：
    ///   syncId == "route_sync_done" → -1（全局同步点，按"等所有"处理）
    ///   其他 → 优先取 ArrivalSetProgress 存储的真实全局进度；未收录时回退为
    ///          已到达玩家中 CurrentProgress 的最大值（>=-1）
    /// 调用方负责在 lock 外执行 SendAsync + ClearArrivalSet（避免 await 持锁）。
    /// </summary>
    internal List<(string syncId, long progress)> CollectSatisfiedSyncsLocked(Room room)
    {
        var result = new List<(string, long)>();
        foreach (var kvp in room.ArrivalSets)
        {
            var sid = kvp.Key;
            if (room.ActiveCollectiveSkip?.PositionRendezvousSyncId == sid) continue;
            var arrivals = kvp.Value;
            long sp = -1;
            if (sid != "route_sync_done")
            {
                // collective-stuck-orphan-arrivalset fix：优先用存储的真实进度
                if (!room.ArrivalSetProgress.TryGetValue(sid, out sp))
                {
                    sp = room.RouteExecutors
                        .Where(p => arrivals.Contains(p.ConnectionId))
                        .Select(p => p.CurrentProgress)
                        .DefaultIfEmpty(-1)
                        .Max();
                }
            }
            if (ShouldBroadcastAllArrived(room, sid, arrivals, sp))
            {
                result.Add((sid, sp));
            }
        }
        return result;
    }

    /// <summary>
    /// 判定同步点 X 是否应该广播 AllArrived。
    /// 必须在 lock(room) 内调用。
    ///
    /// 规则：
    ///   X.Progress = syncProgress（当前同步点的全局进度值）
    ///   对每个异常玩家 P：
    ///     P.TargetProgress > syncProgress → P 会到 X → 计入等待
    ///     P.TargetProgress ≤ syncProgress → P 跳过了 X → 不计入
    ///   所有计入的玩家都到达 → 放行
    /// </summary>
    internal bool ShouldBroadcastAllArrived(Room room, string syncId, HashSet<string> arrivals, long syncProgress)
    {
        if (!room.HasActiveRouteExecution || room.BlocksRegularRoomAdvance) return false;
        var onlinePlayers = room.RouteExecutors
            .Where(p => (room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2)))
            .ToList();

        _logger.LogInformation("[ShouldBroadcast] syncId={SyncId}, syncProgress={SP}, 在线玩家数={Online}, ArrivalSet={Arrivals}",
            syncId, syncProgress, onlinePlayers.Count, string.Join(",", arrivals));

        if (onlinePlayers.Count == 0)
        {
            _logger.LogInformation("[ShouldBroadcast] 无在线玩家，不广播");
            return false;
        }

        foreach (var p in onlinePlayers)
        {
            _logger.LogInformation("[ShouldBroadcast]   玩家={Uid}, ConnId={CID}, IsAbnormal={Abn}, Target={T}, Current={C}, Arrived={Arr}",
                p.PlayerUid, p.ConnectionId, p.IsAbnormal, p.TargetProgress, p.CurrentProgress, arrivals.Contains(p.ConnectionId));
        }

        // 落后者豁免诊断（falling-behind-fix / 方案 A）：
        // 若 caller 的 syncProgress 严格小于所有其他在线正常玩家的 CurrentProgress，
        // 则它是孤立落后者——这些已走过此点的玩家会被下方现状豁免 CurrentProgress>syncProgress 天然剔除，
        // requiredPlayers 仅剩已到达者 → 立即放行。此处仅记录诊断谓词，不改变 requiredPlayers 集合（零行为变更）。
        // 真正解锁孤立落后者死等的是 WaitForAllPlayers 的方案 B 补发分支。
        bool releaseLaggingCaller = LaggingMemberReleaseDecisions.ShouldReleaseLaggingCaller(
            syncProgress,
            onlinePlayers.Where(p => !p.IsAbnormal && p.CurrentProgress > syncProgress)
                         .Select(p => p.CurrentProgress).ToList());

        // 计算需要等待的玩家
        // 异常玩家分支：保持原逻辑（syncProgress<0 必须等；TargetProgress==syncProgress 必须等；否则豁免）
        // 正常玩家分支（multiplayer-sync-skip-by-progress §2.1 / §2.2）：
        //   syncProgress<0       → 必须等（兼容旧客户端 / route_sync_done）
        //   CurrentProgress > SP → 已穿过此同步点，豁免不阻塞广播
        //   否则                 → 在此同步点或更早，必须等
        var requiredPlayers = onlinePlayers.Where(p => RequiredAtSync(p, syncProgress)).ToList();

        _logger.LogInformation("[ShouldBroadcast] 需要等待的玩家: {List}",
            string.Join(",", requiredPlayers.Select(p => $"{p.PlayerUid}(Abn={p.IsAbnormal},T={p.TargetProgress},C={p.CurrentProgress})")));
        _logger.LogInformation("[ShouldBroadcast] releaseLaggingCaller={Release}（孤立落后者豁免谓词）", releaseLaggingCaller);

        if (requiredPlayers.Count == 0)
        {
            _logger.LogInformation("[ShouldBroadcast] 无需要等待的玩家，全部放行");
            return true;
        }

        var allArrived = requiredPlayers.All(p => arrivals.Contains(p.ConnectionId));
        _logger.LogInformation("[ShouldBroadcast] 全部到达？{Result}", allArrived);
        return allArrived;
    }

    private static bool RequiredAtSync(PlayerInfo player, long progress) => progress < 0
        || (player.IsAbnormal ? player.TargetProgress == progress : player.CurrentProgress <= progress);

    // 只查询当前集合点仍需等待的成员，不改到达集合，也不授予放行。
    internal (bool Fighting, bool Recovering) ReadSyncBlockers(GatewayHandlerContext ctx, string syncId, long progress, string revision)
    {
        var (room, _) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (room == null || string.IsNullOrEmpty(revision)) return default;
        lock (room)
        {
            if (room.HostConfig?.RoomSettingsRevision != revision || !room.HasActiveRouteExecution || room.BlocksRecoverySensitiveAdvance
                || !room.HasExecutorConnection(ctx.ConnectionId) || room.BroadcastedSyncIds.Contains(syncId)
                || !room.ArrivalSets.TryGetValue(syncId, out var arrivals) || !arrivals.Contains(ctx.ConnectionId)
                || room.ArrivalSetProgress.GetValueOrDefault(syncId, -1) != progress) return default;
            var blocked = room.RouteExecutors.Where(p => !arrivals.Contains(p.ConnectionId) && RequiredAtSync(p, progress)
                && (room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2))).ToArray();
            return (blocked.Any(p => p.FightingAtSync && !p.IsAbnormal), blocked.Any(p => p.RecoveringAtSync && p.IsAbnormal));
        }
    }

    /// <summary>
    /// 静态版本（兼容旧调用），无日志
    /// </summary>
    private static bool ShouldBroadcastAllArrived(Room room, HashSet<string> arrivals, long syncProgress)
    {
        if (!room.HasActiveRouteExecution || room.BlocksRegularRoomAdvance) return false;
        var onlinePlayers = room.RouteExecutors
            .Where(p => room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2))
            .ToList();

        if (onlinePlayers.Count == 0) return false;

        // 与实例 overload 对称（multiplayer-sync-skip-by-progress §2.1 / §2.2）
        var requiredPlayers = onlinePlayers.Where(p => RequiredAtSync(p, syncProgress)).ToList();

        if (requiredPlayers.Count == 0) return true;

        return requiredPlayers.All(p => arrivals.Contains(p.ConnectionId));
    }

    /// <summary>
    /// 静态版本的 AllOnlineMembersReported，用于 OnDisconnectedAsync 中的重新评估。
    /// 必须在 lock(room) 内调用。排除宽限期中的成员（断线的人不应阻塞同步点）。
    /// </summary>
    private static bool AllOnlineMembersReportedStatic(Room room, HashSet<string> reported)
    {
        if (!room.HasActiveRouteExecution || room.BlocksRegularRoomAdvance) return false;
        var onlinePlayers = room.RouteExecutors
            .Where(p => (room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2)))
            .Where(p => room.HostWorld != null || !room.GracePendingMembers.ContainsKey(p.ConnectionId))
            .ToList();

        if (onlinePlayers.Count == 0) return false;

        return onlinePlayers.All(p => reported.Contains(p.ConnectionId));
    }

    /// <summary>
    /// 检查所有正常（非异常）在线玩家是否都已到达。
    /// 用于异常玩家上报后的重新评估。必须在 lock(room) 内调用。
    /// </summary>
    private static bool AllNormalOnlineMembersReported(Room room, HashSet<string> reported)
    {
        var normalOnlinePlayers = room.RouteExecutors
            .Where(p => !p.IsAbnormal)
            .Where(p => (room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2)))
            .ToList();

        if (normalOnlinePlayers.Count == 0) return false;

        return normalOnlinePlayers.All(p => reported.Contains(p.ConnectionId));
    }

    // =========================================================================
    // 集体卡死监测（multiplayer-mutual-wait-collective-skip spec）
    // OQ-1 B / OQ-2 C / OQ-3 A=0.5 / OQ-4 C / OQ-5 A / OQ-6 A / OQ-7 A / OQ-8 B+C
    //
    // 触发链路：
    //   piggyback 评估（在 5 处 Hub 入口末尾）→ 快照变化时刷新 + 重建 Timer
    //   → Timer 到期回调 EvaluateCollectiveStuckTimerCallbackAsync
    //   → lock 内双重检查 IsCollectiveStuckLocked → 决策 + 主动写 IsAbnormal
    //   → lock 外按顺序广播 AllArrived 们 + RequestSkipToProgress
    // =========================================================================

    /// <summary>
    /// 必须在 lock(room) 内调用：判定房间是否处于"集体卡死"状态。
    /// C1 阈值：totalWaiters ≥ ⌈online * MutualWaitMinWaitersRatio⌉
    /// C2 互锁：所有 ArrivalSet 都不满足 ShouldBroadcastAllArrived
    /// C3 稳定：(Now - ObservationStartTime) ≥ MutualWaitStableSeconds
    /// 详见 design.md §4.1 / Property 1。
    /// </summary>
    private bool IsCollectiveStuckLocked(Room room)
    {
        if (!room.HasActiveRouteExecution || room.BlocksRecoverySensitiveAdvance
            || room.ActiveCollectiveSkip?.PositionRendezvousSyncId != null) return false;
        if (room.RerunExecution?.BlocksLegacyAdvancement == true) return false;
        if (room.HostConfig?.EnableMutualWaitCollectiveSkip != true) return false;
        // route-anchor 激活时由路线边界锚点统一推进路线，旧集体跳段不再介入卡死判定（阶段 6 隔离）
        if (room.HostConfig?.EnableRouteAnchor == true) return false;

        var ratio = Math.Clamp(room.HostConfig.MutualWaitMinWaitersRatio, 0.01, 1.0);
        var stableSeconds = Math.Max(5, room.HostConfig.MutualWaitStableSeconds);

        var onlinePlayers = room.RouteExecutors
            .Where(p => (room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2)))
            .ToList();
        if (onlinePlayers.Count == 0) return false;

        int totalWaiters = room.ArrivalSets.Values.Sum(s => s.Count);
        int threshold = (int)Math.Ceiling(onlinePlayers.Count * ratio);
        if (totalWaiters < threshold) return false;

        // C2: 所有 ArrivalSet 当前都不满足放行
        if (room.ArrivalSets.Count == 0) return false;
        foreach (var kv in room.ArrivalSets)
        {
            var sid = kv.Key;
            long sp = -1;
            if (sid != "route_sync_done")
            {
                // collective-stuck-orphan-arrivalset fix：优先用存储的真实进度，
                // 孤儿集合（成员已走过此点）因此可被"CurrentProgress>sp 已穿过豁免"满足，不再误判卡死
                if (!room.ArrivalSetProgress.TryGetValue(sid, out sp))
                {
                    sp = onlinePlayers
                        .Where(p => kv.Value.Contains(p.ConnectionId))
                        .Select(p => p.CurrentProgress)
                        .DefaultIfEmpty(-1)
                        .Max();
                }
            }
            // 复用静态版本：无日志噪声、性能更优
            if (ShouldBroadcastAllArrived(room, kv.Value, sp)) return false;
        }

        // C3: 状态稳定 ≥ MutualWaitStableSeconds
        if (room.LastArrivalSetsSnapshot == null) return false;
        if ((DateTime.UtcNow - room.ObservationStartTime).TotalSeconds < stableSeconds) return false;

        return true;
    }

    /// <summary>
    /// 比较两个 ArrivalSets 快照内容是否相等（深比较）。
    /// </summary>
    private static bool ArrivalSnapshotEquals(
        Dictionary<string, HashSet<string>>? a,
        Dictionary<string, HashSet<string>> b)
    {
        if (a == null) return false;
        if (a.Count != b.Count) return false;
        foreach (var kv in b)
        {
            if (!a.TryGetValue(kv.Key, out var aSet)) return false;
            if (!aSet.SetEquals(kv.Value)) return false;
        }
        return true;
    }

    /// <summary>
    /// 在 Hub 方法末尾 piggyback 调用：评估房间是否进入"集体卡死症状"，
    /// 必要时刷新 LastArrivalSetsSnapshot / ObservationStartTime / CollectiveSkipTimer。
    /// 实际触发协同跳段的决策由 Timer 到期后调用 EvaluateCollectiveStuckTimerCallbackAsync 完成（OQ-2 C 双层判定）。
    /// 注意：本方法 await 任何调用必须在 lock 外（design §8.4 改动 2）。
    /// </summary>
    /// <remarks>internal 而非 private：仅供测试直接驱动（验证锚点模式下的隔离行为）。</remarks>
    internal Task EvaluateCollectiveStuckPiggybackAsync(Room room, string roomCode)
    {
        if (room.HostConfig?.EnableMutualWaitCollectiveSkip != true) return Task.CompletedTask;
        // route-anchor 激活时不武装旧集体跳段的监测定时器（避免无意义定时器与两套推进）
        if (room.HostConfig?.EnableRouteAnchor == true) return Task.CompletedTask;

        var stableSeconds = Math.Max(5, room.HostConfig.MutualWaitStableSeconds);

        lock (room)
        {
            if (room.RerunExecution?.BlocksLegacyAdvancement == true) return Task.CompletedTask;
            // 计算当前快照（深拷贝，便于"内容相等"比较）
            var currentSnapshot = room.ArrivalSets.ToDictionary(
                kv => kv.Key,
                kv => new HashSet<string>(kv.Value)
            );

            bool snapshotChanged = !ArrivalSnapshotEquals(room.LastArrivalSetsSnapshot, currentSnapshot);
            if (snapshotChanged)
            {
                room.LastArrivalSetsSnapshot = currentSnapshot;
                room.ObservationStartTime = DateTime.UtcNow;
                room.CollectiveSkipTimer?.Dispose();

                // 空快照不需要 Timer
                if (currentSnapshot.Values.Sum(s => s.Count) == 0)
                {
                    room.CollectiveSkipTimer = null;
                }
                else
                {
                    room.CollectiveSkipTimer = new System.Threading.Timer(
                        _ => _ = EvaluateCollectiveStuckTimerCallbackAsync(room, roomCode),
                        null,
                        TimeSpan.FromSeconds(stableSeconds),
                        Timeout.InfiniteTimeSpan
                    );
                }
            }
            // 不变 → Timer 继续走原计时（不重置）
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// CollectiveSkipTimer 到期后的入口（OQ-2 C）。
    /// 双重检查 IsCollectiveStuckLocked（OQ-8 C），命中后做 lock 内决策 + lock 外按顺序广播（OQ-7 A）。
    /// 仅在 lock 内读写 room 字段；广播一律在 lock 外 await（H-2 高风险点：死锁预防）。
    /// </summary>
    /// <remarks>internal 而非 private：仅供测试直接、确定性地驱动跳段创建/重播决策
    /// （public 入口是 Timer 回调，测试无法在合理时间内触发）。可见性调整零行为影响。</remarks>
    internal async Task EvaluateCollectiveStuckTimerCallbackAsync(Room room, string roomCode)
    {
        long targetProgress = -1;
        List<(string syncId, long progress)> satisfiedSyncs = [];
        List<string> laggingPlayerConnIds = [];
        bool degraded = false;
        // collective-skip-applied-ack：本次要广播的跳段命令（新建活动跳段的首次广播 或 既有活动跳段的重播）。
        CollectiveSkipState? skipCommandToBroadcast = null;

        try
        {
            lock (room)
            {
                if (room.HostConfig?.EnableMutualWaitCollectiveSkip != true) return;
                // route-anchor 激活时不再新建/重播集体跳段命令（阶段 6 隔离：路线推进权归锚点）
                if (room.HostConfig?.EnableRouteAnchor == true)
                {
                    _logger.LogDebug("[CollectiveSkip] route-anchor 已激活，跳过集体跳段推进（房间={RoomCode}）", roomCode);
                    return;
                }

                // 双重检查（OQ-8 C）：再次评估 IsCollectiveStuckLocked
                if (!IsCollectiveStuckLocked(room)) return;

                // 1) 计算 targetProgress（OQ-1 B：round 到下一条路线开头）
                var maxCurrent = room.RouteExecutors
                    .Where(p => (room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2)))
                    .Select(p => p.CurrentProgress)
                    .DefaultIfEmpty(-1)
                    .Max();
                if (maxCurrent < 0) return; // 没有任何玩家上报过进度，跳过本次触发
                targetProgress = (maxCurrent / 1_000_000L + 1L) * 1_000_000L;

                // 2) 收集落后玩家（CurrentProgress < target 且未在任何 ArrivalSet）
                var allArrivedConns = new HashSet<string>(
                    room.ArrivalSets.SelectMany(kv => kv.Value)
                );
                laggingPlayerConnIds = room.RouteExecutors
                    .Where(p => (room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2)))
                    .Where(p => p.CurrentProgress < targetProgress)
                    .Where(p => !allArrivedConns.Contains(p.ConnectionId))
                    .Select(p => p.ConnectionId)
                    .ToList();

                // 3) 活动跳段裁决（collective-skip-applied-ack）：
                //    同一房间至多一个活动跳段。已有 Requested 时只对【同一 SkipId】重播（有界），
                //    绝不创建第二个 SkipId——旧实现每次触发都用最新 maxCurrent 重算 target 并广播，
                //    多个目标并存正是"各跳各的、大家走散"的结构性来源。
                //    重播上限耗尽则清除活动跳段，交回既有客户端同步超时 / 连续跳段计数降级路径
                //    （不在此新增停止触发，避免误停本可自愈的会话）。
                var activeSkip = room.ActiveCollectiveSkip;
                if (activeSkip is { Phase: CollectiveSkipPhase.Requested })
                {
                    if (activeSkip.BroadcastCount < MaxCollectiveSkipBroadcastCount)
                    {
                        activeSkip.BroadcastCount += 1;
                        skipCommandToBroadcast = activeSkip;
                        _logger.LogWarning(
                            "[CollectiveSkip] 活动跳段 {SkipId} 未收齐 Applied，重播第 {N}/{Max} 次：房间={RoomCode}, 已回报={Applied}/{Required}",
                            activeSkip.SkipId, activeSkip.BroadcastCount, MaxCollectiveSkipBroadcastCount, roomCode,
                            activeSkip.AppliedConnectionIds.Count, activeSkip.RequiredConnectionIds.Count);
                    }
                    else
                    {
                        _logger.LogError(
                            "[CollectiveSkip] 活动跳段 {SkipId} 已重播 {N} 次仍未收齐 Applied，清除活动跳段（交回既有超时/降级路径）：房间={RoomCode}, 已回报={Applied}/{Required}, 失败={Failed}",
                            activeSkip.SkipId, activeSkip.BroadcastCount, roomCode,
                            activeSkip.AppliedConnectionIds.Count, activeSkip.RequiredConnectionIds.Count,
                            activeSkip.FailedConnectionIds.Count);
                        ClearActiveCollectiveSkipLocked(room);
                    }
                }
                else
                {
                    // 3.1) 主动写 IsAbnormal=true / TargetProgress=targetProgress
                    //      （保持既有语义，且必须在 CollectSatisfiedSyncsLocked 之前——
                    //        异常玩家分支依赖 TargetProgress 判定是否需要等他）
                    foreach (var connId in laggingPlayerConnIds)
                    {
                        var p = room.RouteExecutors.FirstOrDefault(x => x.ConnectionId == connId);
                        if (p == null) continue;
                        p.IsAbnormal = true;
                        p.TargetProgress = targetProgress;
                        _logger.LogWarning("[CollectiveSkip] 服务端主动标记落后玩家：{Uid} → IsAbnormal=true, TargetProgress={T}",
                            p.PlayerUid, targetProgress);
                    }

                    // 3.2) 确有落后玩家时才创建活动跳段（无可跳者不需要 Applied 闭环）
                    if (laggingPlayerConnIds.Count > 0)
                    {
                        room.CollectiveSkipGeneration += 1;
                        skipCommandToBroadcast = new CollectiveSkipState
                        {
                            SkipId = $"{roomCode}-{room.CollectiveSkipGeneration}-{Guid.NewGuid():N}",
                            TargetProgress = targetProgress,
                            RequiredConnectionIds = new HashSet<string>(laggingPlayerConnIds, StringComparer.Ordinal),
                            CreatedAt = DateTime.UtcNow,
                            Phase = CollectiveSkipPhase.Requested,
                            BroadcastCount = 1,
                        };
                        room.ActiveCollectiveSkip = skipCommandToBroadcast;
                        _logger.LogWarning("[CollectiveSkip] 创建集体跳段 {SkipId}：房间={RoomCode}, target={Target}, 必要成员数={N}",
                            skipCommandToBroadcast.SkipId, roomCode, targetProgress, laggingPlayerConnIds.Count);
                    }
                }

                // 4) 收集 satisfiedSyncs（既有 helper 复用；须在异常标记之后）
                satisfiedSyncs = CollectSatisfiedSyncsLocked(room);

                // 5) 计数器递增 + 降级判断
                // collective-stuck-orphan-arrivalset fix：仅当本次判定确实产生了动作
                // （标记了落后玩家，或有可放行的同步点）才计入连续跳段。
                // 既无落后者也无可放行同步点的"空触发"只是症状快照残留（如孤儿 ArrivalSet），
                // 不代表真实跳段发生，若照常 +1 会把熔断计数喂满 → 误广播 CollectiveSkipDegraded 全员停止。
                // 真实死锁仍有客户端 60s 等待超时 + 连续超时上报路径兜底，不依赖此计数。
                if (laggingPlayerConnIds.Count > 0 || satisfiedSyncs.Count > 0)
                {
                    // 连续计数改为“同一房主连续触发”：房主变化时重置；同 target 重复回调不重复 +1。
                    if (!string.Equals(room.HostConnectionId, room.ConsecutiveCollectiveSkipHostConnectionId, StringComparison.Ordinal))
                    {
                        room.ConsecutiveCollectiveSkipCount = 0;
                        room.ConsecutiveCollectiveSkipHostConnectionId = room.HostConnectionId;
                        room.LastCollectiveSkipTargetProgress = -1;
                    }

                    if (room.LastCollectiveSkipTargetProgress != targetProgress)
                    {
                        room.ConsecutiveCollectiveSkipCount += 1;
                        room.LastCollectiveSkipTargetProgress = targetProgress;
                    }
                    else
                    {
                        _logger.LogInformation("[CollectiveSkip] 同 target={Target} 的集体跳段已计入连续计数，防重复 +1，房间={RoomCode}",
                            targetProgress, roomCode);
                    }
                }
                else
                {
                    _logger.LogInformation("[CollectiveSkip] 判定命中但无有效跳段动作（无落后者且无可放行同步点），不计入连续跳段计数，房间={RoomCode}", roomCode);
                }
                var maxConsec = Math.Max(1, room.HostConfig.MaxConsecutiveCollectiveSkips);
                if (room.ConsecutiveCollectiveSkipCount >= maxConsec)
                {
                    degraded = true;
                }

                // 重置监测快照（避免本次触发后立即再触发）
                room.LastArrivalSetsSnapshot = null;
                room.ObservationStartTime = default;
                room.CollectiveSkipTimer?.Dispose();
                room.CollectiveSkipTimer = null;
            }
        }
        catch (Exception ex)
        {
            // lock 内任何异常都直接吞，避免影响其他 Hub 调用；记录详细日志便于排查
            _logger.LogError(ex, "[CollectiveSkip] Timer 回调 lock 内决策失败，房间={RoomCode}", roomCode);
            return;
        }

        // === lock 外按顺序广播（OQ-7 A）===
        try
        {
            // Timer may have decided before a rerun phase committed. Recheck before emitting any legacy advancement.
            lock (room)
            {
                if (room.RerunExecution?.BlocksLegacyAdvancement == true) return;
            }

            // ① 先 satisfiedSyncs 们：让大部队第一时间被解封
            foreach (var (sid, sp) in satisfiedSyncs)
            {
                _logger.LogInformation("[CollectiveSkip] 广播 AllArrived: 房间={RoomCode}, 同步点={SyncId}, 进度={Progress}",
                    roomCode, sid, sp);
                await _broadcaster.BroadcastGroupAsync(roomCode, "AllArrived", new { syncPointId = sid }, sid);
                _roomManager.ClearArrivalSet(roomCode, sid);
                lock (room) { room.BroadcastedSyncIds.Add(sid); }   // fastsync-claim-short-circuit-premature-release-fix: 记录本轮已广播，供晚到抢报方补发
            }

            lock (room)
            {
                if (room.RerunExecution?.BlocksLegacyAdvancement == true) return;
            }

            // ② 后 RequestSkipToProgress：让落后玩家神像跳段
            //    collective-skip-applied-ack：载荷新增 skipId；旧名参数字面量保持 targetProgress（旧客户端零感知）
            if (skipCommandToBroadcast != null)
            {
                var skipCommand = skipCommandToBroadcast;
                _logger.LogWarning("[CollectiveSkip] 广播 RequestSkipToProgress: 房间={RoomCode}, skipId={SkipId}, target={Target}, 必要成员数={N}",
                    roomCode, skipCommand.SkipId, skipCommand.TargetProgress, skipCommand.RequiredConnectionIds.Count);
                await _broadcaster.BroadcastGroupAsync(roomCode, "RequestSkipToProgress",
                    new { skipId = skipCommand.SkipId, targetProgress = skipCommand.TargetProgress },
                    skipCommand.TargetProgress);

                // 武装一次性重播定时器：真正卡死的房间 ArrivalSets 快照不再变化，
                // 既有 CollectiveSkipTimer 不会再次触发，需要本定时器对同一 SkipId 做有界重播。
                lock (room)
                {
                    ArmCollectiveSkipApplyRetryTimerLocked(room, roomCode, skipCommand.SkipId);
                }
            }

            lock (room)
            {
                if (room.RerunExecution?.BlocksLegacyAdvancement == true) return;
            }

            // ③ 降级广播（OQ-5 A）
            if (degraded)
            {
                _logger.LogError("[CollectiveSkip] 连续 {N} 次集体跳段，触发降级",
                    room.ConsecutiveCollectiveSkipCount);
                await _broadcaster.BroadcastGroupAsync(roomCode, "CollectiveSkipDegraded",
                    new { reason = "ConsecutiveCollectiveSkipExceeded" }, "ConsecutiveCollectiveSkipExceeded");
                lock (room)
                {
                    // 会话已被判定降级停止，活动跳段不再有意义：一并清除，避免残留阻塞下一世代
                    ClearActiveCollectiveSkipLocked(room);
                    ResetConsecutiveCollectiveSkipCount(room, "collective-degraded");
                }
            }
        }
        catch (Exception ex)
        {
            // 广播失败不应让 Timer 回调崩溃；记录日志并放弃本次广播
            _logger.LogError(ex, "[CollectiveSkip] Timer 回调 lock 外广播失败，房间={RoomCode}", roomCode);
        }
    }

    // =========================================================================
    // 集体跳段 Applied 确认（collective-skip-applied-ack）
    //
    // 目标：把"集体跳段"从一次性瞬时广播升级为可确认的闭环，解决
    //   「服务端广播了跳段，但部分成员没收到 / 收到了没执行 / 执行到了不同位置」
    //   → 各打各的、没有统一汇合。
    //
    // 边界（刻意最小化，不动其他功能）：
    //   - 只新增 skipId 与 Applied 回报通道；RequestSkipToProgress 的旧名参数保持 targetProgress 不变；
    //   - 不触碰 ArrivalSets / AllArrived / ShouldBroadcastAllArrived 等既有同步点判定；
    //   - 最终汇合仍由既有同步点（WaitForAllPlayers + AllArrived）完成，本机制只负责
    //     "确认每个必要成员确实执行了跳段"，不新增第二套集合点；
    //   - 失败/超时不新增停止触发，只把状态清干净后交回既有超时与连续跳段降级路径。
    // =========================================================================

    /// <summary>同一 SkipId 的最大广播次数（首次 + 2 次重播）。超过即视为该跳段无法收齐 Applied。</summary>
    private const int MaxCollectiveSkipBroadcastCount = 3;

    /// <summary>活动跳段 Applied 等待的一次性重播间隔（秒）。</summary>
    private const int CollectiveSkipApplyRetrySeconds = 12;

    /// <summary>清除活动集体跳段状态（含 Applied 重播定时器）。必须在 lock(room) 内调用。</summary>
    private void ClearActiveCollectiveSkipLocked(Room room)
    {
        room.ActiveCollectiveSkip = null;
        room.CollectiveSkipApplyRetryTimer?.Dispose();
        room.CollectiveSkipApplyRetryTimer = null;
    }

    /// <summary>
    /// 武装"活动跳段 Applied 等待"的一次性重播定时器。
    /// 只有活动跳段仍是同一个 SkipId 时才武装——避免已确认/已清除的跳段留下野定时器
    /// （清除与武装并发时，以 lock 内二次校验为准）。必须在 lock(room) 内调用。
    /// </summary>
    private void ArmCollectiveSkipApplyRetryTimerLocked(Room room, string roomCode, string skipId)
    {
        if (!string.Equals(room.ActiveCollectiveSkip?.SkipId, skipId, StringComparison.Ordinal)) return;

        room.CollectiveSkipApplyRetryTimer?.Dispose();
        room.CollectiveSkipApplyRetryTimer = new System.Threading.Timer(
            _ => _ = EvaluateCollectiveSkipApplyTimeoutAsync(room, roomCode),
            null,
            TimeSpan.FromSeconds(CollectiveSkipApplyRetrySeconds),
            Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// 活动跳段 Applied 等待超时入口（collective-skip-applied-ack）。
    /// 有界重播同一 SkipId；达到上限则清除活动跳段并交回既有路径。
    /// 房间已被关闭/删除时直接返回（不对已死房间重播）。
    /// </summary>
    /// <remarks>internal 而非 private：仅供测试直接驱动 Applied 等待超时/重播决策。</remarks>
    internal async Task EvaluateCollectiveSkipApplyTimeoutAsync(Room room, string roomCode)
    {
        CollectiveSkipState? rebroadcast = null;
        bool exhausted = false;

        try
        {
            // 房间已关闭/被删除：不再重播（定时器可能晚于房间生命周期触发）
            if (_roomManager.GetRoom(roomCode) == null) return;

            lock (room)
            {
                if (room.HostConfig?.EnableMutualWaitCollectiveSkip != true) return;
                // route-anchor 激活时不再新建/重播集体跳段命令（阶段 6 隔离：路线推进权归锚点）
                if (room.HostConfig?.EnableRouteAnchor == true)
                {
                    _logger.LogDebug("[CollectiveSkip] route-anchor 已激活，跳过集体跳段推进（房间={RoomCode}）", roomCode);
                    return;
                }

                var active = room.ActiveCollectiveSkip;
                if (active is not { Phase: CollectiveSkipPhase.Requested }) return;
                if (active.PositionRendezvousSyncId != null
                    && (room.CoordinatedAbortBroadcasted || !room.IsStarted)) return;
                if (room.IsHostReconnecting)
                {
                    ArmCollectiveSkipApplyRetryTimerLocked(room, roomCode, active.SkipId);
                    return;
                }

                // 必要成员都已有结论（正常路径会立即广播 AppliedAll 并清除）→ 兜底清除即可
                if (active.RequiredConnectionIds.All(c =>
                        active.AppliedConnectionIds.Contains(c) || active.FailedConnectionIds.Contains(c)))
                {
                    ClearActiveCollectiveSkipLocked(room);
                    return;
                }

                if (active.BroadcastCount < MaxCollectiveSkipBroadcastCount)
                {
                    active.BroadcastCount += 1;
                    rebroadcast = active;
                }
                else
                {
                    // 定位恢复集合不能在重播耗尽时降回会接受抢报的普通同步点。
                    if (active.PositionRendezvousSyncId != null) return;
                    exhausted = true;
                    _logger.LogError(
                        "[CollectiveSkip] 活动跳段 {SkipId} 重播 {N} 次仍未收齐 Applied（等待 {Elapsed:F0}s），清除活动跳段：房间={RoomCode}, 已回报={Applied}/{Required}, 失败={Failed}",
                        active.SkipId, active.BroadcastCount, (DateTime.UtcNow - active.CreatedAt).TotalSeconds, roomCode,
                        active.AppliedConnectionIds.Count, active.RequiredConnectionIds.Count,
                        active.FailedConnectionIds.Count);
                    ClearActiveCollectiveSkipLocked(room);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CollectiveSkip] Applied 超时回调失败，房间={RoomCode}", roomCode);
            return;
        }

        if (exhausted || rebroadcast == null) return;

        try
        {
            _logger.LogWarning(
                "[CollectiveSkip] 活动跳段 {SkipId} Applied 未收齐，超时重播第 {N}/{Max} 次：房间={RoomCode}, 已回报={Applied}/{Required}",
                rebroadcast.SkipId, rebroadcast.BroadcastCount, MaxCollectiveSkipBroadcastCount, roomCode,
                rebroadcast.AppliedConnectionIds.Count, rebroadcast.RequiredConnectionIds.Count);

            await _broadcaster.BroadcastGroupAsync(roomCode, "RequestSkipToProgress",
                new { skipId = rebroadcast.SkipId, targetProgress = rebroadcast.TargetProgress },
                rebroadcast.TargetProgress);

            lock (room)
            {
                ArmCollectiveSkipApplyRetryTimerLocked(room, roomCode, rebroadcast.SkipId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CollectiveSkip] Applied 超时重播广播失败，房间={RoomCode}", roomCode);
        }
    }

    /// <summary>
    /// 客户端回报集体跳段执行结果（collective-skip-applied-ack / sync.reportCollectiveSkipApplied）。
    ///
    /// 语义：客户端在真正把本地段切换到目标（复用既有 SkipToNextSegment / SkipRouteRequested，
    /// 不新增跳转算法）后回报 success=true；找不到目标段 / 任务结束 / 取消等无法跳段时回报 success=false。
    ///
    /// 服务端规则（幂等 + 防伪造）：
    ///   - skipId 必须严格等于当前活动跳段：旧/未知 SkipId 一律忽略（迟到回报不污染新跳段）；
    ///   - 只有 RequiredConnectionIds 内的连接可被记录（不能替他人认领完成）；
    ///   - 同一连接重复回报只记一次；
    ///   - 失败者从"待回报"移出并记入 Failed：既不阻塞其他成员放行，也不被当作 Applied；
    ///   - 全部必要成员都有结论后广播 CollectiveSkipAppliedAll 并清除活动跳段。
    /// 不触碰 ArrivalSets / AllArrived：最终汇合仍由既有同步点完成。
    /// </summary>
    public async Task ReportCollectiveSkipAppliedAsync(
        GatewayHandlerContext ctx, string skipId, long actualProgress, bool success, string reason)
    {
        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (room == null || roomCode == null) return;

        CollectiveSkipState? appliedAll = null;
        try
        {
            lock (room)
            {
                if (!room.AllowsRouteReport(ctx.ConnectionId)) return;
                var active = room.ActiveCollectiveSkip;
                if (active?.PositionRendezvousSyncId != null) return;
                if (active == null)
                {
                    _logger.LogInformation("[CollectiveSkip] 收到 Applied 但当前无活动跳段，忽略：房间={RoomCode}, skipId={SkipId}, 连接={ConnId}",
                        roomCode, skipId, ctx.ConnectionId);
                    return;
                }

                if (!string.Equals(active.SkipId, skipId, StringComparison.Ordinal))
                {
                    _logger.LogWarning("[CollectiveSkip] Applied 的 skipId 与活动跳段不一致（旧/未知命令），忽略：房间={RoomCode}, 收到={SkipId}, 活动={ActiveId}, 连接={ConnId}",
                        roomCode, skipId, active.SkipId, ctx.ConnectionId);
                    return;
                }

                if (!active.RequiredConnectionIds.Contains(ctx.ConnectionId))
                {
                    _logger.LogWarning("[CollectiveSkip] Applied 来自非必要成员，忽略：房间={RoomCode}, skipId={SkipId}, 连接={ConnId}",
                        roomCode, skipId, ctx.ConnectionId);
                    return;
                }

                if (active.AppliedConnectionIds.Contains(ctx.ConnectionId)
                    || active.FailedConnectionIds.Contains(ctx.ConnectionId))
                {
                    _logger.LogInformation("[CollectiveSkip] Applied 重复回报，忽略：房间={RoomCode}, skipId={SkipId}, 连接={ConnId}",
                        roomCode, skipId, ctx.ConnectionId);
                    return;
                }

                var playerUid = room.Players.FirstOrDefault(p => p.ConnectionId == ctx.ConnectionId)?.PlayerUid ?? "?";

                if (success)
                {
                    active.AppliedConnectionIds.Add(ctx.ConnectionId);
                    _logger.LogInformation(
                        "[CollectiveSkip] 成员回报 Applied：房间={RoomCode}, skipId={SkipId}, uid={Uid}, actualProgress={Progress}, 进度 {Applied}/{Required}",
                        roomCode, skipId, playerUid, actualProgress,
                        active.AppliedConnectionIds.Count, active.RequiredConnectionIds.Count);
                }
                else
                {
                    active.FailedConnectionIds.Add(ctx.ConnectionId);
                    active.LatestFailureReason = reason ?? "";
                    _logger.LogError(
                        "[CollectiveSkip] 成员回报 Applied 失败（该成员不再阻塞放行）：房间={RoomCode}, skipId={SkipId}, uid={Uid}, reason={Reason}",
                        roomCode, skipId, playerUid, reason);
                }

                bool allResolved = active.RequiredConnectionIds.All(c =>
                    active.AppliedConnectionIds.Contains(c) || active.FailedConnectionIds.Contains(c));
                if (allResolved)
                {
                    active.Phase = CollectiveSkipPhase.Applied;
                    appliedAll = active;
                    ClearActiveCollectiveSkipLocked(room);
                    _logger.LogWarning(
                        "[CollectiveSkip] 全部必要成员已有结论，广播 CollectiveSkipAppliedAll：房间={RoomCode}, skipId={SkipId}, target={Target}, 成功={Applied}, 失败={Failed}",
                        roomCode, active.SkipId, active.TargetProgress,
                        active.AppliedConnectionIds.Count, active.FailedConnectionIds.Count);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CollectiveSkip] Applied 处理失败，房间={RoomCode}, skipId={SkipId}", roomCode, skipId);
            return;
        }

        if (appliedAll == null) return;

        try
        {
            await _broadcaster.BroadcastGroupAsync(roomCode, "CollectiveSkipAppliedAll",
                new { skipId = appliedAll.SkipId, targetProgress = appliedAll.TargetProgress },
                appliedAll.SkipId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CollectiveSkip] CollectiveSkipAppliedAll 广播失败，房间={RoomCode}", roomCode);
        }
    }

    /// <summary>
    /// 清零同一房主连续集体跳段计数。必须在 lock(room) 内调用。
    /// 容错：房间/房主为空、房主变化、重复清零均不抛异常，保证主流程不受影响。
    /// </summary>
    private void ResetConsecutiveCollectiveSkipCount(Room room, string reason)
    {
        if (room == null) return;
        if (room.ConsecutiveCollectiveSkipCount == 0 && string.IsNullOrEmpty(room.ConsecutiveCollectiveSkipHostConnectionId)) return;

        var currentHost = room.HostConnectionId;
        if (!string.IsNullOrEmpty(room.ConsecutiveCollectiveSkipHostConnectionId)
            && !string.Equals(currentHost, room.ConsecutiveCollectiveSkipHostConnectionId, StringComparison.Ordinal))
        {
            _logger.LogInformation("[CollectiveSkip] 房主变化，清零连续集体跳段计数：房间={RoomCode}, 旧房主={OldHost}, 新房主={NewHost}, 原因={Reason}",
                room.Code, room.ConsecutiveCollectiveSkipHostConnectionId, currentHost, reason);
        }

        room.ConsecutiveCollectiveSkipCount = 0;
        room.ConsecutiveCollectiveSkipHostConnectionId = "";
        room.LastCollectiveSkipTargetProgress = -1;
    }
}
