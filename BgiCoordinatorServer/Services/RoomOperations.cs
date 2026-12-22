using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;

namespace BgiCoordinatorServer.Services;

/// <summary>
/// 房间操作方法集（《通信方案》§4.7 兼容层的共享业务路径）。
/// 旧 CoordinatorHub 的 65 个公开方法体逐个搬迁至此（按族分 partial 文件），
/// 旧 Hub 瘦身为 3-5 行强类型转发器、GatewayHub 路由经信封适配后——
/// 两者调用同一组方法，单一事实源。
///
/// 搬迁纪律（行为零变化）：
/// 1. 方法体逐字搬迁，仅把 Context.ConnectionId 替换为 ctx.ConnectionId、
///    Clients.Xxx 替换为 _broadcaster 等价调用、Groups.Xxx 替换为 _broadcaster.AddToGroupAsync 等。
/// 2. 原广播一律走 _broadcaster 双发（旧名 → /hub，evt → /gateway）。
/// 3. 原日志逐字保留；新增观测日志只允许加、不允许改旧行。
/// 4. 每个方法入口做 RoomPhase 观测（只推导 + 日志，不驱动）。
/// </summary>
public sealed partial class RoomOperations
{
    private readonly RoomManager _roomManager;
    private readonly ILogger<RoomOperations> _logger;
    private readonly GatewayBroadcaster _broadcaster;
    private readonly RoomPhaseObserver _phaseObserver;
    private readonly RoomLogContext? _roomLogContext;
    private readonly RoomHoeingHistory? _hoeingHistory;
    private readonly TimeProvider _worldPlanTime;
    private readonly RoutePackagePolicy? _routePackagePolicy;

    /// <summary>客户端能力查询（route-anchor 门控用）。为 null 时按"不支持"处理：
    /// 宁可拒绝激活，也不允许"忘记接线导致静默半启用"。</summary>
    private readonly IClientCapabilityLookup? _capabilityLookup;

    public RoomOperations(
        RoomManager roomManager,
        ILogger<RoomOperations> logger,
        GatewayBroadcaster broadcaster,
        RoomPhaseObserver phaseObserver,
        IClientCapabilityLookup? capabilityLookup = null,
        RoomLogContext? roomLogContext = null,
        RoomHoeingHistory? hoeingHistory = null,
        TimeProvider? worldPlanTimeProvider = null,
        TimeProvider? screenshotTimeProvider = null,
        RoutePackagePolicy? routePackagePolicy = null,
        ControlRoomAuth? controlRoomAuth = null,
        HostLaunchBroker? hostLaunch = null,
        Microsoft.AspNetCore.DataProtection.IDataProtectionProvider? dataProtection = null,
        MemberAvatarStore? memberAvatars = null)
    {
        _memberAvatars = memberAvatars;
        _restartProtector = dataProtection?.CreateProtector("BgiCoordinatorServer.HoeingRestart.v1");
        _hostLaunch = hostLaunch;
        _controlRoomAuth = controlRoomAuth ?? new();
        _routePackagePolicy = routePackagePolicy;
        _roomManager = roomManager;
        _logger = logger;
        _broadcaster = broadcaster;
        _phaseObserver = phaseObserver;
        _capabilityLookup = capabilityLookup;
        _roomLogContext = roomLogContext;
        _hoeingHistory = hoeingHistory;
        _worldPlanTime = worldPlanTimeProvider ?? TimeProvider.System;
        _screenshotTime = screenshotTimeProvider ?? TimeProvider.System;
    }

    private void ObserveRoomLog(Action<RoomLogContext> observation)
    {
        if (_roomLogContext is null) return;
        try { observation(_roomLogContext); }
        catch (Exception exception) { _logger.LogWarning(exception, "房间日志历史观察失败（不影响业务）"); }
    }

    private void ObserveHoeingBatch(string group, CoordinatedBatchSnapshot snapshot)
    {
        if (snapshot.QuickCommandKey.Length == 0)
            ObserveHolderBatch(group, snapshot);
        if (_hoeingHistory is null) return;
        try
        {
            var players = _roomManager.GetControlRoomPlayers(group);
            var members = snapshot.ParticipantUids.Select(uid => new RoomHoeingMember(uid,
                players.FirstOrDefault(player => player.PlayerUid == uid)?.PlayerName ?? uid)).ToArray();
            _hoeingHistory.ObserveBatch(group, snapshot, members, DateTime.UtcNow);
        }
        catch (Exception exception) { _logger.LogWarning(exception, "锄地记录观察失败（不影响业务）"); }
    }

    private void ObserveHoeingMember(string group, string connectionId, ControlStatus status)
    {
        if (_hoeingHistory is null) return;
        try
        {
            // Use the registered executor identity, not status.PlayerUid/PlayerName or a remote observer.
            var player = _roomManager.GetControlRoomPlayers(group)
                .SingleOrDefault(member => member.ConnectionId == connectionId && member.Online);
            if (player is not null)
            {
                string? verifiedBatch = null;
                var accept = true;
                lock (_batchGate)
                {
                    if (!string.IsNullOrWhiteSpace(status.HoeingBatchId) && _controlBatches.TryGetValue(group, out var batch))
                    {
                        accept = batch.BatchId == status.HoeingBatchId
                            && batch.ParticipantUids.Contains(player.PlayerUid, StringComparer.Ordinal)
                            && batch.MatchesExecutor(player.PlayerUid, player.ClientInstanceId);
                        if (accept) verifiedBatch = batch.BatchId;
                    }
                }
                if (accept) _hoeingHistory.ObserveMember(group, player.PlayerUid, player.PlayerName,
                    player.ClientInstanceId, status, verifiedBatch, DateTime.UtcNow);
            }
        }
        catch (Exception exception) { _logger.LogWarning(exception, "锄地状态记录观察失败（不影响业务）"); }
    }

    private void ObserveHoeingDisconnected(string group, string connectionId)
    {
        if (_hoeingHistory is null) return;
        try
        {
            var player = _roomManager.GetControlRoomPlayers(group).SingleOrDefault(member => member.ConnectionId == connectionId);
            if (player is not null) _hoeingHistory.ObserveDisconnected(group, player.PlayerUid, player.ClientInstanceId, DateTime.UtcNow);
        }
        catch (Exception exception) { _logger.LogWarning(exception, "锄地断线记录观察失败（不影响业务）"); }
    }

    // ====== 连接 Group 跟踪（自 CoordinatorHub 搬迁，语义不变）======

    /// <summary>每个连接当前所属的 SignalR Group 列表（用于轮换房间时清理旧 Group 订阅，
    /// 避免上一个房间关闭/广播时串扰到已切换到新房间的连接）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>>
        _connectionGroups = new();

    /// <summary>
    /// 把当前连接从所有旧 Group 中移除，确保后续广播不会串扰到这个连接。
    /// 多世界轮次切换时，玩家会从旧房间切到新房间，必须先离开旧 Group。
    /// </summary>
    private async Task LeaveAllGroupsAsync(GatewayHandlerContext ctx, string? excludeGroup = null)
    {
        if (!_connectionGroups.TryGetValue(ctx.ConnectionId, out var groups))
            return;
        // 拷贝避免迭代时被并发修改
        string[] toRemove;
        lock (groups)
        {
            toRemove = groups.Where(g => g != excludeGroup).ToArray();
        }
        foreach (var g in toRemove)
        {
            try
            {
                // 控制房间只撤销该连接自己的登记；与批次准入共用离房检查。
                if (g.StartsWith("CTRL_", StringComparison.Ordinal))
                {
                    await LeaveControlRoomAsync(ctx, g[5..]);
                    continue;
                }
                await _broadcaster.RemoveFromGroupAsync(ctx, g);
                lock (groups) { groups.Remove(g); }
                _logger.LogInformation("[GroupCleanup] 连接 {ConnId} 从旧 Group {Group} 移除",
                    ctx.ConnectionId, g);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[GroupCleanup] 连接 {ConnId} 离开 Group {Group} 失败（忽略）",
                    ctx.ConnectionId, g);
            }
        }
    }

    /// <summary>记录某连接已加入指定 Group，供 LeaveAllGroupsAsync 后续清理使用。</summary>
    private void TrackGroup(GatewayHandlerContext ctx, string groupName)
    {
        var set = _connectionGroups.GetOrAdd(ctx.ConnectionId, _ => new HashSet<string>());
        lock (set) { set.Add(groupName); }
    }

    /// <summary>记录某连接已离开指定 Group。</summary>
    private void UntrackGroup(GatewayHandlerContext ctx, string groupName)
    {
        if (_connectionGroups.TryGetValue(ctx.ConnectionId, out var set))
        {
            lock (set) { set.Remove(groupName); }
        }
    }

    // ====== RoomPhase 观测（《审核方案》§7.1.1：只推导 + 日志，不驱动）======

    /// <summary>
    /// 操作方法入口的 Phase 观测。routeReportActivity 由调用方从本族路线上报缓存取样。
    /// 观测失败绝不冒泡影响业务（纯日志设施）。
    /// </summary>
    private void ObservePhase(Room? room, string? roomCode, string trigger, bool routeReportActivity = false)
    {
        if (room == null || roomCode == null) return;
        try
        {
            _phaseObserver.Observe(room, roomCode, trigger, routeReportActivity);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[RoomPhase] 观测异常（已吞掉，不影响业务）：房间 {Code} 触发 {Trigger}", roomCode, trigger);
        }
    }
}
