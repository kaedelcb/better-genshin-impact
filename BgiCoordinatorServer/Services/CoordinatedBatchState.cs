namespace BgiCoordinatorServer.Services;

public sealed record CoordinatedCompletionAction(string Policy, string TaskType, string TaskName, int Priority,
    string StartMode = "default", string StartTaskId = "", string StartTaskName = "",
    string ConfigRevision = "", string WorkflowId = "",
    string TargetName = "", string TargetRoomCode = "", bool RunAfterSwitch = false, string ActionRevision = "", bool DirectOnline = false)
{
    // 只验证传输合同；房间身份、目录、节点与修订仍须由该成员本地执行端核对。
    public bool IsValid()
    {
        if (DirectOnline && (Policy != "switchRoom" || RunAfterSwitch)
            || Policy is not ("resume" or "stop" or "runSpecified" or "switchRoom")
            || TaskType is not ("group" or "onedragon" or "workflow")
            || TaskName is null || TaskName.Length > 1024
            || StartMode is not ("default" or "beginning" or "node")
            || StartTaskId is null || StartTaskId.Length > 1024
            || StartTaskName is null || StartTaskName.Length > 1024
            || ConfigRevision is null || ConfigRevision.Length > 1024
            || WorkflowId is null || WorkflowId.Length > 1024) return false;
        if (Policy == "switchRoom")
        {
            if (string.IsNullOrWhiteSpace(TargetName) || TargetName.Length > 1024
                || string.IsNullOrWhiteSpace(TargetRoomCode) || TargetRoomCode.Length > 1024
                || ActionRevision is not { Length: 67 } || !ActionRevision.StartsWith("v1:", StringComparison.Ordinal)
                || !ActionRevision[3..].All(Uri.IsHexDigit)) return false;
            if (!RunAfterSwitch) return true;
            if (StartMode == "default") return false;
        }
        else if (Policy != "runSpecified") return true;
        if (string.IsNullOrWhiteSpace(TaskName)) return false;
        if (TaskType == "workflow" ? string.IsNullOrWhiteSpace(WorkflowId) : WorkflowId.Length > 0) return false;
        return StartMode switch
        {
            "default" => TaskType != "workflow" && StartTaskId.Length == 0 && StartTaskName.Length == 0 && ConfigRevision.Length == 0,
            "beginning" => !string.IsNullOrWhiteSpace(ConfigRevision) && StartTaskId.Length == 0 && StartTaskName.Length == 0,
            "node" => !string.IsNullOrWhiteSpace(ConfigRevision) && !string.IsNullOrWhiteSpace(StartTaskId)
                && !string.IsNullOrWhiteSpace(StartTaskName),
            _ => false
        };
    }

    internal static bool MatchesRoomSwitchConfirmation(CoordinatedCompletionAction? confirmed, CoordinatedCompletionAction? actual)
    {
        if (confirmed?.Policy != "switchRoom" && actual?.Policy != "switchRoom") return true;
        // 显示名可改；冻结的目标身份、后继任务和修订不能变。
        return confirmed?.Policy == "switchRoom" && actual?.Policy == "switchRoom"
            && confirmed.IsValid() && actual.IsValid()
            && (confirmed with { TargetName = "" }) == (actual with { TargetName = "" });
    }
}

public sealed record CoordinatedBatchBinding(string Name, string Type);
public sealed record CoordinatedBatchMemberSnapshot(string Uid, string Stage, string Reason)
{
    public string Result { get; init; } = "";
    public bool HoeingFinished { get; init; }
    public bool CompletionWaitReleased { get; init; }
}

public sealed record CoordinatedBatchSnapshot(string BatchId, int Generation, int Index, int Attempt,
    long Revision, string Phase, string Reason)
{
    public string Protocol { get; init; } = "hoeing.start.v2";
    public string Source { get; init; } = "online";
    public string RequestId { get; init; } = "";
    public string QuickCommandKey { get; init; } = "";
    public IReadOnlyList<string> ParticipantUids { get; init; } = [];
    public IReadOnlyDictionary<string, int> IntentGenerations { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, IReadOnlyList<CoordinatedBatchBinding>> Bindings { get; init; }
        = new Dictionary<string, IReadOnlyList<CoordinatedBatchBinding>>();
    public IReadOnlyDictionary<string, CoordinatedCompletionAction> ConfirmedCompletionActions { get; init; }
        = new Dictionary<string, CoordinatedCompletionAction>();
    public IReadOnlyList<CoordinatedBatchMemberSnapshot> Members { get; init; } = [];
    public IReadOnlyList<string> MissingRegistrationUids { get; init; } = [];
    public bool UseCompletionActions { get; init; }
    public bool StateContinuation { get; init; }
    public bool PriorityRecovery { get; init; }
    public bool EarlyHoeingCompletion { get; init; }
    public bool CleanupComplete { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionRulesJson { get; init; }
    // 只在当前执行端的更新响应中返回，不放入房间广播或历史快照。
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RestartProof { get; init; }
}

public sealed record CoordinatedBatchResetResult
{
    public string ResetId { get; init; } = "";
    public bool OnlineAfterReset { get; init; }
    public bool Found { get; init; }
    public string BatchId { get; init; } = "";
    public int Generation { get; init; }
    public string Phase { get; init; } = "none";
    public string Reason { get; init; } = "";
    public IReadOnlyList<string> TargetUids { get; init; } = [];
    public IReadOnlyList<string> MissingRegistrationUids { get; init; } = [];
}

/// <summary>控制房间拥有开始、全队推进与清理权限；调用者串行访问。</summary>
public sealed class CoordinatedBatchState
{
    private sealed class Member(DateTime now)
    {
        public string Token = "";
        public string Result = "";
        public string Stage = "pending";
        public string Reason = "";
        public bool HadLocalTaskError;
        public bool HoeingFinished;
        public bool CompletionWaitReleased;
        public bool DepartedForBgiSwitch;
        public string ResetId = "";
        public bool ResetCleanupPending;
        public DateTime LastSeen = now;
        public DateTime LastRegistrationReplay;
    }
    private static bool HasEndedCurrentItem(Member member)
        => member.Result is "succeeded" or "local_tasks_failed";

    private readonly Dictionary<string, Member> _members;
    private readonly DateTime _created;
    private DateTime _phaseStarted;
    private string? _layout;
    private int _count;
    private bool _completedWithRunningTail;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<CoordinatedBatchBinding>> _bindings;
    private readonly IReadOnlyDictionary<string, int> _intentGenerations;
    private readonly IReadOnlyDictionary<string, string> _executorInstances;
    private readonly IReadOnlyDictionary<string, CoordinatedCompletionAction> _confirmedCompletionActions;
    public string BatchId { get; private init; } = Guid.NewGuid().ToString("N");
    internal string RequestLookupKey { get; init; } = "";
    internal string? ExecutionRulesJson { get; init; }
    private readonly Dictionary<string, int> _restartEligibleItems = new(StringComparer.Ordinal);

    internal bool CanIssueRestartProof(string uid, int index, int attempt)
    {
        if (!PriorityRecovery || QuickCommandKey.Length != 0 || index != Index || attempt != Attempt
            || Phase is not ("preparing" or "takeover" or "running") || RequestLookupKey.Length == 0
            || !_bindings.TryGetValue(uid, out var items) || index >= items.Count || items[index].Type != "group")
            return false;
        _restartEligibleItems[uid] = index;
        return Phase == "running" && _members.All(p => _restartEligibleItems.GetValueOrDefault(p.Key, -1) == index
            && p.Value.Stage == "takeoverConfirmed" && p.Value.Result == "" && !p.Value.HoeingFinished
            && !p.Value.HadLocalTaskError); // 不以新批次覆盖前序普通任务的错误记录。
    }

    // 仅由服务端核准原班成员后调用。保持原项和尝试号，后续仍由 Apply 等待退出并推进。
    internal static CoordinatedBatchState ReattachRunning(CoordinatedBatchSnapshot original, string requestKey,
        IReadOnlyDictionary<string, string> instances, IReadOnlyDictionary<string, string> tokens, DateTime now)
    {
        var batch = new CoordinatedBatchState(original.Generation, original.ParticipantUids, now, original.Source,
            original.RequestId, original.Bindings, original.IntentGenerations, instances, original.UseCompletionActions,
            priorityRecovery: true, confirmedCompletionActions: original.ConfirmedCompletionActions,
            earlyHoeingCompletion: original.EarlyHoeingCompletion)
        {
            RequestLookupKey = requestKey, BatchId = original.BatchId, Index = original.Index,
            Attempt = original.Attempt, Revision = original.Revision, Phase = "running", ExecutionRulesJson = original.ExecutionRulesJson
        };
        foreach (var (uid, member) in batch._members)
        {
            member.Token = tokens[uid];
            member.Stage = "takeoverConfirmed";
            batch._restartEligibleItems[uid] = original.Index;
        }
        return batch;
    }
    public int Generation { get; }
    public string Source { get; }
    public string RequestId { get; }
    public string QuickCommandKey { get; }
    public bool UseCompletionActions { get; }
    public bool StateContinuation { get; }
    public bool PriorityRecovery { get; }
    public bool EarlyHoeingCompletion { get; }
    public int Index { get; private set; }
    public int Attempt { get; private set; }
    public long Revision { get; private set; }
    public string Phase { get; private set; } = "registering";
    public string Reason { get; private set; } = "";
    public bool ExecutionEnded => Phase is "completed" or "aborted";
    public bool IsTerminal => ExecutionEnded && _members.Values.All(IsMemberSettled);
    public IReadOnlyList<string> ParticipantUids => _members.Keys.ToArray();

    internal void RecordBgiRoomDeparture(string uid, string instanceId)
    {
        if (MatchesExecutor(uid, instanceId) && _members.TryGetValue(uid, out var member)
            && member.Stage == "cleaned" && !member.ResetCleanupPending)
            member.DepartedForBgiSwitch = true;
    }

    internal bool BlocksAdmissionInOtherRoom(string uid) => _members.TryGetValue(uid, out var member)
        && (!member.DepartedForBgiSwitch || member.ResetCleanupPending);

    internal bool HasUnsettledParticipant(string uid) => _members.TryGetValue(uid, out var member)
        && (member.ResetCleanupPending || member.Stage != "cleaned" && (!ExecutionEnded || !member.CompletionWaitReleased));

    private static bool IsMemberSettled(Member member) => !member.ResetCleanupPending
        && (member.Stage == "cleaned" || member.CompletionWaitReleased);

    public CoordinatedBatchState(int generation, IEnumerable<string> uids, DateTime now,
        string source = "online", string requestId = "",
        IReadOnlyDictionary<string, IReadOnlyList<CoordinatedBatchBinding>>? bindings = null,
        IReadOnlyDictionary<string, int>? intentGenerations = null,
        IReadOnlyDictionary<string, string>? executorInstances = null,
        bool useCompletionActions = false, string quickCommandKey = "", bool stateContinuation = false, bool priorityRecovery = false,
        IReadOnlyDictionary<string, CoordinatedCompletionAction>? confirmedCompletionActions = null, bool earlyHoeingCompletion = false)
    {
        Generation = generation;
        Source = source;
        RequestId = requestId;
        QuickCommandKey = quickCommandKey;
        UseCompletionActions = useCompletionActions;
        StateContinuation = stateContinuation || priorityRecovery;
        PriorityRecovery = priorityRecovery;
        EarlyHoeingCompletion = earlyHoeingCompletion && priorityRecovery && quickCommandKey.Length == 0;
        _created = _phaseStarted = now;
        _members = uids.Distinct(StringComparer.Ordinal).ToDictionary(u => u, _ => new Member(now), StringComparer.Ordinal);
        if (_members.Count is < 1 or > 4 || _members.Keys.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Invalid fixed batch roster");
        _bindings = bindings?.ToDictionary(p => p.Key,
            p => (IReadOnlyList<CoordinatedBatchBinding>)p.Value.ToArray(), StringComparer.Ordinal)
            ?? new Dictionary<string, IReadOnlyList<CoordinatedBatchBinding>>();
        _intentGenerations = intentGenerations?.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, int>();
        _executorInstances = executorInstances?.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, string>();
        _confirmedCompletionActions = new System.Collections.ObjectModel.ReadOnlyDictionary<string, CoordinatedCompletionAction>(
            confirmedCompletionActions?.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, CoordinatedCompletionAction>());
        if (QuickCommandKey.Length > 0)
        {
            if (_bindings.Count != _members.Count || _members.Keys.Any(uid =>
                    !_bindings.TryGetValue(uid, out var items) || items.Count != 1
                    || items[0].Type is not ("group" or "onedragon") || string.IsNullOrWhiteSpace(items[0].Name)))
                throw new ArgumentException("Invalid quick command bindings");
            _count = 1;
        }
        else if (_bindings.Count > 0)
        {
            _layout = string.Join(",", _bindings[_members.Keys.First()].Select(i => i.Type));
            _count = _bindings[_members.Keys.First()].Count;
        }
    }

    public bool MatchesExecutor(string uid, string instanceId)
        => !_executorInstances.TryGetValue(uid, out var expected) || expected == instanceId;

    internal CoordinatedBatchSnapshot? TryReplayRegistration(string uid, string instanceId, DateTime now)
    {
        if (!_members.TryGetValue(uid, out var member) || !MatchesExecutor(uid, instanceId)
            || now - member.LastRegistrationReplay < TimeSpan.FromSeconds(10)) return null;
        var pendingRegistration = Phase == "registering" && member.Stage == "pending";
        // A same-instance assistant may reconnect while its BGI or disk checkpoint is
        // temporarily unavailable. Replay the existing batch to that member, including
        // unacknowledged local completion. A live batch heartbeat needs no extra replay.
        if (!pendingRegistration && !(PriorityRecovery && member.Stage != "cleaned"
            && member.Token.Length > 0 && now - member.LastSeen >= TimeSpan.FromSeconds(10))) return null;
        member.LastRegistrationReplay = now;
        return Snapshot();
    }

    public CoordinatedBatchSnapshot Snapshot() => new(BatchId, Generation, Index, Attempt, Revision, Phase, Reason)
    {
        Source = Source,
        RequestId = RequestId,
        QuickCommandKey = QuickCommandKey,
        ParticipantUids = ParticipantUids,
        IntentGenerations = _intentGenerations,
        Bindings = _bindings,
        ConfirmedCompletionActions = _confirmedCompletionActions,
        UseCompletionActions = UseCompletionActions,
        StateContinuation = StateContinuation,
        PriorityRecovery = PriorityRecovery,
        EarlyHoeingCompletion = EarlyHoeingCompletion,
        Members = _members.Select(p => new CoordinatedBatchMemberSnapshot(p.Key, p.Value.Stage, p.Value.Reason)
        { Result = p.Value.Result, HoeingFinished = p.Value.HoeingFinished, CompletionWaitReleased = p.Value.CompletionWaitReleased }).ToArray(),
        MissingRegistrationUids = Reason == "registration_timeout"
            ? _members.Where(p => p.Value.Token.Length == 0).Select(p => p.Key).ToArray() : [],
        CleanupComplete = IsTerminal,
        ExecutionRulesJson = ExecutionRulesJson,
    };

    public void Abort(string reason)
    {
        // Some final groups may still be running after the hoeing barrier opens.
        if (ExecutionEnded && !(Phase == "completed" && _completedWithRunningTail && !IsTerminal
            && reason is "user_stop_all" or "manual_reset")) return;
        Phase = "aborted";
        Reason = reason;
        // 未登记成员没有获得接管权；迟到通知只能读到终态，不能再执行准备或接管。
        foreach (var member in _members.Values.Where(m => m.Token.Length == 0)) member.Stage = "cleaned";
        Revision++;
    }

    internal bool CanYieldToManualStart => Source == "online" && Phase == "registering";

    internal void YieldRegistrationToManualStart()
    {
        if (!CanYieldToManualStart) throw new InvalidOperationException("previous_batch_active");
        Abort("manual_start_superseded");
        // No member receives preparation or takeover permission while registration is open.
        foreach (var member in _members.Values) member.Stage = "cleaned";
    }

    internal void CancelBegin()
    {
        if (IsTerminal || Reason is "manual_reset" or "user_stop_all" or "begin_cancelled") return;
        if (!ExecutionEnded) Abort("begin_cancelled");
        else
        {
            // Explicit cancellation also revokes retained post-task responsibility.
            // Keep member results and every outstanding physical-reset receipt intact.
            Phase = "aborted";
            Reason = "begin_cancelled";
            Revision++;
        }
    }

    public void CheckTimeout(DateTime now)
    {
        // Elapsed server time cannot prove that the original BGI request failed or exited.
        // Explicit stop/reset still calls Abort and fences every late report.
        if (ExecutionEnded || StateContinuation) return;
        if (Phase == "registering" && now - _created > TimeSpan.FromMinutes(3)) Abort("registration_timeout");
        else if (Phase == "preparing" && now - _phaseStarted > TimeSpan.FromMinutes(3)) Abort("preparation_timeout");
        else if (Phase == "takeover" && now - _phaseStarted > TimeSpan.FromSeconds(90)) Abort("takeover_timeout");
        else if (Phase == "stopping" && now - _phaseStarted > TimeSpan.FromSeconds(90)) Abort("cleanup_timeout");
        else if ((Phase is "running" or "stopping") && _members.Values.Any(m => !HasEndedCurrentItem(m) && now - m.LastSeen > TimeSpan.FromSeconds(90)))
            Abort("participant_lease_expired");
    }

    // 仅解除已完成共同锄地后的服务端等待，不伪造该成员的停止、成功或物理清理回执。
    internal bool ReleaseOfflineCompletionWait(string uid)
    {
        if (Phase != "completed" || !_members.TryGetValue(uid, out var member))
            return false;
        if (member.Stage == "cleaned") return true;
        if (member.HoeingFinished && !HasEndedCurrentItem(member)) return false;
        if (!member.CompletionWaitReleased)
        {
            member.CompletionWaitReleased = true;
            Revision++;
        }
        return true;
    }

    // reset is a fresh physical-cleanup barrier, independent of old stage/token/post-task waits.
    // A newer reset supersedes only the targeted members' receipts, never other members' waits.
    internal void BeginResetCleanup(string resetId, IReadOnlyList<string> targetUids,
        IReadOnlyCollection<string> onlineTargetUids)
    {
        Abort("manual_reset");
        foreach (var uid in targetUids)
        {
            if (!_members.TryGetValue(uid, out var member)) continue;
            member.ResetId = resetId;
            // Offline commands are not queued or executed. Do not recreate a wait
            // already released by the offline-completion contract. Existing unknown
            // execution or an earlier physical-reset wait remains outstanding.
            if (onlineTargetUids.Contains(uid)) member.ResetCleanupPending = true;
        }
        Revision++;
    }

    internal bool MatchesResetCleanup(string uid, string resetId)
        => _members.TryGetValue(uid, out var member) && member.ResetId == resetId;

    public CoordinatedBatchSnapshot ConfirmResetCleaned(string uid, string resetId)
    {
        if (!ExecutionEnded || !_members.TryGetValue(uid, out var member) || member.ResetId != resetId)
            throw new InvalidOperationException("batch_reset_cleanup_not_authorized");
        if (member.ResetCleanupPending)
        {
            member.ResetCleanupPending = false;
            member.Stage = "cleaned";
            Revision++;
        }
        return Snapshot();
    }

    public CoordinatedBatchSnapshot Apply(string uid, string token, string batchId, string layout,
        int index, int attempt, string result, DateTime now, string stage = "", string reason = "")
    {
        if (!_members.TryGetValue(uid, out var member)) throw new InvalidOperationException("batch_not_participant");
        if (string.IsNullOrWhiteSpace(token) || token.Length > 128) throw new InvalidOperationException("batch_token");
        if (batchId != BatchId) throw new InvalidOperationException("batch_identity");
        if (member.Token.Length > 0 && member.Token != token) throw new InvalidOperationException("batch_participant_token_mismatch");
        if (reason.Length > 512) throw new InvalidOperationException("batch_reason");
        if (result is not ("" or "succeeded" or "failed" or "stopped" or "cancelled" or "unknown" or "preparation_failed" or "takeover_failed" or "local_failed" or "local_tasks_failed" or "hoeing_finished"))
            throw new InvalidOperationException("batch_result");
        if (stage == "roomSwitchCleaned")
        {
            if (member.Token != token || result.Length != 0) throw new InvalidOperationException("batch_switch_cleanup_not_authorized");
            if (Phase == "running" && Index == _count - 1 && HasEndedCurrentItem(member))
            {
                // The last local result is already recorded. Peers may finish their own work.
                if (!member.ResetCleanupPending && member.Stage != "cleaned") { member.Stage = "cleaned"; Revision++; }
                return Snapshot();
            }
            // A fixed-roster round that still needs this executor cannot advance without it.
            Abort("participant_room_switch:" + uid);
            stage = "cleaned";
        }
        if (stage is not ("" or "registered" or "prepared" or "takeoverConfirmed" or "cleaned"))
            throw new InvalidOperationException("batch_stage");
        CheckTimeout(now);
        if (ExecutionEnded)
        {
            // The final binding may report its actual exit after teammates have started their own follow-up.
            if (Phase == "completed" && member.Token == token && member.HoeingFinished
                && index == Index - 1 && attempt == Attempt && !HasEndedCurrentItem(member)
                && result is "succeeded" or "local_tasks_failed")
            {
                member.Result = result;
                member.Reason = reason;
                Revision++;
            }
            if (stage == "cleaned" && !member.ResetCleanupPending && member.Token == token && member.Stage != "cleaned")
            { member.Stage = "cleaned"; Revision++; }
            return Snapshot();
        }
        if (stage == "cleaned") throw new InvalidOperationException("batch_cleanup_before_terminal");
        if (layout.Length is < 1 or > 1024 || layout.Split(',').Any(x => x is not ("group" or "onedragon")))
            throw new InvalidOperationException("batch_layout");
        var expectedLayout = QuickCommandKey.Length > 0
            ? string.Join(",", _bindings[uid].Select(i => i.Type)) : _layout;
        if (expectedLayout != null && expectedLayout != layout)
        {
            member.Token = token;
            member.Stage = "registered";
            Abort("batch_layout_mismatch:" + uid);
            return Snapshot();
        }
        if (QuickCommandKey.Length == 0)
        {
            _layout ??= layout;
            _count = layout.Split(',').Length;
        }
        if (member.Token.Length == 0)
        {
            if (stage != "registered") throw new InvalidOperationException("batch_registration_required");
            member.Token = token;
            member.Stage = "registered";
            Revision++;
        }
        member.LastSeen = now;
        if ((Phase is "running" or "stopping") && (index != Index || attempt != Attempt)) return Snapshot();
        // A confirmed result belongs to this item/attempt, not to the continued life of its BGI process.
        // Explicit room stop/reset still call Abort directly; late telemetry cannot revoke success.
        if (HasEndedCurrentItem(member) && result.Length > 0 && result != member.Result)
        {
            if (reason.Length > 0 && member.Reason != reason) { member.Reason = reason; Revision++; }
            return Snapshot();
        }
        if (StateContinuation && result == "unknown")
        {
            // Keep the same item/attempt pending until its actual queue result is known.
            // A missed observation cannot replace an already known terminal failure/stop.
            if (member.Result is "failed" or "stopped") return Snapshot();
            if (member.Result != result || member.Reason != reason)
            { member.Result = result; member.Reason = reason; Revision++; }
            return Snapshot();
        }
        if (StateContinuation && result.Length == 0 && reason.Length > 0 && member.Reason != reason)
        { member.Reason = reason; Revision++; }
        if (result == "local_tasks_failed" && Phase is not ("running" or "stopping"))
            throw new InvalidOperationException("batch_not_started");
        // A failed joint item may be retried only after every original member has exited.
        // Completed earlier indices are never revisited. Explicit cancellation still aborts.
        if (PriorityRecovery && result == "local_failed") result = "failed";
        if (result == "local_failed")
        {
            member.Result = result;
            member.Reason = reason;
            Abort($"participant_local_failed:{uid}:{Phase}" + (reason.Length > 0 ? ":" + reason : ""));
            return Snapshot(); // Completed native work must never be replayed as a whole-group recovery.
        }
        if (result is "cancelled" or "unknown" or "preparation_failed" or "takeover_failed")
        {
            member.Reason = reason;
            Abort($"participant_{result}:{uid}:{Phase}" + (reason.Length > 0 ? ":" + reason : ""));
            return Snapshot();
        }
        if (Phase is "registering" or "preparing" or "takeover")
        {
            if (result.Length > 0) throw new InvalidOperationException("batch_not_started");
            if (stage == "prepared" && member.Stage == "registered")
            {
                if (Phase == "takeover") throw new InvalidOperationException("batch_preparation_phase");
                member.Stage = "prepared";
                if (StateContinuation) { member.Result = ""; member.Reason = ""; }
                Revision++;
            }
            if (stage == "takeoverConfirmed" && member.Stage != "takeoverConfirmed")
            {
                if (Phase != "takeover" || member.Stage != "prepared") throw new InvalidOperationException("batch_takeover_not_authorized");
                member.Stage = "takeoverConfirmed";
                if (StateContinuation) { member.Result = ""; member.Reason = ""; }
                Revision++;
            }
            if (Phase == "registering" && _members.Values.All(m => m.Token.Length > 0)) SetPhase("preparing", now);
            if (Phase == "preparing" && _members.Values.All(m => m.Stage == "prepared")) SetPhase("takeover", now);
            if (Phase == "takeover" && _members.Values.All(m => m.Stage == "takeoverConfirmed")) SetPhase("running", now);
            return Snapshot();
        }
        // 旧项/旧attempt回执不能污染后继项。重复准备消息也不能回退状态。
        if (index != Index || attempt != Attempt) return Snapshot();
        if (result == "hoeing_finished")
        {
            if (!EarlyHoeingCompletion || Index != _count - 1 || _bindings[uid][Index].Type != "group")
                throw new InvalidOperationException("batch_hoeing_finish_not_authorized");
            if (Phase == "running" && !member.HoeingFinished)
            {
                member.HoeingFinished = true;
                Revision++;
            }
        }
        else if (result.Length > 0)
        {
            if (StateContinuation && member.Result == "unknown")
            { member.Result = ""; member.Reason = ""; }
            if (member.Result.Length > 0 && member.Result != result)
            { Abort("conflicting_terminal_result"); return Snapshot(); }
            if (result == "stopped" && Phase != "stopping") { Abort("unexpected_stop"); return Snapshot(); }
            if (result == "local_tasks_failed" && member.Result != result) Revision++;
            member.Result = result;
            if (result == "local_tasks_failed")
            {
                member.Reason = reason;
                if (!member.HoeingFinished) member.HadLocalTaskError = true;
            }
            if (result == "failed" && Phase == "running")
            {
                if (!PriorityRecovery && _members.Values.Any(HasEndedCurrentItem))
                {
                    Abort("participant_failed_after_peer_completed:" + uid);
                    return Snapshot();
                }
                Reason = "participant_failed:" + uid;
                SetPhase("stopping", now);
            }
        }
        if (Phase == "running" && _members.Values.All(m => HasEndedCurrentItem(m) || m.HoeingFinished))
        {
            var localFailures = _members.Where(p => p.Value.Result == "local_tasks_failed").Select(p => p.Key).ToArray();
            if (localFailures.Length > 0 && !StateContinuation)
            {
                // Every participant has exited this item. Do not cancel peers to obtain this boundary,
                // invent success, replay completed hoeing, or advance to a later binding.
                Abort("local_tasks_failed:" + string.Join(",", localFailures));
                return Snapshot();
            }
            _completedWithRunningTail = Index == _count - 1 && !_members.Values.All(HasEndedCurrentItem);
            Index++;
            if (!_completedWithRunningTail) Attempt = 0;
            if (Index < _count)
                foreach (var m in _members.Values) m.Result = "";
            if (StateContinuation && Index == _count)
            {
                var errors = _members.Where(p => p.Value.HadLocalTaskError).Select(p => p.Key).ToArray();
                if (errors.Length > 0) Reason = "completed_with_task_errors:" + string.Join(",", errors);
            }
            SetPhase(Index == _count ? "completed" : "running", now);
        }
        else if (Phase == "stopping" && _members.Values.All(m => m.Result.Length > 0
                     && (!StateContinuation || m.Result != "unknown")))
        {
            if (_members.Values.Any(m => m.Stage == "cleaned") || !PriorityRecovery && _members.Values.Any(HasEndedCurrentItem))
            {
                Abort("partial_completion_no_replay");
                return Snapshot();
            }
            if (!PriorityRecovery && Attempt >= 1) Abort("recovery_budget_exhausted");
            else
            {
                Attempt++;
                foreach (var m in _members.Values)
                {
                    m.Result = "";
                    m.HoeingFinished = false;
                }
                Reason = "shared_recovery";
                SetPhase("running", now);
            }
        }
        return Snapshot();
    }

    private void SetPhase(string phase, DateTime now)
    {
        Phase = phase;
        _phaseStarted = now;
        Revision++;
    }
}
