using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private readonly SemaphoreSlim _potGate = new(1, 1);
    private readonly CancellationTokenSource _potLifetime = new();
    private Timer? _potTimer;
    private PotRoomSettings? _potSettings;
    private PotRoomView? _potView;
    private string? _potViewIdentity;
    private sealed record PotObservedView(string Identity, string Connection, PotRoomSettings? Settings, PotRoomView? View);
    private volatile PotObservedView? _potObserved;
    private string? _potLastIssue;
    private long _nextPotProbe;
    private PotRoundWork? _potWork;
    private int _potStopVersion;
    private sealed record PotClock(string Identity, DateTimeOffset ServerUtc, long ReceivedAt);
    private PotClock? _potClock;

    private string PotIdentity => JsonSerializer.Serialize(new { _config?.ServerUrl, RoomCode, _config?.PlayerUid,
        _config?.ActiveRoomProfileId, _config?.ClientInstanceId, IsObserverMode });
    public bool IsPotRoom => !IsChuanSanRoom && !IsStandaloneMode && (_config?.ActiveRoomProfile?.RoomType == ControlRoomType.Pot
        || _potSettings != null && _potViewIdentity == PotIdentity);
    public string PotSummary => _potViewIdentity == PotIdentity ? _potView?.Summary ?? "请在管理房间中设置罐子成员和世界来源"
        : "等待服务器确认罐子房间";
    public bool CanRegisterPot => IsExecutorMode && _potViewIdentity == PotIdentity && _potSettings is { } settings
        && _config?.PlayerUid is { } uid && !settings.HolderUids.Contains(uid) && CanOperateDisplayedRoom;
    public RelayCommand PotOnlineCommand => new(_ =>
    {
        if (IsPotRoom && CanRegisterPot) ObserveOnlineTask(MarkOnlineAsync("command"), "罐子上线");
    });
    public RelayCommand QuickPotCommand => new(_ => ObserveOnlineTask(StartPotManualAsync(), "一键罐子"));

    private async Task StartPotManualAsync()
    {
        if (!CanOperateDisplayedRoom || !IsPotRoom || _signalRClient is not { IsControlRoomReady: true } client
            || _potSettings is not { } settings || _potViewIdentity != PotIdentity)
        { AddLog("[罐子] 等待房间连接与成员设置确认"); return; }
        if (!TryEnterConfigTransferOperation("quick_pot", out var transfer)) { AddLog(ConfigTransferBlockedMessage); return; }
        using var operation = transfer;
        var context = CurrentControlContext();
        var identity = PotIdentity;
        var selected = Members.Where(m => m.Online && m.IsSelected && !settings.HolderUids.Contains(m.PlayerUid)).ToArray();
        if (selected.Length == 0) { AddLog("[罐子] 请勾选要参与的在线主号，小号会自动安排"); return; }
        var source = settings.MainWorlds ? settings.HolderWorlds ? "主号和小号" : "主号" : "小号";
        var names = string.Join("\n", selected.Select(m => string.IsNullOrWhiteSpace(m.PlayerName) ? m.DisplayUid : m.PlayerName));
        if (!ShowStopStartConfirmDialogCore("确认一键罐子", $"{names}\n\n采集{source}世界，每位主号最多 {settings.Limit} 个。小号只提供世界，不跟跑。",
                showCloseBgi: false, showBroadcastAll: false, fitMessage: true).confirmed) return;
        if (!CanOperateDisplayedRoom || !IsPotRoom || context != CurrentControlContext() || identity != PotIdentity
            || client != _signalRClient || JsonSerializer.Serialize(settings) != JsonSerializer.Serialize(_potSettings))
        { AddLog("[罐子] 房间或采集设置已变化，未发送，请重新确认"); return; }
        var requestedAt = _potClock is { } clock && clock.Identity == identity
            ? clock.ServerUtc + Stopwatch.GetElapsedTime(clock.ReceivedAt) : (DateTimeOffset?)null;
        var request = new PotSyncRequest(RoomCode, "manual", Guid.NewGuid().ToString("N"), selected.Select(m => m.PlayerUid).ToList(),
            ExpectedIntentVersion: _potView?.IntentVersion, RequestedAtUtc: requestedAt);
        var stopVersion = Volatile.Read(ref _potStopVersion);
        bool Current() => context == CurrentControlContext() && identity == PotIdentity && client == _signalRClient
            && client.IsControlRoomReady && stopVersion == Volatile.Read(ref _potStopVersion)
            && JsonSerializer.Serialize(settings) == JsonSerializer.Serialize(_potSettings);
        var (reply, issue) = await SendManualPotAsync(client, request, Current);
        if (!Current()) return;
        if (reply != null)
            AddLog(reply.Accepted ? "[罐子] 请求已受理，等待实际组队" : "[罐子] " + (reply.Reason ?? "原请求未获受理"));
        else AddLog("[罐子] 原请求结果未确认，正在核对房间状态" + (issue == null ? "" : "：" + issue));
    }

    private static async Task<(PotSyncReply? Reply, string? Issue)> SendManualPotAsync(SignalRClient client,
        PotSyncRequest request, Func<bool> stillCurrent)
    {
        // 同一人工请求的回执丢失时按原编号补投；不能创建一个新的批次覆盖已经结清/正在运行的原任务。
        string? issue = null;
        for (var attempt = 0; attempt < 2 && stillCurrent(); attempt++)
        {
            try
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var reply = await client.SyncPotAsync(request, budget.Token);
                if (reply != null) return (reply, null);
            }
            catch (Exception ex) { issue = ex.Message; }
        }
        return (null, issue);
    }

    private void StartPotRoomLoop()
    {
        _potTimer ??= new Timer(_ =>
        {
            if (!_disposing && IsChuanSanRoom && _signalRClient is { IsControlRoomReady: true, SupportsChuanSan: true } chuanSan)
                ObserveOnlineTask(PollChuanSanAsync(chuanSan), "传三房间同步");
            else if (!_disposing && _signalRClient is { IsControlRoomReady: true, SupportsPot: true } client && !IsStandaloneMode
                && (IsPotRoom || _potViewIdentity != PotIdentity || Environment.TickCount64 >= _nextPotProbe))
                ObserveOnlineTask(PollPotAsync(client), "罐子房间同步");
        }, null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    private void PublishPot(string identity, string connection, PotSyncReply reply)
    {
        if (identity != PotIdentity) return;
        _potObserved = new(identity, connection, reply.Settings, reply.View);
        var wasPot = _potSettings != null;
        _potViewIdentity = identity;
        if (reply.ServerTimeUtc is { } server) _potClock = new(identity, server, Stopwatch.GetTimestamp());
        _potSettings = reply.Settings;
        _potView = reply.View;
        if (!wasPot && reply.Settings == null && !IsPotRoom) return;
        InvokeOnUiThread(() =>
        {
            if (identity != PotIdentity) return;
            if (reply.Settings != null && _config?.ActiveRoomProfile is { } active) active.RoomType = ControlRoomType.Pot;
            foreach (var m in Members)
            {
                var member = reply.View?.Members.FirstOrDefault(p => p.Uid == m.PlayerUid);
                m.PotStatus = member == null ? "" : FormatPotMember(member, reply.Settings?.Limit ?? 6);
            }
            OnPropertyChanged(nameof(IsPotRoom));
            OnPropertyChanged(nameof(CanRegisterPot));
            OnPropertyChanged(nameof(PotSummary));
        });
    }

    internal static string FormatPotMember(PotMemberView member, int limit) => member.Holder
        ? $"小号 · 仅组队，不跟跑 · {member.WorldState} · {member.Status}"
        : $"主号 · 本次完成 {member.Completed}/{limit} · 今日参与 {member.UsedToday}/6 · 自己的世界{member.WorldState} · {member.Status}";

    private void CancelLocalPot()
    {
        Interlocked.Increment(ref _potStopVersion);
        var identity = PotIdentity;
        // 停止也可能在第一份派工到达前或助手与服务器断线时发生。先保存本机原时点而不是重连后再签取消。
        try { PotRoundWork.RememberLocalStop(identity); }
        catch (Exception ex) { AddLog("[罐子] 本机停止记录尚未保存：" + ex.Message); }
        if (_potWork is { } work && work.Identity == identity)
        {
            try { work.MarkManualStop(); }
            catch (Exception ex) { AddLog("[罐子] 原轮停止记录尚未保存：" + ex.Message); }
        }
    }

    private async Task PollPotAsync(SignalRClient client)
    {
        if (!await _potGate.WaitAsync(0)) return;
        try
        {
            var identity = PotIdentity;
            var code = RoomCode;
            var connection = client.DesktopControlContext;
            var stop = Volatile.Read(ref _potStopVersion);
            bool Current() => !_disposing && !IsStandaloneMode && client == _signalRClient && client.IsControlRoomReady
                && client.CurrentRoomCode == code && connection == client.DesktopControlContext && identity == PotIdentity;
            if (!Current()) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_potLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var ct = timeout.Token;
            var old = _potWork?.Identity == identity ? _potWork : null;
            var report = old?.Report;
            var sentAt = DateTimeOffset.UtcNow;
            var reply = await client.SyncPotAsync(new(code, Report: report), ct);
            if (!Current() || reply == null) return;
            if (!reply.Accepted && (reply.Settings != null || IsPotRoom))
                throw new IOException(reply.Reason ?? "服务器尚未确认本轮状态");
            _nextPotProbe = Environment.TickCount64 + 15_000;
            PublishPot(identity, connection, reply);
            if (!IsExecutorMode || _config?.PlayerUid is not { Length: > 0 } uid || !Current()) return;
            if (reply.ConsumedGeneration > 0) NoteOrdinaryPotConsumed(identity, reply.ConsumedGeneration);
            // 控制同步仍使用短预算；冷启动与原游戏退队需要各自有界的本机恢复时间。
            timeout.CancelAfter(TimeSpan.FromSeconds(55));
            if (report?.Stage == "released" && reply.Assignment?.Round.RoundId != report.RoundId && old != null)
            {
                _potWork = null;
                if (old.Handle != null && old.Epoch != null && GetBoundTaskCenterClient() is { } peer
                    && CoordinatedBatchLoop.SameEpoch(old.Epoch, peer.ServerEpoch))
                    await peer.AcknowledgeTaskResultAsync(old.Key, old.Handle, old.Epoch, ct);
            }
            if (reply.Settings == null || !Current() || reply.Assignment is not { } assignment) return;
            var round = assignment.Round;
            if (!round.MemberNames.ContainsKey(uid) || !round.MemberNames.ContainsKey(round.HostUid)
                || round.MemberNames.Count is < 1 or > 4 || !Guid.TryParseExact(round.RoundId, "N", out _)
                || reply.Settings.HolderUids.Contains(uid) != (round.HostStandby && uid == round.HostUid))
                throw new InvalidDataException("本轮成员身份与房间设置不一致，未启动");
            if (old?.RoundId != round.RoundId) _potWork = PotRoundWork.Load(identity, uid, round.RoundId);
            var work = _potWork!;
            work.BindRequest(assignment, reply.ServerTimeUtc, sentAt);
            if (work.Report?.Stage == "released") return;
            bool Stopped() => stop != Volatile.Read(ref _potStopVersion) || Volatile.Read(ref _ordinaryStopInProgress) != 0
                || RoomSwitchHasPendingRequest || RoomSwitchBlocksRoomOperations;
            work.Cancel |= assignment.Cancel;
            if (work.Epoch == null && work.Cancel && !assignment.Permit && !assignment.WasPermitted)
            { work.Reject("本轮未启动，已撤回"); return; }
            if (Stopped() && !work.Cancel) return; // 先让人工操作结清，并按原请求时点复核，不将临时让位当作撤销。
            if (work.Epoch == null && HolderLocalBusy()) { work.WaitFor("等待本机原任务释放"); return; }
            using var maintenance = TaskCenterDriveAuthority.EnterHostMaintenance();
            if (GetBoundTaskCenterClient() == null)
            {
                if (work.SettleStoppedProcessWithoutPeer(assignment)) return;
                // 真实停止并关闭软件后不可为了读旧作业再启动软件；等待原 BGI 连接或原游戏退出证明。
                bool OriginalAvailable() => work.Epoch != null && CommandExecutor.ProbeOriginalBgiProcess(work.Epoch) == true;
                if (work.ManualCancel && !OriginalAvailable()) return;
                if (work.Epoch != null && CommandExecutor.ProbeOriginalBgiProcess(work.Epoch) == null) return;
                var error = await EnsureTaskCenterExecutionReadyCoreAsync(ct, requireLaunchPermission: () =>
                {
                    if (!Current() || Stopped() && !work.Cancel || work.ManualCancel && !OriginalAvailable()) throw new OperationCanceledException();
                });
                if (error != null && Current())
                {
                    work.WaitFor("等待 BGI 执行环境恢复：" + error);
                    throw new IOException(error);
                }
                // 冷启动等待期间服务器可能已经撤销原派工，下一次同步再发。
                return;
            }
            if (!Current() || GetBoundTaskCenterClient() is not { } ext) return;
            await work.AdvanceAsync(ext, assignment, () => Current() && (work.Cancel || !Stopped()) && ext == GetBoundTaskCenterClient(), ct);
            _potLastIssue = null;
        }
        catch (Exception ex) when (!_disposing)
        {
            if (_potLastIssue == ex.Message) return;
            _potLastIssue = ex.Message;
            AddLog("[罐子] 等待本轮状态核对：" + ex.Message);
        }
        finally { _potGate.Release(); }
    }
}
