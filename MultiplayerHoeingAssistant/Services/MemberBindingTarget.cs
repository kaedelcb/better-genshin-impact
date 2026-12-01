using System.Text.Json;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>成员卡打开时冻结的执行端地址；ProfileId 只能由这台执行端的定向读取补全。</summary>
internal sealed record MemberBindingTarget(string Uid, string InstanceId, string MachineId, string RoomCode, string ProfileId = "")
{
    internal const string VersionField = "memberBindingVersion", MachineField = "memberBindingMachineId",
        ProfileField = "memberBindingProfileId", ChoicesField = "roomSwitchChoices", Version = "1";
    internal bool HasIdentity => !string.IsNullOrWhiteSpace(Uid) && !string.IsNullOrWhiteSpace(InstanceId)
        && !string.IsNullOrWhiteSpace(MachineId) && !string.IsNullOrWhiteSpace(RoomCode);

    internal static MemberBindingTarget ForExecutor(AssistConfig config) => new(config.PlayerUid, config.ClientInstanceId,
        HostMachineIdentity.Current, config.EffectiveRoomCode, config.ActiveRoomProfileId);

    // RoomCode 属于投递通道；执行端自己的服务器地址和档案 ID 来自其磁盘，不能采用监控端的同名档案。
    internal void Address(RemoteCommand command, bool requestCatalog = false)
    {
        command.RoomCode = RoomCode;
        if (!string.IsNullOrWhiteSpace(InstanceId)) command.TargetInstanceId = InstanceId;
        if (!HasIdentity || (!requestCatalog && ProfileId.Length == 0)) return;
        command.Params ??= new();
        command.Params[VersionField] = Version;
        command.Params[MachineField] = MachineId;
        if (ProfileId.Length > 0) command.Params[ProfileField] = ProfileId;
    }

    internal bool AcceptsRequest(RemoteCommand command, bool requireProfile)
    {
        string? Read(string key) => TaskPolicySyncService.GetStringParam(command.Params, key);
        return HasIdentity && Read(VersionField) == Version && Read(MachineField) == MachineId
            && command.TargetInstanceId == InstanceId && command.RoomCode == RoomCode
            && command.Target is [var uid] && uid == Uid
            && (Read(ProfileField) is { } expected ? expected.Length > 0 && expected == ProfileId : !requireProfile);
    }

    internal void StampReply(RemoteCommand reply)
    {
        reply.TargetInstanceId = InstanceId; // 对回执表示发送它的执行端实例，不是监控端实例。
        reply.Params![VersionField] = Version;
        reply.Params[MachineField] = MachineId;
        reply.Params[ProfileField] = ProfileId;
    }

    internal bool AcceptsReply(RemoteCommand request, RemoteCommand reply)
    {
        if (reply.Cmd != (request.Cmd == "task_policy.pull" ? "task_policy.data" : "task_policy.push_result")
            || reply.SenderUid != Uid || reply.RoomCode != RoomCode || reply.Target is not [var caller] || caller != request.SenderUid)
            return false;
        string? Read(string key) => TaskPolicySyncService.GetStringParam(reply.Params, key);
        if (Read(VersionField) == null) return ProfileId.Length == 0; // 旧端仅沿用原普通动作编辑。
        return Read(VersionField) == Version && HasIdentity && reply.TargetInstanceId == InstanceId
            && Read(MachineField) == MachineId && (ProfileId.Length == 0 || Read(ProfileField) == ProfileId || Read("ok") == "false");
    }

    internal MemberBindingTarget AdoptRoomChoices(IReadOnlyDictionary<string, string> data, out RoomSwitchCompletion[]? choices)
    {
        choices = null;
        if (!HasIdentity || data.GetValueOrDefault(VersionField) != Version || data.GetValueOrDefault(MachineField) != MachineId
            || data.GetValueOrDefault(ProfileField) is not { Length: > 0 } profile
            || data.GetValueOrDefault(ChoicesField) is not { Length: > 0 } json) return this;
        try
        {
            var rooms = JsonSerializer.Deserialize<RoomSwitchCompletion[]>(json);
            if (rooms == null || rooms.Any(r => r is null || !r.IsValid || r.HasPostAction
                    || r.SourceProfileId != profile || r.SourceRoomCode != RoomCode)
                || rooms.DistinctBy(r => r.TargetProfileId).Count() != rooms.Length) return this;
            choices = rooms;
            return this with { ProfileId = profile };
        }
        catch (JsonException) { return this; } // 损坏或未知目录不可当作已确认的空目录。
    }
}
