using System.Security.Cryptography;
using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MemberAvatarCatalog = BgiCoordinatorServer.Models.MemberAvatarCatalog;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private const string DefaultWebAvatarRing = "#8FC1E8";
    private const int WebAvatarBase64Length = (MemberAvatarCatalog.PixelBytes + 2) / 3 * 4;
    private readonly SemaphoreSlim _webMemberAvatarSaveGate = new(1, 1);
    private sealed record WebMemberAvatarChange(string? RoomCode, string? TargetUid, string? Id, string? Pixels, string? Ring);

    private static bool IsWebAvatarMember(string? uid) => uid is { Length: > 0 and <= 128 }
        && uid == uid.Trim() && !uid.Any(char.IsControl)
        && !uid.StartsWith("web_", StringComparison.Ordinal) && !uid.StartsWith("log_viewer_", StringComparison.Ordinal);

    private async Task<RemoteCenterReply> ExecuteWebMemberAvatarAsync(string requestId, RemoteCenterRequest request,
        Func<bool> stillAuthorized)
    {
        var save = request.Operation == "room.avatar.save";
        if (!save && request.Operation != "room.avatar.get") return RemoteCenterReply.Rejected("不支持的头像操作");
        if (_disposing || !IsExecutorMode || IsStandaloneMode || !stillAuthorized()
            || string.IsNullOrWhiteSpace(request.ExpectedMachineId) || request.ExpectedMachineId != HostMachineIdentity.Current
            || _config is not { ActiveRoomProfile: { } profile } config || string.IsNullOrWhiteSpace(request.TargetInstanceId)
            || request.TargetInstanceId != config.ClientInstanceId || !IsWebAvatarMember(config.PlayerUid))
            return RemoteCenterReply.Rejected("原网页授权或执行端未确认，请重新选择");

        using var effect = TryEnterAssistantRoomEffect();
        var room = RoomCode;
        if (effect is null || string.IsNullOrEmpty(room) || profile.RoomCode != room
            || _signalRClient is not { IsControlRoomReady: true } client || client.CurrentRoomCode != room
            || !RoomServerAddress.TryNormalize(client.CurrentServerUrl, out var server)
            || !RoomServerAddress.Same(server, config.ServerUrl))
            return RemoteCenterReply.Rejected("未确认原执行端的活动房间，请连接后重试");
        if (!client.SupportsMemberAvatars)
            return RemoteCenterReply.Rejected("当前协调服务器尚不支持头像同步");

        var (ownerUid, instanceId, profileId, connection) = (config.PlayerUid, config.ClientInstanceId,
            config.ActiveRoomProfileId, client.DesktopControlContext);
        bool Current() => !_disposing && IsExecutorMode && !IsStandaloneMode && !RoomSwitchBlocksRoomOperations
            && ReferenceEquals(_config, config) && config.PlayerUid == ownerUid && config.ClientInstanceId == instanceId
            && config.ActiveRoomProfileId == profileId && ReferenceEquals(config.ActiveRoomProfile, profile)
            && RoomCode == room && profile.RoomCode == room && ReferenceEquals(_signalRClient, client)
            && client.IsControlRoomReady && client.SupportsMemberAvatars && client.CurrentRoomCode == room
            && client.DesktopControlContext == connection && client.DesktopControlUid == ownerUid
            && RoomServerAddress.Same(server, client.CurrentServerUrl) && RoomServerAddress.Same(server, config.ServerUrl)
            && stillAuthorized();

        WebMemberAvatarChange? change = null;
        byte[]? pixels = null;
        string? ring = null;
        if (save)
        {
            // JSON 层可能转义 Base64 字符；先限制整体大小，再核验实际的像素数量。
            if (request.ExpectedRevision is not { Length: 64 }
                || request.PayloadJson is not { Length: > 0 and <= WebAvatarBase64Length * 6 + 4096 })
                return RemoteCenterReply.Rejected("请重新读取原房间成员头像，再保存有效图片");
            try { change = Decode<WebMemberAvatarChange>(request.PayloadJson); }
            catch (JsonException) { return RemoteCenterReply.Rejected("头像请求格式无效，未提交"); }
            if (change.RoomCode != room || !IsWebAvatarMember(change.TargetUid))
                return RemoteCenterReply.Rejected("原房间或目标成员未确认，未提交");
            if (change.Id == "custom")
            {
                if (change.Pixels is not { Length: WebAvatarBase64Length }
                    || change.Ring is not null && !MemberAvatarCatalog.ValidRing(change.Ring))
                    return RemoteCenterReply.Rejected("自定义头像像素或描边无效，请重新裁剪");
                pixels = new byte[MemberAvatarCatalog.PixelBytes];
                if (!Convert.TryFromBase64String(change.Pixels, pixels, out var count) || count != pixels.Length)
                    return RemoteCenterReply.Rejected("自定义头像像素无效，请重新裁剪");
                ring = change.Ring ?? DefaultWebAvatarRing;
            }
            else if (change.Pixels is not null || change.Ring is not null
                || change.Id != "" && (change.Id is not { Length: 8 } || MemberAvatarCatalog.Find(change.Id) is null))
                return RemoteCenterReply.Rejected("请选择角色头像、已裁剪的自定义图片或恢复默认");

            if (!_webMemberAvatarSaveGate.Wait(0))
                return RemoteCenterReply.Rejected("本执行端正在保存另一头像；本次未提交，请重新读取后操作");
        }

        try
        {
            if (!Current()) return RemoteCenterReply.Rejected("原房间连接已变化，未提交");
            ControlRoomPlayersUpdate? snapshot;
            using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
            {
                try { snapshot = await client.ReadRoomSnapshotAsync(budget.Token); }
                catch (Exception) { return RemoteCenterReply.Rejected("未能读取原房间成员头像，未提交"); }
            }
            if (!Current() || snapshot is not { Full: true, Players: { } players }
                || players.Count(p => p.PlayerUid == ownerUid && p.ClientInstanceId == instanceId
                    && p.MachineId == HostMachineIdentity.Current && p.Online && !string.IsNullOrEmpty(p.ConnectionId)) != 1)
                return RemoteCenterReply.Rejected("未确认原活动房间中的本人执行端，未提交");

            // 头像在协调服务器按 UID 共用；只投影原房间的真实成员，不透出房间凭据或原始成员对象。
            var members = players.Where(p => IsWebAvatarMember(p.PlayerUid)).ToLookup(p => p.PlayerUid, StringComparer.Ordinal);
            ControlRoomPlayer Primary(IEnumerable<ControlRoomPlayer> rows) => rows.OrderByDescending(p => p.Online)
                .ThenBy(p => p.ConnectionId, StringComparer.Ordinal).First();
            string Revision(IEnumerable<ControlRoomPlayer> rows, ControlRoomPlayer member)
                => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    room, server, profileId, connection, member.PlayerUid, member.Avatar,
                    sessions = rows.OrderBy(p => p.ConnectionId, StringComparer.Ordinal)
                        .ThenBy(p => p.ClientInstanceId, StringComparer.Ordinal)
                        .Select(p => new { p.Online, p.ClientInstanceId, p.MachineId, p.ConnectionId }).ToArray()
                })));

            if (change is null)
            {
                var catalog = MemberAvatarCatalog.Choices.Select(a => new { a.Id, a.Name, a.EnglishName, a.Ring }).ToArray();
                return RemoteCenterReply.Ok(new
                {
                    RoomCode = room, ServerUrl = server, OwnerUid = ownerUid, MemberAvatarCatalog.Size, Catalog = catalog,
                    Members = members.Select(rows =>
                    {
                        var member = Primary(rows);
                        return new
                        {
                            Uid = member.PlayerUid, Name = member.PlayerName, member.Online,
                            AvatarId = member.Avatar?.Id, Ring = member.Avatar?.Ring, Revision = Revision(rows, member)
                        };
                    }).ToArray()
                });
            }

            if (!members.Contains(change.TargetUid!))
                return RemoteCenterReply.Rejected("目标成员已不在原活动房间，未提交");
            var target = members[change.TargetUid!];
            if (request.ExpectedRevision != Revision(target, Primary(target)))
                return RemoteCenterReply.Rejected("原成员身份或头像已变化，请重新读取后再修改；未提交");
            if (!Current()) return RemoteCenterReply.Rejected("原网页授权或房间连接已变化，未提交");

            try { await client.SetMemberAvatarAsync(room, change.TargetUid!, change.Id!, pixels, ring); }
            catch (Exception)
            {
                // 原生方法的异常不区分传输故障和未确认的服务端结果，不能据此自动重发。
                return RemoteCenterReply.Unknown(requestId, "未确认头像保存结果，请重新读取原房间头像核对；不会自动重发");
            }
            return Current()
                ? RemoteCenterReply.Ok(new { RoomCode = room, change.TargetUid }, message: "协调服务器已确认保存头像")
                : RemoteCenterReply.Unknown(requestId, "原房间连接或授权已变化，请核对原头像保存结果；不会自动重发");
        }
        finally { if (save) _webMemberAvatarSaveGate.Release(); }
    }
}
