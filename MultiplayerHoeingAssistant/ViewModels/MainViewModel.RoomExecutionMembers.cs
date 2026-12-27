using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private readonly HashSet<string> _memberSettingsRequests = [];
    // 成员请求的内容是网关中的 JSON 字符串，不嵌入 HTML。保留中文线路名，避免每个字扩成六个字符。
    private static readonly JsonSerializerOptions RouteRequestOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string SerializeMemberChange(RoomExecutionChange change) => change.Changes.Count > 64
        ? JsonSerializer.Serialize(change, RouteRequestOptions) : JsonSerializer.Serialize(change);

    private void WireRoomExecutionSettings(SignalRClient client)
    {
        client.MemberSettingsReceived += env =>
        {
            if (!ReferenceEquals(client, _signalRClient)) return;
            if (env.Name == "execution.settings.changed")
            {
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    if (ReferenceEquals(client, _signalRClient) && client.IsControlRoomReady && env.GetString("roomCode") == RoomCode)
                        RoomSettingsChanged?.Invoke();
                });
                return;
            }
            if (env.Name != "execution.member.requested" || !IsExecutorMode) return;
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() => ObserveOnlineTask(ReceiveMemberSettingsAsync(client, env), "成员配置请求"));
        };
    }

    private async Task<RoomExecutionResult> TransferMemberSettingsAsync(AssistantRoomProfile profile, RoomExecutionQuery query,
        RoomExecutionChange? change, CancellationToken token)
    {
        if (_config is not { } config || profile.Id != config.ActiveRoomProfileId || _signalRClient is not { IsControlRoomReady: true } client)
            throw new InvalidOperationException("请先连接成员所在房间");
        var member = Members.SingleOrDefault(m => m.IsActiveRoomMember && m.PlayerUid == query.Uid && m.Online);
        if (member == null || string.IsNullOrWhiteSpace(member.ClientInstanceId) || string.IsNullOrWhiteSpace(member.MachineId))
            throw new InvalidOperationException("成员离线或实例未确认，未读取个人设置");
        var context = CurrentControlContext();
        var connection = client.DesktopControlContext;
        var monitor = IsObserverMode ? (System.Windows.Application.Current?.MainWindow as MainWindow)?.ActiveMistletoe.RemoteTarget : null;
        var monitorInstance = monitor?.ClientInstanceId;
        var monitorMachine = monitor?.MachineId;
        var instance = member.ClientInstanceId;
        var machine = member.MachineId;
        void Verify()
        {
            if (!ReferenceEquals(config, _config) || CurrentControlContext() != context || !ReferenceEquals(client, _signalRClient)
                || IsObserverMode && (monitor is not { Online: true } || monitor.ClientInstanceId != monitorInstance || monitor.MachineId != monitorMachine
                    || (System.Windows.Application.Current?.MainWindow as MainWindow)?.ActiveMistletoe.RemoteTarget != monitor
                    || !monitor.ForceLocal && !RemoteCenterTargets.Contains(monitor))
                || !client.IsControlRoomReady || connection != client.DesktopControlContext || !Members.Contains(member)
                || !member.IsActiveRoomMember || !member.Online || member.ClientInstanceId != instance || member.MachineId != machine
                || query.RoomCode != RoomCode || change != null && change.Instance != instance
                || query.Receipt != null && query.Receipt.Instance != instance)
                throw new InvalidOperationException("成员或房间已变化，请重新读取");
        }
        Verify();
        var rules = await ReadRoomRulesAsync(profile, token);
        Verify();
        if (rules == null || rules.RoomType != query.RoomType) throw new InvalidOperationException("房间设置版本不支持或房型不符");
        var request = new RoomMemberSettingsRequest(change?.OperationId ?? Guid.NewGuid().ToString("N"), RoomCode,
            query.Uid, instance, machine, rules.Registration, change == null ? "read" : "save",
            change == null ? JsonSerializer.Serialize(query) : SerializeMemberChange(change));
        if (request.Payload.Length > 65536)
            return new("rejected", "本次线路修改超过成员转发上限，未发送。请缩小筛选范围后再保存。");
        var result = await client.RequestMemberSettingsAsync(request, token);
        Verify();
        if (result.Status != "ok" || result.Payload == null) return new(result.Status, result.Message ?? "执行端未确认");
        var response = JsonSerializer.Deserialize<RoomExecutionResult>(result.Payload);
        if (response is { Status: not "ok", Snapshot: null }) return response;
        if (response?.Snapshot is not { } snapshot || snapshot.InstanceId != instance || snapshot.Uid != query.Uid
            || snapshot.RoomCode != query.RoomCode || snapshot.Values.RoomType != query.RoomType
            || query.GroupName != null && snapshot.Values.Group != query.GroupName)
            throw new InvalidOperationException("成员回复与目标不匹配");
        return response;
    }

    private async Task ReceiveMemberSettingsAsync(SignalRClient client, GatewayEnvelope env)
    {
        var request = env.Get<RoomMemberSettingsRequest>("request");
        if (request == null || !DateTimeOffset.TryParse(env.GetString("until"), out var until) || until <= DateTimeOffset.UtcNow
            || _config?.ActiveRoomProfile is not { } profile || !IsExecutorMode || !ReferenceEquals(client, _signalRClient)
            || request.Room != RoomCode || request.Uid != _config.PlayerUid || request.Instance != _config.ClientInstanceId
            || request.Machine != HostMachineIdentity.Current || !_memberSettingsRequests.Add(request.Id)) return;
        if (_memberSettingsRequests.Count > 512) _memberSettingsRequests.Remove(_memberSettingsRequests.First());
        var sender = env.GetString("senderUid");
        var session = GetBoundTaskCenterClient()?.SessionId;
        var context = CurrentControlContext();
        var connection = client.DesktopControlContext;
        bool Current() => ReferenceEquals(client, _signalRClient) && client.IsControlRoomReady && IsExecutorMode && !RoomSwitchBlocksRoomOperations
            && ReferenceEquals(_config?.ActiveRoomProfile, profile) && CurrentControlContext() == context
            && client.DesktopControlContext == connection && session != null && GetBoundTaskCenterClient()?.SessionId == session
            && DateTimeOffset.UtcNow < until && !string.IsNullOrEmpty(sender) && profile.TeamUids.Contains(sender);
        RoomExecutionResult result;
        try
        {
            if (!Current() || !CanEditConfiguration) throw new InvalidOperationException("执行端未就绪或成员身份已变化");
            var rules = await ReadRoomRulesAsync(profile, CancellationToken.None);
            if (!Current() || rules?.Registration != request.Registration) throw new InvalidOperationException("房间已变化");
            var write = request.Operation == "save" ? JsonSerializer.Deserialize<RoomExecutionChange>(request.Payload) : null;
            var query = write?.Target ?? JsonSerializer.Deserialize<RoomExecutionQuery>(request.Payload);
            if (query == null || query.RoomCode != request.Room || query.Uid != request.Uid || query.RoomType != rules.RoomType
                || request.Operation == "save" && (write == null || write.OperationId != request.Id)
                || query.GroupName != null && !ReadRoomOrchestrationEdit(profile.Id).Names.Contains(query.GroupName)
                    && ReadRoomOrchestrationEdit(profile.Id).Names.Length != 0)
                throw new InvalidOperationException("仅允许操作本房已绑定的项目");
            if (!Current()) throw new InvalidOperationException("成员连接已变化");
            result = await TransferRoomExecutionAsync(profile, query, write, CancellationToken.None, Current);
            if (result.Snapshot is { } snapshot)
                result = result with { Snapshot = snapshot with { Groups = snapshot.Groups.Where(snapshot.Bindings.Contains).ToArray() } };
        }
        catch (Exception ex)
        {
            result = new("rejected", ex is InvalidOperationException ? ex.Message : "成员设置请求未通过核对");
        }
        if (!ReferenceEquals(client, _signalRClient) || !client.IsControlRoomReady || client.DesktopControlContext != connection) return;
        await client.ReplyMemberSettingsAsync(new(request.Id, request.Room, request.Uid, request.Instance, request.Machine,
            result.Status, result.Snapshot == null ? null : JsonSerializer.Serialize(result), result.Message));
    }
}
