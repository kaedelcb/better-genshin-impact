using System.IO;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private CancellationTokenSource? _pendingCoordinatedBegin;
    private string? _pendingCoordinatedBeginRequestId;
    private string[]? _pendingCoordinatedBeginTargets;
    // The executor can receive its own accepted Begin event after the button's receipt.
    // Preserve that same local user time; never use the time of a network retry.
    private (string RequestId, long Timestamp)? _lastCoordinatedBeginIntent;

    private void CancelBeginForReset(string? uid)
    {
        lock (_batchGate)
        {
            if (uid == null || _pendingCoordinatedBeginTargets?.Contains(uid, StringComparer.Ordinal) == true)
                CancelPendingCoordinatedBegin();
        }
    }
    // The switch can finish waiting before a lost Begin reply is reconciled. Keep its scope on that request.
    private CancellationTokenSource? _beginCancelledByBgiRoomSwitch;
    internal Func<CoordinatedBatchSnapshot, Task>? BeforeCoordinatedBeginReplyForTest;

    private void CancelPendingCoordinatedBegin()
    {
        lock (_batchGate)
        {
            _pendingCoordinatedBegin?.Cancel();
            if (_pendingCoordinatedBeginRequestId is { } requestId
                && _activeBatch?.Start?.RequestId == requestId) _activeBatch.Cancel();
        }
    }

    // Keep the original button request alive. This is the same invocation and request ID,
    // not a second batch or a background command queue.
    private async Task<CoordinatedBatchSnapshot> BeginCoordinatedWithContinuationAsync(string requestId,
        IReadOnlyList<string> targets, bool useCompletionActions, string quickCommandKey = "",
        IReadOnlyDictionary<string, CoordinatedCompletionAction>? confirmedCompletionActions = null)
    {
        // Keep each resend bound to the exact actions rendered in the original confirmation.
        // Never replace this map with a fresh member/status read on retry.
        var confirmed = useCompletionActions
            ? confirmedCompletionActions?.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            : null;
        var context = CurrentControlContext();
        var originalClient = _signalRClient;
        var originalServer = _config!.ServerUrl;
        var originalRoom = RoomCode;
        var originalPassword = _config.ControlRoomPassword;
        var originalUid = _config.PlayerUid;
        var originalName = _config.PlayerName;
        var originalTeam = _config.TeamUids.ToList();
        var originalProxy = _config.BypassSystemProxy;
        CancellationTokenSource pending;
        lock (_batchGate)
        {
            if (_bgiRoomSwitchPreempting)
                throw new InvalidOperationException("BGI 正在切换房间，未在旧房间开始新批次");
            // 后确认的人工开始接管重试。旧请求仍按自己的 requestId 核对并撤销迟到的受理，
            // ReleasePending 的引用检查保证旧请求不会清掉新请求。
            if (_pendingCoordinatedBegin is not null) CancelPendingCoordinatedBegin();
            pending = _pendingCoordinatedBegin = new();
            _pendingCoordinatedBeginRequestId = requestId;
            _lastCoordinatedBeginIntent = (requestId, System.Diagnostics.Stopwatch.GetTimestamp());
            _pendingCoordinatedBeginTargets = targets.ToArray();
        }
        string? lastMessage = null;
        SignalRClient Client() => _signalRClient is { IsControlRoomReady: true } client
            ? client : throw new IOException("控制连接尚未恢复");
        async Task<T> ViaCurrentClient<T>(Func<SignalRClient, Task<T>> action)
        {
            var client = Client();
            try { return await action(client).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not GatewayErrorException
                && (!client.IsConnected || client.IsRetired || !ReferenceEquals(client, _signalRClient)))
            { throw new IOException("发送期间控制连接已断开，保留原请求", ex); }
        }
        async Task<T> InOriginalRoom<T>(Func<SignalRClient, Task<T>> action, CancellationToken token)
        {
            if (context == CurrentControlContext()) return await ViaCurrentClient(action).ConfigureAwait(false);
            if (originalClient is { IsControlRoomReady: true, IsRetired: false }
                && originalClient.ControlContext == context)
            {
                try { return await action(originalClient).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not GatewayErrorException
                    && (!originalClient.IsConnected || originalClient.IsRetired))
                { throw new IOException("原房间撤销连接暂不可用", ex); }
            }
            // A room switch may have retired the UI connection. Reuse the existing remote
            // protocol solely to query/cancel the original request, without replacing a member.
            await using var cleanup = new SignalRClient();
            try
            {
                await cleanup.ConnectAsync(originalServer, originalRoom, originalPassword, originalUid,
                    originalName, originalTeam, isRemote: true, clientInstanceId: "cancel_" + requestId,
                    bypassSystemProxy: originalProxy, cancellationToken: token).ConfigureAwait(false);
                return await action(cleanup).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not GatewayErrorException)
            { throw new IOException("原房间请求撤销暂未确认", ex); }
        }
        void RequireContext()
        {
            if (_disposing || IsStandaloneMode || context != CurrentControlContext())
                throw new ControlContextRevokedException("原开始请求的房间已改变，未向新房间重发", pending.Token);
        }
        async Task<CoordinatedBatchSnapshot> Begin(CancellationToken token)
        {
            // 在重置刷新、授权或本机重建期间保留这次点击，按同一请求接续。
            await _resetRequestGate.WaitAsync(token).ConfigureAwait(false);
            _resetRequestGate.Release();
            await _localResetGate.WaitAsync(token).ConfigureAwait(false);
            _localResetGate.Release();
            Task<CoordinatedBatchSnapshot> submission;
            lock (_batchGate)
            {
                // A switch or stop that won admission also fences a retry just about to send.
                pending.Token.ThrowIfCancellationRequested();
                RequireContext();
                submission = ViaCurrentClient(client => client.BeginCoordinatedBatchAsync(requestId, targets,
                    DateTimeOffset.UtcNow.AddMinutes(2), token, useCompletionActions, quickCommandKey, confirmed));
            }
            var accepted = await submission.ConfigureAwait(false);
            if (BeforeCoordinatedBeginReplyForTest is { } pause) await pause(accepted).ConfigureAwait(false);
            return accepted;
        }
        // Commit a successful receipt under the same lock as cancellation. The first one owns the result.
        bool ReleasePending(bool accepting)
        {
            lock (_batchGate)
            {
                if (!ReferenceEquals(_pendingCoordinatedBegin, pending) || accepting && pending.IsCancellationRequested)
                    return false;
                _pendingCoordinatedBegin = null;
                _pendingCoordinatedBeginRequestId = null;
                _pendingCoordinatedBeginTargets = null;
                _beginCancelledByBgiRoomSwitch = null;
                return true;
            }
        }
        try
        {
            CancelRoomOrchestrationPending("新的手动联机开始请求", revokeOnline: false);
            return await ContinueCoordinatedBeginAsync(requestId, Begin,
                ct => InOriginalRoom(client => client.GetCurrentCoordinatedBatchAsync(ct), ct),
                async (accepted, ct) =>
                {
                    OnlineHoeingBatch? localBatch;
                    bool cancelledBySwitch;
                    lock (_batchGate)
                    {
                        localBatch = _activeBatch is { } batch && batch.BatchId == accepted.BatchId
                            && batch.Generation == accepted.Generation && batch.ControlContext == context ? batch : null;
                        cancelledBySwitch = ReferenceEquals(_beginCancelledByBgiRoomSwitch, pending);
                    }
                    localBatch?.Cancel();
                    // CancelBegin also revokes peers' bound completion jobs, even after the joint work has ended.
                    if (cancelledBySwitch) return;
                    await InOriginalRoom(client => client.CancelCoordinatedBeginAsync(requestId,
                        accepted.BatchId, accepted.Generation, ct), ct);
                }, RequireContext,
                message => { if (lastMessage != message) { lastMessage = message; AddLog($"[联机开始] {message}（开始请求={requestId}）"); } }, pending.Token,
                tryComplete: () => ReleasePending(accepting: true));
        }
        finally
        {
            ReleasePending(accepting: false);
            pending.Dispose();
        }
    }

    internal static async Task<CoordinatedBatchSnapshot> ContinueCoordinatedBeginAsync(string requestId,
        Func<CancellationToken, Task<CoordinatedBatchSnapshot>> begin,
        Func<CancellationToken, Task<CoordinatedBatchSnapshot?>> query,
        Func<CoordinatedBatchSnapshot, CancellationToken, Task> cancelAccepted,
        Action requireContext, Action<string> waiting, CancellationToken ct,
        Func<CancellationToken, Task>? delay = null, Func<bool>? tryComplete = null)
    {
        var attempted = false;
        var resolve = false;
        var revoked = false;
        bool StopRequested()
        {
            if (ct.IsCancellationRequested || revoked) return true;
            try { requireContext(); }
            catch (ControlContextRevokedException) { revoked = true; }
            return revoked;
        }
        delay ??= token => Task.Delay(1000, token);
        while (true)
        {
            if (StopRequested() && !attempted) throw new OperationCanceledException(ct);
            // Submission permission can end, but the original request's query/cancel
            // responsibility remains until its late acceptance or absence is known.
            using var call = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var cancellationResolved = false;
            try
            {
                CoordinatedBatchSnapshot? accepted = null;
                if (resolve || StopRequested())
                {
                    var current = await query(call.Token).WaitAsync(call.Token).ConfigureAwait(false);
                    if (current?.RequestId == requestId) accepted = current;
                    else if (StopRequested())
                    {
                        cancellationResolved = true;
                        throw new OperationCanceledException(ct);
                    }
                }
                if (accepted is null)
                {
                    if (StopRequested()) { resolve = attempted; continue; }
                    attempted = true;
                    accepted = await begin(call.Token).WaitAsync(call.Token).ConfigureAwait(false);
                    if (accepted.RequestId != requestId)
                        throw new InvalidOperationException("开始回执不属于原请求，未认领其他批次");
                }
                if (StopRequested() || tryComplete?.Invoke() == false)
                {
                    using var cancelCall = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await cancelAccepted(accepted, cancelCall.Token).WaitAsync(cancelCall.Token).ConfigureAwait(false);
                    cancellationResolved = true;
                    throw new OperationCanceledException(ct);
                }
                return accepted;
            }
            catch (OperationCanceledException) when (cancellationResolved) { throw; }
            catch (Exception ex) when (IsRetryableBeginFailure(ex))
            {
                resolve = attempted;
                waiting(StopRequested() ? "正在核对原房间开始请求的受理结果"
                    : "开始请求已保留，连接或成员就绪后继续：" + HoeingLogText.BeginError(ex));
            }
            try { await delay(StopRequested() ? CancellationToken.None : ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    private static bool IsRetryableBeginFailure(Exception error) => error is IOException or TimeoutException
        or OperationCanceledException or System.Net.Http.HttpRequestException
        || error is GatewayErrorException gateway && (gateway.Code is "previous_batch_active"
            or "request_expired" or "service_unavailable" or "internal_error"
            || gateway.Code.StartsWith("batch_participant_unavailable_or_ambiguous:", StringComparison.Ordinal));
}
