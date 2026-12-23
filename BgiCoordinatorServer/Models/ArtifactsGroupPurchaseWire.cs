using System;
using System.Collections.Generic;
using System.Linq;

namespace Mistletoe.Shared;

// 团购在现有控制房间中的增量数据。数字枚举与 BGI 原生任务的报告一致。
public enum PurchasePhase
{
    HostReady, Joining, Positioning, Positioned, Recovering, LeftWorld, Collecting,
    RouteStarted, RouteCompleted, ReleaseRequested, Releasing, Released,
    IndependentCleanup, Completed, Partial, Failed, Cancelled
}

// 手动类型是房间登记属性，与实际任务绑定识别结果分开。
public static class ControlRoomType
{
    public const string Auto = "auto";
    public const string Hoeing = "hoeing";
    public const string Purchase = "purchase";
    public const string Pot = "pot";
    public static bool IsValid(string? value) => value is Auto or Hoeing or Purchase or Pot;
}

public sealed record PurchaseRoomSettings(List<string> HolderUids, int MainOnlineWaitSeconds = 180,
    int FinalOnlineWaitSeconds = 3600, int HolderPreparationWaitSeconds = 3600,
    int GatheringRecoveryWaitSeconds = 1200, bool? ShortRouteMode = null);

public sealed record PurchaseMember(string Uid, int Seat, PurchasePhase Phase,
    bool WasPositioned = false, bool RegionInvalid = false, bool ReleaseRequested = false, bool Released = false,
    bool HandoffComplete = false, long Visit = 0, long ObservationId = 0, DateTime? PositionedAtUtc = null,
    bool ExitPending = false);

public sealed record PurchaseSnapshot(bool HostReady, IReadOnlyList<PurchaseMember> Members,
    bool CollectionTimedOut = false, IReadOnlyList<string>? CompletedRoutes = null,
    IReadOnlyList<string>? UnconfirmedRoutes = null, DateTime? ServerTimeUtc = null);

public sealed record PurchaseContext(string RoundId, string LocalUid, string HostUid,
    IReadOnlyDictionary<string, string> MemberNames, bool ShortRouteMode = false);

public sealed record PurchaseReport(PurchasePhase Phase, int Seat = 0, string? MemberUid = null,
    string? Route = null, string? Reason = null, long Visit = 0, long ObservationId = 0,
    DateTime? ObservedAfterUtc = null, DateTime? ObservedByUtc = null);

public sealed record PurchaseEvent(string RoundId, string Kind, PurchaseReport? Report = null,
    string? Reason = null, string? StartInstructionId = null);

public sealed record PurchaseInstruction(string Id, string Kind, string RoundId, PurchaseContext? Context = null,
    string? Reason = null, bool? RunCompletionAction = null, bool Manual = false, int? OnlineGeneration = null,
    string? SupersededStartInstructionId = null, DateTimeOffset? RequestedAtUtc = null,
    string? SupersededResetId = null, string? ResetBatchId = null, int? ResetGeneration = null,
    bool OnlineAfterReset = false);

// 最终等待只允许确认当前整份离线名单。没有确认号时仅展示，不能人工结批。
public sealed record PurchaseFinalWait(string BatchId, DateTime WaitUntilUtc, IReadOnlyList<string> MainUids,
    string? ConfirmationId);

// 结束等待时开轮名单必须为空，旧服务端忽略新增字段也不会派工。
public sealed record PurchaseManualRequest(string RoomCode, IReadOnlyList<string> MainUids,
    bool RunWaitingTask = false, bool RunCompletionAction = false, PurchaseFinalWait? EndFinalWait = null,
    string? OperationId = null, IReadOnlyDictionary<string, string>? ExpectedAttempts = null);
public sealed record PurchaseManualReply(bool Accepted, string? Reason = null,
    IReadOnlyDictionary<string, string>? Results = null);

public sealed record PurchaseRoundView(string RoundId, PurchaseSnapshot Snapshot);

public sealed record PurchaseMemberView(string Uid, string Role, string State, string? Reason = null,
    string? Wholesale = null, bool CompletionActionRequested = false, string? CurrentTask = null,
    bool ReleaseConfirmed = false, string? StartInstructionId = null, bool? Participating = null,
    string? AttemptId = null, bool? Registered = null);

// 只列仍由该轮占用的席位；历史归属见 PurchaseRoundView，不可用于停止或复排。
public sealed record PurchaseActiveRound(string RoundId, string MainUid, IReadOnlyList<string> HolderUids);

public sealed record PurchaseRoomView(string? BatchId, string? CurrentHostUid, bool Ended,
    IReadOnlyList<PurchaseMemberView> Members, DateTime? WaitUntilUtc = null, string? WaitReason = null,
    DateTime? BatchStartedAtUtc = null, string? CurrentRoundId = null, DateTime? BatchEndedAtUtc = null,
    PurchaseFinalWait? FinalWait = null, IReadOnlyList<PurchaseActiveRound>? ActiveRounds = null)
{
    public string? RoundFor(string uid) => ActiveRounds == null ? CurrentRoundId : ActiveRounds
        .FirstOrDefault(r => r.MainUid == uid || r.HolderUids.Contains(uid))?.RoundId;
}

public sealed record PurchaseHistoryEntry(string RoomCode, PurchaseRoomView View, DateTime EndedAtUtc,
    IReadOnlyList<PurchasePastAttempt>? PreviousMains = null);
public sealed record PurchasePastAttempt(string Uid, int RoundNumber, int Outcome, string? Reason);

// 房间在线回执并不代表已经进入团购队列。只有确认撞号时才要求助手给当前新请求换号。
public sealed record PurchaseRegistration(bool Registered, int GenerationFloor = 0, string? BlockedReason = null);

public sealed record PurchaseSyncRequest(string RoomCode, bool Binding, bool OnlineReady,
    int OnlineGeneration, string? BulkRoute = null, PurchaseRoomSettings? Settings = null,
    IReadOnlyList<PurchaseEvent>? Events = null, IReadOnlyList<string>? Acknowledged = null, bool BindingKnown = false,
    bool AutomaticHolderOnline = false, IReadOnlyList<string>? LiveManualOnlineAcknowledged = null,
    int RecoveryVersion = 0, bool DeferForManualWork = false, bool RegistrationProbe = false,
    IReadOnlyList<int>? ReplacedRegistrationGenerations = null, bool RenewedConfirmedRegistration = false);

// 监控端 false 只有在 RoomPurposeConfirmed 为 true 时才表示已确认普通房间；旧回执缺省仍为未知。
public sealed record PurchaseSyncReply(bool IsPurchaseRoom, PurchaseRoomSettings? Settings,
    PurchaseRoomView? View, IReadOnlyList<PurchaseInstruction> Instructions,
    IReadOnlyList<PurchaseRoundView> Rounds, bool RoomPurposeConfirmed = false, string? RoomType = null,
    PurchaseRegistration? Registration = null, bool? Persisted = null, int RecoveryVersion = 0,
    DateTimeOffset? ServerTimeUtc = null);
