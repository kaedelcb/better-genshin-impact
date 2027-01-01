using System.IO;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private readonly SemaphoreSlim _chuanSanGate = new(1, 1);
    private ChuanSanReply? _chuanSanState;
    private string? _chuanSanIdentity;
    private ChuanSanLoginReport? _chuanSanLogin;
    private PotRoundWork? _chuanSanWork;
    private string? _chuanSanError;
    private ChuanSanRequest? _chuanSanStart;
    private sealed record ChuanSanObservedView(string Identity, string Connection, string? BatchId, bool Active, string Summary, string? Revision);
    private volatile ChuanSanObservedView? _chuanSanObserved;
    private string ChuanSanIdentity => "chuansan:" + PotIdentity;
    public string ChuanSanSummary => _chuanSanIdentity == ChuanSanIdentity ? _chuanSanState?.Summary ?? "等待房间同步" : "等待房间同步";
    public bool ChuanSanRunning => _chuanSanIdentity == ChuanSanIdentity && _chuanSanState?.Active == true;
    public RelayCommand QuickChuanSanCommand => new(_ => ObserveOnlineTask(StartChuanSanAsync(), "一键传三"));

    private async Task StartChuanSanAsync()
    {
        if (!CanOperateDisplayedRoom || !IsChuanSanRoom || _signalRClient is not { IsControlRoomReady: true, SupportsChuanSan: true } client
            || _config is not { ActiveRoomProfile: { } profile } config)
        { AddLog("[传三] 请先连接支持传三的协调服务器"); return; }
        var context = CurrentControlContext();
        var stopVersion = Volatile.Read(ref _potStopVersion);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var info = await ReadChuanSanStartSettingsAsync(config, profile, budget.Token);
        if (context != CurrentControlContext() || client != _signalRClient || info.ChuanSanSettings is not { } settings) return;
        var names = settings.MainUids.Select(id => info.GameNicknames?.GetValueOrDefault(id)
            ?? info.Members?.FirstOrDefault(m => m.Uid == id)?.Name ?? id);
        var message = $"{string.Join("、", names)}\n固定 {settings.PartySize} 人，传奇（4人），每组 {settings.HoldersPerGroup} 个小号。\n"
            + $"小号世界目标 {settings.HolderWorlds}，不足一组直接结束。"
            + (settings.MainWorlds ? "先打主号世界。" : "不打主号世界。")
            + (settings.HoldersFollow ? "小号跟跑。" : "小号原地待机。");
        if (!ShowStopStartConfirmDialogCore("确认一键传三", message, showCloseBgi: false, showBroadcastAll: false, fitMessage: true).confirmed) return;
        if (context != CurrentControlContext() || client != _signalRClient || !IsChuanSanRoom || !CanOperateDisplayedRoom
            || stopVersion != Volatile.Read(ref _potStopVersion)) return;
        var previous = _chuanSanIdentity == ChuanSanIdentity ? _chuanSanState?.BatchId : null;
        _chuanSanStart = CreateChuanSanStart(RoomCode, Guid.NewGuid().ToString("N"), previous, info.ChuanSanRevision);
        await PollChuanSanAsync(client);
    }

    private static Task<OwnedAssistantRoom> ReadChuanSanStartSettingsAsync(Models.AssistConfig config,
        Models.AssistantRoomProfile profile, CancellationToken ct)
        => AssistantRoomOwnership.ReadMemberRoomAsync(UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile)),
            config.PlayerUid, profile.RoomCode, profile.Password, config.BypassSystemProxy, ct);

    private static ChuanSanRequest CreateChuanSanStart(string room, string requestId, string? previousBatch, string? revision)
        => new(room, "start", requestId, ExpectedBatch: previousBatch, Revision: revision);

    private void PublishChuanSanState(string identity, string connection, ChuanSanReply reply)
    {
        _chuanSanState = reply with { Prepare = null };
        _chuanSanObserved = new(identity, connection, reply.BatchId, reply.Active, reply.Summary ?? "等待房间同步", reply.Revision);
        _chuanSanLogin = null;
        InvokeOnUiThread(() =>
        {
            OnPropertyChanged(nameof(ChuanSanSummary));
            OnPropertyChanged(nameof(ChuanSanRunning));
        });
    }

    private void RememberChuanSanReset(string resetId) => PotRoundWork.SaveChuanSanReset(ChuanSanIdentity, resetId);

    private void CancelLocalChuanSan(bool resumeAfterReset = false)
    {
        _chuanSanStart = null;
        Interlocked.Increment(ref _potStopVersion);
        if (resumeAfterReset)
        {
            // 复位只撤销旧执行。保留原轮身份和退队证据，不给后续核号写入人工停止标记。
            if (_chuanSanWork?.Identity.StartsWith(ChuanSanIdentity + ":", StringComparison.Ordinal) == true)
                _chuanSanWork.Cancel = true;
            return;
        }
        PotRoundWork.RememberLocalStop(ChuanSanIdentity);
        if (_chuanSanWork?.Identity.StartsWith(ChuanSanIdentity + ":", StringComparison.Ordinal) == true) _chuanSanWork.MarkManualStop();
        PotRoundWork.RememberLocalStop(ChuanSanIdentity + ":login");
    }

    private async Task PollChuanSanAsync(SignalRClient client)
    {
        if (!await _chuanSanGate.WaitAsync(0)) return;
        try
        {
            var identity = ChuanSanIdentity;
            var context = CurrentControlContext();
            var connection = client.DesktopControlContext;
            var version = Volatile.Read(ref _potStopVersion);
            bool Current() => !_disposing && IsChuanSanRoom && context == CurrentControlContext() && identity == ChuanSanIdentity
                && client == _signalRClient && client.IsControlRoomReady && connection == client.DesktopControlContext;
            if (!Current()) return;
            if (_chuanSanIdentity != identity)
            {
                _chuanSanIdentity = identity;
                _chuanSanLogin = null;
                _chuanSanWork = null;
                _chuanSanState = null;
            }
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(_potLifetime.Token);
            budget.CancelAfter(TimeSpan.FromSeconds(12));
            var ct = budget.Token;
            var sentAt = DateTimeOffset.UtcNow;
            var start = _chuanSanStart;
            if (start != null && start.RoomCode != RoomCode) { _chuanSanStart = null; return; }
            var completedReset = IsExecutorMode && _chuanSanState?.ResumeResetId is { } resetId
                && !RoomSwitchHasPendingRequest && !RoomSwitchBlocksRoomOperations && Volatile.Read(ref _ordinaryStopInProgress) == 0
                && PotRoundWork.HasChuanSanReset(identity, resetId) ? resetId : null;
            var request = start ?? new ChuanSanRequest(RoomCode, Login: _chuanSanLogin, Report: _chuanSanWork?.Report,
                CompletedResetId: completedReset);
            var reply = await client.SyncChuanSanAsync(request, ct);
            if (!Current() || reply == null) return;
            if (start != null && _chuanSanStart == start) _chuanSanStart = null;
            if (!reply.Accepted) throw new IOException(reply.Reason ?? "服务端未确认传三任务");
            PublishChuanSanState(identity, connection, reply);
            if (!IsExecutorMode || !Current() || _config is not { } config) return;
            if (start != null) AddLog("[传三] 已受理，等待所有主号和小号就绪");
            budget.CancelAfter(TimeSpan.FromSeconds(55));
            var old = _chuanSanWork;
            if (old?.Report is { Stage: "released" } report && reply.Assignment?.Round.RoundId != report.RoundId)
            {
                _chuanSanWork = null;
                if (old.Handle != null && old.Epoch != null && GetBoundTaskCenterClient() is { } peer
                    && CoordinatedBatchLoop.SameEpoch(old.Epoch, peer.ServerEpoch))
                    await peer.AcknowledgeTaskResultAsync(old.Key, old.Handle, old.Epoch, ct);
            }
            if (!Current() || reply.Prepare == null && reply.Assignment == null) return;
            if (reply.Assignment is { } pending && reply.GameUid is { } gameUid && _chuanSanWork?.RoundId != pending.Round.RoundId)
                _chuanSanWork = PotRoundWork.Load(identity + ":" + gameUid, gameUid, pending.Round.RoundId);
            var cancelling = reply.Prepare?.Cancel == true || reply.Assignment?.Cancel == true;
            bool CanAct() => Current() && (cancelling || version == Volatile.Read(ref _potStopVersion)
                && Volatile.Read(ref _ordinaryStopInProgress) == 0 && !RoomSwitchHasPendingRequest && !RoomSwitchBlocksRoomOperations);
            if (!CanAct()) return;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            var busy = dispatcher != null && !dispatcher.CheckAccess() ? await dispatcher.InvokeAsync(HolderLocalBusy) : HolderLocalBusy();
            if (!CanAct()) return;
            using var maintenance = TaskCenterDriveAuthority.EnterHostMaintenance();
            if (GetBoundTaskCenterClient() is not { } ext)
            {
                if (cancelling && reply.Prepare is { } cancel)
                {
                    var record = PotRoundWork.Load(identity + ":login", config.PlayerUid, cancel.Id);
                    if (record.Epoch == null || CommandExecutor.ProbeOriginalBgiProcess(record.Epoch) == false)
                        _chuanSanLogin = new(cancel.Id, null, "准备已撤回", record.ManualCancel);
                    return;
                }
                if (reply.Assignment is { } previous && _chuanSanWork is { } running)
                {
                    if (cancelling && running.Epoch == null && !previous.WasPermitted)
                    { running.Reject("未启动的传三任务已撤回"); return; }
                    if (running.SettleStoppedProcessWithoutPeer(previous)) return;
                }
                if (cancelling) return;
                if (busy) return;
                var issue = await EnsureTaskCenterExecutionReadyCoreAsync(ct, requireLaunchPermission: () =>
                { if (!CanAct()) throw new OperationCanceledException(); });
                if (issue != null) throw new IOException(issue);
                return;
            }
            if (!ext.HasCapability(ChuanSanPlan.Capability)) throw new IOException("请更新当前执行端 BGI，未启动传三");
            bool Bound() => CanAct() && ext == GetBoundTaskCenterClient();
            if (reply.Prepare is { } preparation)
            {
                var login = PotRoundWork.Load(identity + ":login", config.PlayerUid, preparation.Id);
                if (login.Epoch == null && !cancelling && busy) return;
                _chuanSanLogin = await login.PrepareAccountAsync(ext, preparation, reply.ServerTime, sentAt, Bound, ct);
            }
            else if (reply.Assignment is { } assignment && reply.GameUid is { } uid && assignment.Round.ChuanSan is { } plan)
            {
                if (!plan.Valid(assignment.Round) || !assignment.Round.MemberNames.ContainsKey(uid)
                    || plan.MainUids.Contains(uid) != reply.Main || reply.Main && uid != config.PlayerUid
                    || assignment.Round.ExecutionRulesJson != null && assignment.Round.ExecutionEnvironmentUid != config.PlayerUid)
                    throw new InvalidDataException("传三成员与本组派工不一致");
                var work = _chuanSanWork!;
                work.BindRequest(assignment, reply.ServerTime, sentAt);
                if (work.Epoch == null && !cancelling && busy) return;
                var binding = reply.Main ? reply.MainBinding : null;
                if (reply.Main && binding == null && work.Epoch == null) { work.Reject("未确认主号绑定的锄地配置组", permanent: true); return; }
                await work.AdvanceAsync(ext, assignment, Bound, ct, binding);
            }
            _chuanSanError = null;
        }
        catch (Exception ex) when (!_disposing)
        {
            if (_chuanSanError != ex.Message) AddLog("[传三] " + ex.Message);
            _chuanSanError = ex.Message;
        }
        finally { _chuanSanGate.Release(); }
    }
}
