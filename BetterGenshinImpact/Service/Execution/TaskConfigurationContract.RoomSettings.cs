using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Execution;

internal sealed partial class TaskConfigurationContract
{
    internal static bool PatchWebPathingFields(JObject document, JObject changes)
    {
        if (changes.Count is < 1 or > 9 || document["config"] is not JObject config || config["pathingConfig"] is not JObject pathing)
            throw new InvalidOperationException("原配置组中没有可编辑的行走设置");
        bool changed = false;
        foreach (var property in changes.Properties())
        {
            var value = property.Value;
            var valid = property.Name switch
            {
                "enabled" or "autoPickEnabled" or "autoRunEnabled" or "autoSkipEnabled" or "autoEatEnabled"
                    or "autoFightEnabled" or "enablePickupTargetCount" => value.Type == JTokenType.Boolean,
                "mainAvatarIndex" => value.Type == JTokenType.String && (string?)value is "" or "1" or "2" or "3" or "4",
                "useGadgetIntervalMs" => value.Type == JTokenType.Integer && int.TryParse(value.ToString(), out var ms) && ms is >= 0 and <= 600000,
                _ => false
            };
            if (!valid) throw new InvalidOperationException("有不受支持或超出范围的行走设置，未保存");
            if (JToken.DeepEquals(pathing[property.Name], value)) continue;
            pathing[property.Name] = value.DeepClone();
            changed = true;
        }
        return changed;
    }

    // 与布局/启用状态共用文件锁。由调用者安排 UI 线程，锁内不等待 Dispatcher。
    internal async Task<Snapshot> PatchRoomGroupAsync(string group, string revision, Func<Snapshot, bool> patch,
        Func<Action, Task> onUi, Action<Snapshot, Snapshot, Action> commit)
    {
        var create = revision == "new";
        if (!GroupConfigWriteContract.IsValidGroupName(group) || group.Trim() != group || group.EndsWith('.'))
            throw new InvalidOperationException("配置组名称无效");
        var path = create ? Path.GetFullPath(Path.Combine(userDirectory, "ScriptGroup", group + ".json")) : Resolve(group, false);
        var gate = Locks.GetOrAdd(path, _ => new(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        string? temporary = null;
        try
        {
            if (create)
            {
                if (File.Exists(path)) throw new InvalidOperationException("configuration_changed");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            }
            var bytes = create ? Encoding.UTF8.GetBytes(new Core.Script.Group.ScriptGroup { Name = group }.ToJson())
                : await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            if (!create && Revision(bytes) != revision) throw new InvalidOperationException("configuration_changed");
            var original = Parse(bytes, false, path);
            // 未关联的扩展字段可能含日期样式的字符串，不让解析器转换为本地时间。
            using var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')))
                { DateParseHandling = DateParseHandling.None };
            var edited = original with { Document = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error }) };
            if (!patch(edited)) return original;
            var text = edited.Document.ToString(Formatting.Indented).Replace("\r\n", "\n", StringComparison.Ordinal);
            if (Encoding.UTF8.GetString(bytes).Contains("\r\n", StringComparison.Ordinal))
                text = text.Replace("\n", "\r\n", StringComparison.Ordinal);
            var encoding = new UTF8Encoding(bytes.AsSpan().StartsWith(new byte[] { 239, 187, 191 }));
            temporary = path + ".ipc-" + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temporary, text, encoding).ConfigureAwait(false);
            var next = Parse(await File.ReadAllBytesAsync(temporary).ConfigureAwait(false), false, path);
            await onUi(() => commit(original, next, () =>
            {
                if (!create && Revision(File.ReadAllBytes(path)) != revision) throw new InvalidOperationException("configuration_changed");
                File.Move(temporary!, path, !create);
                temporary = null;
            })).ConfigureAwait(false);
            if (temporary != null || Revision(await File.ReadAllBytesAsync(path).ConfigureAwait(false)) != next.Revision)
                throw new InvalidOperationException("room_settings_unconfirmed");
            return next;
        }
        finally
        {
            try { if (temporary != null) File.Delete(temporary); }
            finally { gate.Release(); }
        }
    }
}
