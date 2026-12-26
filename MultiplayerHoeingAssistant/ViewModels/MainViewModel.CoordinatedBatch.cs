using MultiplayerHoeingAssistant.Services;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    /// <summary>只有服务端可以授予接管、推进业务项或分配有限恢复次数。</summary>
    private Task<bool> RunCoordinatedBatchAsync(OnlineHoeingBatch batch,
        Func<CancellationToken, Task> prepare, Func<CancellationToken, Task> takeover)
    {
        CommandExecutor? owner = batch.RestoredFromRecovery ? _commandExecutor : null;
        owner?.RestoreCoordinatedTakeover(batch);
        batch.StateContinuationEnabled = batch.Start?.StateContinuation == true
            || _externalClient?.HasCapability("task.stateContinuation.v1") == true
            && _signalRClient?.SupportsStateContinuation == true;
        BgiExternalClient External() => _externalClient is { State: BgiExternalLinkState.Ready } ext
            ? ext : throw new IOException("BGI 外部接口尚未就绪");
        async Task<bool?> ConfirmLocalTaskExit(string jobId, BgiEpoch epoch, string requestKey,
            bool cancelled, CancellationToken ct)
        {
            var ext = External();
            if (!CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch))
                throw new IOException("普通任务终态核对前 BGI 纪元已变化");
            var (_, job) = await ext.QueryJobStatusAsync(jobId, ct);
            if (!ReferenceEquals(ext, _externalClient) || ext.State != BgiExternalLinkState.Ready
                || !CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch))
                throw new IOException("普通任务终态核对期间 BGI 身份或通道已变化");
            return job is null ? null : CoordinatedBatchLoop.ConfirmsLocalTaskExit(job, jobId, epoch, requestKey, cancelled);
        }
        var io = new CoordinatedBatchRuntime
        {
            Prepare = prepare,
            Takeover = async ct =>
            {
                owner = _commandExecutor ?? throw new InvalidOperationException("本机接管执行器不可用");
                await takeover(ct);
                if (!ReferenceEquals(owner, _commandExecutor)) throw new InvalidOperationException("接管执行器已被替换");
            },
            Exchange = (stage, result, reason, index, attempt, ct) => ExchangeCoordinatedControlAsync(
                batch, stage, result, reason, index, attempt, ct),
            ReadJobs = ct => External().QueryJobListAsync(ct),
            ReadBoundEpoch = () => _externalClient is { State: BgiExternalLinkState.Ready } bound ? bound.ServerEpoch : null,
            VerifyStopFence = async (epoch, ct) =>
            {
                var ext = External();
                if (!CoordinatedBatchLoop.SameEpoch(epoch, ext.ServerEpoch))
                    throw new IOException("等待原 BGI 停止事实");
                if (batch.PriorityRecoveryEnabled)
                    await ext.EnsureCoordinatedRecoveryStopAsync(batch, ct);
                else if (batch.StateContinuationStopVersion is { } frozen)
                {
                    var current = await ext.ReadStateContinuationStopVersionAsync(epoch, ct)
                        ?? throw new IOException("等待原 BGI 停止事实");
                    if (current != frozen) throw new BgiStateContinuationStoppedException("BGI 已明确停止原联机请求");
                }
            },
            ReadTerminal = (jobId, ct) => External().QueryTaskQueueStatusAsync(jobId, ct),
            StateContinuationEnabled = batch.StateContinuationEnabled,
            StateContinuationAvailable = () => _externalClient?.HasCapability("task.stateContinuation.v1") == true
                && _signalRClient?.SupportsStateContinuation == true,
            ResolveOriginal = (key, ct) => External().QueryTaskQueueStatusByKeyAsync(key, ct),
            Acknowledge = (key, jobId, epoch, ct) => External().AcknowledgeTaskResultAsync(key, jobId, epoch, ct),
            CancelOwned = async (jobId, ct) =>
            {
                var epoch = batch.ExecutionEpoch ?? throw new IOException("原作业所属 BGI 身份待确认");
                var result = await External().CancelOwnedTaskAsync(jobId, epoch, ct);
                if (!result.Success && result.ErrorCode != "task_not_found")
                    throw new IOException(result.ErrorMessage ?? "原作业取消待确认");
            },
            CancelOwnedForRetry = (jobId, ct) => External().CancelOwnedTaskForRetryAsync(jobId, ct),
            CheckConfiguration = (item, epoch, ct) => CheckCoordinatedConfigurationAsync(
                batch, External(), epoch, item.Name, item.IsOneDragon, ct),
            Submit = (item, epoch, ct) => SubmitCoordinatedControlAsync(batch, async admittedToken =>
            {
                var ext = _externalClient is { State: BgiExternalLinkState.Ready } ready ? ready
                    : throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "BGI 通道不可用，启动未发送");
                if (_signalRClient?.SupportsLocalTaskFailure != true)
                    throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "服务端缺少普通任务失败隔离能力，启动未发送");
                if (!ext.HasCapability("hoeing.batchOutcome.v1") || !ext.HasCapability("hoeing.coordinatedStart.v1")
                    || !ext.HasCapability("hoeing.finishEvidence.v1"))
                    throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "BGI 缺少统一联机启动/结果能力，启动未发送");
                if (!CoordinatedBatchLoop.SameEpoch(ext.ServerEpoch, epoch))
                    throw new BgiNotSentException(BgiNotSentException.ChannelNotReady, "原 BGI 进程正在恢复，启动未发送");
                if (batch.PriorityRecoveryEnabled)
                    await ext.EnsureCoordinatedRecoveryStopAsync(batch, admittedToken);
                if (owner == null || !ReferenceEquals(owner, _commandExecutor)
                    || !owner.EnsureCoordinatedStartTicket(batch, ext, epoch))
                    throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "本批接管票据已变化，启动未发送");
                if (batch.StateContinuationEnabled && batch.StateContinuationStopVersion is null)
                    throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "本批原停止围栏尚未绑定，未发送");
                if (!batch.ConfigRevisions.TryGetValue(OnlineHoeingBatch.ConfigurationKey(item.Name, item.IsOneDragon), out var revision))
                    throw new BgiNotSentException(BgiNotSentException.LocalRequestRejected, "本批任务配置修订未冻结，启动未发送");
                return await ext.SubmitTaskStartAsync(item.IsOneDragon ? null : item.Name,
                    item.IsOneDragon ? item.Name : null, 0, batch.Generation,
                    string.Join(",", batch.Bindings.Where(b => b.Type == "group").Select(b => b.Name)), admittedToken,
                    preempt: false, idempotencyKey: item.RequestKey,
                    expectedConfigRevision: revision,
                    bgiEpoch: new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                    coordinatedHoeing: true, hoeingBatchId: item.GameBatchId ?? batch.BatchId,
                    hoeingParticipantUids: batch.Start!.ParticipantUids,
                    executionRulesJson: batch.Start.ExecutionRulesJson,
                    retainUntilAcknowledged: batch.StateContinuationEnabled,
                    expectedStopVersion: batch.StateContinuationStopVersion);
            }, ct),
            ReleaseTicket = async (ticket, epoch, ct) =>
            {
                if (owner == null || !ReferenceEquals(owner, _commandExecutor)
                    || owner.TakeoverTicketSnapshot != ticket) return false;
                var current = await External().QueryJobListAsync(ct);
                if (!CoordinatedBatchLoop.SameEpoch(epoch, current?.Epoch)) return false;
                var release = await owner.ExecuteResumeAsync(cancel: true, expectedTicket: ticket).WaitAsync(ct);
                return release.Status == "success" || release.ErrorCode is "stale_ticket" or "stale_context"
                    && await owner.ConfirmTakeoverRevokedAndClearAsync(ticket, epoch, batch.TakenOver, ct);
            },
            RequireFinishEvidence = true,
            RequireLocalTaskFailureIsolation = true,
            ConfirmLocalTasksFailure = (jobId, epoch, requestKey, ct) =>
                ConfirmLocalTaskExit(jobId, epoch, requestKey, false, ct),
            ConfirmLocalTasksCancellation = (jobId, epoch, requestKey, ct) =>
                ConfirmLocalTaskExit(jobId, epoch, requestKey, true, ct),
            FinalizeLocal = (epoch, ct) => FinalizeLocalCoordinatedBatchAsync(batch,
                owner ?? throw new InvalidOperationException("本批收尾执行器不可用"), epoch, ct),
            OriginalProcessAlive = CommandExecutor.ProbeOriginalBgiProcess,
            ExecutorObserved = epoch => _processMonitor?.ResetCoordinatedHangObservation(epoch),
            TerminateUnresponsiveOwner = (epoch, ct) => _processMonitor is { } monitor
                ? monitor.TryTerminateUnresponsiveCoordinatedOwnerAsync(epoch, ct) : Task.FromResult(false),
            RecoverProcess = async (previous, ct) =>
            {
                if (CommandExecutor.ProbeOriginalBgiProcess(previous) != false)
                    throw new IOException("原 BGI 尚未确认退出，不启动替代执行");
                batch.ObserveRecoveryStopSignal();
                RequireCoordinatedControlContext(batch, ct);
                var ready = await EnsureTaskCenterExecutionReadyAsync(ct);
                if (ready is not null) throw new IOException(ready);
                RequireCoordinatedControlContext(batch, ct);
                var ext = External();
                var current = ext.ServerEpoch ?? throw new IOException("新 BGI 身份暂不可读");
                if (CoordinatedBatchLoop.SameEpoch(previous, current))
                    throw new IOException("通道仍指向已退出的原进程，等待重新握手");
                if (!CoordinatedBatchLoop.SameEpoch(batch.ExecutionEpoch, current))
                {
                    var retired = batch.ExecutionEpoch ?? previous;
                    if (CommandExecutor.ProbeOriginalBgiProcess(retired) != false)
                        throw new IOException("恢复中的前一个进程尚未确认退出，保留同一准备");
                    var stopVersion = await ext.EnsureCoordinatedRecoveryStopAsync(batch, ct);
                    ct.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(ext, _externalClient) || !CoordinatedBatchLoop.SameEpoch(ext.ServerEpoch, current))
                        throw new IOException("恢复期间 BGI 通道又已变化");
                    var retiredOwner = _commandExecutor ?? throw new IOException("恢复执行器暂不可用");
                    if (retiredOwner.TakeoverTicketSnapshot is { } held && held != batch.TakeoverTicket)
                        throw new IOException("本机存在新的接管责任，等待其结清");
                    if (!await retiredOwner.AbandonExitedCoordinatedOwnershipAsync(batch.TakeoverTicket, retired, ct))
                        throw new IOException("原进程退出后的接管责任仍待核对");
                    batch.RebindExitedProcess(retired, current, stopVersion);
                    batch.PersistRecovery?.Invoke();
                }
                if (!CoordinatedBatchLoop.SameEpoch(batch.ExecutionEpoch, current))
                    throw new IOException("恢复准备期间 BGI 再次变化，保留原身份等待核对");
                await prepare(ct);
                owner = _commandExecutor ?? throw new IOException("恢复执行器暂不可用");
                await takeover(ct);
                batch.CompleteProcessRecovery();
                batch.PersistRecovery?.Invoke();
                return current;
            },
            AbandonExitedOwnership = (ticket, epoch, ct) => owner is null
                ? Task.FromResult(false) : AbandonExitedCoordinatedBatchOwnershipAsync(batch, owner, ticket, epoch, ct),
            ItemStatus = (index, state, detail) => RecordRoomOrchestrationItem(batch, index, state, detail),
            Status = (phase, message) =>
            {
                if (batch.LocalExecutionReleased && phase is "running" or "stopping" or "completed")
                    UpdateHoeingBatchStatus(batch, "localCompleted", "本端已完成，可手动执行；等待队友及批次清理确认");
                else UpdateHoeingBatchStatus(batch, phase, message);
            },
            Log = AddLog,
        };
        return new CoordinatedBatchLoop(batch, io).RunAsync();
    }
}

/// <summary>生产循环的窄 IO 边界；定向测试可以驱动真实状态推进，不实例化 WPF 或操作用户 BGI。</summary>
internal sealed class CoordinatedBatchRuntime
{
    internal required Func<CancellationToken, Task> Prepare { get; init; }
    internal required Func<CancellationToken, Task> Takeover { get; init; }
    internal required Func<string, string, string, int, int, CancellationToken, Task<CoordinatedBatchSnapshot>> Exchange { get; init; }
    internal required Func<CancellationToken, Task<BgiJobListSnapshot?>> ReadJobs { get; init; }
    internal Func<BgiEpoch?>? ReadBoundEpoch { get; init; }
    internal Func<BgiEpoch, CancellationToken, Task>? VerifyStopFence { get; init; }
    internal required Func<string, CancellationToken, Task<BgiTaskQueueStatus?>> ReadTerminal { get; init; }
    internal required Func<string, CancellationToken, Task> CancelOwned { get; init; }
    internal Func<string, CancellationToken, Task<bool>>? CancelOwnedForRetry { get; init; }
    internal bool StateContinuationEnabled { get; init; }
    internal Func<bool>? StateContinuationAvailable { get; init; }
    internal Func<string, CancellationToken, Task<BgiTaskQueueStatus?>>? ResolveOriginal { get; init; }
    internal Func<string, string, BgiEpoch, CancellationToken, Task<bool>>? Acknowledge { get; init; }
    internal Func<BatchExpectedItem, BgiEpoch, CancellationToken, Task>? CheckConfiguration { get; init; }
    internal required Func<BatchExpectedItem, BgiEpoch, CancellationToken, Task<BgiTaskSubmitResult>> Submit { get; init; }
    internal required Func<string, BgiEpoch, CancellationToken, Task<bool>> ReleaseTicket { get; init; }
    // Finalization owns only this endpoint. Its task may run while the loop keeps the team lease alive.
    internal Func<BgiEpoch, CancellationToken, Task>? FinalizeLocal { get; init; }
    internal Func<BgiEpoch, bool?>? OriginalProcessAlive { get; init; }
    internal Func<BgiEpoch, CancellationToken, Task<BgiEpoch>>? RecoverProcess { get; init; }
    internal Func<BgiEpoch, CancellationToken, Task<bool>>? TerminateUnresponsiveOwner { get; init; }
    internal Action<BgiEpoch>? ExecutorObserved { get; init; }
    internal Func<string?, BgiEpoch, CancellationToken, Task<bool>>? AbandonExitedOwnership { get; init; }
    internal Action<string, string> Status { get; init; } = (_, _) => { };
    internal Action<int, string, string> ItemStatus { get; init; } = (_, _, _) => { };
    internal Action<string> Log { get; init; } = _ => { };
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan StageTimeout { get; init; } = TimeSpan.FromSeconds(150);
    internal TimeSpan CleanupTimeout { get; init; } = TimeSpan.FromSeconds(40);
    internal TimeSpan SubmissionReconcileTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan ObservationReconcileTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan AuthorityContactTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan RunningAuthorityContactTimeout { get; init; } = TimeSpan.FromSeconds(90);
    internal TimeSpan AuthorityRpcTimeout { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    internal bool RequireFinishEvidence { get; init; }
    internal bool RequireLocalTaskFailureIsolation { get; init; }
    internal Func<string, BgiEpoch, string, CancellationToken, Task<bool?>>? ConfirmLocalTasksFailure { get; init; }
    internal Func<string, BgiEpoch, string, CancellationToken, Task<bool?>>? ConfirmLocalTasksCancellation { get; init; }
}

internal sealed class CoordinatedPermanentFailureException(string message) : InvalidOperationException(message);

internal sealed class CoordinatedBatchLoop(OnlineHoeingBatch batch, CoordinatedBatchRuntime io)
{
    private BatchExpectedItem? _item;
    private BgiEpoch? _epoch;
    private int _index;
    private int _attempt;
    private long _revision = -1;
    private string _stage = "registered";
    private string _result = "";
    private string _reason = "";
    private bool _complete;
    private DateTime _submittedAt;
    private Task? _prepare;
    private Task? _takeover;
    private CancellationTokenSource? _stageCancellation;
    private DateTime _stageStarted;
    private bool _cancelSent;
    private bool _jointAbortConfirmed;
    private bool _retryStopDeferredForGameRecovery;
    private bool _physicalCleanupConfirmed;
    private int _completedNative;
    private bool _hoeingFinished;
    private DateTime? _observationUnavailableSince;
    private long? _observationUnavailableTimestamp;
    private CoordinatedBatchSnapshot? _lastObservedTeam;
    private bool _restoredServerChecked;
    private readonly Dictionary<string, (string JobId, BgiEpoch Epoch)> _pendingAcknowledgements = new(StringComparer.Ordinal);
    private bool ContinueByState
    {
        get
        {
            var enabled = batch.StateContinuationEnabled || batch.Start?.StateContinuation == true || io.StateContinuationEnabled
                || io.StateContinuationAvailable?.Invoke() == true;
            if (enabled) batch.StateContinuationEnabled = true;
            return enabled;
        }
    }

    private void SaveProgress()
    {
        batch.RecoveryProgress = new(_index, _attempt, _stage, _result, _reason,
            _item?.State, _item?.JobId, _completedNative) { ItemEpoch = _epoch, HoeingFinished = _hoeingFinished };
        batch.PersistRecovery?.Invoke();
    }

    private void RestoreProgress()
    {
        if (!batch.RestoredFromRecovery) return;
        _epoch = batch.ProcessRecoveryPreviousEpoch ?? batch.ExecutionEpoch;
        _stage = batch.TakenOver ? "takeoverConfirmed" : batch.Prepared ? "prepared" : "registered";
        if (batch.RecoveryProgress is not { } saved) return;
        _index = saved.Index; _attempt = saved.Attempt; _stage = saved.Stage;
        _result = saved.Result; _reason = saved.Reason; _completedNative = saved.CompletedNative;
        _hoeingFinished = saved.HoeingFinished;
        _epoch = saved.ItemEpoch ?? batch.ProcessRecoveryPreviousEpoch ?? batch.ExecutionEpoch;
        if ((saved.ItemState is not null || batch.TakenOver) && _index >= 0 && _index < batch.Bindings.Count)
        {
            var state = saved.ItemState ?? BatchItemState.Submitted;
            var binding = batch.Bindings[_index];
            _item = new(binding.Name, binding.Type == "onedragon")
            {
                RequestKey = RequestKey(batch.BatchId, batch.SelfUid, _index, _attempt), JobId = saved.JobId,
                GameBatchId = GameBatchIdentity(),
                // A crash can occur after send and before its checkpoint: always query the original key first.
                State = state == BatchItemState.TerminalConfirmed ? state : BatchItemState.Submitted
            };
            batch.SetControlItemSubmitted(_item.State == BatchItemState.Submitted);
            if (_item.State == BatchItemState.TerminalConfirmed && _item.JobId is { } job && _epoch is { } epoch)
                _pendingAcknowledgements[_item.RequestKey] = (job, epoch);
        }
    }

    /// <summary>After a restart, accepted room progress can be newer than the local
    /// checkpoint (e.g. its last write failed). Exchange already used the original
    /// member token. Do not re-submit a binding that the room has acknowledged.</summary>
    private async Task ReconcileRestoredProgressAsync(CoordinatedBatchSnapshot team, CancellationToken ct)
    {
        if (_restoredServerChecked || !batch.RestoredFromRecovery || !batch.PriorityRecoveryEnabled
            || team.Phase is not ("running" or "stopping" or "completed")) return;
        var own = team.Members.SingleOrDefault(m => m.Uid == batch.SelfUid);
        if (own is not { Stage: "takeoverConfirmed" } || _epoch is null || !batch.TakenOver) return;
        var next = team.Phase == "completed" ? team.Index - 1 : team.Index;
        if (next < _index || next >= batch.Bindings.Count) return;
        // A completed room resets its final attempt counter when every local tail
        // has ended. Keep a matching locally saved terminal and its exact job key.
        var ended = own.Result is "succeeded" or "local_tasks_failed" or "failed" or "stopped";
        var same = next == _index && (team.Attempt == _attempt || team.Phase == "completed" && ended);
        if (ended && (own.Result != _result || _item?.State != BatchItemState.TerminalConfirmed) || !same)
        {
            if (!ended && team.Phase == "running" && OriginalProcessExited())
            {
                if (io.RecoverProcess is null) throw new IOException("原批次后继进程暂不可恢复");
                var replacement = await io.RecoverProcess(_epoch, ct);
                _epoch = replacement;
                batch.ExecutionEpoch = replacement;
            }
            if (!same)
            {
                _item = null; _result = ""; _reason = ""; _completedNative = 0;
                _hoeingFinished = false; _cancelSent = false;
                _retryStopDeferredForGameRecovery = false;
                if (batch.LocalCompletionReady && !batch.CoordinatedSucceeded) batch.RetryUnfinishedJointItem();
                if (next == _index) batch.ResetRoomBindingEvidence(_index);
                _index = next; _attempt = team.Attempt;
                batch.MarkCurrentBindingStarted();
            }
            if (ended)
            {
                if (_result != own.Result) _item = null;
                // This is a member's accepted terminal report, not a synthetic BGI job.
                // No handle is manufactured and no result ACK is sent for an unknown handle.
                var binding = batch.Bindings[_index];
                _item ??= new(binding.Name, binding.Type == "onedragon") { RequestKey = RequestKey(batch.BatchId, batch.SelfUid, _index, _attempt) };
                _item.State = BatchItemState.TerminalConfirmed;
                _result = own.Result; _reason = own.Reason;
                if (_result is "succeeded" or "local_tasks_failed")
                {
                    batch.MarkCurrentBindingSucceeded();
                    if (_result == "local_tasks_failed" || team.Reason.StartsWith("completed_with_task_errors:", StringComparison.Ordinal)
                        && team.Reason["completed_with_task_errors:".Length..].Split(',').Contains(batch.SelfUid, StringComparer.Ordinal))
                        batch.RestoreReportedLocalTaskError(own.Reason);
                    if (_index == batch.Bindings.Count - 1)
                    {
                        if (batch.LocalTasksFailed) batch.MarkLocalFinishedWithTaskErrors(_epoch!);
                        else batch.MarkLocalSuccess(_epoch!);
                    }
                }
                io.ItemStatus(_index, own.Result == "succeeded" ? "completed" : "failed", "已接回服务端原成员终态：" + own.Result);
            }
            else
            {
                // A later binding is still pending. Its exact retained request key is
                // looked up before a send; earlier indices are not replayed.
                _hoeingFinished = own.HoeingFinished;
                var binding = batch.Bindings[_index];
                _item ??= new(binding.Name, binding.Type == "onedragon")
                { RequestKey = RequestKey(batch.BatchId, batch.SelfUid, _index, _attempt), GameBatchId = GameBatchIdentity(), State = BatchItemState.Submitted };
            }
            batch.SetControlItemSubmitted(_item?.State == BatchItemState.Submitted);
            SaveProgress();
        }
        if (own.HoeingFinished) _hoeingFinished = true;
        _restoredServerChecked = true;
    }

    internal static bool SameEpoch(BgiEpoch? expected, BgiEpoch? actual) => expected != null && actual != null
        && expected.ProcessId == actual.ProcessId && expected.StartTicksUtc == actual.StartTicksUtc;

    internal static bool ConfirmsLocalTaskExit(BgiJobInfo job, string jobId, BgiEpoch epoch,
        string requestKey, bool cancelled) => Guid.TryParse(jobId, out var expectedJob)
        && Guid.TryParse(job.JobId, out var observedJob) && expectedJob == observedJob
        && SameEpoch(epoch, job.Epoch) && job.IdempotencyKey == requestKey
        && job.State == (cancelled ? "cancelled" : "failed") && job.WasCancelled == cancelled
        && job.ExecutionExitConfirmed;

    private static bool SameJob(string left, string right) => Guid.TryParse(left, out var a)
        && Guid.TryParse(right, out var b) ? a == b : string.Equals(left, right, StringComparison.Ordinal);

    internal static string RequestKey(string batchId, string uid, int index, int attempt) => "hoeing.v2/"
        + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{batchId}\n{uid}\n{index}\n{attempt}"))).ToLowerInvariant();

    internal static bool KnownRejection(string? code) => code is "queue_full" or "queue_unavailable"
        or "capability_required" or "invalid_request" or "stale_epoch" or "request_expired"
        or "unsupported_operation" or "task_busy" or "manual_stop_cooldown" or "service_unavailable";

    private async Task<CoordinatedBatchSnapshot> ExchangeAsync(CancellationToken ct, TimeSpan? remaining = null)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = remaining is { } left && left < io.AuthorityRpcTimeout ? left : io.AuthorityRpcTimeout;
        if (timeout <= TimeSpan.Zero) throw new TimeoutException("原批次控制连接等待预算已耗尽");
        bound.CancelAfter(timeout);
        SaveProgress();
        var reportHoeing = _hoeingFinished && !batch.IsCancellationRequested
            && _result is "" or "local_tasks_failed"
            && _lastObservedTeam?.Phase is not ("stopping" or "completed" or "aborted")
            && !RoomRecordedHoeing(_lastObservedTeam);
        var snapshot = await io.Exchange(_stage, reportHoeing ? "hoeing_finished" : _result,
            _reason, _index, _attempt, bound.Token);
        var start = batch.Start!;
        if (snapshot.Protocol != "hoeing.start.v2" || snapshot.BatchId != batch.BatchId
            || snapshot.Generation != batch.Generation || snapshot.Revision < _revision
            || snapshot.Index < _index || snapshot.Index > batch.Bindings.Count
            || snapshot.Attempt < 0 || !batch.PriorityRecoveryEnabled && snapshot.Attempt > 1
            || snapshot.ParticipantUids.Count != start.ParticipantUids.Count
            || !new HashSet<string>(start.ParticipantUids, StringComparer.Ordinal).SetEquals(snapshot.ParticipantUids)
            || !snapshot.Bindings.TryGetValue(batch.SelfUid, out var bindings) || !batch.Bindings.SequenceEqual(bindings))
            throw new InvalidOperationException("批次身份、冻结绑定或版本不匹配，禁止推进");
        if (_revision != snapshot.Revision)
            io.Log(HoeingLogText.TeamSnapshot(snapshot));
        _revision = snapshot.Revision;
        // 推送、断线和本机异常都不是撤销依据。只接受本批本次尝试的权威中止回执。
        if (snapshot.Phase == "aborted" && snapshot.Index == _index && snapshot.Attempt == _attempt)
            _jointAbortConfirmed = true;
        batch.ObserveRoomCompletionAuthority(snapshot);
        return snapshot;
    }

    private void StartStage(Func<CancellationToken, Task> action, bool preparation)
    {
        _stageCancellation?.Dispose();
        _stageCancellation = CancellationTokenSource.CreateLinkedTokenSource(batch.Cts.Token);
        if (!ContinueByState) _stageCancellation.CancelAfter(io.StageTimeout);
        _stageStarted = DateTime.UtcNow;
        var token = _stageCancellation.Token;
        var task = Task.Run(() => action(token), CancellationToken.None);
        if (preparation) _prepare = task;
        else _takeover = task;
    }

    private async Task<bool> ObserveStageAsync(Task task, string failure, CancellationToken ct)
    {
        if (!task.IsCompleted && (ContinueByState || DateTime.UtcNow - _stageStarted < io.StageTimeout)) return false;
        try
        {
            if (!task.IsCompleted) throw new TimeoutException($"本机阶段执行超过{io.StageTimeout.TotalSeconds:0.###}秒，已停止本轮");
            await task;
            ct.ThrowIfCancellationRequested();
            return true;
        }
        catch (BgiStateContinuationStoppedException)
        {
            batch.Cancel();
            throw;
        }
        catch (Exception ex) when (ContinueByState && !batch.IsCancellationRequested
            && ex is not (ControlContextRevokedException or CoordinatedPermanentFailureException))
        {
            // Retry only after the previous stage has ended; its ticket/frozen request stays on this batch.
            io.Status("reconciling", "本机准备尚未完成，按原批次继续：" + ex.Message);
            if (ReferenceEquals(task, _prepare)) _prepare = null;
            if (ReferenceEquals(task, _takeover)) _takeover = null;
            return false;
        }
        catch (Exception ex) when (!batch.IsCancellationRequested)
        {
            _result = failure;
            _reason = LimitReason(ex.Message);
            throw;
        }
    }

    internal async Task<bool> RunAsync()
    {
        if (batch.Start == null || batch.Bindings.Count == 0 || string.IsNullOrWhiteSpace(batch.SelfUid))
            throw new InvalidOperationException("统一开始缺少冻结批次、成员或绑定");
        if (ContinueByState) batch.StateContinuationEnabled = true;
        RestoreProgress();
        var ct = batch.Cts.Token;
        var lastContact = io.Clock.GetTimestamp();
        TimeSpan RemainingContactBudget() => ContinueByState ? TimeSpan.MaxValue
            : batch.RemainingRunningControlBudget ?? io.AuthorityContactTimeout - io.Clock.GetElapsedTime(lastContact);
        try
        {
            while (true)
            {
                batch.ObserveRecoveryStopSignal();
                ct.ThrowIfCancellationRequested();
                SaveProgress();
                await RetryAcknowledgementsAsync(ct);
                if (batch.LocalCompletionReady && batch.LocalFinalizationTask is not null)
                    await ObserveLocalFinalizationAsync();
                CoordinatedBatchSnapshot team;
                try
                {
                    var remaining = RemainingContactBudget();
                    if (remaining <= TimeSpan.Zero) throw new TimeoutException("原批次控制连接等待预算已耗尽");
                    team = await ExchangeAsync(ct, remaining);
                    ct.ThrowIfCancellationRequested();
                    if (RemainingContactBudget() <= TimeSpan.Zero)
                        throw new TimeoutException("控制回应到达时原批次等待预算已耗尽");
                    lastContact = io.Clock.GetTimestamp();
                    batch.RecordControlContact(team, io.Clock, io.RunningAuthorityContactTimeout);
                    _lastObservedTeam = team;
                }
                catch (Exception ex) when (!batch.IsCancellationRequested && ex is not ControlContextRevokedException
                    && ex is IOException or TimeoutException or OperationCanceledException
                    && RemainingContactBudget() > TimeSpan.Zero)
                {
                    var remaining = RemainingContactBudget();
                    if (remaining <= TimeSpan.Zero) throw;
                    if (ContinueByState && _lastObservedTeam is { } last
                        && (last.Phase is "running" or "stopping" || IsFinishedRoomWithLocalTail(last))
                        && _item?.State == BatchItemState.Submitted)
                    {
                        // A lost control link cannot erase BGI execution facts, nor authorize another send.
                        try { await RunItemAsync(last, ct, allowSubmit: false); }
                        catch (Exception readError) when (!batch.IsCancellationRequested
                            && readError is not ControlContextRevokedException
                            && readError is IOException or TimeoutException or OperationCanceledException or System.Text.Json.JsonException)
                        { ObservationUnavailable("原任务观察暂不可用：" + readError.Message); }
                        if (batch.LocalCompletionReady && !batch.PriorityRecoveryEnabled) await ObserveLocalFinalizationAsync();
                    }
                    io.Status("reconciling", "控制通道暂不可用，保留原任务并继续连接");
                    await Task.Delay(remaining < io.PollInterval ? remaining : io.PollInterval, ct);
                    continue; // 没有权威回应时只能续等，不能启动或推进。
                }
                if (ContinueByState && team.Phase == "aborted" && OnlineHoeingBatch.IsExplicitStopReason(team.Reason))
                {
                    batch.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
                try { await ReconcileRestoredProgressAsync(team, ct); }
                catch (BgiStateContinuationStoppedException) { batch.Cancel(); throw; }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not ControlContextRevokedException
                    && ex is IOException or TimeoutException or OperationCanceledException)
                {
                    io.Status("reconciling", "原成员恢复进度暂未核对，等待恢复：" + ex.Message);
                    await Task.Delay(io.PollInterval, ct);
                    continue;
                }
                if (_result == "local_tasks_failed" && batch.ObserveLocalTasksFailureAccepted(team) && !ContinueByState)
                {
                    batch.Outcome = "failed";
                    io.Status("cleaning", "联机锄地已完成，本机普通任务失败；正在释放本机执行权，队友继续当前项");
                    return false; // Cleanup only releases this exact job/ticket. No success policy is run.
                }
                if (!ContinueByState && team.Phase == "aborted" && team.Reason.StartsWith("local_tasks_failed:", StringComparison.Ordinal)
                    && batch.CurrentBindingSucceeded && !batch.LocalCompletionReady && !batch.IsCancellationRequested)
                {
                    batch.PendingBindingsSkipped = true;
                    batch.Outcome = "partial_completed";
                    batch.TeamFailureReason = team.Reason;
                    batch.Message = "当前绑定已完成；因成员普通任务失败，后续绑定未启动";
                    io.Status("cleaning", batch.Message);
                    return false;
                }
                if (team.Phase == "aborted" && batch.PriorityRecoveryEnabled
                    && batch.LocalCompletionReady && !batch.CoordinatedSucceeded)
                {
                    // The local receipt remains in the item/history. It cannot authorize a
                    // completion action after the joint operation has been revoked.
                    batch.TeamFailureReason = team.Reason;
                    batch.RetryUnfinishedJointItem();
                }
                if (team.Phase == "aborted" && batch.PreserveLocalSuccess(team.Reason))
                {
                    batch.TeamFailureReason = team.Reason;
                    if (!await ObserveLocalFinalizationAsync(publishStatus: true))
                    {
                        await Task.Delay(io.PollInterval, ct);
                        continue;
                    }
                    if (ContinueByState && _pendingAcknowledgements.Count != 0)
                    {
                        await Task.Delay(io.PollInterval, ct);
                        continue;
                    }
                    _complete = true;
                    batch.Outcome = batch.CompletionOutcome;
                    io.Status("completed", "本端已完成；队友异常不撤销本端结果或后继任务");
                    return true;
                }
                if (team.Phase == "aborted")
                {
                    batch.Outcome = team.Reason.Contains("cancel", StringComparison.Ordinal) || team.Reason == "manual_reset"
                        ? "cancelled" : team.Reason.Contains("unknown", StringComparison.Ordinal) ? "unknown" : "failed";
                    if (_result is not ("local_failed" or "local_tasks_failed")) _result = batch.Outcome;
                    _reason = LimitReason(team.Reason);
                    throw new InvalidOperationException("全队批次中止: " + team.Reason);
                }
                if (team.Phase == "completed")
                {
                    if (team.Index != batch.Bindings.Count || !batch.TakenOver)
                        throw new InvalidOperationException("服务端完成与本端执行身份不一致");
                    if (_item?.State == BatchItemState.Submitted && IsFinishedRoomWithLocalTail(team))
                    {
                        await ObserveItemAsync(team, ct, allowSubmit: false);
                        await Task.Delay(io.PollInterval, ct);
                        continue; // Keep the original BGI job until its tail exits.
                    }
                    if (_item?.State != BatchItemState.TerminalConfirmed || !(_result == "succeeded" || ContinueByState && _result == "local_tasks_failed"))
                        throw new InvalidOperationException("服务端完成与本端任务终态不一致");
                    batch.CoordinatedSucceeded = true;
                    if (!await ObserveLocalFinalizationAsync(publishStatus: true))
                    {
                        await Task.Delay(io.PollInterval, ct);
                        continue;
                    }
                    if (ContinueByState && _pendingAcknowledgements.Count != 0)
                    {
                        await Task.Delay(io.PollInterval, ct);
                        continue;
                    }
                    _complete = true;
                    batch.Outcome = batch.CompletionOutcome;
                    io.Status("completed", "全队任务完成，正在按本批策略收尾");
                    return true; // 正常结束的票据归外层冻结策略，不在这里释放。
                }
                if (team.Phase == "registering")
                    io.Status("registering", "等待全队登记");
                else if (team.Phase == "preparing")
                {
                    // 准备仍在重试时保留具体失败原因，避免与普通准备提示交替刷屏。
                    if (batch.Phase != "reconciling" || batch.Prepared)
                        io.Status("preparing", "正在准备本机，持续向全队报告状态");
                    if (!batch.Prepared && _prepare == null) StartStage(io.Prepare, preparation: true);
                    if (!batch.Prepared && await ObserveStageAsync(_prepare!, "preparation_failed", ct))
                    {
                        var jobs = await ReadJobsForObservationAsync(ct);
                        // Prepare already proved readiness; registry projection loss is not loss of the bound process.
                        var preparedEpoch = jobs?.Epoch ?? (ContinueByState ? io.ReadBoundEpoch?.Invoke() : null);
                        if (preparedEpoch is not { ProcessId: > 0, StartTicksUtc: > 0 })
                        {
                            await Task.Delay(io.PollInterval, ct);
                            continue;
                        }
                        if (!batch.TakenOver && batch.ExecutionEpoch is not null
                            && (batch.PriorityRecoveryEnabled || batch.IncomingRoomOrchestrationIntentId is not null
                                || batch.Start?.Source == "online")
                            && !SameEpoch(batch.ExecutionEpoch, preparedEpoch))
                        {
                            if (batch.PriorityRecoveryEnabled)
                            {
                                _prepare = null; // Recheck the original intent against the replacement before rebinding.
                                io.Status("reconciling", "准备完成后 BGI 进程变化，保留本批继续核对");
                                await Task.Delay(io.PollInterval, ct);
                                continue;
                            }
                            batch.Cancel();
                            throw new BgiStateContinuationStoppedException("上线受理后 BGI 进程已变化，不能沿用原停止状态接管");
                        }
                        _observationUnavailableSince = null;
                        _epoch = preparedEpoch;
                        batch.ExecutionEpoch = _epoch;
                        batch.Prepared = true;
                        _stage = "prepared";
                    }
                }
                else if (team.Phase == "takeover")
                {
                    if (batch.PriorityRecoveryEnabled && OriginalProcessExited()
                        && io.RecoverProcess is not null && _takeover?.IsCompleted != false)
                    {
                        try
                        {
                            _epoch = await io.RecoverProcess(_epoch!, ct);
                            batch.ExecutionEpoch = _epoch;
                            batch.Prepared = true; batch.TakenOver = true;
                            _stage = "takeoverConfirmed";
                        }
                        catch (BgiStateContinuationStoppedException) { batch.Cancel(); throw; }
                        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or TimeoutException)
                        { io.Status("reconciling", "原进程已退出，继续准备替代进程：" + ex.Message); }
                        await Task.Delay(io.PollInterval, ct);
                        continue;
                    }
                    if (!batch.Prepared) throw new InvalidOperationException("本端准备未完成，不执行接管");
                    io.Status("takeover", "全队准备完成，正在准确接管原任务");
                    if (!batch.TakenOver && _takeover == null) StartStage(io.Takeover, preparation: false);
                    if (!batch.TakenOver && await ObserveStageAsync(_takeover!, "takeover_failed", ct))
                    {
                        var jobs = await ReadJobsForObservationAsync(ct);
                        // Takeover has independently proved original-root exit and the real execution slot.
                        var takeoverEpoch = jobs?.Epoch ?? (ContinueByState ? io.ReadBoundEpoch?.Invoke() : null);
                        if (takeoverEpoch is null)
                        {
                            await Task.Delay(io.PollInterval, ct);
                            continue;
                        }
                        if (!SameEpoch(_epoch, takeoverEpoch))
                        {
                            if (batch.PriorityRecoveryEnabled)
                            {
                                _takeover = null;
                                io.Status("reconciling", "接管后 BGI 身份变化，保留本批等待核对");
                                await Task.Delay(io.PollInterval, ct);
                                continue;
                            }
                            throw new InvalidOperationException("接管期间 BGI 纪元已改变");
                        }
                        _observationUnavailableSince = null;
                        batch.TakenOver = true;
                        if (batch.ProcessRecoveryPreviousEpoch is not null) batch.CompleteProcessRecovery();
                        _stage = "takeoverConfirmed";
                    }
                }
                else if (team.Phase is "running" or "stopping")
                {
                    if (!batch.TakenOver) throw new InvalidOperationException("本端接管未确认，禁止业务项起步");
                    await ObserveItemAsync(team, ct);
                    if (batch.LocalCompletionReady && !batch.PriorityRecoveryEnabled)
                        await ObserveLocalFinalizationAsync(publishStatus: true);
                }
                else throw new InvalidOperationException("未知联机批次阶段: " + team.Phase);
                await Task.Delay(io.PollInterval, ct);
            }
        }
        catch (Exception ex)
        {
            if (batch.LocalCompletionReady && !batch.IsCancellationRequested)
            {
                batch.Outcome = batch.CompletionOutcome;
                batch.FailureReason ??= "本端任务已完成，收尾待确认：" + ex.Message;
                io.Log($"[全队批次] 保留本机已记录的执行结果；收尾尚未确认（批次={batch.BatchId}）：{ex.Message}");
                io.Status("cleanupPending", batch.FailureReason);
                return false;
            }
            if (batch.IsCancellationRequested) _result = batch.Outcome is "failed" or "cancelled" ? batch.Outcome : "unknown";
            else if (_result is not ("preparation_failed" or "takeover_failed" or "unknown" or "failed" or "local_failed" or "local_tasks_failed" or "cancelled"))
                _result = !batch.Prepared ? "preparation_failed" : !batch.TakenOver ? "takeover_failed" : "unknown";
            batch.Outcome = _result is "failed" or "local_failed" or "local_tasks_failed" or "preparation_failed" or "takeover_failed" ? "failed" : _result;
            _reason = LimitReason(_reason.Length == 0 ? ex.Message : _reason);
            batch.FailureReason ??= _reason;
            io.Log($"[全队批次] 本机结果：{HoeingLogText.Result(_result)}；{HoeingLogText.Reason(batch.FailureReason, diagnostic: true)}（批次={batch.BatchId}）");
            io.Status("aborted", "本批已中止，正在确认本批任务与接管责任清理");
            return false;
        }
        finally
        {
            batch.EndControlExecution(); // Reconnection may now settle receipts, never restart this loop.
            if (!_complete)
            {
                await CleanupAsync();
                // Reconnect/stop can finish the same cleanup after a slow stage exits.
                // Keep the original request/ticket facts; never infer "not sent" from an empty registry.
                batch.ReconcileControlCleanup = async ct =>
                {
                    await CleanupAsync(ct);
                    return batch.CleanupConfirmed;
                };
            }
            if (_prepare?.IsCompleted != false && _takeover?.IsCompleted != false)
            {
                _stageCancellation?.Dispose();
                _stageCancellation = null;
            }
        }
    }

    private async Task<bool> ObserveLocalFinalizationAsync(bool publishStatus = false)
    {
        if (!batch.LocalCompletionReady || io.FinalizeLocal is null) return true;
        if (batch.PriorityRecoveryEnabled && !batch.CoordinatedSucceeded) return false;
        var epoch = batch.LocalSuccessEpoch ?? throw new InvalidOperationException("本端成功缺少原 BGI 身份");
        var finalize = batch.BeginLocalFinalization(async () =>
        {
            await io.FinalizeLocal(epoch, batch.Cts.Token);
            batch.Cts.Token.ThrowIfCancellationRequested();
            batch.MarkLocalExecutionReleased(); // The callback may finish after team contact was lost.
        });
        if (!finalize.IsCompleted)
        {
            // A local query alone must not clear an unavailable control-channel warning.
            if (publishStatus)
                io.Status("completionPending", batch.CompletionPendingMessage
                    ?? "联机锄地已完成，正在确认绑定完成动作状态");
            return false;
        }
        await finalize;
        batch.Cts.Token.ThrowIfCancellationRequested();
        batch.MarkLocalExecutionReleased();
        return true;
    }

    private string GameBatchIdentity() => batch.PriorityRecoveryEnabled
        ? $"{batch.BatchId}/{_index}/{_attempt}" : batch.BatchId;

    private bool RoomRecordedHoeing(CoordinatedBatchSnapshot? team) => team is { EarlyHoeingCompletion: true }
        && team.Attempt == _attempt && (team.Index == _index || team.Phase == "completed" && team.Index == _index + 1)
        && team.Members.Any(m => m.Uid == batch.SelfUid && m.HoeingFinished);

    private bool IsFinishedRoomWithLocalTail(CoordinatedBatchSnapshot team) => team.Phase == "completed"
        && RoomRecordedHoeing(team);

    private async Task ObserveItemAsync(CoordinatedBatchSnapshot team, CancellationToken ct, bool allowSubmit = true)
    {
        try { await RunItemAsync(team, ct, allowSubmit); }
        catch (BgiStateContinuationStoppedException) { batch.Cancel(); throw; }
        catch (Exception ex) when (ContinueByState && !batch.IsCancellationRequested
            && ex is not ControlContextRevokedException
            && ex is IOException or TimeoutException or OperationCanceledException or System.Text.Json.JsonException)
        {
            ObservationUnavailable("原任务观察暂不可用：" + ex.Message);
        }
    }

    private async Task RunItemAsync(CoordinatedBatchSnapshot team, CancellationToken ct, bool allowSubmit = true)
    {
        var waitingForTail = IsFinishedRoomWithLocalTail(team);
        if (batch.PriorityRecoveryEnabled && OriginalProcessExited()
            && (waitingForTail || team.Index == _index && team.Attempt == _attempt))
        {
            if (_item?.State != BatchItemState.TerminalConfirmed)
            {
                var lost = batch.Bindings[_index];
                _item ??= new(lost.Name, lost.Type == "onedragon")
                    { RequestKey = RequestKey(batch.BatchId, batch.SelfUid, _index, _attempt) };
                _item.State = BatchItemState.TerminalConfirmed;
                if ((waitingForTail || team.Phase == "running" && _hoeingFinished))
                {
                    _result = "local_tasks_failed";
                    _reason = "联机锄地已完成，原 BGI 在后续普通任务期间退出";
                    if (_item.JobId is { } jobId)
                        batch.RecordLocalTasksFailure(_epoch!, _reason, _index, _attempt, jobId, _item.RequestKey);
                    else batch.RestoreReportedLocalTaskError(_reason);
                    batch.MarkCurrentBindingSucceeded();
                    batch.MarkLocalFinishedWithTaskErrors(_epoch!);
                    io.ItemStatus(_index, "failed", _reason);
                }
                else
                {
                    _result = "failed";
                    _reason = "原 BGI 的 PID 与启动时间已确认退出，等待全队退出当前项后共同恢复";
                    io.ItemStatus(_index, "unknown", _reason);
                }
                batch.SetControlItemSubmitted(false);
                SaveProgress();
            }
            return;
        }
        if (!waitingForTail && (team.Index != _index || team.Attempt != _attempt))
        {
            if (batch.LocalCompletionReady && !batch.PriorityRecoveryEnabled)
                throw new InvalidOperationException("本端最后一项已完成并进入收尾，不重放旧批次");
            var nextItem = team.Index == _index + 1 && team.Attempt == 0
                && (_result == "succeeded" || ContinueByState && _result == "local_tasks_failed");
            var recovery = team.Index == _index && team.Attempt == _attempt + 1
                && (_result is "failed" or "stopped" or "succeeded"
                    || batch.PriorityRecoveryEnabled && _result is "local_failed" or "local_tasks_failed");
            if (_item?.State != BatchItemState.TerminalConfirmed || (!nextItem && !recovery))
                throw new InvalidOperationException("旧项未确认退出或恢复推进不合法");
            if (!batch.PriorityRecoveryEnabled && team.Index == _index && _completedNative > 0)
                throw new InvalidOperationException("本项已有联机锄地完成证据，不整组重跑");
            if (batch.PriorityRecoveryEnabled && OriginalProcessExited())
            {
                if (!allowSubmit || io.RecoverProcess is null) return;
                var replacement = await io.RecoverProcess(_epoch!, ct);
                if (SameEpoch(_epoch, replacement)) throw new IOException("未取得新的 BGI 进程身份");
                _epoch = replacement;
                batch.ExecutionEpoch = replacement;
            }
            if (recovery)
            {
                batch.ResetRoomBindingEvidence(_index);
                if (batch.PriorityRecoveryEnabled) batch.RetryUnfinishedJointItem();
            }
            _index = team.Index; _attempt = team.Attempt;
            io.ItemStatus(_index, "pending", recovery ? "等待共同恢复的新尝试" : "等待本项执行");
            _item = null; _result = ""; _reason = ""; _cancelSent = false; _completedNative = 0;
            _hoeingFinished = false;
            _retryStopDeferredForGameRecovery = false;
            batch.SetControlItemSubmitted(false);
            batch.MarkCurrentBindingStarted();
        }
        if (_index >= batch.Bindings.Count) throw new InvalidOperationException("运行项越过冻结绑定范围");
        var binding = batch.Bindings[_index];
        if (ContinueByState && io.ReadBoundEpoch?.Invoke() is { } boundEpoch && !SameEpoch(_epoch, boundEpoch))
        {
            if (batch.PriorityRecoveryEnabled) throw new IOException("原 BGI 进程或连接正在变化，等待旧进程退出和恢复授权");
            throw new ControlContextRevokedException("原 BGI 已明确变化，撤销旧批次的新启动权限", batch.Cts.Token);
        }
        _item ??= new BatchExpectedItem(binding.Name, binding.Type == "onedragon")
            { RequestKey = RequestKey(batch.BatchId, batch.SelfUid, _index, _attempt), GameBatchId = GameBatchIdentity(),
                State = batch.PriorityRecoveryEnabled ? BatchItemState.Submitted : BatchItemState.PendingSubmit };
        if (_item.State == BatchItemState.TerminalConfirmed && _result.Length > 0)
            return; // Already observed terminal evidence survives a later disconnect or BGI restart.
        if (waitingForTail) io.Status("running", "全队锄地已完成，本机仍在运行配置组后续任务");
        else io.Status(team.Phase, $"第 {_index + 1}/{batch.Bindings.Count} 项：{binding.Name}（恢复 {_attempt} 次）");
        using var rpc = CancellationTokenSource.CreateLinkedTokenSource(ct);
        rpc.CancelAfter(TimeSpan.FromSeconds(10));
        var jobs = await ReadJobsForObservationAsync(rpc.Token);
        if (jobs is null && !ContinueByState) return;
        if (jobs is not null)
        {
            if (!SameEpoch(_epoch, jobs.Epoch))
            {
                if (batch.PriorityRecoveryEnabled) throw new IOException("BGI 纪元已变化，等待原进程核对及恢复");
                throw new InvalidOperationException("BGI 纪元已变化，不向后继进程重放");
            }
            AttachOriginalJob(jobs);
        }
        BgiTaskQueueStatus? original = null;
        if (ContinueByState && _item.State == BatchItemState.Submitted && io.ResolveOriginal is not null)
        {
            original = await ReadObservationAsync(token => io.ResolveOriginal(_item.RequestKey, token), rpc.Token);
            if (original is not null)
            {
                if (!SameEpoch(_epoch, original.Epoch))
                {
                    if (batch.PriorityRecoveryEnabled) throw new IOException("原请求查询期间 BGI 纪元已变化，等待核对");
                    throw new InvalidOperationException("原请求查询的 BGI 纪元已变化，不重放");
                }
                if (original.IdempotencyKey != _item.RequestKey)
                    throw new InvalidOperationException("原请求查询返回了不同请求编号，不重放");
                var priorRejected = jobs?.Jobs.Any(j => j.JobId is { } observed && _item.JobId is { } prior
                    && SameJob(observed, prior) && j.IdempotencyKey == _item.RequestKey && IsUnacceptedQueueDiagnostic(j)) == true;
                if (!string.IsNullOrWhiteSpace(original.TaskHandle))
                {
                    if (_item.JobId is not null && !SameJob(_item.JobId, original.TaskHandle) && !priorRejected)
                        throw new InvalidOperationException("原请求对应的任务编号冲突，不重放");
                    _item.JobId = original.TaskHandle;
                }
                else if (original.Status == "not_found" && (_item.JobId is null || priorRejected))
                {
                    // Only the retained-key authority can prove absence; an empty ordinary JobRegistry cannot.
                    _item.JobId = null;
                    _item.State = BatchItemState.PendingSubmit;
                    batch.SetControlItemSubmitted(false);
                    io.ItemStatus(_index, "pending", "原键权威查询确认尚未提交");
                }
            }
        }
        if (jobs is null && original is null)
        {
            if (batch.PriorityRecoveryEnabled && _epoch is not null && !batch.ExplicitStopRequested
                && _observationUnavailableTimestamp is { } unavailable
                && io.Clock.GetElapsedTime(unavailable) >= TimeSpan.FromMinutes(3)
                && io.TerminateUnresponsiveOwner is not null)
            {
                batch.ObserveRecoveryStopSignal();
                ct.ThrowIfCancellationRequested();
                if (await io.TerminateUnresponsiveOwner(_epoch, ct)) return;
            }
            // Only a never-sent item may use the already completed takeover and a still-bound epoch.
            // Missing queue/registry facts for a submitted request never authorize a replacement send.
            if (!ContinueByState || _item.State != BatchItemState.PendingSubmit
                || !SameEpoch(_epoch, io.ReadBoundEpoch?.Invoke())) return;
        }
        if (!ContinueByState && _item.State == BatchItemState.Submitted && _item.JobId == null
            && DateTime.UtcNow - _submittedAt > io.SubmissionReconcileTimeout)
            throw new TimeoutException("启动回执未知且按原请求键未找到作业，禁止重发");
        if (team.Phase == "stopping" && _result.Length == 0
            && (!ContinueByState || batch.PriorityRecoveryEnabled || batch.ExplicitStopRequested))
        {
            if (_item.State == BatchItemState.PendingSubmit)
            {
                _item.State = BatchItemState.TerminalConfirmed; _result = "stopped";
                io.ItemStatus(_index, "cancelled", "共同停止，原任务未提交");
            }
            else if (_item.JobId != null && !_cancelSent)
            {
                if (batch.ExplicitStopRequested || io.CancelOwnedForRetry == null)
                {
                    await io.CancelOwned(_item.JobId, rpc.Token);
                    _cancelSent = true;
                }
                else if (!_retryStopDeferredForGameRecovery)
                {
                    _cancelSent = await io.CancelOwnedForRetry(_item.JobId, rpc.Token);
                    _retryStopDeferredForGameRecovery = !_cancelSent;
                }
            }
        }
        if (_item.State == BatchItemState.Submitted && _item.JobId != null && _result.Length == 0)
        {
            var terminal = original is { TaskHandle: not null, Status: not "not_found" }
                ? original : await ReadObservationAsync(token => io.ReadTerminal(_item.JobId, token), rpc.Token);
            if (ContinueByState && terminal is { Status: "completed" or "failed" or "queueCancelled", ExecutionExitConfirmed: false })
            {
                ObservationUnavailable("本批任务已报告终态，仍在等待实际退出");
                return;
            }
            if (terminal?.Status is null or "" or "not_found")
            {
                ObservationUnavailable("本批作业终态暂不可读");
                return;
            }
            if (io.RequireFinishEvidence && (terminal.Status is "completed" or "failed" or "queueCancelled")
                && terminal.HoeingEvidence?.MatchesTerminal(terminal) != true)
            {
                ObservationUnavailable("本批整组终态与联机执行证据未完整对齐");
                return;
            }
            // Projection identities are also required for per-task state and room-switch authorization.
            var exact = terminal.TaskHandle is { } handle && SameJob(handle, _item.JobId)
                && terminal.IdempotencyKey == _item.RequestKey && SameEpoch(_epoch, terminal.Epoch);
            batch.Restart.Observe(_index, _attempt, terminal, exact);
            if (batch.Policy?.RoomSwitch is not null && !exact)
            {
                ObservationUnavailable("本批作业终态身份不完整");
                return;
            }
            if (exact && terminal!.Status is "pending" or "running")
                io.ItemStatus(_index, terminal.Status == "running" ? "running" : "queued",
                    $"作业 {_item.JobId}（尝试 {_attempt + 1}）");
            if (terminal.HoeingEvidence is { IsValid: true } evidence)
            {
                _completedNative = Math.Max(_completedNative, evidence.Completed);
                if (team is { Phase: "running", EarlyHoeingCompletion: true } && exact && !_item.IsOneDragon
                    && _index == batch.Bindings.Count - 1 && evidence.AllPlannedHoeingCompleted)
                    _hoeingFinished = true;
            }
            var localTasksCancellation = !batch.IsCancellationRequested && !_cancelSent
                && (team.Phase == "running" || waitingForTail)
                && terminal.HoeingEvidence?.IsLocalTasksCancellation(terminal) == true;
            var localTasksFailure = io.RequireLocalTaskFailureIsolation
                && (terminal.HoeingEvidence?.IsLocalTasksFailure(terminal) == true || localTasksCancellation);
            if (ContinueByState && terminal.HoeingEvidence?.PlannedNativeCount is { } planned
                && terminal.HoeingEvidence.Completed < planned) localTasksFailure = false;
            if (localTasksFailure && !((waitingForTail || _hoeingFinished) && exact && terminal.ExecutionExitConfirmed))
            {
                bool? identityConfirmed = null;
                var confirm = localTasksCancellation ? io.ConfirmLocalTasksCancellation : io.ConfirmLocalTasksFailure;
                if (confirm is not null)
                {
                    try { identityConfirmed = await confirm(_item.JobId, _epoch!, _item.RequestKey, rpc.Token); }
                    catch (Exception ex) when (!batch.IsCancellationRequested
                        && ex is IOException or TimeoutException or OperationCanceledException) { }
                }
                if (identityConfirmed != true)
                {
                    ObservationUnavailable("本机普通任务失败的原作业身份尚未确认");
                    return;
                }
            }
            ct.ThrowIfCancellationRequested();
            _observationUnavailableSince = null;
            var retryableExit = false;
            // 配置还可能在提交与 BGI 真正启动之间被重写。只在原作业明确未启动且已退出时
            // 请求服务端协调下一次尝试，不在本机重放已受理的请求。
            string? configurationFailure = null;
            if (batch.PriorityRecoveryEnabled && exact && _completedNative == 0
                && terminal is { Status: "failed", ErrorCode: "configuration_changed", ExecutionExitConfirmed: true,
                    Cancelled: false, StopRequested: false, HoeingEvidence: { Started: 0, Sealed: true, IsValid: true } }
                && io.CheckConfiguration != null && io.VerifyStopFence != null)
            {
                try
                {
                    await io.CheckConfiguration(_item, _epoch!, rpc.Token);
                    await io.VerifyStopFence(_epoch!, rpc.Token);
                    retryableExit = true;
                }
                catch (CoordinatedPermanentFailureException ex) { configurationFailure = ex.Message; }
            }
            if (batch.PriorityRecoveryEnabled && exact && terminal!.ExecutionExitConfirmed
                && terminal.ErrorCode is "manual_stop_version_conflict" or "manual_stop_cooldown" or "game_recovery_cancelled")
            {
                // A terminal reason alone does not prove F11. In particular older BGI
                // startup paths also use manual_stop_version_conflict for non-stop errors.
                // A fresh same-epoch fence distinguishes them without rebinding authority.
                if (io.VerifyStopFence is null)
                {
                    ObservationUnavailable("原终态的停止原因仍待核对");
                    return;
                }
                await io.VerifyStopFence(_epoch!, rpc.Token);
                retryableExit = true;
            }
            _result = localTasksFailure ? "local_tasks_failed" : retryableExit ? "failed"
                : CoordinatedBatchOutcome.Classify(terminal, team.Phase == "stopping");
            if (!localTasksFailure && _completedNative > 0 && (terminal?.Status == "failed" || _result == "stopped"))
                _result = "local_failed"; // The group failed after real hoeing work; restarting it would repeat that work.
            if (!string.IsNullOrWhiteSpace(terminal?.ErrorCode))
                _reason = LimitReason(terminal.ErrorCode + ": " + (configurationFailure ?? terminal.ErrorMessage));
            if (terminal?.Status is "completed" or "failed" or "queueCancelled")
            {
                _item.State = BatchItemState.TerminalConfirmed;
                batch.SetControlItemSubmitted(false); // A terminal item only needs the original receipt/cleanup budget.
                if (ContinueByState) _pendingAcknowledgements[_item.RequestKey] = (_item.JobId!, _epoch!);
            }
            if (_result == "local_failed")
                _reason = LimitReason($"联机锄地已完成 {_completedNative} 次，本机配置组后续失败，禁止整组重跑；" + _reason);
            if (_result == "local_tasks_failed")
            {
                var outcome = localTasksCancellation ? "已完成锄地后的本机任务已取消或切换" : "本机普通任务失败";
                _reason = LimitReason($"{outcome}；本项已完成 {_completedNative} 次联机锄地，"
                    + (ContinueByState ? "保留错误并继续后续绑定与设定动作；" : "不重跑且不执行成功完成动作；") + _reason);
                batch.RecordLocalTasksFailure(_epoch!, _reason, _index, _attempt, _item.JobId!, _item.RequestKey);
            }
            if (_item.State == BatchItemState.TerminalConfirmed && exact && terminal!.ExecutionExitConfirmed)
            {
                if (_result == "succeeded")
                {
                    batch.RecordRoomBindingSuccess(_index, _attempt, _item.JobId!, _item.RequestKey, _epoch!, terminal);
                    io.ItemStatus(_index, "completed", $"本机作业 {_item.JobId} 已确认成功");
                }
                else io.ItemStatus(_index,
                    terminal.Cancelled || terminal.Status == "queueCancelled" || _result is "cancelled" or "stopped" ? "cancelled"
                    : terminal.Status == "failed" || localTasksFailure ? "failed" : "unknown", _reason);
            }
            if (_result == "unknown") throw new InvalidOperationException("本批任务终态未知");
            if (_item.State == BatchItemState.TerminalConfirmed
                && (_result == "succeeded" || ContinueByState && _result == "local_tasks_failed"))
            {
                batch.MarkCurrentBindingSucceeded();
                if (_index == batch.Bindings.Count - 1)
                {
                    if (batch.LocalTasksFailed) batch.MarkLocalFinishedWithTaskErrors(_epoch!);
                    else batch.MarkLocalSuccess(_epoch!);
                }
            }
        }
        if (!allowSubmit || team.Phase != "running" || _result.Length != 0 || _item.State != BatchItemState.PendingSubmit) return;
        if (io.CheckConfiguration != null)
        {
            try { await io.CheckConfiguration(_item, _epoch!, rpc.Token); }
            catch (CoordinatedPermanentFailureException ex)
            {
                _item.State = BatchItemState.TerminalConfirmed;
                _result = "preparation_failed";
                _reason = LimitReason(ex.Message);
                io.ItemStatus(_index, "failed", _reason);
                return;
            }
            rpc.Token.ThrowIfCancellationRequested();
        }
        _observationUnavailableSince = null;
        _item.State = BatchItemState.Submitted; // 发送前保留唯一请求身份；任何不确定都不得生成第二次提交。
        batch.SetControlItemSubmitted(true); // Includes a possible send whose response/observation is unknown.
        _submittedAt = DateTime.UtcNow;
        SaveProgress();
        BgiTaskSubmitResult submitted;
        try { submitted = await io.Submit(_item, _epoch!, rpc.Token); }
        catch (BgiStateContinuationStoppedException)
        {
            // The first frozen request was rejected before any task.start frame was sent.
            _item.State = BatchItemState.PendingSubmit;
            batch.SetControlItemSubmitted(false);
            batch.Cancel();
            throw;
        }
        catch (ControlSubmissionDeferredException) when (!batch.IsCancellationRequested)
        {
            // The admission gate guarantees no BGI send was invoked. Keep the same request key.
            _item.State = BatchItemState.PendingSubmit;
            batch.SetControlItemSubmitted(false);
            _submittedAt = default;
            return;
        }
        catch (BgiNotSentException ex) when (BgiNotSentException.IsKnownEvidenceCode(ex.EvidenceCode))
        {
            if (ContinueByState)
            {
                _item.State = BatchItemState.PendingSubmit;
                batch.SetControlItemSubmitted(false);
                ObservationUnavailable("本批原请求尚未发送，条件恢复后继续：" + ex.Message);
                return;
            }
            _item.State = BatchItemState.TerminalConfirmed;
            batch.SetControlItemSubmitted(false);
            _result = "failed"; _reason = LimitReason(ex.Message);
            io.ItemStatus(_index, "failed", _reason);
            return;
        }
        catch (Exception ex) when (!batch.IsCancellationRequested && ex is IOException or TimeoutException or OperationCanceledException)
        {
            io.Log($"[全队批次] 第 {_index + 1} 项「{binding.Name}」的启动回执未确认。助手将查询原请求，尚不能断定任务未启动（批次={batch.BatchId}）：{ex.Message}");
            io.ItemStatus(_index, "unknown", "启动回执未确认");
            return;
        }
        if (ContinueByState && !submitted.Success && submitted.ErrorCode is "manual_stop_fence" or "manual_stop_version_conflict")
        {
            // The same key might have been accepted before its reply was lost: reconcile/cancel it, never create a new key.
            batch.Cancel();
            throw new BgiStateContinuationStoppedException("BGI 已确认用户停止原批次，不再继续启动");
        }
        if (!submitted.Success && KnownRejection(submitted.ErrorCode))
        {
            if (ContinueByState && submitted.ErrorCode is ("queue_full" or "queue_unavailable" or "task_busy"
                or "manual_stop_cooldown" or "service_unavailable" or "stale_epoch"))
            {
                // The rejection only concerns this send. Retained-key lookup on the next
                // iteration proves whether an earlier lost reply was accepted. Waiting on
                // cooldown keeps the original stop fence; it cannot create a new intent.
                if (io.ResolveOriginal is null)
                {
                    _item.State = BatchItemState.PendingSubmit;
                    batch.SetControlItemSubmitted(false);
                }
                ObservationUnavailable("BGI 尚未接收本次发送，按原请求核对并继续：" + submitted.ErrorCode);
                return;
            }
            _item.State = BatchItemState.TerminalConfirmed;
            batch.SetControlItemSubmitted(false);
            _result = submitted.ErrorCode == "manual_stop_cooldown" ? "cancelled" : "failed";
            _reason = LimitReason(submitted.ErrorCode + ": " + submitted.ErrorMessage);
            io.ItemStatus(_index, _result, _reason);
            return;
        }
        if (!submitted.Success || submitted.Status is not ("queued" or "adopted" or "already_executed")
            || string.IsNullOrWhiteSpace(submitted.TaskHandle))
        { io.Log("[全队批次] 提交结果未知，保留原请求身份补查: " + submitted.ErrorCode);
            io.ItemStatus(_index, "unknown", "启动回执未确认"); return; }
        _item.JobId = submitted.TaskHandle;
        io.ItemStatus(_index, "queued", $"本机作业 {_item.JobId} 已受理，等待实际执行");
        io.Log($"[全队批次] BGI 已返回第 {_index + 1} 项「{binding.Name}」的作业编号，执行结果待核对（回执={submitted.Status}，批次={batch.BatchId}，重试序号={_attempt}，作业={_item.JobId}）");
    }

    private async Task<T?> ReadObservationAsync<T>(Func<CancellationToken, Task<T?>> read, CancellationToken ct)
        where T : class
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var observed = await CoordinatedBatchReads.ReadAsync(read, budget.Token);
            if (observed is not null)
            {
                // 作业列表可读不代表终态已确认；完整观测成功后由调用方重置补查预算。
                _observationUnavailableTimestamp = null;
                if (_epoch is { } epoch) io.ExecutorObserved?.Invoke(epoch);
            }
            return observed;
        }
        catch (Exception ex) when (!batch.IsCancellationRequested
            && ex is IOException or TimeoutException or OperationCanceledException or System.Text.Json.JsonException)
        { return null; }
    }

    private async Task<BgiJobListSnapshot?> ReadJobsForObservationAsync(CancellationToken ct)
    {
        var jobs = await ReadObservationAsync(io.ReadJobs, ct);
        if (jobs?.Epoch is not { ProcessId: > 0, StartTicksUtc: > 0 })
        {
            ObservationUnavailable("BGI 作业状态暂不可读");
            return null;
        }
        return jobs;
    }

    private void ObservationUnavailable(string message)
    {
        var now = DateTime.UtcNow;
        _observationUnavailableSince ??= now;
        _observationUnavailableTimestamp ??= io.Clock.GetTimestamp();
        if (!ContinueByState && now - _observationUnavailableSince >= io.ObservationReconcileTimeout)
            throw new TimeoutException(message + "，有界补查后仍未确认；未重发任务");
        if (_item?.State == BatchItemState.Submitted) io.ItemStatus(_index, "unknown", message);
        io.Status("reconciling", message + "，正在按原任务身份补查；未重发任务");
    }

    private static bool IsUnacceptedQueueDiagnostic(BgiJobInfo job)
        => job.State == "rejected" && job.ErrorCode == "queue_full";

    private void AttachOriginalJob(BgiJobListSnapshot jobs)
    {
        if (_item == null || _item.State != BatchItemState.Submitted) return;
        // BGI's queue-full branch writes a diagnostic Registry row but no retained
        // queue item. The exact retained-key query, not that row, controls retry.
        var matches = jobs.Jobs.Where(j => j.IdempotencyKey == _item.RequestKey
            && !(ContinueByState && IsUnacceptedQueueDiagnostic(j))).ToList();
        if (matches.Count > 1) throw new InvalidOperationException("原请求键对应的作业身份冲突");
        if (matches.Count == 1 && _item.JobId != null && !SameJob(matches[0].JobId, _item.JobId))
        {
            // Older assistant versions could persist the rejected diagnostic's ID. Only
            // the retained key may replace it with the actual accepted receipt.
            if (ContinueByState && jobs.Jobs.Any(j => j.JobId is { } observed && SameJob(observed, _item.JobId)
                && j.IdempotencyKey == _item.RequestKey && IsUnacceptedQueueDiagnostic(j))) return;
            throw new InvalidOperationException("原请求键对应的作业身份冲突");
        }
        if (matches.Count == 1) _item.JobId ??= matches[0].JobId;
    }

    // 返回 true 只表示需要继续核对退出，真正释放仍须取得原作业的退出回执。
    private async Task<bool> RequestOwnedExitAsync(BgiTaskQueueStatus? status, CancellationToken ct)
    {
        if (_item?.JobId is not { } jobId) return false;
        if (ContinueByState && !batch.ExplicitStopRequested)
        {
            if (!_jointAbortConfirmed || batch.LocalExecutionReleased || batch.LocalCompletionReady || _hoeingFinished
                || !SameEpoch(_epoch, batch.ExecutionEpoch) || !SameEpoch(_epoch, status?.Epoch)
                || status?.TaskHandle is not { } handle || !SameJob(handle, jobId)
                || status.IdempotencyKey != _item.RequestKey || status.Status is not ("pending" or "running")) return false;
            // 仅结束仍依赖队友的工作。普通任务、已完成锄地后的本地收尾不受队友失败影响。
            if (status.HoeingEvidence is null) return batch.PriorityRecoveryEnabled; // 等待 BGI 发布计划。
            if (status.HoeingEvidence is not { IsValid: true, Sealed: false } evidence) return false;
            if (evidence.Active == 0 && !(evidence.PlannedNativeCount > evidence.Completed))
                return batch.PriorityRecoveryEnabled && evidence.PlannedNativeCount == null && evidence.Completed == 0;
        }
        if (!_cancelSent)
        {
            await io.CancelOwned(jobId, ct);
            _cancelSent = true;
            if (!batch.ExplicitStopRequested) io.Log($"[全队批次] 本次联机已中止，等待原作业退出（作业={jobId}）");
        }
        return true;
    }

    private async Task<bool> SettleOwnedJobAsync(CancellationToken ct)
    {
        if (_item == null || _item.State is BatchItemState.PendingSubmit or BatchItemState.TerminalConfirmed) return true;
        while (!ct.IsCancellationRequested)
        {
            if (OriginalProcessExited()) return true;
            var originalAbsent = false;
            if (ContinueByState && io.ResolveOriginal is not null)
            {
                var retained = await ReadObservationAsync(token => io.ResolveOriginal(_item.RequestKey, token), ct);
                if (retained is not null)
                {
                    if (!SameEpoch(_epoch, retained.Epoch) || retained.IdempotencyKey != _item.RequestKey)
                        return OriginalProcessExited();
                    originalAbsent = retained.Status == "not_found";
                    if (originalAbsent && _item.JobId is null)
                        return true; // The exact retained-key authority confirms no accepted job remains.
                    if (!string.IsNullOrWhiteSpace(retained.TaskHandle))
                    {
                        if (_item.JobId is not null && !SameJob(_item.JobId, retained.TaskHandle)) return false;
                        _item.JobId = retained.TaskHandle;
                        if (retained.Status is "completed" or "failed" or "queueCancelled"
                            && retained.ExecutionExitConfirmed)
                        {
                            ConfirmCleanupTerminal(exactIdentity: true);
                            return true;
                        }
                        if (!await RequestOwnedExitAsync(retained, ct)) return false;
                        await Task.Delay(io.PollInterval, ct);
                        continue;
                    }
                }
            }
            var jobs = await ReadObservationAsync(io.ReadJobs, ct);
            if (jobs?.Epoch is null)
            {
                await Task.Delay(io.PollInterval, ct);
                continue;
            }
            if (!SameEpoch(_epoch, jobs.Epoch)) return OriginalProcessExited();
            if (originalAbsent && _item.JobId is { } diagnostic
                && jobs.Jobs.Any(j => j.JobId is { } observed && SameJob(observed, diagnostic)
                    && j.IdempotencyKey == _item.RequestKey && IsUnacceptedQueueDiagnostic(j))) return true;
            AttachOriginalJob(jobs);
            if (_item.JobId == null) return false; // 查无作业不是未发送；不能释放本批责任。
            var terminal = await io.ReadTerminal(_item.JobId, ct);
            var exactIdentity = terminal?.TaskHandle is { } handle && SameJob(handle, _item.JobId)
                && terminal.IdempotencyKey == _item.RequestKey && SameEpoch(_epoch, terminal.Epoch);
            if (terminal?.Status is "completed" or "failed" or "queueCancelled"
                && (!ContinueByState || terminal.ExecutionExitConfirmed)
                // Passive peer-abort cleanup must prove this exact submission, not
                // just a coincidentally terminal handle after a reconnect.
                && (!ContinueByState || batch.ExplicitStopRequested || exactIdentity))
            {
                ConfirmCleanupTerminal(exactIdentity);
                return true;
            }
            if (jobs!.Jobs.All(j => j.JobId != _item.JobId || j.IdempotencyKey != _item.RequestKey)) return false;
            if (!await RequestOwnedExitAsync(terminal, ct)) return false;
            await Task.Delay(io.PollInterval, ct);
        }
        return false;
    }

    private void ConfirmCleanupTerminal(bool exactIdentity)
    {
        _item!.State = BatchItemState.TerminalConfirmed;
        if (ContinueByState && exactIdentity && io.Acknowledge is not null && _epoch is { } epoch)
            _pendingAcknowledgements[_item.RequestKey] = (_item.JobId!, epoch);
    }

    private async Task<bool> ConfirmCleanupAcknowledgementsAsync(CancellationToken ct)
    {
        if (_pendingAcknowledgements.Count == 0 || io.Acknowledge is null) return true;
        try
        {
            // Retire a retained result only after saving the exact terminal fact.
            SaveProgress();
            await RetryAcknowledgementsAsync(ct);
        }
        catch (Exception ex) { io.Log("[全队批次] 原任务终态确认待补：" + ex.Message); }
        return _pendingAcknowledgements.Count == 0;
    }

    private bool OriginalProcessExited() => _epoch is not null && io.OriginalProcessAlive?.Invoke(_epoch) == false;

    private async Task CleanupAsync(CancellationToken ct = default)
    {
        if (batch.LocalExecutionReleased)
        {
            batch.CleanupConfirmed = true;
            return; // This loop no longer owns BGI; delayed team failures cannot reclaim a successor.
        }
        if (_physicalCleanupConfirmed)
        {
            // The ticket was already released; retry only the original result ACK.
            using var ackBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ackBudget.CancelAfter(io.CleanupTimeout);
            batch.CleanupConfirmed = await ConfirmCleanupAcknowledgementsAsync(ackBudget.Token);
            return;
        }
        // A peer abort is not a local Stop: keep completion actions with their own
        // worker, but continue to observe a submitted job until its exact exit is
        // confirmed. SettleOwnedJobAsync already forbids cancelling it in this case.
        if (ContinueByState && !batch.ExplicitStopRequested && !OriginalProcessExited()
            && batch.LocalCompletionReady)
        {
            io.Status("reconciling", "原任务或完成动作仍待确认，保留请求与恢复现场，不自动取消");
            return;
        }
        _stageCancellation?.Cancel();
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cleanup.CancelAfter(io.CleanupTimeout);
        try { await ExchangeAsync(cleanup.Token); }
        catch (Exception ex) { io.Log("[全队批次] 中止上报未确认: " + ex.Message); }
        var stagesDone = true;
        foreach (var task in new[] { _prepare, _takeover, batch.LocalFinalizationTask }.Where(t => t != null))
        {
            try { await task!.WaitAsync(cleanup.Token); }
            catch (Exception ex)
            {
                if (!task!.IsCompleted) stagesDone = false;
                io.Log("[全队批次] 本机准备/接管退出: " + ex.Message);
            }
        }
        // A cancelled takeover may publish its allocated identity just before it exits.
        _epoch ??= batch.ExecutionEpoch;
        var jobDone = false;
        try { jobDone = await SettleOwnedJobAsync(cleanup.Token); }
        catch (Exception ex) { io.Log("[全队批次] 本批作业退出未确认: " + ex.Message); }
        var ticketDone = string.IsNullOrEmpty(batch.TakeoverTicket) && !batch.TakenOver;
        if (stagesDone && jobDone && !string.IsNullOrEmpty(batch.TakeoverTicket) && _epoch != null)
        {
            try
            {
                ticketDone = OriginalProcessExited()
                    ? io.AbandonExitedOwnership is not null
                        && await io.AbandonExitedOwnership(batch.TakeoverTicket, _epoch, cleanup.Token)
                    : await io.ReleaseTicket(batch.TakeoverTicket, _epoch, cleanup.Token);
            }
            catch (Exception ex) { io.Log("[全队批次] 本批票据释放未确认: " + ex.Message); }
        }
        _physicalCleanupConfirmed = stagesDone && jobDone && ticketDone;
        batch.CleanupConfirmed = _physicalCleanupConfirmed && await ConfirmCleanupAcknowledgementsAsync(cleanup.Token);
        io.Status(batch.CleanupConfirmed ? "aborted" : "cleanupPending",
            batch.CleanupConfirmed ? "本批已中止并清理" : "本批清理尚未确认，保留执行责任");
        // cleaned ACK 由外层在策略及整个调用栈收口后发送，本循环不抢先宣称已清理。
    }

    private async Task RetryAcknowledgementsAsync(CancellationToken ct)
    {
        if (!ContinueByState || io.Acknowledge is null) return;
        foreach (var pending in _pendingAcknowledgements.ToArray())
        {
            if (io.OriginalProcessAlive?.Invoke(pending.Value.Epoch) == false)
            {
                // There is no retained in-memory result to release after this exact process died.
                // Its terminal remains in our saved progress; never send its ACK to a replacement.
                _pendingAcknowledgements.Remove(pending.Key);
                continue;
            }
            using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
            call.CancelAfter(io.AuthorityRpcTimeout);
            try
            {
                if (await io.Acknowledge(pending.Key, pending.Value.JobId, pending.Value.Epoch, call.Token))
                    _pendingAcknowledgements.Remove(pending.Key);
            }
            catch (Exception ex) when (!batch.IsCancellationRequested
                && ex is IOException or TimeoutException or OperationCanceledException)
            { io.Log("[全队批次] 原任务终态已保留，结果确认稍后补报：" + ex.Message); }
        }
    }

    private static string LimitReason(string reason) => reason.Length <= 512 ? reason : reason[..512];
}
