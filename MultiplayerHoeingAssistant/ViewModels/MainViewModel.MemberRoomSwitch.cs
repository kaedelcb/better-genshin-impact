using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private sealed record MemberSwitchPeer(string Name, MemberBindingTarget Address, bool Online, bool Local);
    private sealed record MemberSwitchSource(string ProfileId, string Label, string Server, string Room,
        SignalRClient? Client, string? Context, IRoomSpectatorSession? Spectator);
    private readonly Dictionary<(string Sender, string Id), DateTimeOffset> _memberSwitchRequests = [];
    private bool _memberSwitchDialogOpen;
    private bool _memberSwitchExecuting;

    public RelayCommand MemberRoomSwitchCommand => new(async value =>
    {
        if (value is MemberViewModel member) await OpenMemberRoomSwitchAsync(member);
    }, value => value is MemberViewModel { Online: true } member && !_memberSwitchDialogOpen
        && !RoomSwitchBlocksRoomOperations && CaptureMemberSwitchSource(member) is not null);

    private MemberSwitchSource? CaptureMemberSwitchSource(MemberViewModel card)
    {
        if (_disposing || _config is not { StandaloneMode: false } config || !card.Online
            || string.IsNullOrWhiteSpace(card.PlayerUid) || string.IsNullOrWhiteSpace(card.ClientInstanceId)
            || string.IsNullOrWhiteSpace(card.MachineId)) return null;
        if (card.IsActiveRoomMember && card.SourceRoomProfileId == config.ActiveRoomProfileId
            && _signalRClient is { IsControlRoomReady: true } client && client.CurrentRoomCode == RoomCode
            && RoomServerAddress.Same(client.CurrentServerUrl, config.ServerUrl))
            return new(card.SourceRoomProfileId, card.RoomLabel, config.ServerUrl, RoomCode, client, client.DesktopControlContext, null);
        if (!card.IsActiveRoomMember && _roomSpectators.TryGetValue(card.SourceRoomProfileId, out var spectator) && spectator.IsConnected)
            return new(card.SourceRoomProfileId, card.RoomLabel, spectator.ServerUrl, spectator.RoomCode, null, null, spectator);
        return null;
    }

    private bool IsMemberSwitchSourceCurrent(MemberSwitchSource source, AssistConfig config) => !_disposing
        && ReferenceEquals(_config, config) && !config.StandaloneMode && !RoomSwitchBlocksRoomOperations
        && (source.Spectator is { } spectator
            ? _roomSpectators.TryGetValue(source.ProfileId, out var current) && ReferenceEquals(current, spectator) && spectator.IsConnected
            : ReferenceEquals(source.Client, _signalRClient) && source.Client is { IsControlRoomReady: true }
                && source.Context == source.Client.DesktopControlContext && source.ProfileId == config.ActiveRoomProfileId
                && source.Room == RoomCode && RoomServerAddress.Same(source.Server, config.ServerUrl));

    private MemberSwitchPeer[] ReadMemberSwitchPeers(MemberSwitchSource source, AssistConfig config)
    {
        if (source.Spectator is { } spectator)
            return spectator.GetPlayersSnapshot().Where(p => IsMemberSwitchPlayer(p.PlayerUid))
                .Select(p => new MemberSwitchPeer(p.PlayerName, new(p.PlayerUid, p.ClientInstanceId, p.MachineId, source.Room),
                    p.Online, false)).ToArray();
        return Members.Where(p => IsMemberSwitchPlayer(p.PlayerUid)).Select(p => new MemberSwitchPeer(p.PlayerName,
            new(p.PlayerUid, p.ClientInstanceId ?? "", p.MachineId ?? "", source.Room), p.Online,
            EditsLocalMemberBinding(config, p, HostMachineIdentity.Current))).ToArray();
    }

    private static bool IsMemberSwitchPlayer(string uid) => !string.IsNullOrWhiteSpace(uid) && !uid.StartsWith("web_", StringComparison.Ordinal);

    private RoomSwitchCompletion[] MemberRoomSwitchChoices(AssistConfig config, string profileId) => RoomSwitchCompletion.Choices(config, profileId)
        .Where(choice => config.RoomProfiles.FirstOrDefault(p => p.Id == choice.TargetProfileId) is { } profile
            && GetRoomSwitchCredentialError(config, profile) is null).ToArray();

    private async Task OpenMemberRoomSwitchAsync(MemberViewModel card)
    {
        if (_memberSwitchDialogOpen || _config is not { } config || CaptureMemberSwitchSource(card) is not { } source
            || Application.Current.MainWindow is not { } owner || !IsMemberSwitchSourceCurrent(source, config)) return;
        var address = new MemberBindingTarget(card.PlayerUid, card.ClientInstanceId!, card.MachineId!, source.Room);
        var local = source.Spectator is null && EditsLocalMemberBinding(config, card, HostMachineIdentity.Current);
        _memberSwitchDialogOpen = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            TaskPolicySyncService? sync = null;
            Action<RemoteCommand>? onReply = null;
            if (source.Spectator is { } spectator)
            {
                sync = new(spectator.SendRemoteCommandAsync, () => spectator.SpectatorUid, () => config.PlayerName);
                onReply = cmd => sync.TryComplete(cmd.CommandId, cmd);
                spectator.ReplyReceived += onReply;
            }
            else sync = GetTaskPolicySync();

            try
            {
                var dialog = new MemberRoomSwitchWindow(owner, card.PlayerName, source.Label, NewDarkCombo(), async ct =>
                {
                    if (!IsMemberSwitchSourceCurrent(source, config)) return new("rejected", "原房间连接已变化，请重新打开切房窗口");
                    return local ? new("ok", "", MemberRoomSwitchChoices(config, source.ProfileId))
                        : await sync.RequestMemberRoomSwitchAsync(address, ct: ct);
                }, async (selected, online, all, ct) =>
                {
                    if (!IsMemberSwitchSourceCurrent(source, config)) return ["原房间连接已变化，未提交切房"];
                    var roster = ReadMemberSwitchPeers(source, config);
                    if (!roster.Any(p => p.Online && p.Address == address))
                        return ["所点成员的执行端已变化，未提交切房"];
                    var targets = all ? roster : roster.Where(p => p.Address == address).ToArray();
                    var results = await SwitchMemberPeersAsync(source, config, targets, address, selected, online, sync, ct);
                    foreach (var result in results) AddLog($"[成员切房] {result}");
                    return results;
                });
                await dialog.ShowAsync();
            }
            finally
            {
                if (source.Spectator is { } listening && onReply is not null) listening.ReplyReceived -= onReply;
            }
        }
        catch (Exception ex) { AddLog($"[成员切房] 无法打开切房窗口：{ex.Message}"); }
        finally
        {
            _memberSwitchDialogOpen = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task<string[]> SwitchMemberPeersAsync(MemberSwitchSource source, AssistConfig config, MemberSwitchPeer[] peers,
        MemberBindingTarget selectedMember, RoomSwitchCompletion selected, bool online, TaskPolicySyncService sync, CancellationToken ct)
    {
        var senderName = config.PlayerName;
        var relayUid = "web_logviewer_" + Guid.NewGuid().ToString("N");
        // 本机也在批次内时，原登录连接将离房。独立旁观连接只承接这次批量请求和回执。
        await using var relay = peers.Any(p => p.Local) && peers.Any(p => !p.Local && p.Online && p.Address.HasIdentity)
            ? new SignalRClient() : null;
        if (relay is not null)
        {
            try
            {
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connect.CancelAfter(TimeSpan.FromSeconds(12));
                await relay.ConnectAsync(source.Server, source.Room, config.ControlRoomPassword, relayUid, senderName, [],
                    isRemote: true, bypassSystemProxy: config.BypassSystemProxy, cancellationToken: connect.Token);
                if (!relay.IsControlRoomReady || !IsMemberSwitchSourceCurrent(source, config))
                    return ["原房间连接已变化，未提交切房"];
                sync = new(async cmd =>
                {
                    if (!relay.IsControlRoomReady) return false;
                    await relay.SendRemoteCommandAsync(cmd);
                    return true;
                }, () => relayUid, () => senderName);
                relay.OnRemoteCommand += cmd => sync.TryComplete(cmd.CommandId, cmd);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return ["无法建立原房间的批量回执连接，未提交切房"]; }
        }

        async Task<(MemberSwitchPeer Peer, RoomSwitchCompletion? Room, string? Error)> PrepareAsync(MemberSwitchPeer peer)
        {
            if (!peer.Online) return (peer, null, "助手未连接，未切房");
            if (!peer.Address.HasIdentity) return (peer, null, "无法确认执行端身份，未切房");
            if (peer.Address == selectedMember) return (peer, selected, null);
            RoomSwitchCompletion[]? choices;
            try
            {
                choices = peer.Local ? MemberRoomSwitchChoices(config, source.ProfileId)
                    : (await sync.RequestMemberRoomSwitchAsync(peer.Address, ct: ct)).Choices;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { choices = null; }
            if (choices is null) return (peer, null, "未确认执行端房间列表，未切房");
            var matches = choices.Where(choice => choice.TargetRoomCode == selected.TargetRoomCode
                && RoomServerAddress.Same(choice.TargetServerUrl, selected.TargetServerUrl)).ToArray();
            return matches is [var match] ? (peer, match, null) : (peer, null, "找不到唯一可用的目标房间档案，未切房");
        }

        async Task<string> SubmitAsync((MemberSwitchPeer Peer, RoomSwitchCompletion? Room, string? Error) work)
        {
            var (peer, room, error) = work;
            var name = string.IsNullOrWhiteSpace(peer.Name) ? peer.Address.Uid : peer.Name;
            if (room is null) return $"{name}：{error}";
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (peer.Local) budget.CancelAfter(TimeSpan.FromSeconds(90));
                var result = peer.Local
                    ? await ExecuteMemberRoomSwitchAsync(config, source.Context!, room, online, Guid.NewGuid().ToString("N"), budget.Token)
                    : await sync.RequestMemberRoomSwitchAsync(peer.Address with { ProfileId = room.SourceProfileId }, room, online, ct);
                return $"{name}：{result.Message}";
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return $"{name}：无法确认切房结果，请核对执行端当前房间";
            }
        }

        // 冻结原房间成员，先读齐各执行端档案，再发切房。发起端本机最后离开原房间。
        var prepared = await Task.WhenAll(peers.Select(PrepareAsync));
        if (!IsMemberSwitchSourceCurrent(source, config)) return ["原房间连接已变化，未提交切房"];
        return await Task.WhenAll(prepared.OrderBy(work => work.Peer.Local).Select(SubmitAsync));
    }

    private async Task HandleMemberRoomSwitchCommandAsync(SignalRClient source, RemoteCommand cmd)
    {
        if (_disposing || _config is not { ObserverMode: false, StandaloneMode: false } config
            || !ReferenceEquals(source, _signalRClient) || cmd.ExpiresAtUtc is not { } expiry || expiry <= DateTimeOffset.UtcNow
            || string.IsNullOrWhiteSpace(cmd.SenderUid) || !Guid.TryParseExact(cmd.CommandId, "N", out _)
            || GetAssistantRoomIdentity() is not { } context) return;
        var binding = MemberBindingTarget.ForExecutor(config);
        if (GetRemoteParam(cmd.Params, TaskPolicySyncService.MemberRoomSwitchField) is not { Length: > 0 and < 8192 } json) return;
        MemberRoomSwitchRequest? request;
        try { request = JsonSerializer.Deserialize<MemberRoomSwitchRequest>(json); }
        catch (JsonException) { return; }
        if (request is null || !binding.AcceptsRequest(cmd, requireProfile: request.Room is not null)) return;
        var originalServer = source.CurrentServerUrl;
        var originalPassword = config.ControlRoomPassword;
        var originalName = config.PlayerName;
        var bypass = config.BypassSystemProxy;
        bool ExecutorStillOwnsReply() => !_disposing && ReferenceEquals(config, _config)
            && !config.ObserverMode && !config.StandaloneMode && config.PlayerUid == binding.Uid
            && config.ClientInstanceId == binding.InstanceId;
        bool OriginalReplyRouteIsCurrent() => ExecutorStillOwnsReply() && ReferenceEquals(source, _signalRClient)
            && context == GetAssistantRoomIdentity() && MemberBindingTarget.ForExecutor(config) == binding;
        MemberRoomSwitchReply result;
        if (request.Room is null)
            result = new("ok", "", MemberRoomSwitchChoices(config, binding.ProfileId));
        else
        {
            foreach (var old in _memberSwitchRequests.Where(p => p.Value <= DateTimeOffset.UtcNow).ToArray())
                _memberSwitchRequests.Remove(old.Key);
            if (!_memberSwitchRequests.TryAdd((cmd.SenderUid, cmd.CommandId), expiry)) return;
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            result = await ExecuteMemberRoomSwitchAsync(config, context, request.Room, request.Online, cmd.CommandId, budget.Token);
            AddLog($"[成员切房] {result.Message}");
        }

        var reply = TaskPolicyReply(cmd, "task_policy.data", new()
        {
            ["ok"] = result.Status == "ok" ? "true" : "false",
            [TaskPolicySyncService.MemberRoomSwitchField] = JsonSerializer.Serialize(result)
        }, binding);
        reply.SenderUid = binding.Uid;
        // 重连可能复用同一个 SignalRClient；目录仅能从原连接回送，不能从新入房代次回复。
        if (OriginalReplyRouteIsCurrent())
        {
            await source.SendRemoteCommandAsync(reply);
            return;
        }
        // 切换或重连后，只有已提交的切房请求可用冻结的原房凭据回送终态。旁观端不注册执行成员。
        if (request.Room is null || !ExecutorStillOwnsReply()) return;
        await using var relay = new SignalRClient();
        using var reconnect = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await relay.ConnectAsync(originalServer, binding.RoomCode, originalPassword, binding.Uid, originalName, [],
            isRemote: true, bypassSystemProxy: bypass, cancellationToken: reconnect.Token);
        if (relay.IsControlRoomReady && ExecutorStillOwnsReply()) await relay.SendRemoteCommandAsync(reply);
    }

    private async Task<MemberRoomSwitchReply> ExecuteMemberRoomSwitchAsync(AssistConfig config, string context,
        RoomSwitchCompletion room, bool online, string requestId, CancellationToken ct)
    {
        if (_memberSwitchExecuting || RoomSwitchHasPendingRequest || context != GetAssistantRoomIdentity())
            return new("rejected", "执行端房间连接或切换状态已变化，未提交切房");
        if (!IsExecutorMode || config.ActiveRoomProfileId != room.SourceProfileId || !room.MatchesSource(config)
            || !room.MatchesTarget(config) || room.HasPostAction || room.SourceRoomCode != RoomCode
            || !RoomServerAddress.Same(room.SourceServerUrl, config.ServerUrl))
            return new("rejected", "执行端原房间或目标房间档案已变化，未提交切房");
        _memberSwitchExecuting = true;
        var stop = Volatile.Read(ref _tailSwitchStopGeneration);
        var switched = false;
        try
        {
            var stopGuard = await CaptureManualRoomSwitchStopGuardAsync(ct);
            async Task Verify(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (_disposing || !ReferenceEquals(config, _config) || !IsExecutorMode
                    || stop != Volatile.Read(ref _tailSwitchStopGeneration) || !room.MatchesTarget(config))
                    throw new OperationCanceledException("已停止或执行端房间设置已变化", token);
                if (stopGuard is not null) await stopGuard(token);
            }
            await Verify(ct);
            var result = await SwitchAssistantRoomCoreAsync(room.TargetProfileId, Verify, context, ct,
                requestIdentity: requestId, preemptSourceBatch: true, restoreTargetBatchInBackground: !online);
            if (!result.Success) return new(result.Unknown ? "unknown" : "rejected", result.Message);
            switched = true;
            if (!online) return new("ok", $"已切换到「{room.TargetName}」");
            if (result.Identity is null || result.Identity != GetAssistantRoomIdentity() || _signalRClient is not { } target)
                return new("partial", $"已切换到「{room.TargetName}」，目标房间连接已变化，未提交上线");
            await target.RestoreCoordinatedAuthorityAsync(ct);
            var registration = await ExecuteFlowRoomActionAsync(new(null, null, true, result.Identity), Verify, ct);
            return new(registration.Success ? "ok" : registration.Unknown ? "unknown" : "partial",
                $"已切换到「{room.TargetName}」，{registration.Message}");
        }
        catch (OperationCanceledException)
        {
            return switched ? new("partial", "已切房，上线已取消或等待超时") : new("rejected", "切房已取消或等待超时");
        }
        catch (Exception ex)
        {
            AddLog($"[成员切房] 请求 {requestId} 异常：{ex.Message}");
            return new("unknown", switched ? "已切房，上线结果待核对" : "切房结果待核对");
        }
        finally { _memberSwitchExecuting = false; }
    }
}
