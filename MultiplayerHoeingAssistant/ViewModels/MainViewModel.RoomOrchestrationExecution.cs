using System.Diagnostics;
using System.IO;
using Mistletoe.Shared;
using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private const string RoomOrchestrationIntentPrefix = "room-orch-";
    private const string PurchaseWorkflowPrefix = Services.TaskCenterHost.PurchaseWorkflowPrefix;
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
        public string? PurchaseSwitchRequestId { get; init; }
        public string? PurchaseTargetBinding { get; init; }
        public string? SourceRoomInstanceId { get; init; }
        public string? TargetRoomInstanceId { get; init; }
        public long? PurchaseClockOriginUtc { get; init; }
        public long? PurchaseExcludedStopTimestamp { get; init; }
        public int? OnlineRawGeneration { get; init; }
        public long? OnlineIntentTimestamp { get; init; }
        public bool PurchaseStopRequested { get; init; }
        public string? PurchaseWorkflowIdentity { get; init; }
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
        // 仅在本次助手进程内比较原批次受理时间，不用历史切房记录覆盖重置。
        internal bool FromManualHoeing { get; init; }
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
    private bool _purchaseOrchestrationSavePending;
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
                    // 写入边界和确认回执分开。重启时有准确请求号的未决写入只能先查询。
                    var committedPurchase = IsCommittedPurchaseCutover(record);
                    if (committedPurchase) record = record with { SwitchState = "switched" };
                    else if (record is { IsArtifactsPurchase: true, SwitchState: "switching", CommittedAtUtc: > 0,
                            PurchaseSwitchRequestId.Length: > 0, OnlineRevoked: false }
                        && _unconfirmedRoomSwitch is { ReadyAttempted: true } prepared && MatchesPurchaseSwitch(record, prepared)
                        && _config?.ActiveRoomProfileId == record.Source.ProfileId && RoomCode == record.Source.RoomCode)
                    {
                        // 上次只写入了切房截止，档案仍是原房；必须先查两个房间，不能直接启动目标任务。
                        record = record with { CommittedAtUtc = 0, TargetIdentity = null, CutoverIdentity = null };
                    }
                    var departed = CanResumeDepartedPurchaseSwitch(record);
                    var pendingSwitch = CanResumeUnstartedPurchaseSwitch(record) || departed || CanRecheckPurchaseSwitch(record);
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
        foreach (var latest in interrupted.GroupBy(record => record.Source).Select(group => group
            .OrderByDescending(record => record.IsArtifactsPurchase && record.ReleaseBoundaryUtc > 0
                ? record.ReleaseBoundaryUtc : record.UpdatedAt.UtcDateTime.Ticks).First()))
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
        => record is { Target.DirectOnline: true, SubmitAttempted: false,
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
        => (record.IsArtifactsPurchase || HasUnwrittenPurchaseDirectOnline(record))
            && record is { SwitchState: "switched", PostState: "pending", SubmitAttempted: false,
                CommittedAtUtc: > 0, TargetIdentity.Length: > 0, JobId: null or "", RunId: null, WireRunId: null,
                OnlineRevoked: false, ResultAcknowledged: false, PurchaseSuccessorRetryBlockedReason: null }
            && HasUnstartedPurchasePost(record);

    private static string? PurchaseTargetBinding(AssistConfig config, RoomSwitchCompletion target)
    {
        if (!target.MatchesTarget(config)) return null;
        var profile = config.RoomProfiles.Single(p => p.Id == target.TargetProfileId);
        // 档案名可改。执行端、账号、房间凭据和成员授权必须仍属于原请求。
        var frozen = JsonSerializer.SerializeToUtf8Bytes(new { config.ClientInstanceId, config.PlayerUid, config.ObserverMode,
            profile.Id, profile.RoomCode, profile.Password, Members = (profile.TeamUids ?? []).Order(StringComparer.Ordinal).ToArray() });
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(frozen));
    }

    private static bool PurchaseBindingMatches(RoomOrchestrationExecutionRecord record, AssistConfig config)
        => record.PurchaseTargetBinding == null || record.PurchaseTargetBinding == PurchaseTargetBinding(config, record.Target);

    private static long PurchaseClockOrigin() => DateTime.UtcNow.Ticks - Stopwatch.GetElapsedTime(0).Ticks;

    // 同机 Stopwatch 跨进程共享计时基准。重启系统或时钟来源变化时，旧数值不能授权新进程。
    internal static bool PurchaseClockComparable(long? originUtc, long currentOriginUtc, long intent, long now)
        => intent > 0 && intent <= now && (originUtc == null || originUtc > 0
            && Math.Abs((double)originUtc.Value - currentOriginUtc) <= TimeSpan.FromSeconds(5).Ticks);

    private bool IsOriginalPurchaseSwitchSource(RoomOrchestrationExecutionRecord record)
        => record is { IsArtifactsPurchase: true, CommittedAtUtc: 0, SubmitAttempted: false, OnlineRevoked: false,
                JobId: null, RunId: null, OnlineGeneration: 0, PostState: "pending" or "none" }
            && record.IntentId.StartsWith("room-orch-purchase-", StringComparison.Ordinal)
            && record.Source.ProfileId == record.Target.SourceProfileId && record.Source.RoomCode == record.Target.SourceRoomCode
            && RoomServerAddress.Same(record.Source.ServerUrl, record.Target.SourceServerUrl)
            && !_roomSwitchRecordUnreadable && _config is { } config && config.PlayerUid == record.Source.PlayerUid
            && config.ActiveRoomProfileId == record.Source.ProfileId && RoomCode == record.Source.RoomCode
            && RoomServerAddress.Same(config.ServerUrl, record.Source.ServerUrl)
            && record.Target.MatchesSource(config) && record.Target.MatchesTarget(config) && PurchaseBindingMatches(record, config)
            && (record.PurchaseSwitchRequestId == null || !record.SourceContext.Contains('\n')
                || record.SourceContext.EndsWith("\n" + ControlSettingsIdentity(config, RoomCode), StringComparison.Ordinal));

    private bool CanResumeUnstartedPurchaseSwitch(RoomOrchestrationExecutionRecord record)
        => record is { SwitchState: "waiting", ConfirmedLeaveRequestId: null } && _unconfirmedRoomSwitch == null
            && IsOriginalPurchaseSwitchSource(record);

    private bool CanResumeDepartedPurchaseSwitch(RoomOrchestrationExecutionRecord record)
        => record.SwitchState == "switching" && IsOriginalPurchaseSwitchSource(record) && HasConfirmedDepartureBeforeReady(record);

    private bool HasConfirmedDepartureBeforeReady(RoomOrchestrationExecutionRecord record)
        => _unconfirmedRoomSwitch is { ReadyAttempted: false } pending && record.ConfirmedLeaveRequestId == pending.RequestId
            && !string.IsNullOrEmpty(record.ConfirmedLeaveRequestId) && MatchesPurchaseSwitch(record, pending);

    private bool CanRecheckPurchaseSwitch(RoomOrchestrationExecutionRecord record)
        => record is { SwitchState: "switching", PurchaseSwitchRequestId.Length: > 0, PurchaseTargetBinding.Length: > 0 }
            && _unconfirmedRoomSwitch is { } pending && IsOriginalPurchaseSwitchSource(record)
            && MatchesPurchaseSwitch(record, pending) && (record.ConfirmedLeaveRequestId == null
                || record.ConfirmedLeaveRequestId == pending.RequestId && pending.ReadyAttempted);

    private bool MatchesPurchaseSwitch(RoomOrchestrationExecutionRecord record, RoomSwitchRecord pending)
        => !_roomSwitchRecordUnreadable && pending.OrchestrationIntentId == record.IntentId
            && (record.PurchaseSwitchRequestId == null || pending.RequestId == record.PurchaseSwitchRequestId)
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
                || CanResumeDepartedPurchaseSwitch(record) || CanRecheckPurchaseSwitch(record)
                || NeedsPurchaseDirectReceipt(record) && IsRoomOrchestrationTarget(record, _config, RoomCode)
                || CanResumeUnsentPurchasePost(record) && IsRoomOrchestrationTarget(record, _config, RoomCode))
                && PurchaseSwitchRemaining(record, now) > TimeSpan.Zero);
        }
    }

    private int _purchaseWriteRechecking;

    private static bool NeedsPurchaseDirectReceipt(RoomOrchestrationExecutionRecord record)
        => record is { SwitchState: "switched", Target.DirectOnline: true, OnlineGeneration: > 0,
            PostState: "pending" or "unknown", DirectOnlineSendAttempted: true, OnlineRevoked: false, OnlineConfirmed: false };

    private bool TryRecheckPurchaseWrite()
    {
        RoomOrchestrationExecutionRecord? record;
        lock (_roomOrchestrationExecutionGate)
        {
            if (_pendingRoomOrchestration != null || _roomOrchestrationExecutionUnreadable || _ordinaryStopInProgress != 0 || _localResetGate.CurrentCount == 0) return false;
            if (_unconfirmedRoomSwitch is { OrchestrationIntentId: { } id })
            {
                record = _roomOrchestrationExecutions.GetValueOrDefault(id);
                if (record == null || !CanRecheckPurchaseSwitch(record)) return false;
            }
            else
            {
                record = _roomOrchestrationExecutions.Values.Where(r => NeedsPurchaseDirectReceipt(r)
                    && IsRoomOrchestrationTargetCurrent(r)).MaxBy(r => r.CommittedAtUtc);
                if (record == null) return false;
            }
            if (Interlocked.CompareExchange(ref _purchaseWriteRechecking, 1, 0) != 0) return true;
        }
        ObserveOnlineTask(RecheckAsync(), "核对团购切房写入回执");
        return true;

        async Task RecheckAsync()
        {
            var resume = false;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                if (NeedsPurchaseDirectReceipt(record)) resume = await RecheckPurchaseDirectReceiptAsync(record, timeout.Token);
                else resume = await RecheckPurchaseDepartureAsync(record, timeout.Token);
            }
            catch (SignalRClient.RoomJoinRejectedException ex)
            {
                UpdateRoomOrchestrationExecution(record.IntentId, old => old.OnlineRevoked ? old : old with
                {
                    SwitchState = old.SwitchState == "switched" ? "switched" : "unknown",
                    PostState = "cancelled", OnlineRevoked = true, Message = ex.Message
                }, reasonCode: "room_join_rejected");
                _intentLifecycle.RevokeArmedIntent(record.OnlineGeneration, ex.Message, record.IntentId);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or OperationCanceledException
                or System.Net.Http.HttpRequestException or System.Net.WebSockets.WebSocketException or GatewayErrorException or JsonException)
            {
                UpdateRoomOrchestrationExecution(record.IntentId, old => old.OnlineRevoked || old.OnlineConfirmed ? old : old with
                    { Message = "等待核对团购切房原请求：" + ex.Message }, reasonCode: "result_unknown");
            }
            finally { Volatile.Write(ref _purchaseWriteRechecking, 0); }
            if (resume) ResumeUnsentPurchasePost();
        }
    }

    private async Task<bool> RecheckPurchaseDepartureAsync(RoomOrchestrationExecutionRecord record, CancellationToken ct)
    {
        if (!await _assistantRoomSwitchGate.WaitAsync(0, ct)) return false;
        try
        {
            var pending = _unconfirmedRoomSwitch;
            if (pending == null || !CanRecheckPurchaseSwitch(record) || _config is not { } config || _disposing) return false;
            async Task<SignalRClient.PurchaseRoomAccess> ReadAsync(string id)
            {
                var profile = config.RoomProfiles.Single(p => p.Id == id);
                await using var probe = new MhaGatewayClient();
                await probe.ConnectAsync(config.GetRoomServerUrl(profile), config.BypassSystemProxy, ct);
                if (!StillCurrent()) throw new OperationCanceledException("原切房授权已改变");
                return await SignalRClient.ReadPurchaseRoomAccessAsync(probe, profile.RoomCode,
                    profile == config.ActiveRoomProfile ? config.ControlRoomPassword : profile.Password, pending.Uid, ct);
            }
            bool StillCurrent() => !_disposing && ReferenceEquals(config, _config) && pending == _unconfirmedRoomSwitch
                && ReadRoomOrchestrationExecution(record.IntentId) is { } current && CanRecheckPurchaseSwitch(current)
                && _ordinaryStopInProgress == 0 && _localResetGate.CurrentCount != 0 && !_intentLifecycle.IsOnlineReady;
            var source = await ReadAsync(record.Source.ProfileId);
            RequireSamePurchaseRoomInstance(record.SourceRoomInstanceId, source);
            if (!StillCurrent()) return false;
            if (source.Joined)
            {
                // 仍在本机原连接上时才可退回离房前的一步，其他同 UID 连接不能替它作证。
                if (pending.ReadyAttempted || _signalRClient is not { } retained || retained.DesktopControlContext != record.SourceIdentity
                    || !await retained.HasCurrentPurchaseSessionAsync(ct) || !StillCurrent()) return false;
                if (!UpdateRoomOrchestrationExecution(record.IntentId, old => !CanRecheckPurchaseSwitch(old) ? old : old with
                    { SwitchState = "waiting", Message = "原连接仍在原房间，正在核对离房条件" }, requireDurable: true)) return false;
                ClearConfirmedPurchaseRoomSwitchRecord("已确认本次未离房");
                return true;
            }
            if (source.Busy) return false;
            if (pending.ReadyAttempted)
            {
                var target = await ReadAsync(record.Target.TargetProfileId);
                RequireSamePurchaseRoomInstance(record.TargetRoomInstanceId, target);
                // 候选会话的就绪只在该连接生效。等待其确已释放，绝不接管同 UID 的另一连接。
                if (target.Joined || target.Busy || !StillCurrent()) return false;
            }
            if (!StillCurrent()) return false;
            if (_signalRClient is { } oldClient)
            {
                if (oldClient.CurrentRoomCode != record.Source.RoomCode || oldClient.DesktopControlUid != pending.Uid) return false;
                _controlAuthority.Revoke(oldClient);
                oldClient.RetireForReplacement();
                _signalRClient = null;
                await oldClient.DisposeAsync();
            }
            if (!StillCurrent()) return false;
            if (!pending.ReadyAttempted || record.ConfirmedLeaveRequestId == null) ClearDepartedRoomOnlineIntent(record.Source);
            lock (_roomOrchestrationExecutionGate)
            {
                if (!StillCurrent()) return false;
                if (pending.ReadyAttempted) RecordAssistantRoomSwitch(pending with { ReadyAttempted = false });
            }
            return UpdateRoomOrchestrationExecution(record.IntentId, old => old.OnlineRevoked ? old : old with
                { ConfirmedLeaveRequestId = pending.RequestId, Message = "已核实原房间释放，继续准备目标房间" });
        }
        finally { _assistantRoomSwitchGate.Release(); }
    }

    private void ResumeUnsentPurchasePost()
    {
        if (_commandExecutor is not { } owner || RoomSwitchHasPendingRequest
            || _disposing || !IsExecutorMode || IsStandaloneMode) return;
        lock (_roomOrchestrationExecutionGate)
            if (_purchaseOrchestrationSavePending) SaveRoomOrchestrationExecutionLocked(purchase: true);
        if (TryRecheckPurchaseWrite() || _intentLifecycle.IsOnlineReady) return;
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
                .Where(x => x.IntentId != _pendingRoomOrchestration?.Id && !(x.IsArtifactsPurchase && ShouldObserveRoomOrchestrationPost(x))
                    && !NeedsPurchaseDirectReceipt(x) && !CanResumeUnsentPurchasePost(x) && !CanResumeUnstartedPurchaseSwitch(x)
                    && !CanResumeDepartedPurchaseSwitch(x) && !CanRecheckPurchaseSwitch(x)
                    && (x.OnlineRevoked || x.UpdatedAt < DateTimeOffset.UtcNow.AddMinutes(-2)))
                .Select(x => x.IntentId).ToArray()) _roomOrchestrationExecutions.Remove(key);
            if (LocalPeerSyncService.WriteFileAtomic(RoomOrchestrationExecutionPath,
                JsonSerializer.Serialize(new RoomOrchestrationExecutionFile(_roomOrchestrationCutoff, _roomOrchestrationExecutions.Values.ToArray(),
                    _previousRoomOrchestrationCutoff))))
            {
                _purchaseOrchestrationSavePending = false;
                return true;
            }
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("[房间编排] 接续记录保存失败：" + ex.Message); }
        // 团购当前进程仍持有真实切换和停止授权。写入可继续重试，发送前仍要保存原提交身份。
        if (!purchase) _roomOrchestrationExecutionUnreadable = true;
        else _purchaseOrchestrationSavePending = true;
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
            saved = SaveRoomOrchestrationExecutionLocked(purchase: record.IsArtifactsPurchase || record.DirectOnlineSendAttempted != null || PurchaseOwnsOrchestrationOnline(record));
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
            batch.RoomReleaseBoundaryUtc, batch.ControlContext, identity)
        {
            FromManualHoeing = !batch.RestoredFromRecovery && batch.Start is
                { Source: "manual", UseCompletionActions: true, QuickCommandKey: "" }
        };
        return ReserveRoomOrchestrationCompletion(config, owner, record);
    }

    private string? NewerManualHoeingDirectOnline(int resetGeneration, long resetAt, out string? reason)
    {
        reason = null;
        // 轮询可能早于直接上线。只认正在切房的请求或仍生效的同代上线，不查历史批次。
        lock (_roomOrchestrationExecutionGate)
        {
            var origin = _intentLifecycle.CurrentOrchestrationOrigin;
            var pending = _pendingRoomOrchestration;
            var id = pending?.Id ?? origin?.IntentId;
            if (id == null || !_roomOrchestrationExecutions.TryGetValue(id, out var record) || !record.Target.DirectOnline)
                return null;

            // 首次写出前短暂失败会撤下本地上线边沿，但仍由同一切房请求持有原编号等待重试。
            var retry = origin == null && pending?.Id == id && _intentLifecycle.State == OnlineIntentState.Idle
                && record.PostState == "pending" && HasUnwrittenPurchaseDirectOnline(record);
            // 同一协调服的独立重置和新批次共用递增代次。再核对受理时点，避免服务重启后代次回退误判。
            if (pending?.Lifetime.IsCancellationRequested == true || record.OnlineRevoked) reason = "原上线已撤销";
            else if (!record.FromManualHoeing) reason = "非本次人工一键锄地";
            else if (record.SwitchState != "switched" || !IsDirectOnlineTargetCurrent(record)) reason = "目标房间身份未确认";
            else if (record.OnlineGeneration > 0 && !retry && (origin?.IntentId != id || origin.Generation != record.OnlineGeneration))
                reason = "上线编号已变化";
            else if (!RoomServerAddress.Same(record.Target.SourceServerUrl, record.Target.TargetServerUrl)) reason = "源房和目标房协调服不同";
            else if (resetGeneration >= record.Generation) reason = $"重置不早于锄地代次 {record.Generation}";
            else if (record.IntentTimestamp <= 0 || record.IntentTimestamp > Stopwatch.GetTimestamp()) reason = "原受理时间无效";
            else if (resetAt >= record.IntentTimestamp) reason = $"重置时间不早于锄地受理时间（{resetAt} ≥ {record.IntentTimestamp}）";
            return reason == null ? record.BatchId : null;
        }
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
        if (record.IsArtifactsPurchase)
            record = record with { PurchaseSwitchRequestId = Guid.NewGuid().ToString("N"),
                PurchaseTargetBinding = PurchaseTargetBinding(config, target), PurchaseClockOriginUtc = PurchaseClockOrigin(),
                PurchaseWorkflowIdentity = target.RunAfterSwitch && record.Policy.SpecifiedTaskType == "workflow"
                    ? PurchaseWorkflowPrefix + intentId : null };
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
        if (acceptedDirectOnlineIntent != null && ReadRoomOrchestrationExecution(acceptedDirectOnlineIntent) is { } admitted
            && NeedsPurchaseDirectReceipt(admitted) && IsDirectOnlineTargetCurrent(admitted)
            && GetRoomOrchestrationOnlineOrigin(admitted.OnlineGeneration)?.IntentId == acceptedDirectOnlineIntent)
        {
            // 本人的原代次已经组成目标房批次，迟到的上线回执不能撤销它。
            UpdateRoomOrchestrationExecution(acceptedDirectOnlineIntent, old => !NeedsPurchaseDirectReceipt(old)
                || old.OnlineGeneration != admitted.OnlineGeneration ? old : old with
                { OnlineConfirmed = true, PostState = "completed", Message = "已由目标房间本次联机批次确认直接上线" });
        }
        var manual = !revokeOnline && !revokeBatch && acceptedDirectOnlineIntent == null
            && _purchaseState is { IsPurchaseRoom: true, OnlineGeneration: > 0, Revoked: false } state
            && state.Identity == PurchaseIdentity() && _intentLifecycle.ArmedOnlineGeneration == state.OnlineGeneration
            && state.LiveManualOnlineAcks(state.LastGeneration).Length != 0;
        var source = GetRoomOrchestrationKey(_config?.ActiveRoomProfile);
        bool StopSent(RoomOrchestrationExecutionRecord record) => (manual || revokeOnline)
            && record is { IsArtifactsPurchase: true, SwitchState: "switched", Target.RunAfterSwitch: true,
                SubmitAttempted: true, PurchaseStopRequested: false, PostState: not ("completed" or "failed" or "cancelled") }
            && (IsRoomOrchestrationTarget(record, _config, RoomCode) || record.Source == source)
            && (!manual || GetRoomOrchestrationOnlineOrigin(record.OnlineGeneration)?.IntentId != record.IntentId);
        Task? cancellation = null;
        RoomOrchestrationExecutionRecord[] cancelledBeforeSubmission;
        lock (_roomOrchestrationExecutionGate)
        {
            cancelledBeforeSubmission = _roomOrchestrationExecutions.Values.Where(record => StopSent(record) || CanResumeUnstartedPurchaseSwitch(record)
                || CanResumeDepartedPurchaseSwitch(record) || CanRecheckPurchaseSwitch(record)
                || NeedsPurchaseDirectReceipt(record) && record.IntentId != acceptedDirectOnlineIntent
                    && IsRoomOrchestrationTarget(record, _config, RoomCode)
                || record is { IsArtifactsPurchase: true, SwitchState: "switching", SubmitAttempted: false, OnlineRevoked: false }
                    && record.IntentId == _pendingRoomOrchestration?.Id
                || (CanResumeUnsentPurchasePost(record) || MayRecoverPurchaseQueueRefusal(record) && record.PurchaseSuccessorRetryBlockedReason is null)
                    && (record.IntentId == _pendingRoomOrchestration?.Id || IsRoomOrchestrationTarget(record, _config, RoomCode)))
                .Select(record => ReviseRoomOrchestration(record, StopSent(record)
                    ? record with { PurchaseStopRequested = true, PurchaseSuccessorRetryBlockedReason = reason,
                        OnlineRevoked = true, Message = reason + "，正在核对并撤回原后继" }
                    : MayRecoverPurchaseQueueRefusal(record)
                    // 已写出的作业可能已受理，人工改令只撤销以后确认拒绝时的重试资格。
                    ? record with { PurchaseSuccessorRetryBlockedReason = reason }
                    : record with
                    {
                        SwitchState = record.SwitchState == "waiting" || CanResumeDepartedPurchaseSwitch(record) ? "cancelled"
                            : CanRecheckPurchaseSwitch(record) ? "unknown" : record.SwitchState,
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
        foreach (var record in cancelledBeforeSubmission)
        {
            PublishRoomOrchestrationTransition(record);
            if (record is { DirectOnlineSendAttempted: true, OnlineConfirmed: false, OnlineRevoked: true }
                && _intentLifecycle.RevokeArmedIntent(record.OnlineGeneration, reason, record.IntentId))
            {
                if (manual && _purchaseState is { Revoked: false } active && active.OnlineGeneration == record.OnlineGeneration)
                    _intentLifecycle.RestoreArtifactsPurchaseIntent(record.OnlineGeneration, monotonicTimestamp: active.OnlineIntentTimestamp);
                else if (_signalRClient is { } oldClient)
                    ObserveOnlineTask(RetractRoomOrchestrationOnlineReportAsync(record.OnlineGeneration, oldClient, record.IntentId), "撤回原房间未确认的直接上线");
            }
        }
        if (cancellation is not null) ObserveOnlineTask(cancellation, "撤销尚未提交的编排接续");
        var departed = cancelledBeforeSubmission.FirstOrDefault(r => r.SwitchState == "cancelled" && r.ConfirmedLeaveRequestId != null);
        if (departed != null)
            ObserveOnlineTask(RestoreRoomAfterCancelledPurchaseDepartureAsync(departed.ConfirmedLeaveRequestId!, departed.IntentId),
                "人工改令后释放未提交就绪的切房记录");
        var uncertain = cancelledBeforeSubmission.FirstOrDefault(r => r.SwitchState == "unknown" && r.PurchaseSwitchRequestId != null);
        if (uncertain != null)
            ObserveOnlineTask(RecheckCancelledPurchaseSwitchAsync(uncertain.PurchaseSwitchRequestId!), "核对已取消的团购切房");
        if (revokeOnline) RevokeRoomOrchestrationOnline(reason);
        return cancellation is not null || departed != null || uncertain != null;
    }

    private async Task RecheckCancelledPurchaseSwitchAsync(string requestId)
    {
        await _assistantRoomSwitchGate.WaitAsync();
        _assistantRoomSwitchGate.Release();
        if (!_disposing && _unconfirmedRoomSwitch?.RequestId == requestId) await RecheckAssistantRoomSwitchAsync(requestId);
    }

    private static bool IsRoomOrchestrationTarget(RoomOrchestrationExecutionRecord record, AssistConfig? config, string roomCode)
        => config is not null && config.PlayerUid == record.Source.PlayerUid
            && config.ActiveRoomProfileId == record.Target.TargetProfileId && roomCode == record.Target.TargetRoomCode
            && RoomServerAddress.Same(config.ServerUrl, record.Target.TargetServerUrl) && record.Target.MatchesTarget(config)
            && PurchaseBindingMatches(record, config);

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
        if (record.IsArtifactsPurchase && (config == null || !PurchaseBindingMatches(record, config)
            || config.ObserverMode || config.PlayerUid != record.Source.PlayerUid
            || !afterSwitch && record.SourceContext.Contains('\n')
                && !record.SourceContext.EndsWith("\n" + ControlSettingsIdentity(config, RoomCode), StringComparison.Ordinal)))
            throw new OperationCanceledException("团购原执行端或房间授权已变化，撤销旧接续", ct);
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
        var purchasePost = afterSwitch && (record.IsArtifactsPurchase || HasUnwrittenPurchaseDirectOnline(record)) && HasUnstartedPurchasePost(record);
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
                    var currentClient = _signalRClient!;
                    var access = await currentClient.ReadPurchaseRoomAccessAsync(ct);
                    RequireSamePurchaseRoomInstance(record.TargetRoomInstanceId, access);
                    if (!access.Joined || !await currentClient.HasCurrentPurchaseSessionAsync(ct) || target != GetAssistantRoomIdentity())
                        throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "等待目标房间成员身份确认");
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
                if (!PurchaseClockComparable(record.PurchaseClockOriginUtc, PurchaseClockOrigin(), record.IntentTimestamp, Stopwatch.GetTimestamp())
                    || record.PurchaseClockOriginUtc == null && record.Epoch.StartTicksUtc < PurchaseClockOrigin())
                    throw new OperationCanceledException("无法在新进程核实原团购指令与停止的先后，未重发", ct);
                if (!fence.PreviousStopHistoryKnown && fence.LastManualStopTimestamp == null)
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "原停止历史尚未确认，保留团购收尾");
                if (fence.PurchaseStopTimestamp is { } stopped && stopped >= record.IntentTimestamp
                    && stopped != record.PurchaseExcludedStopTimestamp)
                    throw new OperationCanceledException("原团购收尾已被人工停止，未向新进程重发", ct);
                // 仅排除原团购已核实为不匹配的一条历史停止；不生成新的原始意图时间。
                var authority = new WorkflowStopAuthorityRecord(fence.Epoch, fence.Version, record.IntentId,
                    record.IntentTimestamp, fence.Frequency);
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
                    if (result.Unknown && ReadRoomOrchestrationExecution(intent.Id) is { } uncertain
                        && CanRecheckPurchaseSwitch(uncertain) && (intent.SuspendForShutdown || !ct.IsCancellationRequested))
                    {
                        UpdateRoomOrchestrationExecution(intent.Id, old => old.OnlineRevoked ? old : old with
                            { Message = result.Message + "，将按原请求核对房间成员状态" }, reasonCode: "switch_unknown");
                        return;
                    }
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
                catch (Exception ex) when ((record.IsArtifactsPurchase || record.Target.DirectOnline
                        && _config?.ActiveRoomProfile?.IsPurchaseRoom == true) && !observe && !ct.IsCancellationRequested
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
                var allowRefreshedPurchaseRoom = (committed.IsArtifactsPurchase || HasUnwrittenPurchaseDirectOnline(committed))
                    && HasUnstartedPurchasePost(committed);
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
                    ReadRoomIdentity = purchaseSuccessor ? () => committed.PurchaseWorkflowIdentity
                        ?? ReadRoomOrchestrationExecution(intent.Id)?.TargetIdentity : null,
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
                Message = old.IsArtifactsPurchase && old.OnlineRevoked ? old.Message : "目标房间业务确认后正在提交本机档案" },
                requireDurable: record.IsArtifactsPurchase))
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

    private bool IsPurchaseWorkflowRoomCurrent(string identity)
    {
        var id = identity[PurchaseWorkflowPrefix.Length..];
        return ReadRoomOrchestrationExecution(id) is { IsArtifactsPurchase: true, Target.RunAfterSwitch: true,
                SwitchState: "switched", OnlineRevoked: false, PurchaseStopRequested: false, Policy.SpecifiedTaskType: "workflow" } record
            && record.PurchaseWorkflowIdentity == identity && record.TargetIdentity == GetAssistantRoomIdentity()
            && _signalRClient?.DesktopControlUid == record.Source.PlayerUid && IsRoomOrchestrationTargetCurrent(record);
    }

    private static bool MatchesRoomWorkflow(RoomOrchestrationExecutionRecord record, BgiTaskQueueStatus status)
        => (record.RunId == null || record.RunId == status.TaskHandle) && status.StopVersion == record.StopVersion
            && (!record.IsArtifactsPurchase || record.WireRunId == null || SameRoomOrchestrationJob(record.WireRunId, status.WorkflowRunId))
            && (status.RoomIdentity == (record.PurchaseWorkflowIdentity ?? record.TargetIdentity)
                // 先更新运行台账，再补存助手记录。两次保存之间重启或收到停止，仍能查到原运行。
                || record is { IsArtifactsPurchase: true, PurchaseWorkflowIdentity: null }
                    && status.RoomIdentity == PurchaseWorkflowPrefix + record.IntentId);

    // 这里只恢复任务中心已登记、且本机仍负责的原运行。查询返回缺失时不能凭同名计划创建第二个运行。
    private async Task<BgiTaskQueueStatus?> ContinuePurchaseRoomWorkflowAsync(RoomOrchestrationExecutionRecord record,
        BgiTaskQueueStatus? status, TaskCenterHost host, CancellationToken ct)
    {
        var room = PurchaseWorkflowPrefix + record.IntentId;
        var legacy = record.PurchaseWorkflowIdentity == null;
        if (record is not { IsArtifactsPurchase: true, Target.RunAfterSwitch: true, SwitchState: "switched", TargetIdentity.Length: > 0,
                SubmitAttempted: true, OnlineRevoked: false, PurchaseStopRequested: false, ResultAcknowledged: false,
                PostState: not ("completed" or "failed" or "cancelled") }
            || !legacy && record.PurchaseWorkflowIdentity != room
            || status is not { ExecutionExitConfirmed: false, StopRequested: false, TaskHandle: { Length: > 0 } runId }
            || !MatchesRoomWorkflow(record, status) || status.IdempotencyKey != record.IntentId
            || !CoordinatedBatchLoop.SameEpoch(record.Epoch, status.Epoch)
            || _signalRClient is not { IsControlRoomReady: true } client || client.DesktopControlUid != record.Source.PlayerUid
            || !IsRoomOrchestrationTargetCurrent(record) || host.IsDriving(record.Policy.SpecifiedWorkflowId)) return status;
        if (legacy && record.PurchaseTargetBinding == null)
        {
            if (_config is not { } config || PurchaseTargetBinding(config, record.Target) is not { } binding) return status;
            record = record with { PurchaseTargetBinding = binding };
        }
        var connection = client.DesktopControlContext;
        bool Current() => !ct.IsCancellationRequested && _ordinaryStopInProgress == 0 && _localResetGate.CurrentCount != 0
            && !RoomSwitchHasPendingRequest && ReferenceEquals(client, _signalRClient) && GetAssistantRoomIdentity() == connection
            && IsRoomOrchestrationTargetCurrent(record) && !RoomOrchestrationHasBlockingBatch(purchasePost: true)
            && ReadRoomOrchestrationExecution(record.IntentId) is { OnlineRevoked: false, PurchaseStopRequested: false,
                ResultAcknowledged: false, PostState: not ("completed" or "failed" or "cancelled") } current
            && (current.PurchaseWorkflowIdentity == room || legacy && current.Revision == record.Revision)
            && (current.RunId == null || current.RunId == runId) && !PurchaseOwnsOrchestrationOnline(current);
        if (!Current() || host.Runs.Load(runId) is not { StopRequested: false, StopAuthority: { } authority } run
            || run.WorkflowId != record.Policy.SpecifiedWorkflowId || run.IsTerminal || run.State == WorkflowRunState.Paused
            || !SameRoomOrchestrationJob(run.WireRunId, status.WorkflowRunId)
            || authority != new WorkflowStopAuthorityRecord(WorkflowStopAuthority.Epoch(record.Epoch)!, record.StopVersion,
                record.IntentId, record.IntentTimestamp, Stopwatch.Frequency)
            || GetBoundTaskCenterClient() is not { } ext || !CoordinatedBatchLoop.SameEpoch(ext.ServerEpoch, record.Epoch)) return status;
        if (legacy || connection != record.TargetIdentity)
        {
            // 原连接仍在时可补记房间实例。换连接后仅有同名档案、房号或当前成员资格均无法排除重建房。
            if (connection != record.TargetIdentity && string.IsNullOrWhiteSpace(record.TargetRoomInstanceId))
                throw new ControlChannelUnavailableException("缺少切房时的房间实例，无法确认重连后仍是原计划的目标房间");
            var access = await client.ReadPurchaseRoomAccessAsync(ct);
            RequireSamePurchaseRoomInstance(record.TargetRoomInstanceId, access);
            if (!access.Joined || !await client.HasCurrentPurchaseSessionAsync(ct) || !Current()) return status;
            if (legacy && (!await host.TryMigratePurchaseWorkflowRoomAsync(run, record.TargetIdentity, room, Current, ct)
                || !ReferenceEquals(ext, GetBoundTaskCenterClient()) || !Current())) return status;
            if (!UpdateRoomOrchestrationExecution(record.IntentId, old => old.Revision != record.Revision ? old : old with
                { TargetIdentity = connection, TargetRoomInstanceId = access.RoomInstanceId, PurchaseWorkflowIdentity = room,
                    PurchaseTargetBinding = record.PurchaseTargetBinding, RunId = runId, WireRunId = run.WireRunId },
                requireDurable: true)) return status;
        }
        if (!Current() || !IsPurchaseWorkflowRoomCurrent(room)) return status;
        return await host.ContinuePurchaseWorkflowAsync(record.IntentId, Current, ct, runId, room) ?? status;
    }

    private async Task<BgiTaskQueueStatus?> ReadRoomOrchestrationPostAsync(RoomOrchestrationExecutionRecord record, CancellationToken ct)
    {
        if (record.Policy.SpecifiedTaskType == "workflow")
        {
            TaskCenterHost? host;
            lock (_taskCenterHostGate) host = _taskCenterHost;
            if (host == null && record.IsArtifactsPurchase && IsRoomOrchestrationTargetCurrent(record)) host = TaskCenterHost;
            if (host == null) return null;
            var workflow = await host.QueryRoomOrchestrationWorkflowAsync(record.RunId ?? "", record.IntentId, ct).ConfigureAwait(false);
            return await ContinuePurchaseRoomWorkflowAsync(record, workflow, host, ct).ConfigureAwait(false);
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
                ObserveExitedRoomSuccessor(record);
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

    private void ObserveExitedRoomSuccessor(RoomOrchestrationExecutionRecord record)
    {
        UpdateRoomOrchestrationExecution(record.IntentId, old => old.PostState is "completed" or "failed" or "cancelled"
            || !CoordinatedBatchLoop.SameEpoch(old.Epoch, record.Epoch) || !old.SubmitAttempted ? old : old with
            { PostState = "unknown", OnlineRevoked = !PurchaseOwnsOrchestrationOnline(old),
                Message = "原后继执行进程已退出，执行结果未确认，不会重发" }, reasonCode: "original_process_exited");
        if (ReadRoomOrchestrationExecution(record.IntentId) is { OnlineRevoked: true, PostState: "unknown" })
            RevokeRoomOrchestrationOnline("原后继执行进程已退出", onlyId: record.IntentId);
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

    // 补跑和停止共用原请求的观察者。只有进程、键、作业均吻合才停止，未查到先由 BGI 入队锁封住迟到帧。
    internal static async Task<bool> StopPurchaseRoomJobAsync(BgiExternalClient client, string intentId, BgiEpoch epoch,
        string? knownJob, BgiTaskQueueStatus? status, CancellationToken ct)
    {
        if (!intentId.StartsWith("room-orch-purchase-", StringComparison.Ordinal) || status == null
            || status.IdempotencyKey != CommandExecutor.RoomOrchestrationTaskKey(intentId)
            || !CoordinatedBatchLoop.SameEpoch(epoch, status.Epoch) || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return false;
        if (status.Status == "not_found" && string.IsNullOrEmpty(knownJob) && string.IsNullOrEmpty(status.TaskHandle))
            return await client.WithdrawUnacceptedPurchaseAsync(status.IdempotencyKey, epoch, ct);
        if (status.Status is ("pending" or "queued" or "running") && Guid.TryParse(status.TaskHandle, out var job) && job != Guid.Empty
            && (knownJob == null || SameRoomOrchestrationJob(knownJob, status.TaskHandle)))
            await client.CancelOwnedTaskAsync(status.TaskHandle!, epoch, ct);
        return false; // 停止回执不能代替作业退出。
    }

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
                    && (workflow ? MatchesRoomWorkflow(record, status)
                        : Guid.TryParse(status.TaskHandle, out var handle) && handle != Guid.Empty
                            && (record.JobId is null || SameRoomOrchestrationJob(record.JobId, status.TaskHandle)));
                if (record.PurchaseStopRequested && record.IsArtifactsPurchase && record.PostState is not ("completed" or "failed" or "cancelled"))
                {
                    if (workflow && exact && status is { ExecutionExitConfirmed: false, StopRequested: false })
                        await TaskCenterHost.StopPurchaseWorkflowForUserAsync(record.IntentId);
                    else if (!workflow && _externalClient is { State: BgiExternalLinkState.Ready } original
                        && await StopPurchaseRoomJobAsync(original, id, record.Epoch, record.JobId, status, call.Token))
                    {
                        if (UpdateRoomOrchestrationExecution(id, old => old.JobId != null || !old.PurchaseStopRequested ? old : old with
                            { PostState = "cancelled", Message = "原团购后继已确认未入队并撤回", ResultAcknowledged = true },
                            requireDurable: true, reasonCode: "start_cancelled")) return;
                        await Task.Delay(1500);
                        continue;
                    }
                }
                if (exact && status is not null)
                {
                    var (postState, detail, code) = DescribeRoomSuccessor(status, record.Policy.SpecifiedTaskType, record.Policy.SpecifiedTaskName);
                    var terminal = postState is "completed" or "failed" or "cancelled";
                    if (record.PostState is ("completed" or "failed" or "cancelled") && record.PostState != postState) return;
                    var revoke = postState is "failed" or "cancelled" || status.StopRequested;
                    var saved = UpdateRoomOrchestrationExecution(id, old => !ShouldObserveRoomOrchestrationPost(old) ? old : old with
                    {
                        SubmitAttempted = true, JobId = workflow ? null : status.TaskHandle, RunId = workflow ? status.TaskHandle : null,
                        WireRunId = workflow ? status.WorkflowRunId : null,
                        PostState = postState, Message = old.PurchaseStopRequested && !terminal ? "原后继正在撤回，等待确认退出。" + detail : detail,
                        OnlineRevoked = old.OnlineRevoked || revoke && !PurchaseOwnsOrchestrationOnline(old),
                        ResultAcknowledged = old.ResultAcknowledged || workflow && terminal
                    }, requireDurable: terminal && record.IsArtifactsPurchase, reasonCode: code);
                    if (!saved && terminal && record.IsArtifactsPurchase)
                    {
                        await Task.Delay(1500);
                        continue;
                    }
                    if (revoke && ReadRoomOrchestrationExecution(id) is { OnlineRevoked: true })
                        RevokeRoomOrchestrationOnline(detail, onlyId: id);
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
                else if (!workflow && (record.IsArtifactsPurchase || PurchaseOwnsOrchestrationOnline(record))
                    && CommandExecutor.ProbeOriginalBgiProcess(record.Epoch) == false)
                {
                    ObserveExitedRoomSuccessor(record);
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
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or InvalidOperationException or JsonException
                || record.IsArtifactsPurchase && record.Policy.SpecifiedTaskType == "workflow"
                    && ex is (RunRecordConflictException or UnauthorizedAccessException or GatewayErrorException
                        or System.Net.Http.HttpRequestException or System.Net.WebSockets.WebSocketException))
            {
                unavailableSince ??= DateTimeOffset.UtcNow;
                if (record.PostState is not ("completed" or "failed" or "cancelled"))
                    UpdateRoomOrchestrationExecution(id, old => !old.SubmitAttempted || old.PostState is "completed" or "failed" or "cancelled" ? old
                        : old with { PostState = "unknown", Message = "原后继任务状态暂不可读，未重新提交：" + ex.Message },
                        reasonCode: PurchaseFailureCode(ex, "result_unknown"));
            }
            if (unavailableSince is { } since && DateTimeOffset.UtcNow - since > TimeSpan.FromMinutes(2)
                && (!record.IsArtifactsPurchase || record.Policy.SpecifiedTaskType != "workflow"
                    && CommandExecutor.ProbeOriginalBgiProcess(record.Epoch) == false)) return;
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
                { Target.DirectOnline: true, OnlineConfirmed: false } record
            && (record.IsArtifactsPurchase || record.DirectOnlineSendAttempted != null || _config?.ActiveRoomProfile?.IsPurchaseRoom == true)
            && (record.OnlineGeneration == 0 || record.OnlineGeneration == generation);

    internal static bool? PurchaseDirectRegistrationProof(PurchaseSyncReply? reply, string uid)
    {
        if (reply is not { RecoveryVersion: >= 1, IsPurchaseRoom: true, Registration: { } registration, View: { } view }
            || reply.Instructions.Any(i => i.Kind is "StopPurchase" or "ResetLocal" or "ManualOnline" or "EndRound")
            || view.Members.Where(member => member.Uid == uid).Take(2).ToArray() is not [var self]) return null;
        if (registration.Registered) return true;
        // 原连接已丢失，只有该代从未正式登记且无执行占用，才能在同一请求下恢复控制上线。
        if (registration.GenerationFloor != 0 || reply.Persisted == false || self.Registered != false
            || view.RoundFor(uid) != null || registration.BlockedReason != "等待正式报名") return null;
        return false;
    }

    private async Task<bool> RecheckPurchaseDirectReceiptAsync(RoomOrchestrationExecutionRecord record, CancellationToken ct)
    {
        using var effect = TryEnterAssistantRoomEffect();
        if (effect == null || _signalRClient is not { } client || client.DesktopControlUid != record.Source.PlayerUid) return false;
        var context = client.DesktopControlContext;
        var generation = record.OnlineGeneration;
        bool Current() => !ct.IsCancellationRequested && _ordinaryStopInProgress == 0 && _localResetGate.CurrentCount != 0
            && ReferenceEquals(client, _signalRClient) && GetAssistantRoomIdentity() == context
            && IsRoomOrchestrationTargetCurrent(record) && (!_intentLifecycle.IsOnlineReady
                || GetRoomOrchestrationOnlineOrigin(generation)?.IntentId == record.IntentId)
            && ReadRoomOrchestrationExecution(record.IntentId) is { } current && NeedsPurchaseDirectReceipt(current)
            && current.Revision == record.Revision;
        if (!Current()) return false;
        var state = GetPurchaseState(_config?.ActiveRoomProfile?.IsPurchaseRoom == true);
        if (state?.ReadFailed == true) return false;
        if (state is { Revoked: true } or { ResetRecovery: not null } || state?.OnlineGeneration > 0 && state.OnlineGeneration != generation)
        {
            RevokeRoomOrchestrationOnline("原直接上线已停止或被替换", onlyId: record.IntentId);
            return false;
        }
        bool? accepted;
        if (record.TargetIdentity == context)
            accepted = await client.ReadRoomChainReceiptAsync(context, generation, ct);
        else
        {
            var access = await client.ReadPurchaseRoomAccessAsync(ct);
            RequireSamePurchaseRoomInstance(record.TargetRoomInstanceId, access);
            if (!Current() || !access.Joined || !await client.HasCurrentPurchaseSessionAsync(ct) || !Current()) return false;
            if (state?.PendingDirectIntent == record.IntentId && state.OnlineGeneration == generation)
            {
                // 先用 0 查询能力，旧服绝不能收到携带原代次的探测性撤回或报名。
                var probe = new PurchaseSyncRequest(RoomCode, false, false, 0, RecoveryVersion: 1, RegistrationProbe: true);
                if (await client.SyncArtifactsPurchaseAsync(probe, ct) is not { RecoveryVersion: >= 1, IsPurchaseRoom: true } || !Current()) return false;
                var reply = await client.SyncArtifactsPurchaseAsync(probe with { OnlineReady = true, OnlineGeneration = generation }, ct);
                accepted = PurchaseDirectRegistrationProof(reply, record.Source.PlayerUid);
                if (accepted == false && !state.RegistrationPending) return false;
            }
            else
            {
                var batch = await client.GetCurrentCoordinatedBatchAsync(ct);
                if (batch is not { Source: "online" } || batch.IntentGenerations.GetValueOrDefault(record.Source.PlayerUid) != generation
                    || !batch.ParticipantUids.Contains(record.Source.PlayerUid, StringComparer.Ordinal)) return false;
                // 该批已实际成立，只补记原操作去向，不在新连接重新布防。
                if (Current()) UpdateRoomOrchestrationExecution(record.IntentId, old => old.Revision != record.Revision ? old : old with
                    { OnlineConfirmed = true, PostState = "completed", Message = "原直接上线已由目标联机批次确认，未重新发送" });
                return false;
            }
        }
        if (accepted == null || !Current() || await VerifyRoomOrchestrationOnlineFenceAsync(record, ct) == null || !Current()) return false;
        if (!accepted.Value)
        {
            if (!await client.HasCurrentPurchaseSessionAsync(ct) || !Current()) return false;
            if (PurchaseSwitchRemaining(record, DateTime.UtcNow.Ticks) <= TimeSpan.Zero)
            {
                RevokeRoomOrchestrationOnline("已确认直接上线未受理，原团购接续已超时", onlyId: record.IntentId);
                return false;
            }
            // 原连接未受理，或旧连接已释放且团购未登记。停止和新命令可在任何一步打断。
            if (!UpdateRoomOrchestrationExecution(record.IntentId, old => old.Revision != record.Revision ? old : old with
                { DirectOnlineSendAttempted = false, PostState = "pending", Message = "原连接确认未受理，沿用原直接上线编号" }, requireDurable: true)
                || ReadRoomOrchestrationExecution(record.IntentId) is not { OnlineRevoked: false, DirectOnlineSendAttempted: false }) return false;
            _intentLifecycle.RevokeArmedIntent(generation, "按原编号继续直接上线", record.IntentId);
            return true;
        }
        if (!UpdateRoomOrchestrationExecution(record.IntentId, old => old.Revision != record.Revision ? old : old with
            { OnlineConfirmed = true, TargetIdentity = context, PostState = "completed", Message = "已查实原直接上线回执，未重复发送" },
            requireDurable: true) || ReadRoomOrchestrationExecution(record.IntentId) is not { OnlineConfirmed: true, OnlineRevoked: false }) return false;
        lock (_purchaseOnlineGate)
        {
            if (ReadRoomOrchestrationExecution(record.IntentId) is not { OnlineRevoked: false } || _ordinaryStopInProgress != 0
                || _localResetGate.CurrentCount == 0 || context != GetAssistantRoomIdentity() || state?.Revoked == true) return false;
            if (state?.PendingDirectIntent == record.IntentId) state.PendingDirectIntent = null;
            _intentLifecycle.RestoreArtifactsPurchaseIntent(generation, new(record.IntentId, generation, CurrentControlContext()),
                record.OnlineIntentTimestamp ?? record.IntentTimestamp);
        }
        return false;
    }

    private async Task ReportRoomOrchestrationDirectOnlineAsync(RoomOrchestrationIntent intent,
        RoomOrchestrationExecutionRecord record, CancellationToken ct)
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        var client = _signalRClient;
        var purchase = record.IsArtifactsPurchase || _config?.ActiveRoomProfile?.IsPurchaseRoom == true || IsArtifactsPurchaseRoom;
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
                monotonicTimestamp: record.OnlineIntentTimestamp ?? record.IntentTimestamp);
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
            var saved = UpdateRoomOrchestrationExecution(intent.Id, old => old.OnlineRevoked ? old : old with
                { OnlineConfirmed = true, PostState = "completed", Message = "目标房间已确认本机直接上线" });
            if (!saved && !purchase || ReadRoomOrchestrationExecution(intent.Id) is not { OnlineConfirmed: true, OnlineRevoked: false })
                throw new OperationCanceledException("本机直接上线回执未能确认", ct);
            // As with a BGI room chain, the receipt belongs to this exact connection. A new
            // connection must never replay the direct action as an ordinary online report.
            AddLog($"已确认在房间 {client.CurrentRoomCode} 直接上线");
        }
        catch (Exception ex) when (purchase && sent && accepted != false
            && (intent.SuspendForShutdown || !intent.Lifetime.IsCancellationRequested)
            && _ordinaryStopInProgress == 0 && _localResetGate.CurrentCount != 0
            && ReadRoomOrchestrationExecution(intent.Id) is { OnlineRevoked: false, OnlineConfirmed: false } original
            && original.OnlineGeneration == generation && IsRoomOrchestrationTarget(original, _config, RoomCode)
            && GetRoomOrchestrationOnlineOrigin(generation)?.IntentId == intent.Id)
        {
            UpdateRoomOrchestrationExecution(intent.Id, old => old.OnlineRevoked || old.OnlineConfirmed ? old : old with
                { PostState = "unknown", Message = "正在查询原直接上线回执，未重复发送：" + ex.Message }, reasonCode: "result_unknown");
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
            if (ReadRoomOrchestrationExecution(intent.Id) is { OnlineConfirmed: true, OnlineRevoked: false }) return;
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
            if (record != null && PurchaseOwnsOrchestrationOnline(record) && record.OnlineJobId == jobId
                && record.OnlineSubmissionKey == key && record.OnlineWorkflowRunId == workflowRunId
                && record.StopVersion == stopVersion && CoordinatedBatchLoop.SameEpoch(record.Epoch, epoch)) return true;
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
        string? jobId, string? submissionKey, long? stopVersion, BgiEpoch? epoch, long? monotonicTimestamp = null)
    {
        if (!TryResolveRoomOrchestrationSignal(submissionKey, workflowRunId, out var id)) return false;
        if (id is not null && gen > 0 && triggeredAtUtc is { } at && jobId is { Length: > 0 }
            && submissionKey is { Length: > 0 } && stopVersion is { } version && epoch is not null)
            ObserveOnlineTask(ProcessRoomOrchestrationOnlineSignalAsync(id, gen, at.ToUniversalTime().Ticks,
                workflowRunId, jobId, submissionKey, version, epoch, monotonicTimestamp), "核对编排后继上线信号");
        return true; // Never fall through to the ordinary online path with partial successor metadata.
    }

    private async Task ProcessRoomOrchestrationOnlineSignalAsync(string id, int gen, long atUtc, string? workflowRunId,
        string jobId, string submissionKey, long stopVersion, BgiEpoch epoch, long? monotonicTimestamp = null)
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null) return;
        await _roomOrchestrationOnlineGate.WaitAsync();
        try
        {
            var record = ReadRoomOrchestrationExecution(id);
            if (record is null || gen <= (record.OnlineRawGeneration ?? record.OnlineGeneration) || PurchaseOwnsOrchestrationOnline(record)
                || _roomOrchestrationExecutionUnreadable
                || stopVersion != record.StopVersion || !CoordinatedBatchLoop.SameEpoch(epoch, record.Epoch)
                || !ValidRoomOrchestrationSignalTime(record, atUtc)) return;
            using var call = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (!await VerifyRoomOrchestrationSignalIdentityAsync(record, workflowRunId, jobId, submissionKey, call.Token)) return;
            if (ReadRoomOrchestrationExecution(id) is not { OnlineRevoked: false }) return;
            var purchase = IsArtifactsPurchaseRoom || CurrentPurchaseGroup != null || _config?.ActiveRoomProfile?.RoomType == ControlRoomType.Purchase;
            var state = purchase ? GetPurchaseState(create: true) : null;
            if (state != null && (state.LastRawGeneration >= gen || state.ResetRecovery != null || state.ReadFailed)) return;
            var edge = _intentLifecycle.ApplyEdge(gen, new DateTime(atUtc, DateTimeKind.Utc), out var reportGen, id,
                CurrentControlContext(), monotonicTimestamp, purchase: purchase);
            if (state != null && gen < int.MaxValue)
            {
                state.LastRawGeneration = gen;
                if (edge == OnlineEdgeResult.Accepted) state.RegistrationPending = true;
                else SavePurchaseState(state);
            }
            if (edge != OnlineEdgeResult.Accepted) return;
            if (!BindRoomOrchestrationOnline(id, reportGen, atUtc, workflowRunId, jobId, submissionKey)) return;
            if (purchase)
                UpdateRoomOrchestrationExecution(id, old => old.OnlineGeneration == reportGen && !old.OnlineRevoked
                    ? old with { OnlineRawGeneration = gen } : old);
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
            OnlineIntentTimestamp = _intentLifecycle.ReadArmedIntentTimestamp(generation),
            PurchaseClockOriginUtc = old.PurchaseClockOriginUtc ?? PurchaseClockOrigin(),
            PurchaseTargetBinding = old.PurchaseTargetBinding ?? (purchaseDirect && _config != null ? PurchaseTargetBinding(_config, old.Target) : null),
            WireRunId = workflowRunId ?? old.WireRunId
        }, requireDurable: purchaseDirect);
        if (saved && ReadRoomOrchestrationExecution(id) is { OnlineRevoked: false } current && current.OnlineGeneration == generation) return true;
        _intentLifecycle.RevokeArmedIntent(generation, "编排上线身份未保存或已撤销", id);
        return false;
    }

    // 正式报名后，原配置组的退让、被接管和异常退出仅改变该组的执行结果。
    // 保留原上线关联以便真正的停止、切房或重置仍能按本人、本次指令撤回。
    private bool PurchaseOwnsOrchestrationOnline(RoomOrchestrationExecutionRecord record)
        => record is { SwitchState: "switched", OnlineConfirmed: true, OnlineRevoked: false, OnlineGeneration: > 0 }
            && _purchaseState is { IsPurchaseRoom: true, Revoked: false, ResetRecovery: null } state
            && state.Identity == PurchaseIdentity() && state.OnlineGeneration == record.OnlineGeneration
            && state.LastGeneration == record.OnlineGeneration && _intentLifecycle.ArmedOnlineGeneration == record.OnlineGeneration
            && GetRoomOrchestrationOnlineOrigin(record.OnlineGeneration)?.IntentId == record.IntentId
            && IsRoomOrchestrationTarget(record, _config, RoomCode)
            && (!state.RegistrationPending || state.Round != null || state.Waiting != null || state.Completion != null
                || state.UnconfirmedRegistrationFallback is { } prior
                    && (prior == state.LastGeneration || state.MatchesReplacedRegistration(prior)));

    private async Task<BgiExternalClient?> VerifyRoomOrchestrationOnlineFenceAsync(RoomOrchestrationExecutionRecord record, CancellationToken ct)
    {
        if (_externalClient is not { State: BgiExternalLinkState.Ready } ext || !CoordinatedBatchLoop.SameEpoch(record.Epoch, ext.ServerEpoch))
        {
            if (PurchaseOwnsOrchestrationOnline(record) || NeedsPurchaseDirectReceipt(record))
            {
                // 进程切换不等于人工停止。只查新进程的跨进程停止事实，绝不改写原作业的进程和版本。
                if (CommandExecutor.ProbeOriginalBgiProcess(record.Epoch) != false
                    || GetBoundTaskCenterClient() is not { ServerEpoch: { } current } bound) return null;
                var fence = await bound.ReadStateContinuationStopFenceAsync(current, ct);
                if (fence == null || !ReferenceEquals(bound, GetBoundTaskCenterClient())
                    || !CoordinatedBatchLoop.SameEpoch(current, bound.ServerEpoch)) return null;
                var intended = record.OnlineIntentTimestamp ?? _purchaseState?.OnlineIntentTimestamp ?? record.IntentTimestamp;
                if (!PurchaseClockComparable(record.PurchaseClockOriginUtc, PurchaseClockOrigin(), intended, Stopwatch.GetTimestamp())
                    || record.PurchaseClockOriginUtc == null && record.Epoch.StartTicksUtc < PurchaseClockOrigin()) return null;
                if (!fence.PreviousStopHistoryKnown && fence.LastManualStopTimestamp == null) return null;
                if (!PurchaseIntentSurvivesStop(intended, null, fence)
                    && !(record.PurchaseExcludedStopTimestamp is { } excluded && fence.PurchaseStopTimestamp == excluded))
                {
                    RevokeRoomOrchestrationOnline("换进程期间已人工停止，原团购上线已撤销", onlyId: record.IntentId);
                    return null;
                }
                return bound;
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
                || !SameRoomOrchestrationJob(status.WorkflowRunId, workflowRunId)
                || status.RoomIdentity != (record.PurchaseWorkflowIdentity ?? record.TargetIdentity)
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
        var transferred = PurchaseOwnsOrchestrationOnline(record);
        if (record.OnlineRevoked || !transferred && record.PostState is ("failed" or "cancelled")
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
            if (transferred && _ordinaryStopInProgress == 0 && _localResetGate.CurrentCount != 0)
            {
                if (await VerifyRoomOrchestrationOnlineFenceAsync(record, call.Token) == null
                    || !IsRoomOrchestrationTargetCurrent(record) || _signalRClient?.DesktopControlUid != record.Source.PlayerUid
                    || GetRoomOrchestrationOnlineOrigin(generation) != origin) return false;
                return ReadRoomOrchestrationExecution(record.IntentId) is { } current && PurchaseOwnsOrchestrationOnline(current)
                    && (!record.Target.DirectOnline || IsDirectOnlineTargetCurrent(current));
            }
            if (record.Target.DirectOnline)
            {
                // 已在团购房确认的报名由团购同步核对新连接。换连接本身不撤销，也不重放直接上线。
                var mayWaitForConnection = (HasUnwrittenPurchaseDirectOnline(record) || NeedsPurchaseDirectReceipt(record))
                    && IsRoomOrchestrationTarget(record, _config, RoomCode);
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
