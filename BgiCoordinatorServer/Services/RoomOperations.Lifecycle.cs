using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;

namespace BgiCoordinatorServer.Services;

public sealed record RoomCreation(string Code, string Protocol, string? StandbySessionId)
{
    public void Deconstruct(out string code, out string protocol) => (code, protocol) = (Code, Protocol);
}

public sealed record RoomJoin(bool Success, string? Protocol, string? Error, string? StandbySessionId = null)
{
    public void Deconstruct(out bool success, out string? protocol, out string? error)
        => (success, protocol, error) = (Success, Protocol, Error);
}

/// <summary>
/// 房间生命周期族（自 CoordinatorHub 逐字搬迁：CreateRoom/JoinRoom/LeaveRoom/CloseRoom/
/// MarkRoomStarted(+WithProgress)）。仅做 ctx 参数化与双发改造，业务逻辑不变。
/// 新增：§4.7 房间协议锁定（按建房者客户端协议锁定，join 校验同协议）。
/// </summary>
public sealed partial class RoomOperations
{
    /// <summary>创建房间，返回房间码与房间协议（§4.7 锁定）。</summary>
    public async Task<RoomCreation> CreateRoomAsync(GatewayHandlerContext ctx,
        string playerName = "", List<string>? whitelist = null, string playerUid = "", int expectedPlayerCount = 4, string reportedVersion = "",
        string? hoeingBatchId = null, List<string>? expectedParticipantUids = null,
        List<string>? worldPlanParticipantUids = null, bool negotiateStandby = false, bool standbyOnly = false)
    {
        if (WorldRoomAdmissionError(playerUid) is { } denied) throw new InvalidOperationException(denied);
        if (standbyOnly && !negotiateStandby) throw new InvalidOperationException("player_standby_room_unsupported");
        if (negotiateStandby)
        {
            if (!SupportsHostWorld(ctx)) throw new InvalidOperationException("host_world_capability_required");
            var minExpected = worldPlanParticipantUids is { Count: 1 } && !standbyOnly ? 1 : 2;
            var participantCount = expectedParticipantUids is { Count: > 0 }
                ? expectedParticipantUids.Count : expectedPlayerCount;
            if (!HostWorldExecution.IsValidUid(playerUid) || participantCount < minExpected || participantCount > 4)
                throw new InvalidOperationException("host_world_create_invalid");
        }
        if (_roomManager.GetRoomByConnectionId(ctx.ConnectionId).Room?.HostWorld != null)
            throw new InvalidOperationException("host_world_other_room");
        _routePackagePolicy?.RequireVersion(reportedVersion);
        _routePackagePolicy?.RequireConnectionVersion(ctx.ConnectionId, reportedVersion, ctx.IsV3);
        if (worldPlanParticipantUids != null)
        {
            if (_capabilityLookup?.Supports(ctx.ConnectionId, WorldPlanState.Capability) != true)
                throw new InvalidOperationException("world_plan_capability_required");
            if (worldPlanParticipantUids.Count is < 1 or > 4 || worldPlanParticipantUids.Any(string.IsNullOrWhiteSpace)
                || worldPlanParticipantUids.Distinct(StringComparer.Ordinal).Count() != worldPlanParticipantUids.Count
                || !worldPlanParticipantUids.Contains(playerUid, StringComparer.Ordinal)
                || expectedPlayerCount != worldPlanParticipantUids.Count
                || !string.IsNullOrWhiteSpace(hoeingBatchId) && !(expectedParticipantUids ?? []).Order(StringComparer.Ordinal)
                    .SequenceEqual(worldPlanParticipantUids.Order(StringComparer.Ordinal)))
                throw new InvalidOperationException("world_plan_roster_invalid");
        }
        if (!string.IsNullOrWhiteSpace(hoeingBatchId) || expectedParticipantUids is { Count: > 0 })
        {
            if (_capabilityLookup?.Supports(ctx.ConnectionId, GatewayProtocol.HoeingStartCapability) != true)
                throw new InvalidOperationException("hoeing_start_capability_required");
            ValidateGameBatch(hoeingBatchId, expectedParticipantUids ?? [], playerUid);
        }
        _logger.LogInformation("CreateRoom 收到参数: playerName={Name}, playerUid={Uid}, expectedPlayerCount={Count}, whitelist={WL}",
            playerName, playerUid, expectedPlayerCount, whitelist != null ? string.Join(",", whitelist) : "null");
        // 多世界轮次切换：先离开所有旧 Group，避免旧房间广播串扰
        await LeaveAllGroupsAsync(ctx);
        // version-compatibility-check 改动 5：透传房主上报版本作为房间基准版本
        string code;
        lock (_worldAdmissionGate)
        {
            if (WorldRoomAdmissionError(playerUid) is { } blocked) throw new InvalidOperationException(blocked);
            code = _roomManager.CreateRoom(ctx.ConnectionId, playerName, whitelist, playerUid, expectedPlayerCount, reportedVersion,
                hoeingBatchId, expectedParticipantUids, worldPlanParticipantUids,
                protocol: ctx.IsV3 ? GatewayProtocol.RoomProtocols.V3 : GatewayProtocol.RoomProtocols.Legacy,
                negotiateStandby: negotiateStandby, standbyOnly: standbyOnly);
            TrackWorldConnection(ctx);
        }
        await _broadcaster.AddToGroupAsync(ctx, code);
        TrackGroup(ctx, code);
        _logger.LogInformation("连接 {ConnId}({Name}) 创建房间 {Code}", ctx.ConnectionId, playerName, code);

        var room = _roomManager.GetRoom(code)!;
        // §4.7 房间协议锁定：按建房者客户端协议锁定，同一房间不允许新旧协议混用
        if (ctx.IsV3)
        {
            _logger.LogInformation("[Gateway] 房间 {Code} 协议锁定为 v3（房主为网关客户端）", code);
        }
        ObservePhase(room, code, "room.create");
        await _broadcaster.BroadcastGroupAsync(code, "PlayerListUpdated", new { players = room.Players }, room.Players);
        return new(code, room.Protocol, room.StandbyNegotiation?.Snapshot.SessionId);
    }

    /// <summary>加入房间，广播 PlayerListUpdated。返回 (是否成功, 房间协议, 失败原因)。</summary>
    public async Task<RoomJoin> JoinRoomAsync(GatewayHandlerContext ctx,
        string roomCode, string playerName = "", string playerUid = "", string reportedVersion = "", string? hoeingBatchId = null,
        string? standbySessionId = null, bool acceptsStandby = false, bool standbyOnly = false)
    {
        if (WorldRoomAdmissionError(playerUid) is { } denied) return new(false, null, denied);
        var room0 = _roomManager.GetRoom(roomCode);
        if (!string.IsNullOrEmpty(standbySessionId) && (room0?.StandbyNegotiation == null || room0.SessionId != standbySessionId))
            return new(false, room0?.Protocol, "host_world_session_mismatch");
        if (room0 == null) return new(false, null, "房间不存在");
        var hasHostWorldCapability = acceptsStandby && HostWorldExecution.IsValidUid(playerUid) && SupportsHostWorld(ctx);
        if (standbyOnly && (!hasHostWorldCapability || room0.StandbyNegotiation == null))
            return new(false, room0.Protocol, "player_standby_room_unsupported");
        if (room0.HostWorld != null && !hasHostWorldCapability)
            return new(false, room0.Protocol, "host_world_capability_required");
        try
        {
            _routePackagePolicy?.RequireVersion(reportedVersion);
            _routePackagePolicy?.RequireConnectionVersion(ctx.ConnectionId, reportedVersion, ctx.IsV3);
        }
        catch (InvalidOperationException ex) { return new(false, null, ex.Message); }
        var playerId = ctx.ConnectionId;

        {
            try { RequireRoomRoutePackage(room0); }
            catch (InvalidOperationException ex) { return new(false, room0.Protocol, ex.Message); }
            if (!string.Equals(room0.HoeingBatchId ?? "", hoeingBatchId ?? "", StringComparison.Ordinal))
                return new(false, room0.Protocol, "hoeing_start_identity_mismatch");
            if (room0.HoeingBatchId is not null
                && _capabilityLookup?.Supports(ctx.ConnectionId, GatewayProtocol.HoeingStartCapability) != true)
                return new(false, room0.Protocol, "hoeing_start_capability_required");
            // §4.7 协议锁定校验：同一房间不允许新旧协议混用
            if (ctx.IsV3 && room0.Protocol != GatewayProtocol.RoomProtocols.V3)
            {
                _logger.LogWarning("[Gateway] 连接 {ConnId} 以 v3 协议加入 legacy 房间 {Code}，拒绝（协议锁定）",
                    ctx.ConnectionId, roomCode);
                return new(false, room0.Protocol, GatewayProtocol.ErrorCodes.RoomProtocolMismatch);
            }
            if (!ctx.IsV3 && room0.Protocol == GatewayProtocol.RoomProtocols.V3)
            {
                _logger.LogWarning("[Gateway] 连接 {ConnId} 以旧协议加入 v3 房间 {Code}，拒绝（协议锁定）",
                    ctx.ConnectionId, roomCode);
                return new(false, room0.Protocol, GatewayProtocol.ErrorCodes.RoomProtocolMismatch);
            }

            // === 版本一致性校验（就地，入房之前）version-compatibility-check R1.1/R6.1 改动 7/14 ===
            // 基准 = 房间内第一个非通配玩家版本（ResolveBaselineVersion），而非固定取房主版本：
            // 否则开发者通配版本当房主时，房主通配 → 全员放行，校验失效（Property 7）。
            List<string> existingVersions;
            lock (room0)
            {
                existingVersions = room0.Players.Select(p => p.ReportedVersion).ToList();
            }
            if (!VersionCompatibilityDecisions.CanJoin(reportedVersion, existingVersions))
            {
                var baseline = VersionCompatibilityDecisions.ResolveBaselineVersion(existingVersions) ?? "";
                var checkResult = BuildVersionCheckResult(reportedVersion, baseline);
                _logger.LogWarning("连接 {ConnId} 版本校验不兼容，阻断加入房间 {Code}：member={Member} baseline={Baseline}",
                    ctx.ConnectionId, roomCode, reportedVersion, baseline);
                // 向该加入者单独回传 Check_Result（向后兼容：旧客户端不订阅此事件即忽略，不影响 bool 返回语义 U4.1）
                await _broadcaster.SendToCallerAsync(ctx, "VersionCheckRejected", checkResult, checkResult);
                return new(false, room0.Protocol, "version_incompatible"); // 硬阻断（R5.1），不调用 RoomManager.JoinRoom，成员不入房
            }
        }

        bool success;
        string? error;
        lock (_worldAdmissionGate)
        {
            if (WorldRoomAdmissionError(playerUid) is { } blocked) return new(false, room0.Protocol, blocked);
            (success, error) = _roomManager.JoinRoom(roomCode, ctx.ConnectionId, playerId, playerName, playerUid, reportedVersion,
                standbySessionId, hasHostWorldCapability, room0, standbyOnly);
            if (success) TrackWorldConnection(ctx);
        }

        if (!success)
        {
            _logger.LogWarning("连接 {ConnId} 加入房间 {Code} 失败：{Error}",
                ctx.ConnectionId, roomCode, error);
            return new(false, room0?.Protocol, error);
        }

        // 多世界轮次切换：先离开所有旧 Group，避免旧房间广播串扰
        await LeaveAllGroupsAsync(ctx, excludeGroup: roomCode);
        await _broadcaster.AddToGroupAsync(ctx, roomCode);
        TrackGroup(ctx, roomCode);
        _logger.LogInformation("连接 {ConnId} 加入房间 {Code}", ctx.ConnectionId, roomCode);

        var room = room0;
        ObserveRoomLog(context => context.ObserveGameRoom(room));
        ObservePhase(room, roomCode, "room.join");
        await _broadcaster.BroadcastGroupAsync(roomCode, "PlayerListUpdated", new { players = room.Players }, room.Players);
        return new(true, room.Protocol, null, hasHostWorldCapability ? room.StandbyNegotiation?.Snapshot.SessionId : null);
    }

    /// <summary>
    /// 构造版本校验失败的 Check_Result（version-compatibility-check 改动 7 / R5.2–R5.6）。
    /// 含双方版本号、双方是否通配标记、统一版本引导文案。
    /// </summary>
    private static VersionCheckResult BuildVersionCheckResult(string memberVersion, string baselineVersion)
    {
        return new VersionCheckResult
        {
            Compatible = false,
            MemberVersion = memberVersion ?? "",
            BaselineVersion = baselineVersion ?? "",
            MemberIsWildcard = VersionCompatibilityDecisions.IsWildcard(memberVersion),
            BaselineIsWildcard = VersionCompatibilityDecisions.IsWildcard(baselineVersion),
            // R5.6 引导：请将房内所有玩家更新到完全相同的版本后重试
            Hint = "版本不一致，已阻止加入。请将房内所有玩家更新到完全相同的版本后重试。"
        };
    }

    /// <summary>离开房间，广播 PlayerListUpdated</summary>
    public async Task LeaveRoomAsync(GatewayHandlerContext ctx)
    {
        using var logScope = _roomLogContext?.BeginSnapshotScope(_logger, _roomLogContext.SnapshotConnection(ctx.ConnectionId));
        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        var affectedCodes = _roomManager.LeaveRoom(ctx.ConnectionId);

        foreach (var code in affectedCodes)
        {
            await _broadcaster.RemoveFromGroupAsync(ctx, code);
            UntrackGroup(ctx, code);
            var updatedRoom = _roomManager.GetRoom(code);
            if (updatedRoom == null && room?.HostWorld != null && room.HostConnectionId == ctx.ConnectionId)
            {
                _phaseObserver.Mark(code, RoomPhase.Ended, "room.leave.hostWorld");
                _phaseObserver.Forget(code);
                await _broadcaster.BroadcastGroupAsync(code, "RoomClosed", new { reason = "房主已离开房间" }, "房主已离开房间");
                continue;
            }
            var players = updatedRoom?.Players ?? [];
            if (updatedRoom != null)
            {
                ObservePhase(updatedRoom, code, "room.leave");
            }
            await _broadcaster.BroadcastGroupAsync(code, "PlayerListUpdated", new { players }, players);
        }

        _logger.LogInformation("连接 {ConnId} 离开房间", ctx.ConnectionId);
    }

    /// <summary>关闭房间（仅房主可操作）</summary>
    public async Task CloseRoomAsync(GatewayHandlerContext ctx)
    {
        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (room == null || roomCode == null)
        {
            _logger.LogWarning("[CloseRoom] 连接 {ConnId} 未在任何房间中", ctx.ConnectionId);
            return;
        }

        if (room.HostConnectionId != ctx.ConnectionId)
        {
            _logger.LogWarning("[CloseRoom] 连接 {ConnId} 不是房主，无法关闭房间 {Code}", ctx.ConnectionId, roomCode);
            return;
        }

        // Persist the final standby outcome before a guest can observe RoomClosed.
        if (room.HostWorld != null && !_roomManager.EndRoomIfMatches(roomCode, room.SessionId)) return;
        _logger.LogInformation("[CloseRoom] 房主 {ConnId} 关闭房间 {Code}", ctx.ConnectionId, roomCode);
        _phaseObserver.Mark(roomCode, RoomPhase.Ended, "room.close");
        _phaseObserver.Forget(roomCode);
        await _broadcaster.BroadcastGroupAsync(roomCode, "RoomClosed", new { reason = "房主已关闭房间" }, "房主已关闭房间");
        // 删除整个房间，防止玩家重连后重新加入已关闭的房间
        if (room.HostWorld == null) _roomManager.DeleteRoom(roomCode);
        await _broadcaster.RemoveFromGroupAsync(ctx, roomCode);
        UntrackGroup(ctx, roomCode);
    }

    /// <summary>
    /// 房主调用此方法把房间标记为已开锄（spec lock-room-after-start §2）。
    /// 服务端从此 JoinRoom 拒绝非重连新玩家、GetOnlineRooms 也不再返回此房间。
    /// 鉴权：ctx.ConnectionId 必须等于 room.HostConnectionId。
    /// 幂等：重复调用直接 return（room.IsStarted 一旦 true 在房间销毁前不复位）。
    /// 非房主调用：LogWarning + return，不抛异常、不修改状态。
    /// hoeing-multiworld-host-restart-resume-round：completedHostUids 非空时排除已完成房主世界（裁剪）。
    /// </summary>
    public async Task MarkRoomStartedAsync(GatewayHandlerContext ctx, List<string>? completedHostUids,
        bool requireWorldPlanRoster = false, string? expectedRoomCode = null, bool requireRoundOrderStartup = false)
    {
        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (room == null || roomCode == null)
        {
            if (requireWorldPlanRoster || requireRoundOrderStartup) throw new InvalidOperationException("world_plan_target_missing");
            _logger.LogWarning("[MarkRoomStarted] 连接 {ConnId} 未在任何房间中，忽略", ctx.ConnectionId);
            return;
        }
        if (room.HostConnectionId != ctx.ConnectionId)
        {
            if (requireWorldPlanRoster || requireRoundOrderStartup) throw new InvalidOperationException("world_plan_host_required");
            _logger.LogWarning("[MarkRoomStarted] 连接 {ConnId} 不是房主，忽略（房间 {Code}）",
                ctx.ConnectionId, roomCode);
            return;
        }
        RequireRoomRoutePackage(room);
        if (((requireWorldPlanRoster || requireRoundOrderStartup) && roomCode != expectedRoomCode)
            || (requireWorldPlanRoster && room.WorldPlanParticipantUids == null))
            throw new InvalidOperationException("world_plan_target_identity");
        lock (room)
        {
            if (room.StandbyNegotiation != null && room.HostConfig is not { MultiWorldEnabled: true })
                throw new InvalidOperationException("host_world_start_required");
            if (room.IsStarted)
            {
                if (requireRoundOrderStartup && room.RoundOrderStartup == null)
                    throw new InvalidOperationException("round_order_startup_missing");
                return; // Ordinary reconnect/idempotent locking no longer needs a startup ticket.
            }
        }
        WorldPlanState? startupPlan = null;
        if (room.WorldPlanId is { } planId && !_worldPlans.TryGetValue(planId, out startupPlan))
            throw new InvalidOperationException("world_plan_not_found");
        if (startupPlan != null) await startupPlan.TransferGate.WaitAsync();
        try
        {
            int excludedCount;
            int matched;
            int playerCount;
            string[] entries;
            List<string> order;
            lock (room)
            {
                if (!ReferenceEquals(_roomManager.GetRoomByConnectionId(ctx.ConnectionId).Room, room)
                    || room.HostConnectionId != ctx.ConnectionId)
                    throw new InvalidOperationException("world_plan_target_identity");
                if (room.IsStarted)
                {
                    if (requireRoundOrderStartup && room.RoundOrderStartup == null)
                        throw new InvalidOperationException("round_order_startup_missing");
                    return;
                }
                if (room.StandbyNegotiation is { } standby)
                {
                    var state = standby.Snapshot;
                    if (state.Phase is not ("regular" or "ready"))
                        throw new InvalidOperationException("host_world_start_required");
                    if (state.Phase == "ready" && _roomManager.GetLiveJoinedHostWorldCountLocked(room)
                        != state.ExecutorUids.Count + state.StandbyUids!.Count)
                        throw new InvalidOperationException("host_world_roster_not_ready");
                }
                if (room.WorldPlanParticipantUids != null
                    && (!room.HostReady || !_roomManager.GetHoeingStartupReadyLocked(room).Ready))
                    throw new InvalidOperationException("world_plan_roster_not_ready");

                RequireRoomRoutePackage(room);
                var hostUid = room.Players.FirstOrDefault(p => p.ConnectionId == ctx.ConnectionId)?.PlayerUid ?? "";
                var config = room.HostConfig;
                entries = RoundHostOrderDecisions.SplitWhitelist(config is { MultiWorldEnabled: true } ? config.RoomWhitelist : null);
                // A v1 host can send completed UIDs. Current clients need the whole original candidate order.
                var keepFullOrder = requireRoundOrderStartup || room.UseLegacyWorldPlanOrder
                    || room.WorldPlanParticipantUids == null && room.Players.Any(p =>
                        _capabilityLookup?.Supports(p.ConnectionId, WorldPlanState.Capability) == true);
                IReadOnlySet<string>? exclude = !keepFullOrder && completedHostUids is { Count: > 0 }
                    ? new HashSet<string>(completedHostUids) : null;
                order = RoundHostOrderDecisions.Build(room.Players, hostUid, exclude, entries, out matched);
                playerCount = room.Players.Count;
                excludedCount = exclude?.Count ?? 0;

                // Only the first room on the sequential path needs this gate; a committed WorldPlan already has one.
                if (requireRoundOrderStartup && (entries.Length == 0 || startupPlan != null))
                    throw new InvalidOperationException("round_order_startup_invalid");
                var startup = requireRoundOrderStartup
                    ? CreateRoundOrderStartupLocked(room, order, hostUid, config!.MultiWorldCount) : null;
                if (room.WorldPlanParticipantUids != null)
                    startupPlan?.RetireStartup(room.Code, room.SessionId, _worldPlanTime.GetUtcNow().UtcDateTime);
                room.RoundHostOrder = order;
                room.RoundOrderStartup = startup;
                if (keepFullOrder) room.UseLegacyWorldPlanOrder = true;
                room.IsStarted = true;
                room.StartedAtUtc = DateTime.UtcNow;
            }
            _logger.LogInformation("[MarkRoomStarted] 房间 {Code} 已锁定，IsStarted=true", roomCode);
            ObservePhase(room, roomCode, "room.markStarted");
            _logger.LogInformation("[RoundOrder] 房间 {Code} 生成权威轮换序列（排除 {N} 已完成）：{Order}",
                roomCode, excludedCount, string.Join(" -> ", order));
            if (entries.Length > 0)
            {
                if (matched == 0) _logger.LogWarning("[RoundOrder] 房间 {Code} 白名单未匹配任何参与者，使用默认顺序", roomCode);
                else _logger.LogInformation("[RoundOrder] 房间 {Code} 按白名单顺序排序，未匹配 {N} 人", roomCode, playerCount - matched);
            }
        }
        finally { startupPlan?.TransferGate.Release(); }
    }
}
