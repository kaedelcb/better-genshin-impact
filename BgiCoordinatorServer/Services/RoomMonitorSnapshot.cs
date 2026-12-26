using System.Text.Json.Serialization;
using BgiCoordinatorServer.Models;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

/// <summary>管理员页面专用快照；只复制展示字段，不返回房间对象或控制命令。</summary>
public sealed record RoomMonitorSnapshot(
    DateTime CapturedAtUtc,
    int TotalRoomCount,
    int StartedRoomCount,
    int OnlineMemberCount,
    int DisconnectedRoomCount,
    List<RoomMonitorRoom> Rooms,
    int ConnectedControlRoomCount,
    int ConnectedControlMemberCount,
    List<RoomMonitorControlRoom> ControlRooms)
{
    public bool ControlRoomNotesUnavailable { get; init; }
    public bool PurchaseDataUnavailable { get; init; }

    public static RoomMonitorSnapshot Create(RoomManager manager, DateTime utcNow, TimeSpan onlineTimeout,
        RoomHoeingHistory? history = null, IReadOnlyDictionary<string, string>? notes = null,
        ControlRoomAuth? auth = null, IReadOnlyDictionary<string, PurchaseRoomView>? purchaseRooms = null,
        IReadOnlyDictionary<(string Code, string Uid), string>? readiness = null,
        IReadOnlyDictionary<string, PotRoomView>? potRooms = null)
    {
        // 已连接/有备注/今日记录仍按原规则展示；历史团购由历史页查看，不累积进实时列表。
        var today = RoomLogArchive.GetDate(utcNow);
        var visiblePurchases = purchaseRooms?.Where(pair => !string.IsNullOrEmpty(pair.Value.BatchId)
                && (!pair.Value.Ended || (pair.Value.BatchEndedAtUtc ?? pair.Value.BatchStartedAtUtc) is not DateTime recorded
                    || RoomLogArchive.GetDate(recorded) == today))
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        // 助手先加入控制房间；游戏锄地房间通常到真正开锄时才创建。
        var controlRooms = manager.GetControlRoomMonitorRooms()
            .Where(room => room.OnlineCount > 0 || notes?.ContainsKey(room.Code) == true
                || visiblePurchases?.Contains(room.Code) == true)
            .ToList();
        // 有备注、今日锄地记录或当前/今日团购批次的助手房间在离线后也可查询。
        var savedCodes = history?.GetTodayRoomCodes(utcNow) ?? [];
        var visibleCodes = controlRooms.Select(room => room.Code).ToHashSet(StringComparer.Ordinal);
        var visiblePots = potRooms?.Where(pair => pair.Value.Active).Select(pair => pair.Key) ?? [];
        foreach (var code in savedCodes.Concat(notes?.Keys ?? []).Concat(visiblePurchases ?? []).Concat(visiblePots))
            if (visibleCodes.Add(code))
                controlRooms.Add(new RoomMonitorControlRoom(code, 0, 0, false, null, []));
        if (auth is not null || purchaseRooms is not null || potRooms is not null)
        {
            Dictionary<string, RegisteredControlRoom>? registrations = null;
            controlRooms = controlRooms.Select(room =>
            {
                var pot = potRooms?.GetValueOrDefault(room.Code);
                var registrationType = auth?.GetPurchaseRoom(room.Code);
                if (registrationType?.RoomType == ControlRoomType.ChuanSan)
                    return room with { Purpose = ControlRoomType.ChuanSan };
                if (pot != null || registrationType?.RoomType == ControlRoomType.Pot)
                    return room with { Purpose = ControlRoomType.Pot, Pot = pot };
                var purchase = purchaseRooms?.GetValueOrDefault(room.Code);
                var settings = registrationType?.Settings;
                if (purchase is null && settings is null) return room;
                if (auth is not null) registrations ??= auth.ReadRegistrations().ToDictionary(item => item.RoomCode, StringComparer.Ordinal);
                var registration = registrations?.GetValueOrDefault(room.Code);
                // 当前登记用途与历史批次分开：改绑后已结清的团购批次不会改变当前锄地用途。
                var isPurchase = settings is not null || purchase is not null && (registration is null ||
                    !purchase.Ended && !string.IsNullOrEmpty(purchase.BatchId));
                return isPurchase ? CreatePurchaseRoom(manager, room, registration, settings, purchase, readiness)
                    : room with { Purchase = purchase };
            }).ToList();
        }
        if (history is not null)
        {
            controlRooms = controlRooms.Select(room =>
            {
                var day = history.ReadToday(room.Code, utcNow);
                if (room.Members.Count == 0 && room.Purpose == "hoeing")
                {
                    var members = day.Runs.SelectMany(run => run.Members)
                        .GroupBy(member => member.Uid, StringComparer.Ordinal)
                        .Select(group => group.Last())
                        .Select(member => new RoomMonitorControlMember(member.Name, member.Uid, false,
                            false, null, null, null)).ToList();
                    room = room with { MemberCount = members.Count, Members = members };
                }
                return room with { TodayHoeing = day };
            }).ToList();
        }
        if (notes is not null)
            controlRooms = controlRooms.Select(room => room with { Note = notes.GetValueOrDefault(room.Code) }).ToList();
        controlRooms = controlRooms.OrderByDescending(room => room.OnlineCount > 0)
            .ThenBy(room => room.Code, StringComparer.Ordinal).ToList();
        var rooms = new List<RoomMonitorRoom>();
        foreach (var (room, code) in manager.GetAllRoomsWithCodes())
        {
            lock (room)
            {
                var totalRoutes = room.HostRouteListUploaded ? room.HostRouteList.Count : (int?)null;
                var members = room.Players.Select(player => CreateMember(room, player, utcNow, onlineTimeout, totalRoutes)).ToList();
                var onlineCount = members.Count(member => member.Online);
                var status = room.IsStarted
                    ? room.ExpCapBroadcasted ? "finished" : onlineCount > 0 ? "started" : "disconnected"
                    : "waiting";
                var lastHeartbeat = members
                    .Where(member => member.LastHeartbeatUtc.HasValue)
                    .Select(member => member.LastHeartbeatUtc!.Value)
                    .DefaultIfEmpty()
                    .Max();

                rooms.Add(new RoomMonitorRoom(
                    code,
                    room.Players.FirstOrDefault()?.PlayerName ?? "",
                    status,
                    room.Players.Count,
                    room.ExpectedPlayerCount,
                    onlineCount,
                    room.CreatedAt,
                    room.StartedAtUtc,
                    room.IsStarted ? Math.Max(1, room.CurrentWorldRound) : null,
                    totalRoutes,
                    lastHeartbeat == default ? null : lastHeartbeat,
                    members));
            }
        }

        rooms = rooms
            .OrderBy(room => room.Status switch { "started" => 0, "disconnected" => 1, "waiting" => 2, _ => 3 })
            .ThenByDescending(room => room.StartedAtUtc ?? room.CreatedAtUtc)
            .ToList();
        return new RoomMonitorSnapshot(
            utcNow,
            rooms.Count,
            rooms.Count(room => room.Status == "started"),
            rooms.Sum(room => room.OnlineCount),
            rooms.Count(room => room.Status == "disconnected"),
            rooms,
            controlRooms.Count(room => room.OnlineCount > 0),
            controlRooms.Sum(room => room.OnlineCount),
            controlRooms);
    }

    private static RoomMonitorControlRoom CreatePurchaseRoom(RoomManager manager, RoomMonitorControlRoom room,
        RegisteredControlRoom? registration, PurchaseRoomSettings? settings, PurchaseRoomView? purchase,
        IReadOnlyDictionary<(string Code, string Uid), string>? readiness)
    {
        var states = purchase?.Members.ToDictionary(member => member.Uid, StringComparer.Ordinal)
            ?? new Dictionary<string, PurchaseMemberView>(StringComparer.Ordinal);
        var names = registration?.Members.ToDictionary(member => member.Uid, member => member.Name, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var members = room.Members.ToList();
        var presentUids = members.Select(member => member.Uid).ToHashSet(StringComparer.Ordinal);
        // 登记角色及本批次结果包括尚未上线、已经切房或已离线的成员；补入的成员不是在线连接。
        foreach (var uid in states.Keys.Concat(settings is not null ? names.Keys : Enumerable.Empty<string>()))
            if (presentUids.Add(uid))
                members.Add(new RoomMonitorControlMember(names.GetValueOrDefault(uid) ?? "", uid,
                    false, false, null, null, null));

        var players = manager.GetControlRoomPlayers("CTRL_" + room.Code)
            .Where(player => player.Online && !string.IsNullOrEmpty(player.ConnectionId)).ToArray();
        members = members.Select(member =>
        {
            var state = states.GetValueOrDefault(member.Uid);
            if (state is null && settings is not null && names.ContainsKey(member.Uid))
            {
                var role = settings.HolderUids.Contains(member.Uid, StringComparer.Ordinal) ? "holder"
                    : settings.HolderUids.Count >= 3 ? "main" : "unknown";
                state = new PurchaseMemberView(member.Uid, role, "idle");
            }
            // 本机任务与团购轮次互不代替；未取得任务状态时不将默认 false 当作空闲。
            var matches = players.Where(p => p.PlayerUid == member.Uid).Take(2).ToArray();
            var player = member.Online && matches.Length == 1 ? matches[0] : null;
            var taskKnown = player is not null && (player.TaskStatusAvailable == true || player.BgiStatus == "stopped");
            return member with
            {
                Purchase = state,
                PurchaseReadiness = matches.Length > 1 ? "unknown" : readiness?.GetValueOrDefault((room.Code, member.Uid)),
                TaskRunning = taskKnown ? player!.TaskRunning : null,
                TaskPaused = taskKnown ? player!.TaskPaused : null,
                CurrentTaskName = taskKnown ? player!.CurrentTaskName : null,
                CurrentTaskGroupName = taskKnown ? player!.CurrentTaskGroupName : null
            };
        }).ToList();
        return room with { Purpose = "purchase", Purchase = purchase, PurchaseSettings = settings,
            Members = members, MemberCount = members.Count };
    }

    private static RoomMonitorMember CreateMember(Room room, PlayerInfo player, DateTime utcNow,
        TimeSpan onlineTimeout, int? totalRoutes)
    {
        var reconnecting = room.GracePendingMembers.ContainsKey(player.ConnectionId);
        var lastHeartbeat = player.LastHeartbeat == default ? (DateTime?)null : player.LastHeartbeat;
        var online = !reconnecting && lastHeartbeat.HasValue && utcNow - lastHeartbeat.Value <= onlineTimeout;
        int? routeNumber = online && totalRoutes > 0 && player.CurrentRouteIndex >= 0
            && player.CurrentRouteIndex < totalRoutes
                ? player.CurrentRouteIndex + 1
                : null;
        return new RoomMonitorMember(
            player.PlayerName,
            player.PlayerUid,
            online,
            reconnecting,
            player.Status.ToString(),
            routeNumber,
            lastHeartbeat);
    }
}

public sealed record RoomMonitorRoom(
    string Code,
    string HostName,
    string Status,
    int MemberCount,
    int ExpectedMemberCount,
    int OnlineCount,
    DateTime CreatedAtUtc,
    DateTime? StartedAtUtc,
    int? WorldRound,
    int? TotalRoutes,
    DateTime? LastHeartbeatUtc,
    List<RoomMonitorMember> Members);

public sealed record RoomMonitorMember(
    string Name,
    string Uid,
    bool Online,
    bool Reconnecting,
    string Status,
    int? RouteNumber,
    DateTime? LastHeartbeatUtc);

public sealed record RoomMonitorControlRoom(
    string Code,
    int MemberCount,
    int OnlineCount,
    bool AutoHoeingRunning,
    DateTime? LastHeartbeatUtc,
    List<RoomMonitorControlMember> Members)
{
    public RoomHoeingDay? TodayHoeing { get; init; }
    public string? Note { get; init; }
    public string Purpose { get; init; } = "hoeing";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PotRoomView? Pot { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PurchaseRoomSettings? PurchaseSettings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PurchaseRoomView? Purchase { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoomMonitorPurchaseSummary? PurchaseSummary => RoomMonitorPurchaseSummary.Create(Purchase);
}

public sealed record RoomMonitorPurchaseSummary(int MainCount, int SettledCount, int CompletedCount,
    int SkippedCount, int AbnormalCount, int CancelledCount)
{
    public int RoomMainCount { get; init; } = MainCount;
    public int PendingCount => MainCount - SettledCount;
    public int PartialCount { get; init; }
    public int FailedCount { get; init; }
    public int NotExecutedCount => AbnormalCount - PartialCount - FailedCount;

    internal static RoomMonitorPurchaseSummary? Create(PurchaseRoomView? purchase,
        IReadOnlyList<PurchasePastAttempt>? previousMains = null)
    {
        if (purchase is null || string.IsNullOrEmpty(purchase.BatchId)) return null;
        var mains = purchase.Members.Where(member => member.Role == "main").ToArray();
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        // 重置可能使最终视图回到待命。只用该人最近一次实际尝试补足历史，补跑中的人以本次为准。
        foreach (var previous in previousMains ?? [])
            results[previous.Uid] = ((ArtifactsGroupPurchaseOutcome)previous.Outcome).ToString();
        foreach (var main in mains)
            if (main.Participating ?? !string.Equals(main.State, "idle", StringComparison.OrdinalIgnoreCase))
                results[main.Uid] = main.State;

        int Count(ArtifactsGroupPurchaseOutcome outcome) => results.Values.Count(state => state == outcome.ToString());
        var completed = Count(ArtifactsGroupPurchaseOutcome.Succeeded);
        var skipped = Count(ArtifactsGroupPurchaseOutcome.SkippedWholesaleB);
        var partial = Count(ArtifactsGroupPurchaseOutcome.Partial);
        var failed = Count(ArtifactsGroupPurchaseOutcome.Failed);
        var abnormal = partial + failed + Count(ArtifactsGroupPurchaseOutcome.NotExecuted);
        var cancelled = Count(ArtifactsGroupPurchaseOutcome.Cancelled);
        return new(results.Count, completed + skipped + abnormal + cancelled, completed, skipped, abnormal, cancelled)
        {
            RoomMainCount = mains.Select(m => m.Uid).Distinct(StringComparer.Ordinal).Count(),
            PartialCount = partial, FailedCount = failed
        };
    }
}

public sealed record RoomMonitorControlMember(
    string Name,
    string Uid,
    bool Online,
    bool AutoHoeingRunning,
    string? RouteDisplay,
    string? Progress,
    DateTime? LastHeartbeatUtc)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PurchaseMemberView? Purchase { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PurchaseReadiness { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? TaskRunning { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? TaskPaused { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentTaskName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentTaskGroupName { get; init; }
}
