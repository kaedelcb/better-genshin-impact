using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private sealed record HolderRoom(string ProfileId, string Server, string Code, string Uid, string Instance);
    private sealed record HolderConnection(HolderRoom Room, SignalRClient Client, string Identity);

    // 只在同一进程、同一档案内续接。重连丢失回执时优先补报，不能再关闭后来打开的游戏。
    private sealed class HolderWork(HolderInstruction instruction, string context, long stopVersion, string bgiPath, int? online)
    {
        internal readonly HolderInstruction Instruction = instruction;
        internal string Context = context;
        internal long StopVersion = stopVersion;
        internal readonly string BgiPath = bgiPath;
        internal readonly int? OriginalOnline = online;
        internal string? Result;
        internal bool Reported;
        internal bool BusyReported;
        internal bool PurchaseChecked;
        internal int? Registration;
        internal bool Cleared;
        internal int? WithdrawGeneration;
        internal bool StopRequested;
        internal (ManagedHolderLocal.ProcessKey? Bgi, ManagedHolderLocal.ProcessKey? Game)? Targets;
        internal bool GameClosed;
        internal bool BgiClosed;
    }

    private readonly Dictionary<HolderRoom, HolderWork> _holderWork = new();
    private CancellationTokenSource? _managedHolderLoop;
    private long _nextHolderPeek;
    private int _holderPeekIndex;
    private string? _holderNotice;

    private void HolderNotice(string message)
    {
        if (_holderNotice == message || _disposing) return;
        _holderNotice = message;
        AddLog("[小号管理] " + message);
    }

    private bool CanCheckHolder => !_disposing && !IsStandaloneMode && IsExecutorMode && CanEditConfiguration
        && !RoomSwitchBlocksRoomOperations && !RoomSwitchHasPendingRequest && _localResetGate.CurrentCount != 0
        && Volatile.Read(ref _ordinaryStopInProgress) == 0 && Volatile.Read(ref _refreshRunning) == 0
        && Volatile.Read(ref _settingsReconnectPending) == 0;

    private HolderRoom? SavedHolderRoom(AssistantRoomProfile? profile)
    {
        if (_disposing || IsStandaloneMode || _config is not { ObserverMode: false } config || profile is null
            || string.IsNullOrWhiteSpace(config.ClientInstanceId) || string.IsNullOrWhiteSpace(config.PlayerName)
            || string.IsNullOrWhiteSpace(profile.Id) || !RoomBookTransfer.IsValidRoomCode(profile.RoomCode)
            || profile.NeedsRoomPassword || !AssistantRoomDraft.HasValidMemberUids(profile.TeamUids ?? [], config.PlayerUid)
            || !RoomServerAddress.TryNormalize(config.GetRoomServerUrl(profile), out var server)
            || !RoomServerAddress.Same(UnifiedRoomServer.Apply(server), server)
            || !config.RoomProfiles.Contains(profile) || config.RoomProfiles.Count(p => p?.Id == profile.Id) != 1
            || config.RoomProfiles.Count(p => p?.RoomCode == profile.RoomCode
                && RoomServerAddress.Same(config.GetRoomServerUrl(p), server)) != 1) return null;
        if (profile == config.ActiveRoomProfile && (RoomCode != profile.RoomCode || config.ControlRoomPassword != profile.Password
            || !RoomServerAddress.Same(config.ServerUrl, server) || !config.TeamUids.SequenceEqual(profile.TeamUids))) return null;
        return new(profile.Id, server, profile.RoomCode, config.PlayerUid, config.ClientInstanceId);
    }

    private HolderConnection? CurrentHolderConnection()
    {
        if (!CanCheckHolder || _signalRClient is not { IsControlRoomReady: true } client
            || GetAssistantRoomIdentity() is not { } identity || client.ControlContext != CurrentControlContext()
            || SavedHolderRoom(ActiveRoomProfile) is not { } room || client.DesktopControlUid != room.Uid
            || client.CurrentRoomCode != room.Code || !RoomServerAddress.Same(client.CurrentServerUrl, room.Server)) return null;
        return new(room, client, identity);
    }

    internal static bool MatchesManagedHolder(HolderInstruction? instruction, string uid, string code, bool peek) =>
        instruction is not null && !string.IsNullOrWhiteSpace(instruction.Id) && instruction.Uid == uid
        && instruction.RoomCode == code && (instruction.Operation == "start" || !peek && instruction.Operation == "stop");

    private HolderWork GetHolderWork(HolderRoom room, HolderInstruction instruction)
    {
        if (!_holderWork.TryGetValue(room, out var work) || work.Instruction.Id != instruction.Id)
            _holderWork[room] = work = new(instruction, CurrentControlContext(), Volatile.Read(ref _tailSwitchStopGeneration),
                _config!.BgiPath, _intentLifecycle.ArmedOnlineGeneration);
        else if (!work.Reported && work.Result != "closeSent" && (work.Instruction != instruction || !HolderWorkCurrent(work)))
            work.Result = "stale";
        return work;
    }

    private bool HolderWorkCurrent(HolderWork work) => work.StopVersion == Volatile.Read(ref _tailSwitchStopGeneration)
        && work.Context == CurrentControlContext() && work.BgiPath == _config?.BgiPath;

    // 仅查自己未完成的启动请求。房间、成员、凭据或服务器在建连期间改变时不发送请求。
    private async Task<HolderInstruction?> PeekHolderAsync(HolderRoom room, CancellationToken ct)
    {
        var config = _config!;
        var profile = config.RoomProfiles.FirstOrDefault(p => p?.Id == room.ProfileId);
        if (profile is null || room != SavedHolderRoom(profile)) return null;
        var revision = RoomProfilesWebRevision(config);
        void Verify()
        {
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_config, config) || revision != RoomProfilesWebRevision(config)
                || room != SavedHolderRoom(profile) || (profile == ActiveRoomProfile && _signalRClient is not null))
                throw new OperationCanceledException("待查的小号房间档案已变化", ct);
        }
        Verify();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var reply = await AssistantRoomOwnership.MemberHolderLaunchAsync(room.Server, room.Uid, profile.Password,
            config.BypassSystemProxy, new(room.Code, "peek", Managed: true), Verify, timeout.Token);
        Verify();
        return reply is { Accepted: true, SupportsManagement: true } && MatchesManagedHolder(reply.Instruction, room.Uid, room.Code, true)
            ? reply.Instruction : null;
    }

    private async Task PrepareManagedHolderAsync()
    {
        if (!CanCheckHolder || _signalRClient is not null || _config is not { RoomProfiles.Count: > 1 } config) return;
        // 首连前没有控制连接。只探测少量档案，共享一个短预算；其余档案由后台轮查。
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
        var ct = budget.Token;
        var context = CurrentControlContext();
        var stop = Volatile.Read(ref _tailSwitchStopGeneration);
        bool Current() => CanCheckHolder && _signalRClient is null && ReferenceEquals(config, _config)
            && context == CurrentControlContext() && stop == Volatile.Read(ref _tailSwitchStopGeneration);
        try
        {
            var candidates = config.RoomProfiles.Where(p => p is not null)
                .OrderByDescending(p => p == config.ActiveRoomProfile).ThenByDescending(p => p.IsPurchaseRoom)
                .Select(SavedHolderRoom).OfType<HolderRoom>().Take(4).ToArray();
            if (candidates.All(r => r.ProfileId == config.ActiveRoomProfileId)) return;
            using var first = CancellationTokenSource.CreateLinkedTokenSource(ct);
            first.CancelAfter(TimeSpan.FromMilliseconds(850));
            async Task<(HolderRoom Room, HolderInstruction? Instruction)> Probe(HolderRoom candidate)
            {
                try { return (candidate, await PeekHolderAsync(candidate, first.Token).WaitAsync(first.Token)); }
                catch (Exception) { return (candidate, null); } // 单个旧服务器或失效档案不阻断其他档案和普通首连。
            }
            var found = await Task.WhenAll(candidates.Select(Probe));
            var pending = found.Where(x => x.Instruction is not null).OrderBy(x => x.Instruction!.Automatic).ToArray();
            if (pending.Length == 0 || !Current()) return;
            if (pending.Length > 1 && pending[0].Instruction!.Automatic == pending[1].Instruction!.Automatic)
            {
                HolderNotice("多个房间同时请求本机上线，保留当前房间，等待指令明确。");
                return;
            }
            var instruction = pending[0].Instruction!;
            var room = pending[0].Room;
            if (room.ProfileId == config.ActiveRoomProfileId) return;
            if (await HolderBusyReasonAsync(ct, beforeConnect: true) is { } reason)
            {
                HolderNotice($"启动时先保留原房间，{reason}");
                return;
            }
            if (!Current() || await PeekHolderAsync(room, ct).WaitAsync(ct) != instruction || !Current()) return;
            var target = config.RoomProfiles.Single(p => p.Id == room.ProfileId);
            if (SavedHolderRoom(target) != room || HolderLocalBusy() || _intentLifecycle.IsOnlineReady) return;
            // 尚未入房，无离房操作。沿用档案加载和上线基线切换，不把探测结果直接作为已入房或已上线的回执。
            var previous = config.ActiveRoomProfile;
            if (previous is not null) _roomScheduleSuppressed[previous.Id] = _intentLifecycle.ManuallyClearedOnline;
            config.EnsureLocalRoomProfile();
            target.ApplyTo(config);
            config.ActiveRoomProfileId = target.Id;
            RoomCode = target.RoomCode;
            _intentLifecycle.ChangeAssistantRoom(!App.LaunchIntent.AllowsAutomaticStartup || string.IsNullOrEmpty(target.ScheduledOnlineTime));
            Volatile.Write(ref _roomSwitchCommittedAtUtc, DateTime.UtcNow.Ticks);
            _lastScheduledFireDate = config.ScheduledOnlineLastFireDate?.Date ?? DateTime.MinValue;
            NotifyRoomProfilesCore(reconcileSessions: false);
            GetHolderWork(room, instruction);
            HolderNotice($"按本机启动请求连接房间 {room.Code}，连接后将再次核对。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HolderNotice($"启动请求暂未确认，连接后继续核对（{ex.GetType().Name}）。"); }
    }

    private async Task WithdrawOwnHolderRequestAsync(SignalRClient client)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var reply = await client.ManageHolderLaunchAsync(new(client.CurrentRoomCode, "withdrawSelf", Managed: true), budget.Token);
        if (!reply.Accepted && reply.SupportsManagement) HolderNotice(reply.Message ?? "本机小号请求撤销未确认");
    }

    private void StartManagedHolderLoop()
    {
        if (_disposing || _managedHolderLoop is not null) return;
        var lifetime = _managedHolderLoop = new CancellationTokenSource();
        _nextHolderPeek = Environment.TickCount64 + 20_000;
        _ = ManagedHolderLoopAsync(lifetime);
    }

    private void StopManagedHolderLoop()
    {
        Interlocked.Exchange(ref _managedHolderLoop, null)?.Cancel();
    }

    private async Task ManagedHolderLoopAsync(CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        try
        {
            await Task.Yield();
            while (!_disposing && !ct.IsCancellationRequested)
            {
                var delay = 5;
                try
                {
                    if (CurrentHolderConnection() is { } connection)
                    {
                        var stopVersion = Volatile.Read(ref _tailSwitchStopGeneration);
                        var reply = await HolderExchangeAsync(connection, new(connection.Room.Code, "sync", Managed: true), ct);
                        if (reply is not { Accepted: true, SupportsManagement: true }) delay = 45;
                        else if (MatchesManagedHolder(reply.Instruction, connection.Room.Uid, connection.Room.Code, false))
                        {
                            var work = GetHolderWork(connection.Room, reply.Instruction!);
                            if (stopVersion != Volatile.Read(ref _tailSwitchStopGeneration)) work.Result = "stale";
                            await HandleManagedHolderAsync(connection, work, reply.IsHoeing, ct);
                        }
                        else if (reply.Instruction is null && _holderWork.TryGetValue(connection.Room, out var pending)
                            && pending is { Reported: false, Result: "stopped" or "ready" or "closeSent" } && HolderWorkCurrent(pending))
                        {
                            // 服务端可能已受理终态、仅回执丢失。按原 ID 核对，绝不重发本机动作。
                            await HandleManagedHolderAsync(connection, pending, reply.IsHoeing, ct);
                        }
                        else if (reply.Instruction is null && Environment.TickCount64 >= _nextHolderPeek)
                        {
                            _nextHolderPeek = Environment.TickCount64 + 30_000;
                            await CheckNextHolderRoomAsync(connection, ct);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    HolderNotice($"本次指令或回执未确认，稍后重新核对（{ex.GetType().Name}）。");
                }
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { lifetime.Dispose(); }
    }

    private async Task<HolderLaunchRoomReply?> HolderExchangeAsync(HolderConnection connection, HolderLaunchRoomRequest request,
        CancellationToken ct)
    {
        if (connection != CurrentHolderConnection()) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var reply = await connection.Client.ManageHolderLaunchAsync(request, timeout.Token);
        timeout.Token.ThrowIfCancellationRequested();
        if (connection != CurrentHolderConnection()) return null;
        if (request.Operation == "sync")
            UpdateHolderTaskRules(connection.Client, connection.Room.Code,
                reply.Accepted && reply.SupportsManagement ? reply.TaskRules : null);
        return reply;
    }

    private async Task<bool> RecheckHolderAsync(HolderConnection connection, HolderWork work, CancellationToken ct, bool? hoeing = null)
    {
        if (!HolderWorkCurrent(work)) { work.Result = "stale"; return false; }
        var reply = await HolderExchangeAsync(connection, new(connection.Room.Code, "sync", Managed: true), ct);
        if (!HolderWorkCurrent(work)) { work.Result = "stale"; return false; }
        return reply is { Accepted: true, SupportsManagement: true } && reply.Instruction == work.Instruction
            && (hoeing is null || hoeing == reply.IsHoeing);
    }

    private async Task CheckNextHolderRoomAsync(HolderConnection source, CancellationToken ct)
    {
        var config = _config!;
        var others = config.RoomProfiles.Where(p => p is not null && p.Id != source.Room.ProfileId).ToArray();
        if (others.Length == 0) return;
        _holderPeekIndex %= others.Length;
        var room = SavedHolderRoom(others[_holderPeekIndex++]);
        if (room is null) return;
        var stop = Volatile.Read(ref _tailSwitchStopGeneration);
        var instruction = await PeekHolderAsync(room, ct);
        if (instruction is null || source != CurrentHolderConnection()) return;
        // 原房间手动报名后等人不是空闲。保留跨房请求，原意图结清后再核对。
        if (instruction.Automatic && _intentLifecycle.IsOnlineReady) return;
        var work = GetHolderWork(room, instruction);
        if (stop != Volatile.Read(ref _tailSwitchStopGeneration)) work.Result = "stale";
        if (work.Result is not null) return;
        if (await HolderBusyReasonAsync(ct) is { } reason)
        {
            HolderNotice($"等待切到房间 {room.Code}，{reason}");
            return;
        }
        var guard = await CaptureManualRoomSwitchStopGuardAsync(ct);
        var active = await HolderExchangeAsync(source, new(source.Room.Code, "sync", Managed: true), ct);
        if (active is not { Accepted: true, SupportsManagement: true, Instruction: null } || !HolderWorkCurrent(work)) return;
        var revision = RoomProfilesWebRevision(config);
        bool Authorized() => !_disposing && HolderWorkCurrent(work) && ReferenceEquals(_config, config)
            && RoomProfilesWebRevision(config) == revision && !HolderLocalBusy()
            && (!instruction.Automatic || !_intentLifecycle.IsOnlineReady);
        var previewChecked = false;
        async Task VerifySource(CancellationToken token)
        {
            if (guard is not null) await guard(token);
            // 切房入口持有连接门后才会提交离房。预入房后再查一次，入房已提交时交还原入口结清。
            var beforeLeave = !_changingAssistantRoom && _connectionAttemptGate.CurrentCount == 0;
            var beforeJoin = _changingAssistantRoom && _roomPreviewClient is not null && !previewChecked;
            if (!beforeLeave && !beforeJoin) return;
            if (beforeLeave && await HolderBusyReasonAsync(token) is { } busy)
                throw new OperationCanceledException(busy, token);
            if (await PeekHolderAsync(room, token) != instruction)
                throw new OperationCanceledException("小号启动请求已撤销或替换", token);
            previewChecked |= beforeJoin;
        }
        if (!Authorized() || source != CurrentHolderConnection() || await PeekHolderAsync(room, ct) != instruction
            || source != CurrentHolderConnection() || !Authorized()) return;
        var switched = await SwitchAssistantRoomCoreAsync(room.ProfileId, VerifySource, source.Identity, ct,
            waitForOnlineRound: instruction.Automatic, stillAuthorized: Authorized);
        if (switched.Success && CurrentHolderConnection()?.Room == room)
        {
            work.Context = CurrentControlContext();
            HolderNotice($"已切到房间 {room.Code}，等待本机登记。");
        }
        else if (!switched.Success) HolderNotice(switched.Message);
    }
}
