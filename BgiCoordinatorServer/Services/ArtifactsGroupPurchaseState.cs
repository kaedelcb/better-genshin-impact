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
    private long _manualOrder;
    private string _selectedMainUid = "";
    private DateTime? _mainWaitStarted;
    private DateTime? _preparationWaitStarted;
    private DateTime? _finalWaitStarted;
    private string _closingReason = "";
    private bool _availabilityKnown = true;
    private bool _retainAcceptedWork;

    internal void EnableAcceptedWorkRecovery() => _retainAcceptedWork = true;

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
                RecoveryDeadline = CanRetainHolder(h.Uid) ? null : h.RecoveryWaitStarted?.AddSeconds(_waits.GatheringRecoveryWaitSeconds)
            }).ToArray()
        }).ToArray();
        return new()
        {
            BatchId = BatchId, Ended = IsTerminal, RetainAcceptedWork = _retainAcceptedWork, ClosingReason = _closingReason, Waits = _waits,
            Mains = _mainUids.Select(uid => _mains[uid]).ToArray(), PreviousMains = _previousMains.ToArray(),
            LastRoundRunCompletionAction = _lastRoundRunCompletionAction,
            Holders = _holderUids.Select(uid => _holders[uid]).ToArray(), PendingQueue = _queue.ToArray(),
            ActiveRounds = active, CurrentRound = active.FirstOrDefault(), RoundsStarted = _roundsStarted,
            SelectedMainUid = _selectedMainUid, MainOnlineWaitStarted = _mainWaitStarted,
            PendingHolderWaitStarted = _preparationWaitStarted,
            HolderPreparationWaitStarted = active.Select(r => r.MissingHolderSince).Append(_preparationWaitStarted).Min(),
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
            _retainAcceptedWork = snapshot.RetainAcceptedWork,
            _availabilityKnown = false,
            _roundsStarted = snapshot.RoundsStarted,
            _manualOrder = snapshot.Mains.Max(m => m.ManualOrder),
            _lastRoundRunCompletionAction = snapshot.LastRoundRunCompletionAction,
            _selectedMainUid = snapshot.SelectedMainUid,
            _mainWaitStarted = snapshot.MainOnlineWaitStarted,
            _preparationWaitStarted = snapshot.PendingHolderWaitStarted
                ?? (snapshot.CurrentRound == null ? snapshot.HolderPreparationWaitStarted : null),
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
        foreach (var main in snapshot.Mains) state._mains[main.Uid] = main with
        {
            Available = false,
            OnlineWaitStarted = main.Uid == snapshot.SelectedMainUid ? snapshot.MainOnlineWaitStarted : main.OnlineWaitStarted
        };
        foreach (var holder in snapshot.Holders) state._holders[holder.Uid] = holder with { Available = false };
        state._queue.Clear();
        state._queue.AddRange(snapshot.PendingQueue);
        state._previousMains.AddRange(snapshot.PreviousMains);
        return state;
    }

    private bool MainReady(string uid) => _mains[uid] is { Registered: true, Available: true, DeferForManualWork: false };

    // 仅连入房间的自动候选仍按上线规则轮候。已接单等待登记或让位于新人工任务的在线成员不计离线。
    private bool WaitingOnExecutor(string uid) => _mains[uid] is { Available: true } main
        && (main.DeferForManualWork || main.Manual && !main.Registered);

    internal void SetManualDeferral(string uid, bool deferred)
    {
        if (IsTerminal) return;
        if (_mains.TryGetValue(uid, out var main) && main.DeferForManualWork != deferred)
            PutMain(main with { DeferForManualWork = deferred });
        else if (_holders.TryGetValue(uid, out var holder) && holder.DeferForManualWork != deferred)
            PutHolder(holder with { DeferForManualWork = deferred });
    }

    // 在网关消费本次等待指令时确认。已受理的等待任务不能因勾选变化重新创建。
    internal void ConfirmWaitingTask(string uid)
    {
        if (_mains.GetValueOrDefault(uid) is { Phase: MainPhase.Waiting, WaitingActionRequested: true } main)
            PutMain(main with { WaitingActionAcknowledged = true });
    }

    private bool HolderReady(string uid) => _holders[uid] is
        { Registered: true, Available: true, Withdrawn: false, DeferForManualWork: false };
    private Round? OwnerOf(string uid) => _rounds.Values.FirstOrDefault(r => r.Owns(uid));
    private string[] FreeGroup() => _holderUids.Where(uid => HolderReady(uid) && OwnerOf(uid) == null).Take(3).ToArray();

    // 故障轮仍须逐席核销，不能复用，也不能把它当成下一组可依赖的正常交棒。
    private bool CanSupplyGroup() => _holderUids.Where(HolderReady).Where(uid =>
    {
        var owner = OwnerOf(uid);
        if (owner == null) return true;
        var position = owner.Holders.Single(h => h.Uid == uid);
        return !position.Invalidated && !position.PhysicallyReleased && !(position.WasPositioned && position.VisitExited)
            && _mains[owner.MainUid].Phase is MainPhase.Preparing or MainPhase.Gathering or MainPhase.Collecting;
    }).Take(3).Count() == 3;

    // 正式登记的成员暂时失联/等待当前回执仍有本轮责任。尚未正式报名的小号只有
    // 在真正连通并正在核对本次请求时才算可恢复，不能据此占位或开轮。
    private bool CanRetainHolder(string uid) => _retainAcceptedWork && _holders[uid] is { Withdrawn: false } holder
        && (holder.Registered || holder.PendingRegistrationGeneration > 0 && holder.Available);

    private bool CanRecoverGroup() => _retainAcceptedWork && _holderUids.Count(CanRetainHolder) >= 3;

    private bool RetainRoundPreparation(Round round) => _retainAcceptedWork && _mains[round.MainUid].Registered
        && round.Holders.All(h => CanRetainHolder(h.Uid));

    internal void SetHolderRegistrationPending(string uid, int generation, string source, bool pending)
    {
        if (IsTerminal || generation <= 0 || !_holders.TryGetValue(uid, out var holder)) return;
        if (pending && !holder.Withdrawn)
        {
            if (holder.PendingRegistrationSource == source && holder.PendingRegistrationGeneration > generation) return;
            PutHolder(holder with { PendingRegistrationGeneration = generation, PendingRegistrationSource = source });
        }
        else if (holder.PendingRegistrationSource == source && holder.PendingRegistrationGeneration == generation)
            PutHolder(holder with { PendingRegistrationGeneration = 0, PendingRegistrationSource = null });
    }

    private static bool Due(DateTime? started, int seconds, DateTime now) => started is DateTime since && now >= since.AddSeconds(seconds);
    private void PutMain(ArtifactsGroupPurchaseMainSnapshot main)
    {
        if (main is { Participating: true, Phase: MainPhase.Waiting })
        {
            var reason = main switch
            {
                { Available: true, DeferForManualWork: true } => "正在执行较新的人工任务，结束后按原顺序继续团购",
                { Available: true, Manual: true, Registered: false } => "已受理，等待执行端正式登记团购",
                _ => ""
            };
            if (main.Reason != reason) main = main with { Reason = reason };
        }
        _mains[main.Uid] = main;
    }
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
        { Phase: MainPhase.Settled, Outcome: Outcome.Cancelled, ResumeAfterRelease: false };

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
                    PutMain(main with { ResetAfterRelease = true, RetryAfterRelease = null, ResumeAfterRelease = false });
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
        if (main.RetryAfterRelease is { } retry) QueueManualMain(uid, retry, actions, main.ManualOrder);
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
        Expire(now, actions);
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
                main = new(uid) { DeferForManualWork = main.DeferForManualWork };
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
            // 正式上线即结束这一段最终等待。免采 B 可能当场结清，剩余名单须另起一段。
            if (!main.Registered || available) ClearFinalWait();
            // 派工前接受重新核实的当天结果；未知也正常参加，不因核对增加等待。
            PutMain(main with { Registered = true, Available = available, Wholesale = wholesale,
                OnlineWaitStarted = available ? null : main.OnlineWaitStarted });
            if (wholesale == Wholesale.Unknown && (!main.Registered || main.Wholesale != Wholesale.Unknown))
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
            PutHolder(holder with { Registered = true, PendingRegistrationGeneration = 0, PendingRegistrationSource = null,
                Available = available, Withdrawn = false });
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
        ExpireFinalWait(now, actions);
        if (IsTerminal) return actions;
        if (availableUids != null) ApplyAvailability(availableUids);
        var requested = mainUids.ToHashSet(StringComparer.Ordinal);
        var targets = _mainUids.Where(uid => requested.Contains(uid) && (availableUids == null || _mains[uid].Available)).ToArray();
        if (targets.Length == 0) return actions;
        if (!Started)
        {
            _queue.Clear();
            foreach (var uid in _mainUids) PutMain(_mains[uid] with { Participating = false });
            StartBatch(actions);
        }
        foreach (var uid in targets)
        {
            var current = _mains[uid];
            if (current.Phase == MainPhase.Preparing)
            {
                // 调整原轮选项不重新派工，也不能延长原来的启动截止。
                if (_rounds.TryGetValue(current.RoundId, out var reserved) && !reserved.HostStarted)
                {
                    PutMain(current with { Manual = true, RunWaitingTask = runWaitingTask, RunCompletionAction = runCompletionAction });
                    if (current.RoundNumber == _roundsStarted) _lastRoundRunCompletionAction = runCompletionAction;
                }
                actions.Add(new(ActionKind.PrioritizeRound, BatchId, current.RoundId, uid, uid));
            }
            else if (current.Phase == MainPhase.Ending || current.Phase == MainPhase.Settled && _rounds.ContainsKey(current.RoundId))
            {
                // 可能只剩占位待释放，也可能只剩独立尾段的原作业待退出。受理顺序与核销顺序无关。
                PutMain(current with
                {
                    ManualOrder = current.RetryAfterRelease is { OnlineAfterCancel: null } ? current.ManualOrder : ++_manualOrder,
                    RetryAfterRelease = new(runWaitingTask, runCompletionAction), ResumeAfterRelease = false
                });
                _closingReason = "";
                actions.Add(new(ActionKind.RetryQueued, BatchId, current.RoundId, uid, uid,
                    Reason: _rounds.ContainsKey(current.RoundId) ? "等待原轮占位释放" : "等待原轮作业退出"));
            }
            else if (current.Phase is MainPhase.Waiting or MainPhase.Settled)
            {
                // 未传整房快照时，调用方已按在线目标筛选。
                if (availableUids == null) PutMain(current with { Available = true });
                QueueManualMain(uid, new(runWaitingTask, runCompletionAction), actions);
                _closingReason = "";
            }
        }
        Advance(now, actions);
        return actions;
    }

    private void InsertManualMain(string uid, long order)
    {
        _queue.Remove(uid);
        var index = _queue.FindIndex(next => !_mains[next].Manual || _mains[next].ManualOrder > order);
        _queue.Insert(index < 0 ? _queue.Count : index, uid);
    }

    private void QueueManualMain(string uid, ArtifactsGroupPurchaseRetry options, List<ArtifactsGroupPurchaseAction> actions,
        long order = 0)
    {
        var main = _mains[uid];
        if (main.Phase == MainPhase.Settled || AwaitingRegistrationAfterReset(uid))
        {
            if (main.Participating) _previousMains.Add(main with { RetryAfterRelease = null });
            main = new(uid) { Available = main.Available, DeferForManualWork = main.DeferForManualWork };
        }
        if (!_queue.Contains(uid) || !main.Manual)
        {
            if (order == 0) order = ++_manualOrder;
            InsertManualMain(uid, order);
            main = main with { ManualOrder = order, Deferred = false };
        }
        PutMain(main with
        {
            Participating = true, Manual = true, RunWaitingTask = options.RunWaitingTask,
            RunCompletionAction = options.RunCompletionAction,
            WaitingActionRequested = main.WaitingActionRequested && (options.RunWaitingTask || main.WaitingActionAcknowledged)
        });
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
        var actions = new List<ArtifactsGroupPurchaseAction>();
        ExpireFinalWait(now, actions);
        if (IsTerminal) return actions;
        if (_waits != waits) FinalWaitConfirmationId = null;
        _waits = waits;
        Advance(now, actions);
        return actions;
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
        // 让位后才补到的真实启动事实也属于原轮。已执行过的组不能按未开始自动再跑。
        if (_mains.GetValueOrDefault(uid) is { ResumeAfterRelease: true } yielded && yielded.RoundId == roundId)
        {
            PutMain(yielded with { ResumeAfterRelease = false });
            return;
        }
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
        DateTime now, string holderUid = "", int seat = 0, string reason = "", long visit = 0,
        long observationId = 0, DateTime? observedAfterUtc = null, DateTime? observedByUtc = null)
    {
        var actions = new List<ArtifactsGroupPurchaseAction>();
        if (IsTerminal || roundId.Length == 0 || visit < 0) return actions;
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
                    if (_rounds.TryGetValue(roundId, out var current))
                        ApplyHostEvent(current, main, kind, holderUid, seat, reason, visit, observedByUtc, now, actions);
                    break;
            }
        }
        else if (_rounds.TryGetValue(roundId, out var round) && round.Owns(uid) && _holders.TryGetValue(uid, out var holder))
        {
            var position = round.Holders.Single(h => h.Uid == uid);
            ApplyHolderEvent(round, holder, position, kind, seat, reason, visit, observationId, observedAfterUtc, now, actions);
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
            if (main.RetryAfterRelease != null || main.ResumeAfterRelease)
                PutMain(main with { RetryAfterRelease = null, ResumeAfterRelease = false });
            if (main.Phase == MainPhase.Waiting) SettleMain(uid, Outcome.Cancelled, "manual_stop", false, actions);
            else if (main.Phase != MainPhase.Settled) RequestMainEnd(uid, Outcome.Cancelled, "manual_stop", actions);
        }
        else if (_holders.TryGetValue(uid, out var holder))
        {
            if (!holder.Withdrawn || holder.Registered || holder.PendingRegistrationGeneration > 0)
                PutHolder(holder with { Registered = false, PendingRegistrationGeneration = 0, PendingRegistrationSource = null, Withdrawn = true });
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
            if (main.RetryAfterRelease != null || main.ResumeAfterRelease)
                PutMain(main with { RetryAfterRelease = null, ResumeAfterRelease = false });
            if (main.Phase == MainPhase.Waiting) SettleMain(uid, Outcome.Cancelled, _closingReason, false, actions);
            else if (main.Phase != MainPhase.Settled) RequestMainEnd(uid, Outcome.Cancelled, _closingReason, actions);
        }
        foreach (var uid in _holderUids) PutHolder(_holders[uid] with { Registered = false,
            PendingRegistrationGeneration = 0, PendingRegistrationSource = null, Withdrawn = true });
        if (!Started) IsTerminal = true;
        Advance(now, actions);
        return actions;
    }

    // 与助手的团购快照有效期一致。只有小号的真实到位观察能续期，主号轮询和连接恢复都不能。
    private static readonly TimeSpan PositionLifetime = TimeSpan.FromSeconds(20);
    // 前台、冷启动或首次入世的瞬时故障允许在同一主号轮次内自动重试两次。
    // 再失败才隔离区域并结清当前主号，避免无限重放同一故障。
    private const int MaxAutomaticHolderRetries = 2;
    private bool HasCurrentPosition(ArtifactsGroupPurchasePositionSnapshot position, DateTime now) =>
        position.Phase == HolderPhase.Positioned && HolderReady(position.Uid)
        && position.LastPositionedAtUtc is { } observed && observed <= now && now - observed <= PositionLifetime;

    private void ApplyHostEvent(Round round, ArtifactsGroupPurchaseMainSnapshot main, EventKind kind, string holderUid,
        int seat, string reason, long visit, DateTime? observedByUtc, DateTime now, List<ArtifactsGroupPurchaseAction> actions)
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
        if (target is null || target.HandedOff || target.Invalidated || target.Phase is HolderPhase.Releasing or HolderPhase.Released
            || seat != 0 && target.Seat != seat || visit != 0 && target.Visit != visit) return;
        switch (kind)
        {
            case EventKind.HostReachedRegion:
            case EventKind.RegionHandoffComplete:
                if (!target.WasPositioned || visit != 0 && (holderUid.Length == 0 || seat == 0)
                    || target.VisitExited && visit != target.Visit) return;
                // 旧端以一次交接报告同时确认到点。新版两份观察允许乱序，但必须属于同一席、同一次入世。
                var reached = target.MainReached || kind == EventKind.HostReachedRegion || visit == 0;
                // 主号必须先见过该席位。早于首次到位回执或晚于本次收包的上界都不可采信。
                var reachedBy = observedByUtc is { } by && by >= target.FirstPositionReceivedUtc && by <= now ? by : now;
                var pendingSince = target.HandoffPendingSinceUtc;
                if (kind == EventKind.RegionHandoffComplete && (!reached || target.ObservationId > 0)) pendingSince ??= now;
                target = target with
                {
                    MainReached = reached,
                    MainReachedByUtc = reached ? target.MainReachedByUtc ?? reachedBy : null,
                    HandoffRequested = target.HandoffRequested || kind == EventKind.RegionHandoffComplete,
                    HandoffPendingSinceUtc = pendingSince
                };
                PutPosition(round, target);
                TryCompleteHandoff(round, target, now, actions);
                break;
            case EventKind.RegionInvalid:
                InvalidateRegion(round, target, reason.Length > 0 ? reason : "region_invalid", actions);
                break;
        }
    }

    private void TryCompleteHandoff(Round round, ArtifactsGroupPurchasePositionSnapshot position, DateTime now,
        List<ArtifactsGroupPurchaseAction> actions)
    {
        if (!position.MainReached) return;
        if (!position.PositionConfirmedAtArrival)
        {
            // 新端须有到点后的复验，或原始离世下界严格晚于到点上界。退队补查时间不能代替离世时间。
            var reached = position.MainReachedByUtc ?? now;
            var confirmed = position.VisitExited
                ? position.ExitedAfterUtc is { } left && reached < left && position.LastPositionedAtUtc is { } last
                    && reached - last <= PositionLifetime
                : HasCurrentPosition(position, now) && (position.ObservationId == 0 || position.LastPositionedAtUtc > reached);
            if (!confirmed) return;
            position = position with { PositionConfirmedAtArrival = true };
            PutPosition(round, position);
        }
        if (!position.HandoffRequested) return;
        // 已确认到点后退队，原轮的交接回执仍可补到。只有断信时则等待小号重新核实驻留。
        if (!position.VisitExited && !HasCurrentPosition(position, now)) return;
        position = position with { HandedOff = true };
        PutPosition(round, position);
        BeginRelease(round, position, "region_handoff_complete", actions);
    }

    private void ApplyHolderEvent(Round round, ArtifactsGroupPurchaseHolderSnapshot holder, ArtifactsGroupPurchasePositionSnapshot position,
        EventKind kind, int seat, string reason, long visit, long observationId, DateTime? observedAfterUtc,
        DateTime now, List<ArtifactsGroupPurchaseAction> actions)
    {
        if (position.Phase == HolderPhase.Released || visit < position.Visit) return;
        if (visit > position.Visit)
        {
            // 未站稳前可以重新入世并换席，原尝试的临时席位不再有效。正式到位后不能用换号覆盖原区域。
            if (position.WasPositioned && position.Visit != 0) return;
            position = position with { Visit = visit, VisitExited = false, Seat = position.WasPositioned ? position.Seat : 0 };
            // 整轮结清与下一次 Joining 可能交错。保留释放状态及最新尝试，不能再接收前次的退队证明。
            if (position.Phase == HolderPhase.Releasing) PutPosition(round, position);
        }
        if (kind == EventKind.HolderReleased)
        {
            position = position with { PhysicallyReleased = true, VisitExited = true };
            if (position.Phase == HolderPhase.Releasing)
            {
                PutPosition(round, position with { Phase = HolderPhase.Released });
                return;
            }
            // 这里的释放包含退队与原作业退出两份证明，不能单凭离世报告复用。
            HandleWorldExit(round, position, null, now, actions);
            return;
        }
        if (position.Phase == HolderPhase.Releasing || position.VisitExited && visit != 0
            && !(kind == EventKind.HolderExitedWorld && position.HandoffPendingSinceUtc != null && position.ExitedAfterUtc == null)) return;
        if (kind == EventKind.HolderPositioned && (observationId < 0 || position.ObservationId > 0 && observationId <= position.ObservationId
            || observedAfterUtc > now)) return;
        var main = _mains[round.MainUid];
        if (main.Phase is MainPhase.Ending or MainPhase.Settled) return;
        if (kind is EventKind.HolderPositioned or EventKind.HolderPositioning)
        {
            if (holder.Withdrawn || main.Phase is not (MainPhase.Gathering or MainPhase.Collecting)) return;
            if (position.WasPositioned && (seat != 0 && seat != position.Seat || visit != 0 && seat == 0))
            {
                // 已冻结的区域不能随 HUD 换席。等本人重新验证，不能继续投影原席到位。
                PutPosition(round, position with { Phase = HolderPhase.Recovering, LastPositionedAtUtc = null });
                return;
            }
        }
        switch (kind)
        {
            case EventKind.HolderPositioned:
                var regionSeat = seat == 0 && visit == 0 ? position.Seat : seat;
                if (regionSeat is < 2 or > 4
                    || round.Holders.Any(h => h.Uid != holder.Uid && h.WasPositioned && h.Seat == regionSeat)) return;
                position = position with
                {
                    Seat = regionSeat, Phase = HolderPhase.Positioned, WasPositioned = true,
                    FirstPositionReceivedUtc = position.FirstPositionReceivedUtc ?? now,
                    ObservationId = observationId, LastPositionedAtUtc = observedAfterUtc ?? now,
                    VisitExited = false, PhysicallyReleased = false, RecoveryWaitStarted = null
                };
                PutPosition(round, position);
                TryCompleteHandoff(round, position, now, actions);
                break;
            case EventKind.HolderPositioning:
                PutPosition(round, position with
                {
                    Phase = HolderPhase.Positioning, Seat = seat is >= 2 and <= 4 ? seat : position.Seat,
                    LastPositionedAtUtc = null
                });
                break;
            case EventKind.HolderRecovering:
                // 识别暂未知不能撤销已确认的失位，也不能当成掉线启动集合超时。
                if (!holder.Withdrawn && (!position.WasPositioned || position.Phase != HolderPhase.Positioning))
                    PutPosition(round, position with { Phase = HolderPhase.Recovering });
                if (reason.Length > 0) EmitRound(round, ActionKind.Log, actions, holder.Uid, position, reason);
                break;
            case EventKind.HolderFailed:
                if (!holder.Withdrawn && !position.HandedOff && !position.Invalidated)
                {
                    if (position.AutomaticRetryCount < MaxAutomaticHolderRetries)
                    {
                        // 先要求当前作业和游戏回到单人，再由 AdvanceRound 发同一轮的新派工。
                        // 当前主号轮次保持 Gathering/Preparing，不会因为一次启动失败立即收口。
                        PutPosition(round, position with
                        {
                            Phase = HolderPhase.Releasing,
                            RecoveryWaitStarted = null,
                            AutomaticRetryCount = position.AutomaticRetryCount + 1
                        });
                        if (!position.PhysicallyReleased)
                            EmitRound(round, ActionKind.ReleaseHolder, actions, position.Uid, position,
                                $"占位启动失败，自动重试 {position.AutomaticRetryCount + 1}/{MaxAutomaticHolderRetries}");
                        break;
                    }

                    // 重试耗尽才隔离该区域。主号会按部分完成结清本轮，其他区域结果保留。
                    InvalidateRegion(round, position, reason.Length > 0 ? reason : "holder_execution_failed", actions);
                }
                break;
            case EventKind.HolderExitedWorld:
                if (position.WasPositioned && seat != 0 && seat != position.Seat) return;
                HandleWorldExit(round, position, seat == position.Seat ? observedAfterUtc : null, now, actions);
                break;
        }
    }

    private void HandleWorldExit(Round round, ArtifactsGroupPurchasePositionSnapshot position, DateTime? observedAfterUtc,
        DateTime now, List<ArtifactsGroupPurchaseAction> actions)
    {
        position = position with { VisitExited = true, Seat = position.WasPositioned ? position.Seat : 0 };
        // 集合期不可能已交接。采集中先保留原席位的两份事实，允许作业退出、离世、到点和交接乱序补齐。
        if (position.WasPositioned && position.Visit > 0 && _mains[round.MainUid].Phase == MainPhase.Collecting
            && (position.PositionConfirmedAtArrival || position.Phase == HolderPhase.Positioned
                || position.Phase == HolderPhase.Recovering && position.LastPositionedAtUtc != null
                    && (position.ObservationId > 0 || position.HandoffPendingSinceUtc != null)))
        {
            position = position with
            {
                HandoffPendingSinceUtc = position.HandoffPendingSinceUtc ?? now,
                ExitedAfterUtc = position.ExitedAfterUtc ?? (observedAfterUtc <= now ? observedAfterUtc : null)
            };
        }
        else if (position.WasPositioned && !position.PositionConfirmedAtArrival && !position.HandedOff && !position.Invalidated)
        {
            var reason = position.MainReached ? "holder_left_without_position_confirmation" : "holder_left_before_main_arrived";
            InvalidateRegion(round, position, reason, actions);
            return;
        }
        var start = position.RecoveryWaitStarted;
        if (!position.WasPositioned && _mains[round.MainUid].Phase == MainPhase.Gathering) start ??= now;
        position = position with { Phase = HolderPhase.Recovering, RecoveryWaitStarted = start };
        PutPosition(round, position);
        TryCompleteHandoff(round, position, now, actions);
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
            RecoveryWaitStarted = null, HandoffPendingSinceUtc = null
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
        {
            _rounds[round.RoundId] = round with { HostWaitStarted = null, MissingHolderSince = null };
            foreach (var position in round.Holders.ToArray()) BeginRelease(round, position, reason, actions);
        }
    }

    private void FinishMain(ArtifactsGroupPurchaseMainSnapshot main, Outcome result, string reason,
        List<ArtifactsGroupPurchaseAction> actions)
    {
        if (main.ResumeAfterRelease && result is Outcome.Succeeded or Outcome.Partial)
            PutMain(main with { ResumeAfterRelease = false });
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
        {
            _rounds[round.RoundId] = round with { HostWaitStarted = null, MissingHolderSince = null };
            foreach (var position in round.Holders.ToArray()) BeginRelease(round, position, reason.Length > 0 ? reason : "main_settled", actions);
        }
        SettleMain(main.Uid, result, reason, result != Outcome.Cancelled && main.RetryAfterRelease == null, actions);
    }

    private void SettleMain(string uid, Outcome result, string reason, bool completion, List<ArtifactsGroupPurchaseAction> actions)
    {
        var main = _mains[uid];
        if (main.Phase == MainPhase.Settled || !main.Participating) return;
        PutMain(main with { Phase = MainPhase.Settled, Outcome = result, Reason = reason,
            OnlineWaitStarted = null, CompletionActionRequested = completion });
        _queue.Remove(uid);
        if (_selectedMainUid == uid) ClearSelection();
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
            { MayHaveJoinedWorld = false, HostWaitStarted = _retainAcceptedWork ? null : now };
        _rounds.Add(roundId, round);
        PutMain(main with { Phase = MainPhase.Preparing, RoundId = roundId, RoundNumber = number,
            OnlineWaitStarted = null, Reason = "" });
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
        PutMain(_mains[uid] with { Deferred = true, OnlineWaitStarted = null });
        _queue.Remove(uid);
        _queue.Add(uid);
        ClearSelection();
        actions.Add(new(ActionKind.Log, BatchId, Uid: uid, MainUid: uid, Reason: "main_online_wait_deferred"));
    }

    private void CloseForMissingHolders(List<ArtifactsGroupPurchaseAction> actions)
    {
        const string reason = "holders_preparation_timeout";
        ClearWaits();
        // 在线待登记、更新的人工操作、已派工组和独立尾段都不属于本次缺员结清范围。
        foreach (var uid in _queue.Where(uid => !WaitingOnExecutor(uid)).ToArray())
            SettleMain(uid, Outcome.NotExecuted, reason, _mains[uid].Registered, actions);
        if (_queue.Count == 0 && _rounds.Count == 0 && !_mains.Values.Any(HasPendingReleaseWork))
            _closingReason = reason;
        FinishBatch(actions);
    }

    private static bool HasPendingReleaseWork(ArtifactsGroupPurchaseMainSnapshot main) =>
        main.ResetAfterRelease || main.RetryAfterRelease != null || main.ResumeAfterRelease;

    private bool OnlyOnlineWaitRemains => _rounds.Count == 0 && _queue.Count > 0
        && _queue.All(uid => _mains[uid] is { Participating: true, Phase: MainPhase.Waiting, Deferred: true }
            && !MainReady(uid) && !WaitingOnExecutor(uid))
        && _mains.Values.All(m => !HasPendingReleaseWork(m)
            && (!m.Participating || m.Phase == MainPhase.Settled || _queue.Contains(m.Uid)));

    private bool OnlyDeferredOfflineMainsRemain => _availabilityKnown && OnlyOnlineWaitRemains
        && _queue.All(uid => !_mains[uid].Available);

    private void ExpireFinalWait(DateTime now, List<ArtifactsGroupPurchaseAction> actions)
    {
        // 即使重启后尚未收到第一份在线快照，也要先兑现旧批的截止，不能用截止后的连接倒签上线。
        if (IsTerminal || !Due(_finalWaitStarted, _waits.FinalOnlineWaitSeconds, now) || !OnlyOnlineWaitRemains) return;
        foreach (var uid in _queue.ToArray()) SettleMain(uid, Outcome.NotExecuted, "final_online_wait_timeout", false, actions);
        FinishBatch(actions);
    }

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
        if (IsTerminal || _rounds.Count != 0 || _mains.Values.Any(m => HasPendingReleaseWork(m)
            || m.Participating && m.Phase != MainPhase.Settled)) return;
        IsTerminal = true;
        ClearWaits();
        if (_roundsStarted == 0)
        {
            // 未开轮时按有效计划顺序取最后一项；不能让最后收到的回执、取消或未上线的自动候选改写选项。
            var planned = _mains.Values.Where(m => m.Participating && m.Outcome != Outcome.Cancelled && (m.Registered || m.Manual));
            var last = planned.OrderBy(m => m.Manual ? m.ManualOrder : long.MaxValue).LastOrDefault();
            _lastRoundRunCompletionAction = last is { Manual: true } ? last.RunCompletionAction : null;
        }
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
        ExpireFinalWait(now, actions);
        if (!Started || IsTerminal || _closingReason.Length > 0 || !_availabilityKnown) return;
        foreach (var round in _rounds.Values.ToArray())
        {
            var main = _mains[round.MainUid];
            if (main.Phase == MainPhase.Preparing && !round.HostStarted)
            {
                if (main.DeferForManualWork)
                {
                    // 已预留但本机尚未执行。先撤原轮、核销占用，保留同一报名，不能把普通任务当作团购结束。
                    PutMain(main with { ResumeAfterRelease = true });
                    RequestMainEnd(main.Uid, Outcome.Cancelled, "manual_work_priority", actions);
                    continue;
                }
                if (RetainRoundPreparation(round)) continue;
                var ready = round.Holders.All(h => HolderReady(h.Uid));
                if (!ready && Due(round.MissingHolderSince, _waits.HolderPreparationWaitSeconds, now))
                    RequestMainEnd(main.Uid, Outcome.NotExecuted, "holders_preparation_timeout", actions);
                else if (ready && Due(round.HostWaitStarted, _waits.HostPreparationWaitSeconds, now))
                    RequestMainEnd(main.Uid, Outcome.Failed, "host_preparation_timeout", actions);
            }
            else if (main.Phase == MainPhase.Gathering && round.Holders.Any(h => !CanRetainHolder(h.Uid)
                && Due(h.RecoveryWaitStarted, _waits.GatheringRecoveryWaitSeconds, now)))
                RequestMainEnd(main.Uid, Outcome.Failed, "gathering_recovery_timeout", actions);
        }
        if (_selectedMainUid.Length == 0) return;
        if (MainReady(_selectedMainUid) && Due(_preparationWaitStarted, _waits.HolderPreparationWaitSeconds, now)
            && !CanSupplyGroup() && !CanRecoverGroup())
            CloseForMissingHolders(actions);
        else if (!MainReady(_selectedMainUid) && !WaitingOnExecutor(_selectedMainUid)
            && Due(_mainWaitStarted, _waits.MainOnlineWaitSeconds, now))
            Defer(_selectedMainUid, actions);
    }

    private void AdvanceRound(Round round, DateTime now, List<ArtifactsGroupPurchaseAction> actions)
    {
        var main = _mains[round.MainUid];
        if (_availabilityKnown && main.Phase == MainPhase.Preparing && !round.HostStarted)
        {
            var retain = RetainRoundPreparation(round);
            _rounds[round.RoundId] = round with
            {
                HostWaitStarted = retain ? null : round.HostWaitStarted ?? now,
                MissingHolderSince = retain || round.Holders.All(h => HolderReady(h.Uid)) ? null : round.MissingHolderSince ?? now
            };
        }
        if (main.Phase is MainPhase.Preparing or MainPhase.Gathering or MainPhase.Collecting)
            foreach (var position in round.Holders.ToArray())
            {
                if (position.Phase is HolderPhase.Releasing or HolderPhase.Released)
                {
                    // HolderFailed 已确认原作业/游戏释放后，保持当前主号轮次，
                    // 重新派同一席位。第一次失败不会把主号直接结清。
                    if (main.Phase is not (MainPhase.Ending or MainPhase.Settled)
                        && position.PhysicallyReleased && !position.WasPositioned
                        && position.AutomaticRetryCount is > 0 and <= MaxAutomaticHolderRetries
                        && HolderReady(position.Uid))
                    {
                        var retry = position with
                        {
                            PhysicallyReleased = false, Phase = HolderPhase.Recovering, Visit = 0,
                            VisitExited = false, Seat = 0, ObservationId = 0,
                            FirstPositionReceivedUtc = null, LastPositionedAtUtc = null,
                            RecoveryWaitStarted = main.Phase == MainPhase.Gathering
                                ? position.RecoveryWaitStarted ?? now : position.RecoveryWaitStarted
                        };
                        PutPosition(round, retry);
                        MarkHolderDispatched(retry.Uid);
                        EmitRound(round, ActionKind.RecoverHolder, actions, retry.Uid, retry,
                            $"占位启动失败后自动重试 {retry.AutomaticRetryCount}/{MaxAutomaticHolderRetries}");
                    }
                    continue;
                }
                if (position.HandoffPendingSinceUtc is { } since && now - since >= PositionLifetime
                    && (position.VisitExited || !CanRetainHolder(position.Uid)))
                {
                    InvalidateRegion(round, position, "holder_handoff_unconfirmed", actions);
                    continue;
                }
                var current = position;
                if (position.Phase == HolderPhase.Positioned && !HasCurrentPosition(position, now))
                    current = current with { Phase = HolderPhase.Recovering };
                if (_availabilityKnown && main.Phase == MainPhase.Gathering && !position.WasPositioned && !HolderReady(position.Uid))
                    current = current with { Phase = HolderPhase.Recovering,
                        RecoveryWaitStarted = CanRetainHolder(position.Uid) ? null : position.RecoveryWaitStarted ?? now };
                // 到点后的交接只等原轮确认。重派仅用于未站稳且已确认退出原作业的席位。
                if (main.Phase != MainPhase.Preparing && current.PhysicallyReleased && !current.WasPositioned && HolderReady(current.Uid))
                {
                    current = current with
                    {
                        PhysicallyReleased = false, Phase = HolderPhase.Recovering, Visit = 0, VisitExited = false,
                        Seat = 0, ObservationId = 0, FirstPositionReceivedUtc = null, LastPositionedAtUtc = null,
                        RecoveryWaitStarted = main.Phase == MainPhase.Gathering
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
        if (_availabilityKnown && (CanSupplyGroup() || CanRecoverGroup())) _preparationWaitStarted = null;
        Expire(now, actions);
        if (IsTerminal) return;
        foreach (var round in _rounds.Values.ToArray()) AdvanceRound(round, now, actions);
        Expire(now, actions);
        foreach (var uid in _mainUids)
        {
            var previous = _mains[uid];
            if (previous.Phase != MainPhase.Settled || _rounds.ContainsKey(previous.RoundId)) continue;
            if (previous.ResetAfterRelease)
            {
                ClearMainAfterReset(previous, actions);
                continue;
            }
            if (previous.ResumeAfterRelease)
            {
                // 本机在派工与接管之间先接了普通人工任务。保留原轮供释放投影，沿原报名与选项接回。
                _previousMains.Add(previous with { ResumeAfterRelease = false });
                PutMain(previous with
                {
                    Phase = MainPhase.Waiting, RoundId = "", RoundNumber = 0, Reason = "", ResumeAfterRelease = false,
                    RequestedEndOutcome = Outcome.None, Outcome = Outcome.None
                });
                if (previous.Manual) InsertManualMain(uid, previous.ManualOrder);
                else
                {
                    var index = _queue.FindIndex(next => !_mains[next].Manual && (_mains[next].Deferred
                        || Array.IndexOf(_mainUids, next) > Array.IndexOf(_mainUids, uid)));
                    _queue.Insert(index < 0 ? _queue.Count : index, uid);
                }
                continue;
            }
            if (previous.RetryAfterRelease is not { } retry) continue;
            if (retry.OnlineAfterCancel is not { } wholesale)
            {
                QueueManualMain(uid, retry, actions, previous.ManualOrder);
                continue;
            }
            _previousMains.Add(previous with { RetryAfterRelease = null });
            PutMain(new(uid) { Registered = true, Available = previous.Available, Wholesale = wholesale,
                DeferForManualWork = previous.DeferForManualWork });
            // 新的明确上线承接被取消的实际轮次，让仍在等待首次上线的自动项继续等候。
            var nextAutomatic = _queue.FindIndex(next => !_mains[next].Manual);
            _queue.Insert(nextAutomatic < 0 ? _queue.Count : nextAutomatic, uid);
        }
        foreach (var uid in _queue.Where(uid => _mains[uid] is
            { Manual: false, Registered: true, Wholesale: Wholesale.B, DeferForManualWork: false }).ToArray())
            SettleMain(uid, Outcome.SkippedWholesaleB, "wholesale_extra_b", true, actions);
        FinishBatch(actions);
        if (IsTerminal || !_availabilityKnown) return;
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
            // 让当前无法接管的在线请求保留原位；已顺延的离线候选也不再从头等一次。
            var next = _queue.FirstOrDefault(uid => !WaitingOnExecutor(uid) && (!_mains[uid].Deferred || MainReady(uid)));
            if (next is null)
            {
                ClearSelection();
                _preparationWaitStarted = null;
                if (OnlyOnlineWaitRemains)
                {
                    _finalWaitStarted ??= now;
                    if (OnlyDeferredOfflineMainsRemain) FinalWaitConfirmationId ??= Guid.NewGuid().ToString("N");
                    else FinalWaitConfirmationId = null;
                    ExpireFinalWait(now, actions);
                }
                else ClearFinalWait();
                return;
            }
            ClearFinalWait();
            var group = FreeGroup();
            if (group.Length < 3 && _rounds.Count != 0 && (CanSupplyGroup() || !_queue.Any(MainReady)))
            {
                // 等正常交棒。不能因为别组仍在进行就让已证实的全池缺员永远不计时。
                ClearSelection();
                _preparationWaitStarted = null;
                return;
            }
            if (_selectedMainUid != next)
            {
                _selectedMainUid = next;
                _mainWaitStarted = _mains[next].OnlineWaitStarted;
            }
            if (!MainReady(next))
            {
                _preparationWaitStarted = null;
                _mainWaitStarted ??= now;
                if (_mains[next].OnlineWaitStarted == null) PutMain(_mains[next] with { OnlineWaitStarted = _mainWaitStarted });
                if (!Due(_mainWaitStarted, _waits.MainOnlineWaitSeconds, now)) return;
                Defer(next, actions);
                continue;
            }
            _mainWaitStarted = null;
            if (_mains[next].OnlineWaitStarted != null) PutMain(_mains[next] with { OnlineWaitStarted = null });
            if (group.Length < 3)
            {
                if (CanRecoverGroup())
                {
                    _preparationWaitStarted = null;
                    return; // 之前已受理的占位或本次登记正在恢复，保留所有可接续的主号。
                }
                _preparationWaitStarted ??= now;
                if (Due(_preparationWaitStarted, _waits.HolderPreparationWaitSeconds, now)) CloseForMissingHolders(actions);
                return;
            }
            StartRound(next, group, now, actions);
        }
        ClearWaits();
    }
}
