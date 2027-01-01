using System;
using System.Collections.Generic;

namespace Mistletoe.Shared;

// 控制房保存角色和来源；实际游戏房每轮只包含当前世界和获准跟跑的人。
public sealed record PotRoomSettings(List<string> HolderUids, bool MainWorlds = true,
    bool HolderWorlds = true, int Limit = 6);

public sealed record PotSettingsRequest(string RoomCode, string PlayerUid, string Password,
    PotRoomSettings? Settings = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PotRoomSettings? ExpectedSettings { get; init; }
}
public sealed record PotSettingsReply(bool Accepted, string? Reason = null, PotRoomSettings? Settings = null);

// RoundId 也是唯一的游戏协调批次号。名字只用于游戏内组队，不能替代 UID 授权。
public sealed record PotRound(string RoundId, string HostUid, bool HostStandby,
    Dictionary<string, string> MemberNames, DateOnly? GameDay = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ChuanSanPlan? ChuanSan = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionRulesJson { get; init; }
    // 传三的轮换账号与助手环境不同，个人设置以派工的环境 UID 定位。
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionEnvironmentUid { get; init; }
}

// 一组只派一次原生作业。世界顺序不等于入队名单；关闭主号世界时主号仍必须在队内。
public sealed record ChuanSanPlan(string[] MainUids, string[] Worlds, bool HoldersFollow, bool StopOnAllExp)
{
    public const string Capability = "chuansan.run.v1";
    public const string RouteDirectory = "传奇（4人）";
    public bool Standby(string uid) => !HoldersFollow && !Array.Exists(MainUids, x => x == uid);
    public bool Valid(PotRound round)
    {
        var names = round.MemberNames;
        return names.Count is >= 2 and <= 4 && MainUids is { Length: >= 1 and <= 3 } && MainUids.Length < names.Count
            && Worlds is { Length: >= 1 and <= 4 } && Worlds[0] == round.HostUid
            && Array.TrueForAll(MainUids, uid => uid != null && names.ContainsKey(uid))
            && Array.TrueForAll(Worlds, uid => uid != null && names.ContainsKey(uid))
            && new HashSet<string>(MainUids).Count == MainUids.Length && new HashSet<string>(Worlds).Count == Worlds.Length
            && round.HostStandby == Standby(round.HostUid);
    }
}

// prepared：本机已完成最后的准入检查，等待放行。released：原作业已退出且已确认退队。
// HarvestStarted=false 必须有原作业未进入采集的凭据；null 表示旧版或未知，不能退还额度。
// ManualStop 只记录本机明确的人为撤回，不能把协同撤销、掉线或游戏退出算作人工停止。
public sealed record PotProcessEpoch(int ProcessId, long StartTicksUtc);
public sealed record PotReport(string RoundId, string Stage, string? Result = null,
    string? Reason = null, string? Manifest = null, bool? HarvestStarted = null, bool? ManualStop = null,
    int? CompletedRoutes = null, int? PlannedRoutes = null, PotProcessEpoch? GameEpoch = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string[]? CompletedWorlds = null);
public sealed record PotAssignment(PotRound Round, bool Permit = false, bool Cancel = false,
    DateTimeOffset? RequestedAtUtc = null, int OnlineGeneration = 0, bool WasPermitted = false, bool StopRequested = false);
public sealed record PotMemberView(string Uid, bool Holder, int Completed, int UsedToday,
    string WorldState, string Status);
public sealed record PotRoomView(string? BatchId, bool Active, string Summary, List<PotMemberView> Members, long IntentVersion = 0);

public sealed record ConfirmedRoomExecutor(string Uid, string InstanceId, string MachineId, string ConnectionId);

// sync 不登记上线；自动上线沿用控制房的真实上线回执。manual 只派给已选择的主号。
public sealed record PotSyncRequest(string RoomCode, string Operation = "sync", string? RequestId = null,
    List<string>? MainUids = null, PotReport? Report = null, long? ExpectedIntentVersion = null, DateTimeOffset? RequestedAtUtc = null,
    IReadOnlyList<ConfirmedRoomExecutor>? ConfirmedExecutors = null);
public sealed record PotSyncReply(bool Accepted, string? Reason = null, PotRoomSettings? Settings = null,
    PotRoomView? View = null, PotAssignment? Assignment = null, int ConsumedGeneration = 0,
    DateTimeOffset? ServerTimeUtc = null, DateTimeOffset? LastStopAtUtc = null);
