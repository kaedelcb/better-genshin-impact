using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private const string WebGroupConfigPatchCapability = "config.pathingPatch.v1";
    private static readonly byte[] WebGroupConfigRevisionKey = RandomNumberGenerator.GetBytes(32);
    private static readonly TimeSpan WebGroupConfigCallTimeout = TimeSpan.FromSeconds(7);
    private static readonly Dictionary<string, object> WebGroupPathingDefaults = new(StringComparer.Ordinal)
    {
        // Native ScriptGroupConfig.PathingConfig values; only these non-sensitive scalars leave the assistant.
        ["enabled"] = true,
        ["autoPickEnabled"] = true,
        ["autoRunEnabled"] = true,
        ["autoSkipEnabled"] = true,
        ["autoEatEnabled"] = false,
        ["autoFightEnabled"] = true,
        ["enablePickupTargetCount"] = false,
        ["mainAvatarIndex"] = "",
        ["useGadgetIntervalMs"] = 0,
    };

    private sealed record WebGroupConfigDraft(string? GroupName, Dictionary<string, object> Changes);
    private sealed record WebGroupConfigReadback(string NativeRevision, bool GroupRunning, bool HasPathing, Dictionary<string, object> Values);
    private sealed class WebGroupConfigRejectedException(string message) : InvalidOperationException(message);

    private async Task<RemoteCenterReply> ExecuteWebGroupConfigAsync(string requestId, RemoteCenterRequest request,
        Func<bool> stillAuthorized)
    {
        var save = request.Operation == "room.groupConfig.save";
        var scopeEnd = requestId.LastIndexOf('-');
        using var effect = TryEnterAssistantRoomEffect();
        if (request.Operation is not ("room.groupConfig.get" or "room.groupConfig.save")
            || effect is null || !stillAuthorized() || _disposing || !IsExecutorMode
            || _config is not { } config || request.TargetInstanceId != config.ClientInstanceId
            || request.ExpectedMachineId != HostMachineIdentity.Current || scopeEnd < 0
            || !ValidWebRoomRequestId(requestId[(scopeEnd + 1)..]))
            return RemoteCenterReply.Rejected("配置组设置仅限本人已确认的执行端");

        // The router has already checked the grant's request prefix. Bind the revision to
        // that same grant and never give the browser a hash of the raw native config file.
        var ownerScope = requestId[..(scopeEnd + 1)];
        var control = CurrentControlContext();
        var webEpoch = Interlocked.Read(ref _mistletoeWebEpoch);
        var roomClient = _signalRClient;
        var roomConnection = roomClient?.DesktopControlContext;
        var profileId = config.ActiveRoomProfileId;
        var bgiPath = config.BgiPath;
        var instance = config.ClientInstanceId;
        var machine = HostMachineIdentity.Current;
        var uid = config.PlayerUid;
        var client = GetBoundTaskCenterClient();
        if (client is not { State: BgiExternalLinkState.Ready, SessionId.Length: > 0, ServerEpoch: { } epoch })
            return RemoteCenterReply.Rejected("未连接所选执行端的 BGI，请先在执行端连接 BGI 后重新读取");
        if (!client.HasCapability("config.list") || !client.HasCapability("config.remoteEdit"))
            return RemoteCenterReply.Rejected("所选执行端的 BGI 版本不支持读取配置组，请更新后重试");
        var session = client.SessionId;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(18);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var writeMayHaveBeenSent = false;

        void RequireCurrent()
        {
            budget.Token.ThrowIfCancellationRequested();
            if (!stillAuthorized() || _disposing || !IsExecutorMode || !ReferenceEquals(config, _config)
                || RoomSwitchHasPendingRequest || RoomSwitchBlocksRoomOperations || CurrentControlContext() != control
                || !ReferenceEquals(roomClient, _signalRClient) || roomClient?.DesktopControlContext != roomConnection
                || webEpoch != Interlocked.Read(ref _mistletoeWebEpoch) || config.ActiveRoomProfileId != profileId
                || config.ClientInstanceId != instance || config.PlayerUid != uid || config.BgiPath != bgiPath
                || !ReferenceEquals(client, _externalClient) || client.State != BgiExternalLinkState.Ready
                || client.SessionId != session || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch))
                throw new WebGroupConfigRejectedException("原网页授权、房间或 BGI 连接已变化，请重新读取");
        }

        string? WriteBlockReason() => !client.HasCapability(WebGroupConfigPatchCapability)
            ? "此版本 BGI 不支持保留其他设置的网页保存；可查看，修改请在目标 BGI 本机完成。"
            : !CanEditConfiguration ? "执行端配置正在迁移，暂不可保存。" : null;

        string? ReadOnlyReason(WebGroupConfigReadback data) => WriteBlockReason()
            ?? (!data.HasPathing ? "此旧配置组没有已保存的地图追踪设置，请在目标 BGI 本机打开并保存。"
                : data.GroupRunning ? "此配置组正在运行，请等本轮结束后重新读取，再修改。" : null);

        string WebRevision(string group, string nativeRevision) => Convert.ToHexString(HMACSHA256.HashData(
            WebGroupConfigRevisionKey, JsonSerializer.SerializeToUtf8Bytes(new
            {
                ownerScope, control, webEpoch, roomConnection, profileId, bgiPath, instance, machine, uid,
                session, epoch.ProcessId, epoch.StartTicksUtc, group, nativeRevision,
            })));

        RemoteCenterReply Project(string group, WebGroupConfigReadback data, string message = "")
        {
            var reason = ReadOnlyReason(data);
            return RemoteCenterReply.Ok(new
            {
                Uid = uid, InstanceId = instance, MachineId = machine, GroupName = group, data.GroupRunning, data.Values,
                CanWrite = reason is null, ReadOnlyReason = reason,
            }, WebRevision(group, data.NativeRevision), message);
        }

        async Task<JsonDocument> ReadNativeAsync(string operation, object? payload, string message)
        {
            RequireCurrent();
            var reply = await client.SendCommandAsync(operation, payload, WebGroupConfigCallTimeout, budget.Token);
            RequireCurrent();
            if (!reply.Success || string.IsNullOrEmpty(reply.Data)) throw new WebGroupConfigRejectedException(message);
            return JsonDocument.Parse(reply.Data);
        }

        async Task<WebGroupConfigReadback> PullAsync(string group)
        {
            using var reply = await ReadNativeAsync(BgiExternalClient.ExternalOperations.ConfigPullGroup, new { groupName = group },
                "无法读取所选配置组，请确认它仍存在于执行端 BGI");
            var root = reply.RootElement;
            if (root.GetProperty("ok").ValueKind != JsonValueKind.True
                || root.GetProperty("package") is not { ValueKind: JsonValueKind.Object } package
                || package.GetProperty("groupName").GetString() != group
                || package.GetProperty("configRevision").GetString() is not { Length: 64 } nativeRevision
                || !nativeRevision.All(char.IsAsciiHexDigit) || package.GetProperty("scriptGroupJson").GetString() is not { } groupJson)
                throw new WebGroupConfigRejectedException("BGI 未确认配置组名称及原生修订，请重新读取");
            var values = ProjectWebGroupPathing(groupJson, out var hasPathing);
            return new(nativeRevision, package.GetProperty("groupRunning").GetBoolean(), hasPathing, values);
        }

        try
        {
            RequireCurrent();
            var draft = ReadWebGroupConfigDraft(request.PayloadJson, save);
            if (save && WriteBlockReason() is { } writeBlock) return RemoteCenterReply.Rejected(writeBlock);
            if (save && request.ExpectedRevision is not { Length: 64 })
                return RemoteCenterReply.Rejected("配置组保存需要网页原修订，请重新读取");

            using var list = await ReadNativeAsync(BgiExternalClient.ExternalOperations.ConfigList, null,
                "无法从所选执行端读取配置组列表，请重新读取");
            var groups = list.RootElement.GetProperty("configGroups").EnumerateArray()
                .Select(entry => entry.ValueKind == JsonValueKind.String ? entry.GetString() : null)
                .OfType<string>().Where(ValidWebGroupName).Distinct(StringComparer.Ordinal).ToArray();
            if (draft.GroupName is not { } group)
                return RemoteCenterReply.Ok(new { Uid = uid, InstanceId = instance, MachineId = machine, Groups = groups });
            if (!groups.Contains(group, StringComparer.Ordinal))
                return RemoteCenterReply.Rejected("所选配置组已不在原执行端 BGI 中，请重新读取配置组列表");
            var before = await PullAsync(group);
            if (!save) return Project(group, before);
            if (WebRevision(group, before.NativeRevision) != request.ExpectedRevision)
                return RemoteCenterReply.Rejected("配置组或原连接已变化，未保存；请重新读取后确认修改");
            if (draft.Changes.Keys.Any(key => !before.Values.ContainsKey(key)))
                return RemoteCenterReply.Rejected("有配置字段无法在网页中安全编辑，未保存；请在目标 BGI 本机核对");
            var changes = draft.Changes.Where(pair => !Equals(before.Values[pair.Key], pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            if (changes.Count == 0) return Project(group, before, "配置值未改变，未写入");

            RequireCurrent();
            if (ReadOnlyReason(before) is { } reason) return RemoteCenterReply.Rejected(reason);
            if (!ReferenceEquals(client, GetBoundTaskCenterClient()))
                return RemoteCenterReply.Rejected("原 BGI 进程身份已变化，未发送保存");
            RequireCurrent();
            writeMayHaveBeenSent = true;
            BgiExternalResponse applied;
            try
            {
                applied = await client.SendCommandAsync(BgiExternalClient.ExternalOperations.ConfigApplyGroup, new
                {
                    groupName = group,
                    pathingChanges = changes, // Never send the pulled group, shell or projects back through the typed whole-group rewrite.
                    configWriteContract = 1,
                    expectedConfigRevision = before.NativeRevision,
                    bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc },
                    expiresAtUtc = deadline,
                }, WebGroupConfigCallTimeout, budget.Token);
            }
            catch (BgiNotSentException)
            {
                return RemoteCenterReply.Rejected("原 BGI 连接未就绪，保存未发送；请重新读取");
            }
            RequireCurrent();
            if (!applied.Success)
            {
                // Certain native rejections are decided before the atomic commit. Other
                // failures (including timeout or failed acknowledgement) are not no-write evidence.
                return applied.ErrorCode switch
                {
                    "configuration_changed" => RemoteCenterReply.Rejected("BGI 配置组在保存前已变化，未写入；请重新读取"),
                    "takeover_conflict" => RemoteCenterReply.Rejected("BGI 当前任务接管不允许写入；请在执行端核对后重新读取"),
                    "request_expired" or "stale_epoch" or "invalid_request" or "configuration_rejected" =>
                        RemoteCenterReply.Rejected("BGI 在写入前拒绝了配置组修改，请检查本机任务或编辑状态，再重新读取"),
                    _ => WebGroupConfigUnknown(requestId),
                };
            }
            using var acknowledgement = JsonDocument.Parse(applied.Data!);
            var result = acknowledgement.RootElement;
            if (result.GetProperty("ok").ValueKind != JsonValueKind.True
                || result.GetProperty("configRevision").GetString() is not { Length: 64 } committedRevision)
                return WebGroupConfigUnknown(requestId);
            var after = await PullAsync(group);
            if (after.NativeRevision != committedRevision || changes.Any(p => !Equals(after.Values.GetValueOrDefault(p.Key), p.Value)))
                return WebGroupConfigUnknown(requestId);
            return Project(group, after, "已读回并确认配置组保存。");
        }
        catch (WebGroupConfigRejectedException ex) when (!writeMayHaveBeenSent)
        {
            return RemoteCenterReply.Rejected(ex.Message);
        }
        catch (Exception)
        {
            // Native failures can carry paths, raw configuration and identifiers. Only send bounded, known messages.
            return writeMayHaveBeenSent ? WebGroupConfigUnknown(requestId)
                : RemoteCenterReply.Rejected("未能确认执行端配置组或参数；请重新读取。未发送保存。");
        }
    }

    private static RemoteCenterReply WebGroupConfigUnknown(string requestId) => RemoteCenterReply.Unknown(requestId,
        "配置组保存结果未确认。请核对上次操作并重新读取原执行端；不会自动重发。");

    private static bool ValidWebGroupName(string name) => name is { Length: > 0 and <= 250 } && name.Trim() == name
        && !name.EndsWith('.') && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Contains('/') && !name.Contains('\\');

    private static WebGroupConfigDraft ReadWebGroupConfigDraft(string? payload, bool save)
    {
        if (payload is null && !save) return new(null, new(StringComparer.Ordinal));
        if (payload is not { Length: > 0 and <= 4096 }) throw new WebGroupConfigRejectedException("配置组请求参数无效");
        using var document = JsonDocument.Parse(payload);
        string? group = null;
        var changes = new Dictionary<string, object>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!seen.Add(property.Name)) throw new WebGroupConfigRejectedException("配置组请求存在重复字段");
            switch (property.Name)
            {
                case "groupName" when property.Value.ValueKind == JsonValueKind.String:
                    group = property.Value.GetString();
                    break;
                case "changes" when save && property.Value.ValueKind == JsonValueKind.Object:
                    foreach (var change in property.Value.EnumerateObject())
                    {
                        var value = ReadWebGroupValue(change.Name, change.Value);
                        if (value is null || !changes.TryAdd(change.Name, value))
                            throw new WebGroupConfigRejectedException("配置组修改包含不支持、重复或无效的字段");
                    }
                    break;
                default:
                    throw new WebGroupConfigRejectedException("配置组请求含有非预期参数");
            }
        }
        if (group is null || !ValidWebGroupName(group) || save && changes.Count == 0)
            throw new WebGroupConfigRejectedException("请从执行端列表选择配置组，再提交有效修改");
        return new(group, changes);
    }

    private static object? ReadWebGroupValue(string key, JsonElement value) => WebGroupPathingDefaults.GetValueOrDefault(key) switch
    {
        bool when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
        string when value.ValueKind == JsonValueKind.String && value.GetString() is ("" or "1" or "2" or "3" or "4") => value.GetString(),
        int when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number is >= 0 and <= 600000 => number,
        _ => null,
    };

    private static Dictionary<string, object> ProjectWebGroupPathing(string json, out bool hasPathing)
    {
        using var original = JsonDocument.Parse(json.TrimStart('\uFEFF'), new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip,
        });
        var config = ReadProperty(original.RootElement, "config");
        var pathing = ReadProperty(config, "pathingConfig");
        hasPathing = pathing.HasValue;
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, defaultValue) in WebGroupPathingDefaults)
        {
            var field = ReadProperty(pathing, key);
            var projected = field.HasValue ? ReadWebGroupValue(key, field.Value) : defaultValue;
            if (projected is not null) values.Add(key, projected);
        }
        return values;

        // Ambiguous or noncanonical casing shouldn't silently edit a different property.
        static JsonElement? ReadProperty(JsonElement? parent, string name)
        {
            if (parent is null) return null;
            JsonElement? value = null;
            foreach (var property in parent.Value.EnumerateObject())
            {
                if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (value.HasValue || property.Name != name)
                    throw new WebGroupConfigRejectedException("配置文件包含无法安全识别的字段，请在目标 BGI 本机核对");
                value = property.Value;
            }
            return value;
        }
    }
}
