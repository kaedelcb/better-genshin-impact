using Round = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseRoundSnapshot;
using ActionKind = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseActionKind;
using EventKind = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseEvent;
using MainPhase = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseMainPhase;
using HolderPhase = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseHolderPhase;
using Outcome = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseOutcome;
using Wholesale = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseWholesale;

namespace BgiCoordinatorServer.Services;

/// <summary>
/// 一个控制房间的一批团购轮候。调用方沿用现有房间锁、成员/执行实例鉴权、上线意图及任务接管。
/// 时间和实际执行事实由调用方输入；本类不联网、不运行本地任务、不把命令入队当作成功。
/// </summary>
public sealed class ArtifactsGroupPurchaseState
{
    private readonly string[] _mainUids;
    private readonly string[] _holderUids;
    private readonly Dictionary<string, ArtifactsGroupPurchaseMainSnapshot> _mains;
    private readonly Dictionary<string, ArtifactsGroupPurchaseHolderSnapshot> _holders;
    private readonly List<string> _queue;
    private readonly List<ArtifactsGroupPurchaseMainSnapshot> _previousMains = [];
    private bool? _lastRoundRunCompletionAction;
    private ArtifactsGroupPurchaseWaitSettings _waits;
    private readonly Dictionary<string, Round> _rounds = new(StringComparer.Ordinal);
    private int _roundsStarted;
    private string _selectedMainUid = "";
    private DateTime? _mainWaitStarted;
    private DateTime? _preparationWaitStarted;
    private DateTime? _finalWaitStarted;
    private string _closingReason = "";
    private bool _availabilityKnown = true;

    public string BatchId { get; private set; } = "";
    public bool Started => BatchId.Length > 0;
    public bool IsTerminal { get; private set; }
    // 只对当前连续的离线等待有效。重启后先核对执行端，再发新的确认号。
    internal string? FinalWaitConfirmationId { get; private set; }
    // 投影完每轮最后的交接事实后即移除；同一次推进可能释放多组。
    internal readonly Dictionary<string, Round> ReleasedRounds = new(StringComparer.Ordinal);

    public ArtifactsGroupPurchaseState(IEnumerable<string> orderedRoomUids, IEnumerable<string> mainUids,
        IEnumerable<string> holderUids, ArtifactsGroupPurchaseWaitSettings? waits = null)
    {
        var ordered = orderedRoomUids.Where(uid => !string.IsNullOrWhiteSpace(uid)).Distinct(StringComparer.Ordinal).ToArray();
        var mains = mainUids.ToArray();
        var holders = holderUids.ToArray();
        _mainUids = ordered.Intersect(mains, StringComparer.Ordinal).ToArray();
        _holderUids = ordered.Intersect(holders, StringComparer.Ordinal).ToArray();
        if (_mainUids.Length < 1 || _holderUids.Length < 3
            || _mainUids.Length != mains.Length || _holderUids.Length != holders.Length || _mainUids.Intersect(_holderUids).Any())
            throw new ArgumentException("团购至少需要一个主号和三个占位小号，且必须是房间内不同的成员");
        _mains = _mainUids.ToDictionary(uid => uid, uid => new ArtifactsGroupPurchaseMainSnapshot(uid), StringComparer.Ordinal);
        _holders = _holderUids.ToDictionary(uid => uid, uid => new ArtifactsGroupPurchaseHolderSnapshot(uid), StringComparer.Ordinal);
        _queue = _mainUids.ToList();
        _waits = waits ?? new();
        ValidateWaits(_waits);
    }

    private static void ValidateWaits(ArtifactsGroupPurchaseWaitSettings waits)
    {
        if (waits.MainOnlineWaitSeconds < 0 || waits.FinalOnlineWaitSeconds < 0
            || waits.HolderPreparationWaitSeconds < 0 || waits.GatheringRecoveryWaitSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(waits), "团购等待时间不能为负数");
    }

    public ArtifactsGroupPurchaseSnapshot Snapshot()
    {
        var active = _rounds.Values.OrderBy(r => r.Number).Select(r => r with
        {
            Holders = r.Holders.Select(h => h with
            {
                RecoveryDeadline = h.RecoveryWaitStarted?.AddSeconds(_waits.GatheringRecoveryWaitSeconds)
            }).ToArray()
        }).ToArray();
        return new()
        {
            BatchId = BatchId, Ended = IsTerminal, ClosingReason = _closingReason, Waits = _waits,
            Mains = _mainUids.Select(uid => _mains[uid]).ToArray(), PreviousMains = _previousMains.ToArray(),
            LastRoundRunCompletionAction = _lastRoundRunCompletionAction,
            Holders = _holderUids.Select(uid => _holders[uid]).ToArray(), PendingQueue = _queue.ToArray(),
            ActiveRounds = active, CurrentRound = active.FirstOrDefault(), RoundsStarted = _roundsStarted,
            SelectedMainUid = _selectedMainUid, MainOnlineWaitStarted = _mainWaitStarted,
            HolderPreparationWaitStarted = _preparationWaitStarted ?? active.Min(r => r.MissingHolderSince),
            HostPreparationWaitStarted = active.Min(r => r.HostWaitStarted), FinalOnlineWaitStarted = _finalWaitStarted
        };
    }

    /// <summary>
    /// 从本服务已保存的小台账恢复；重启前的联接可用性不作为新事实。
    /// 调用方先 SetAvailability 核对当前执行端，再按原 RoundId 核实/接续实际任务，不重发为新轮次。
    /// </summary>
    public static ArtifactsGroupPurchaseState Restore(ArtifactsGroupPurchaseSnapshot snapshot)
    {
        var mains = snapshot.Mains.Select(m => m.Uid).ToArray();
        var holders = snapshot.Holders.Select(h => h.Uid).ToArray();
        var state = new ArtifactsGroupPurchaseState(mains.Concat(holders), mains, holders, snapshot.Waits)
        {
            BatchId = snapshot.BatchId,
            IsTerminal = snapshot.Ended,
            _closingReason = snapshot.ClosingReason,
            _availabilityKnown = false,
            _roundsStarted = snapshot.RoundsStarted,
            _lastRoundRunCompletionAction = snapshot.LastRoundRunCompletionAction,
            _selectedMainUid = snapshot.SelectedMainUid,
            _mainWaitStarted = snapshot.MainOnlineWaitStarted,
            _preparationWaitStarted = snapshot.CurrentRound == null ? snapshot.HolderPreparationWaitStarted : null,
            _finalWaitStarted = snapshot.FinalOnlineWaitStarted
        };
        // 重启前可能已向小号发出集合状态而未能保存。恢复出的准备阶段不能证明游戏世界未被占用。
        foreach (var round in snapshot.ActiveRounds)
            state._rounds.Add(round.RoundId, round with { MayHaveJoinedWorld = true });
        if (state._rounds.Count == 0 && snapshot.CurrentRound is { } legacy)
            state._rounds.Add(legacy.RoundId, legacy with
            {
                MayHaveJoinedWorld = true, HostWaitStarted = snapshot.HostPreparationWaitStarted,
                MissingHolderSince = snapshot.HolderPreparationWaitStarted
            });
        foreach (var main in snapshot.Mains) state._mains[main.Uid] = main with { Available = false };
        foreach (var holder in snapshot.Holders) state._holders[holder.Uid] = holder with { Available = false };
        state._queue.Clear();
        state._queue.AddRange(snapshot.PendingQueue);
        state._previousMains.AddRange(snapshot.PreviousMains);
        return state;
    }

    private bool MainReady(string uid) => _mains[uid].Registered && _mains[uid].Available;
    private bool HolderReady(string uid) => _holders[uid].Registered && _holders[uid].Available && !_holders[uid].Withdrawn;
    private Round? OwnerOf(string uid) => _rounds.Values.FirstOrDefault(r => r.Owns(uid));
    private string[] FreeGroup() => _holderUids.Where(uid => HolderReady(uid) && OwnerOf(uid) == null).Take(3).ToArray();
    private static bool Due(DateTime? started, int seconds, DateTime now) => started is DateTime since && now >= since.AddSeconds(seconds);
    private void PutMain(ArtifactsGroupPurchaseMainSnapshot main) => _mains[main.Uid] = main;
    private void PutHolder(ArtifactsGroupPurchaseHolderSnapshot holder) => _holders[holder.Uid] = holder;
    private void PutPosition(Round round, ArtifactsGroupPurchasePositionSnapshot position)
    {
        var latest = _rounds[round.RoundId];
        _rounds[round.RoundId] = latest with
        {
            Holders = latest.Holders.Select(h => h.Uid == position.Uid ? position : h).ToArray()
        };
    }

    internal bool AwaitingRegistrationAfterReset(string uid) => _mains.GetValueOrDefault(uid) is
        { Participating: false, Reason: "manual_reset" };

    internal bool RequiresFreshOnlineAfterCancel(string uid) => _mains.GetValueOrDefault(uid) is
        { Phase: MainPhase.Settled, Outcome: Outcome.Cancelled };

    internal bool IsEndingCancelledRound(string uid) => _mains.GetValueOrDefault(uid) is
        { Phase: MainPhase.Ending, RequestedEndOutcome: Outcome.Cancelled };

    // 快捷指定已报名主号只调整轮候和选项，仍沿用本次正式报名的代次。
    internal bool RejoinedAfterReset(string uid) => _mains.GetValueOrDefault(uid) is { Participating: true, Registered: true }
        && _previousMains.Any(m => m.Uid == uid && m.RoundNumber == 0 && m.Outcome == Outcome.Cancelled);

    internal bool ResetReleasePending(string uid) => _mains.GetValueOrDefault(uid)?.ResetAfterRelease == true
        || OwnerOf(uid)?.Holders.Any(h => h.Uid == uid && !h.PhysicallyReleased) == true;

    // 重置后的小号可以重新待命。即使跨过未开轮的批次，也要实际重新派工才能恢复个人收尾。
    internal void CarryOverHolderResets(ArtifactsGroupPurchaseState previous)
    {
        foreach (var uid in _holderUids)
            if (previous._holders.GetValueOrDefault(uid)?.AwaitingDispatchAfterReset == true)
                PutHolder(_holders[uid] with { AwaitingDispatchAfterReset = true });
    }

    // 先撤销这次所有目标，再推进余下成员。已派工的主号保留原轮身份，等待作业退出及小号释放。
    internal IReadOnlyList<ArtifactsGroupPurchaseAction> ResetMembers(IEnumerable<string> targets, DateTime now)
    {
        FinalWaitConfirmationId = null;
        var actions = new List<ArtifactsGroupPurchaseAction>();
        foreach (var uid in targets)
        {
            if (_mains.TryGetValue(uid, out var main))
            {
                if (main.Phase is not (MainPhase.Waiting or MainPhase.Settled)
                    || _rounds.ContainsKey(main.RoundId))
                {
                    PutMain(main with { ResetAfterRelease = true, RetryAfterRelease = null });
                    RequestMainEnd(uid, Outcome.Cancelled, "manual_stop", actions);
                }
                else
                    ClearMainAfterReset(main with { RetryAfterRelease = null }, actions);
            }
            else if (_holders.ContainsKey(uid))
            {
                WithdrawMember(uid, actions);
                PutHolder(_holders[uid] with { CompletionActionRequested = false, AwaitingDispatchAfterReset = true });
            }
        }
        Advance(now, actions);
        return actions;
    }

    private void ClearMainAfterReset(ArtifactsGroupPurchaseMainSnapshot main, List<ArtifactsGroupPurchaseAction> actions)
    {
        var uid = main.Uid;
        if (_selectedMainUid == uid) _preparationWaitStarted = null;
        if (main.Phase == MainPhase.Waiting && main.Participating && (main.Registered || main.Manual))
        {
            SettleMain(uid, Outcome.Cancelled, "manual_stop", false, actions);
            main = _mains[uid];
        }
        if (main.Participating && main.Phase == MainPhase.Settled)
            _previousMains.Add(main with { ResetAfterRelease = false, RetryAfterRelease = null });
        _queue.Remove(uid);
        if (_selectedMainUid == uid) ClearSelection();
        PutMain(new(uid) { Participating = false, Available = main.Available, Reason = "manual_reset" });
        // 用户在原轮收尾期间明确重新选中主号，保留其新操作。
        if (main.RetryAfterRelease is { } retry) QueueManualMain(uid, retry, actions);
    }

    /// <summary>
    /// 正式上线意图；小号报名不建批次，主号（包括 B）首次报名才建批。
    /// available 为当前可联系的执行端，不要求本地执行槽空闲（接管使用现有机制）。
    /// 小号人工下线后只接受最新明确人工上线，不由迟到自动报名复活；已结清主号不重复派工。
    /// </summary>
    public IReadOnlyList<ArtifactsGroupPurchaseAction> Register(string uid, Wholesale wholesale, DateTime now,
        bool available = true, bool explicitUserRequest = false)
    {
        var actions = new List<ArtifactsGroupPurchaseAction>();
        if (!_mains.ContainsKey(uid) && !_holders.ContainsKey(uid)) return actions;
        if (!explicitUserRequest) Expire(now, actions);
        var restartingCancelledMain = explicitUserRequest && RequiresFreshOnlineAfterCancel(uid);
        if (IsTerminal || _closingReason.Length > 0 && !restartingCancelledMain) return actions;
        if (explicitUserRequest) FinalWaitConfirmationId = null;
        if (restartingCancelledMain)
        {
            var cancelled = _mains[uid];
            // 上线可以供人工补跑使用，但同步回报不能覆盖已明确选择的收尾选项。
            if (cancelled.RetryAfterRelease is { OnlineAfterCancel: null }) return actions;
            _closingReason = "";
            var retry = new ArtifactsGroupPurchaseRetry(false, false, wholesale);
            PutMain(cancelled with { RetryAfterRelease = retry, Available = available });
            Advance(now, actions);
            return actions;
        }
        if (_mains.TryGetValue(uid, out var main))
        {
            if (!main.Participating)
            {
                if (!explicitUserRequest || !AwaitingRegistrationAfterReset(uid)) return actions;
                // 重新上线按普通报名追加，保留其他成员和手工优先队列的顺序，沿用批发 B 判定。
                main = new(uid);
                _queue.Add(uid);
            }
            if (main.Phase != MainPhase.Waiting)
            {
                Advance(now, actions);
                return actions;
            }
            if (!Started)
            {
                StartBatch(actions);
            }
            // 派工前接受重新核实的当天结果；未知也正常参加，不因核对增加等待。
            PutMain(main with { Registered = true, Available = available, Wholesale = wholesale });
            if (!main.Manual && wholesale == Wholesale.B)
                SettleMain(uid, Outcome.SkippedWholesaleB, "wholesale_extra_b", true, actions);
            else if (wholesale == Wholesale.Unknown && (!main.Registered || main.Wholesale != Wholesale.Unknown))
                actions.Add(new(ActionKind.Log, BatchId, Uid: uid, MainUid: uid, Reason: "wholesale_unknown_join"));
        }
        else
        {
            var holder = _holders[uid];
            if (holder.Withdrawn && !explicitUserRequest)
            {
                Advance(now, actions);
                return actions;
            }
            PutHolder(holder with { Registered = true, Available = available, Withdrawn = false });
        }
        Advance(now, actions);
        return actions;
    }

    private void StartBatch(List<ArtifactsGroupPurchaseAction> actions)
    {
        BatchId = Guid.NewGuid().ToString("N");
        actions.Add(new(ActionKind.BatchStarted, BatchId));
    }

    /// <summary>人工明确选中的主号加入同一轮候；维持真实占位和每个已受理主号的独立收尾。
    /// ManualOnline 只通知执行端建立/沿用自己的意图，不在此处伪造上线登记。</summary>
    public IReadOnlyList<ArtifactsGroupPurchaseAction> RequestManual(IEnumerable<string> mainUids,
        bool runWaitingTask, bool runCompletionAction, DateTime now, IEnumerable<string>? availableUids = null)
    {
        var actions = new List<ArtifactsGroupPurchaseAction>();
        if (IsTerminal) return actions;
        var requested = mainUids.ToHashSet(StringComparer.Ordinal);
        if (availableUids != null) ApplyAvailability(availableUids);
        foreach (var round in _rounds.Values.Where(r => requested.Contains(r.MainUid)).ToArray())
        {
            var current = _mains[round.MainUid];
            if (current.Phase == MainPhase.Preparing)
            {
                PutMain(current with { Manual = true, RunWaitingTask = runWaitingTask, RunCompletionAction = runCompletionAction });
                if (round.Number == _roundsStarted) _lastRoundRunCompletionAction = runCompletionAction;
                if (!round.HostStarted) _rounds[round.RoundId] = round with { HostWaitStarted = now };
                actions.Add(new(ActionKind.PrioritizeRound, BatchId, round.RoundId, current.Uid, current.Uid));
            }
            else if (current.Phase == MainPhase.Ending
                || current.Phase == MainPhase.Settled && (current.Outcome != Outcome.Succeeded || current.ResetAfterRelease))
            {
                PutMain(current with { RetryAfterRelease = new(runWaitingTask, runCompletionAction) });
                _closingReason = "";
                actions.Add(new(ActionKind.RetryQueued, BatchId, round.RoundId, current.Uid, current.Uid,
                    Reason: "等待原轮占位释放"));
            }
        }
        var targets = _mainUids.Where(uid => requested.Contains(uid) && !_rounds.ContainsKey(_mains[uid].RoundId)
            && _mains[uid].Phase is MainPhase.Waiting or MainPhase.Settled).ToArray();
        foreach (var uid in requested.Where(uid => !_rounds.ContainsKey(_mains.GetValueOrDefault(uid)?.RoundId ?? "")
            && _mains.GetValueOrDefault(uid) is { Phase: MainPhase.Ending, ResetAfterRelease: true }))
        {
            var ending = _mains[uid];
            PutMain(ending with { RetryAfterRelease = new(runWaitingTask, runCompletionAction) });
            _closingReason = "";
            actions.Add(new(ActionKind.RetryQueued, BatchId, ending.RoundId, uid, uid, Reason: "等待原轮作业退出"));
        }
        if (targets.Length == 0) return actions;
        if (!Started)
        {
            _queue.Clear();
            foreach (var uid in _mainUids) PutMain(_mains[uid] with { Participating = false });
            StartBatch(actions);
        }
        foreach (var uid in targets)
            QueueManualMain(uid, new(runWaitingTask, runCompletionAction), actions);
        _closingReason = "";
        ClearFinalWait();
        if (_selectedMainUid != _queue.FirstOrDefault(uid => !_mains[uid].Deferred || MainReady(uid)))
        {
            ClearSelection();
            _preparationWaitStarted = null;
        }
        Advance(now, actions);
        return actions;
    }

    private void QueueManualMain(string uid, ArtifactsGroupPurchaseRetry options, List<ArtifactsGroupPurchaseAction> actions)
    {
        var main = _mains[uid];
        if (main.Phase == MainPhase.Settled || AwaitingRegistrationAfterReset(uid))
        {
            if (main.Participating) _previousMains.Add(main with { RetryAfterRelease = null });
            main = new(uid) { Available = main.Available };
        }
        if (!_queue.Contains(uid) || !main.Manual)
        {
            _queue.Remove(uid);
            var index = _queue.FindIndex(next => !_mains[next].Manual);
            _queue.Insert(index < 0 ? _queue.Count : index, uid);
        }
        PutMain(main with { Participating = true, Manual = true, Deferred = false,
            RunWaitingTask = options.RunWaitingTask, RunCompletionAction = options.RunCompletionAction });
        actions.Add(new(ActionKind.ManualOnline, BatchId, Uid: uid, MainUid: uid));
    }

    /// <summary>连接短暂变化保留上线意图，绝不据此推断已到位成员实际退出游戏世界。</summary>
    public IReadOnlyList<ArtifactsGroupPurchaseAction> SetAvailable(string uid, bool available, DateTime now)
    {
        var actions = new List<ArtifactsGroupPurchaseAction>();
        Expire(now, actions);
        if (IsTerminal) return actions;
        if (_mains.TryGetValue(uid, out var main)) PutMain(main with { Available = available });
        else if (_holders.TryGetValue(uid, out var holder)) PutHolder(holder with { Available = available });
        Advance(now, actions);
        return actions;
    }

    /// <summary>整房当前可联系执行端一次更新，避免用半份在线快照派工；按已确认观察的时序传入 now。</summary>
    public IReadOnlyList<ArtifactsGroupPurchaseAction> SetAvailability(IEnumerable<string> availableUids, DateTime now)
    {
        var actions = new List<ArtifactsGroupPurchaseAction>();
        Expire(now, actions);
        if (IsTerminal) return actions;
        ApplyAvailability(availableUids);
        Advance(now, actions);
        return actions;
    }

    private void ApplyAvailability(IEnumerable<string> availableUids)
    {
        var available = availableUids.ToHashSet(StringComparer.Ordinal);
        _availabilityKnown = true;
        foreach (var uid in _mainUids) PutMain(_mains[uid] with { Available = available.Contains(uid) });
        foreach (var uid in _holderUids) PutHolder(_holders[uid] with { Available = available.Contains(uid) });
    }

    public IReadOnlyList<ArtifactsGroupPurchaseAction> Tick(DateTime now)
    {
        var actions = new List<ArtifactsGroupPurchaseAction>();
        Advance(now, actions);
        return actions;
    }

    // 编辑房间共享时长时保留当前等待起点，刷新/重连本身从不重置计时。
    public IReadOnlyList<ArtifactsGroupPurchaseAction> UpdateWaitSettings(ArtifactsGroupPurchaseWaitSettings waits, DateTime now)
    {
        ValidateWaits(waits);
        if (_waits != waits) FinalWaitConfirmationId = null;
        _waits = waits;
        return Tick(now);
    }

    /// <summary>最新人工调整优先；仅改尚未派工的主号顺序，不重跑已结清主号或抢占未释放小号。</summary>
    public IReadOnlyList<ArtifactsGroupPurchaseAction> PrioritizeMain(string uid, DateTime now)
    {
        if (_queue.Remove(uid))
        {
            _queue.Insert(0, uid);
            ClearSelection();
        }
        return Tick(now);
    }

    // 只有主号本机确认已受理配置组，才停止等待派工的计时。集结仍等实际 HostReady。
    internal void ConfirmHostStarted(string roundId, string uid)
    {
        if (!_rounds.TryGetValue(roundId, out var round) || round.MainUid != uid
            || _mains[uid].Phase != MainPhase.Preparing) return;
        _rounds[roundId] = round with { HostStarted = true, MissingHolderSince = null, HostWaitStarted = null };
    }

    /// <summary>
    /// roundId 是每个实际轮次的独立身份；同轮恢复后的回报仍须由调用方核对真实当前作业，不能复用已退出旧作业的回执。
    /// HolderReleased 必须证实退队、该轮本机执行占用均已释放；HolderExitedWorld 是实际游戏离世，而非助手通信断开。
    /// HostReachedRegion 和 RegionHandoffComplete 由主号在真实到点、完成必要交接后报告；seat 为实际确定的区域映射。
    /// HostCancelled 表示人工取消的实际组终态；EndRound 的业务结清应报 HostFailed/HostPartial（而非人工取消）。
    /// </summary>
    public IReadOnlyList<ArtifactsGroupPurchaseAction> ApplyRoundEvent(string roundId, string uid, EventKind kind,
        DateTime now, string holderUid = "", int seat = 0, string reason = "")
    {
        var actions = new List<ArtifactsGroupPurchaseAction>();
        if (IsTerminal || roundId.Length == 0) return actions;
        var matchingMain = _mains.TryGetValue(uid, out var known) && known.RoundId == roundId && known.Phase != MainPhase.Settled;
        if (!matchingMain && _rounds.GetValueOrDefault(roundId)?.Owns(uid) != true) return actions;
        if (kind == EventKind.HostReady) ConfirmHostStarted(roundId, uid);
        if (kind != EventKind.HostCancelled) Expire(now, actions);
        if (IsTerminal) return actions;
        if (_mains.TryGetValue(uid, out var main) && main.RoundId == roundId && main.Phase != MainPhase.Settled)
        {
            // 前轮独立收尾/取消的终态仍属原主号，不能误写当前占位组。
            switch (kind)
            {
                case EventKind.HostSucceeded:
                case EventKind.HostPartial:
                case EventKind.HostFailed:
                case EventKind.HostCancelled:
                    FinishMain(main, kind switch
                    {
                        EventKind.HostSucceeded => Outcome.Succeeded,
                        EventKind.HostPartial => Outcome.Partial,
                        EventKind.HostFailed => Outcome.Failed,
                        _ => Outcome.Cancelled
                    }, reason, actions);
                    break;
                case EventKind.HostRecovering:
                    if (main.Phase != MainPhase.Ending)
                        actions.Add(new(ActionKind.Log, BatchId, roundId, uid, uid, Reason: reason));
                    break;
                default:
                    if (_rounds.TryGetValue(roundId, out var current)) ApplyHostEvent(current, main, kind, holderUid, seat, reason, actions);
                    break;
            }
        }
        else if (_rounds.TryGetValue(roundId, out var round) && round.Owns(uid) && _holders.TryGetValue(uid, out var holder))
        {
            var position = round.Holders.Single(h => h.Uid == uid);
            ApplyHolderEvent(round, holder, position, kind, seat, reason, now, actions);
        }
        Advance(now, actions);
        return actions;
    }

    public IReadOnlyList<ArtifactsGroupPurchaseAction> StopMember(string uid, DateTime now) => StopMembers([uid], now);

    internal IReadOnlyList<ArtifactsGroupPurchaseAction> StopMembers(IEnumerable<string> targets, DateTime now)
    {
        var actions = new List<ArtifactsGroupPurchaseAction>();
        if (IsTerminal) return actions;
        FinalWaitConfirmationId = null;
        foreach (var uid in targets) WithdrawMember(uid, actions);
        Advance(now, actions);
        return actions;
    }

    private void WithdrawMember(string uid, List<ArtifactsGroupPurchaseAction> actions)
    {
        // 不先运行超时/自动派工；先撤销用户明确停止的意图。
        if (_mains.TryGetValue(uid, out var main))
        {
            if (!Started || !main.Participating) return;
            if (main.RetryAfterRelease != null) PutMain(main with { RetryAfterRelease = null });
            if (main.Phase == MainPhase.Waiting) SettleMain(uid, Outcome.Cancelled, "manual_stop", false, actions);
            else if (main.Phase != MainPhase.Settled) RequestMainEnd(uid, Outcome.Cancelled, "manual_stop", actions);
        }
        else if (_holders.TryGetValue(uid, out var holder))
        {
            if (!holder.Withdrawn || holder.Registered) PutHolder(holder with { Registered = false, Withdrawn = true });
            if (OwnerOf(uid) is { } round && round.Holders.Single(h => h.Uid == uid) is { PhysicallyReleased: false } position)
            {
                if (!holder.Withdrawn) EmitRound(round, ActionKind.StopHolder, actions, uid, position, "manual_stop");
                if (position.Phase != HolderPhase.Releasing)
                    PutPosition(round, position with { Phase = HolderPhase.Recovering });
            }
        }
    }

    public IReadOnlyList<ArtifactsGroupPurchaseAction> Stop(DateTime now)
    {
        var actions = new List<ArtifactsGroupPurchaseAction>();
        if (IsTerminal) return actions;
        _closingReason = "manual_stop";
        ClearWaits();
        foreach (var uid in _mainUids)
        {
            var main = _mains[uid];
            if (!main.Participating) continue;
            if (main.RetryAfterRelease != null) PutMain(main with { RetryAfterRelease = null });
            if (main.Phase == MainPhase.Waiting) SettleMain(uid, Outcome.Cancelled, _closingReason, false, actions);
            else if (main.Phase != MainPhase.Settled) RequestMainEnd(uid, Outcome.Cancelled, _closingReason, actions);
        }
        foreach (var uid in _holderUids) PutHolder(_holders[uid] with { Registered = false, Withdrawn = true });
        if (!Started) IsTerminal = true;
        Advance(now, actions);
        return actions;
    }

    private void ApplyHostEvent(Round round, ArtifactsGroupPurchaseMainSnapshot main, EventKind kind, string holderUid,
        int seat, string reason, List<ArtifactsGroupPurchaseAction> actions)
    {
        if (main.Phase == MainPhase.Ending) return;
        if (kind == EventKind.HostReady && main.Phase == MainPhase.Preparing)
        {
            PutMain(main with { Phase = MainPhase.Gathering });
            _rounds[round.RoundId] = round with { MayHaveJoinedWorld = true };
            foreach (var position in round.Holders.ToArray())
                if (position.Phase == HolderPhase.Reserved) PutPosition(round, position with { Phase = HolderPhase.Gathering });
            EmitRound(round, ActionKind.BeginGathering, actions);
            return;
        }
        if (main.Phase is not (MainPhase.Gathering or MainPhase.Collecting)) return;
        if (main.Phase != MainPhase.Collecting && kind is (EventKind.HostReachedRegion or EventKind.RegionHandoffComplete)) return;
        var target = round.Holders.FirstOrDefault(h => holderUid.Length > 0 ? h.Uid == holderUid : seat != 0 && h.Seat == seat);
        if (target is null || target.HandedOff || target.Invalidated || target.Phase is HolderPhase.Releasing or HolderPhase.Released) return;
        switch (kind)
        {
            case EventKind.HostReachedRegion:
                PutPosition(round, target with { MainReached = true });
                break;
            case EventKind.RegionHandoffComplete:
                // 主号报告的是实际完成原必要驻留交接，包含到点事实；非单纯开始/到点回报。
                target = target with { MainReached = true, HandedOff = true };
                PutPosition(round, target);
                BeginRelease(round, target, "region_handoff_complete", actions);
                break;
            case EventKind.RegionInvalid:
                InvalidateRegion(round, target, reason.Length > 0 ? reason : "region_invalid", actions);
                break;
        }
    }

    private void ApplyHolderEvent(Round round, ArtifactsGroupPurchaseHolderSnapshot holder, ArtifactsGroupPurchasePositionSnapshot position,
        EventKind kind, int seat, string reason, DateTime now, List<ArtifactsGroupPurchaseAction> actions)
    {
        if (position.Phase == HolderPhase.Released) return;
        if (kind == EventKind.HolderReleased)
        {
            position = position with { PhysicallyReleased = true };
            PutPosition(round, position);
            if (position.Phase == HolderPhase.Releasing)
            {
                PutPosition(round, position with { Phase = HolderPhase.Released });
                return;
            }
            // 提前异常退出+本机任务已退出也是事实，但是未结清所需区域不能因此交棒。
            HandleWorldExit(round, position, now, actions);
            return;
        }
        if (position.Phase == HolderPhase.Releasing) return;
        var main = _mains[round.MainUid];
        if (main.Phase is MainPhase.Ending or MainPhase.Settled) return;
        switch (kind)
        {
            case EventKind.HolderPositioned:
                if (holder.Withdrawn || main.Phase is not (MainPhase.Gathering or MainPhase.Collecting)) return;
                var regionSeat = seat == 0 ? position.Seat : seat;
                if (regionSeat is < 2 or > 4 || position.Seat != 0 && position.Seat != regionSeat
                    || round.Holders.Any(h => h.Uid != holder.Uid && h.Seat == regionSeat)) return;
                PutPosition(round, position with
                {
                    Seat = regionSeat,
                    Phase = HolderPhase.Positioned,
                    WasPositioned = true,
                    PhysicallyReleased = false,
                    RecoveryWaitStarted = null
                });
                break;
            case EventKind.HolderPositioning:
                if (!holder.Withdrawn && position.WasPositioned && (seat == 0 || seat == position.Seat))
                    PutPosition(round, position with { Phase = HolderPhase.Positioning });
                break;
            case EventKind.HolderRecovering:
                // 原作业终态或复位途中界面不可读都不能撤销已确认失位，直到重新到位或实际退队。
                if (!holder.Withdrawn && position.Phase != HolderPhase.Positioning)
                    PutPosition(round, position with
                    {
                        Phase = HolderPhase.Recovering,
                        RecoveryWaitStarted = !position.WasPositioned && main.Phase == MainPhase.Gathering
                            ? position.RecoveryWaitStarted ?? now : position.RecoveryWaitStarted
                    });
                if (reason.Length > 0) EmitRound(round, ActionKind.Log, actions, holder.Uid, position, reason);
                break;
            case EventKind.HolderExitedWorld:
                HandleWorldExit(round, position, now, actions);
                break;
        }
    }

    private void HandleWorldExit(Round round, ArtifactsGroupPurchasePositionSnapshot position, DateTime now,
        List<ArtifactsGroupPurchaseAction> actions)
    {
        if (position.WasPositioned && !position.MainReached && !position.HandedOff && !position.Invalidated)
        {
            InvalidateRegion(round, position, "holder_left_before_main_arrived", actions);
            return;
        }
        var start = position.RecoveryWaitStarted;
        if (!position.WasPositioned && _mains[round.MainUid].Phase == MainPhase.Gathering) start ??= now;
        PutPosition(round, position with { Phase = HolderPhase.Recovering, RecoveryWaitStarted = start });
    }

    private void InvalidateRegion(Round round, ArtifactsGroupPurchasePositionSnapshot position, string reason, List<ArtifactsGroupPurchaseAction> actions)
    {
        if (position.Invalidated || position.HandedOff) return;
        var main = _mains[round.MainUid];
        PutMain(main with { InvalidHolderUids = [.. main.InvalidHolderUids, position.Uid] });
        position = position with { Invalidated = true };
        PutPosition(round, position);
        EmitRound(round, ActionKind.SkipRegion, actions, main.Uid, position, reason);
        BeginRelease(round, position, reason, actions);
    }

    private void BeginRelease(Round round, ArtifactsGroupPurchasePositionSnapshot position, string reason, List<ArtifactsGroupPurchaseAction> actions)
    {
        if (position.Phase is HolderPhase.Releasing or HolderPhase.Released) return;
        PutPosition(round, position with
        {
            Phase = position.PhysicallyReleased ? HolderPhase.Released : HolderPhase.Releasing,
            RecoveryWaitStarted = null
        });
        if (!position.PhysicallyReleased) EmitRound(round, ActionKind.ReleaseHolder, actions, position.Uid, position, reason);
    }

    private void RequestMainEnd(string uid, Outcome result, string reason, List<ArtifactsGroupPurchaseAction> actions)
    {
        var main = _mains[uid];
        if (main.Phase == MainPhase.Settled || main.RequestedEndOutcome == Outcome.Cancelled || main.RequestedEndOutcome == result) return;
        PutMain(main with { Phase = MainPhase.Ending, RequestedEndOutcome = result, Reason = reason });
        actions.Add(new(result == Outcome.Cancelled ? ActionKind.StopMain : ActionKind.EndRound,
            BatchId, main.RoundId, uid, uid, Reason: reason, Outcome: result));
        if (_rounds.TryGetValue(main.RoundId, out var round))
            foreach (var position in round.Holders.ToArray()) BeginRelease(round, position, reason, actions);
    }

    private void FinishMain(ArtifactsGroupPurchaseMainSnapshot main, Outcome result, string reason,
        List<ArtifactsGroupPurchaseAction> actions)
    {
        // 人工取消优先于任何迟到的成功/业务结清回报。
        if (main.RequestedEndOutcome == Outcome.Cancelled || result == Outcome.Cancelled)
        {
            result = Outcome.Cancelled;
            reason = main.RequestedEndOutcome == Outcome.Cancelled ? main.Reason : reason;
        }
        else if (main.RequestedEndOutcome != Outcome.None)
        {
            result = main.RequestedEndOutcome;
            reason = main.Reason;
        }
        else if (result == Outcome.Succeeded && main.InvalidHolderUids.Count > 0)
        {
            result = Outcome.Partial;
            reason = "region_invalid";
        }
        if (_rounds.TryGetValue(main.RoundId, out var round))
            foreach (var position in round.Holders.ToArray()) BeginRelease(round, position, reason.Length > 0 ? reason : "main_settled", actions);
        SettleMain(main.Uid, result, reason, result != Outcome.Cancelled, actions);
    }

    private void SettleMain(string uid, Outcome result, string reason, bool completion, List<ArtifactsGroupPurchaseAction> actions)
    {
        var main = _mains[uid];
        if (main.Phase == MainPhase.Settled || !main.Participating) return;
        PutMain(main with { Phase = MainPhase.Settled, Outcome = result, Reason = reason, CompletionActionRequested = completion });
        _queue.Remove(uid);
        if (_selectedMainUid == uid) ClearSelection();
        // 尚未开过实际轮次时按已结清的计划项处理异常收尾；有实际轮次后以最后派工的轮次为准。
        if (_roundsStarted == 0) _lastRoundRunCompletionAction = main.Manual ? main.RunCompletionAction : null;
        if (completion) actions.Add(new(ActionKind.CompletionAction, BatchId, main.RoundId, uid, uid, Reason: reason, Outcome: result)
        { RunCompletionAction = main.Manual ? main.RunCompletionAction : null });
    }

    private void MarkHolderDispatched(string uid)
    {
        var holder = _holders[uid];
        PutHolder(holder with { AwaitingDispatchAfterReset = false, Dispatched = true });
    }

    private void EmitRound(Round round, ActionKind kind, List<ArtifactsGroupPurchaseAction> actions, string uid = "",
        ArtifactsGroupPurchasePositionSnapshot? position = null, string reason = "")
    {
        actions.Add(new(kind, BatchId, round.RoundId, uid, round.MainUid,
            position?.Uid ?? "", position?.Seat ?? 0, reason)
        {
            HolderUids = kind is ActionKind.StartRound or ActionKind.BeginGathering or ActionKind.BeginCollecting ? round.Holders.Select(h => h.Uid).ToArray() : []
        });
    }

    private void StartRound(string uid, string[] group, DateTime now, List<ArtifactsGroupPurchaseAction> actions)
    {
        var main = _mains[uid];
        var number = ++_roundsStarted;
        _lastRoundRunCompletionAction = main.Manual ? main.RunCompletionAction : null;
        var roundId = $"{BatchId}:{number}";
        var round = new Round(roundId, number, uid, group.Select(h => new ArtifactsGroupPurchasePositionSnapshot(h)).ToArray())
            { MayHaveJoinedWorld = false, HostWaitStarted = now };
        _rounds.Add(roundId, round);
        PutMain(main with { Phase = MainPhase.Preparing, RoundId = roundId, RoundNumber = number });
        _queue.Remove(uid);
        ClearWaits();
        foreach (var holderUid in group) MarkHolderDispatched(holderUid);
        EmitRound(round, ActionKind.StartRound, actions);
    }

    private void ClearSelection()
    {
        _selectedMainUid = "";
        _mainWaitStarted = null;
    }

    private void ClearFinalWait()
    {
        _finalWaitStarted = null;
        FinalWaitConfirmationId = null;
    }

    private void ClearWaits()
    {
        ClearSelection();
        _preparationWaitStarted = null;
        ClearFinalWait();
    }

    private void Defer(string uid, List<ArtifactsGroupPurchaseAction> actions)
    {
        PutMain(_mains[uid] with { Deferred = true });
        _queue.Remove(uid);
        _queue.Add(uid);
        ClearSelection();
        actions.Add(new(ActionKind.Log, BatchId, Uid: uid, MainUid: uid, Reason: "main_online_wait_deferred"));
    }

    private void CloseForMissingHolders(List<ArtifactsGroupPurchaseAction> actions)
    {
        _closingReason = "holders_preparation_timeout";
        ClearWaits();
        // 已经独立收尾的主号不属于准备缺小号的剩余批次，不中止它们。
        foreach (var uid in _queue.ToArray())
            SettleMain(uid, Outcome.NotExecuted, _closingReason, _mains[uid].Registered, actions);
        FinishBatch(actions);
    }

    private bool OnlyDeferredOfflineMainsRemain => _availabilityKnown && _rounds.Count == 0 && _queue.Count > 0
        && _queue.All(uid => _mains[uid] is { Participating: true, Phase: MainPhase.Waiting, Deferred: true, Available: false })
        && _mains.Values.All(m => !m.ResetAfterRelease && m.RetryAfterRelease == null
            && (!m.Participating || m.Phase == MainPhase.Settled || _queue.Contains(m.Uid)));

    internal IReadOnlyList<ArtifactsGroupPurchaseAction> EndFinalWait(string? confirmationId, DateTime now)
    {
        if (confirmationId == null || confirmationId != FinalWaitConfirmationId || !Started || IsTerminal
            || _closingReason.Length != 0 || _finalWaitStarted == null || Due(_finalWaitStarted, _waits.FinalOnlineWaitSeconds, now)
            || !OnlyDeferredOfflineMainsRemain) return [];

        // 不走整房停止。只结清尚未派工的离线主号，已出轮的结果及小号收尾选项保持不变。
        var actions = new List<ArtifactsGroupPurchaseAction>();
        _closingReason = "人工结束本批离线等待";
        foreach (var uid in _queue.ToArray()) SettleMain(uid, Outcome.NotExecuted, _closingReason, false, actions);
        FinishBatch(actions);
        return actions;
    }

    private void FinishBatch(List<ArtifactsGroupPurchaseAction> actions)
    {
        if (IsTerminal || _rounds.Count != 0 || _mains.Values.Any(m => m.Participating && m.Phase != MainPhase.Settled)) return;
        IsTerminal = true;
        ClearWaits();
        if (_closingReason != "manual_stop")
            foreach (var uid in _holderUids)
            {
                var holder = _holders[uid];
                if (holder.Withdrawn || holder.AwaitingDispatchAfterReset || _holderUids.Length > 3 && !holder.Dispatched) continue;
                PutHolder(holder with { CompletionActionRequested = true });
                actions.Add(new(ActionKind.CompletionAction, BatchId, Uid: uid, Reason: _closingReason)
                { RunCompletionAction = _lastRoundRunCompletionAction });
            }
        actions.Add(new(ActionKind.BatchCompleted, BatchId, Reason: _closingReason));
    }

    // 对按时序输入的观察，原截止已经经过才收到的上线/到位消息不能复活已结清的旧等待。
    private void Expire(DateTime now, List<ArtifactsGroupPurchaseAction> actions)
    {
        if (!Started || IsTerminal || _closingReason.Length > 0 || !_availabilityKnown) return;
        foreach (var round in _rounds.Values.ToArray())
        {
            var main = _mains[round.MainUid];
            if (main.Phase == MainPhase.Preparing && !round.HostStarted)
            {
                var ready = round.Holders.All(h => HolderReady(h.Uid));
                if (!ready && Due(round.MissingHolderSince, _waits.HolderPreparationWaitSeconds, now))
                    RequestMainEnd(main.Uid, Outcome.NotExecuted, "holders_preparation_timeout", actions);
                else if (ready && Due(round.HostWaitStarted, _waits.HostPreparationWaitSeconds, now))
                    RequestMainEnd(main.Uid, Outcome.Failed, "host_preparation_timeout", actions);
            }
            else if (main.Phase == MainPhase.Gathering && round.Holders.Any(h => Due(h.RecoveryWaitStarted, _waits.GatheringRecoveryWaitSeconds, now)))
                RequestMainEnd(main.Uid, Outcome.Failed, "gathering_recovery_timeout", actions);
        }
        if (_rounds.Count != 0) return;
        if (Due(_finalWaitStarted, _waits.FinalOnlineWaitSeconds, now) && !_queue.Any(MainReady))
        {
            foreach (var uid in _queue.ToArray()) SettleMain(uid, Outcome.NotExecuted, "final_online_wait_timeout", false, actions);
            FinishBatch(actions);
        }
        else if (_selectedMainUid.Length > 0)
        {
            if (MainReady(_selectedMainUid) && FreeGroup().Length < 3 && Due(_preparationWaitStarted, _waits.HolderPreparationWaitSeconds, now))
                CloseForMissingHolders(actions);
            else if (!MainReady(_selectedMainUid) && Due(_mainWaitStarted, _waits.MainOnlineWaitSeconds, now))
                Defer(_selectedMainUid, actions);
        }
    }

    private void AdvanceRound(Round round, DateTime now, List<ArtifactsGroupPurchaseAction> actions)
    {
        var main = _mains[round.MainUid];
        if (main.Phase == MainPhase.Preparing && !round.HostStarted)
            _rounds[round.RoundId] = round with
            {
                HostWaitStarted = round.HostWaitStarted ?? now,
                MissingHolderSince = round.Holders.All(h => HolderReady(h.Uid)) ? null : round.MissingHolderSince ?? now
            };
        if (main.Phase is MainPhase.Preparing or MainPhase.Gathering or MainPhase.Collecting)
            foreach (var position in round.Holders.ToArray())
            {
                if (position.Phase is HolderPhase.Releasing or HolderPhase.Released) continue;
                var current = position;
                if (main.Phase == MainPhase.Gathering && !position.WasPositioned && !HolderReady(position.Uid))
                    current = current with { Phase = HolderPhase.Recovering, RecoveryWaitStarted = position.RecoveryWaitStarted ?? now };
                // 只有确认原占用已释放才允许重新接管同轮小号，连接丢失本身不重启配置组。
                if (main.Phase != MainPhase.Preparing && current.PhysicallyReleased && HolderReady(current.Uid))
                {
                    current = current with
                    {
                        PhysicallyReleased = false, Phase = HolderPhase.Recovering,
                        RecoveryWaitStarted = main.Phase == MainPhase.Gathering && !current.WasPositioned
                            ? current.RecoveryWaitStarted ?? now : current.RecoveryWaitStarted
                    };
                    MarkHolderDispatched(current.Uid);
                    EmitRound(round, ActionKind.RecoverHolder, actions, current.Uid, current, "holder_execution_released");
                }
                if (current != position) PutPosition(round, current);
            }
        round = _rounds[round.RoundId];
        main = _mains[round.MainUid];
        if (main.Phase == MainPhase.Gathering && round.Holders.All(h => h.Phase == HolderPhase.Positioned || h.Invalidated))
        {
            PutMain(main with { Phase = MainPhase.Collecting });
            EmitRound(round, ActionKind.BeginCollecting, actions);
        }
        if (round.Holders.All(h => h.Phase == HolderPhase.Released))
        {
            if (main.Phase is not (MainPhase.Ending or MainPhase.Settled)) PutMain(main with { Phase = MainPhase.Finishing });
            ReleasedRounds[round.RoundId] = round;
            _rounds.Remove(round.RoundId);
        }
    }

    private void Advance(DateTime now, List<ArtifactsGroupPurchaseAction> actions)
    {
        if (!Started || IsTerminal) return;
        if (_rounds.Count != 0 || FreeGroup().Length == 3) _preparationWaitStarted = null;
        Expire(now, actions);
        if (IsTerminal) return;
        foreach (var round in _rounds.Values.ToArray()) AdvanceRound(round, now, actions);
        Expire(now, actions);
        foreach (var uid in _mainUids)
            if (_mains[uid] is { Phase: MainPhase.Settled, ResetAfterRelease: true } reset && !_rounds.ContainsKey(reset.RoundId))
                ClearMainAfterReset(reset, actions);
        foreach (var uid in _mainUids)
        {
            if (_mains[uid] is not { Phase: MainPhase.Settled, RetryAfterRelease: { } retry } previous
                || _rounds.ContainsKey(previous.RoundId)) continue;
            if (retry.OnlineAfterCancel is not { } wholesale)
            {
                QueueManualMain(uid, retry, actions);
                continue;
            }
            _previousMains.Add(previous with { RetryAfterRelease = null });
            PutMain(new(uid) { Registered = true, Available = previous.Available, Wholesale = wholesale });
            // 新的明确上线承接被取消的实际轮次，让仍在等待首次上线的自动项继续等候。
            var nextAutomatic = _queue.FindIndex(next => !_mains[next].Manual);
            _queue.Insert(nextAutomatic < 0 ? _queue.Count : nextAutomatic, uid);
            if (wholesale == Wholesale.B) SettleMain(uid, Outcome.SkippedWholesaleB, "wholesale_extra_b", true, actions);
        }
        FinishBatch(actions);
        if (IsTerminal) return;
        if (_closingReason.Length == 0) SelectNext(now, actions);
        FinishBatch(actions);
        if (IsTerminal || _closingReason.Length > 0) return;
        // 已报名但尚未开轮时可做绑定的等待任务，包括当前选中却仍缺小号的主号。
        foreach (var uid in _queue)
        {
            var main = _mains[uid];
            if (!MainReady(uid) || main.WaitingActionRequested || main.Manual && !main.RunWaitingTask) continue;
            PutMain(main with { WaitingActionRequested = true });
            actions.Add(new(ActionKind.StartWaitingTask, BatchId, Uid: uid, MainUid: uid));
        }
    }

    private void SelectNext(DateTime now, List<ArtifactsGroupPurchaseAction> actions)
    {
        while (_queue.Count > 0 && _closingReason.Length == 0 && !IsTerminal)
        {
            // 仍有占位任务时，资源被占用不计入下一位的缺员等待。
            var group = FreeGroup();
            if (_rounds.Count != 0 && group.Length < 3) return;
            // 初次轮值保留 UID 原顺序和180秒等待；已顺延的离线主号直接略过。
            var next = _queue.FirstOrDefault(uid => !_mains[uid].Deferred || MainReady(uid));
            if (next is null)
            {
                ClearSelection();
                _preparationWaitStarted = null;
                // 还有独立收尾/清理的主号时不能开始最终等待。
                if (_rounds.Count == 0 && _mains.Values.All(m => m.Phase is MainPhase.Waiting or MainPhase.Settled))
                {
                    _finalWaitStarted ??= now;
                    if (OnlyDeferredOfflineMainsRemain) FinalWaitConfirmationId ??= Guid.NewGuid().ToString("N");
                    else FinalWaitConfirmationId = null;
                    Expire(now, actions);
                }
                return;
            }
            ClearFinalWait();
            if (_selectedMainUid != next)
            {
                ClearSelection();
                _selectedMainUid = next;
            }
            if (!MainReady(next))
            {
                _preparationWaitStarted = null;
                _mainWaitStarted ??= now;
                if (!Due(_mainWaitStarted, _waits.MainOnlineWaitSeconds, now)) return;
                Defer(next, actions);
                continue;
            }
            _mainWaitStarted = null;
            if (group.Length < 3)
            {
                _preparationWaitStarted ??= now;
                Expire(now, actions);
                return;
            }
            StartRound(next, group, now, actions);
        }
        ClearWaits();
    }
}
