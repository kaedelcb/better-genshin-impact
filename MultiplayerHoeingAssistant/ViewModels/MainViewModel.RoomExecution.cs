using System.Text.Json;
using System.Windows;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

internal sealed record RoomExecutionReceiptQuery(string OperationId, string Instance, string Registration, string Scope,
    string? TaskId, string ExpectedConfigRevision, BgiEpoch Epoch);
internal sealed record RoomExecutionReceipt(string OperationId, string Status, string? Revision = null);
internal sealed record RoomExecutionQuery(string RoomCode, string RoomType, string Uid, string? GroupName = null,
    RoomExecutionReceiptQuery? Receipt = null);
internal sealed record RoomExecutionTask(string TaskId, string Name, int Index, bool Enabled, Dictionary<string, string> Values);
internal sealed record RoomExecutionValues(string RoomType, string? Group, string? Revision, RoomExecutionTask[] Tasks,
    Dictionary<string, string> GroupValues, Dictionary<string, string> Defaults, string[] Strategies, bool FixedStrategyAvailable,
    Dictionary<string, string[]>? GroupOptions = null, Dictionary<string, string[]>? TaskOptions = null,
    RoomExecutionPersonal? Personal = null, Dictionary<string, string[]>? GlobalOptions = null, string? GlobalRevision = null,
    Dictionary<string, string>? Running = null, RoomExecutionReceipt? Receipt = null);
internal sealed record RoomExecutionPersonal(string Revision, string Registration, Dictionary<string, string?> Values,
    Dictionary<string, string[]> Options);
internal sealed record RoomExecutionSnapshot(string RoomCode, string Uid, string InstanceId, string[] Groups,
    string[] Bindings, RoomExecutionValues Values, string? Session = null, bool CanWrite = false, string[]? RelatedRooms = null,
    string? BindingRevision = null, string[]? AvailableGroups = null, string? RoomRegistration = null, BgiEpoch? Epoch = null);
internal sealed record RoomExecutionChange(RoomExecutionQuery Target, string Instance, string Session, string Revision,
    string? TaskId, Dictionary<string, string> Changes, string OperationId, string[] RelatedRooms, string? Registration = null, bool Global = false,
    string? BindGroup = null, bool AddNativeTask = false, string? CreateGroup = null, string? GroupRevision = null);
internal sealed record RoomExecutionResult(string Status, string Message, RoomExecutionSnapshot? Snapshot = null);

public partial class MainViewModel
{
    internal event Action? RoomSettingsChanged;

    internal async Task<RoomOrchestrationEditorWindow> PrepareExecutionActionsAsync(string profileId, Window owner)
    {
        if (IsObserverMode)
        {
            var (edit, backend) = await ReadMonitorRoomOrchestrationEditorAsync(profileId);
            return new(this, edit.Snapshot, edit.Choices, NewDarkCombo, owner, backend);
        }
        var original = ReadRoomOrchestrationEdit(profileId);
        return new(this, original, RoomSwitchCompletion.Choices(_config!, profileId), NewDarkCombo, owner);
    }

    internal async Task<RoomExecutionSnapshot> ReadRoomExecutionAsync(AssistantRoomProfile profile, RoomExecutionQuery query, CancellationToken ct)
    {
        var result = await TransferRoomExecutionAsync(profile, query, null, ct);
        return result.Snapshot ?? throw new InvalidOperationException(result.Message);
    }

    internal Task<RoomExecutionResult> SaveRoomExecutionAsync(AssistantRoomProfile profile, RoomExecutionChange change)
        => TransferRoomExecutionAsync(profile, change.Target, change, CancellationToken.None);

    private async Task<RoomExecutionResult> TransferRoomExecutionAsync(AssistantRoomProfile profile, RoomExecutionQuery query,
        RoomExecutionChange? change, CancellationToken ct, Func<bool>? authorized = null)
    {
        using var effect = TryEnterAssistantRoomEffect();
        if (effect is null || _config is not { } config || !CanEditConfiguration || _disposing)
            throw new InvalidOperationException("房间正在切换或配置不可用，请稍后重试");
        var context = CurrentControlContext();
        var server = UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile));
        var password = profile.Password;
        var room = profile.RoomCode;
        var instance = config.ClientInstanceId;
        var remoteChuanSan = IsObserverMode && query.RoomType == ControlRoomType.ChuanSan && profile.RoomCode == RoomCode;
        var active = profile.Id == config.ActiveRoomProfileId || remoteChuanSan;
        if (query.Receipt != null && change != null) throw new InvalidOperationException("回执查询不能提交设置");
        if (query.RoomCode != room || query.RoomType is not (ControlRoomType.Hoeing or ControlRoomType.Purchase or ControlRoomType.Pot or ControlRoomType.ChuanSan))
            throw new InvalidOperationException("请选择当前执行端对应的房间和成员");
        if (query.Uid != config.PlayerUid)
        {
            if (authorized != null) throw new InvalidOperationException("成员设置不得转发到其他执行端");
            if (remoteChuanSan && config.ActiveRoomProfile is { } activeProfile && activeProfile.RoomCode == room)
                return await TransferMemberSettingsAsync(activeProfile, query, change, ct);
            return await TransferMemberSettingsAsync(profile, query, change, ct);
        }
        if (IsObserverMode)
        {
            if (!active || System.Windows.Application.Current?.MainWindow is not MainWindow owner || owner.ActiveMistletoe.RemoteTarget is not { } target)
                throw new InvalidOperationException("请先在启动中心连接此房间的执行端");
            var machine = target.ForceLocal && string.IsNullOrEmpty(target.MachineId) ? HostMachineIdentity.Current : target.MachineId;
            var targetInstance = target.ClientInstanceId;
            void VerifyTarget()
            {
                ct.ThrowIfCancellationRequested();
                if (!IsObserverMode || CurrentControlContext() != context || owner.ActiveMistletoe.RemoteTarget != target
                    || target.PlayerUid != query.Uid || target.ClientInstanceId != targetInstance || !target.Online
                    || !target.ForceLocal && (target.MachineId != machine || !RemoteCenterTargets.Contains(target))
                    || !remoteChuanSan && !MatchesSavedPurchaseRoom(config, profile, server, room, password)
                    || remoteChuanSan && (RoomCode != room || !RoomServerAddress.Same(config.ServerUrl, profile.ServerUrl)))
                    throw new InvalidOperationException("目标执行端或房间已变化，请重新读取");
            }
            VerifyTarget();
            if (change != null && change.Instance != targetInstance || query.Receipt != null && query.Receipt.Instance != targetInstance)
                throw new InvalidOperationException("原执行端已变化，请重新读取");
            var reply = await RequestRemoteCenterAsync(target, change == null ? "room.execution.get" : "room.execution.save",
                change == null ? query : change, requestId: change?.OperationId, cancellationToken: ct, expectedMachineId: machine);
            VerifyTarget();
            if (reply.Status != "ok" || reply.PayloadJson == null) return new(reply.Status, reply.Message);
            var response = change == null ? new RoomExecutionResult("ok", "", JsonSerializer.Deserialize<RoomExecutionSnapshot>(reply.PayloadJson))
                : JsonSerializer.Deserialize<RoomExecutionResult>(reply.PayloadJson);
            if (response?.Snapshot is not { } result || result.InstanceId != targetInstance || result.Uid != query.Uid || result.RoomCode != room
                || result.Values.RoomType != query.RoomType || query.GroupName != null && result.Values.Group != query.GroupName)
                throw new InvalidOperationException("执行端返回的设置与所选成员或房间不符");
            return response;
        }

        var client = GetBoundTaskCenterClient();
        if (client is not { State: BgiExternalLinkState.Ready, SessionId: { } session })
            throw new InvalidOperationException("请先连接执行端的 BGI");
        if (!client.HasCapability("roomSettings.read.v1"))
            throw new InvalidOperationException("此版本 BGI 暂不支持房间执行设置读取");
        var binding = ReadRoomOrchestrationEdit(profile.Id);
        void VerifyLocal()
        {
            ct.ThrowIfCancellationRequested();
            if (authorized?.Invoke() == false || !IsExecutorMode || !ReferenceEquals(config, _config) || CurrentControlContext() != context
                || !MatchesSavedPurchaseRoom(config, profile, server, room, password) || !ReferenceEquals(client, _externalClient)
                || client.SessionId != session || client.State != BgiExternalLinkState.Ready || config.ClientInstanceId != instance
                || !ReadRoomOrchestrationEdit(profile.Id).Names.SequenceEqual(binding.Names)
                || !ReadRoomOrchestrationEdit(profile.Id).Types.SequenceEqual(binding.Types))
                throw new InvalidOperationException("房间、绑定或 BGI 连接已变化，请重新读取");
        }
        VerifyLocal();
        var info = await AssistantRoomOwnership.ReadMemberRoomAsync(server, config.PlayerUid, room, password, config.BypassSystemProxy, ct);
        VerifyLocal();
        if (info.RoomCode != room || info.Members?.Any(m => m.Uid == query.Uid) != true || info.RoomType != query.RoomType
            && !(info.RoomType == ControlRoomType.Auto && info.PurchaseSettings != null && query.RoomType == ControlRoomType.Purchase))
            throw new InvalidOperationException("房间类型或成员身份尚未确认，请刷新房间档案");
        var rotating = info.ChuanSanSettings is { } plan && !plan.MainUids.Contains(query.Uid);
        if (query.RoomType == ControlRoomType.ChuanSan && (!client.HasCapability(RoomExecutionRules.ChuanSanCapability) || info.ChuanSanSettings == null))
            throw new InvalidOperationException("此执行端暂不支持传三执行设置");
        if (rotating && (info.ChuanSanSettings!.HoldersFollow == false || query.GroupName != null))
            throw new InvalidOperationException("传三小号仅在跟跑时使用环境设置，不绑定主号配置组");
        string[] bindings = rotating ? [] : RoomOrchestrationBinding.From(binding.Names, binding.Types).Where(b => b.Type == "group").Select(b => b.Name).ToArray();
        string[] groups = [];
        string[] availableGroups = [];
        string? group = null;
        if (query.RoomType != ControlRoomType.Pot && !rotating)
        {
            var list = await client.SendCommandAsync("ext.config.list", null, TimeSpan.FromSeconds(8), ct);
            VerifyLocal();
            if (!list.Success || list.Data == null) throw new InvalidOperationException("无法读取目标配置组列表");
            var catalog = ParseConfigListData(JsonSerializer.Deserialize<JsonElement>(list.Data));
            groups = catalog.ConfigGroups.ToArray();
            var taskNames = query.RoomType == ControlRoomType.Purchase ? new[] { "狗粮团购" } : new[] { "锄地一条龙（联机）", "锄地一条龙" };
            availableGroups = groups.Where(name => catalog.ConfigGroupTasks.TryGetValue(name, out var tasks)
                && tasks.Any(taskNames.Contains)).ToArray();
            var candidates = bindings.Where(groups.Contains).Distinct().ToArray();
            if (query.RoomType == ControlRoomType.ChuanSan) candidates = candidates.Where(availableGroups.Contains).ToArray();
            group = query.GroupName ?? (candidates.Length == 1 ? candidates[0] : null);
            if (group != null && !groups.Contains(group)) throw new InvalidOperationException("配置组已变化，请重新选择");
        }
        var related = config.RoomProfiles.Where(p => p.Id != profile.Id && group != null && p.OnlineHoeingGroupNames.Contains(group))
            .Select(p => p.Name + " · " + p.RoomCode).Order(StringComparer.Ordinal).ToArray();
        var rules = await ReadRoomRulesAsync(profile, ct);
        VerifyLocal();
        var registration = rules?.RoomType == query.RoomType ? rules.Registration : null;
        var writable = (query.RoomType == ControlRoomType.Pot || rotating ? registration != null : group != null && bindings.Contains(group))
            && client.HasCapability("roomSettings.write.v1");
        var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        RoomExecutionSnapshot Wrap(RoomExecutionValues values)
        {
            if (values.RoomType != query.RoomType || values.Group != group)
                throw new InvalidOperationException("BGI 返回了不同的配置，请重新读取");
            if (!client.HasCapability("roomSettings.write.v1")) values = values with { GlobalRevision = null, GlobalOptions = null };
            return new(room, config.PlayerUid, instance, groups, bindings, values, session, writable, related,
                RoomOrchestrationEditRevision(binding), availableGroups, registration, client.ServerEpoch);
        }
        if (change == null)
        {
            var receipt = query.Receipt;
            if (receipt != null && (!client.HasCapability("roomSettings.receipt.v1") || receipt.Instance != instance
                || receipt.Registration != registration || !CoordinatedBatchLoop.SameEpoch(receipt.Epoch, client.ServerEpoch)
                || group != query.GroupName || group != null && !bindings.Contains(group)))
                throw new InvalidOperationException("原目标已变化或版本不支持回执查询，保留待核对状态");
            var response = await client.SendCommandAsync("ext.roomSettings.read", new
            {
                roomType = query.RoomType, groupName = group, registration, uid = query.Uid,
                receipt = receipt == null ? null : new { operationId = receipt.OperationId, instance, scope = receipt.Scope,
                    taskId = receipt.TaskId, expectedConfigRevision = receipt.ExpectedConfigRevision,
                    epoch = new { processId = receipt.Epoch.ProcessId, startTicksUtc = receipt.Epoch.StartTicksUtc } }
            }, TimeSpan.FromSeconds(8), ct);
            VerifyLocal();
            if (!response.Success || response.Data == null) throw new InvalidOperationException(response.ErrorMessage ?? "读取失败");
            var values = JsonSerializer.Deserialize<RoomExecutionValues>(response.Data, jsonOptions)
                ?? throw new InvalidOperationException("未读取到 BGI 设置");
            return new("ok", "", Wrap(values));
        }
        if (change.AddNativeTask)
        {
            var create = change.CreateGroup != null;
            var selectedGroup = change.CreateGroup ?? group;
            if (query.RoomType == ControlRoomType.Pot || rotating || selectedGroup == null || change.Instance != instance || change.Session != session
                || change.Global || change.Registration != null || change.TaskId != null || change.BindGroup != null
                || !client.HasCapability("roomSettings.write.v1") || client.ServerEpoch is not { } setupEpoch
                || !Guid.TryParseExact(change.OperationId, "N", out _) || !related.SequenceEqual(change.RelatedRooms)
                || create && (binding.Names.Length != 0 || group != null || groups.Contains(selectedGroup, StringComparer.OrdinalIgnoreCase)
                    || change.Revision != RoomOrchestrationEditRevision(binding) || selectedGroup != "联机-" + room)
                || !create && (availableGroups.Contains(selectedGroup) || binding.Names.Length != 0 && !bindings.Contains(selectedGroup)))
                return new("rejected", "目标组或绑定已变化，请重新读取");
            if (query.RoomType is ControlRoomType.Hoeing or ControlRoomType.ChuanSan && (change.Changes.Count != 1 || change.Changes.GetValueOrDefault("角色") is not ("房主" or "成员"))
                || query.RoomType == ControlRoomType.Purchase && change.Changes.Count != 0)
                return new("rejected", "请确认本房角色");
            var nickname = info.GameNicknames?.GetValueOrDefault(query.Uid) ?? info.Members!.Single(m => m.Uid == query.Uid).Name;
            if (query.RoomType is ControlRoomType.Hoeing or ControlRoomType.ChuanSan && string.IsNullOrWhiteSpace(nickname)) return new("rejected", "请先设置本房游戏昵称");
            var reply = await client.SendCommandAsync("ext.roomSettings.write", new
            {
                roomType = query.RoomType, groupName = selectedGroup, scope = "addNative", uid = query.Uid, nickname,
                expectedConfigRevision = create ? "new" : change.Revision, changes = change.Changes, idempotencyKey = change.OperationId,
                bgiEpoch = new { processId = setupEpoch.ProcessId, startTicksUtc = setupEpoch.StartTicksUtc }, expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(20)
            }, TimeSpan.FromSeconds(15), ct);
            VerifyLocal();
            if (!reply.Success) return new(reply.ErrorCode == "room_settings_unconfirmed" ? "unknown" : "rejected", reply.ErrorMessage ?? "未确认任务保存");
            var checkedGroup = await TransferRoomExecutionAsync(profile, query with { GroupName = selectedGroup }, null, ct, authorized);
            if (checkedGroup.Snapshot is not { } ready || ready.Values.Tasks is not [{ Enabled: true }])
                return new("unknown", "任务已提交，尚未确认配置组，请重新读取");
            if (binding.Names.Length == 0)
            {
                VerifyLocal();
                CommitRoomOrchestrationEdit(binding, new(Bindings: [new(selectedGroup, "group")]), new(ready.Groups, []), remoteCenterOwnsRoomEffect: true);
                checkedGroup = await TransferRoomExecutionAsync(profile, query with { GroupName = selectedGroup }, null, ct, authorized);
            }
            return checkedGroup.Snapshot?.Bindings.Contains(selectedGroup) == true ? new("ok", "已添加独立任务并绑定", checkedGroup.Snapshot)
                : new("unknown", "任务已保存，绑定结果待核对");
        }
        if (change.BindGroup is { } selected)
        {
            if (query.RoomType == ControlRoomType.Pot || rotating || change.Instance != instance || change.Session != session
                || change.Revision != RoomOrchestrationEditRevision(binding) || binding.Names.Length != 0 || !availableGroups.Contains(selected)
                || !Guid.TryParseExact(change.OperationId, "N", out _) || change.Global || change.Registration != null || change.TaskId != null
                || change.Changes.Count != 0 || !client.HasCapability("roomSettings.write.v1"))
                return new("rejected", "绑定或目标组已变化，请重新读取");
            VerifyLocal();
            try
            {
                var existing = await client.SendCommandAsync("ext.roomSettings.read", new { roomType = query.RoomType, groupName = selected }, TimeSpan.FromSeconds(8), ct);
                VerifyLocal();
                var candidate = existing.Success && existing.Data != null ? JsonSerializer.Deserialize<RoomExecutionValues>(existing.Data, jsonOptions) : null;
                if (candidate?.Group != selected || candidate.Tasks.Count(t => t.Enabled) != 1)
                    return new("rejected", "配置组内需要唯一启用的对应独立任务");
                CommitRoomOrchestrationEdit(binding, new(Bindings: [new(selected, "group")]), new(groups, []), remoteCenterOwnsRoomEffect: true);
                var refreshed = await TransferRoomExecutionAsync(profile, query with { GroupName = selected }, null, ct, authorized);
                return refreshed.Snapshot?.Bindings.Contains(selected) == true ? new("ok", "已绑定配置组", refreshed.Snapshot)
                    : new("unknown", "绑定结果待核对");
            }
            catch (RoomOrchestrationSaveRejectedException ex) { return new("rejected", ex.Message); }
            catch (Exception) { return new("unknown", "绑定结果待核对，请重新读取"); }
        }
        if ((!writable && !change.Global) || change.Instance != instance || change.Session != session || change.Target.GroupName != group
            || change.Global && (change.Registration != null || change.TaskId != null || !client.HasCapability("roomSettings.write.v1"))
            || change.Registration != null && registration != change.Registration || (query.RoomType == ControlRoomType.Pot || rotating) && change.Registration == null && !change.Global
            || !related.SequenceEqual(change.RelatedRooms) || client.ServerEpoch is not { } epoch || GetBoundTaskCenterClient() != client
            || string.IsNullOrWhiteSpace(change.Revision) || !Guid.TryParseExact(change.OperationId, "N", out _))
            return new("rejected", "原执行端、配置组或关联房间已改变，请重新读取");
        VerifyLocal();
        try
        {
            var saved = await client.SendCommandAsync("ext.roomSettings.write", new
            {
                roomType = query.RoomType, groupName = group, taskId = change.TaskId, scope = change.Global ? "global" : change.Registration == null ? "group" : "personal",
                registration, uid = query.Uid, instance, groupRevision = change.GroupRevision,
                expectedConfigRevision = change.Revision, changes = change.Changes, idempotencyKey = change.OperationId,
                bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc }, expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(20)
            }, TimeSpan.FromSeconds(15), ct);
            VerifyLocal();
            if (!saved.Success) return new(saved.ErrorCode == "room_settings_unconfirmed" ? "unknown" : "rejected", saved.ErrorMessage ?? "未确认保存");
            using var doc = JsonDocument.Parse(saved.Data!);
            var updated = doc.RootElement.GetProperty("values").Deserialize<RoomExecutionValues>(jsonOptions)!;
            if ((change.Global ? updated.GlobalRevision : change.Registration == null ? updated.Revision : updated.Personal?.Revision) != doc.RootElement.GetProperty("revision").GetString())
                throw new InvalidOperationException();
            if (change.Global) return new("ok", "BGI 全局设置已保存", Wrap(updated));
            if (change.Registration == null)
            {
                var refreshed = await TransferRoomExecutionAsync(profile, query, null, ct, authorized);
                if (refreshed.Snapshot?.Values.Revision != updated.Revision) throw new InvalidOperationException();
                return new("ok", "原配置组已保存，下次执行生效", refreshed.Snapshot);
            }
            return new("ok", "本房个人设置已保存，下次执行生效", Wrap(updated));
        }
        catch (Exception)
        {
            return new("unknown", "保存结果待核对，请重新读取原目标，不要重复提交");
        }
    }
}
