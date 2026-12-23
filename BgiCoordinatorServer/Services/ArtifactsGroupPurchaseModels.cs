namespace BgiCoordinatorServer.Services;

public sealed record ArtifactsGroupPurchaseWaitSettings(
    int MainOnlineWaitSeconds = 180,
    int FinalOnlineWaitSeconds = 3600,
    int HolderPreparationWaitSeconds = 3600,
    int GatheringRecoveryWaitSeconds = 1200)
{
    // 缺小号可以选择立即放弃，已派给主号的配置组仍需时间让位并执行前置步骤。
    internal int HostPreparationWaitSeconds => Math.Max(180, HolderPreparationWaitSeconds);
}

// A/B 仅接收调用方已核实的本账号当天批发收尾结果；未知也正常报名。
public enum ArtifactsGroupPurchaseWholesale { Unknown, A, B }

public enum ArtifactsGroupPurchaseMainPhase { Waiting, Preparing, Gathering, Collecting, Finishing, Ending, Settled }
public enum ArtifactsGroupPurchaseOutcome { None, Succeeded, Partial, Failed, SkippedWholesaleB, NotExecuted, Cancelled }
public enum ArtifactsGroupPurchaseHolderPhase { Reserved, Gathering, Positioned, Recovering, Releasing, Released, Positioning }

// HostReady 是到达实际团购节点；HostSucceeded/Partial/Failed/Cancelled 是整个绑定配置组已结清，
// 不是团购节点返回、启动回执、连接变化或某个区域结束。
public enum ArtifactsGroupPurchaseEvent
{
    HostReady,
    HolderPositioned,
    HolderRecovering,
    HolderFailed,
    HolderExitedWorld,
    HostReachedRegion,
    RegionHandoffComplete,
    RegionInvalid,
    HolderReleased,
    HostSucceeded,
    HostPartial,
    HostFailed,
    HostCancelled,
    HostRecovering,
    HolderPositioning
}

public enum ArtifactsGroupPurchaseActionKind
{
    BatchStarted,
    StartRound,
    StartWaitingTask,
    BeginGathering,
    BeginCollecting,
    ReleaseHolder,
    RecoverHolder,
    SkipRegion,
    EndRound,
    StopMain,
    StopHolder,
    CompletionAction,
    BatchCompleted,
    Log,
    ManualOnline,
    RetryQueued,
    PrioritizeRound
}

/// <summary>
/// 逻辑动作，不是发送或执行回执。Uid 为单个目标，MainUid 为所属主号，HolderUid/Seat 为关联区域。
/// StartRound/BeginGathering/BeginCollecting 的 HolderUids 为本轮固定占位组；StartRound 仅派这四人。
/// EndRound 为已确认业务结清（允许本地其余独立项目），不同于人工 StopMain/StopHolder。
/// </summary>
public sealed record ArtifactsGroupPurchaseAction(ArtifactsGroupPurchaseActionKind Kind, string BatchId,
    string RoundId = "", string Uid = "", string MainUid = "", string HolderUid = "", int Seat = 0,
    string Reason = "", ArtifactsGroupPurchaseOutcome Outcome = ArtifactsGroupPurchaseOutcome.None)
{
    public IReadOnlyList<string> HolderUids { get; init; } = [];
    public bool? RunCompletionAction { get; init; }
}

public sealed record ArtifactsGroupPurchaseMainSnapshot(string Uid)
{
    // 自动批默认所有登记主号参与，以兼容原在途台账；手工开批只标记明确指定的主号。
    public bool Participating { get; init; } = true;
    public bool Manual { get; init; }
    public bool RunWaitingTask { get; init; }
    public bool RunCompletionAction { get; init; }
    public bool Registered { get; init; }
    public bool Available { get; init; }
    public ArtifactsGroupPurchaseWholesale Wholesale { get; init; }
    // 离线顺延与本机正在执行更新的人工任务相互独立。后者不挪动队列位置。
    public bool Deferred { get; init; }
    public DateTime? OnlineWaitStarted { get; init; }
    public bool DeferForManualWork { get; init; }
    public bool ResumeAfterRelease { get; init; }
    public long ManualOrder { get; init; }
    public ArtifactsGroupPurchaseMainPhase Phase { get; init; }
    public string RoundId { get; init; } = "";
    public int RoundNumber { get; init; }
    public ArtifactsGroupPurchaseOutcome Outcome { get; init; }
    public ArtifactsGroupPurchaseOutcome RequestedEndOutcome { get; init; }
    public string Reason { get; init; } = "";
    public IReadOnlyList<string> InvalidHolderUids { get; init; } = [];
    public bool WaitingActionRequested { get; init; }
    public bool WaitingActionAcknowledged { get; init; }
    public bool CompletionActionRequested { get; init; }
    public ArtifactsGroupPurchaseRetry? RetryAfterRelease { get; init; }
    public bool ResetAfterRelease { get; init; }
}

public sealed record ArtifactsGroupPurchaseRetry(bool RunWaitingTask, bool RunCompletionAction,
    ArtifactsGroupPurchaseWholesale? OnlineAfterCancel = null);

public sealed record ArtifactsGroupPurchaseHolderSnapshot(string Uid)
{
    public bool Registered { get; init; }
    // 已收到当前执行端的有效报名请求，但还在核对控制房回执/登记号。
    // 仅供等待恢复判断，不作为正式报名或占位的证据。
    public int PendingRegistrationGeneration { get; init; }
    public string? PendingRegistrationSource { get; init; }
    public bool Available { get; init; }
    public bool DeferForManualWork { get; init; }
    public bool Dispatched { get; init; }
    public bool Withdrawn { get; init; }
    public bool AwaitingDispatchAfterReset { get; init; }
    public bool CompletionActionRequested { get; init; }
}

public sealed record ArtifactsGroupPurchasePositionSnapshot(string Uid)
{
    // Seat 是实际核对后冻结的 2/3/4P 区域，不是房间 UID 顺序。
    public int Seat { get; init; }
    public ArtifactsGroupPurchaseHolderPhase Phase { get; init; }
    // 同一派工内的入世次数。旧端为 0，重新派工后从头计。
    public long Visit { get; init; }
    public bool VisitExited { get; init; }
    public long ObservationId { get; init; }
    public DateTime? FirstPositionReceivedUtc { get; init; }
    public DateTime? LastPositionedAtUtc { get; init; }
    // 原始到点上界、离世下界都在协调服时基。缺证据时只暂缓该席位，重连不重置等待。
    public DateTime? MainReachedByUtc { get; init; }
    public DateTime? ExitedAfterUtc { get; init; }
    public DateTime? HandoffPendingSinceUtc { get; init; }
    public bool WasPositioned { get; init; }
    public bool MainReached { get; init; }
    public bool PositionConfirmedAtArrival { get; init; }
    public bool HandoffRequested { get; init; }
    public bool HandedOff { get; init; }
    public bool Invalidated { get; init; }
    public bool PhysicallyReleased { get; init; }
    // 同一轮启动前/入世失败的自动重试次数。超过上限才隔离该区域。
    public int AutomaticRetryCount { get; init; }
    public DateTime? RecoveryWaitStarted { get; init; }
    public DateTime? RecoveryDeadline { get; init; }
}

public sealed record ArtifactsGroupPurchaseRoundSnapshot(string RoundId, int Number, string MainUid,
    IReadOnlyList<ArtifactsGroupPurchasePositionSnapshot> Holders)
{
    // 旧台账缺少这个事实，恢复时仍要求独立退队确认。
    public bool MayHaveJoinedWorld { get; init; } = true;
    public bool HostStarted { get; init; }
    public DateTime? HostWaitStarted { get; init; }
    public DateTime? MissingHolderSince { get; init; }
    public bool Owns(string uid) => Holders.Any(h => h.Uid == uid && h.Phase != ArtifactsGroupPurchaseHolderPhase.Released);
}

/// <summary>团购在途小台账；保存原等待起点、已确认结果及已请求动作，供同批重连/恢复使用。</summary>
public sealed record ArtifactsGroupPurchaseSnapshot
{
    public string BatchId { get; init; } = "";
    public bool Started => BatchId.Length > 0;
    public bool Ended { get; init; }
    // 新执行端支持核对原派工后，已受理的成员短暂丢失回执/执行环境不能导致整轮轮候作废。
    public bool RetainAcceptedWork { get; init; }
    public string ClosingReason { get; init; } = "";
    public ArtifactsGroupPurchaseWaitSettings Waits { get; init; } = new();
    public IReadOnlyList<ArtifactsGroupPurchaseMainSnapshot> Mains { get; init; } = [];
    // 同批已结清主号明确补跑时保留旧终态；Mains 始终是当前各主号的实际工作项。
    public IReadOnlyList<ArtifactsGroupPurchaseMainSnapshot> PreviousMains { get; init; } = [];
    public bool? LastRoundRunCompletionAction { get; init; }
    public IReadOnlyList<ArtifactsGroupPurchaseHolderSnapshot> Holders { get; init; } = [];
    public IReadOnlyList<string> PendingQueue { get; init; } = [];
    // 兼容旧台账；多轮时不能用第一轮判断某成员的占用。
    public ArtifactsGroupPurchaseRoundSnapshot? CurrentRound { get; init; }
    public IReadOnlyList<ArtifactsGroupPurchaseRoundSnapshot> ActiveRounds { get; init; } = [];
    public ArtifactsGroupPurchaseRoundSnapshot? OwnerOf(string uid) => ActiveRounds.FirstOrDefault(r => r.Owns(uid));
    public int RoundsStarted { get; init; }
    public string SelectedMainUid { get; init; } = "";
    public DateTime? MainOnlineWaitStarted { get; init; }
    // 对外显示最早的准备截止，候场缺员的独立起点不能与已预留轮次的 MissingHolderSince 混用。
    public DateTime? PendingHolderWaitStarted { get; init; }
    public DateTime? HolderPreparationWaitStarted { get; init; }
    public DateTime? HostPreparationWaitStarted { get; init; }
    public DateTime? FinalOnlineWaitStarted { get; init; }
    public DateTime? MainOnlineDeadline => MainOnlineWaitStarted?.AddSeconds(Waits.MainOnlineWaitSeconds);
    public DateTime? HolderPreparationDeadline => HolderPreparationWaitStarted?.AddSeconds(Waits.HolderPreparationWaitSeconds);
    public DateTime? HostPreparationDeadline => HostPreparationWaitStarted?.AddSeconds(Waits.HostPreparationWaitSeconds);
    public DateTime? FinalOnlineDeadline => FinalOnlineWaitStarted?.AddSeconds(Waits.FinalOnlineWaitSeconds);
}
