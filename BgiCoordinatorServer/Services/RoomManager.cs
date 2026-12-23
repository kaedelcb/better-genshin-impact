using System.Collections.Concurrent;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BgiCoordinatorServer.Models;
using Microsoft.Extensions.Logging;

namespace BgiCoordinatorServer.Services;

public partial class RoomManager
{
    private const string CodeChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private const int CodeLength = 6;
    private const int MaxPlayers = 4;
    /// <summary>任务运行态（TaskRunning）超时秒数：超过该时长未收到成员续期上报，服务端自动复位为未运行（超时自愈，防崩溃残留）。</summary>
    internal const int TaskRunningTimeoutSec = 60;

    private readonly ConcurrentDictionary<string, Room> _rooms = new();
    // connectionId → roomCode 反向索引，加速查找
    private readonly ConcurrentDictionary<string, string> _connectionRoomMap = new();
    private readonly int _maxRooms;
    private readonly ILogger<RoomManager>? _logger;

    internal event Action<RoomLogGameSession>? RoomLogSessionCreated;
    internal event Action<RoomLogGameSession, DateTime>? RoomLogSessionEnded;

    private void NotifyRoomLogCreated(Room room)
    {
        var snapshot = RoomLogGameSession.Capture(room);
        if (RoomLogSessionCreated is not { } observers) return;
        foreach (Action<RoomLogGameSession> observer in observers.GetInvocationList())
            try { observer(snapshot); }
            catch (Exception exception) { _logger?.LogWarning(exception, "房间 {Code} 日志创建观察失败", room.Code); }
    }

    private void NotifyRoomLogEnded(Room room)
    {
        var snapshot = RoomLogGameSession.Capture(room);
        var endedAtUtc = DateTime.UtcNow;
        if (RoomLogSessionEnded is not { } observers) return;
        foreach (Action<RoomLogGameSession, DateTime> observer in observers.GetInvocationList())
            try { observer(snapshot, endedAtUtc); }
            catch (Exception exception) { _logger?.LogWarning(exception, "房间 {Code} 日志结束观察失败", room.Code); }
    }

    // 控制房间相关（multiplayer-hoeing-assistant）
    private readonly ConcurrentDictionary<string, List<ControlRoomPlayer>> _controlRooms = new();
    // 仅成功入房的执行端可恢复原登记；不能信任状态包自报的 UID。
    // 被同身份新连接替换后仍保留，断开/退组/转遥控端时撤销。所有访问与对应 players 共锁。
    private sealed record ControlRoomConnection(string PlayerUid, string ClientInstanceId, string MachineId, ControlRoomPlayer Player)
    {
        public HashSet<int> AcceptedOnlineGenerations { get; } = [];
    }
    private readonly ConcurrentDictionary<(string Group, string ConnectionId), ControlRoomConnection> _controlRoomConnections = new();
    // 新助手的普通上线意图与连接生命周期分离。每个执行端只保留最近一代，旧代次不会在重连后重新开批。
    private sealed record RecoverableOnlineIntent(int Generation, string State, DateTime RequestedAtUtc);
    private readonly ConcurrentDictionary<(string Group, string Uid, string Instance, string Machine), RecoverableOnlineIntent> _recoverableOnlineIntents = new();
    internal string RecoverableOnlineEpoch { get; } = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<(string Group, string Uid), DateTime> _recoverableOnlineStops = new();

    internal void RecordRecoverableOnlineStop(string group, IEnumerable<string> targets, DateTime now)
    {
        foreach (var uid in targets) _recoverableOnlineStops.AddOrUpdate((group, uid), now, (_, prior) => prior > now ? prior : now);
    }

    private static (string Group, string Uid, string Instance, string Machine) RecoverableOnlineKey(string group, ControlRoomPlayer player)
        => (group, player.PlayerUid, player.ClientInstanceId, player.MachineId);
    // 控制房间广播快照（带宽优化）：group → (uid → 上次广播时该成员的规范化 JSON 串)。
    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _controlRoomBroadcastSnapshots = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _remoteControlConnections = new();
    private readonly object _pendingCommandGate = new();
    private readonly Dictionary<(string Group, string Uid), List<RemoteCommand>> _pendingCommands = new();
    private static readonly TimeSpan OnlineIntentLifetime = TimeSpan.FromMinutes(30);
    private readonly TimeProvider _controlTime;
    internal DateTime ControlUtcNow => _controlTime.GetUtcNow().UtcDateTime;

    public RoomManager(int maxRooms = 50, ILogger<RoomManager>? logger = null, TimeProvider? controlTimeProvider = null)
    {
        _maxRooms = maxRooms;
        _logger = logger;
        _controlTime = controlTimeProvider ?? TimeProvider.System;
    }

    /// <summary>创建房间，返回唯一6位字母数字房间码。同一 UID 只保留最新房间。</summary>
    public string CreateRoom(string hostConnectionId, string playerName = "", List<string>? whitelist = null, string playerUid = "", int expectedPlayerCount = 4, string reportedVersion = "",
        string? hoeingBatchId = null, IReadOnlyList<string>? expectedParticipantUids = null,
        IReadOnlyList<string>? worldPlanParticipantUids = null, string? worldPlanId = null, string? protocol = null,
        RoomConfig? hostConfig = null, bool negotiateStandby = false, bool standbyOnly = false,
        IReadOnlyDictionary<string, bool>? requiredStandbyAssignments = null)
    {
        var endedRooms = new List<Room>();
        var fixedUids = expectedParticipantUids?.ToArray() ?? [];
        var plannedUids = worldPlanParticipantUids?.ToArray();
        if (plannedUids != null && (plannedUids.Length is < 1 or > 4 || plannedUids.Any(string.IsNullOrWhiteSpace)
            || plannedUids.Distinct(StringComparer.Ordinal).Count() != plannedUids.Length
            || !plannedUids.Contains(playerUid, StringComparer.Ordinal) || plannedUids.Length != expectedPlayerCount))
            throw new InvalidOperationException("world_plan_roster_invalid");
        if ((!string.IsNullOrWhiteSpace(hoeingBatchId) || fixedUids.Length > 0)
            && (string.IsNullOrWhiteSpace(hoeingBatchId) || fixedUids.Length is < 1 or > 4
                || fixedUids.Any(string.IsNullOrWhiteSpace) || fixedUids.Distinct(StringComparer.Ordinal).Count() != fixedUids.Length
                || !fixedUids.Contains(playerUid, StringComparer.Ordinal)))
            throw new InvalidOperationException("hoeing_start_roster_invalid");
        if (_rooms.Count >= _maxRooms)
            throw new InvalidOperationException("服务器房间数已达上限");

        // 同一 UID 只保留最新房间，关闭旧房间
        if (!string.IsNullOrEmpty(playerUid))
        {
            var oldRoomCodes = _rooms
                .Where(kv => kv.Value.Players.Count > 0
                    && kv.Value.Players[0].PlayerUid == playerUid
                    && kv.Value.HostConnectionId != hostConnectionId)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var oldCode in oldRoomCodes)
            {
                if (!_rooms.TryGetValue(oldCode, out var oldRoom)) continue;
                lock (oldRoom)
                    if (RemoveRoomLocked(oldCode, oldRoom)) endedRooms.Add(oldRoom);
            }
        }

        string code, sessionId;
        do
        {
            code = GenerateCode();
            sessionId = $"{code}-{Guid.NewGuid():N}";
        } while (!_rooms.TryAdd(code, new Room
        {
            Code = code,
            HostConnectionId = hostConnectionId,
            HoeingBatchId = string.IsNullOrWhiteSpace(hoeingBatchId) ? null : hoeingBatchId,
            ExpectedParticipantUids = fixedUids,
            WorldPlanParticipantUids = plannedUids,
            WorldPlanId = worldPlanId,
            Protocol = protocol ?? "legacy",
            HostConfig = hostConfig,
            CreatedAt = DateTime.UtcNow,
            // 服务端生成的会话身份（route-anchor）：区分房间实例，避免房间码复用导致跨实例串状态
            SessionId = sessionId,
            StandbyNegotiation = negotiateStandby ? new HostWorldExecution(sessionId, playerUid,
                standbyOnly || requiredStandbyAssignments?.Values.Contains(true) == true) : null,
            RequiredStandbyAssignments = requiredStandbyAssignments,
            Whitelist = whitelist ?? [],
            ExpectedPlayerCount = fixedUids.Length > 0 ? fixedUids.Length : expectedPlayerCount,
            HostBaselineVersion = reportedVersion ?? "",
            Players =
            [
                new PlayerInfo
                {
                    ConnectionId = hostConnectionId,
                    PlayerId = hostConnectionId,
                    PlayerName = string.IsNullOrEmpty(playerName) ? "房主" : playerName,
                    PlayerUid = playerUid,
                    ReportedVersion = reportedVersion ?? "",
                    Status = PlayerStatus.Waiting,
                    NegotiatesStandby = negotiateStandby, StandbyOnly = standbyOnly,
                    LastHeartbeat = DateTime.UtcNow
                }
            ]
        }));

        _connectionRoomMap[hostConnectionId] = code;
        foreach (var endedRoom in endedRooms) NotifyRoomLogEnded(endedRoom);
        if (_rooms.TryGetValue(code, out var createdRoom)) NotifyRoomLogCreated(createdRoom);
        return code;
    }

    /// <summary>加入房间，验证房间存在且人数 &lt; 4</summary>
    public (bool Success, string? Error) JoinRoom(string roomCode, string connectionId, string playerId,
        string playerName = "", string playerUid = "", string reportedVersion = "", string? standbySessionId = null,
        bool hasHostWorldCapability = false, Room? expectedRoom = null, bool standbyOnly = false)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return (false, "房间不存在");

        lock (room)
        {
            if (!_rooms.TryGetValue(roomCode, out var current) || !ReferenceEquals(current, room))
                return (false, "房间不存在");
            if ((expectedRoom != null && !ReferenceEquals(expectedRoom, room))
                || (!string.IsNullOrEmpty(standbySessionId) && (room.StandbyNegotiation == null || room.SessionId != standbySessionId)))
                return (false, "host_world_session_mismatch");
            if (_connectionRoomMap.TryGetValue(connectionId, out var activeCode) && activeCode != roomCode
                && _rooms.TryGetValue(activeCode, out var activeRoom) && activeRoom.HostWorld != null)
                return (false, "host_world_other_room");
            if (standbyOnly && room.StandbyNegotiation == null) return (false, "player_standby_room_unsupported");
            if (room.WorldPlanParticipantUids is { } planned && !planned.Contains(playerUid, StringComparer.Ordinal))
                return (false, "world_plan_not_participant");
            if (room.HoeingBatchId is not null && !room.ExpectedParticipantUids.Contains(playerUid, StringComparer.Ordinal))
                return (false, "hoeing_start_not_participant");
            if (room.RequiredStandbyAssignments is { } assignments
                && (!assignments.TryGetValue(playerUid, out var requiredStandby) || requiredStandby != standbyOnly))
                return (false, "player_standby_identity_mismatch");
            if (room.StandbyNegotiation != null && (room.HostWorld != null || hasHostWorldCapability || standbyOnly))
                return JoinHostWorldLocked(room, connectionId, playerId, playerName, playerUid, reportedVersion,
                    hasHostWorldCapability, standbySessionId, standbyOnly);
            if (room.WorldPlanParticipantUids != null && room.Players.Any(p => p.PlayerUid == playerUid && p.ConnectionId != connectionId
                && !room.GracePendingMembers.ContainsKey(p.ConnectionId)
                && DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2)))
                return (false, "world_plan_duplicate_participant");
            if (room.HoeingBatchId is not null && room.Players.Any(p => p.PlayerUid == playerUid
                && p.ConnectionId != connectionId && !room.GracePendingMembers.ContainsKey(p.ConnectionId)
                && DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2)))
                return (false, "hoeing_start_duplicate_participant");
            // 房主恢复必须匹配原 UID，不能由同名成员接管。开锄后的新连接等待旧连接进入宽限期。
            var host = room.Players.FirstOrDefault(p => p.ConnectionId == room.HostConnectionId);
            if (host != null && !string.IsNullOrWhiteSpace(host.PlayerUid) && host.ConnectionId != connectionId
                && (room.IsStarted || room.IsHostReconnecting))
            {
                if (host.PlayerUid == playerUid)
                {
                    if (!room.GracePendingMembers.TryGetValue(host.ConnectionId, out var deadline))
                        return (false, "hoeing_start_duplicate_participant");
                    if (deadline <= DateTime.UtcNow) return (false, "房主重连宽限期已结束");
                }
                else if (room.HoeingBatchId is null && room.WorldPlanParticipantUids is null
                    && !string.IsNullOrEmpty(playerName) && host.PlayerName == playerName)
                    return (false, "房主身份不匹配");
            }
            // === 宽限期内重连复用（resilience-framework §2c）===
            var graceMember = room.Players.FirstOrDefault(p =>
                room.GracePendingMembers.ContainsKey(p.ConnectionId) &&
                ((!string.IsNullOrEmpty(playerUid) && p.PlayerUid == playerUid) ||
                 (p.ConnectionId != room.HostConnectionId && room.HoeingBatchId is null && room.WorldPlanParticipantUids is null
                    && !string.IsNullOrEmpty(playerName) && p.PlayerName == playerName)));
            if (graceMember != null)
            {
                if (room.GracePendingMembers[graceMember.ConnectionId] <= DateTime.UtcNow)
                    return (false, "成员重连宽限期已结束");
                // 已协商过会话的房主要走绑定校验，不能通过普通加入入口绕过。
                if (graceMember.ConnectionId == room.HostConnectionId && room.StandbyNegotiation != null)
                    return (false, "host_world_session_mismatch");
                RebindGraceMemberLocked(room, graceMember, connectionId, reportedVersion ?? "");
                _logger?.LogInformation("[JoinRoom] 玩家 {Name} 宽限期内重连复用，房间 {Code}", playerName, roomCode);
                return (true, null);
            }

            // 白名单检查（按玩家名称），房主自己（同 UID 或同名）跳过检查
            var isHost = room.Players.Count > 0 &&
                ((!string.IsNullOrEmpty(playerUid) && room.Players[0].PlayerUid == playerUid) ||
                 (!string.IsNullOrEmpty(playerName) && room.Players[0].PlayerName == playerName));
            if (!isHost && room.Whitelist.Count > 0 && !room.Whitelist.Contains(playerName))
                return (false, "不在白名单中");

            // === 重连判定：现有玩家集合中存在同名 / 同 UID 即视为重连（spec lock-room-after-start §3.1）===
            // 重连场景必须绕过 IsStarted / ExpectedPlayerCount / MaxPlayers 三个限制，
            // 走下方"替换 ConnectionId"分支放行（bugfix §2.4 / §3.2）。
            var reconnectByName = room.HoeingBatchId is null && room.WorldPlanParticipantUids is null && !string.IsNullOrEmpty(playerName)
                ? room.Players.FirstOrDefault(p => p.PlayerName == playerName)
                : null;
            var reconnectByUid = !string.IsNullOrEmpty(playerUid)
                ? room.Players.FirstOrDefault(p => p.PlayerUid == playerUid)
                : null;
            var isReconnect = reconnectByName != null || reconnectByUid != null;

            // === IsStarted 锁定（spec lock-room-after-start §2.1）：开锄后拒绝非重连新玩家 ===
            if (!isReconnect && (room.IsStarted || room.StandbyNegotiation is { Snapshot.Phase: "regular" }))
                return (false, "房间已开锄");

            // === ExpectedPlayerCount 上限（spec lock-room-after-start §2.2）：人数已达房主声明的期望值时拒绝 ===
            if (!isReconnect && room.Players.Count >= room.ExpectedPlayerCount)
                return (false, $"房间已满（{room.ExpectedPlayerCount}人）");

            var replacingHost = false;
            if (room.Players.Count >= MaxPlayers)
            {
                // Allow replacement if same playerName already exists
                var existing = room.Players.FirstOrDefault(p => room.HoeingBatchId is not null || room.WorldPlanParticipantUids != null
                    ? p.PlayerUid == playerUid : p.PlayerName == playerName && !string.IsNullOrEmpty(playerName));
                if (existing == null)
                    return (false, "房间已满（最多4人）");

                // Replace old connection with new one
                RemoveConnectionMappingLocked(existing.ConnectionId, roomCode);
                foreach (var set in room.ArrivalSets.Values)
                {
                    if (set.Remove(existing.ConnectionId))
                        set.Add(connectionId);
                }
                foreach (var set in room.FightDoneSets.Values)
                {
                    if (set.Remove(existing.ConnectionId))
                        set.Add(connectionId);
                }
                foreach (var set in room.FightParticipantSets.Values)
                {
                    if (set.Remove(existing.ConnectionId))
                        set.Add(connectionId);
                }
                // 如果被替换的是房主，同步更新 HostConnectionId
                if (room.HostConnectionId == existing.ConnectionId)
                {
                    room.HostConnectionId = connectionId;
                    replacingHost = true;
                }
                room.Players.Remove(existing);
            }

            // Replace existing player with same name (reconnect scenario)
            var existingByName = room.Players.FirstOrDefault(p => room.HoeingBatchId is not null || room.WorldPlanParticipantUids != null
                ? p.PlayerUid == playerUid : p.PlayerName == playerName && !string.IsNullOrEmpty(playerName));
            if (existingByName != null)
            {
                RemoveConnectionMappingLocked(existingByName.ConnectionId, roomCode);
                foreach (var set in room.ArrivalSets.Values)
                {
                    if (set.Remove(existingByName.ConnectionId))
                        set.Add(connectionId);
                }
                foreach (var set in room.FightDoneSets.Values)
                {
                    if (set.Remove(existingByName.ConnectionId))
                        set.Add(connectionId);
                }
                foreach (var set in room.FightParticipantSets.Values)
                {
                    if (set.Remove(existingByName.ConnectionId))
                        set.Add(connectionId);
                }
                // 如果被替换的是房主，同步更新 HostConnectionId
                if (room.HostConnectionId == existingByName.ConnectionId)
                {
                    room.HostConnectionId = connectionId;
                    replacingHost = true;
                }
                room.Players.Remove(existingByName);
            }

            if (room.Players.Any(p => p.ConnectionId == connectionId))
                return (false, "已在房间中");

            var joinedPlayer = new PlayerInfo
            {
                ConnectionId = connectionId,
                PlayerId = playerId,
                PlayerName = string.IsNullOrEmpty(playerName) ? $"玩家{room.Players.Count + 1}" : playerName,
                PlayerUid = playerUid,
                ReportedVersion = reportedVersion ?? "",
                Status = PlayerStatus.Waiting,
                LastHeartbeat = DateTime.UtcNow
            };
            if (replacingHost && (room.HoeingBatchId != null || room.WorldPlanParticipantUids != null))
                room.Players.Insert(0, joinedPlayer);
            else
                room.Players.Add(joinedPlayer);
            _connectionRoomMap[connectionId] = roomCode;
        }

        return (true, null);
    }

    /// <summary>从所有房间移除该连接，返回受影响的房间码列表</summary>
    public List<string> LeaveRoom(string connectionId)
    {
        var affected = new List<string>();
        Room? endedRoom = null;

        if (_connectionRoomMap.TryRemove(connectionId, out var roomCode))
        {
            if (_rooms.TryGetValue(roomCode, out var room))
            {
                lock (room)
                {
                    if (room.HostWorld is { } standby && connectionId == room.HostConnectionId)
                    {
                        if (RemoveRoomLocked(roomCode, room)) endedRoom = room;
                    }
                    else if (room.Players.FirstOrDefault(p => p.ConnectionId == connectionId) is { } leaving)
                    {
                        room.Players.Remove(leaving);
                        room.RoundOrderStartup?.Result.TrySetResult(false);
                        if (room.IsStarted && !leaving.StandbyOnly) room.HostWorld?.Abort("executor_left");
                    }
                    // 清理该连接在各同步集合中的记录
                    foreach (var set in room.ArrivalSets.Values)
                        set.Remove(connectionId);
                    foreach (var set in room.FightDoneSets.Values)
                        set.Remove(connectionId);
                    foreach (var set in room.FightParticipantSets.Values)
                        set.Remove(connectionId);
                    room.WorldJoinedSet.Remove(connectionId);
                    room.RouteVerificationDoneSet.Remove(connectionId);

                    // 房间空了则删除
                    if (room.Players.Count == 0)
                        _rooms.TryRemove(roomCode, out endedRoom);
                }
                affected.Add(roomCode);
            }
        }

        if (endedRoom is not null) NotifyRoomLogEnded(endedRoom);
        return affected;
    }

    /// <summary>记录到达，当房间内所有在线成员均到达时返回 true</summary>
    public bool RecordArrival(string roomCode, string syncPointId, string connectionId)
    {
        return RecordArrival(roomCode, syncPointId, connectionId, 0);
    }

    /// <summary>
    /// 记录到达，当指定数量的玩家到达时返回 true
    /// </summary>
    /// <param name="roomCode">房间码</param>
    /// <param name="syncPointId">同步点ID</param>
    /// <param name="connectionId">连接ID</param>
    /// <param name="expectedCount">预期到达人数，0表示使用房间总人数</param>
    /// <returns>是否已达到预期人数</returns>
    public bool RecordArrival(string roomCode, string syncPointId, string connectionId, int expectedCount)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return false;

        lock (room)
        {
            if (!room.AllowsRouteReport(connectionId)) return false;
            if (!room.ArrivalSets.TryGetValue(syncPointId, out var arrivals))
            {
                arrivals = [];
                room.ArrivalSets[syncPointId] = arrivals;
            }

            arrivals.Add(connectionId);
            // 恢复期间保留到达回执，等成员回到原房间后再产生新的同步放行。
            if (room.BlocksRegularRoomAdvance) return false;

            // 如果指定了预期人数，使用指定人数判断
            if (expectedCount > 0 && room.HostWorld == null)
            {
                return arrivals.Count >= expectedCount;
            }
            
            // 否则使用原有的"所有在线成员"判断
            return AllRouteExecutorsReported(room, arrivals);
        }
    }

    /// <summary>
    /// 清理指定同步点的到达集合（用于新一轮开始时清除旧数据）
    /// </summary>
    public void ClearArrivalSet(string roomCode, string syncPointId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return;

        lock (room)
        {
            room.ArrivalSets.Remove(syncPointId);
            room.ArrivalSetProgress.Remove(syncPointId);
        }
    }

    /// <summary>
    /// 从指定同步点的到达集合中移除单个连接（collective-stuck-orphan-arrivalset fix）。
    /// 用于 WaitForAllPlayers 对晚到/孤立落后调用方单独补发 AllArrived 后清理其到达记录，
    /// 避免"已放行但集合仍挂着该连接"的孤儿记录喂饱集体卡死判定（C1 计数虚高、C3 永不变）。
    /// 集合清空后连同 dict key 与 ArrivalSetProgress 一并删除。
    /// </summary>
    public void RemoveArrival(string roomCode, string syncPointId, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return;

        lock (room)
        {
            if (!room.ArrivalSets.TryGetValue(syncPointId, out var arrivals))
                return;
            arrivals.Remove(connectionId);
            if (arrivals.Count == 0)
            {
                room.ArrivalSets.Remove(syncPointId);
                room.ArrivalSetProgress.Remove(syncPointId);
            }
        }
    }

    /// <summary>记录战斗完成，当房间内所有在线成员均完成时返回 true</summary>
    public bool RecordFightDone(string roomCode, string syncPointId, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return false;

        lock (room)
        {
            if (!room.AllowsRouteReport(connectionId)) return false;
            // 周期复位（design §11.3）：与 RecordFightParticipant 对称，防止"投票先于参与者上报到达"
            // 时读到上一轮残留集合（网络乱序兜底，D2）。
            if (room.FightDoneBroadcasted.Contains(syncPointId))
            {
                room.FightParticipantSets.Remove(syncPointId);
                room.FightDoneSets.Remove(syncPointId);
                room.FightDoneBroadcasted.Remove(syncPointId);
            }

            if (!room.FightDoneSets.TryGetValue(syncPointId, out var doneSet))
            {
                doneSet = [];
                room.FightDoneSets[syncPointId] = doneSet;
            }

            doneSet.Add(connectionId);
            if (room.BlocksRegularRoomAdvance) return false;

            // multiplayer-shared-fight-end-quorum-sync: 开关关闭维持现状全员语义（零回归）
            if (!(room.HostConfig?.SharedFightEndQuorumEnabled ?? false))
                return AllRouteExecutorsReported(room, doneSet);

            // 开关开启：配额 + 战斗参与者分母
            var participants = room.FightParticipantSets.TryGetValue(syncPointId, out var ps) && ps.Count > 0
                ? ps
                : doneSet;
            var reached = SharedFightEndQuorumDecisions.IsQuorumReached(
                doneSet.Count, participants.Count, room.HostConfig?.SharedFightEndQuorumRatio ?? 0.5);

            if (reached)
            {
                // 标记该 syncKey 已广播终态 → 下一拨参与者/投票触发周期复位（design §11.3）
                room.FightDoneBroadcasted.Add(syncPointId);
            }
            return reached;
        }
    }

    /// <summary>
    /// Reads (and, when necessary, finalizes) the authoritative fight-end state.
    /// This is the replay path for a client that missed the AllFightDone event.
    /// The returned ShouldBroadcast flag is true only for the caller that first
    /// observes a reached quorum, so repeated queries remain idempotent.
    /// </summary>
    public FightDoneStatus GetFightDoneStatus(string roomCode, string syncKey)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return new(false, 0, 0, 0, false);

        lock (room)
        {
            room.FightDoneSets.TryGetValue(syncKey, out var doneSet);
            room.FightParticipantSets.TryGetValue(syncKey, out var participantSet);

            var doneCount = doneSet?.Count ?? 0;
            var participantCount = participantSet is { Count: > 0 }
                ? participantSet.Count
                : doneCount;
            var alreadyBroadcast = room.FightDoneBroadcasted.Contains(syncKey);

            var enabled = room.HostConfig?.SharedFightEndQuorumEnabled ?? false;
            var required = enabled
                ? RequiredDoneCount(participantCount, room.HostConfig?.SharedFightEndQuorumRatio ?? 0.5)
                : room.HostWorld?.Snapshot.ExecutorUids.Count ?? participantCount;
            var terminal = alreadyBroadcast || (!room.BlocksRegularRoomAdvance && (enabled
                ? SharedFightEndQuorumDecisions.IsQuorumReached(doneCount, participantCount,
                    room.HostConfig?.SharedFightEndQuorumRatio ?? 0.5)
                : doneCount > 0 && AllRouteExecutorsReported(room, doneSet ?? [])));

            var shouldBroadcast = terminal && !alreadyBroadcast && enabled;
            if (shouldBroadcast)
                room.FightDoneBroadcasted.Add(syncKey);

            return new(terminal, doneCount, participantCount, required, shouldBroadcast);
        }
    }

    private static int RequiredDoneCount(int participantCount, double ratio)
    {
        if (participantCount <= 0) return 0;
        var threshold = (int)Math.Ceiling(participantCount * SharedFightEndQuorumDecisions.ClampRatio(ratio));
        return Math.Max(1, threshold);
    }

    /// <summary>记录战斗参与者（按 syncKey 分组，配额分母用）。multiplayer-shared-fight-end-quorum-sync spec。</summary>
    public void RecordFightParticipant(string roomCode, string syncKey, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room)) return;
        lock (room)
        {
            if (!room.AllowsRouteReport(connectionId)) return;
            // 周期复位（design §11.3）：若该 syncKey 上一轮已广播终态，首个新参与者触发清空，开启新一轮，
            // 消除上一拨战斗在同一战斗点的残留 connectionId/done 票（D2 污染修复）。
            if (room.FightDoneBroadcasted.Contains(syncKey))
            {
                room.FightParticipantSets.Remove(syncKey);
                room.FightDoneSets.Remove(syncKey);
                room.FightDoneBroadcasted.Remove(syncKey);
            }
            if (!room.FightParticipantSets.TryGetValue(syncKey, out var set))
            {
                set = [];
                room.FightParticipantSets[syncKey] = set;
            }
            set.Add(connectionId);
        }
    }

    /// <summary>记录路线验证完成，当房间内所有在线成员均完成时返回 true</summary>
    public bool RecordRouteVerificationDone(string roomCode, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return false;

        lock (room)
        {
            if (!room.AllowsRouteReport(connectionId)) return false;
            room.RouteVerificationDoneSet.Add(connectionId);
            
            // 清理已离线玩家的验证记录
            var onlineConnectionIds = room.RouteExecutors
                .Where(p => room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2))
                .Select(p => p.ConnectionId)
                .ToHashSet();
                
            room.RouteVerificationDoneSet.IntersectWith(onlineConnectionIds);
            
            return AllRouteExecutorsReported(room, room.RouteVerificationDoneSet);
        }
    }

    /// <summary>
    /// 记录成员达经验上限，当所有在线成员均处于达上限态且本轮未广播过时返回 true。
    /// multiplayer-hoeing-exp-cap-stop + exp-cap-prefinal-stop-by-two-noexp（提前停止）。
    /// 广播条件：ExpCapArmed ∧ 全员 ∈ (ExpCapReachedSet ∪ TwoConsecutiveNoExpSet)。
    /// </summary>
    public bool RecordExpCapReached(string roomCode, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return false;

        lock (room)
        {
            if (!room.AllowsRouteReport(connectionId)) return false;
            if (room.ExpCapBroadcasted) return false; // 本轮已广播，幂等短路

            room.ExpCapReachedSet.Add(connectionId);

            // 在线清理（与 RecordRouteVerificationDone 对称）
            var onlineConnectionIds = room.RouteExecutors
                .Where(p => room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2))
                .Select(p => p.ConnectionId)
                .ToHashSet();
            room.ExpCapReachedSet.IntersectWith(onlineConnectionIds);
            room.TwoConsecutiveNoExpSet.IntersectWith(onlineConnectionIds);

            // 团队 arming 门控（multiplayer-hoeing-exp-cap-stop R7.4）：全员上报 且 团队已 arming 才广播。
            // 收紧不放宽（P11）：未 arming 时即便全员上报也不广播，防"重启空线路误停"。
            // exp-cap-prefinal-stop-by-two-noexp：提前停止——ExpCapReachedSet ∪ TwoConsecutiveNoExpSet 覆盖全员即可。
            if (room.ExpCapArmed && AllRouteExecutorsReported(room, room.ExpCapReachedSet))
            {
                room.ExpCapBroadcasted = true;
                room.HostWorld?.ReachExpCap();
                return true;
            }
            if (room.ExpCapArmed && IsAllOnlineMembersInEitherSet(room, room.ExpCapReachedSet, room.TwoConsecutiveNoExpSet))
            {
                room.ExpCapBroadcasted = true;
                room.HostWorld?.ReachExpCap();
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 记录团队 arming（任意成员吃到经验，或连续 5 场无经验兜底触发）。置 ExpCapArmed=true 并重查广播条件：
    /// 若此前已全员上报但因未 arming 未广播（全员满级 + 全部走兜底自点亮场景），此刻补触发广播，返回 true。
    /// 否则返回 false。multiplayer-hoeing-exp-cap-stop R7.3/R7.5 + exp-cap-prefinal-stop-by-two-noexp。
    /// </summary>
    public bool RecordExpArmed(string roomCode, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return false;

        lock (room)
        {
            if (!room.AllowsRouteReport(connectionId)) return false;
            if (room.ExpCapBroadcasted) return false; // 本轮已广播，幂等短路

            room.ExpCapArmed = true;

            // 在线清理（与 RecordExpCapReached 对称），再重查广播条件（解全员满级死锁）
            var onlineConnectionIds = room.RouteExecutors
                .Where(p => room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2))
                .Select(p => p.ConnectionId)
                .ToHashSet();
            room.ExpCapReachedSet.IntersectWith(onlineConnectionIds);
            room.TwoConsecutiveNoExpSet.IntersectWith(onlineConnectionIds);

            if (AllRouteExecutorsReported(room, room.ExpCapReachedSet))
            {
                room.ExpCapBroadcasted = true;
                room.HostWorld?.ReachExpCap();
                return true;
            }
            // exp-cap-prefinal-stop-by-two-noexp：arming 后重查提前停止条件
            if (IsAllOnlineMembersInEitherSet(room, room.ExpCapReachedSet, room.TwoConsecutiveNoExpSet))
            {
                room.ExpCapBroadcasted = true;
                room.HostWorld?.ReachExpCap();
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 撤回成员达上限（又检测到经验）。仅在本轮未广播时从集合移除。
    /// multiplayer-hoeing-exp-cap-stop + exp-cap-prefinal-stop-by-two-noexp（同时清理预警集合）。
    /// </summary>
    public void RecordExpCapCleared(string roomCode, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room)) return;
        lock (room)
        {
            if (!room.AllowsRouteReport(connectionId)) return;
            if (room.ExpCapBroadcasted) return; // 已广播，撤回无意义
            room.ExpCapReachedSet.Remove(connectionId);
            room.TwoConsecutiveNoExpSet.Remove(connectionId);
        }
    }

    /// <summary>
    /// 记录"连续2场无经验预警"上报（exp-cap-prefinal-stop-by-two-noexp）。
    /// 幂等：重复上报直接加入集合。重查提前停止广播条件。
    /// </summary>
    public bool RecordTwoConsecutiveNoExp(string roomCode, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return false;

        lock (room)
        {
            if (!room.AllowsRouteReport(connectionId)) return false;
            if (room.ExpCapBroadcasted) return false;

            room.TwoConsecutiveNoExpSet.Add(connectionId);

            // 在线清理
            var onlineConnectionIds = room.RouteExecutors
                .Where(p => room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2))
                .Select(p => p.ConnectionId)
                .ToHashSet();
            room.TwoConsecutiveNoExpSet.IntersectWith(onlineConnectionIds);
            room.ExpCapReachedSet.IntersectWith(onlineConnectionIds);

            // exp-cap-prefinal-stop-by-two-noexp：arming ∧ 全员覆盖 → 广播
            if (room.ExpCapArmed && IsAllOnlineMembersInEitherSet(room, room.ExpCapReachedSet, room.TwoConsecutiveNoExpSet))
            {
                room.ExpCapBroadcasted = true;
                room.HostWorld?.ReachExpCap();
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 撤回"连续2场无经验预警"（又检测到经验）。exp-cap-prefinal-stop-by-two-noexp。
    /// </summary>
    public void RecordTwoConsecutiveNoExpCleared(string roomCode, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room)) return;
        lock (room)
        {
            if (!room.AllowsRouteReport(connectionId)) return;
            if (room.ExpCapBroadcasted) return;
            room.TwoConsecutiveNoExpSet.Remove(connectionId);
        }
    }

    /// <summary>
    /// 判断所有在线成员是否至少属于 setA 或 setB 之一。
    /// exp-cap-prefinal-stop-by-two-noexp：提前停止的核心判断。
    /// 版本A（实时解锁）：2场无经验（setB）只有在团队已有人正式达4场上限（setA 非空）时才参与判定；
    /// setA 为空时 setB 视为空集，退化为"全员必须都在 setA"（全员连续4场无经验才算上限）。
    /// 这样避免"无人到4场、全员仅靠连续2场无经验就被提前停止"的误停。
    /// </summary>
    private static bool IsAllOnlineMembersInEitherSet(Room room, HashSet<string> setA, HashSet<string> setB)
    {
        var onlinePlayers = room.RouteExecutors
            .Where(p => room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2))
            .ToList();

        if (onlinePlayers.Count == 0) return false;

        // 版本A门控：setA（已正式达上限/4场）非空才解锁 2场（setB）参与判定。
        var effectiveB = setA.Count > 0 ? setB : [];

        return onlinePlayers.All(p => setA.Contains(p.ConnectionId) || effectiveB.Contains(p.ConnectionId));
    }

    public (int OnlineCount, int ReportedCount) GetRouteVerificationStatus(string roomCode)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return (0, 0);

        lock (room)
        {
            var onlineCount = room.RouteExecutors
                .Count(p => room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2));
            var reportedCount = room.RouteVerificationDoneSet.Count;
            return (onlineCount, reportedCount);
        }
    }

    /// <summary>记录已加入世界，当所有在线成员均加入时返回 true</summary>
    public bool RecordWorldJoined(string roomCode, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return false;

        lock (room)
        {
            if (!room.Players.Any(p => p.ConnectionId == connectionId)) return false;
            room.WorldJoinedSet.Add(connectionId);
            if (room.HoeingBatchId is not null || room.WorldPlanParticipantUids != null)
                return GetHoeingStartupReadyLocked(room).Ready;
            return AllOnlineMembersReported(room, room.WorldJoinedSet);
        }
    }

    public void ResetWorldJoinedSet(string roomCode)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return;
        lock (room)
        {
            if (room.StandbyNegotiation is { Snapshot.Phase: not "waiting" })
                throw new InvalidOperationException("host_world_reset_after_start");
            room.WorldJoinedSet.Clear();
        }
    }

    internal HoeingStartupReadySnapshot GetHoeingStartupReadyLocked(Room room)
    {
        var expected = (room.WorldPlanParticipantUids ?? room.ExpectedParticipantUids).ToArray();
        var now = DateTime.UtcNow;
        var joined = expected.Where(uid =>
        {
            var live = room.Players.Where(p => p.PlayerUid == uid
                && !room.GracePendingMembers.ContainsKey(p.ConnectionId)
                && now - p.LastHeartbeat < TimeSpan.FromMinutes(2)
                && _connectionRoomMap.TryGetValue(p.ConnectionId, out var code) && code == room.Code).ToArray();
            return live.Length == 1 && room.WorldJoinedSet.Contains(live[0].ConnectionId);
        }).ToArray();
        return new HoeingStartupReadySnapshot(room.HoeingBatchId ?? "", expected, joined,
            (room.HoeingBatchId is not null || room.WorldPlanParticipantUids != null)
            && expected.Length > 0 && expected.Distinct(StringComparer.Ordinal).Count() == expected.Length
            && expected.Length == joined.Length);
    }

    public int GetWorldJoinedCount(string roomCode)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return 0;
        lock (room)
        {
            if (room.WorldPlanParticipantUids != null)
                return GetHoeingStartupReadyLocked(room).WorldJoinedUids.Count;
            return room.WorldJoinedSet.Count;
        }
    }

    /// <summary>更新房间白名单</summary>
    public void UpdateWhitelist(string roomCode, List<string> whitelist)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return;

        lock (room)
        {
            room.Whitelist = whitelist;
        }
    }

    /// <summary>获取所有未满的在线房间摘要</summary>
    public List<RoomSummary> GetOnlineRooms()
    {
        var result = new List<RoomSummary>();
        foreach (var (code, room) in _rooms)
        {
            lock (room)
            {
                // spec lock-room-after-start §3.2：物理上限 + 已开锄 + 人数已达期望值 三道过滤
                if (!room.IsStarted
                    && room.Players.Count < room.ExpectedPlayerCount
                    && room.Players.Count < MaxPlayers)
                {
                    result.Add(new RoomSummary
                    {
                        Code = code,
                        HostName = room.Players.Count > 0 ? room.Players[0].PlayerName : "",
                        HostUid = room.Players.Count > 0 ? room.Players[0].PlayerUid : "",
                        PlayerCount = room.Players.Count,
                        ExpectedPlayerCount = room.ExpectedPlayerCount,
                        MaxPlayers = MaxPlayers
                    });
                }
            }
        }
        return result;
    }

    public Room? GetRoom(string roomCode)
    {
        _rooms.TryGetValue(roomCode, out var room);
        return room;
    }

    /// <summary>删除整个房间及其所有玩家的映射；只清理仍属于该房间实例的状态。</summary>
    public void DeleteRoom(string roomCode)
    {
        if (!_rooms.TryGetValue(roomCode, out var room)) return;
        lock (room)
        {
            if (!RemoveRoomLocked(roomCode, room)) return;
        }
        NotifyRoomLogEnded(room);
    }

    // 调用方持有 room 锁；条件移除避免旧房间/旧连接清理覆盖后继身份。
    private bool RemoveRoomLocked(string roomCode, Room room)
    {
        if (!_rooms.TryGetValue(roomCode, out var current) || !ReferenceEquals(current, room)) return false;
        RetainHostWorldLocked(room);
        if (!_rooms.TryRemove(new KeyValuePair<string, Room>(roomCode, room))) return false;
        room.RerunExecution?.Abort("RoomClosed");
        room.RoundOrderStartup?.Result.TrySetResult(false);
        foreach (var player in room.Players)
            RemoveConnectionMappingLocked(player.ConnectionId, roomCode);
        return true;
    }

    private void RemoveConnectionMappingLocked(string connectionId, string roomCode)
        => _connectionRoomMap.TryRemove(new KeyValuePair<string, string>(connectionId, roomCode));

    // 原房间和原玩家对象不变，只原子迁移连接标识及已有事实，不制造新的到达/战斗回执。
    private void RebindGraceMemberLocked(Room room, PlayerInfo member, string connectionId, string reportedVersion)
    {
        var oldConnection = member.ConnectionId;
        room.GracePendingMembers.Remove(oldConnection);
        void Rebind(HashSet<string> set)
        {
            if (set.Remove(oldConnection)) set.Add(connectionId);
        }
        foreach (var set in room.ArrivalSets.Values) Rebind(set);
        foreach (var set in room.FightDoneSets.Values) Rebind(set);
        foreach (var set in room.FightParticipantSets.Values) Rebind(set);
        Rebind(room.WorldJoinedSet);
        Rebind(room.RouteVerificationDoneSet);
        Rebind(room.ExpCapReachedSet);
        Rebind(room.TwoConsecutiveNoExpSet);
        if (room.ActiveCollectiveSkip is { } skip)
        {
            Rebind(skip.RequiredConnectionIds);
            Rebind(skip.AppliedConnectionIds);
            Rebind(skip.FailedConnectionIds);
        }
        foreach (var candidate in room.KazuhaCandidates.Where(c => c.ConnectionId == oldConnection))
            candidate.ConnectionId = connectionId;
        if (room.KazuhaCollect.KazuhaConnectionId == oldConnection)
            room.KazuhaCollect.KazuhaConnectionId = connectionId;
        if (room.HostConnectionId == oldConnection) room.HostConnectionId = connectionId;
        RemoveConnectionMappingLocked(oldConnection, room.Code);
        member.ConnectionId = connectionId;
        member.ReportedVersion = reportedVersion;
        member.LastHeartbeat = DateTime.UtcNow;
        _connectionRoomMap[connectionId] = room.Code;
    }

    /// <summary>预判交接专用的条件退出。旧请求只移除其指向的房间实例，绝不操作后继房间。</summary>
    public bool EndRoomIfMatches(string roomCode, string sessionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room)) return false;
        lock (room)
        {
            if (room.SessionId != sessionId || !_rooms.TryGetValue(roomCode, out var current)
                || !ReferenceEquals(room, current) || !RemoveRoomLocked(roomCode, room)) return false;
        }
        NotifyRoomLogEnded(room);
        return true;
    }

    /// <summary>在当前成员锁内确定断线身份；迟到的旧连接回调不再影响已重连成员。</summary>
    internal GameDisconnectResult? BeginGameDisconnect(string connectionId, DateTime utcNow, TimeSpan memberGrace)
    {
        var (room, roomCode) = GetRoomByConnectionId(connectionId);
        if (room is null || roomCode is null) return null;
        bool wasHost, closedRoom;
        lock (room)
        {
            if (!_rooms.TryGetValue(roomCode, out var current) || !ReferenceEquals(current, room)
                || !_connectionRoomMap.TryGetValue(connectionId, out var mappedRoom) || mappedRoom != roomCode
                || !room.Players.Any(p => p.ConnectionId == connectionId)) return null;
            wasHost = room.HostConnectionId == connectionId;
            // 普通锄地房主可凭原 UID 恢复房间；借世界专用协商及无 UID 的旧房主保持原关闭语义。
            closedRoom = wasHost && (room.StandbyNegotiation?.Snapshot.Phase is not (null or "regular")
                || !room.Players.Any(p => p.ConnectionId == connectionId && !string.IsNullOrWhiteSpace(p.PlayerUid)));
            if (closedRoom)
            {
                if (!RemoveRoomLocked(roomCode, room)) return null;
            }
            else
            {
                // 重复断线回调不能延长原宽限期。
                var grace = room.UsesActiveHoeingReconnectGrace ? Room.ActiveHoeingReconnectGrace : memberGrace;
                room.GracePendingMembers.TryAdd(connectionId, utcNow + grace);
            }
        }
        if (closedRoom) NotifyRoomLogEnded(room);
        return new GameDisconnectResult(room, roomCode, wasHost, closedRoom);
    }

    public (Room? Room, string? RoomCode) GetRoomByConnectionId(string connectionId)
    {
        if (_connectionRoomMap.TryGetValue(connectionId, out var roomCode)
            && _rooms.TryGetValue(roomCode, out var room))
            return (room, roomCode);

        return (null, null);
    }

    public void UpdateHeartbeat(string connectionId)
    {
        if (_connectionRoomMap.TryGetValue(connectionId, out var roomCode)
            && _rooms.TryGetValue(roomCode, out var room))
        {
            lock (room)
            {
                var player = room.Players.FirstOrDefault(p => p.ConnectionId == connectionId);
                if (player != null)
                    player.LastHeartbeat = DateTime.UtcNow;
            }
        }
    }

    /// <summary>带路线进度信息的心跳更新（需求 6）</summary>
    public void UpdateHeartbeatWithProgress(string connectionId, int routeIndex, DateTime routeStartTime, double routeEstimatedSeconds)
    {
        if (_connectionRoomMap.TryGetValue(connectionId, out var roomCode)
            && _rooms.TryGetValue(roomCode, out var room))
        {
            lock (room)
            {
                var player = room.Players.FirstOrDefault(p => p.ConnectionId == connectionId);
                if (player != null)
                {
                    player.LastHeartbeat = DateTime.UtcNow;
                    if (!room.AllowsRouteReport(connectionId)) return;
                    player.CurrentRouteIndex = routeIndex;
                    player.RouteStartTime = routeStartTime;
                    player.RouteEstimatedSeconds = routeEstimatedSeconds;
                }
            }
        }
    }

    /// <summary>
    /// 带完整状态的心跳更新（multiplayer-abnormal-wait-coordination 需求 1.2）
    /// 更新玩家心跳时间、路线索引、异常状态和等待点信息
    /// </summary>
    /// <param name="connectionId">连接ID</param>
    /// <param name="routeIndex">当前路线索引</param>
    /// <param name="isAbnormal">是否为异常玩家</param>
    /// <param name="waitPointId">当前等待点ID（异常玩家专用）</param>
    public void UpdateHeartbeatWithState(string connectionId, int routeIndex, bool isAbnormal, string? waitPointId)
    {
        if (_connectionRoomMap.TryGetValue(connectionId, out var roomCode)
            && _rooms.TryGetValue(roomCode, out var room))
        {
            lock (room)
            {
                var player = room.Players.FirstOrDefault(p => p.ConnectionId == connectionId);
                if (player != null)
                {
                    player.LastHeartbeat = DateTime.UtcNow;
                    if (!room.AllowsRouteReport(connectionId)) return;
                    player.CurrentRouteIndex = routeIndex;
                    player.IsAbnormal = isAbnormal;
                    player.WaitPointId = waitPointId;
                }
            }
        }
    }

    /// <summary>
    /// 记录等待点到达（multiplayer-abnormal-wait-coordination 需求 5.2）
    /// 当所有预期玩家都到达时返回 true
    /// </summary>
    /// <param name="roomCode">房间码</param>
    /// <param name="syncPointId">同步点ID</param>
    /// <param name="playerUid">玩家UID</param>
    /// <param name="isAbnormal">是否为异常玩家</param>
    /// <returns>是否全员已到达</returns>
    public bool RecordWaitPointArrival(string roomCode, string syncPointId, string playerUid, bool isAbnormal)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
        {
            _logger?.LogWarning("[RecordWaitPointArrival] 房间 {RoomCode} 不存在", roomCode);
            return false;
        }

        lock (room)
        {
            if (room.HostWorld != null && (!room.HasActiveRouteExecution || !room.RouteExecutors.Any(p => p.PlayerUid == playerUid))) return false;
            // 获取或创建到达记录
            if (!room.WaitPointArrivals.TryGetValue(syncPointId, out var arrivals))
            {
                arrivals = new HashSet<string>();
                room.WaitPointArrivals[syncPointId] = arrivals;
            }
            
            arrivals.Add(playerUid);
            
            // 检查是否全员到达
            var unifiedWaitPoint = room.CurrentUnifiedWaitPoint;
            if (unifiedWaitPoint == null || unifiedWaitPoint.SyncPointId != syncPointId)
            {
                _logger?.LogDebug("[RecordWaitPointArrival] 无匹配的统一等待点或等待点ID不匹配: {SyncPointId}", syncPointId);
                return false;
            }
            
            // 预期人数 = 服务端计算的人数
            int expectedCount = unifiedWaitPoint.ExpectedWaitCount;
            
            _logger?.LogInformation("[RecordWaitPointArrival] 等待点 {SyncPointId} 到达人数: {Arrived}/{Expected}",
                syncPointId, arrivals.Count, expectedCount);
            
            return arrivals.Count >= expectedCount;
        }
    }

    /// <summary>
    /// 获取等待点到达状态（multiplayer-abnormal-wait-coordination 需求 5.2）
    /// 返回已到达人数和预期人数
    /// </summary>
    /// <param name="roomCode">房间码</param>
    /// <param name="syncPointId">同步点ID</param>
    /// <returns>(已到达人数, 预期人数)</returns>
    public (int Arrived, int Expected) GetWaitPointArrivalStatus(string roomCode, string syncPointId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return (0, 0);

        lock (room)
        {
            int arrived = room.WaitPointArrivals.TryGetValue(syncPointId, out var arrivals) ? arrivals.Count : 0;
            int expected = room.CurrentUnifiedWaitPoint?.SyncPointId == syncPointId 
                ? room.CurrentUnifiedWaitPoint.ExpectedWaitCount 
                : 0;
            return (arrived, expected);
        }
    }

    /// <summary>
    /// 检查等待点是否全员到达（multiplayer-abnormal-wait-coordination 需求 5.2）
    /// </summary>
    /// <param name="roomCode">房间码</param>
    /// <param name="syncPointId">同步点ID</param>
    /// <returns>是否全员到达</returns>
    public bool CheckAllWaitPointArrived(string roomCode, string syncPointId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return false;

        lock (room)
        {
            var unifiedWaitPoint = room.CurrentUnifiedWaitPoint;
            if (unifiedWaitPoint == null || unifiedWaitPoint.SyncPointId != syncPointId)
                return false;

            int arrived = room.WaitPointArrivals.TryGetValue(syncPointId, out var arrivals) ? arrivals.Count : 0;
            return arrived >= unifiedWaitPoint.ExpectedWaitCount;
        }
    }

    /// <summary>
    /// 清除等待点到达记录（multiplayer-abnormal-wait-coordination 需求 5.4）
    /// 全员到达后调用，清理 WaitPointArrivals 防止后续轮次数据污染
    /// </summary>
    /// <param name="roomCode">房间码</param>
    public void ClearWaitPointArrivals(string roomCode)
    {
        if (!_rooms.TryGetValue(roomCode, out var room))
            return;

        lock (room)
        {
            room.WaitPointArrivals.Clear();
            _logger?.LogDebug("[ClearWaitPointArrivals] 已清除房间 {RoomCode} 的等待点到达记录", roomCode);
        }
    }

    /// <summary>唯一的成员过期清退入口；判定、Player/map/集合清理及快照均在同一个 room 锁内。</summary>
    internal IReadOnlyList<RoomExpirySnapshot> RemoveDeadPlayers(TimeSpan timeout, DateTime? utcNow = null)
    {
        var results = new List<RoomExpirySnapshot>();
        var now = utcNow ?? DateTime.UtcNow;
        foreach (var (code, room) in _rooms)
        {
            var ended = false;
            lock (room)
            {
                if (!_rooms.TryGetValue(code, out var current) || !ReferenceEquals(current, room)) continue;
                var cutoff = now - (room.UsesActiveHoeingReconnectGrace ? Room.ActiveHoeingReconnectGrace : timeout);
                var expired = room.Players.Where(p =>
                    room.GracePendingMembers.TryGetValue(p.ConnectionId, out var deadline)
                        ? now >= deadline : p.LastHeartbeat < cutoff).ToArray();
                if (expired.Length == 0) continue;
                var removed = Array.AsReadOnly(expired.Select(RoomPlayerSnapshot.Capture).ToArray());
                room.RoundOrderStartup?.Result.TrySetResult(false);
                var hostTimedOut = expired.Any(p => p.ConnectionId == room.HostConnectionId);
                if (hostTimedOut)
                {
                    ended = RemoveRoomLocked(code, room);
                    if (!ended) continue;
                }
                else
                {
                    if (room.UsesActiveHoeingReconnectGrace)
                        room.RouteExecutorRecoveryExpired = true;
                    if (room.IsStarted && expired.Any(p => !p.StandbyOnly)) room.HostWorld?.Abort("executor_disconnected");
                    foreach (var player in expired)
                    {
                        var connectionId = player.ConnectionId;
                        room.Players.Remove(player);
                        room.GracePendingMembers.Remove(connectionId);
                        foreach (var set in room.ArrivalSets.Values) set.Remove(connectionId);
                        foreach (var set in room.FightDoneSets.Values) set.Remove(connectionId);
                        foreach (var set in room.FightParticipantSets.Values) set.Remove(connectionId);
                        room.WorldJoinedSet.Remove(connectionId);
                        room.RouteVerificationDoneSet.Remove(connectionId);
                        RemoveConnectionMappingLocked(connectionId, code);
                    }
                    if (room.Players.Count == 0) ended = RemoveRoomLocked(code, room);
                }
                var remaining = hostTimedOut ? Array.Empty<RoomPlayerSnapshot>()
                    : room.Players.Select(RoomPlayerSnapshot.Capture).ToArray();
                results.Add(new RoomExpirySnapshot(code, hostTimedOut, removed, Array.AsReadOnly(remaining)));
            }
            if (ended) NotifyRoomLogEnded(room);
        }
        return results.AsReadOnly();
    }

    private static bool AllRouteExecutorsReported(Room room, HashSet<string> reported)
    {
        if (room.HostWorld == null) return AllOnlineMembersReported(room, reported);
        return room.HasActiveRouteExecution && room.RouteExecutors.Any()
            && room.RouteExecutors.All(p => reported.Contains(p.ConnectionId));
    }

    private static bool AllOnlineMembersReported(Room room, HashSet<string> reported)
    {
        // 只检查最近有心跳的在线玩家
        var onlinePlayers = room.Players
            .Where(p => DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2))
            .ToList();
            
        if (onlinePlayers.Count == 0) return false;
        
        // 所有在线玩家都已上报：reported 集合应该覆盖所有在线玩家的 ConnectionId
        return onlinePlayers.All(p => reported.Contains(p.ConnectionId));
    }
    
    /// <summary>
    /// 添加玩家到房间并注册连接映射（仅用于测试）
    /// </summary>
    public void AddPlayerForTesting(string roomCode, PlayerInfo player)
    {
        if (!_rooms.TryGetValue(roomCode, out var room)) return;
        lock (room)
        {
            room.Players.Add(player);
            _connectionRoomMap[player.ConnectionId] = roomCode;
        }
    }
    
    /// <summary>
    /// 更新指定连接的心跳（仅用于测试，绕过连接映射验证）
    /// </summary>
    public void UpdateHeartbeatForConnectionId(string roomCode, string connectionId)
    {
        if (!_rooms.TryGetValue(roomCode, out var room)) return;
        lock (room)
        {
            var player = room.Players.FirstOrDefault(p => p.ConnectionId == connectionId);
            if (player != null)
                player.LastHeartbeat = DateTime.UtcNow;
        }
    }

    private static string GenerateCode()
    {
        var chars = new char[CodeLength];
        for (int i = 0; i < CodeLength; i++)
            chars[i] = CodeChars[Random.Shared.Next(CodeChars.Length)];
        return new string(chars);
    }

    /// <summary>
    /// 获取所有房间及其房间码（用于重对齐超时检查）
    /// </summary>
    public IEnumerable<(Room Room, string RoomCode)> GetAllRoomsWithCodes()
    {
        foreach (var (roomCode, room) in _rooms)
        {
            yield return (room, roomCode);
        }
    }

    // === 联机锄地异常同步机制方法（multiplayer-abnormal-sync-server spec）===
    // Validates: Requirements REQ-4, REQ-5, REQ-6

    /// <summary>
    /// 计算指定线路同步点的有效等待人数
    /// </summary>
    /// <param name="roomCode">房间码</param>
    /// <param name="currentRouteIndex">当前线路索引</param>
    /// <returns>有效等待人数</returns>
    public int GetEffectiveWaitCount(string roomCode, int currentRouteIndex)
    {
        var room = GetRoom(roomCode);
        if (room == null) return 0;

        lock (room)
        {
            // 在线玩家数（2分钟内有心跳）
            int onlineCount = room.RouteExecutors.Count(p =>
                room.HostWorld != null || DateTime.UtcNow - p.LastHeartbeat < TimeSpan.FromMinutes(2));

            // 在其他线路等待的异常玩家数
            int abnormalInOtherRoutes = room.AbnormalPlayerInfos.Values
                .Count(a => a.TargetRouteIndex != currentRouteIndex);

            return Math.Max(1, onlineCount - abnormalInOtherRoutes);
        }
    }

    /// <summary>
    /// 获取房间的同步超时秒数
    /// </summary>
    /// <param name="roomCode">房间码</param>
    /// <returns>超时秒数（无异常=60，有异常=300）</returns>
    public int GetSyncTimeoutSeconds(string roomCode)
    {
        var room = GetRoom(roomCode);
        if (room == null) return 60;

        lock (room)
        {
            return room.AbnormalPlayerInfos.Count > 0 ? 300 : 60;
        }
    }

    /// <summary>
    /// 重置房间的异常状态（多轮世界新轮次开始时调用）
    /// </summary>
    /// <param name="roomCode">房间码</param>
    public void ResetAbnormalStates(string roomCode)
    {
        var room = GetRoom(roomCode);
        if (room == null) return;

        lock (room)
        {
            room.AbnormalPlayerInfos.Clear();
        }

        _logger?.LogInformation("[ResetAbnormalStates] 房间 {RoomCode} 异常状态已重置", roomCode);
    }

    // === 控制房间相关方法（multiplayer-hoeing-assistant） ===

    /// <summary>将玩家添加到控制房间。按 ConnectionId 匹配（同 UID 多连接各自独立条目），
    /// 找不到时按 (PlayerUid, ClientInstanceId) 查找旧条目更新 ConnectionId（断线重连场景）。</summary>
    public void AddToControlRoom(string group, string connectionId, string playerUid, string playerName,
        string clientInstanceId = "", string machineId = "", ControlStatus? initialStatus = null)
    {
        var players = _controlRooms.GetOrAdd(group, _ => []);
        lock (players)
        {
            var existing = players.Find(p => p.ConnectionId == connectionId);
            if (existing == null && !string.IsNullOrEmpty(clientInstanceId))
                existing = players.Find(p => p.PlayerUid == playerUid && p.ClientInstanceId == clientInstanceId);
            if (existing != null)
            {
                if (existing.ConnectionId != connectionId || existing.PlayerUid != playerUid
                    || existing.ClientInstanceId != clientInstanceId)
                {
                    // 上线收据属于连接，换连接不得把旧代序号当成新连接已受理的意图。
                    existing.OnlineEventGeneration = 0;
                    existing.OnlineEventTime = DateTime.MinValue;
                    existing.ExpiredOnlineEventGeneration = 0;
                    DisarmOnlineIntent(existing);
                }
                existing.ConnectionId = connectionId;
                existing.Online = true;
                if (existing.HoeingStartPhase == "offlineCompletion")
                {
                    existing.HoeingStartPhase = null;
                    existing.HoeingStartMessage = null;
                }
                existing.PlayerUid = playerUid;
                existing.PlayerName = playerName;
                existing.ClientInstanceId = clientInstanceId ?? "";
                existing.MachineId = machineId;
            }
            else
            {
                // 追加新条目前清理同 UID 的离线幽灵条目（换 ClientInstanceId/旧客户端重连残留，
                // 或 ClientInstanceId 被清空导致实例匹配失败）：残留的离线条目会在广播中覆盖
                // 在线条目的状态（客户端按 UID 合并、后者覆盖前者），表现为"假离线"。
                // 仅剪离线条目：同 UID 双开双在线场景不受影响。
                players.RemoveAll(p => p.PlayerUid == playerUid && !p.Online);
                players.Add(new ControlRoomPlayer
                {
                    ConnectionId = connectionId,
                    PlayerUid = playerUid,
                    PlayerName = playerName,
                    ClientInstanceId = clientInstanceId ?? "",
                    MachineId = machineId,
                    Online = true,
                    BgiStatus = "unknown"
                });
            }
            var member = players.First(p => p.ConnectionId == connectionId);
            var key = (group, connectionId);
            if (!_controlRoomConnections.TryGetValue(key, out var identity) || identity.PlayerUid != playerUid
                || identity.ClientInstanceId != clientInstanceId || identity.MachineId != machineId
                || !ReferenceEquals(identity.Player, member))
                _controlRoomConnections[key] = new(playerUid, clientInstanceId ?? "", machineId ?? "", member);
            // Prepared members only become visible to command routing together with their target configuration.
            if (initialStatus is not null) UpdateControlStatus(group, connectionId, initialStatus);
        }
    }

    /// <summary>登记/更新遥控端连接（group 下可能多个遥控端，connectionId → playerUid）。</summary>
    public void RegisterRemoteConnection(string group, string connectionId, string playerUid)
    {
        ForgetControlRoomRecovery(group, connectionId);
        var dict = _remoteControlConnections.GetOrAdd(group, _ => []);
        dict[connectionId] = playerUid;
    }

    /// <summary>移除遥控端连接（组内最后一个连接移除后清理空组）。</summary>
    public void RemoveRemoteConnection(string group, string connectionId)
    {
        if (_remoteControlConnections.TryGetValue(group, out var dict))
        {
            dict.TryRemove(connectionId, out _);
            if (dict.IsEmpty)
                _remoteControlConnections.TryRemove(group, out _);
        }
    }

    /// <summary>该连接是否遥控端（已加入 CTRL_ group、不在 _controlRooms 成员列表，且已登记为遥控端）。</summary>
    public bool IsRemoteConnection(string group, string connectionId)
    {
        return _remoteControlConnections.TryGetValue(group, out var dict) && dict.ContainsKey(connectionId);
    }

    /// <summary>
    /// 按目标 UID 集合找出匹配的遥控端连接（监控模式助手）。
    /// 用于远程配置编辑的回复命令定向回投：监控端不入 _controlRooms、ResolveTargets 匹配不到，
    /// 但它可能是回复的真正等待方（FR-3 的"遥控端不接收命令"只针对执行类命令，回复类命令必须送达）。
    /// </summary>
    public List<string> GetRemoteConnectionIdsByUids(string group, IReadOnlyCollection<string> targetUids)
    {
        if (!_remoteControlConnections.TryGetValue(group, out var dict) || targetUids.Count == 0)
            return [];
        return dict.Where(kv => targetUids.Contains(kv.Value)).Select(kv => kv.Key).ToList();
    }

    public string? GetRemoteUidByConnectionId(string group, string connectionId)
        => _remoteControlConnections.TryGetValue(group, out var dict)
            && dict.TryGetValue(connectionId, out var uid) ? uid : null;

    /// <summary>获取控制房间的玩家列表</summary>
    public List<ControlRoomPlayer> GetControlRoomPlayers(string group)
    {
        if (_controlRooms.TryGetValue(group, out var players))
        {
            lock (players) { return [.. players]; }
        }
        return [];
    }

    internal List<ControlRoomPlayer> GetCoordinatedStartPlayers(string group)
    {
        if (!_controlRooms.TryGetValue(group, out var players)) return [];
        lock (players)
            return players.Select(p => new ControlRoomPlayer
            {
                PlayerUid = p.PlayerUid, PlayerName = p.PlayerName, ConnectionId = p.ConnectionId,
                ClientInstanceId = p.ClientInstanceId, Online = p.Online,
                BgiVersion = p.BgiVersion,
                OnlineEventConsumed = p.OnlineEventConsumed, OnlineEventGeneration = p.OnlineEventGeneration,
                OnlineReadyExpireTime = p.OnlineReadyExpireTime,
                OnlineHoeingGroupNames = p.OnlineHoeingGroupNames?.ToList() ?? [],
                OnlineHoeingGroupTypes = p.OnlineHoeingGroupTypes?.ToList() ?? [],
                QuickCommands = p.QuickCommands?.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal) ?? new(),
                HoeingCompletionAction = p.HoeingCompletionAction,
            }).ToList();
    }

    /// <summary>管理员只读快照：在控制房间锁内复制字段，不暴露可变成员对象。</summary>
    internal List<RoomMonitorControlRoom> GetControlRoomMonitorRooms()
    {
        var rooms = new List<RoomMonitorControlRoom>();
        foreach (var (group, players) in _controlRooms)
        {
            lock (players)
            {
                var members = players.Select(player => new RoomMonitorControlMember(
                    player.PlayerName,
                    player.PlayerUid,
                    player.Online && !string.IsNullOrEmpty(player.ConnectionId),
                    player.AutoHoeingRunning,
                    player.CurrentRouteDisplay,
                    player.AutoHoeingProgress,
                    player.LastHeartbeat == default ? null : player.LastHeartbeat)).ToList();
                var online = members.Where(member => member.Online).ToList();
                var lastHeartbeat = online
                    .Where(member => member.LastHeartbeatUtc.HasValue)
                    .Select(member => member.LastHeartbeatUtc!.Value)
                    .DefaultIfEmpty()
                    .Max();
                rooms.Add(new RoomMonitorControlRoom(
                    group.StartsWith("CTRL_", StringComparison.Ordinal) ? group[5..] : group,
                    members.Count,
                    online.Count,
                    online.Any(member => member.AutoHoeingRunning),
                    lastHeartbeat == default ? null : lastHeartbeat,
                    members));
            }
        }
        return rooms;
    }

    /// <summary>清理同 UID 的离线幽灵条目：当某 UID 已存在在线条目时，移除其所有离线重复条目。
    /// 幽灵条目来自换 ClientInstanceId/旧客户端重连（AddToControlRoom 匹配失败时追加），残留会让
    /// 离线条目在广播（全量+增量快照均按 UID 键控）中覆盖在线状态，客户端表现为"假离线"。
    /// 条目"只标离线不物理删除"的设计是为保留离线成员的缓存配置；此处仅在该 UID 已有在线条目
    /// （缓存配置由在线条目携带）时剪除离线重复，不违背该设计。全离线成员的条目保持不动。</summary>
    public void PruneOfflineControlRoomGhosts(string group)
    {
        if (_controlRooms.TryGetValue(group, out var players))
        {
            lock (players)
            {
                var onlineUids = new HashSet<string>(players.Where(p => p.Online).Select(p => p.PlayerUid));
                if (onlineUids.Count > 0)
                {
                    players.RemoveAll(p => !p.Online && onlineUids.Contains(p.PlayerUid));
                }
            }
        }
    }

    // ====== 控制房间广播快照与增量计算（带宽优化：ControlRoomPlayersUpdated 去重/增量）======

    /// <summary>快照规范化序列化选项：camelCase，与线上 SignalR JSON 命名一致（剔除字段按 camelCase 名匹配）。</summary>
    private static readonly JsonSerializerOptions ControlRoomSnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// 计算控制房间成员列表相对上次广播的增量，并同步刷新快照为本次结果。
    /// changed 装的是<b>原 player 对象</b>（不是规范化副本——payload 要带 LastHeartbeat 等新鲜字段给客户端）。
    /// removed 为快照中有而当前列表没有的 uid（剔除后同步从快照删除）。
    /// </summary>
    public void ComputeControlRoomDelta(string group, List<ControlRoomPlayer> players,
        out List<ControlRoomPlayer> changed, out List<string> removed)
    {
        changed = [];
        removed = [];
        var snapshot = _controlRoomBroadcastSnapshots.GetOrAdd(group, _ => new Dictionary<string, string>());
        // per-group 字典非线程安全，lock 保护（比对+刷新必须原子，否则并发广播会丢增量/发重复）
        lock (snapshot)
        {
            var currentUids = new HashSet<string>();
            foreach (var player in players)
            {
                currentUids.Add(player.PlayerUid);
                var normalized = NormalizeControlRoomPlayer(player);
                if (!snapshot.TryGetValue(player.PlayerUid, out var prev) || prev != normalized)
                {
                    changed.Add(player);
                    snapshot[player.PlayerUid] = normalized;
                }
            }
            foreach (var uid in snapshot.Keys.ToList())
            {
                if (!currentUids.Contains(uid))
                {
                    removed.Add(uid);
                    snapshot.Remove(uid);
                }
            }
        }
    }

    /// <summary>
    /// 成员的规范化序列化串：剔除 lastHeartbeat/taskRunningExpireTime/onlineReadyExpireTime
    /// 三个每次上报必被服务端刷新的易变字段，避免心跳/过期时间戳滚动造成假变更。
    /// 注意：绝不改原对象的字段（GetControlRoomPlayers 返回浅拷贝列表，元素是共享引用）。
    /// </summary>
    private static string NormalizeControlRoomPlayer(ControlRoomPlayer player)
    {
        if (JsonSerializer.SerializeToNode(player, ControlRoomSnapshotJsonOptions) is not JsonObject obj)
            return string.Empty;
        obj.Remove("lastHeartbeat");
        obj.Remove("taskRunningExpireTime");
        obj.Remove("onlineReadyExpireTime");
        return obj.ToJsonString();
    }

    /// <summary>检查玩家是否在控制房间中</summary>
    public bool IsInControlRoom(string group, string connectionId)
    {
        if (_controlRooms.TryGetValue(group, out var players))
        {
            lock (players) { return players.Any(p => p.ConnectionId == connectionId); }
        }
        return false;
    }

    // 只收紧已有的单成员请求。回执中的实例字段可能标识回复来源，不是新的投递目标；
    // 共享批次、全停止和重置也有自己的房间级路由与授权边界。
    internal static bool RequiresInstanceTarget(RemoteCommand command)
    {
        if (command.Cmd == "center.request") return true;
        if (string.IsNullOrEmpty(command.TargetInstanceId)) return false;
        return command.Cmd switch
        {
            "start_group" => command.Params?.GetValueOrDefault("key")?.ToString() != "一键锄地",
            "stop" => command.Params?.GetValueOrDefault("stopScope")?.ToString() != "all",
            "start_bgi" or "start_oneclick" or "hotkey_execute" or "close_game" or "clear_online"
                or "set_scheduled_online_time" or "bind_hoeing_group" or "set_quick_command" or "set_task_enabled"
                or "task_policy.pull" or "task_policy.push" or "remote_config.pull" or "remote_config.push" => true,
            _ => false,
        };
    }

    /// <summary>解析远程命令目标；显式实例请求必须唯一匹配在线执行端，旧命令仍按 UID 路由。</summary>
    public List<string> ResolveTargets(RemoteCommand command)
    {
        var group = $"CTRL_{command.RoomCode}";
        if (!_controlRooms.TryGetValue(group, out var players))
            return [];

        lock (players)
        {
            if (RequiresInstanceTarget(command))
            {
                if (command.Target is not { Count: 1 } || command.Target[0] == "*"
                    || string.IsNullOrWhiteSpace(command.Target[0]) || string.IsNullOrWhiteSpace(command.TargetInstanceId)) return [];
                var matches = players.Where(p => p.Online && !string.IsNullOrEmpty(p.ConnectionId)
                        && p.PlayerUid == command.Target[0] && p.ClientInstanceId == command.TargetInstanceId)
                    .Select(p => p.ConnectionId).Take(2).ToList();
                return matches.Count == 1 ? matches : [];
            }
            if (command.Target.Count == 1 && command.Target[0] == "*")
                return players.Where(p => p.Online).Select(p => p.ConnectionId).ToList();

            return players
                .Where(p => p.Online && command.Target.Contains(p.PlayerUid))
                .Select(p => p.ConnectionId)
                .ToList();
        }
    }

    internal List<ControlRoomPlayer> RefreshCompletionWaitDisplay(string group, CoordinatedBatchSnapshot? current)
    {
        if (!_controlRooms.TryGetValue(group, out var players)) return [];
        lock (players)
        {
            foreach (var player in players)
            {
                bool? released = null;
                if (player.HoeingStartPhase is "completionPending" or "offlineCompletion")
                {
                    var member = current?.Members.SingleOrDefault(m => m.Uid == player.PlayerUid);
                    // 当前没有旧轮次，或该上报不属于当前轮次，都不会阻挡房间下一轮。
                    if (current is null || member is null || current.CleanupComplete
                        || !string.IsNullOrEmpty(player.HoeingBatchId) && player.HoeingBatchId != current.BatchId
                        || member.CompletionWaitReleased || member.Stage == "cleaned") released = true;
                    else if (player.HoeingBatchId == current.BatchId) released = false;
                }
                player.HoeingCompletionWaitReleased = released;
            }
            // 把原状态和派生标记作为同一份快照发送，后续上报不能改写已排队的广播。
            return players.Select(player => player.SnapshotForBroadcast()).ToList();
        }
    }

    internal bool ReleaseOfflineCompletionWait(string group, string uid, string batchId, Func<bool> release)
    {
        if (!_controlRooms.TryGetValue(group, out var players)) return false;
        lock (players)
        {
            var matches = players.Where(p => p.PlayerUid == uid).ToArray();
            if (matches.Length != 1) return false;
            var player = matches[0];
            // 与重连使用同一把成员锁，旧连接断线不能清除新连接的在线责任。
            if (player is null || player.Online || !release()) return false;
            if (player.HoeingBatchId == batchId)
            {
                player.HoeingBatchId = null;
                if (player.HoeingStartPhase == "completionPending")
                {
                    player.HoeingStartPhase = "offlineCompletion";
                    player.HoeingStartMessage = "成员已离线，后续任务状态未确认，不影响下次联机锄地。";
                }
                return true;
            }
            return false;
        }
    }

    /// <summary>撤销已退组或转为遥控端连接的恢复资格，不改变既有成员状态。</summary>
    internal void ForgetControlRoomRecovery(string group, string connectionId)
    {
        if (_controlRooms.TryGetValue(group, out var players))
            lock (players) { _controlRoomConnections.TryRemove((group, connectionId), out _); }
    }

    // 在 players 锁内调用：只恢复同一已验证身份的离线登记，不抢在线连接，不触发重新入房副作用。
    private ControlRoomPlayer? RecoverControlRoomConnection(string group, string connectionId,
        ControlStatus status, List<ControlRoomPlayer> players)
    {
        if (!_controlRoomConnections.TryGetValue((group, connectionId), out var identity)
            || string.IsNullOrEmpty(identity.ClientInstanceId) || string.IsNullOrEmpty(identity.MachineId)
            || identity.PlayerUid != status.PlayerUid)
            return null;
        var matches = players.Where(p => p.PlayerUid == identity.PlayerUid
            && p.ClientInstanceId == identity.ClientInstanceId).ToArray();
        if (matches.Length != 1 || matches[0].Online || !string.IsNullOrEmpty(matches[0].ConnectionId)
            || matches[0].MachineId != identity.MachineId || !ReferenceEquals(matches[0], identity.Player))
            return null;
        // 多个旧副本仍在时归属不唯一，保持离线，不能由上报先后决定接管者。
        if (_controlRoomConnections.Count(entry => entry.Key.Group == group
            && ReferenceEquals(entry.Value.Player, identity.Player)) != 1)
            return null;
        var player = matches[0];
        player.ConnectionId = connectionId;
        player.Online = true;
        _logger?.LogInformation("[ControlRoomRecovery] 控制房间 {Group} 原连接 {ConnectionId} 恢复成员 {Uid}，未重新入房或下发任务",
            group, connectionId, identity.PlayerUid);
        return player;
    }

    /// <summary>从控制房间移除玩家（设为离线）</summary>
    public void RemoveFromControlRoom(string group, string connectionId)
    {
        if (_controlRooms.TryGetValue(group, out var players))
        {
            lock (players)
            {
                // 即使已被替换，断开的旧连接也不能再凭迟到上报恢复身份。
                _controlRoomConnections.TryRemove((group, connectionId), out _);
                var player = players.Find(p => p.ConnectionId == connectionId);
                if (player != null)
                {
                    player.Online = false;
                    player.ConnectionId = string.Empty;
                    player.BgiStatus = "";
                    player.TaskRunning = false;
                    player.TaskStatusAvailable = false;
                    player.TaskPaused = false;
                    player.CurrentTaskName = null;
                    player.CurrentTaskGroupName = null;
                    player.CurrentRouteDisplay = null;
                    player.CurrentScriptRouteName = null;
                    player.ScriptTaskProgress = null;
                    player.FriendshipProgress = null;
                    // 断线时重置上线事件代序号：BGI 重启后 generation 从 1 重新开始，
                    // 若保留旧值（如 2/3），新 generation(1) <= 旧值会被永久忽略，导致无法上线。
                    player.OnlineEventGeneration = 0;
                    player.OnlineEventTime = DateTime.MinValue;
                    player.ExpiredOnlineEventGeneration = 0;
                    DisarmOnlineIntent(player);
                }
            }
        }
    }

    /// <summary>更新控制房间中玩家的状态</summary>
    public bool UpdateControlStatus(string group, string connectionId, ControlStatus status)
    {
        if (_controlRooms.TryGetValue(group, out var players))
        {
            lock (players)
            {
                var player = players.Find(p => p.ConnectionId == connectionId)
                    ?? RecoverControlRoomConnection(group, connectionId, status, players);
                if (player != null)
                {
                    var now = ControlUtcNow;
                    player.BgiStatus = status.BgiStatus;
                    player.BgiVersion = status.BgiVersion;
                    player.ConfigGroups = status.ConfigGroups;
                    player.OneClickConfigs = status.OneClickConfigs;
                    player.ConfigGroupTasks = status.ConfigGroupTasks;
                    player.OneClickTasks = status.OneClickTasks;
                    player.ConfigGroupTasksWithStatus = status.ConfigGroupTasksWithStatus;
                    player.OneClickTasksWithStatus = status.OneClickTasksWithStatus;
                    player.Hotkeys = status.Hotkeys;
                    // 旧助手缺少 TaskStatusAvailable 时沿用其上报语义；新助手明确报告不可考时，
                    // 不把默认 false 当作真实空闲，也不续期上一次运行态（仍受 60s 超时约束）。
                    player.TaskStatusAvailable = status.TaskStatusAvailable != false;
                    if (player.TaskStatusAvailable == true || status.BgiStatus == "stopped")
                    {
                        var taskRunning = status.BgiStatus != "stopped" && status.TaskRunning;
                        player.TaskRunning = taskRunning;
                        player.TaskPaused = taskRunning && status.TaskPaused;
                        player.CurrentTaskName = taskRunning ? status.CurrentTaskName : null;
                        player.CurrentTaskGroupName = taskRunning ? status.CurrentTaskGroupName : null;
                        player.CurrentRouteDisplay = taskRunning ? status.CurrentRouteDisplay : null;
                        player.CurrentScriptRouteName = taskRunning ? status.CurrentScriptRouteName : null;
                        player.ScriptTaskProgress = taskRunning ? status.ScriptTaskProgress : null;
                        player.FriendshipProgress = taskRunning ? status.FriendshipProgress : null;
                        player.TaskRunningExpireTime = taskRunning
                            ? now.AddSeconds(TaskRunningTimeoutSec)
                            : DateTime.MinValue;
                    }
                    player.AutoHoeingRunning = status.AutoHoeingRunning;
                    player.AutoHoeingProgress = status.AutoHoeingProgress;
                    player.HoeingBatchId = status.HoeingBatchId;
                    player.HoeingStartPhase = status.HoeingStartPhase;
                    player.HoeingStartMessage = status.HoeingStartMessage;
                    player.HoeingCompletionAction = status.HoeingCompletionAction;
                    // 心跳只对当前仍存活且未结清的上线意图顺延保活；
                    // 既不能新建上线意图，也不能复活已消费、已撤回或已过期的旧意图。
                    if (HasLiveOnlineIntent(player, now))
                    {
                        if (status.OnlineReady)
                        {
                            player.OnlineReadyExpireTime = now + OnlineIntentLifetime;
                        }
                    }
                    else if (!player.OnlineEventConsumed && player.OnlineEventGeneration > 0
                        && player.OnlineReadyExpireTime <= now)
                    {
                        ExpireOnlineIntent(group, player, "状态上报");
                    }
                    player.OnlineReady = HasLiveOnlineIntent(player, now);
                    if (player.OnlineReady)
                    {
                        if (status.OnlineReady) player.OnlineMode = status.OnlineMode;
                    }
                    else
                    {
                        player.OnlineMode = "none";
                    }
                    player.ScheduledOnlineTime = status.ScheduledOnlineTime;
                    player.OnlineHoeingGroupNames = status.OnlineHoeingGroupNames;
                    player.OnlineHoeingGroupTypes = status.OnlineHoeingGroupTypes ?? [];
                    player.QuickCommands = status.QuickCommands ?? new();
                    player.ExpectedHoeingPlayers = status.ExpectedHoeingPlayers;
                    player.LastHeartbeat = now;
                    return true;
                }
                else
                {
                    // "幽灵"上报：客户端重连后未重新入房（旧 ConnectionId 找不到成员）。
                    // 此前静默丢弃且响应仍返回 ack，客户端无从感知自己已掉出房间
                    // （历史 bug：助手徽章离线但两端零日志）。记警告便于排查。
                    _logger?.LogWarning(
                        "[UpdateControlStatus] 控制房间 {Group} 找不到 ConnectionId={ConnectionId} 的成员，状态上报被丢弃（该成员可能重连后未重新入房）",
                        group, connectionId);
                }
            }
        }
        else
        {
            _logger?.LogWarning("[UpdateControlStatus] 控制房间 {Group} 不存在，状态上报被丢弃", group);
        }
        return false;
    }

    /// <summary>离线缓存只按原房间与 UID，不接收要求实例绑定的请求。</summary>
    public void CachePendingCommand(string group, string targetUid, RemoteCommand command)
    {
        if (group != $"CTRL_{command.RoomCode}" || RequiresInstanceTarget(command)) return;
        var now = ControlUtcNow;
        command.ExpiresAtUtc ??= now.AddMinutes(2);
        if (command.ExpiresAtUtc <= now) return;
        lock (_pendingCommandGate)
        {
            var key = (group, targetUid);
            if (!_pendingCommands.TryGetValue(key, out var pending)) _pendingCommands[key] = pending = [];
            pending.RemoveAll(cmd => cmd.ExpiresAtUtc <= now);
            pending.Add(command);
        }
    }

    public List<RemoteCommand> GetAndClearPendingCommands(string group, string targetUid)
    {
        lock (_pendingCommandGate)
        {
            if (!_pendingCommands.Remove((group, targetUid), out var pending)) return [];
            var now = ControlUtcNow;
            return pending.Where(cmd => $"CTRL_{cmd.RoomCode}" == group && cmd.ExpiresAtUtc > now
                && !RequiresInstanceTarget(cmd)).ToList();
        }
    }

    /// <summary>检查目标 UID 是否在线</summary>
    public bool IsPlayerOnline(string group, string playerUid)
    {
        if (_controlRooms.TryGetValue(group, out var players))
        {
            lock (players) { return players.Any(p => p.PlayerUid == playerUid && p.Online); }
        }
        return false;
    }

    /// <summary>获取所有控制房间的 Group 名称列表</summary>
    public List<string> GetAllControlRoomGroups()
    {
        return [.. _controlRooms.Keys];
    }

    /// <summary>通过 connectionId 查找所属的控制房间 group 名。用于 ReportOnlineEvent 端点。</summary>
    public string? GetControlRoomGroup(string connectionId)
    {
        // 控制房间的 group 名是 "CTRL_xxx"，从 _controlRooms 的 key 反查
        // 通过 _controlRooms 中的玩家列表匹配 connectionId
        foreach (var (group, players) in _controlRooms)
        {
            lock (players)
            {
                if (players.Any(p => p.ConnectionId == connectionId))
                    return group;
            }
        }
        return null;
    }

    /// <summary>
    /// 通过 connectionId 查找所属的控制房间 group 名，含遥控端回退：
    /// 先查 _controlRooms 玩家条目，落空再查 _remoteControlConnections 登记。
    /// 仅供 ClearOnlineHistory 这类"监控端也应允许操作"的端点使用；
    /// ReportOnlineEvent/ConfirmAllReady 等只认正式成员的端点仍用 GetControlRoomGroup。
    /// </summary>
    public string? GetControlRoomGroupOrRemote(string connectionId)
    {
        var group = GetControlRoomGroup(connectionId);
        if (group != null) return group;
        foreach (var (g, dict) in _remoteControlConnections)
        {
            if (dict.ContainsKey(connectionId)) return g;
        }
        return null;
    }

    /// <summary>房间级状态（用于 ReportOnlineEvent 状态机）。</summary>
    public class RoomAllReadyState
    {
        /// <summary>当前状态：idle / waiting / ready / confirming / all_ready_confirmed / exhausted</summary>
        public string State { get; set; } = "idle";
        /// <summary>当前轮次的 generation</summary>
        public int CurrentGeneration { get; set; } = 0;
        /// <summary>上次消费的 generation</summary>
        public int LastConsumedGeneration { get; set; } = 0;
        /// <summary>确认阶段：已确认的成员 UID 集合</summary>
        public HashSet<string> ConfirmedUids { get; set; } = new();
        /// <summary>确认阶段：已尝试发送确认消息的次数</summary>
        public int ConfirmAttempts { get; set; } = 0;
        /// <summary>确认阶段：目标成员 UID 快照</summary>
        public List<string> PendingConfirmUids { get; set; } = new();
    }

    private readonly ConcurrentDictionary<string, RoomAllReadyState> _roomAllReadyStates = new();

    public void ReportOnlineEvent(string group, string connectionId, int generation) =>
        AcceptOnlineEvent(group, connectionId, generation, isOnlineReady: true, ControlUtcNow);

    internal bool HasOnlineReceipt(string group, string connectionId, int generation)
    {
        if (generation <= 0 || !_controlRooms.TryGetValue(group, out var players)) return false;
        lock (players)
            return _controlRoomConnections.TryGetValue((group, connectionId), out var identity)
                && identity.Player.Online && identity.Player.ConnectionId == connectionId
                && players.Contains(identity.Player) && identity.AcceptedOnlineGenerations.Contains(generation);
    }

    internal string? ReadRecoverableOnlineState(string group, string connectionId, int generation)
    {
        if (generation <= 0 || !_controlRooms.TryGetValue(group, out var players)) return null;
        lock (players)
        {
            if (!_controlRoomConnections.TryGetValue((group, connectionId), out var identity)
                || !identity.Player.Online || identity.Player.ConnectionId != connectionId || !players.Contains(identity.Player)
                || string.IsNullOrEmpty(identity.ClientInstanceId)) return null;
            return _recoverableOnlineIntents.TryGetValue(RecoverableOnlineKey(group, identity.Player), out var record)
                ? generation == record.Generation ? record.State : generation < record.Generation ? "superseded" : "not_seen" : "not_seen";
        }
    }

    internal string[] RecoverablePendingUids(string group) => _recoverableOnlineIntents
        .Where(e => e.Key.Group == group && e.Value.State == "pending")
        .Select(e => e.Key.Uid).Distinct(StringComparer.Ordinal).ToArray();

    internal void WithdrawRecoverableOnlineForConnection(string group, string connectionId)
    {
        if (!_controlRooms.TryGetValue(group, out var players)) return;
        lock (players)
        {
            if (!_controlRoomConnections.TryGetValue((group, connectionId), out var identity)
                || !players.Contains(identity.Player) || identity.Player.ConnectionId != connectionId) return;
            var key = RecoverableOnlineKey(group, identity.Player);
            if (_recoverableOnlineIntents.TryGetValue(key, out var record) && record.State == "pending")
                _recoverableOnlineIntents[key] = record with { State = "withdrawn" };
        }
    }

    internal bool HasRecoverableOnlineReady(string group, DateTime now, IReadOnlyCollection<string>? allOf = null)
    {
        if (!_controlRooms.TryGetValue(group, out var players)) return false;
        lock (players)
        {
            bool Ready(ControlRoomPlayer player) => HasLiveOnlineIntent(player, now)
                && _recoverableOnlineIntents.TryGetValue(RecoverableOnlineKey(group, player), out var original)
                && original.Generation == player.OnlineEventGeneration && original.State == "pending";
            return allOf == null ? players.Any(Ready) : allOf.All(uid => players.Any(p => p.PlayerUid == uid && Ready(p)));
        }
    }

    internal void RetryRecoverableOnlineAdmission(string group)
    {
        if (_roomAllReadyStates.TryGetValue(group, out var state) && state.State is "ready" or "exhausted" or "consumed")
            state.State = "waiting";
    }

    // 调用方持有批次准入锁。新普通上线请求可按同一执行端原代次恢复；旧协议始终保持连接内语义。
    internal (bool Accepted, bool Changed) AcceptOnlineEvent(string group, string connectionId, int generation,
        bool isOnlineReady, DateTime now, bool recoverableIntent = false, long intentAgeMilliseconds = -1)
    {
        if (generation <= 0 || !_controlRooms.TryGetValue(group, out var players)) return (false, false);
        lock (players)
        {
            var player = players.Find(p => p.ConnectionId == connectionId && p.Online);
            if (player is null || !_controlRoomConnections.TryGetValue((group, connectionId), out var identity)
                || !ReferenceEquals(player, identity.Player)) return (false, false);

            var stableKey = RecoverableOnlineKey(group, player);
            var stable = !string.IsNullOrEmpty(identity.ClientInstanceId)
                && _recoverableOnlineIntents.TryGetValue(stableKey, out var saved) ? saved : null;
            if (!isOnlineReady)
            {
                // 撤回原请求不要求它仍有当前连接的临时上线标志；已经消费的轮次走原批次停止入口。
                if (stable?.Generation == generation && stable.State == "pending")
                {
                    _recoverableOnlineIntents[stableKey] = stable with { State = "withdrawn" };
                    if (generation == player.OnlineEventGeneration) DisarmOnlineIntent(player);
                    return (true, true);
                }
                if (generation != player.OnlineEventGeneration || !identity.AcceptedOnlineGenerations.Contains(generation))
                    return (false, false);
                if (player.OnlineEventConsumed) return (true, false);
                DisarmOnlineIntent(player);
                return (true, true);
            }
            recoverableIntent &= !string.IsNullOrEmpty(identity.ClientInstanceId);
            if (recoverableIntent && stable != null && generation <= stable.Generation)
            {
                if (generation != stable.Generation || stable.State == "withdrawn") return (false, false);
                if (stable.State == "consumed") return (true, false);
                if (generation == player.OnlineEventGeneration && HasLiveOnlineIntent(player, now)) return (true, false);
                // 同代待执行请求经过断线、租约过期后重新布置同一份候场，不创建新授权。
            }
            else if (identity.AcceptedOnlineGenerations.Contains(generation)) return (true, false);
            if ((generation <= player.OnlineEventGeneration && HasLiveOnlineIntent(player, now))
                || identity.AcceptedOnlineGenerations.Count >= 4096) return (false, false);

            if (intentAgeMilliseconds < -1 || intentAgeMilliseconds > now.Ticks / TimeSpan.TicksPerMillisecond)
                return (false, false);
            var requestedAt = stable?.Generation == generation ? stable.RequestedAtUtc
                : intentAgeMilliseconds < 0 ? now : now.AddTicks(-intentAgeMilliseconds * TimeSpan.TicksPerMillisecond);
            if (recoverableIntent && _recoverableOnlineStops.TryGetValue((group, player.PlayerUid), out var stopped)
                && requestedAt <= stopped)
            {
                _recoverableOnlineIntents[stableKey] = new(generation, "withdrawn", requestedAt);
                return (false, false);
            }
            identity.AcceptedOnlineGenerations.Add(generation);
            if (recoverableIntent) _recoverableOnlineIntents[stableKey] = new(generation, "pending", requestedAt);
            else if (stable is { State: "pending" } && stable.Generation != generation)
                _recoverableOnlineIntents[stableKey] = stable with { State = "withdrawn" };
            player.OnlineEventGeneration = generation;
            player.OnlineEventConsumed = false;
            player.OnlineEventTime = requestedAt;
            player.OnlineReady = true;
            player.OnlineReadyExpireTime = now + OnlineIntentLifetime;
            player.ExpiredOnlineEventGeneration = 0;

            if (_roomAllReadyStates.TryGetValue(group, out var state) && state.State != "confirming")
                state.State = "idle";
            return (true, true);
        }
    }

    internal static bool HasLiveOnlineIntent(ControlRoomPlayer player, DateTime now) => player.Online
        && !player.OnlineEventConsumed && player.OnlineEventGeneration > 0 && player.OnlineReadyExpireTime > now;

    internal bool HasLiveOnlineIntent(string group, string uid, DateTime now)
    {
        if (!_controlRooms.TryGetValue(group, out var players)) return false;
        lock (players) return players.Any(player => player.PlayerUid == uid && HasLiveOnlineIntent(player, now));
    }

    internal bool ExpireOnlineIntents(string group, DateTime now)
    {
        if (!_controlRooms.TryGetValue(group, out var players)) return false;
        var changed = false;
        lock (players)
        {
            foreach (var player in players)
            {
                if (player.OnlineEventConsumed || player.OnlineEventGeneration <= 0
                    || player.OnlineReadyExpireTime > now) continue;
                ExpireOnlineIntent(group, player, "超时检查");
                changed = true;
            }
        }
        return changed;
    }

    private void ExpireOnlineIntent(string group, ControlRoomPlayer player, string source)
    {
        var generation = player.OnlineEventGeneration;
        var expireUtc = player.OnlineReadyExpireTime;
        player.ExpiredOnlineEventGeneration = generation;
        DisarmOnlineIntent(player);
        _logger?.LogWarning(
            "[联机锄地] 控制房间 {Group} 成员 {PlayerName}({Uid}) 上线意图已超时（{Source}，gen={Generation}，到期时间={ExpireUtc:yyyy-MM-dd HH:mm:ss}Z），自动清除上线状态",
            group, player.PlayerName, player.PlayerUid, source, generation, expireUtc);
    }

    internal void ExpireControlRoomTaskStatus(string group, DateTime now)
    {
        if (!_controlRooms.TryGetValue(group, out var players)) return;
        lock (players)
        {
            foreach (var player in players)
            {
                if (!TaskRunningExpiryDecisions.ShouldResetTaskRunning(player.TaskRunning, now.Ticks, player.TaskRunningExpireTime.Ticks))
                    continue;
                _logger?.LogWarning("控制房间 {Group} 成员 {PlayerName}({Uid}) 任务运行态已超时，自动复位为未运行",
                    group, player.PlayerName, player.PlayerUid);
                player.TaskRunning = false;
                player.TaskStatusAvailable = false;
                player.TaskPaused = false;
                player.CurrentTaskName = null;
                player.CurrentTaskGroupName = null;
                player.CurrentRouteDisplay = null;
                player.CurrentScriptRouteName = null;
                player.ScriptTaskProgress = null;
                player.FriendshipProgress = null;
                player.TaskRunningExpireTime = DateTime.MinValue;
            }
        }
    }

    private static void DisarmOnlineIntent(ControlRoomPlayer player)
    {
        player.OnlineEventConsumed = true;
        player.OnlineReady = false;
        player.OnlineMode = "none";
        player.OnlineReadyExpireTime = DateTime.MinValue;
    }

    public bool CheckAndTransition(string group, out int generation) => CheckAndTransition(group, ControlUtcNow, out generation);

    internal bool CheckAndTransition(string group, DateTime now, out int generation)
    {
        generation = 0;
        var state = _roomAllReadyStates.GetOrAdd(group, _ => new RoomAllReadyState());
        // 状态机已就绪或已消费 → 不再重复触发，等待新事件
        if (state.State != "idle" && state.State != "waiting")
            return false;

        var players = GetControlRoomPlayers(group);
        var onlinePlayers = players.Where(p => p.Online).ToList();
        if (onlinePlayers.Count == 0) return false;

        // 就绪成员 = 有新上线事件（未消费）的成员
        var readyPlayers = onlinePlayers.Where(p => HasLiveOnlineIntent(p, now)).ToList();
        // 预期开锄人数 = 所有在线成员上报的 ExpectedHoeingPlayers 的最小值（下限保底 1，防止默认 0）。
        // 严格以设置人数为准，不按在线人数封顶：缺人（含助手从未连接/已离线的成员）就等，不开锄。
        // 人少的队伍应把人数改成实际人数。（推翻 R6 封顶修复：用户明确取舍"缺 1 人都不开锄"。）
        var threshold = onlinePlayers.Count > 0 ? onlinePlayers.Min(p => Math.Max(1, p.ExpectedHoeingPlayers)) : 1;
        Console.WriteLine("[探针服务端] CheckAndTransition: group=" + group + " onlinePlayers=" + onlinePlayers.Count + " ready=" + readyPlayers.Count + " threshold=" + threshold + " state=" + state.State);

        // 就绪人数未达预期 → 保持"已上线等待"，不广播 AllReady、不消费
        if (readyPlayers.Count < threshold)
        {
            // [S5 止血] 可观测性日志：说明在等谁（在线但未就绪的成员），不改任何行为/状态机
            var waitingPlayers = onlinePlayers.Except(readyPlayers).ToList();
            var waitingDesc = waitingPlayers.Count > 0
                ? string.Join(", ", waitingPlayers.Select(p => p.PlayerName + "(" + p.PlayerUid + ")"))
                : "（无在线未就绪成员）";
            _logger?.LogInformation("[联机锄地] 房间 {Group} 就绪人数不足：{Ready}/{Threshold}，等待成员：{Waiting}",
                group, readyPlayers.Count, threshold, waitingDesc);
            Console.WriteLine("[探针服务端] CheckAndTransition: 未达预期人数，等待 ready=" + readyPlayers.Count + "/" + threshold + " 等待成员=" + waitingDesc + ", group=" + group);
            return false;
        }

        // 找出就绪成员中当前轮次的最小 generation
        var minGen = readyPlayers.Min(p => p.OnlineEventGeneration);
        state.State = "ready";
        state.CurrentGeneration = minGen;
        generation = minGen;
        Console.WriteLine("[探针服务端] CheckAndTransition: 就绪，generation=" + minGen + " 广播 AllReady, group=" + group);
        return true;
    }

    /// <summary>
    /// 在广播 AllReady 前校验参与者的顶层绑定布局。
    ///
    /// CoordinatedBatchState.Apply 原本只能等每个客户端注册后才发现 layout 不一致，
    /// 此处提前给出成员级原因并放弃本轮。旧客户端没有 OnlineHoeingGroupTypes 时按全配置组
    /// 兼容；若整轮都没有绑定则不在这里拦截，保留旧协议的状态机行为，客户端会在本地给出空绑定提示。
    /// </summary>
    public string? ValidateCoordinatedBindingLayout(string group, IReadOnlyCollection<string> participantUids)
    {
        var participants = GetControlRoomPlayers(group)
            .Where(p => participantUids.Contains(p.PlayerUid))
            .GroupBy(p => p.PlayerUid, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        return ValidateCoordinatedBindingLayout(participants);
    }

    internal static string? ValidateCoordinatedBindingLayout(IReadOnlyList<ControlRoomPlayer> participants)
    {
        if (participants.Count == 0) return "没有找到本轮参与成员";

        var bound = participants.Where(p => p.OnlineHoeingGroupNames.Count > 0).ToList();
        if (bound.Count == 0) return null;

        string? expectedLayout = null;
        string? expectedUid = null;
        foreach (var player in participants)
        {
            var names = player.OnlineHoeingGroupNames ?? [];
            if (names.Count == 0)
                return $"成员「{player.PlayerName}」未绑定任何项目；同一轮每位参与者至少需要一项。";
            if (names.Any(string.IsNullOrWhiteSpace))
                return $"成员「{player.PlayerName}」存在空的绑定名称。";

            var types = player.OnlineHoeingGroupTypes;
            if (types is null or { Count: 0 })
                types = Enumerable.Repeat("group", names.Count).ToList();
            else if (types.Count != names.Count)
                return $"成员「{player.PlayerName}」的绑定名称与类型数量不一致（{names.Count}/{types.Count}）。";

            if (types.Any(t => t is not ("group" or "onedragon")))
                return $"成员「{player.PlayerName}」存在未知绑定类型；只能是配置组或一条龙。";

            var duplicate = names.Zip(types)
                .GroupBy(x => $"{x.Second}\u0000{x.First}", StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null)
                return $"成员「{player.PlayerName}」存在重复绑定项。";

            var layout = string.Join(",", types);
            if (layout.Length > 1024)
                return $"成员「{player.PlayerName}」的绑定布局超过协议上限。";
            if (expectedLayout == null)
            {
                expectedLayout = layout;
                expectedUid = player.PlayerUid;
                continue;
            }
            if (!string.Equals(expectedLayout, layout, StringComparison.Ordinal))
            {
                return $"成员「{player.PlayerName}」与成员「{expectedUid}」的绑定数量或类型顺序不一致。";
            }
        }

        return null;
    }

    /// <summary>消费上线状态（复位 OnlineReady + 记录历史 + 标记 generation 已消费）。在广播 AllReady 后调用。
    /// participantUids 为本轮参与者 UID 快照：按 UID 集合消费（而非 OnlineEventGeneration == minGen），
    /// 修复"只消费 minGen 成员、高 gen 成员事件残留武装"——残留事件会被后续补评估/新事件当成新轮次
    /// 幻影触发，把本轮没触发上线的成员卷入下一轮。传 null 时退化为旧的按 generation 等值消费（兼容）。</summary>
    public void ConsumeOnlineReady(string group, int generation, IReadOnlyCollection<string>? participantUids = null)
    {
        Console.WriteLine("[探针服务端] ===== ConsumeOnlineReady 被调用, group=" + group + " generation=" + generation + " =====");
        if (_controlRooms.TryGetValue(group, out var rawPlayers))
        {
            int consumed = 0;
            var now = DateTime.UtcNow;
            lock (rawPlayers)
            {
                foreach (var p in rawPlayers)
                {
                    var inRound = participantUids == null
                        ? p.OnlineEventGeneration == generation
                        : !p.OnlineEventConsumed && p.OnlineEventGeneration > 0 && participantUids.Contains(p.PlayerUid);
                    if (inRound)
                    {
                        var localNow = TimeZoneInfo.ConvertTimeFromUtc(now, TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai"));
                        var dateStr = localNow.Hour < 4
                            ? localNow.AddDays(-1).ToString("yyyy-MM-dd")
                            : localNow.ToString("yyyy-MM-dd");
                        p.OnlineHistory.Add(new
                        {
                            mode = p.OnlineMode,
                            onlineTime = TimeZoneInfo.ConvertTimeFromUtc(p.LastHeartbeat, TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai")).ToString("HH:mm"),
                            consumeTime = localNow.ToString("HH:mm"),
                            date = dateStr,
                            timestamp = now
                        });
                        while (p.OnlineHistory.Count > 20)
                            p.OnlineHistory.RemoveAt(0);
                        // 标记已消费（保留连接业务收据和稳定执行端的原代次，不续期或重新布防）。
                        var key = RecoverableOnlineKey(group, p);
                        if (_recoverableOnlineIntents.TryGetValue(key, out var original)
                            && original.Generation == p.OnlineEventGeneration)
                            _recoverableOnlineIntents[key] = original with { State = "consumed" };
                        DisarmOnlineIntent(p);
                        consumed++;
                    }
                }
            }
            Console.WriteLine("[探针服务端] ConsumeOnlineReady: 消费了 " + consumed + " 个成员, group=" + group);
            // 更新房间状态
            if (_roomAllReadyStates.TryGetValue(group, out var state))
            {
                state.State = "consumed";
                state.LastConsumedGeneration = generation;
            }
        }
        else
        {
            Console.WriteLine("[探针服务端] ConsumeOnlineReady: 找不到 group=" + group);
        }
        Console.WriteLine("[探针服务端] ===== ConsumeOnlineReady 结束, group=" + group + " =====");
    }

    /// <summary>解除指定成员的武装上线事件（不记 OnlineHistory）。用于确认超时耗尽（MarkExhausted）收尾：
    /// 本轮放弃开锄时把参与者的武装事件一并清掉，避免残留事件在后续任意新上报时被 CheckAndTransition
    /// 当成"已就绪"幻影触发新一轮。与 ConsumeOnlineReady 的区别：不记"已联机记录"（本轮并未开锄）。</summary>
    public void DisarmOnlineEvents(string group, IReadOnlyCollection<string> uids)
    {
        if (_controlRooms.TryGetValue(group, out var players))
        {
            int disarmed = 0;
            lock (players)
            {
                // 人工停止、重置或更新的明确任务也必须撤销已断线的稳定候场代次。
                foreach (var entry in _recoverableOnlineIntents.Where(e => e.Key.Group == group && uids.Contains(e.Key.Uid)
                    && e.Value.State == "pending").ToArray())
                    _recoverableOnlineIntents[entry.Key] = entry.Value with { State = "withdrawn" };
                foreach (var p in players)
                {
                    if (!p.OnlineEventConsumed && p.OnlineEventGeneration > 0 && uids.Contains(p.PlayerUid))
                    {
                        p.OnlineEventConsumed = true;
                        p.OnlineReady = false;
                        p.OnlineMode = "none";
                        p.OnlineReadyExpireTime = DateTime.MinValue;
                        disarmed++;
                    }
                }
            }
            Console.WriteLine("[探针服务端] DisarmOnlineEvents: 解除武装 " + disarmed + " 个成员, group=" + group);
        }
    }

    /// <summary>清除指定玩家的 OnlineHistory（已联机记录）。由 ClearOnlineHistory Hub 端点调用。
    /// group 参数必须是 _controlRooms 的键（"CTRL_xxx" 组名），不是裸 roomCode。
    /// 注意必须清所有同 UID 条目：同 UID 可能残留多条（换 ClientInstanceId/旧客户端重连产生的
    /// 离线幽灵条目），上线事件按 ConnectionId 只记在活连接条目上，若只清 FirstOrDefault（列表
    /// 靠前的往往是幽灵），活条目的历史会随全量广播带回客户端，表现为"清除记录无效"。</summary>
    public void ClearOnlineHistory(string group, string playerUid)
    {
        if (_controlRooms.TryGetValue(group, out var players))
        {
            lock (players)
            {
                var matched = players.Where(p => p.PlayerUid == playerUid).ToList();
                foreach (var player in matched)
                {
                    player.OnlineHistory.Clear();
                }
                if (matched.Count > 0)
                {
                    Console.WriteLine("[探针服务端] ClearOnlineHistory: 已清除玩家 " + playerUid + " 的 OnlineHistory（匹配条目 " + matched.Count + " 条）, group=" + group);
                }
                else
                {
                    Console.WriteLine("[探针服务端] ClearOnlineHistory: 找不到玩家 uid=" + playerUid + ", group=" + group);
                }
            }
        }
        else
        {
            Console.WriteLine("[探针服务端] ClearOnlineHistory: 找不到 group=" + group);
        }
    }

    public void BeginConfirming(string group, int generation, List<string> targetUids)
    {
        if (_roomAllReadyStates.TryGetValue(group, out var state))
        {
            state.State = "confirming";
            state.CurrentGeneration = generation;
            state.ConfirmedUids = new HashSet<string>();
            state.PendingConfirmUids = targetUids;
            state.ConfirmAttempts = 0;
        }
    }

    public bool RegisterConfirmAck(string group, string uid, int generation)
    {
        if (!_roomAllReadyStates.TryGetValue(group, out var state)) return false;
        if (state.State != "confirming") return false;
        if (generation != state.CurrentGeneration) return false;
        state.ConfirmedUids.Add(uid);
        return state.ConfirmedUids.Count >= state.PendingConfirmUids.Count;
    }

    public void MarkExhausted(string group)
    {
        if (_roomAllReadyStates.TryGetValue(group, out var state))
            state.State = "exhausted";
    }

    /// <summary>确认轮成功收尾：状态机回 idle，允许后续补评估/新事件开新一轮。</summary>
    public void MarkRoundCompleted(string group)
    {
        if (_roomAllReadyStates.TryGetValue(group, out var state))
            state.State = "idle";
    }

    public bool IsStateConfirming(string group)
    {
        return _roomAllReadyStates.TryGetValue(group, out var state) && state.State == "confirming";
    }

    public List<string> GetPendingConfirmUids(string group, List<string> targetUids)
    {
        if (!_roomAllReadyStates.TryGetValue(group, out var state)) return targetUids;
        return targetUids.Where(uid => !state.ConfirmedUids.Contains(uid)).ToList();
    }

    public bool IsAllConfirmed(string group, List<string> targetUids)
    {
        if (!_roomAllReadyStates.TryGetValue(group, out var state)) return false;
        return state.ConfirmedUids.Count >= targetUids.Count;
    }

    public List<string> GetUnconfirmedUids(string group, List<string> targetUids)
    {
        if (!_roomAllReadyStates.TryGetValue(group, out var state)) return targetUids;
        return targetUids.Where(uid => !state.ConfirmedUids.Contains(uid)).ToList();
    }

    public List<string> GetConfirmedUids(string group)
    {
        if (_roomAllReadyStates.TryGetValue(group, out var state))
            return state.ConfirmedUids.ToList();
        return new List<string>();
    }

    public void IncrementConfirmAttempts(string group)
    {
        if (_roomAllReadyStates.TryGetValue(group, out var state))
            state.ConfirmAttempts++;
    }

    public string? GetConnectionIdByUid(string group, string uid)
    {
        if (_controlRooms.TryGetValue(group, out var players))
            lock (players) { return players.FirstOrDefault(p => p.PlayerUid == uid)?.ConnectionId; }
        return null;
    }

    public string? GetUidByConnectionId(string group, string connectionId)
    {
        if (_controlRooms.TryGetValue(group, out var players))
            lock (players) { return players.FirstOrDefault(p => p.ConnectionId == connectionId)?.PlayerUid; }
        return null;
    }

    // ========== 房间实时日志汇聚：观众驱动订阅表 ==========
    // "CTRL_{roomCode}:{targetUid}" → 订阅者 connectionId 集合。Hub 方法可并发，集合一律 lock 访问。
    // 目标端只需要"有没有人在看"：订阅数变化由 Hub 转发 MemberLogSubscribersChanged(count)。

    /// <summary>单个目标成员的订阅者上限（防御异常端刷订阅导致集合膨胀）。</summary>
    private const int MaxLogSubscribersPerTarget = 20;

    private readonly ConcurrentDictionary<string, HashSet<string>> _logSubscriptions = new();

    private static string LogSubKey(string group, string targetUid) => $"{group}:{targetUid}";

    /// <summary>订阅某成员的日志流。返回订阅后总数；-1=已达上限未订阅成功。幂等（重复订阅不重复计数）。</summary>
    public int SubscribeMemberLog(string group, string targetUid, string subscriberConnectionId)
    {
        var key = LogSubKey(group, targetUid);
        // retry 循环：拿到的 set 可能正被并发退订删 key（空集移除），
        // 若继续往孤儿 set 里 Add 会导致订阅者不可见。lock 内验证 set 仍是字典当前值，否则重拿。
        while (true)
        {
            var set = _logSubscriptions.GetOrAdd(key, _ => []);
            lock (set)
            {
                if (!_logSubscriptions.TryGetValue(key, out var cur) || !ReferenceEquals(cur, set))
                    continue; // 已被并发移除，重拿当前 set
                if (!set.Add(subscriberConnectionId)) return set.Count; // 幂等
                if (set.Count > MaxLogSubscribersPerTarget)
                {
                    set.Remove(subscriberConnectionId);
                    return -1;
                }
                return set.Count;
            }
        }
    }

    /// <summary>退订某成员的日志流。返回退订后总数；key 空集时移除。未订阅过返回 null（无需通知）。</summary>
    public int? UnsubscribeMemberLog(string group, string targetUid, string subscriberConnectionId)
    {
        var key = LogSubKey(group, targetUid);
        if (!_logSubscriptions.TryGetValue(key, out var set)) return null;
        lock (set)
        {
            if (!set.Remove(subscriberConnectionId)) return null;
            var count = set.Count;
            // 引用相等重载：只移除"还是这个 set"的键值对，避免误删并发重建的新 set
            if (count == 0) _logSubscriptions.TryRemove(new KeyValuePair<string, HashSet<string>>(key, set));
            return count;
        }
    }

    /// <summary>连接断开清理：把该连接从所有订阅中移除。
    /// 返回受影响的 (group, targetUid, 剩余订阅数) 列表，供 Hub 逐个通知目标成员。</summary>
    public List<(string Group, string TargetUid, int Count)> RemoveLogSubscriberEverywhere(string connectionId)
    {
        var changed = new List<(string, string, int)>();
        foreach (var (key, set) in _logSubscriptions)
        {
            lock (set)
            {
                if (!set.Remove(connectionId)) continue;
                var count = set.Count;
                // 引用相等重载：只移除"还是这个 set"的键值对，避免误删并发重建的新 set
                if (count == 0) _logSubscriptions.TryRemove(new KeyValuePair<string, HashSet<string>>(key, set));
                // key 形如 "CTRL_xxx:uid"，uid 为纯数字、group 不含冒号，Split 安全
                var parts = key.Split(':', 2);
                changed.Add((parts[0], parts.Length > 1 ? parts[1] : "", count));
            }
        }
        return changed;
    }

    /// <summary>查询某目标当前订阅数（调试用/测试用）。</summary>
    public int GetLogSubscriberCount(string group, string targetUid)
    {
        if (!_logSubscriptions.TryGetValue(LogSubKey(group, targetUid), out var set)) return 0;
        lock (set) { return set.Count; }
    }

    /// <summary>取某目标成员的订阅者 connectionId 快照副本（MemberLogBatch 只发订阅者用，带宽优化）。</summary>
    public IReadOnlyCollection<string> GetLogSubscriberConnections(string group, string targetUid)
    {
        if (!_logSubscriptions.TryGetValue(LogSubKey(group, targetUid), out var set)) return [];
        lock (set) { return set.ToList(); }
    }
}

// 内部快照保持现有 PlayerListUpdated 字段形状；记录及只读集合不会随房间后续变更而改变。
internal sealed record RoomPlayerSnapshot(string ConnectionId, string PlayerId, string PlayerName, string PlayerUid,
    string ReportedVersion, PlayerStatus Status, DateTime LastHeartbeat, int CurrentRouteIndex,
    DateTime RouteStartTime, double RouteEstimatedSeconds, bool IsAbnormal, string? WaitPointId,
    long TargetProgress, long CurrentProgress)
{
    internal static RoomPlayerSnapshot Capture(PlayerInfo player) => new(player.ConnectionId, player.PlayerId,
        player.PlayerName, player.PlayerUid, player.ReportedVersion, player.Status, player.LastHeartbeat,
        player.CurrentRouteIndex, player.RouteStartTime, player.RouteEstimatedSeconds, player.IsAbnormal,
        player.WaitPointId, player.TargetProgress, player.CurrentProgress);
}

internal sealed record RoomExpirySnapshot(string RoomCode, bool HostTimedOut,
    IReadOnlyList<RoomPlayerSnapshot> RemovedPlayers, IReadOnlyList<RoomPlayerSnapshot> RemainingPlayers);
internal sealed record GameDisconnectResult(Room Room, string RoomCode, bool WasHost, bool ClosedRoom);
