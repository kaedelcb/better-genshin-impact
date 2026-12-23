using System.Windows;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private async Task<ControlRoomPlayer?> ReadHolderSelfAsync(HolderConnection connection, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var snapshot = await connection.Client.ReadRoomSnapshotAsync(timeout.Token);
        if (snapshot is not { Full: true, Players: { } players } || connection != CurrentHolderConnection()) return null;
        var self = players.Where(p => p.Online && p.PlayerUid == connection.Room.Uid).ToArray();
        return self.Length == 1 && self[0].ClientInstanceId == connection.Room.Instance ? self[0] : null;
    }

    private async Task HandleManagedHolderAsync(HolderConnection connection, HolderWork work, bool hoeing, CancellationToken ct)
    {
        var instruction = work.Instruction;
        if (work.Reported) return;
        using var effect = TryEnterAssistantRoomEffect();
        if (effect is null || !TryEnterConfigTransferOperation("holder", out var transfer)) return;
        using var operation = transfer;
        // 断线前未确认的 ready 不能直接补报。重新看本次连接的成员和正式报名，不再据旧结果开放报名。
        var retryReady = !hoeing && !IsPotRoom && work.Result == "ready";
        if (work.Result is null || retryReady)
        {
            var self = await ReadHolderSelfAsync(connection, ct);
            if (self is null) { HolderNotice("本机房间成员或执行实例尚未确认，暂不操作。"); return; }
            if (!HolderWorkCurrent(work)) work.Result = "stale";
            else if (retryReady)
            {
                if (!ManagedHolderRegistered(connection.Room, self, hoeing)) { work.Result = null; return; }
            }
            else if (instruction.Operation == "start") await RegisterManagedHolderAsync(connection, work, hoeing, self, ct);
            else await StopManagedHolderAsync(connection, work, ct);
        }
        if (work.Result is not { } result || ct.IsCancellationRequested) return;
        var exit = result == "stopped" && instruction.Mode is "assistant" or "session";
        if (exit && !HolderExitReady(work)) { work.Result = "stale"; return; }
        var accepted = await ReportHolderAsync(connection, instruction, result, ct);
        if (accepted is null) return;
        if (!accepted.Value)
        {
            // 控制房上线可能先于团购登记，不能用一次暂未确认把仍在交付的同一请求改报为失效。
            if (!hoeing && !IsPotRoom && result == "ready")
            {
                work.Result = null;
                HolderNotice("正在核对当前小号的团购报名，确认后再回报就绪。");
                return;
            }
            // 只有服务端明确拒绝原意图才撤回本机为它创建的登记，不干预人工上线或团购报名。
            work.Result = "stale";
            if (work.Registration is { } generation) await WithdrawHolderRegistrationAsync(connection, generation, ct);
            return;
        }
        work.Reported = true;
        if (!exit) return;
        // 收到当前请求的确认后，宿主自定义动作才会获准接手。本助手不执行任何宿主动作。
        if (connection == CurrentHolderConnection() && HolderExitReady(work)) Application.Current.Shutdown();
        else HolderNotice("本机状态在下线回执期间已变化，助手保留运行。");
    }

    private async Task<bool?> ReportHolderAsync(HolderConnection connection, HolderInstruction instruction, string result, CancellationToken ct)
    {
        var response = await HolderExchangeAsync(connection, new(connection.Room.Code, "report", RequestId: instruction.Id,
            Result: result, Managed: true), ct);
        if (response is { SupportsManagement: true }) return response.Accepted;
        HolderNotice("房间尚未确认本次小号回执，等待重新同步。");
        return null;
    }

    private async Task RegisterManagedHolderAsync(HolderConnection connection, HolderWork work, bool hoeing,
        ControlRoomPlayer self, CancellationToken ct)
    {
        var instruction = work.Instruction;
        if (IsPotRoom)
        {
            // 罐子小号由服务器按需分配，不能代它登记主号上线或调用团购报名。
            if (_potSettings?.HolderUids.Contains(connection.Room.Uid) == true
                && await RecheckHolderAsync(connection, work, ct, hoeing)) work.Result = "ready";
            return;
        }
        if (ManagedHolderRegistered(connection.Room, self, hoeing))
        {
            work.Result = "ready";
            return;
        }
        if (hoeing && !instruction.AutoReady) return; // 仅进房，等待本机真实上线，不能把连通当成就绪。
        if (HolderLocalBusy()) return;
        if (_intentLifecycle.ArmedOnlineGeneration is { } armed)
        {
            // 明确启动可能晚于小号自动待命。单独撤回过的成员需要本次人工授权，不能一直重报自动请求。
            if (hoeing || instruction.Automatic || _purchaseState is not { RegistrationPending: true } pending
                || pending.AutomaticHolderGeneration != armed || !await RecheckHolderAsync(connection, work, ct, hoeing)
                || !await _purchaseGate.WaitAsync(0, ct)) return;
            try
            {
                lock (_purchaseOnlineGate)
                {
                    if (connection != CurrentHolderConnection() || !HolderWorkCurrent(work) || pending != _purchaseState
                        || pending.Identity != PurchaseIdentity() || _intentLifecycle.ArmedOnlineGeneration != armed
                        || CurrentPurchaseGroup == null || CurrentPurchaseSettings?.HolderUids.Contains(connection.Room.Uid) != true
                        || !ConfirmManualHolderStart(pending, instruction, armed)) return;
                    SavePurchaseState(pending);
                    work.PurchaseChecked = true;
                }
            }
            finally { _purchaseGate.Release(); }
            await PollArtifactsPurchaseRoomAsync(connection.Client);
            return;
        }
        if (_intentLifecycle.IsOnlineReady || !await RecheckHolderAsync(connection, work, ct, hoeing)
            || HolderLocalBusy() || _intentLifecycle.IsOnlineReady) return;
        if (!hoeing)
        {
            // 团购走已有小号自动报名。仅新的、已复核的启动请求可重新开放上次撤回后的报名机会。
            if (!work.PurchaseChecked && CurrentPurchaseGroup is not null
                && CurrentPurchaseSettings?.HolderUids.Contains(connection.Room.Uid) == true
                && await _purchaseGate.WaitAsync(0, ct))
            {
                try
                {
                    lock (_purchaseOnlineGate)
                    {
                        if (GetPurchaseState(true) is { OnlineGeneration: 0, Round: null, Ticket: null, Completion: null,
                            ResetRecovery: null, RearmAfterReset: false, SendGateClosed: false } state
                            && connection == CurrentHolderConnection() && HolderWorkCurrent(work) && !_intentLifecycle.IsOnlineReady)
                        {
                            if (state.Revoked && instruction.Automatic)
                            {
                                HolderNotice("本机已撤回团购，自动启动请求不能恢复已停止的报名。");
                                work.Result = "stale";
                                return;
                            }
                            state.OnlineGeneration = null;
                        }
                        work.PurchaseChecked = true;
                    }
                }
                finally { _purchaseGate.Release(); }
            }
            await PollArtifactsPurchaseRoomAsync(connection.Client);
            return;
        }
        if (!connection.Client.SupportsCoordinatedStart)
        {
            HolderNotice("目标房间不支持联机锄地登记，未启动。");
            work.Result = "failed";
            return;
        }
        var generation = _intentLifecycle.RaiseLocalIntent("command", null, null, onlyIfIdle: true);
        if (generation <= 0) return;
        try
        {
            // 与切房上线一样，按原连接和代次取得服务端登记回执，丢包时由原入口查收据。
            if (!await connection.Client.ReportRoomChainOnlineAsync(generation, ct))
            {
                _intentLifecycle.RevokeArmedIntent(generation, "小号本轮上线未获受理");
                HolderNotice("房间未受理小号上线登记。");
                work.Result = "failed";
                return;
            }
            if (connection != CurrentHolderConnection() || !HolderWorkCurrent(work)
                || _intentLifecycle.ArmedOnlineGeneration != generation && _intentLifecycle.State != OnlineIntentState.Executing)
            {
                work.Result = "stale";
                await WithdrawHolderRegistrationAsync(connection, generation, ct);
                return;
            }
            work.Registration = generation;
            _intentLifecycle.NoteReportDelivered(generation);
            ObserveOnlineTask(ReportStatusAsync(), "小号登记状态上报");
            work.Result = "ready";
            HolderNotice($"房间 {connection.Room.Code} 已确认本机上线登记。");
        }
        catch
        {
            await WithdrawHolderRegistrationAsync(connection, generation, ct);
            throw;
        }
    }

    internal static bool ConfirmManualHolderStart(ArtifactsPurchaseLocalState state, HolderInstruction instruction, int generation)
    {
        if (instruction is not { Operation: "start", Automatic: false } || generation <= 0
            || state is not { RegistrationPending: true, Revoked: false, Round: null, Completion: null, Ticket: null,
                ResetRecovery: null, SendGateClosed: false } || state.Lifetime.IsCancellationRequested
            || state.OnlineGeneration != generation || state.LastGeneration != generation
            || state.AutomaticHolderGeneration != generation) return false;
        state.AutomaticHolderGeneration = null;
        return true;
    }

    private bool ManagedHolderRegistered(HolderRoom room, ControlRoomPlayer self, bool hoeing) => self.OnlineReady
        && _intentLifecycle.ArmedOnlineGeneration is { } armed && _intentLifecycle.IsReportConfirmed(armed)
        && (hoeing || _isArtifactsPurchaseRoom && CurrentPurchaseGroup is not null
            && CurrentPurchaseSettings?.HolderUids.Contains(room.Uid) == true
            && PurchaseHolderRegistered(_purchaseState, PurchaseIdentity(), _purchaseView, room.Uid, armed));

    internal static bool PurchaseHolderRegistered(ArtifactsPurchaseLocalState? state, string? identity,
        PurchaseRoomView? view, string uid, int generation)
    {
        if (generation <= 0 || identity == null || state is not { Revoked: false, ResetRecovery: null, Completion: null }
            || state.Identity != identity || state.OnlineGeneration != generation || state.LastGeneration != generation
            || view?.Members.FirstOrDefault(m => m.Uid == uid) is not { Role: "holder" } member) return false;
        // 结批视图保留上批结果，重新待命看本次正式登记。旧端无登记字段时仅采信明确的待命状态。
        if (view.Ended) return !state.RegistrationPending;
        // 尚无实际团购轮次时 Recovering 表示待恢复当前登记/回执，不能被小号启动器当成待命就绪。
        if (string.Equals(member.State, "recovering", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(view.RoundFor(uid))) return false;
        return member.Registered is { } registered ? registered && !state.RegistrationPending : member.State == "waiting";
    }

    private async Task WithdrawHolderRegistrationAsync(HolderConnection connection, int generation, CancellationToken ct)
    {
        if (!_intentLifecycle.RevokeArmedIntent(generation, "小号本轮登记已撤回") || connection != CurrentHolderConnection()) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try { await connection.Client.WithdrawRoomChainOnlineAsync(connection.Identity, generation, timeout.Token); }
        catch (Exception) { HolderNotice("原连接的本轮登记撤回未获确认，等待房间核对。"); }
    }
}
