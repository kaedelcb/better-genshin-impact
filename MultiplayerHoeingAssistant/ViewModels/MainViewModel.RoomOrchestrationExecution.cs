using System.IO;
using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private const string RoomOrchestrationIntentPrefix = "room-orch-";
    private static readonly TimeSpan RoomOrchestrationSignalLifetime = TimeSpan.FromMinutes(2);
    private static readonly string RoomOrchestrationExecutionPath = Path.Combine(AssistantDataDirectory.Root,
        "room-orchestration", AssistantInstanceScope.CurrentSuffix + ".execution.json");

    private sealed record PurchaseTransition(DateTimeOffset At, string SwitchState, string PostState, string? ReasonCode,
        string Message, bool SubmitAttempted, string? JobId, string? RunId);

    // 执行身份独立于展示。只接续有明确未发送证据的步骤；已发送的按原编号核对。
    private sealed record RoomOrchestrationExecutionRecord(RoomOrchestrationRoomKey Source, string BatchId,
        int Generation, string IntentId, TaskConflictPolicySettings Policy, BgiEpoch Epoch, long StopVersion,
        long IntentTimestamp, long ReleaseBoundaryUtc, string SourceContext, string SourceIdentity)
    {
        public string SwitchState { get; init; } = "waiting";
        public string PostState { get; init; } = Policy.RoomSwitch?.HasPostAction == true ? "pending" : "none";
        public string Message { get; init; } = "本机清理已确认，等待原房间收尾";
        public string? TargetIdentity { get; init; }
        public string? CutoverIdentity { get; init; }
        public long CommittedAtUtc { get; init; }
        public bool SubmitAttempted { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? PurchaseSuccessorRetryBlockedReason { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ConfirmedLeaveRequestId { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public PurchaseTransition? FirstFailure { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public PurchaseTransition[]? Transitions { get; init; }
        public string? JobId { get; init; }
        public string? RunId { get; init; }
        public string? WireRunId { get; init; }
        public bool OnlineRevoked { get; init; }
        public int OnlineGeneration { get; init; }
        // Null is a legacy/unknown write boundary; only a persisted false proves no send.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? DirectOnlineSendAttempted { get; init; }
        public long OnlineTriggeredAtUtc { get; init; }
        public string? OnlineJobId { get; init; }
        public string? OnlineSubmissionKey { get; init; }
        public string? OnlineWorkflowRunId { get; init; }
        public bool OnlineConfirmed { get; init; }
        public bool ResultAcknowledged { get; init; }
        public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
        public long Revision { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsArtifactsPurchase { get; init; }
        public RoomSwitchCompletion Target => Policy.RoomSwitch!;
    }

    private sealed record RoomOrchestrationCutoff(RoomOrchestrationRoomKey Target, BgiEpoch Epoch, long AtUtc, int Generation);
    private sealed record RoomOrchestrationExecutionFile(RoomOrchestrationCutoff? Cutoff, RoomOrchestrationExecutionRecord[] Records,
        RoomOrchestrationCutoff? PreviousCutoff = null);
    private sealed class RoomOrchestrationIntent(string id, CommandExecutor owner)
    {
        internal string Id { get; } = id;
        internal CommandExecutor Owner { get; } = owner;
        internal CancellationTokenSource Lifetime { get; } = new();
        internal string CancellationReason { get; set; } = "编排等待已超时，已撤销未提交的接续";
        internal bool SuspendForShutdown { get; set; }
    }
    private readonly object _roomOrchestrationExecutionGate = new();
    private readonly Dictionary<string, RoomOrchestrationExecutionRecord> _roomOrchestrationExecutions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _roomOrchestrationSubmitGate = new(1, 1);
    private readonly SemaphoreSlim _roomOrchestrationOnlineGate = new(1, 1);
    private RoomOrchestrationIntent? _pendingRoomOrchestration;
    private RoomOrchestrationCutoff? _roomOrchestrationCutoff;
    private RoomOrchestrationCutoff? _previousRoomOrchestrationCutoff;
    private bool _roomOrchestrationExecutionLoaded;
    private bool _roomOrchestrationExecutionUnreadable;
    private long _roomOrchestrationUnreadableAtUtc;

    private RoomOrchestrationCutoff? CurrentRoomOrchestrationCutoffLocked()
    {
        var key = GetRoomOrchestrationKey(_config?.ActiveRoomProfile);
        if (key is null) return null;
        if (_roomOrchestrationCutoff?.Target == key) return _roomOrchestrationCutoff;
        return _previousRoomOrchestrationCutoff?.Target == key ? _previousRoomOrchestrationCutoff : null;
    }

    private void LoadRoomOrchestrationExecution()
    {
        RoomOrchestrationExecutionRecord[] interrupted;
        var reconcileCutover = false;
        lock (_roomOrchestrationExecutionGate)
        {
            if (_roomOrchestrationExecutionLoaded) return;
            _roomOrchestrationExecutionLoaded = true;
            try
            {
                if (!File.Exists(RoomOrchestrationExecutionPath)) return;
                var saved = JsonSerializer.Deserialize<RoomOrchestrationExecutionFile>(File.ReadAllText(RoomOrchestrationExecutionPath))
                    ?? throw new InvalidDataException("编排接续记录为空");
                _roomOrchestrationCutoff = saved.Cutoff;
                _previousRoomOrchestrationCutoff = saved.PreviousCutoff;
                foreach (var savedRecord in saved.Records ?? [])
                {
                    var record = savedRecord;
                    if (record.Source is null || record.Policy?.RoomSwitch is not { IsValid: true }
                        || record.Epoch is not { ProcessId: > 0, StartTicksUtc: > 0 } || record.StopVersion < 0
                        || string.IsNullOrWhiteSpace(record.IntentId) || !record.IntentId.StartsWith(RoomOrchestrationIntentPrefix, StringComparison.Ordinal))
                        throw new InvalidDataException("编排接续记录包含无法确认的身份");
                    if (MayRecoverPurchaseQueueRefusal(record) && IsRoomOrchestrationTarget(record, _config, RoomCode)
                        && ClosedPurchaseRefusal(record) is { } refusal)
                        record = ReviseRoomOrchestration(record, RestoreClosedPurchaseSuccessor(record, refusal), refusal);
                    // 只有原离房已确认且从未提交目标就绪，才可从准备目标连接这一步接续。
                    var committedPurchase = IsCommittedPurchaseCutover(record);
                    if (committedPurchase) record = record with { SwitchState = "switched" };
                    var departed = CanResumeDepartedPurchaseSwitch(record);
                    var pendingSwitch = CanResumeUnstartedPurchaseSwitch(record) || departed;
                    var pendingPost = CanResumeUnsentPurchasePost(record);
                    if ((pendingSwitch || pendingPost) && PurchaseSwitchRemaining(record, DateTime.UtcNow.Ticks) <= TimeSpan.Zero)
                    {
                        record = ReviseRoomOrchestration(record, record with
                        {
                            SwitchState = pendingSwitch ? "failed" : record.SwitchState,
                            PostState = pendingPost ? "failed" : record.Target.HasPostAction ? "cancelled" : "none", OnlineRevoked = true,
                            Message = pendingPost ? "已切房，原团购后继等待超时，未提交" : "原团购切房等待超时，未提交目标就绪"
                        }, "timeout");
                    }
                    var switchState = !pendingSwitch && record.SwitchState is ("waiting" or "switching") ? "unknown" : record.SwitchState;
                    var postState = !pendingSwitch && !pendingPost && record.PostState is ("pending" or "queued" or "running")
                        ? "unknown" : record.PostState;
                    reconcileCutover |= committedPurchase || record is { IsArtifactsPurchase: true, OnlineRevoked: true, SwitchState: "cancelled" or "failed" }
                        && HasConfirmedDepartureBeforeReady(record);
                    _roomOrchestrationExecutions.Add(record.IntentId, record with
                    {
                        SwitchState = switchState, PostState = postState,
                        OnlineRevoked = record.OnlineRevoked || !pendingSwitch && switchState != "switched",
                        Message = switchState == "unknown" || postState == "unknown" ? "重启后原接续状态待核对；不会重发" : record.Message
                    });
                }
                if (CurrentRoomOrchestrationCutoffLocked() is { } cutoff)
                    Volatile.Write(ref _roomSwitchCommittedAtUtc, cutoff.AtUtc);
                interrupted = _roomOrchestrationExecutions.Values.ToArray();
            }
            catch (Exception ex)
            {
                _roomOrchestrationExecutionUnreadable = true;
                _roomOrchestrationUnreadableAtUtc = DateTime.UtcNow.Ticks;
                _roomOrchestrationExecutions.Clear();
                System.Diagnostics.Trace.WriteLine("[房间编排] 原接续记录无法读取，禁用新的自动切房与其来源信号：" + ex.Message);
                return;
            }
        }
        if (reconcileCutover && _unconfirmedRoomSwitch != null && !_disposing)
            ClearConfirmedPurchaseRoomSwitchRecord(_unconfirmedRoomSwitch.ReadyAttempted ? "目标房间已确认" : "原团购切房已终止，未提交目标就绪");
        foreach (var latest in interrupted.GroupBy(record => record.Source).Select(group => group.OrderByDescending(record => record.UpdatedAt).First()))
            PublishRoomOrchestrationTransition(latest, begin: true);
        foreach (var record in interrupted)
        {
            if (ShouldObserveRoomOrchestrationPost(record))
                ObserveOnlineTask(Task.Run(() => ObserveRoomOrchestrationPostAsync(record.IntentId)), "重启后核对编排后继原任务");
        }
    }

    private bool IsCommittedPurchaseCutover(RoomOrchestrationExecutionRecord record)
        => record is { IsArtifactsPurchase: true, SwitchState: "switching" or "switched", CommittedAtUtc: > 0, TargetIdentity.Length: > 0 }
            && IsRoomOrchestrationTarget(record, _config, RoomCode)
            && CurrentRoomOrchestrationCutoffLocked() is { } cutoff && cutoff.AtUtc == record.CommittedAtUtc
            && CoordinatedBatchLoop.SameEpoch(cutoff.Epoch, record.Epoch)
            && !_roomSwitchRecordUnreadable
            && (_unconfirmedRoomSwitch == null || _unconfirmedRoomSwitch is { ReadyAttempted: true } pending
                && pending.OrchestrationIntentId == record.IntentId);

    private static bool HasUnwrittenPurchaseDirectOnline(RoomOrchestrationExecutionRecord record)
        => record is { IsArtifactsPurchase: true, Target.DirectOnline: true, SubmitAttempted: false,
            OnlineGeneration: > 0, OnlineTriggeredAtUtc: > 0, DirectOnlineSendAttempted: false, OnlineConfirmed: false,
            OnlineJobId: null, OnlineSubmissionKey: null, OnlineWorkflowRunId: null };

    private static bool HasUnstartedPurchasePost(RoomOrchestrationExecutionRecord record)
        => record.Target.RunAfterSwitch || record.Target.DirectOnline && !record.OnlineConfirmed && record.DirectOnlineSendAttempted != true
            && (record.OnlineGeneration == 0 || HasUnwrittenPurchaseDirectOnline(record));

    private static bool MayRecoverPurchaseQueueRefusal(RoomOrchestrationExecutionRecord record)
        => record is { IsArtifactsPurchase: true, Target.RunAfterSwitch: true, SwitchState: "switched",
            PostState: "pending" or "unknown", SubmitAttempted: true, JobId: null or "", RunId: null,
            OnlineGeneration: 0, OnlineConfirmed: false, ResultAcknowledged: false }
            && record.Policy.SpecifiedTaskType is "group" or "onedragon";

    private static RoomOrchestrationExecutionRecord RestoreClosedPurchaseSuccessor(RoomOrchestrationExecutionRecord record,
        string refusal, string? supersedingReason = null)
    {
        var reason = record.PurchaseSuccessorRetryBlockedReason ?? supersedingReason;
        var revoked = record.OnlineRevoked || reason is not null;
        var failure = refusal switch
        {
            RoomOrchestrationLaunch.PurchaseSuccessorQueueFull => "BGI 队列暂满，原后继未受理",
            "task_busy" => "BGI 正忙，原后继未受理",
            "takeover_conflict" => "BGI 原接管尚未释放，后继未受理",
            "service_unavailable" => "BGI 脚本服务暂不可用，后继未受理",
            _ => "BGI 队列暂不可用，原后继未受理"
        };
        return record with
        {
            SubmitAttempted = false, OnlineRevoked = revoked, PostState = revoked ? "cancelled" : "pending",
            Message = failure + (revoked ? "。" + (reason ?? record.Message) : "，保留原团购后继等待重试")
        };
    }

    private static bool CanResumeUnsentPurchasePost(RoomOrchestrationExecutionRecord record)
        => record is { IsArtifactsPurchase: true, SwitchState: "switched", PostState: "pending", SubmitAttempted: false,
                CommittedAtUtc: > 0, TargetIdentity.Length: > 0, JobId: null or "", RunId: null, WireRunId: null,
                OnlineRevoked: false, ResultAcknowledged: false, PurchaseSuccessorRetryBlockedReason: null }
            && HasUnstartedPurchasePost(record);

    private bool IsOriginalPurchaseSwitchSource(RoomOrchestrationExecutionRecord record)
        => record is { IsArtifactsPurchase: true, CommittedAtUtc: 0, SubmitAttempted: false, OnlineRevoked: false,
                JobId: null, RunId: null, OnlineGeneration: 0, PostState: "pending" or "none" }
            && record.IntentId.StartsWith("room-orch-purchase-", StringComparison.Ordinal)
            && record.Source.ProfileId == record.Target.SourceProfileId && record.Source.RoomCode == record.Target.SourceRoomCode
            && RoomServerAddress.Same(record.Source.ServerUrl, record.Target.SourceServerUrl)
            && !_roomSwitchRecordUnreadable && _config is { } config && config.PlayerUid == record.Source.PlayerUid
            && config.ActiveRoomProfileId == record.Source.ProfileId && RoomCode == record.Source.RoomCode
            && RoomServerAddress.Same(config.ServerUrl, record.Source.ServerUrl)
            && record.Target.MatchesSource(config) && record.Target.MatchesTarget(config);

    private bool CanResumeUnstartedPurchaseSwitch(RoomOrchestrationExecutionRecord record)
        => record is { SwitchState: "waiting", ConfirmedLeaveRequestId: null } && _unconfirmedRoomSwitch == null
            && IsOriginalPurchaseSwitchSource(record);

    private bool CanResumeDepartedPurchaseSwitch(RoomOrchestrationExecutionRecord record)
        => record.SwitchState == "switching" && IsOriginalPurchaseSwitchSource(record) && HasConfirmedDepartureBeforeReady(record);

    private bool HasConfirmedDepartureBeforeReady(RoomOrchestrationExecutionRecord record)
        => record.ConfirmedLeaveRequestId is { Length: > 0 } && !_roomSwitchRecordUnreadable
            && _unconfirmedRoomSwitch is { ReadyAttempted: false } pending
            && pending.OrchestrationIntentId == record.IntentId && pending.RequestId == record.ConfirmedLeaveRequestId
            && pending.Uid == record.Source.PlayerUid && pending.OriginalProfileId == record.Source.ProfileId
            && pending.OriginalRoom == record.Source.RoomCode && RoomServerAddress.Same(pending.ServerUrl, record.Source.ServerUrl)
            && pending.TargetProfileId == record.Target.TargetProfileId && pending.TargetRoom == record.Target.TargetRoomCode
            && RoomServerAddress.Same(pending.TargetServerUrl, record.Target.TargetServerUrl);

    private bool CanRetryUnstartedPurchaseSwitch(RoomOrchestrationExecutionRecord record, FlowRoomSwitchResult result, string? currentSourceIdentity)
        => !result.Success && !result.Unknown && (CanResumeUnstartedPurchaseSwitch(record)
            && (result.RetryableSourceUnavailable || !string.Equals(record.SourceIdentity, currentSourceIdentity, StringComparison.Ordinal))
            || result.RetryableSourceUnavailable && CanResumeDepartedPurchaseSwitch(record));

    private TimeSpan PurchaseSwitchRemaining(RoomOrchestrationExecutionRecord record, long now)
    {
        var recordedAt = record.CommittedAtUtc > 0 ? record.CommittedAtUtc : record.ReleaseBoundaryUtc;
        if (recordedAt <= 0 || recordedAt > now) return TimeSpan.Zero;
        return TimeSpan.FromTicks(TimeSpan.FromHours(6).Ticks - (now - recordedAt));
    }

    private bool HasPendingPurchaseRoomSuccessor()
    {
        lock (_roomOrchestrationExecutionGate)
        {
            var now = DateTime.UtcNow.Ticks;
            return _roomOrchestrationExecutions.Values.Any(record => (CanResumeUnstartedPurchaseSwitch(record)
                || CanResumeDepartedPurchaseSwitch(record)
                || CanResumeUnsentPurchasePost(record) && IsRoomOrchestrationTarget(record, _config, RoomCode))
                && PurchaseSwitchRemaining(record, now) > TimeSpan.Zero);
        }
    }

    private void ResumeUnsentPurchasePost()
    {
        if (_commandExecutor is not { } owner || _intentLifecycle.IsOnlineReady || RoomSwitchHasPendingRequest
            || _disposing || !IsExecutorMode || IsStandaloneMode) return;
        RoomOrchestrationIntent intent;
        lock (_roomOrchestrationExecutionGate)
        {
            if (_roomOrchestrationExecutionUnreadable || _pendingRoomOrchestration != null) return;
            RoomOrchestrationExecutionRecord? record;
            if (_unconfirmedRoomSwitch is { OrchestrationIntentId: { } pendingId })
            {
                // 离房已确认时原连接已释放，不能再要求先回到原房间才能准备目标房间。
                record = _roomOrchestrationExecutions.GetValueOrDefault(pendingId);
                if (record is null || _signalRClient is not null || !CanResumeDepartedPurchaseSwitch(record)) return;
            }
            else
            {
                if (GetAssistantRoomIdentity() is null) return;
                record = _roomOrchestrationExecutions.Values
                    .Where(record => IsRoomOrchestrationTargetCurrent(record) || CanResumeUnstartedPurchaseSwitch(record))
                    .OrderByDescending(record => Math.Max(record.CommittedAtUtc, record.ReleaseBoundaryUtc)).FirstOrDefault();
                if (record is null || (!CanResumeUnsentPurchasePost(record) && !CanResumeUnstartedPurchaseSwitch(record))) return;
                if (_signalRClient?.DesktopControlUid != record.Source.PlayerUid) return;
            }
            var remaining = PurchaseSwitchRemaining(record, DateTime.UtcNow.Ticks);
            if (remaining <= TimeSpan.Zero) return;
            intent = new(record.IntentId, owner);
            intent.Lifetime.CancelAfter(remaining);
            _pendingRoomOrchestration = intent;
        }
        ObserveOnlineTask(Task.Run(() => ExecuteRoomOrchestrationAsync(intent)), "恢复未完成的原团购切房接续");
    }

    private bool SaveRoomOrchestrationExecutionLocked(bool purchase = false)
    {
        if (_roomOrchestrationExecutionUnreadable) return false;
        try
        {
            // Keep latest records for display, signal ownership and crash deduplication; never a work queue.
            foreach (var key in _roomOrchestrationExecutions.Values.OrderByDescending(x => x.UpdatedAt).Skip(20)
                .Where(x => x.IntentId != _pendingRoomOrchestration?.Id && (x.OnlineRevoked || x.UpdatedAt < DateTimeOffset.UtcNow.AddMinutes(-2)))
                .Select(x => x.IntentId).ToArray()) _roomOrchestrationExecutions.Remove(key);
            if (LocalPeerSyncService.WriteFileAtomic(RoomOrchestrationExecutionPath,
                JsonSerializer.Serialize(new RoomOrchestrationExecutionFile(_roomOrchestrationCutoff, _roomOrchestrationExecutions.Values.ToArray(),
                    _previousRoomOrchestrationCutoff)))) return true;
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("[房间编排] 接续记录保存失败：" + ex.Message); }
        // 团购当前进程仍持有真实切换和停止授权。写入可继续重试，发送前仍要保存原提交身份。
        if (!purchase) _roomOrchestrationExecutionUnreadable = true;
        return false;
    }

    private RoomOrchestrationExecutionRecord? ReadRoomOrchestrationExecution(string id)
    {
        lock (_roomOrchestrationExecutionGate) return _roomOrchestrationExecutions.GetValueOrDefault(id);
    }

    private void PublishRoomOrchestrationTransition(RoomOrchestrationExecutionRecord record, bool begin = false)
    {
        var message = record.Message;
        if (record.Transitions?.LastOrDefault()?.ReasonCode is { } code) message += $"（{code}）";
        if (record.FirstFailure is { } first && first.Message != record.Message)
            message += $"。首次异常（{first.ReasonCode}）：{first.Message}";
        RecordRoomOrchestrationTransition(new(record.Source, record.IntentId, record.Target,
            record.SwitchState, record.PostState, message, record.UpdatedAt, record.JobId, record.RunId,
            record.OnlineConfirmed, record.Policy.SpecifiedTaskType, record.Policy.SpecifiedTaskName, record.BatchId, record.Generation, record.Revision), begin);
        if (!begin && record.IsArtifactsPurchase && record.Transitions?.LastOrDefault() is { } item
            && item.At == record.UpdatedAt && !_disposing && System.Windows.Application.Current?.Dispatcher is { HasShutdownStarted: false } ui)
        {
            // 发送前回调可能持有写锁，日志不在此处同步等待 UI。
            ui.BeginInvoke(new Action(() => AddLog($"[团购切房] {record.Source.RoomCode} → {record.Target.TargetRoomCode}，"
                + $"轮次={record.BatchId}，意图={record.IntentId}，切房={item.SwitchState}，后继={item.PostState}，"
                + $"运行={item.RunId ?? "-"}，作业={item.JobId ?? "-"}，原因码={item.ReasonCode ?? "-"}。{item.Message}")));
        }
    }

    // 跨房接续只在阶段或诊断发生变化时追加。单独保存首次异常，避免轮询、重连和后来的人工撤销将其挤掉。
    private static RoomOrchestrationExecutionRecord ReviseRoomOrchestration(RoomOrchestrationExecutionRecord old,
        RoomOrchestrationExecutionRecord next, string? reasonCode)
    {
        if (next == old) return old;
        next = next with { UpdatedAt = DateTimeOffset.UtcNow, Revision = old.Revision + 1 };
        if (!next.IsArtifactsPurchase || old.SwitchState == next.SwitchState && old.PostState == next.PostState
            && old.Message == next.Message && old.SubmitAttempted == next.SubmitAttempted && old.RunId == next.RunId
            && old.JobId == next.JobId && old.PurchaseSuccessorRetryBlockedReason == next.PurchaseSuccessorRetryBlockedReason) return next;
        var item = new PurchaseTransition(next.UpdatedAt, next.SwitchState, next.PostState, reasonCode,
            next.PurchaseSuccessorRetryBlockedReason != old.PurchaseSuccessorRetryBlockedReason
                ? next.PurchaseSuccessorRetryBlockedReason! : next.Message, next.SubmitAttempted, next.JobId, next.RunId);
        var history = old.Transitions ?? [new(old.UpdatedAt, old.SwitchState, old.PostState, null,
            old.Message, old.SubmitAttempted, old.JobId, old.RunId)];
        return next with
        {
            FirstFailure = old.FirstFailure ?? (reasonCode is null or "start_cancelled" ? null : item),
            Transitions = [.. history.TakeLast(31), item]
        };
    }

    private bool UpdateRoomOrchestrationExecution(string id, Func<RoomOrchestrationExecutionRecord, RoomOrchestrationExecutionRecord> change,
        bool requireDurable = false, string? reasonCode = null)
    {
        RoomOrchestrationExecutionRecord record;
        bool saved;
        lock (_roomOrchestrationExecutionGate)
        {
            if (!_roomOrchestrationExecutions.TryGetValue(id, out var old)) return false;
            record = ReviseRoomOrchestration(old, change(old), reasonCode);
            if (record == old) return !_roomOrchestrationExecutionUnreadable;
            _roomOrchestrationExecutions[id] = record;
            saved = SaveRoomOrchestrationExecutionLocked(purchase: record.IsArtifactsPurchase);
            if (!saved && requireDurable)
            {
                // A purchase poll must never see an in-memory send permit that failed to persist.
                _roomOrchestrationExecutions[id] = old;
                return false;
            }
        }
        PublishRoomOrchestrationTransition(record);
        return saved;
    }

    // Called under _batchGate, before MarkSettled; no calls to the room or BGI are made here.
    private RoomOrchestrationIntent? TryReserveRoomOrchestration(OnlineHoeingBatch batch)
    {
        if (batch.Policy?.RoomSwitch is not { } target || _config is not { } config
            || GetRoomOrchestrationKey(config.ActiveRoomProfile) is not { } source || source.PlayerUid != batch.SelfUid
            || _commandExecutor is not { } owner || batch.ControlContext != CurrentControlContext()
            || GetAssistantRoomIdentity() is not { } identity || IsStandaloneMode
            || !IsExecutorMode || _disposing || !batch.TryClaimRoomCompletion()) return null;
        var intentId = RoomOrchestrationIntentPrefix + batch.BatchId;
        var record = new RoomOrchestrationExecutionRecord(source, batch.BatchId, batch.Generation, intentId,
            batch.Policy, batch.ExecutionEpoch!, batch.StateContinuationStopVersion!.Value, batch.CompletionIntentTimestamp,
            batch.RoomReleaseBoundaryUtc, batch.ControlContext, identity);
        return ReserveRoomOrchestrationCompletion(config, owner, record);
    }

    private RoomOrchestrationIntent? ReserveRoomOrchestrationCompletion(AssistConfig config, CommandExecutor owner, RoomOrchestrationExecutionRecord record)
    {
        var target = record.Target;
        var intentId = record.IntentId;
        if (CompletionPolicyFields.ValidateRoomSwitch(config, config.ActiveRoomProfileId, record.Policy) is { } invalid)
        {
            PublishRoomOrchestrationTransition(record with { SwitchState = "failed", PostState = target.HasPostAction ? "cancelled" : "none", Message = invalid }, begin: true);
            return null;
        }
        // A peer can resend an old cleanup after a crash between durable reservation and MarkSettled.
        // The old intent's existence is a replay fence, never permission to start it again.
        var intent = new RoomOrchestrationIntent(intentId, owner);
        intent.Lifetime.CancelAfter(TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1));
        lock (_roomOrchestrationExecutionGate)
        {
            if (_roomOrchestrationExecutionUnreadable || _roomOrchestrationExecutions.ContainsKey(intentId)
                || _pendingRoomOrchestration is not null) return null;
            _pendingRoomOrchestration = intent;
            _roomOrchestrationExecutions.Add(intentId, record);
            if (!SaveRoomOrchestrationExecutionLocked())
            {
                _pendingRoomOrchestration = null;
                if (record.IsArtifactsPurchase)
                {
                    // 原文件此前可读，本次原子写尚未成功，也没有切房。撤回内存预留，让原团购指令重试。
                    _roomOrchestrationExecutions.Remove(intentId);
                    _roomOrchestrationExecutionUnreadable = false;
                    record = record with { Message = "切房登记尚未保存，等待原团购指令接续" };
                }
                else _roomOrchestrationExecutions[intentId] = record = record with
                    { SwitchState = "failed", PostState = target.HasPostAction ? "cancelled" : "none", Message = "编排接续身份未能保存，未切房" };
                intent = null;
            }
        }
        PublishRoomOrchestrationTransition(record, begin: true);
        return intent;
    }

    private void NoteRoomOrchestrationNewIntent(string reason)
        => CancelRoomOrchestrationPending(reason, revokeOnline: false);

    private bool CancelRoomOrchestrationPending(string reason, bool revokeOnline = false, bool revokeBatch = true,
        string? acceptedDirectOnlineIntent = null)
    {
        if (revokeBatch)
        {
            lock (_batchGate)
                if (_activeBatch is { LocalCompletionReady: true } batch) batch.RevokeRoomCompletion();
        }
        Task? cancellation = null;
        RoomOrchestrationExecutionRecord[] cancelledBeforeSubmission;
        lock (_roomOrchestrationExecutionGate)
        {
            cancelledBeforeSubmission = _roomOrchestrationExecutions.Values.Where(record => CanResumeUnstartedPurchaseSwitch(record)
                || CanResumeDepartedPurchaseSwitch(record)
                || record is { IsArtifactsPurchase: true, SwitchState: "switching", SubmitAttempted: false, OnlineRevoked: false }
                    && record.IntentId == _pendingRoomOrchestration?.Id
                || (CanResumeUnsentPurchasePost(record) || MayRecoverPurchaseQueueRefusal(record) && record.PurchaseSuccessorRetryBlockedReason is null)
                    && (record.IntentId == _pendingRoomOrchestration?.Id || IsRoomOrchestrationTarget(record, _config, RoomCode)))
                .Select(record => ReviseRoomOrchestration(record, MayRecoverPurchaseQueueRefusal(record)
                    // 已写出的作业可能已受理，人工改令只撤销以后确认拒绝时的重试资格。
                    ? record with { PurchaseSuccessorRetryBlockedReason = reason }
                    : record with
                    {
                        SwitchState = record.SwitchState == "waiting" || CanResumeDepartedPurchaseSwitch(record) ? "cancelled" : record.SwitchState,
                        PostState = record.Target.HasPostAction ? "cancelled" : "none", OnlineRevoked = true, Message = reason
                    }, "start_cancelled")).ToArray();
            foreach (var record in cancelledBeforeSubmission) _roomOrchestrationExecutions[record.IntentId] = record;
            if (cancelledBeforeSubmission.Length > 0) SaveRoomOrchestrationExecutionLocked(purchase: true);
            if (_pendingRoomOrchestration is { } pending && (pending.Id != acceptedDirectOnlineIntent
                || _roomOrchestrationExecutions.GetValueOrDefault(pending.Id)?.Target.DirectOnline != true))
            {
                pending.CancellationReason = reason;
                // Publish cancellation while the same pending identity is still under the lock.
                // CancelAsync schedules callbacks instead of running them under this lock.
                cancellation = pending.Lifetime.CancelAsync();
            }
        }
        // 取消后的工作线程可能读到完全相同的记录而不再发布；由撤销方直接通知原房间的观察者。
        foreach (var record in cancelledBeforeSubmission) PublishRoomOrchestrationTransition(record);
        if (cancellation is not null) ObserveOnlineTask(cancellation, "撤销尚未提交的编排接续");
        var departed = cancelledBeforeSubmission.FirstOrDefault(r => r.SwitchState == "cancelled" && r.ConfirmedLeaveRequestId != null);
        if (departed != null)
            ObserveOnlineTask(RestoreRoomAfterCancelledPurchaseDepartureAsync(departed.ConfirmedLeaveRequestId!, departed.IntentId),
                "人工改令后释放未提交就绪的切房记录");
        if (revokeOnline) RevokeRoomOrchestrationOnline(reason);
        return cancellation is not null || departed != null;
    }

    private static bool IsRoomOrchestrationTarget(RoomOrchestrationExecutionRecord record, AssistConfig? config, string roomCode)
        => config is not null && config.PlayerUid == record.Source.PlayerUid
            && config.ActiveRoomProfileId == record.Target.TargetProfileId && roomCode == record.Target.TargetRoomCode
            && RoomServerAddress.Same(config.ServerUrl, record.Target.TargetServerUrl) && record.Target.MatchesTarget(config);

    private bool IsRoomOrchestrationTargetCurrent(RoomOrchestrationExecutionRecord record)
        => !_disposing && IsExecutorMode && !IsStandaloneMode && GetAssistantRoomIdentity() is not null
            && IsRoomOrchestrationTarget(record, _config, RoomCode);

    private void RequireRoomOrchestrationIntent(RoomOrchestrationIntent intent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        intent.Lifetime.Token.ThrowIfCancellationRequested();
        lock (_roomOrchestrationExecutionGate)
            if (_roomOrchestrationExecutionUnreadable || !ReferenceEquals(_pendingRoomOrchestration, intent)
                || _roomOrchestrationExecutions.GetValueOrDefault(intent.Id)?.OnlineRevoked != false)
                throw new OperationCanceledException("原编排接续身份已撤销或未能保存", ct);
        if (_disposing || !IsExecutorMode || IsStandaloneMode || !ReferenceEquals(intent.Owner, _commandExecutor)
            || Volatile.Read(ref _ordinaryStopInProgress) != 0 || _localResetGate.CurrentCount == 0)
            throw new OperationCanceledException("本机执行环境已改变、停止或重置", ct);
    }

    private bool RoomOrchestrationHasBlockingBatch(bool purchasePost)
    {
        if (!purchasePost) return AssistantRoomHasBatch();
        lock (_batchGate)
            if (_pendingCoordinatedBegin is { IsCancellationRequested: false }) return true;
        return HasLocalCoordinatedExecutionResponsibility || HasPurchaseExecutionResponsibility();
    }

    private async Task VerifyRoomOrchestrationStartAsync(RoomOrchestrationIntent intent, bool afterSwitch, CancellationToken ct,
        bool allowExecutorRebind = false)
    {
        RequireRoomOrchestrationIntent(intent, ct);
        var record = ReadRoomOrchestrationExecution(intent.Id) ?? throw new OperationCanceledException("原编排记录已丢失", ct);
        var config = _config;
        var departed = !afterSwitch && CanResumeDepartedPurchaseSwitch(record);
        var purchaseSource = departed || !afterSwitch && CanResumeUnstartedPurchaseSwitch(record);
        if (purchaseSource && !departed && allowExecutorRebind)
        {
            if (GetAssistantRoomIdentity() is not { } sourceIdentity || _signalRClient?.DesktopControlUid != record.Source.PlayerUid)
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待确认原团购房间的新连接");
            var sourceContext = CurrentControlContext();
            UpdateRoomOrchestrationExecution(intent.Id, old => CanResumeUnstartedPurchaseSwitch(old)
                ? old with { SourceIdentity = sourceIdentity, SourceContext = sourceContext } : old);
            RequireRoomOrchestrationIntent(intent, ct);
            record = ReadRoomOrchestrationExecution(intent.Id)!;
        }
        if (purchaseSource && !departed && !_changingAssistantRoom && record.SourceIdentity != GetAssistantRoomIdentity())
            throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "离房前原连接已变化，等待同一房间重新确认");
        if (config is null || config.PlayerUid != record.Source.PlayerUid || !record.Target.MatchesSource(config)
            || !record.Target.MatchesTarget(config)
            || !afterSwitch && (config.ActiveRoomProfileId != record.Source.ProfileId || !RoomServerAddress.Same(config.ServerUrl, record.Source.ServerUrl)
                  || RoomCode != record.Source.RoomCode || !departed && record.SourceContext != CurrentControlContext()
                  || departed && !record.SourceContext.EndsWith("\n" + ControlSettingsIdentity(config, RoomCode), StringComparison.Ordinal)
                  || !record.IsArtifactsPurchase && record.Generation <= ReadCoordinatedResetFence()
                  || !departed && !_changingAssistantRoom && record.SourceIdentity != GetAssistantRoomIdentity()))
            throw new OperationCanceledException("已冻结的源/目标房间或控制身份已改变", ct);
        var purchasePost = afterSwitch && record.IsArtifactsPurchase && HasUnstartedPurchasePost(record);
        if (afterSwitch)
        {
            if (!IsRoomOrchestrationTarget(record, config, RoomCode))
                throw new OperationCanceledException("目标房间已改变，撤销原后继", ct);
            var target = GetAssistantRoomIdentity();
            if (purchasePost && !record.SubmitAttempted)
            {
                if (target == null || _signalRClient?.DesktopControlUid != record.Source.PlayerUid)
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待同房重新确认控制连接");
                if (target != record.TargetIdentity)
                {
                    UpdateRoomOrchestrationExecution(intent.Id, old => old.SubmitAttempted || old.OnlineRevoked
                        ? old : old with { TargetIdentity = target, CutoverIdentity = old.CutoverIdentity ?? old.TargetIdentity ?? target });
                    record = ReadRoomOrchestrationExecution(intent.Id)!;
                }
            }
            if (!IsRoomOrchestrationTargetCurrent(record) || record.TargetIdentity != GetAssistantRoomIdentity())
            {
                if (purchasePost && !record.SubmitAttempted)
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "目标房间连接暂未确认");
                throw new OperationCanceledException("目标房间控制身份已改变", ct);
            }
        }
        if (_intentLifecycle.IsOnlineReady)
            throw new OperationCanceledException("已有更新的上线意图，未继续编排", ct);
        if (RoomOrchestrationHasBlockingBatch(purchasePost))
        {
            if (purchasePost || purchaseSource) throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待目标房间当前执行结清");
            throw new OperationCanceledException("已有更新的联机批次，未继续编排", ct);
        }
        var ext = _externalClient;
        if ((purchasePost || purchaseSource) && !record.SubmitAttempted)
        {
            if (ext is not { State: BgiExternalLinkState.Ready, ServerEpoch: { } currentEpoch })
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "正在恢复 BGI 连接");
            if (!CoordinatedBatchLoop.SameEpoch(record.Epoch, currentEpoch))
            {
                if (!allowExecutorRebind || CommandExecutor.ProbeOriginalBgiProcess(record.Epoch) != false
                    || !ReferenceEquals(ext, GetBoundTaskCenterClient()))
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待确认原 BGI 退出及后继执行通道");
                var fence = await ext.ReadStateContinuationStopFenceAsync(currentEpoch, ct);
                if (fence is null || !ReferenceEquals(ext, GetBoundTaskCenterClient())
                    || !CoordinatedBatchLoop.SameEpoch(currentEpoch, ext.ServerEpoch))
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "后继 BGI 停止授权尚未确认");
                if (fence.PurchaseStopTimestamp >= record.IntentTimestamp)
                    throw new OperationCanceledException("原团购收尾已被人工停止，未向新进程重发", ct);
                var authority = WorkflowStopAuthority.FromExplicitIntent(fence, record.IntentId, record.IntentTimestamp);
                RequireRoomOrchestrationIntent(intent, ct);
                if (!UpdateRoomOrchestrationExecution(intent.Id, old => old.SubmitAttempted || old.OnlineRevoked
                    ? old : old with { Epoch = currentEpoch, StopVersion = authority.Version }))
                {
                    // Retry the durable write before a different process can consume this intent.
                    UpdateRoomOrchestrationExecution(intent.Id, old => old.OnlineRevoked ? old
                        : old with { Epoch = record.Epoch, StopVersion = record.StopVersion });
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待保存后继 BGI 停止授权");
                }
                RequireRoomOrchestrationIntent(intent, ct);
                record = ReadRoomOrchestrationExecution(intent.Id)!;
            }
        }
        if (ext is not { State: BgiExternalLinkState.Ready } || !CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch))
            throw new OperationCanceledException("原 BGI 进程身份未确认，未继续编排", ct);
        var stop = await ext.ReadStateContinuationStopVersionAsync(record.Epoch, ct).ConfigureAwait(false);
        if ((purchasePost || purchaseSource) && stop == null)
            throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "正在核对原停止状态");
        if ((purchasePost || purchaseSource) && !ReferenceEquals(ext, _externalClient))
            throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待当前 BGI 通道重新核对停止状态");
        if (stop != record.StopVersion || !ReferenceEquals(ext, _externalClient))
            throw new OperationCanceledException("原 BGI 停止权限已撤销或不能核对", ct);
        var boundary = await intent.Owner.CaptureExecutionBoundarySnapshotAsync().WaitAsync(ct).ConfigureAwait(false);
        var jobs = await ext.QueryJobListAsync(ct).ConfigureAwait(false);
        // 即使新任务已完成，也不能恢复被它取代的旧动作。只有原任务未退净或暂时读不到状态时等待。
        var key = CommandExecutor.RoomOrchestrationTaskKey(record.IntentId);
        if (jobs?.Jobs.Any(job => job.IdempotencyKey != key && job.EnqueuedAtUtc?.ToUniversalTime().Ticks >= record.ReleaseBoundaryUtc
            && (!(purchasePost || purchaseSource) || job.Source is "Ui" or "Hotkey" or "Cli" or "V2")) == true)
            throw new OperationCanceledException("原收尾后已有新的本机任务", ct);
        if (!boundary.Known || boundary.SlotOccupied || boundary.Active is not null || boundary.AutoHoeingRunning
            || boundary.ProcessId != record.Epoch.ProcessId || boundary.StartTicksUtc != record.Epoch.StartTicksUtc
            || jobs is null || !CoordinatedBatchLoop.SameEpoch(record.Epoch, jobs.Epoch)
            || jobs.Jobs.Any(job => job.IdempotencyKey != key && !BgiJobTerminalPolling.IsTerminal(job.State)))
        {
            if (purchasePost || purchaseSource) throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "本机空闲尚未确认");
            throw new OperationCanceledException("原收尾后已有新的本机任务，或本机空闲未确认", ct);
        }
        TaskCenterHost? host;
        lock (_taskCenterHostGate) host = _taskCenterHost;
        if (host is not null && host.ListActiveRuns().Any(run => run.CreatedAt.UtcDateTime.Ticks >= record.ReleaseBoundaryUtc
            && !(Services.TaskCenterHost.IsRoomOrchestrationWorkflowRun(run) && run.Handoffs.Any(h => h.IntentKey == record.IntentId))))
            throw new OperationCanceledException("原批结束后已有新的计划安排，未启动旧后继", ct);
        RequireRoomOrchestrationIntent(intent, ct);
        if (afterSwitch)
        {
            var client = _signalRClient;
            if (client is not { IsControlRoomReady: true })
            {
                if (purchasePost) throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待目标房间重新就绪");
                throw new OperationCanceledException("目标房间就绪未确认", ct);
            }
            CoordinatedBatchSnapshot? team;
            try { team = await client.GetCurrentCoordinatedBatchAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (purchasePost && (ex is IOException or TimeoutException or InvalidOperationException
                || ex is GatewayErrorException { Code: "internal_error", Message: "[gateway:internal_error] batch_control_room_required" }))
            {
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "目标房间批次暂未读到：" + ex.Message);
            }
            if (_intentLifecycle.IsOnlineReady || !IsRoomOrchestrationTarget(record, _config, RoomCode))
                throw new OperationCanceledException("上线意图或目标房间已改变，撤销原后继", ct);
            var targetOwnsExecution = team is { CleanupComplete: false }
                && team.ParticipantUids.Contains(record.Source.PlayerUid, StringComparer.Ordinal)
                && (!purchasePost || !team.Members.Any(member => member.Uid == record.Source.PlayerUid && member.Stage == "cleaned"));
            if (!ReferenceEquals(client, _signalRClient) || !client.IsControlRoomReady || !IsRoomOrchestrationTargetCurrent(record)
                || record.TargetIdentity != GetAssistantRoomIdentity() || RoomOrchestrationHasBlockingBatch(purchasePost) || targetOwnsExecution)
            {
                if (purchasePost) throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待目标房间连接及实际执行状态确认");
                throw new OperationCanceledException("目标房间已有或正在受理联机任务，未启动旧后继", ct);
            }
        }
        if (purchasePost && (!ReferenceEquals(ext, _externalClient) || !CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch)))
            throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待当前 BGI 通道重新核对执行状态");
        RequireRoomOrchestrationIntent(intent, ct);
    }

    internal static bool CanRetryUnwrittenPurchaseSuccessor(CommandResult reply, bool preflightTimedOut)
        => reply is { JobId: null or "", IsTerminal: false, ExecutionDisposition: ExecutionDisposition.None,
                ResponsibilityState: not ResponsibilityState.Pending, Status: not "success" }
            && (reply.ErrorCode is RoomOrchestrationLaunch.UnwrittenPurchaseSuccessor or "execution_occupied"
                or "state_unavailable" or "facade_init_failed" or "config_transfer_in_progress" or "bgi_epoch_unknown"
                or BgiNotSentException.ChannelNotReady or BgiNotSentException.PipeNotConnected
                || preflightTimedOut && reply.ErrorCode == "start_cancelled");

    private static string PurchaseFailureCode(Exception error, string fallback) => error switch
    {
        BgiNotSentException notSent => notSent.EvidenceCode,
        GatewayErrorException gateway => gateway.Code,
        BgiStateContinuationStoppedException or StartupSourceStoppedException => "manual_stop_fence",
        SignalRClient.RoomJoinRejectedException => "room_join_rejected",
        TimeoutException or TaskCanceledException => "timeout",
        _ => fallback
    };

    private async Task ExecuteRoomOrchestrationAsync(RoomOrchestrationIntent intent)
    {
        var ct = intent.Lifetime.Token;
        var observe = false;
        try
        {
            var record = ReadRoomOrchestrationExecution(intent.Id)!;
            var targetIdentity = record.TargetIdentity;
            if (!CanResumeUnsentPurchasePost(record))
            {
                FlowRoomSwitchResult result;
                while (true)
                {
                    try
                    {
                        // 已离房的接续由切房入口持有原请求，恢复时在准备目标连接之前核对执行条件。
                        if (!CanResumeDepartedPurchaseSwitch(record))
                            await VerifyRoomOrchestrationStartAsync(intent, afterSwitch: false, ct, allowExecutorRebind: true);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ReadRoomOrchestrationExecution(intent.Id) is { } pending
                        && CanResumeUnstartedPurchaseSwitch(pending) && IsTemporaryPurchasePreparationFailure(ex, ct))
                    {
                        UpdateRoomOrchestrationExecution(intent.Id, old => old.OnlineRevoked ? old : old with { Message = "原团购切房等待恢复：" + ex.Message },
                            reasonCode: PurchaseFailureCode(ex, "source_unavailable"));
                        await Task.Delay(1500, ct);
                        continue;
                    }
                    record = ReadRoomOrchestrationExecution(intent.Id)!;
                    result = await SwitchAssistantRoomCoreAsync(record.Target.TargetProfileId,
                        token => VerifyRoomOrchestrationStartAsync(intent, afterSwitch: false, token),
                        record.SourceIdentity, ct, waitForOnlineRound: true, orchestration: intent);
                    if (ct.IsCancellationRequested || ReadRoomOrchestrationExecution(intent.Id) is not { } current
                        || !CanRetryUnstartedPurchaseSwitch(current, result, GetAssistantRoomIdentity())) break;
                    UpdateRoomOrchestrationExecution(intent.Id, old => old.OnlineRevoked ? old : old with
                    {
                        Message = (old.ConfirmedLeaveRequestId == null ? "尚未发送离房" : "原房间已确认离房") + "，保留切房请求等待恢复：" + result.Message
                    }, reasonCode: "switch_unavailable");
                    await Task.Delay(1500, ct);
                }
                if (!result.Success)
                {
                    if (intent.SuspendForShutdown && !result.Unknown) return;
                    UpdateRoomOrchestrationExecution(intent.Id, old => old with
                    {
                        SwitchState = result.Unknown ? "unknown" : ct.IsCancellationRequested ? "cancelled" : "failed",
                        PostState = old.Target.HasPostAction ? "cancelled" : "none", OnlineRevoked = true,
                        Message = ct.IsCancellationRequested && !result.Unknown ? intent.CancellationReason : result.Message
                    }, reasonCode: result.Unknown ? "switch_unknown" : ct.IsCancellationRequested ? "start_cancelled" : "switch_failed");
                    return;
                }
                targetIdentity = result.Identity;
            }
            if (!record.Target.HasPostAction) return;
            // Only the short handoff (not the successor's lifetime) is mutually exclusive with
            // newly arriving coordinated work. The new room may keep/stop an accepted task normally.
            while (true)
            {
                await _roomOrchestrationSubmitGate.WaitAsync(ct);
                try
                {
                    if (await SubmitSuccessorAsync()) return;
                }
                catch (Exception ex) when (record.IsArtifactsPurchase && !observe && !ct.IsCancellationRequested
                    && (IsTemporaryPurchasePreparationFailure(ex, ct) || ex is JsonException or StartupSourceUnavailableException))
                {
                    UpdateRoomOrchestrationExecution(intent.Id, old => old.OnlineRevoked || old.SubmitAttempted ? old
                        : old with { Message = "团购切房后等待恢复：" + ex.Message }, reasonCode: PurchaseFailureCode(ex, "state_unavailable"));
                }
                finally { _roomOrchestrationSubmitGate.Release(); }
                // 只重查尚未发送的后继，等待期间让出提交入口；新的人工任务直接撤销此意图。
                await Task.Delay(1500, ct);
            }

            async Task<bool> SubmitSuccessorAsync()
            {
                using var submitBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                submitBudget.CancelAfter(TimeSpan.FromSeconds(45));
                var token = submitBudget.Token;
                try { await VerifyRoomOrchestrationStartAsync(intent, afterSwitch: true, token, allowExecutorRebind: true); }
                catch (OperationCanceledException) when (record.IsArtifactsPurchase && HasUnstartedPurchasePost(record)
                    && token.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "后继启动前核对超时，等待重新确认");
                }
                var committed = ReadRoomOrchestrationExecution(intent.Id)!;
                var purchaseSuccessor = committed.IsArtifactsPurchase && committed.Target.RunAfterSwitch;
                var workflow = committed.Policy.SpecifiedTaskType == "workflow";
                var taskLabel = $"{RoomOrchestrationPresentation.TaskType(committed.Policy.SpecifiedTaskType)}「{committed.Policy.SpecifiedTaskName}」";
                var allowRefreshedPurchaseRoom = committed.IsArtifactsPurchase && HasUnstartedPurchasePost(committed);
                if (committed.SwitchState != "switched" || (!allowRefreshedPurchaseRoom && committed.TargetIdentity != targetIdentity) || committed.OnlineRevoked)
                    throw new OperationCanceledException("目标房间提交结果未确认或原指令已撤销，未启动后继", token);
                if (committed.Target.DirectOnline)
                {
                    await ReportRoomOrchestrationDirectOnlineAsync(intent, committed, token);
                    return true;
                }
                void MarkSubmitting()
                {
                    RequireRoomOrchestrationIntent(intent, ct);
                    if (purchaseSuccessor && RoomOrchestrationHasBlockingBatch(purchasePost: true))
                        throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "发包前当前任务状态变化，等待重新核对");
                    var marked = false;
                    var saved = UpdateRoomOrchestrationExecution(intent.Id, old =>
                    {
                        RequireRoomOrchestrationIntent(intent, ct);
                        if (purchaseSuccessor)
                        {
                            if (_intentLifecycle.IsOnlineReady || !IsRoomOrchestrationTarget(old, _config, RoomCode))
                                throw new BgiStateContinuationStoppedException("目标房间或上线意图已改变，撤销旧后继");
                            if (old.TargetIdentity != GetAssistantRoomIdentity())
                                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "登记前目标房间连接变化，等待重新核对");
                        }
                        if (old.SubmitAttempted || purchaseSuccessor && !CanResumeUnsentPurchasePost(old)) return old;
                        marked = true;
                        return old with { SubmitAttempted = true, Message = workflow ? $"正在登记{taskLabel}，尚未确认启动" : $"正在提交{taskLabel}，尚未确认入队" };
                    }, requireDurable: purchaseSuccessor);
                    if (!marked) throw new BgiStateContinuationStoppedException("原编排已进入提交，保留原身份核对");
                    if (!saved)
                    {
                        if (!purchaseSuccessor)
                            throw new OperationCanceledException("启动身份未保存，未发送后继", token);
                        throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "尚未发送后继，等待补存去重编号");
                    }
                    observe = true;
                }
                if (!purchaseSuccessor) MarkSubmitting();
                var launch = new RoomOrchestrationLaunch(intent.Id, committed.Policy.PostSwitchTask(), committed.Epoch,
                    committed.StopVersion, committed.IntentTimestamp, committed.TargetIdentity!)
                {
                    BeforeWriting = purchaseSuccessor ? MarkSubmitting : null,
                    IsUnwritten = purchaseSuccessor ? () => ReadRoomOrchestrationExecution(intent.Id) is { SubmitAttempted: false } : null,
                    ReadRoomIdentity = purchaseSuccessor ? () => ReadRoomOrchestrationExecution(intent.Id)?.TargetIdentity : null,
                    WireRoomIdentity = purchaseSuccessor && !workflow ? committed.CutoverIdentity ?? committed.TargetIdentity : null,
                };
                Task Verify(CancellationToken check) => VerifyRoomOrchestrationStartAsync(intent, afterSwitch: true, check);
                var reply = workflow
                    ? await TaskCenterHost.StartRoomOrchestrationWorkflowAsync(launch, Verify, purchaseSuccessor ? ct : token)
                    : await intent.Owner.StartRoomOrchestrationTaskAsync(launch, Verify, token);
                if (purchaseSuccessor && !workflow && Services.TaskCenterHost.CanRetryPurchaseQueueRefusal(reply))
                {
                    // 入队前明确拒绝且原发送已结清，才可恢复同一意图。人工改令始终撤销重试。
                    UpdateRoomOrchestrationExecution(intent.Id, old => MayRecoverPurchaseQueueRefusal(old)
                        ? RestoreClosedPurchaseSuccessor(old, reply.ErrorCode!, ct.IsCancellationRequested && !intent.SuspendForShutdown
                            ? intent.CancellationReason : null) : old, reasonCode: reply.ErrorCode);
                    observe = false;
                    return ct.IsCancellationRequested || ReadRoomOrchestrationExecution(intent.Id) is not { OnlineRevoked: false, SubmitAttempted: false };
                }
                if (purchaseSuccessor && !observe && !ct.IsCancellationRequested
                    && CanRetryUnwrittenPurchaseSuccessor(reply, !workflow && token.IsCancellationRequested)
                    && ReadRoomOrchestrationExecution(intent.Id) is { } unwritten && CanResumeUnsentPurchasePost(unwritten))
                {
                    UpdateRoomOrchestrationExecution(intent.Id, old => !CanResumeUnsentPurchasePost(old) ? old : old with
                    { Message = $"切房成功，{taskLabel}尚未受理，等待恢复：" + reply.Message }, reasonCode: reply.ErrorCode);
                    return false;
                }
                if (purchaseSuccessor && !observe && string.IsNullOrEmpty(reply.JobId)
                    && reply.ResponsibilityState != ResponsibilityState.Pending)
                    ct.ThrowIfCancellationRequested();
                if (reply.JobId is { Length: > 0 } job && reply.TargetProcessId == committed.Epoch.ProcessId
                    && long.TryParse(reply.TargetStartTicksUtc, out var ticks) && ticks == committed.Epoch.StartTicksUtc)
                {
                    observe = true;
                    UpdateRoomOrchestrationExecution(intent.Id, old => old with
                    {
                        SubmitAttempted = true, JobId = workflow ? null : job,
                        RunId = workflow ? job : null,
                        PostState = reply.Status == "success" ? "queued" : "unknown",
                        Message = reply.Status != "success" ? reply.Message : workflow
                            ? $"{taskLabel}已登记，等待执行（运行编号 {job}）" : $"{taskLabel}已入队，等待执行（作业编号 {job}）"
                    }, reasonCode: reply.ErrorCode);
                }
                else
                {
                    // The launcher distinguishes definite no-send/rejection from an unconfirmed
                    // response; uncertain sends are observed only by the frozen key, never retried.
                    var unknown = reply.ErrorCode is null or "result_unknown" or "state_unavailable"
                        || reply.ResponsibilityState == ResponsibilityState.Pending || reply.ExecutionDisposition == ExecutionDisposition.Unknown
                        || !string.IsNullOrEmpty(reply.JobId) || reply.Status == "success";
                    var cancelled = reply.ErrorCode is "manual_stop_fence" or "manual_stop_cooldown" or "start_cancelled"
                        or "completion_not_authorized" or "f11_active" or "execution_reset";
                    UpdateRoomOrchestrationExecution(intent.Id, old => !old.SubmitAttempted && old.OnlineRevoked ? old : old with
                    {
                        PostState = unknown ? "unknown" : cancelled ? "cancelled" : "failed",
                        Message = unknown ? $"{taskLabel}受理待核对，未重复提交。" + reply.Message : reply.Message,
                        OnlineRevoked = old.OnlineRevoked || !unknown
                    }, reasonCode: reply.ErrorCode ?? "result_unknown");
                    observe = unknown;
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            if (intent.SuspendForShutdown && ReadRoomOrchestrationExecution(intent.Id) is { SubmitAttempted: false } suspended
                && (CanResumeUnstartedPurchaseSwitch(suspended) || CanResumeDepartedPurchaseSwitch(suspended)
                    || CanResumeUnsentPurchasePost(suspended))) return;
            var stopped = ct.IsCancellationRequested || ex is OperationCanceledException or StartupSourceStoppedException;
            UpdateRoomOrchestrationExecution(intent.Id, old => old.SwitchState == "switched"
                ? old with { PostState = old.SubmitAttempted ? "unknown" : stopped ? "cancelled" : "failed",
                    OnlineRevoked = old.OnlineRevoked || !old.SubmitAttempted, Message = ct.IsCancellationRequested ? intent.CancellationReason : ex.Message }
                : old with { SwitchState = stopped ? "cancelled" : "failed", PostState = old.Target.HasPostAction ? "cancelled" : "none",
                    OnlineRevoked = true, Message = ct.IsCancellationRequested ? intent.CancellationReason : ex.Message },
                reasonCode: ct.IsCancellationRequested ? "start_cancelled" : PurchaseFailureCode(ex, stopped ? "start_cancelled" : "orchestration_failed"));
            observe = ReadRoomOrchestrationExecution(intent.Id)?.SubmitAttempted == true;
        }
        finally
        {
            lock (_roomOrchestrationExecutionGate)
                if (ReferenceEquals(_pendingRoomOrchestration, intent)) _pendingRoomOrchestration = null;
            if (observe) ObserveOnlineTask(ObserveRoomOrchestrationPostAsync(intent.Id), "核对独立编排后继");
        }
    }

    // Save the epoch/time high-water BEFORE writing the newly active room profile. If the
    // assistant dies immediately after that profile commit, BGI's old online snapshot is rejected.
    private void PrepareRoomOrchestrationCutover(RoomOrchestrationIntent intent, string targetIdentity)
    {
        var record = ReadRoomOrchestrationExecution(intent.Id) ?? throw new IOException("原编排切换记录不可读");
        if (!RoomServerAddress.TryNormalize(record.Target.TargetServerUrl, out var server)) throw new IOException("目标服务器无效");
        var now = DateTime.UtcNow.Ticks;
        lock (_roomOrchestrationExecutionGate)
        {
            // The existing room remains authoritative until the target profile is committed.
            // Keep its old cutoff if target ready succeeded but the local save later fails.
            _previousRoomOrchestrationCutoff = CurrentRoomOrchestrationCutoffLocked();
            _roomOrchestrationCutoff = new(new(record.Target.TargetProfileId, server, record.Target.TargetRoomCode,
                record.Source.PlayerUid), record.Epoch, now, _intentLifecycle.CurrentOnlineGeneration ?? 0);
        }
        if (!UpdateRoomOrchestrationExecution(intent.Id, old => old with
            { TargetIdentity = targetIdentity, CutoverIdentity = targetIdentity, CommittedAtUtc = now, SwitchState = "switching",
                Message = old.IsArtifactsPurchase && old.OnlineRevoked ? old.Message : "目标房间业务确认后正在提交本机档案" }))
            throw new IOException("切房信号截止未能保存，未提交本机档案");
    }

    private void ConfirmRoomOrchestrationCutover(RoomOrchestrationIntent intent)
    {
        if (!UpdateRoomOrchestrationExecution(intent.Id, old => old.IsArtifactsPurchase && old.OnlineRevoked
            ? old with { SwitchState = "switched", PostState = old.Target.HasPostAction ? "cancelled" : "none" }
            : old with { SwitchState = "switched", PostState = old.Target.HasPostAction ? "pending" : "none",
                Message = old.Target.DirectOnline ? "目标房间已就绪，等待直接上线"
                    : old.Target.RunAfterSwitch ? "目标房间已就绪，等待后继启动" : "目标房间已就绪，待命（未自动上线）" }))
        {
            if (ReadRoomOrchestrationExecution(intent.Id) is { IsArtifactsPurchase: true, Target.HasPostAction: true })
            {
                ObservePurchaseError("房间已切换，后继编号暂未保存，将继续核对并启动绑定任务");
                return;
            }
            intent.CancellationReason = "房间已切换，独立后继记录未保存，未启动";
            ObserveOnlineTask(intent.Lifetime.CancelAsync(), "取消未保存的编排后继");
        }
    }

    // Used before ApplyEdge for BOTH the event and snapshot paths. The ordinary in-session cut-off
    // is still applied by the caller. An old persisted BGI generation may not create a new intent.
    private bool SuppressPersistedRoomOrchestrationSignal(int gen, DateTime? at, BgiEpoch? epoch)
    {
        lock (_roomOrchestrationExecutionGate)
        {
            // Damaged orchestration evidence cannot authorize an old pre-start snapshot in an unknown room;
            // freshly produced ordinary online signals remain available after initialization.
            if (_roomOrchestrationUnreadableAtUtc > 0 && (!at.HasValue || at.Value.ToUniversalTime().Ticks <= _roomOrchestrationUnreadableAtUtc))
                return true;
            return CurrentRoomOrchestrationCutoffLocked() is { } cutoff
                && (!at.HasValue || at.Value.ToUniversalTime().Ticks <= cutoff.AtUtc
                    || CoordinatedBatchLoop.SameEpoch(epoch, cutoff.Epoch) && gen <= cutoff.Generation);
        }
    }

    private static bool SameRoomOrchestrationJob(string? expected, string? actual)
        => Guid.TryParse(expected, out var a) && Guid.TryParse(actual, out var b) && a == b;

    private async Task<BgiTaskQueueStatus?> ReadRoomOrchestrationPostAsync(RoomOrchestrationExecutionRecord record, CancellationToken ct)
    {
        if (record.Policy.SpecifiedTaskType == "workflow")
        {
            TaskCenterHost? host;
            lock (_taskCenterHostGate) host = _taskCenterHost;
            return host is null ? null : await host.QueryRoomOrchestrationWorkflowAsync(record.RunId ?? "", record.IntentId, ct).ConfigureAwait(false);
        }
        var ext = _externalClient;
        if (ext is not { State: BgiExternalLinkState.Ready } || !CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch)) return null;
        var status = await ext.QueryTaskQueueStatusByKeyAsync(CommandExecutor.RoomOrchestrationTaskKey(record.IntentId), ct).ConfigureAwait(false);
        return ReferenceEquals(ext, _externalClient) && CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch) ? status : null;
    }

    private string? ClosedPurchaseRefusal(RoomOrchestrationExecutionRecord record)
        => Volatile.Read(ref _taskCenterHost) is { } host ? host.BoundPurchaseQueueRefusal(record.IntentId, record.Epoch)
            : Services.TaskCenterHost.ClosedPurchaseQueueRefusal(record.IntentId, record.Epoch);

    private bool ReconcileClosedPurchaseSuccessor(RoomOrchestrationExecutionRecord record, string? supersedingReason = null)
    {
        if (!MayRecoverPurchaseQueueRefusal(record) || ClosedPurchaseRefusal(record) is not { } refusal) return false;
        var closed = false;
        UpdateRoomOrchestrationExecution(record.IntentId, old =>
        {
            // An observation read before a subsequent send must not clear its marker. The caller
            // can read again after any concurrent revocation/result update.
            if (old.Revision != record.Revision) return old;
            closed = true;
            return RestoreClosedPurchaseSuccessor(old, refusal, supersedingReason);
        }, reasonCode: refusal);
        return closed;
    }

    /// <summary>A queued direct successor is not an active BGI root yet. Do not let it start late
    /// after the next coordinated batch has chosen its takeover target. Cancel only its exact retained job.</summary>
    private async Task<bool> ResolveQueuedRoomOrchestrationBeforeBatchAsync(CancellationToken ct)
    {
        RoomOrchestrationExecutionRecord[] candidates;
        lock (_roomOrchestrationExecutionGate)
            candidates = _roomOrchestrationExecutions.Values.Where(record => record.SubmitAttempted
                && record.SwitchState == "switched" && record.Policy.SpecifiedTaskType != "workflow"
                && record.PostState is not ("completed" or "failed" or "cancelled")
                && IsRoomOrchestrationTarget(record, _config, RoomCode)).ToArray();
        foreach (var record in candidates)
        {
            if (_externalClient is not { State: BgiExternalLinkState.Ready } ext
                || !CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch))
            {
                // A confirmed exited process cannot own a queued task in the replacement BGI.
                // Its historical result remains unknown; never treat exit as task success or replay it.
                if (CommandExecutor.ProbeOriginalBgiProcess(record.Epoch) != false) return false;
                UpdateRoomOrchestrationExecution(record.IntentId, old => old with
                { PostState = "unknown", OnlineRevoked = true, Message = "原后继执行进程已退出，结果未确认；不会重发" });
                RevokeRoomOrchestrationOnline("原后继执行进程已退出", onlyId: record.IntentId);
                continue;
            }
            var key = CommandExecutor.RoomOrchestrationTaskKey(record.IntentId);
            var status = await ext.QueryTaskQueueStatusByKeyAsync(key, ct);
            if (status is null || !ReferenceEquals(ext, _externalClient) || !CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch)) return false;
            if (status.Status == "not_found")
            {
                var current = ReadRoomOrchestrationExecution(record.IntentId);
                if ((!record.IsArtifactsPurchase && record.JobId is null)
                    || current is { SubmitAttempted: false } or { PostState: "completed" or "failed" or "cancelled" }) continue;
                if (current is not null && status.IdempotencyKey == key && CoordinatedBatchLoop.SameEpoch(current.Epoch, status.Epoch)
                    && ReconcileClosedPurchaseSuccessor(current, "新的联机批次正在受理")) continue;
            }
            if (status.IdempotencyKey != key || !CoordinatedBatchLoop.SameEpoch(record.Epoch, status.Epoch)
                || status.TaskHandle is not { Length: > 0 } handle || record.JobId is { } accepted && !SameRoomOrchestrationJob(accepted, handle)) return false;
            if (status.Status is "running" or "completing") continue; // Already active: normal takeover owns it.
            if (status.ExecutionExitConfirmed && status.Status is "completed" or "failed" or "queueCancelled") continue;
            if (status.Status is not ("pending" or "queued")) return false;
            if (!(await ext.CancelOwnedTaskAsync(handle, record.Epoch, ct)).Success) return false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(ext, _externalClient) || !CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch)) return false;
                var ended = await ext.QueryTaskQueueStatusByKeyAsync(key, ct);
                if (ended?.Status == "not_found" && ReadRoomOrchestrationExecution(record.IntentId) is { PostState: "completed" or "failed" or "cancelled" } terminal
                    && SameRoomOrchestrationJob(handle, terminal.JobId)) break;
                if (ended is { ExecutionExitConfirmed: true } && ended.IdempotencyKey == key
                    && SameRoomOrchestrationJob(handle, ended.TaskHandle) && CoordinatedBatchLoop.SameEpoch(record.Epoch, ended.Epoch)
                    && ended.Status is "completed" or "failed" or "queueCancelled") break;
                await Task.Delay(200, ct);
            }
        }
        return true;
    }

    internal static (string State, string Detail, string? Code) DescribeRoomSuccessor(BgiTaskQueueStatus status, string taskType, string name)
    {
        var workflow = taskType == "workflow";
        var task = $"{RoomOrchestrationPresentation.TaskType(taskType)}「{name}」（{(workflow ? "运行编号" : "作业编号")} {status.TaskHandle}）";
        if (status.ExecutionExitConfirmed && status.Status is "completed" or "failed" or "queueCancelled")
        {
            if (status.Cancelled || status.Status == "queueCancelled")
                return ("cancelled", task + "已取消", status.ErrorCode ?? "start_cancelled");
            return status.Status == "completed" ? ("completed", task + "执行完成", null)
                : ("failed", task + "执行失败：" + (status.ErrorMessage ?? status.ErrorCode ?? "未返回详情"), status.ErrorCode ?? "execution_failed");
        }
        return status.Status switch
        {
            "pending" or "queued" => ("queued", task + (workflow ? "已登记，等待执行" : "已入队，等待执行"), null),
            "waiting" when workflow => ("queued", task + "已登记，正在等待执行条件", null),
            "running" or "completing" => ("running", task + "执行中", null),
            _ => ("unknown", task + "执行结果待核对，未重复提交", status.ErrorCode ?? "result_unknown")
        };
    }

    private static bool ShouldObserveRoomOrchestrationPost(RoomOrchestrationExecutionRecord record)
        => record is { SwitchState: "switched", Target.RunAfterSwitch: true, ResultAcknowledged: false }
            && (record.SubmitAttempted || record.IsArtifactsPurchase && record.PostState == "unknown");

    private async Task ObserveRoomOrchestrationPostAsync(string id)
    {
        DateTimeOffset? unavailableSince = null;
        while (!_disposing && ReadRoomOrchestrationExecution(id) is { } record && ShouldObserveRoomOrchestrationPost(record))
        {
            using var call = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var workflow = record.Policy.SpecifiedTaskType == "workflow";
                var expected = workflow ? record.IntentId : CommandExecutor.RoomOrchestrationTaskKey(record.IntentId);
                var status = await ReadRoomOrchestrationPostAsync(record, call.Token);
                var exact = status is { TaskHandle.Length: > 0 } && status.IdempotencyKey == expected
                    && CoordinatedBatchLoop.SameEpoch(record.Epoch, status.Epoch)
                    && (workflow ? (record.RunId is null || record.RunId == status.TaskHandle)
                            && status.RoomIdentity == record.TargetIdentity && status.StopVersion == record.StopVersion
                        : Guid.TryParse(status.TaskHandle, out var handle) && handle != Guid.Empty
                            && (record.JobId is null || SameRoomOrchestrationJob(record.JobId, status.TaskHandle)));
                if (exact && status is not null)
                {
                    var (postState, detail, code) = DescribeRoomSuccessor(status, record.Policy.SpecifiedTaskType, record.Policy.SpecifiedTaskName);
                    var terminal = postState is "completed" or "failed" or "cancelled";
                    if (record.PostState is ("completed" or "failed" or "cancelled") && record.PostState != postState) return;
                    var saved = UpdateRoomOrchestrationExecution(id, old => !ShouldObserveRoomOrchestrationPost(old) ? old : old with
                    {
                        SubmitAttempted = true, JobId = workflow ? null : status.TaskHandle, RunId = workflow ? status.TaskHandle : null,
                        WireRunId = workflow ? status.WorkflowRunId : null,
                        PostState = postState, Message = detail,
                        OnlineRevoked = old.OnlineRevoked || postState is "failed" or "cancelled" || status.StopRequested,
                        ResultAcknowledged = old.ResultAcknowledged || workflow && terminal
                    }, requireDurable: terminal && record.IsArtifactsPurchase, reasonCode: code);
                    if (!saved && terminal && record.IsArtifactsPurchase)
                    {
                        await Task.Delay(1500);
                        continue;
                    }
                    if (postState is "failed" or "cancelled" || status.StopRequested) RevokeRoomOrchestrationOnline(detail, onlyId: id);
                    if (terminal && (workflow || record.ResultAcknowledged)) return;
                    var reconciled = workflow || await TaskCenterHost.ReconcileRoomOrchestrationTaskAsync(id, record.Epoch, status, call.Token);
                    if (terminal && saved && reconciled && status.Epoch is { } epoch && _externalClient is { State: BgiExternalLinkState.Ready } ext
                        && CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch)
                        && await ext.AcknowledgeTaskResultAsync(expected, status.TaskHandle!, epoch, call.Token))
                    {
                        UpdateRoomOrchestrationExecution(id, old => old with { ResultAcknowledged = true });
                        return;
                    }
                    unavailableSince = null;
                }
                else if (!workflow && (status is null || status.Status == "not_found" && status.IdempotencyKey == expected
                    && CoordinatedBatchLoop.SameEpoch(record.Epoch, status.Epoch)) && ReconcileClosedPurchaseSuccessor(record))
                {
                    ResumeUnsentPurchasePost();
                    return;
                }
                else if (record.PostState is not ("completed" or "failed" or "cancelled"))
                {
                    UpdateRoomOrchestrationExecution(id, old => !old.SubmitAttempted || old.PostState is "completed" or "failed" or "cancelled" ? old
                        : old with { PostState = "unknown", Message = "原后继任务身份或状态暂未确认，未重复提交" }, reasonCode: "result_unknown");
                    unavailableSince ??= DateTimeOffset.UtcNow;
                }
                if (record.OnlineGeneration != 0 && !record.OnlineRevoked
                    && _externalClient is { State: BgiExternalLinkState.Ready } peer && CoordinatedBatchLoop.SameEpoch(peer.ServerEpoch, record.Epoch)
                    && await peer.ReadStateContinuationStopVersionAsync(record.Epoch, call.Token) is { } stop && stop != record.StopVersion)
                    RevokeRoomOrchestrationOnline("后继任务停止授权已撤销", onlyId: id);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or InvalidOperationException or JsonException)
            {
                unavailableSince ??= DateTimeOffset.UtcNow;
                if (record.PostState is not ("completed" or "failed" or "cancelled"))
                    UpdateRoomOrchestrationExecution(id, old => !old.SubmitAttempted || old.PostState is "completed" or "failed" or "cancelled" ? old
                        : old with { PostState = "unknown", Message = "原后继任务状态暂不可读，未重新提交：" + ex.Message },
                        reasonCode: PurchaseFailureCode(ex, "result_unknown"));
            }
            if (unavailableSince is { } since && DateTimeOffset.UtcNow - since > TimeSpan.FromMinutes(2)
                && (!record.IsArtifactsPurchase || CommandExecutor.ProbeOriginalBgiProcess(record.Epoch) == false
                    || DateTimeOffset.UtcNow - since > TimeSpan.FromHours(6))) return;
            if (record.PostState is "completed" or "failed" or "cancelled" && record.ResultAcknowledged) return;
            await Task.Delay(1500).ConfigureAwait(false);
        }
    }

    // Find a successor by the actual BGI submission or workflow identity, including the race
    // where its first online marker arrives before the launcher's receipt reaches this assistant.
    private bool TryResolveRoomOrchestrationSignal(string? submissionKey, string? workflowRunId, out string? intentId)
    {
        intentId = null;
        if (submissionKey?.StartsWith("room-orchestration/", StringComparison.Ordinal) == true)
        {
            intentId = submissionKey["room-orchestration/".Length..];
            return true;
        }
        if (string.IsNullOrWhiteSpace(workflowRunId)) return false;
        lock (_roomOrchestrationExecutionGate)
        {
            if (_roomOrchestrationExecutions.Values.FirstOrDefault(record => SameRoomOrchestrationJob(record.WireRunId, workflowRunId)) is { } known)
            { intentId = known.IntentId; return true; }
        }
        TaskCenterHost? host;
        lock (_taskCenterHostGate) host = _taskCenterHost;
        var run = host?.Runs.List().FirstOrDefault(item => SameRoomOrchestrationJob(item.WireRunId, workflowRunId));
        if (run is not null && Services.TaskCenterHost.IsRoomOrchestrationWorkflowRun(run))
        {
            intentId = run.Handoffs.Select(h => h.IntentKey).FirstOrDefault(key => key.StartsWith(RoomOrchestrationIntentPrefix, StringComparison.Ordinal));
            return true; // Known compiled successor without its local record must not fall through.
        }
        return host?.IsRoomOrchestrationWorkflowSignal(workflowRunId) == true;
    }

    private async Task<bool> VerifyRoomOrchestrationMailboxSignalAsync(string id, string? workflowRunId, string? jobId,
        string? submissionKey, long stopVersion, BgiEpoch? epoch, string kind, string? targetName, CancellationToken ct)
    {
        var record = ReadRoomOrchestrationExecution(id);
        if (record is null || _roomOrchestrationExecutionUnreadable || jobId is not { Length: > 0 }
            || submissionKey is not { Length: > 0 } || !CoordinatedBatchLoop.SameEpoch(epoch, record.Epoch)
            || stopVersion != record.StopVersion || !_config!.RoomProfiles.Any(profile => profile.Id == record.Target.TargetProfileId
                && (kind == "online" || string.Equals(profile.Name, targetName, StringComparison.OrdinalIgnoreCase)))) return false;
        return await VerifyRoomOrchestrationSignalIdentityAsync(record, workflowRunId, jobId, submissionKey, ct);
    }

    private bool IsDirectOnlineTargetCurrent(RoomOrchestrationExecutionRecord record, SignalRClient? expectedClient = null)
        => IsRoomOrchestrationTargetCurrent(record) && _signalRClient is { } client
            && (expectedClient is null || ReferenceEquals(client, expectedClient))
            && client.DesktopControlUid == record.Source.PlayerUid && client.DesktopControlContext == record.TargetIdentity;

    // Purchase synchronization must not publish an Armed direct-online generation on
    // the side before its dedicated report has durably crossed the first write boundary.
    private bool IsUnconfirmedPurchaseDirectOnlineGeneration(int generation)
        => GetRoomOrchestrationOnlineOrigin(generation) is { } origin
            && ReadRoomOrchestrationExecution(origin.IntentId) is
                { IsArtifactsPurchase: true, Target.DirectOnline: true, OnlineConfirmed: false } record
            && (record.OnlineGeneration == 0 || record.OnlineGeneration == generation);

    private async Task ReportRoomOrchestrationDirectOnlineAsync(RoomOrchestrationIntent intent,
        RoomOrchestrationExecutionRecord record, CancellationToken ct)
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        var client = _signalRClient;
        var purchase = record.IsArtifactsPurchase;
        if (record.OnlineRevoked || record.PostState != "pending" || !HasUnstartedPurchasePost(record))
            throw new OperationCanceledException("原直接上线授权已变化", ct);
        if (roomEffect is null || client is null || !IsDirectOnlineTargetCurrent(record, client))
        {
            if (purchase && IsRoomOrchestrationTarget(record, _config, RoomCode))
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待目标房间直接上线通道就绪");
            throw new OperationCanceledException("目标房间或本机成员的上线授权已变化", ct);
        }
        if (!client.SupportsCoordinatedStart) throw new InvalidOperationException("目标房间服务器不支持联机上线");
        if (!TryEnterConfigTransferOperation("online", out var transfer))
        {
            if (purchase) throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, ConfigTransferBlockedMessage);
            throw new InvalidOperationException(ConfigTransferBlockedMessage);
        }
        using var configurationOperation = transfer;
        RequireRoomOrchestrationIntent(intent, ct);
        var context = CurrentControlContext();
        int generation;
        if (HasUnwrittenPurchaseDirectOnline(record))
        {
            generation = record.OnlineGeneration;
            // Restore only this unwritten generation; no ordinary/reconnect resend is armed.
            _intentLifecycle.RestoreArtifactsPurchaseIntent(generation, new(intent.Id, generation, context),
                monotonicTimestamp: record.IntentTimestamp);
            if (_intentLifecycle.ArmedOnlineGeneration != generation || GetRoomOrchestrationOnlineOrigin(generation)?.IntentId != intent.Id)
                throw new OperationCanceledException("本机已有更新的上线意图", ct);
        }
        else
        {
            generation = _intentLifecycle.RaiseLocalIntent("command", intent.Id, context, onlyIfIdle: true);
            if (generation <= 0) throw new OperationCanceledException("本机已有更新的上线意图", ct);
            if (!BindRoomOrchestrationOnline(intent.Id, generation, DateTime.UtcNow.Ticks, null, null, null, purchaseDirect: purchase))
            {
                if (purchase && ReadRoomOrchestrationExecution(intent.Id) is { OnlineRevoked: false })
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待保存原直接上线身份");
                throw new OperationCanceledException("本机直接上线身份未保存", ct);
            }
        }

        var sent = false;
        bool? accepted = null;
        try
        {
            if (!await VerifyRoomOrchestrationOnlineReportAsync(generation, intent.Id, ct) || !IsDirectOnlineTargetCurrent(record, client))
            {
                if (purchase && ReadRoomOrchestrationExecution(intent.Id) is { OnlineRevoked: false }
                    && IsRoomOrchestrationTarget(record, _config, RoomCode))
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "正在核对原房间及停止授权，尚未发送直接上线");
                throw new OperationCanceledException("本机成员、目标房间或原停止权限已变化", ct);
            }
            RequireRoomOrchestrationIntent(intent, ct);
            if (!purchase) sent = true;
            accepted = await client.ReportRoomChainOnlineAsync(generation, ct, beforeWriting: purchase ? MarkWriting : null,
                prepareDirect: purchase ? async token =>
                    await PrepareArtifactsPurchaseOnlineCoreAsync(client, generation, true, preregister: false, token)
                    && await VerifyRoomOrchestrationOnlineReportAsync(generation, intent.Id, token) : null);
            if (accepted == false) throw new InvalidOperationException("目标房间拒绝本机直接上线");
            if (!await VerifyRoomOrchestrationOnlineReportAsync(generation, intent.Id, ct) || !IsDirectOnlineTargetCurrent(record, client))
                throw new OperationCanceledException("原上线授权已变化", ct);
            RequireRoomOrchestrationIntent(intent, ct);
            if (!UpdateRoomOrchestrationExecution(intent.Id, old => old.OnlineRevoked ? old : old with
                { OnlineConfirmed = true, PostState = "completed", Message = "目标房间已确认本机直接上线" })
                || ReadRoomOrchestrationExecution(intent.Id) is not { OnlineConfirmed: true, OnlineRevoked: false })
                throw new OperationCanceledException("本机直接上线回执未能确认", ct);
            // As with a BGI room chain, the receipt belongs to this exact connection. A new
            // connection must never replay the direct action as an ordinary online report.
            AddLog($"已确认在房间 {client.CurrentRoomCode} 直接上线");
        }
        catch (Exception ex) when (purchase && !sent && !intent.Lifetime.IsCancellationRequested
            && (ex is BgiNotSentException or IOException or TimeoutException or ObjectDisposedException
                || ex is OperationCanceledException && ct.IsCancellationRequested)
            && _ordinaryStopInProgress == 0 && _localResetGate.CurrentCount != 0
            && ReadRoomOrchestrationExecution(intent.Id) is { OnlineRevoked: false } waiting
            && HasUnwrittenPurchaseDirectOnline(waiting) && IsRoomOrchestrationTarget(waiting, _config, RoomCode)
            && GetRoomOrchestrationOnlineOrigin(generation)?.IntentId == intent.Id)
        {
            _intentLifecycle.RevokeArmedIntent(generation, "保留原直接上线，暂不登记", intent.Id);
            throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, ex.Message);
        }
        catch (Exception ex)
        {
            var unknown = sent && accepted is null;
            var message = unknown ? "目标房间的直接上线回执未确认：" + ex.Message
                : intent.Lifetime.IsCancellationRequested ? intent.CancellationReason : ex.Message;
            UpdateRoomOrchestrationExecution(intent.Id, old => old with
            {
                OnlineRevoked = true, OnlineConfirmed = false,
                PostState = unknown ? "unknown" : ex is OperationCanceledException ? "cancelled" : "failed", Message = message
            });
            _intentLifecycle.RevokeArmedIntent(generation, message, intent.Id);
            if (sent && accepted != false)
                ObserveOnlineTask(RetractRoomOrchestrationOnlineReportAsync(generation, client, intent.Id), "撤回原目标房间的直接上线");
            AddLog(message);
        }

        void MarkWriting()
        {
            RequireRoomOrchestrationIntent(intent, ct);
            if (RoomOrchestrationHasBlockingBatch(purchasePost: true))
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "直接上线前当前任务状态变化，等待重新核对");
            if (!UpdateRoomOrchestrationExecution(intent.Id, old =>
                {
                    RequireRoomOrchestrationIntent(intent, ct);
                    if (!HasUnwrittenPurchaseDirectOnline(old) || old.PostState != "pending" || old.OnlineGeneration != generation
                        || _intentLifecycle.ArmedOnlineGeneration != generation
                        || GetRoomOrchestrationOnlineOrigin(generation)?.IntentId != intent.Id)
                        throw new OperationCanceledException("原直接上线身份已被撤销或替换", ct);
                    if (!IsDirectOnlineTargetCurrent(old, client))
                        throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "直接上线前目标房间连接变化");
                    return old with { DirectOnlineSendAttempted = true };
                }, requireDurable: true))
                throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "未发送直接上线，等待保存发送边界");
            sent = true;
        }
    }

    private async Task<bool> ReportRoomOrchestrationMailboxOnlineAsync(string id, string? workflowRunId, string jobId,
        string key, long stopVersion, BgiEpoch? epoch, DateTime receivedAt, CancellationToken ct)
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null) return false;
        await _roomOrchestrationOnlineGate.WaitAsync(ct);
        try
        {
            var record = ReadRoomOrchestrationExecution(id);
            if (record is null || !ValidRoomOrchestrationSignalTime(record, receivedAt.Ticks) || AssistantRoomHasBatch()
                || !await VerifyRoomOrchestrationMailboxSignalAsync(id, workflowRunId, jobId, key, stopVersion, epoch, "online", null, ct)) return false;
            var gen = _intentLifecycle.RaiseLocalIntent("command", id, CurrentControlContext());
            _workflowOnlineOrigin = null;
            if (!BindRoomOrchestrationOnline(id, gen, receivedAt.Ticks, workflowRunId, jobId, key)) return false;
            _intentLifecycle.NoteReportPending(gen);
            return await ReportOnlineEventTrackedAsync(gen, id);
        }
        finally { _roomOrchestrationOnlineGate.Release(); }
    }

    private bool HandleRoomOrchestrationOnlineSignal(int gen, DateTime? triggeredAtUtc, string? workflowRunId,
        string? jobId, string? submissionKey, long? stopVersion, BgiEpoch? epoch)
    {
        if (!TryResolveRoomOrchestrationSignal(submissionKey, workflowRunId, out var id)) return false;
        if (id is not null && gen > 0 && triggeredAtUtc is { } at && jobId is { Length: > 0 }
            && submissionKey is { Length: > 0 } && stopVersion is { } version && epoch is not null)
            ObserveOnlineTask(ProcessRoomOrchestrationOnlineSignalAsync(id, gen, at.ToUniversalTime().Ticks,
                workflowRunId, jobId, submissionKey, version, epoch), "核对编排后继上线信号");
        return true; // Never fall through to the ordinary online path with partial successor metadata.
    }

    private async Task ProcessRoomOrchestrationOnlineSignalAsync(string id, int gen, long atUtc, string? workflowRunId,
        string jobId, string submissionKey, long stopVersion, BgiEpoch epoch)
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null) return;
        await _roomOrchestrationOnlineGate.WaitAsync();
        try
        {
            var record = ReadRoomOrchestrationExecution(id);
            if (record is null || gen <= record.OnlineGeneration || _roomOrchestrationExecutionUnreadable
                || stopVersion != record.StopVersion || !CoordinatedBatchLoop.SameEpoch(epoch, record.Epoch)
                || !ValidRoomOrchestrationSignalTime(record, atUtc)) return;
            using var call = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (!await VerifyRoomOrchestrationSignalIdentityAsync(record, workflowRunId, jobId, submissionKey, call.Token)) return;
            if (ReadRoomOrchestrationExecution(id) is not { OnlineRevoked: false }) return;
            var edge = _intentLifecycle.ApplyEdge(gen, new DateTime(atUtc, DateTimeKind.Utc), out var reportGen, id, CurrentControlContext());
            if (edge != OnlineEdgeResult.Accepted) return;
            if (!BindRoomOrchestrationOnline(id, reportGen, atUtc, workflowRunId, jobId, submissionKey)) return;
            _workflowOnlineOrigin = null;
            _intentLifecycle.NoteReportPending(reportGen);
            await ReportOnlineEventTrackedAsync(reportGen, id);
        }
        finally { _roomOrchestrationOnlineGate.Release(); }
    }

    private static bool ValidRoomOrchestrationSignalTime(RoomOrchestrationExecutionRecord record, long atUtc)
        => record.CommittedAtUtc > 0 && atUtc > record.CommittedAtUtc && atUtc <= DateTime.UtcNow.Ticks
            && DateTime.UtcNow.Ticks - atUtc < RoomOrchestrationSignalLifetime.Ticks;

    private bool BindRoomOrchestrationOnline(string id, int generation, long atUtc, string? workflowRunId, string? jobId, string? submissionKey,
        bool purchaseDirect = false)
    {
        var saved = UpdateRoomOrchestrationExecution(id, old => old.OnlineRevoked || generation <= old.OnlineGeneration
            || old.Target.DirectOnline && old.OnlineGeneration != 0 ? old : old with
        {
            OnlineGeneration = generation, OnlineTriggeredAtUtc = atUtc, OnlineJobId = jobId,
            OnlineSubmissionKey = submissionKey, OnlineWorkflowRunId = workflowRunId, OnlineConfirmed = false,
            DirectOnlineSendAttempted = purchaseDirect ? false : old.DirectOnlineSendAttempted,
            WireRunId = workflowRunId ?? old.WireRunId
        }, requireDurable: purchaseDirect);
        if (saved && ReadRoomOrchestrationExecution(id) is { OnlineRevoked: false } current && current.OnlineGeneration == generation) return true;
        _intentLifecycle.RevokeArmedIntent(generation, "编排上线身份未保存或已撤销", id);
        return false;
    }

    private async Task<BgiExternalClient?> VerifyRoomOrchestrationOnlineFenceAsync(RoomOrchestrationExecutionRecord record, CancellationToken ct)
    {
        if (_externalClient is not { State: BgiExternalLinkState.Ready } ext || !CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch))
        {
            if (IsConfirmedPurchaseOnline(record) && _purchaseState?.Completion != null)
            {
                // 已派发的个人完成动作由 ApplyPurchaseCompletionAsync 核对原进程退出与新进程停止状态。
                // 保留报名供同步，不能在状态刷新时先撤销它。
                return GetBoundTaskCenterClient();
            }
            if (!HasUnwrittenPurchaseDirectOnline(record) && CommandExecutor.ProbeOriginalBgiProcess(record.Epoch) == false)
                RevokeRoomOrchestrationOnline("原后继进程已退出，编排上线授权撤销", onlyId: record.IntentId);
            return null;
        }
        var stop = await ext.ReadStateContinuationStopVersionAsync(record.Epoch, ct);
        if (stop is null) return null;
        if (stop != record.StopVersion)
        {
            RevokeRoomOrchestrationOnline("原后继停止授权已撤销", onlyId: record.IntentId);
            return null;
        }
        return ReferenceEquals(ext, _externalClient) && CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch) ? ext : null;
    }

    private async Task<bool> VerifyRoomOrchestrationSignalIdentityAsync(RoomOrchestrationExecutionRecord record, string? workflowRunId,
        string jobId, string submissionKey, CancellationToken ct)
    {
        if (record.OnlineRevoked || record.SwitchState != "switched" || !record.SubmitAttempted || !IsRoomOrchestrationTargetCurrent(record)
            || record.PostState is "failed" or "cancelled" || _ordinaryStopInProgress != 0 || _localResetGate.CurrentCount == 0) return false;
        var ext = await VerifyRoomOrchestrationOnlineFenceAsync(record, ct);
        if (ext is null) return false;
        if (record.Policy.SpecifiedTaskType == "workflow")
        {
            var status = await TaskCenterHost.QueryRoomOrchestrationWorkflowAsync(record.RunId ?? "", record.IntentId, ct);
            if (status is not { TaskHandle.Length: > 0, StopRequested: false } || status.IdempotencyKey != record.IntentId
                || !SameRoomOrchestrationJob(status.WorkflowRunId, workflowRunId) || status.RoomIdentity != record.TargetIdentity
                || status.StopVersion != record.StopVersion
                || !CoordinatedBatchLoop.SameEpoch(record.Epoch, status.Epoch)
                || status.Cancelled || status.Status is "failed" or "queueCancelled") return false;
            var run = TaskCenterHost.Runs.Load(status.TaskHandle);
            if (run is null || run.StopRequested) return false;
            bool MatchesSubmission(WorkflowSubmission? submission) => submission is not null
                && submission.Key == submissionKey && SameRoomOrchestrationJob(submission.JobId, jobId)
                && submission.Epoch == WorkflowStopAuthority.Epoch(record.Epoch);
            if (!MatchesSubmission(run.CurrentSubmission) && !run.SubmissionHistory.Any(MatchesSubmission)) return false;
        }
        else
        {
            if (workflowRunId is not null || submissionKey != CommandExecutor.RoomOrchestrationTaskKey(record.IntentId)) return false;
            if (record.JobId is { } accepted && !SameRoomOrchestrationJob(accepted, jobId)) return false;
            if (record.PostState != "completed" || record.JobId is null)
            {
                var status = await ext.QueryTaskQueueStatusByKeyAsync(submissionKey, ct);
                if (status is null || status.IdempotencyKey != submissionKey || !SameRoomOrchestrationJob(status.TaskHandle, jobId)
                    || !CoordinatedBatchLoop.SameEpoch(record.Epoch, status.Epoch) || status.Cancelled
                    || status.Status is not ("pending" or "running" or "completed")) return false;
            }
        }
        return IsRoomOrchestrationTargetCurrent(record) && ReferenceEquals(ext, _externalClient)
            && CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch)
            && ReadRoomOrchestrationExecution(record.IntentId) is { OnlineRevoked: false, PostState: not ("failed" or "cancelled") };
    }

    private OnlineIntentLifecycle.OrchestrationOrigin? GetRoomOrchestrationOnlineOrigin(int generation)
    {
        var origin = _intentLifecycle.CurrentOrchestrationOrigin;
        return origin is not null && origin.Generation == generation ? origin : null;
    }

    private async Task RetractRoomOrchestrationOnlineReportAsync(int generation, SignalRClient originalClient, string intentId)
    {
        var record = ReadRoomOrchestrationExecution(intentId);
        if (record is null || record.OnlineGeneration != generation || !record.OnlineRevoked || !ReferenceEquals(originalClient, _signalRClient)
            || !IsRoomOrchestrationTarget(record, _config, RoomCode) || record.Target.DirectOnline && !IsDirectOnlineTargetCurrent(record)
            || _intentLifecycle.State == OnlineIntentState.Executing
            || _intentLifecycle.ArmedOnlineGeneration is not null && GetRoomOrchestrationOnlineOrigin(generation)?.IntentId != intentId) return;
        _intentLifecycle.RevokeArmedIntent(generation, "旧编排上线的迟到回执已撤销", intentId);
        if (record.Target.DirectOnline && record.TargetIdentity is { } context)
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await originalClient.WithdrawRoomChainOnlineAsync(context, generation, budget.Token);
        }
        else await originalClient.ReportOnlineEventAsync(generation, false);
    }

    private bool IsRoomOrchestrationOnlineGeneration(int generation) => GetRoomOrchestrationOnlineOrigin(generation) is not null;

    private async Task<bool> VerifyRoomOrchestrationOnlineReportAsync(int generation, string? expectedIntentId = null,
        CancellationToken ct = default)
    {
        var origin = GetRoomOrchestrationOnlineOrigin(generation);
        if (origin is null) return expectedIntentId is null;
        if (expectedIntentId is not null && origin.IntentId != expectedIntentId) return false;
        if (origin.ControlContext != CurrentControlContext())
        {
            RevokeRoomOrchestrationOnline("原编排上线控制身份已变化", onlyId: origin.IntentId);
            return false;
        }
        var record = ReadRoomOrchestrationExecution(origin.IntentId);
        if (record is null || record.OnlineGeneration != generation) return false;
        if (record.OnlineRevoked || record.PostState is "failed" or "cancelled"
            || !record.Target.DirectOnline && !record.OnlineConfirmed && !ValidRoomOrchestrationSignalTime(record, record.OnlineTriggeredAtUtc))
        {
            RevokeRoomOrchestrationOnline("上线信号原授权已撤销或过期", onlyId: record.IntentId);
            return false;
        }
        try
        {
            using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
            call.CancelAfter(TimeSpan.FromSeconds(10));
            if (_roomOrchestrationExecutionUnreadable) return false;
            if (record.Target.DirectOnline)
            {
                // 已在团购房确认的报名由团购同步核对新连接。换连接本身不撤销，也不重放直接上线。
                var mayWaitForConnection = HasUnwrittenPurchaseDirectOnline(record) && IsRoomOrchestrationTarget(record, _config, RoomCode);
                if (record.SwitchState != "switched" || !IsDirectOnlineTargetCurrent(record) && !IsConfirmedPurchaseOnline(record) && !mayWaitForConnection
                    || _ordinaryStopInProgress != 0 || _localResetGate.CurrentCount == 0)
                {
                    RevokeRoomOrchestrationOnline("原直接上线的成员或目标房间会话已变化", onlyId: record.IntentId);
                    return false;
                }
                return await VerifyRoomOrchestrationOnlineFenceAsync(record, call.Token) is not null
                    && IsDirectOnlineTargetCurrent(record) && GetRoomOrchestrationOnlineOrigin(generation) == origin
                    && ReadRoomOrchestrationExecution(record.IntentId) is { OnlineRevoked: false };
            }
            return record.OnlineJobId is { } job && record.OnlineSubmissionKey is { } key
                && await VerifyRoomOrchestrationSignalIdentityAsync(record, record.OnlineWorkflowRunId, job, key, call.Token)
                && GetRoomOrchestrationOnlineOrigin(generation) == origin;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or InvalidOperationException or JsonException)
        { return false; }
    }

    private void NoteRoomOrchestrationOnlineReported(int generation, string? expectedIntentId = null)
    {
        var origin = GetRoomOrchestrationOnlineOrigin(generation);
        if (origin is not null && (expectedIntentId is null || origin.IntentId == expectedIntentId))
            UpdateRoomOrchestrationExecution(origin.IntentId, old => old.OnlineRevoked || old.OnlineGeneration != generation
                ? old : old with { OnlineConfirmed = true });
    }

    private void RevokeRoomOrchestrationOnline(string reason, string? onlyId = null, RoomOrchestrationRoomKey? departed = null)
    {
        RoomOrchestrationExecutionRecord[] records;
        lock (_roomOrchestrationExecutionGate)
            records = _roomOrchestrationExecutions.Values.Where(record => (onlyId is null || record.IntentId == onlyId)
                && (departed is null || record.Target.TargetProfileId == departed.ProfileId
                    && RoomServerAddress.Same(record.Target.TargetServerUrl, departed.ServerUrl)
                    && record.Target.TargetRoomCode == departed.RoomCode && record.Source.PlayerUid == departed.PlayerUid)).ToArray();
        foreach (var record in records)
        {
            UpdateRoomOrchestrationExecution(record.IntentId, old => old with { OnlineRevoked = true });
            // Only the exact still-armed generation is ours to withdraw. A new independent online
            // intent or an admitted batch remains on its original lifecycle.
            if (record.OnlineGeneration > 0 && (record.Target.DirectOnline || IsRoomOrchestrationTarget(record, _config, RoomCode))
                && GetRoomOrchestrationOnlineOrigin(record.OnlineGeneration)?.IntentId == record.IntentId
                && _intentLifecycle.RevokeArmedIntent(record.OnlineGeneration, reason, record.IntentId) && _signalRClient is { } client
                && !HasUnwrittenPurchaseDirectOnline(record) && (!record.Target.DirectOnline || IsDirectOnlineTargetCurrent(record)))
                ObserveOnlineTask(client.ReportOnlineEventAsync(record.OnlineGeneration, false), "撤回被撤销的编排上线");
        }
    }
}
