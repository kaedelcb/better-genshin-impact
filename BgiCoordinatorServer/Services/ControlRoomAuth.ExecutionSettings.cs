using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class ControlRoomAuth
{
    private readonly Dictionary<string, RoomExecutionRules> _executionRules = new(StringComparer.Ordinal);

    // 使用独立记录，旧版服务端保存登记时不会丢失新设置。只公开不含登记密钥的房间标识。
    private RoomExecutionRules? RulesFor(string code, Registration room)
    {
        var type = room.RoomType ?? ControlRoomType.Auto;
        if (type == ControlRoomType.Auto && AutoPurchaseEnabled(room)) type = ControlRoomType.Purchase;
        if (type is not (ControlRoomType.Hoeing or ControlRoomType.Pot or ControlRoomType.Purchase or ControlRoomType.ChuanSan)) return null;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{code}\n{room.Salt}\n{type}")));
        if (_executionRules.TryGetValue(id, out var rules)) return rules;
        var file = RuleFile(id);
        if (file != null && File.Exists(file))
        {
            using var stream = File.OpenRead(file);
            rules = JsonSerializer.Deserialize<RoomExecutionRules>(stream, JsonOptions);
            if (rules == null || rules.Registration != id || rules.RoomCode != code || rules.RoomType != type
                || string.IsNullOrWhiteSpace(rules.Revision) || rules.Validate() != null)
                throw new InvalidDataException("房间执行设置文件无效，请核对原记录");
            return _executionRules[id] = rules;
        }
        return new(code, type, id, "initial", []);
    }

    private string? RuleFile(string id) => _path == null ? null : Path.Combine(Path.GetDirectoryName(_path)!, "execution-" + id + ".json");

    internal RoomExecutionRules? FreezeExecutionRules(string code, string type, bool includeIdentity = false)
    {
        lock (_gate)
        {
            if (!Load().TryGetValue(code, out var room) || room.Deleted) return null;
            var rules = RulesFor(code, room);
            return rules?.RoomType == type && (includeIdentity || rules.Values.Count > 0) ? rules with { Values = new(rules.Values), Templates = null } : null;
        }
    }

    internal RoomExecutionRuleReply ReadExecutionSettings(string code, string uid, string password)
    {
        var member = ReadMemberRegistration(code, uid, password);
        lock (_gate)
        {
            if (!IsCurrentMember(member, uid)) return new(false, "房间或成员身份未确认");
            var rules = RulesFor(code, Load()[code]);
            return rules == null ? new(false, "房间类型未确定或不支持执行设置") : new(true, Rules: rules with { Values = new(rules.Values) });
        }
    }

    internal bool CanEditMemberSettings(string code, string uid, string target, string registration)
    {
        lock (_gate)
        {
            return Load().TryGetValue(code, out var room) && IsRegisteredMember(room, uid)
                && IsRegisteredMember(room, target) && RulesFor(code, room)?.Registration == registration;
        }
    }

    internal RoomExecutionRuleReply SaveExecutionSettings(string code, string uid, string ownerKey, RoomExecutionRuleEdit? edit)
    {
        lock (_gate)
        {
            if (!Load().TryGetValue(code, out var room) || !IsRegisteredMember(room, uid) || room.CreatorUid != uid
                || string.IsNullOrEmpty(ownerKey) || room.OwnerPublicKey != ownerKey)
                return new(false, "只有已验证的房间管理者可以设置全房规则");
            var current = RulesFor(code, room);
            if (edit == null || current == null || edit.Registration != current.Registration || edit.RoomType != current.RoomType
                || edit.Changes is not { Count: > 0 and <= 64 } || !Guid.TryParseExact(edit.OperationId, "N", out _))
                return new(false, "目标房间或操作已改变，请重新读取");
            if (edit.Revision != current.Revision || edit.OperationId == current.LastOperation)
                return new(false, "房间设置已改变，请重新核对", current with { Values = new(current.Values) });
            var values = new Dictionary<string, string>(current.Values, StringComparer.Ordinal);
            var templates = current.Templates;
            if (edit.TemplateRole is { } role)
            {
                if (edit.Changes.Values.Any(v => v == null)) return new(false, "请填写推荐值");
                templates = new(current.Templates ?? []);
                templates[role] = edit.Changes.ToDictionary(p => p.Key, p => p.Value!);
            }
            else
            {
                foreach (var (key, value) in edit.Changes)
                {
                    if (!RoomExecutionRules.For(edit.RoomType).Any(f => f.Key == key)) return new(false, "此房间不支持该参数");
                    if (value == null) values.Remove(key); else values[key] = value;
                }
            }
            var next = current with { Values = values, Templates = templates, Revision = Guid.NewGuid().ToString("N"), LastOperation = edit.OperationId };
            if (next.Validate() is { } reason) return new(false, reason);
            if (RuleFile(next.Registration) is { } path) SaveFile(path, next);
            _executionRules[next.Registration] = next;
            return new(true, Rules: next with { Values = new(values) });
        }
    }
}
