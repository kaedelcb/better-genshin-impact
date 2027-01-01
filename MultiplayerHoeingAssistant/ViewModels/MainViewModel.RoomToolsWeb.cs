using System.Security.Cryptography;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private sealed record WebRoomToolRequest(string RoomCode, string Action, string? Day, string[]? Targets);

    private async Task<RemoteCenterReply> ExecuteWebRoomToolAsync(string requestId, RemoteCenterRequest request,
        Func<bool> stillAuthorized)
    {
        using var effect = TryEnterAssistantRoomEffect();
        if (effect is null || !stillAuthorized() || _config is not { ActiveRoomProfile: { } profile } config
            || IsStandaloneMode || _signalRClient is not { IsControlRoomReady: true } client || client.CurrentRoomCode != profile.RoomCode)
            return RemoteCenterReply.Rejected("请连接原执行端的联机房间后重试");
        var context = client.DesktopControlContext;
        bool Current() => stillAuthorized() && ReferenceEquals(_config, config) && ReferenceEquals(config.ActiveRoomProfile, profile)
            && ReferenceEquals(_signalRClient, client) && client.IsControlRoomReady && client.DesktopControlContext == context
            && client.CurrentRoomCode == profile.RoomCode && !RoomSwitchBlocksRoomOperations;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var token = budget.Token;
        var write = request.Operation.EndsWith(".run", StringComparison.Ordinal);
        var input = write ? Decode<WebRoomToolRequest>(request.PayloadJson) : null;
        if (input != null && input.RoomCode != profile.RoomCode)
            return RemoteCenterReply.Rejected("执行端房间已变化，未发送操作");
        if (request.Operation.StartsWith("room.logs.", StringComparison.Ordinal))
        {
            var list = await client.ListBackupsAsync(token);
            if (!Current()) return RemoteCenterReply.Rejected("原执行端连接已变化");
            if (!write) return RemoteCenterReply.Ok(new { profile.RoomCode, list.Day,
                CanUpload = list.CanUpload && client.LogSegments != null, CanNotify = list.CanNotifyMembers });
            if (input?.Day != list.Day) return RemoteCenterReply.Rejected("服务器备份日期已变化，请重新读取");
            if (input.Action == "upload" && list.CanUpload && client.LogSegments != null)
            {
                var message = await client.UploadBackupAsync(list.Day);
                return Current() ? RemoteCenterReply.Ok(message: message) : RemoteCenterReply.Unknown(requestId, "原房间连接变化，请在原房间核对备份结果");
            }
            if (input.Action == "notify" && list.CanNotifyMembers)
            {
                var count = await client.NotifyBackupAsync(list.Day, token);
                return Current() ? RemoteCenterReply.Ok(message: count == 0 ? "没有可通知的执行端或启动器" : $"已通知 {count} 个执行端和启动器；上传结果待确认")
                    : RemoteCenterReply.Unknown(requestId, "原房间连接变化，请核对通知结果");
            }
            return RemoteCenterReply.Rejected("本房间未授权此备份操作");
        }

        var current = await client.ManageHolderLaunchAsync(new(profile.RoomCode, "read", Managed: true), token);
        if (!Current() || !current.Accepted || !current.SupportsManagement)
            return RemoteCenterReply.Rejected(current.Message ?? "原房间暂不支持小号管理");
        var registeredBindings = current.Settings?.Bindings ?? [];
        var bindings = registeredBindings.Select(x => x.Uid).ToHashSet(StringComparer.Ordinal);
        var holderRevision = Convert.ToHexString(HMACSHA256.HashData(RoomProfilesRevisionKey,
            JsonSerializer.SerializeToUtf8Bytes(new { profile.Id, profile.RoomCode, context, config.ClientInstanceId,
                RequestScope = requestId[..(requestId.LastIndexOf('-') + 1)], Bindings = registeredBindings.OrderBy(x => x.Uid, StringComparer.Ordinal) })));
        if (write && request.ExpectedRevision != holderRevision)
            return RemoteCenterReply.Rejected("小号名单、设备绑定或原连接已变化，请刷新后再操作");
        if (!write)
        {
            return RemoteCenterReply.Ok(new { profile.RoomCode, Rows = bindings.OrderBy(x => x).Select(uid => new
            {
                Uid = uid,
                Name = Members.FirstOrDefault(m => m.PlayerUid == uid)?.PlayerName ?? uid,
                Status = current.Rows?.FirstOrDefault(r => r.Uid == uid)?.Status,
                Detail = current.Rows?.FirstOrDefault(r => r.Uid == uid)?.Detail
            }).ToArray() }, holderRevision);
        }
        if (input?.Action is not ("start" or "stop" or "cancelStart" or "cancelStop")
            || input.Targets is not { Length: > 0 and <= 50 } targets
            || targets.Distinct(StringComparer.Ordinal).Count() != targets.Length || targets.Any(uid => !bindings.Contains(uid)))
            return RemoteCenterReply.Rejected("请重新选择已绑定的小号");
        var single = targets.Length == 1;
        var result = await client.ManageHolderLaunchAsync(new(profile.RoomCode, input.Action,
            Uid: single ? targets[0] : null, Uids: single ? null : targets, Managed: true), token);
        if (!Current()) return RemoteCenterReply.Unknown(requestId, "连接已变化，小号操作结果待确认");
        if (!result.Accepted) return RemoteCenterReply.Rejected(result.Message ?? "服务器未受理");
        return RemoteCenterReply.Ok(message: (result.Message ?? "服务端已受理") + "；是否完成请刷新小号状态。");
    }
}
