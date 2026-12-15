using System.Collections.Generic;

namespace Mistletoe.Shared;

// 控制房保存角色和来源；实际游戏房每轮只包含当前世界和获准跟跑的人。
public sealed record PotRoomSettings(List<string> HolderUids, bool MainWorlds = true,
    bool HolderWorlds = true, int Limit = 6);

public sealed record PotSettingsRequest(string RoomCode, string PlayerUid, string Password,
    PotRoomSettings? Settings = null);
public sealed record PotSettingsReply(bool Accepted, string? Reason = null, PotRoomSettings? Settings = null);

// RoundId 也是唯一的游戏协调批次号。名字只用于游戏内组队，不能替代 UID 授权。
public sealed record PotRound(string RoundId, string HostUid, bool HostStandby,
    Dictionary<string, string> MemberNames);

// prepared：本机已完成最后的准入检查，等待放行。released：原作业已退出且已确认退队。
// result: completed / empty / partial / noRoutes / failed / cancelled / rejected（确认未执行）。
public sealed record PotReport(string RoundId, string Stage, string? Result = null,
    string? Reason = null, string? Manifest = null);
public sealed record PotAssignment(PotRound Round, bool Permit = false, bool Cancel = false);
public sealed record PotMemberView(string Uid, bool Holder, int Completed, int UsedToday,
    string WorldState, string Status);
public sealed record PotRoomView(string? BatchId, bool Active, string Summary, List<PotMemberView> Members);

// sync 不登记上线；自动上线沿用控制房的真实上线回执。manual 只派给已选择的主号。
public sealed record PotSyncRequest(string RoomCode, string Operation = "sync", string? RequestId = null,
    List<string>? MainUids = null, PotReport? Report = null);
public sealed record PotSyncReply(bool Accepted, string? Reason = null, PotRoomSettings? Settings = null,
    PotRoomView? View = null, PotAssignment? Assignment = null, int ConsumedGeneration = 0);
