using System.Security.Cryptography;
using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    public sealed record MemberCardResetAddress(string RoomCode, string TargetUid, string TargetInstanceId,
        string TargetMachineId, string TargetConnectionId);
    public sealed record MemberCardResetRequest(MemberCardResetAddress Target, string ResetId, string Scope, string Revision,
        int? ExpectedGeneration = null, string? ExpectedBatchId = null, bool OnlineAfterReset = false);
    private sealed record MemberCardResetTarget(string Uid, string Name, bool Online, string InstanceId,
        string MachineId, string ConnectionId, string Role);
    private sealed record MemberCardResetChoice(string Scope, MemberCardResetTarget[] Targets, string Revision, bool Available);
    private sealed record MemberCardResetOptions(bool Purchase, MemberCardResetChoice[] Choices);
    private sealed record MemberCardResetGrant(string RequesterConnection, ControlRoomSession Requester,
        MemberCardResetRequest Request, Dictionary<string, MemberCardResetTarget> Executors);
    private readonly Dictionary<string, MemberCardResetGrant> _memberCardResetGrants = new(StringComparer.Ordinal);

    // 必须仍是确认此名单的房间会话，不能由同 UID 的其他连接复用授权。调用方持 _batchGate。
    private bool MemberCardResetRequesterMatches(string group, GatewayHandlerContext ctx, MemberCardResetGrant grant) =>
        ctx.ConnectionId == grant.RequesterConnection && ReferenceEquals(MemberCardSession(group, ctx.ConnectionId), grant.Requester)
        && IsInControlRoomOrRemote(ctx, group);

    private static bool ValidMemberCardResetAddress(MemberCardResetAddress? target) => target is not null
        && MemberCardText(target.RoomCode) && ControlRoomAuth.IsMemberUid(target.TargetUid)
        && MemberCardText(target.TargetInstanceId) && MemberCardText(target.TargetMachineId)
        && MemberCardText(target.TargetConnectionId);

    public object ReadMemberCardResetOptions(GatewayHandlerContext ctx, MemberCardResetAddress? target)
    {
        lock (_batchGate)
        {
            if (!ValidMemberCardResetAddress(target) || CaptureMemberCardResetOptions(ctx, target!) is not { } options)
                return MemberCardError("member_reset_target_changed", "原房间连接、成员机器或实例已变化，未读取");
            return new { success = true, options.Purchase, options.Choices };
        }
    }

    public async Task<object> ApplyMemberCardResetAsync(GatewayHandlerContext ctx, MemberCardResetRequest? request)
    {
        if (request is null || !ValidMemberCardResetAddress(request.Target) || !MemberCardText(request.ResetId)
            || !request.ResetId.StartsWith("reset_", StringComparison.Ordinal) || request.ResetId.Length <= 6
            || !request.ResetId[6..].All(char.IsAsciiLetterOrDigit) || !MemberCardText(request.Revision)
            || request.Scope is not ("member" or "mains" or "holders" or "all"))
            return MemberCardError("member_reset_invalid", "重置的成员、范围或确认身份无效，未执行重置");
        Task<CoordinatedBatchResetResult> pending;
        lock (_batchGate)
        {
            var choice = CaptureMemberCardResetOptions(ctx, request.Target)?.Choices.FirstOrDefault(c => c.Scope == request.Scope);
            if (choice is null || !choice.Available || choice.Revision != request.Revision)
                return MemberCardError("member_reset_scope_changed", "原房间、成员或角色名单已变化，未执行重置；请重新确认");
            var group = "CTRL_" + request.Target.RoomCode;
            var resetKey = group + "\0" + request.ResetId;
            if (_processedResetResults.TryGetValue(resetKey, out var previous))
            {
                if (_memberCardResetGrants.TryGetValue(resetKey, out var issued) && issued.Request == request
                    && MemberCardResetRequesterMatches(group, ctx, issued)) return previous;
                return MemberCardError("member_reset_id_conflict", "重置编号已用于其他请求，未执行重置；请重新确认");
            }
            var grant = new MemberCardResetGrant(ctx.ConnectionId, _controlRoomSessions[ctx.ConnectionId], request,
                choice.Targets.Where(t => t.Online).ToDictionary(t => t.Uid, StringComparer.Ordinal));
            // 名单校验和批次授权共锁。旧批次清理与网页实时投递分别使用原执行端和原连接，不能重新按 UID 授权。
            pending = ResetCoordinatedBatchCoreAsync(ctx, request.ResetId, choice.Targets.Select(t => t.Uid).ToArray(),
                request.ExpectedGeneration, request.ExpectedBatchId, request.OnlineAfterReset, grant);
        }
        try { return await pending; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "网页成员重置授权未确认：房间={Room}，重置编号={ResetId}", request.Target.RoomCode, request.ResetId);
            return new { status = "unknown" };
        }
    }

    private async Task<string?> SendMemberCardResetAsync(GatewayHandlerContext ctx, string group, string connectionId,
        RemoteCommand command, MemberCardResetGrant grant)
    {
        // 同一传输连接可以重新登记。复核后在连接门内开始定向投递，不向替换连接改投。
        var gate = ControlConnectionGate(connectionId);
        await gate.WaitAsync();
        try
        {
            Task send;
            string uid;
            lock (_batchGate)
            {
                if (command.ExpiresAtUtc <= _roomManager.ControlUtcNow || !MemberCardResetRequesterMatches(group, ctx, grant)
                    || !ReferenceEquals(_memberCardResetGrants.GetValueOrDefault(group + "\0" + command.CommandId), grant)
                    || !MatchesResetCommandExecutor(group, connectionId, command, out uid, out var independent)
                    || !grant.Executors.TryGetValue(uid, out var target) || target.ConnectionId != connectionId
                    || !MemberCardExecutorMatches(group, uid, target.InstanceId, target.MachineId, connectionId, uniqueUid: true))
                    return null;
                var outgoing = new RemoteCommand
                {
                    RoomCode = command.RoomCode, Cmd = command.Cmd, Sender = command.Sender, SenderUid = command.SenderUid,
                    Target = [uid], TargetInstanceId = target.InstanceId, CommandId = command.CommandId,
                    Timestamp = command.Timestamp, ExpiresAtUtc = command.ExpiresAtUtc, Params = new(command.Params!)
                };
                if (independent) outgoing.Params["batchId"] = "";
                send = SendCommandInRoomAsync(group, connectionId, outgoing);
            }
            await send;
            return uid;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "网页成员重置投递未确认：resetId={ResetId}, connectionId={ConnectionId}", command.CommandId, connectionId);
            return null;
        }
        finally { gate.Release(); }
    }

    // Caller holds _batchGate. The web observer can read only the actual source room and may not
    // impersonate a registered PC, fetch owner settings, or infer role membership from member names.
    private MemberCardResetOptions? CaptureMemberCardResetOptions(GatewayHandlerContext ctx, MemberCardResetAddress target)
    {
        var group = "CTRL_" + target.RoomCode;
        var caller = MemberCardSession(group, ctx.ConnectionId);
        if (caller is null || !IsInControlRoomOrRemote(ctx, group)
            || _roomManager.GetControlRoomGroupOrRemote(ctx.ConnectionId) != group
            || !MemberCardExecutorMatches(group, target.TargetUid, target.TargetInstanceId, target.TargetMachineId,
                target.TargetConnectionId, uniqueUid: true)) return null;

        var players = _roomManager.GetControlRoomPlayers(group);
        var registration = _controlRoomAuth.GetPurchaseRoom(target.RoomCode);
        var purchase = registration.Settings is not null || !registration.ExplicitlyDisabled && players.Any(HasActualPurchaseBinding);
        string[] mains = [], holders = [];
        if (registration.Settings is { } settings)
        {
            var active = GetPurchaseRuntime(group, readOnly: true)?.State.Snapshot();
            if (active is { Started: true, Ended: false })
            {
                mains = active.Mains.Select(m => m.Uid).ToArray();
                holders = active.Holders.Select(h => h.Uid).ToArray();
            }
            else if (!_purchaseReadErrors.ContainsKey(group) && settings.HolderUids is not null
                && TryPurchaseRoles(registration.Uids, settings, out var configuredMains, out var configuredHolders))
            {
                mains = configuredMains;
                holders = configuredHolders;
            }
        }
        string Role(string uid) => mains.Contains(uid, StringComparer.Ordinal) ? "main"
            : holders.Contains(uid, StringComparer.Ordinal) ? "holder" : "";

        MemberCardResetTarget ReadTarget(string uid)
        {
            var matching = players.Where(p => p.PlayerUid == uid).ToArray();
            var online = matching.Where(p => p.Online).ToArray();
            var name = (online.FirstOrDefault() ?? matching.FirstOrDefault())?.PlayerName;
            return new(uid, string.IsNullOrWhiteSpace(name) ? uid : name, online.Length > 0,
                online is [var one] ? one.ClientInstanceId : "", online.Length == 1 ? online[0].MachineId : "",
                online.Length == 1 ? online[0].ConnectionId : "", Role(uid));
        }

        MemberCardResetChoice Choice(string scope, IEnumerable<string> uids)
        {
            var targets = uids.Where(ControlRoomAuth.IsMemberUid).Distinct(StringComparer.Ordinal).Select(ReadTarget).ToArray();
            var available = targets.Length > 0 && targets.All(t => !_controlRoomAuth.IsBlocked(t.Uid)
                && (!t.Online || MemberCardText(t.InstanceId) && MemberCardText(t.MachineId) && MemberCardText(t.ConnectionId)
                    && MemberCardExecutorMatches(group, t.Uid, t.InstanceId, t.MachineId, t.ConnectionId, uniqueUid: true)));
            var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                target, scope, purchase, registration.RoomType,
                Targets = targets.OrderBy(t => t.Uid, StringComparer.Ordinal)
                    .Select(t => new { t.Uid, t.Online, t.InstanceId, t.MachineId, t.ConnectionId, t.Role })
            })));
            return new(scope, targets, revision, available);
        }

        var choices = new List<MemberCardResetChoice> { Choice("member", [target.TargetUid]) };
        // The web room book's secondary connection uses web_logviewer_, while PC log viewers use log_viewer_.
        if (!caller.PlayerUid.StartsWith("web_logviewer_", StringComparison.Ordinal) && !ControlRoomAuth.IsLogViewerUid(caller.PlayerUid))
        {
            if (purchase)
            {
                if (mains.Length > 0 && holders.Length > 0)
                    choices.AddRange([Choice("mains", mains), Choice("holders", holders), Choice("all", mains.Concat(holders))]);
            }
            else choices.Add(Choice("all", registration.RoomType == ControlRoomType.Pot ? registration.Uids
                : players.Where(p => p.Online).Select(p => p.PlayerUid)));
        }
        return new(purchase, choices.ToArray());
    }
}
