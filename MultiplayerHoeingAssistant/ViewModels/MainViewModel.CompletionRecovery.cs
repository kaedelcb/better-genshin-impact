using System.IO;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    internal static async Task<bool> EnsureCompletionExecutorAsync(OnlineHoeingBatch batch, CommandExecutor executor,
        Func<BgiExternalClient?> externalClient, Func<CancellationToken, Task<string?>> ensureExecutionReady,
        Func<string?> completionRequestKey, bool nativeResume, Action requireAuthority, CancellationToken token,
        Func<BgiEpoch, BgiEpoch, CancellationToken, Task<bool>>? managedRecovery = null)
    {
        var epoch = batch.ExecutionEpoch ?? throw new IOException("原完成动作进程身份缺失");
        var ticket = batch.TakeoverTicket;
        var policy = batch.Policy ?? throw new IOException("原完成策略缺失");
        async Task<bool> ContinueOriginalManagedPlan(BgiEpoch retired, BgiEpoch successor)
        {
            if (managedRecovery is null || CommandExecutor.ProbeOriginalBgiProcess(retired) != false) return false;
            if (!batch.PolicyTicketReleased)
            {
                if (batch.TakeoverTicket is not { } held || executor.TakeoverTicketSnapshot != held) return false;
                var release = await executor.ExecuteResumeAsync(cancel: true, expectedTicket: held, cancellationToken: token)
                    .ConfigureAwait(false);
                if (release.Status != "success") return false;
                batch.PolicyTicketReleased = true;
                batch.PersistRecovery?.Invoke();
            }
            requireAuthority();
            if (!await managedRecovery(retired, successor, token).ConfigureAwait(false)) return false;
            batch.ManagedCompletionRecoveryEpoch = successor;
            batch.PersistRecovery?.Invoke();
            return true;
        }
        BgiExternalClient External()
        {
            requireAuthority();
            return externalClient() is { State: BgiExternalLinkState.Ready } client
                && CoordinatedBatchLoop.SameEpoch(client.ServerEpoch, epoch) ? client
                : throw new IOException("等待同一恢复进程的有效通道");
        }
        requireAuthority();
        if (!batch.PriorityRecoveryEnabled) return true;
        var previous = batch.ExecutionEpoch ?? epoch;
        if (CommandExecutor.ProbeOriginalBgiProcess(previous) != false)
        {
            if (externalClient() is not { State: BgiExternalLinkState.Ready } live
                || !CoordinatedBatchLoop.SameEpoch(live.ServerEpoch, previous)) return false;
            epoch = previous;
            if (batch.ProcessRecoveryPreviousEpoch is null)
            {
                // A restored assistant can also have lost the event before BGI received it.
                // Recheck the original fence before letting a new completion send proceed.
                if (batch.PolicyTerminalResult is null && !batch.LocalExecutionReleased)
                    await live.EnsureCoordinatedRecoveryStopAsync(batch, token).ConfigureAwait(false);
                // A BGI can have been replaced during the hoeing itself. Its present
                // takeover receipt is not the interrupted task's original snapshot.
                if (policy.Policy == TaskConflictPolicy.Resume && !batch.PolicyStartAttempted
                    && batch.PolicyExecution is null && batch.SuspendReceiptEpoch is { } retired
                    && !CoordinatedBatchLoop.SameEpoch(retired, previous))
                {
                    if (nativeResume)
                    {
                        batch.NativeResumeRetryPending = true;
                        batch.PersistRecovery?.Invoke();
                    }
                    else if (managedRecovery is not null && !CoordinatedBatchLoop.SameEpoch(batch.ManagedCompletionRecoveryEpoch, previous))
                        return await ContinueOriginalManagedPlan(batch.ManagedCompletionRecoveryEpoch ?? retired, previous).ConfigureAwait(false);
                }
                return true;
            }
        }
        else
        {
            batch.ObserveRecoveryStopSignal();
            token.ThrowIfCancellationRequested();
            if (executor.TakeoverTicketSnapshot is { } held && held != batch.TakeoverTicket) return false;
            if (!await executor.AbandonExitedCoordinatedOwnershipAsync(batch.TakeoverTicket, previous, token).ConfigureAwait(false))
                return false;
            batch.PolicyTicketReleased = true;
            if (batch.PolicyTerminalResult is { Status: "completed" or "queueCancelled", ExecutionExitConfirmed: true }
                || batch.PolicyTerminalResult is { Cancelled: true, ExecutionExitConfirmed: true }
                || batch.PolicyTerminalResult is { Status: "failed", ExecutionExitConfirmed: true } failed
                    && OnlineHoeingBatch.IsPermanentCompletionFailure(failed.ErrorCode)
                || batch.PolicyRejectedBeforeStart && batch.PolicyExecution is null && !batch.PolicySendUnknown
                || policy.Policy == TaskConflictPolicy.Stop
                || policy.Policy == TaskConflictPolicy.Resume && batch.ManagedRunId is null && batch.OriginalResumeWasIdle)
            {
                // Only the vanished process's retained-result obligation is discharged here.
                // An already observed completion stays completed; no new BGI is required for it.
                batch.PolicyResultAcknowledged = true;
                return true;
            }
            if (policy.Policy == TaskConflictPolicy.Resume && !nativeResume && managedRecovery is null)
                throw new IOException("原计划恢复进程已退出，保留原Runner消费责任等待同计划接续");
            var ready = await ensureExecutionReady(token).ConfigureAwait(false);
            if (ready is not null) throw new IOException(ready);
            var replacementClient = externalClient() is { State: BgiExternalLinkState.Ready } connected ? connected : null;
            var replacement = replacementClient?.ServerEpoch;
            if (replacement is null || CoordinatedBatchLoop.SameEpoch(previous, replacement)) return false;
            var stop = await replacementClient!.EnsureCoordinatedRecoveryStopAsync(batch, token).ConfigureAwait(false);
            requireAuthority();
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(externalClient(), replacementClient)
                || !CoordinatedBatchLoop.SameEpoch(replacementClient.ServerEpoch, replacement)) return false;
            if (!batch.BeginCompletionProcessRecovery(previous, replacement, completionRequestKey(), nativeResume,
                    CommandExecutor.ProbeOriginalBgiProcess, managedResume: managedRecovery is not null && !nativeResume,
                    replacementStopVersion: stop)) return false;
            epoch = replacement;
            ticket = null;
            batch.PersistRecovery?.Invoke();
        }
        var current = External();
        await current.EnsureCoordinatedRecoveryStopAsync(batch, token).ConfigureAwait(false);
        var idle = await executor.CaptureExecutionBoundarySnapshotAsync().WaitAsync(token).ConfigureAwait(false);
        if (!idle.Known || idle.SlotOccupied || idle.Active is not null
            || idle.ProcessId != epoch.ProcessId || idle.StartTicksUtc != epoch.StartTicksUtc) return false;
        if (executor.TakeoverTicketSnapshot is { } reservation && reservation != batch.TakeoverTicket) return false;
        if (!batch.CompletionRecoveryReservationAcquired)
        {
            var acquired = await executor.ExecuteSuspendAsync("原完成动作进程退出后接续", idle,
                retainUntilAcknowledged: true, expectedStopVersion: batch.StateContinuationStopVersion,
                recoveryStopSignal: batch.RecoveryStopSignal?.Name).ConfigureAwait(false);
            ticket = batch.TakeoverTicket = executor.TakeoverTicketSnapshot;
            if (ticket is not null) batch.PolicyTicketReleased = false;
            batch.PersistRecovery?.Invoke();
            if (acquired.ErrorCode is "manual_stop_fence" or "manual_stop_version_conflict")
                throw new BgiStateContinuationStoppedException("接续前已被明确停止");
            // A cooldown is not a new stop. The next iteration rechecks the same fence.
            if (acquired.Status != "success") return false;
            batch.CompletionRecoveryReservationAcquired = true;
            batch.PersistRecovery?.Invoke();
        }
        if (!nativeResume)
        {
            await executor.ReconcileCompletionTicketAsync(batch, token).ConfigureAwait(false);
            if (!batch.PolicyTicketReleased)
            {
                var released = await executor.ExecuteResumeAsync(cancel: true, expectedTicket: batch.TakeoverTicket,
                    cancellationToken: token).ConfigureAwait(false);
                if (released.Status != "success")
                {
                    await executor.ReconcileCompletionTicketAsync(batch, token).ConfigureAwait(false);
                    if (!batch.PolicyTicketReleased) return false;
                }
                batch.PolicyTicketReleased = true;
            }
        }
        batch.ObserveRecoveryStopSignal();
        token.ThrowIfCancellationRequested();
        if (policy.Policy == TaskConflictPolicy.Resume && !nativeResume)
        {
            if (managedRecovery is null || batch.ProcessRecoveryPreviousEpoch is not { } retired
                || !await ContinueOriginalManagedPlan(batch.ManagedCompletionRecoveryEpoch ?? batch.SuspendReceiptEpoch ?? retired, epoch).ConfigureAwait(false)) return false;
        }
        batch.CompleteProcessRecovery();
        batch.PersistRecovery?.Invoke();
        return true;

    }
}
