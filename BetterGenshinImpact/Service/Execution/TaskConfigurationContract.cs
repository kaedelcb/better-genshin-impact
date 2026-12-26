using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Execution;

/// <summary>Revision-bound configuration access. Never edits third-party script sources.</summary>
internal sealed partial class TaskConfigurationContract(string userDirectory)
{
    internal static TaskConfigurationContract Default { get; } = new(BetterGenshinImpact.Core.Config.Global.UserRoot);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);
    internal sealed record TaskEntry(string TaskId, string Name, bool Enabled, int? LegacyIndex, string Schema);
    internal sealed record LayoutTask(string TaskId, bool Enabled);
    internal sealed record Snapshot(string Revision, IReadOnlyList<TaskEntry> Tasks, JObject Document);

    private string Resolve(string name, bool oneDragon)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name is "." or ".." || name.Contains('/') || name.Contains('\\'))
            throw new ArgumentException("invalid_configuration_name");
        var path = Path.GetFullPath(Path.Combine(userDirectory, oneDragon ? "OneDragon" : "ScriptGroup", name + ".json"));
        if (!File.Exists(path)) throw new FileNotFoundException("configuration_not_found", path);
        return path;
    }

    internal async Task<Snapshot> ReadAsync(string name, bool oneDragon, CancellationToken token = default)
    {
        var path = Resolve(name, oneDragon);
        var gate = Locks.GetOrAdd(path, _ => new(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { return Parse(await File.ReadAllBytesAsync(path, token).ConfigureAwait(false), oneDragon, path); }
        finally { gate.Release(); }
    }

    internal async Task<T> ExecuteLockedAsync<T>(string name, bool oneDragon, Func<Task<T>> action)
    {
        var gate = Locks.GetOrAdd(Resolve(name, oneDragon), _ => new(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    /// <summary>同步调用方的每文件互斥（引用服务等 UI 线程路径），与异步路径共用同一锁表（键=完整路径）。
    /// 死锁风险收窄（会诊第三/四轮核实）：合同方法内部续体全部 ConfigureAwait(false)；
    /// 持锁等 Dispatcher 的 HandleConfigApplyGroup 锁 ScriptGroup 文件，引用服务只锁 OneDragon 文件，
    /// 锁键不相交，不构成互等。传入 action 委托的内部行为不受 ConfigureAwait 约束，不作总括声明。</summary>
    internal static T ExecuteFileLockedSync<T>(string fullPath, Func<T> action)
    {
        var gate = Locks.GetOrAdd(Path.GetFullPath(fullPath), _ => new(1, 1));
        gate.Wait();
        try { return action(); }
        finally { gate.Release(); }
    }

    internal async Task<Snapshot> ApplyEnabledAsync(string name, bool oneDragon, string? taskId, int? legacyIndex,
        bool enabled, string? expectedRevision, string? takeoverTicket, CancellationToken token = default, Action? beforeCommit = null)
    {
        var path = Resolve(name, oneDragon);
        var gate = Locks.GetOrAdd(path, _ => new(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            if (!PreemptionGate.Authorize(takeoverTicket)) throw new InvalidOperationException("takeover_conflict");
            if (taskId == null && legacyIndex == null) throw new ArgumentException("task_identity_required");
            var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            var snapshot = Parse(bytes, oneDragon, path);
            if (expectedRevision != null && !string.Equals(snapshot.Revision, expectedRevision, StringComparison.Ordinal))
                throw new InvalidOperationException("configuration_changed");
            var task = taskId != null ? snapshot.Tasks.SingleOrDefault(t => t.TaskId == taskId)
                : snapshot.Tasks.SingleOrDefault(t => t.LegacyIndex == legacyIndex);
            if (task == null) throw new InvalidOperationException("task_not_found");
            if (oneDragon)
            {
                var list = (JObject)Property(snapshot.Document, "taskEnabledList")!;
                var key = task.Schema == "legacy" ? task.LegacyIndex!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : task.TaskId;
                if (list[key] is JObject tuple)
                {
                    var enabledProperty = tuple.Properties().FirstOrDefault(p => p.Name.Equals("Item1", StringComparison.OrdinalIgnoreCase));
                    tuple[enabledProperty?.Name ?? "Item1"] = enabled;
                }
                else list[key] = enabled;
            }
            else
            {
                var project = (JObject)((JArray)Property(snapshot.Document, "projects")!)[task.LegacyIndex!.Value - 1];
                var status = project.Properties().FirstOrDefault(p => p.Name.Equals("status", StringComparison.OrdinalIgnoreCase));
                project[status?.Name ?? "status"] = enabled ? "Enabled" : "Disabled";
            }
            var document = snapshot.Document;
            if (oneDragon)
            {
                document = JObject.Parse(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
                foreach (var field in snapshot.Document.Properties()) document[field.Name] = field.Value.DeepClone();
                document.Remove("NextTaskIndex");
                if (!enabled && document["NextTaskId"]?.Value<string>() == task.TaskId) document["NextTaskId"] = string.Empty;
            }
            var text = document.ToString(Formatting.Indented);
            if (Encoding.UTF8.GetString(bytes).Contains("\r\n", StringComparison.Ordinal))
                text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
            var encoding = new UTF8Encoding(bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191);
            temporary = path + ".ipc-" + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temporary, text, encoding, token).ConfigureAwait(false);
            // Do not overwrite a concurrent native/UI/manual edit observed since the read.
            if (Revision(await File.ReadAllBytesAsync(path, token).ConfigureAwait(false)) != snapshot.Revision)
                throw new InvalidOperationException("configuration_changed");
            if (!PreemptionGate.Authorize(takeoverTicket)) throw new InvalidOperationException("takeover_conflict");
            var applied = Parse(await File.ReadAllBytesAsync(temporary, token).ConfigureAwait(false), oneDragon, path);
            beforeCommit?.Invoke();
            if (oneDragon) OneDragonCompatibility.PreserveOriginal(path, bytes);
            if (Revision(await File.ReadAllBytesAsync(path, token).ConfigureAwait(false)) != snapshot.Revision)
                throw new InvalidOperationException("configuration_changed");
            File.Move(temporary, path, true);
            temporary = null;
            return applied;
        }
        finally
        {
            // [会诊第四轮 #2] 清理失败不得吞掉锁释放：嵌套 finally 保证 gate 必定释放，
            // 否则后续 ExecuteFileLockedSync（UI 线程）将永久阻塞。
            try
            {
                if (temporary != null && File.Exists(temporary)) File.Delete(temporary);
            }
            catch (Exception)
            {
                // 可能残留 .tmp 临时文件（每次写入用新 GUID 名，无自动清理——清理机制留待后续阶段）；
                // 锁泄漏才是不可恢复故障，故清理失败必须放行
            }
            finally
            {
                gate.Release();
            }
        }
    }

    internal async Task<Snapshot> ApplyLayoutAsync(string name, bool oneDragon, IReadOnlyList<LayoutTask> layout,
        string? startTaskId, string expectedRevision, string? takeoverTicket, Action? beforeCommit = null)
    {
        var path = Resolve(name, oneDragon);
        var gate = Locks.GetOrAdd(path, _ => new(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        string? temporary = null;
        try
        {
            if (!PreemptionGate.Authorize(takeoverTicket)) throw new InvalidOperationException("takeover_conflict");
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            var snapshot = Parse(bytes, oneDragon, path);
            if (!string.Equals(snapshot.Revision, expectedRevision, StringComparison.Ordinal))
                throw new InvalidOperationException("configuration_changed");
            if (layout.Count != snapshot.Tasks.Count || layout.Select(t => t.TaskId).Distinct(StringComparer.Ordinal).Count() != layout.Count
                || !layout.Select(t => t.TaskId).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(snapshot.Tasks.Select(t => t.TaskId)))
                throw new InvalidOperationException("invalid_task_layout");
            if (startTaskId != null && !layout.Any(t => t.TaskId == startTaskId && t.Enabled))
                throw new InvalidOperationException("task_disabled_or_missing");

            if (layout.Select(t => (t.TaskId, t.Enabled)).SequenceEqual(snapshot.Tasks.Select(t => (t.TaskId, t.Enabled)))
                && string.Equals(startTaskId, ReadStartTaskId(snapshot, oneDragon), StringComparison.Ordinal))
                return snapshot;

            var document = snapshot.Document;
            if (oneDragon)
            {
                // The projection turns supported legacy shapes into the native BGI task model.
                // Preserve unrelated source fields while writing the edited task fields.
                document = JObject.Parse(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
                foreach (var field in snapshot.Document.Properties()) SetProperty(document, field.Name, field.Value.DeepClone());
                var list = (JObject)Property(document, "taskEnabledList")!;
                foreach (var task in layout)
                {
                    if (list[task.TaskId] is JObject tuple)
                    {
                        var enabled = tuple.Properties().FirstOrDefault(p => p.Name.Equals("Item1", StringComparison.OrdinalIgnoreCase));
                        tuple[enabled?.Name ?? "Item1"] = task.Enabled;
                    }
                    else list[task.TaskId] = task.Enabled;
                }
                SetProperty(document, "taskOrder", new JArray(layout.Select(t => t.TaskId)));
                SetProperty(document, "nextTaskId", startTaskId ?? string.Empty);
                document.Properties().FirstOrDefault(p => p.Name.Equals("NextTaskIndex", StringComparison.OrdinalIgnoreCase))?.Remove();
            }
            else
            {
                var projects = (JArray)Property(document, "projects")!;
                var byId = snapshot.Tasks.Select((task, index) => (task.TaskId, Project: (JObject)projects[index]))
                    .ToDictionary(pair => pair.TaskId, pair => pair.Project, StringComparer.Ordinal);
                var ordered = new JArray();
                for (var index = 0; index < layout.Count; index++)
                {
                    var task = layout[index];
                    var project = byId[task.TaskId];
                    SetProperty(project, "taskCenterTaskId", task.TaskId);
                    SetProperty(project, "index", index + 1);
                    SetProperty(project, "status", task.Enabled ? "Enabled" : "Disabled");
                    ordered.Add(project);
                }
                SetProperty(document, "projects", ordered);
                SetProperty(document, "taskCenterStartTaskId", startTaskId is null ? JValue.CreateNull() : new JValue(startTaskId));
            }

            var text = document.ToString(Formatting.Indented);
            if (Encoding.UTF8.GetString(bytes).Contains("\r\n", StringComparison.Ordinal))
                text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
            var encoding = new UTF8Encoding(bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191);
            if (oneDragon && startTaskId != null && ReadStartTaskId(snapshot, true) != startTaskId
                && Revision(encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray()) == snapshot.Revision)
            {
                // A previously consumed one-shot marker can have identical source bytes.
                // Give this explicit new selection a new source revision so the old consume receipt cannot hide it.
                SetProperty(document, "taskCenterStartSelection", Guid.NewGuid().ToString("N"));
                text = document.ToString(Formatting.Indented);
                if (Encoding.UTF8.GetString(bytes).Contains("\r\n", StringComparison.Ordinal))
                    text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
            }
            temporary = path + ".ipc-" + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temporary, text, encoding).ConfigureAwait(false);
            if (Revision(await File.ReadAllBytesAsync(path).ConfigureAwait(false)) != snapshot.Revision)
                throw new InvalidOperationException("configuration_changed");
            if (!PreemptionGate.Authorize(takeoverTicket)) throw new InvalidOperationException("takeover_conflict");
            var applied = Parse(await File.ReadAllBytesAsync(temporary).ConfigureAwait(false), oneDragon, path);
            beforeCommit?.Invoke();
            OneDragonCompatibility.PreserveOriginal(path, bytes);
            if (Revision(await File.ReadAllBytesAsync(path).ConfigureAwait(false)) != snapshot.Revision)
                throw new InvalidOperationException("configuration_changed");
            File.Move(temporary, path, true);
            temporary = null;
            return applied;
        }
        finally
        {
            try { if (temporary != null && File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception) { /* Keep the original write error; a uniquely named temp can be examined later. */ }
            finally { gate.Release(); }
        }
    }

    internal static string? ReadStartTaskId(Snapshot snapshot, bool oneDragon)
    {
        if (oneDragon) return Property(snapshot.Document, "nextTaskId")?.Value<string>() is { Length: > 0 } id ? id : null;
        return Property(snapshot.Document, "taskCenterStartTaskId")?.Value<string>() is { Length: > 0 } groupId ? groupId : null;
    }

    private static void SetProperty(JObject document, string name, JToken value)
    {
        var property = document.Properties().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        document[property?.Name ?? name] = value;
    }

    internal static string Revision(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static JToken? Property(JObject doc, string name)
        => doc.Properties().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

    internal static Snapshot Parse(byte[] bytes, bool oneDragon, string? identity = null)
    {
        var raw = JObject.Parse(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
        var doc = oneDragon ? OneDragonCompatibility.Project(bytes,
            identity ?? Property(raw, "name")?.ToString() ?? "配置") : raw;
        var tasks = new List<TaskEntry>();
        if (oneDragon)
        {
            var list = Property(doc, "taskEnabledList") as JObject ?? throw new InvalidDataException("invalid_task_list");
            var defs = Property(doc, "taskDefinitions") as JObject;
            foreach (var p in list.Properties())
            {
                if (p.Value is JObject tuple && int.TryParse(p.Name, out var index) && index > 0)
                    tasks.Add(new("legacy:" + p.Name, Property(tuple, "Item2")?.ToString() ?? p.Name,
                        Property(tuple, "Item1")?.Value<bool>() ?? false, index, "legacy"));
                else if (p.Value.Type == JTokenType.Boolean)
                    // R3：公版三件套语义——名称取自 TaskDefinitions（不再「ID 即名」过渡投影）
                    tasks.Add(new(p.Name, defs?.Property(p.Name, StringComparison.OrdinalIgnoreCase)?.Value.ToString() ?? p.Name, p.Value.Value<bool>(), null, "native"));
                else throw new InvalidDataException("unsupported_task_schema");
            }
        }
        else
        {
            var projects = Property(doc, "projects") as JArray ?? throw new InvalidDataException("invalid_project_list");
            var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in projects)
            {
                var item = token as JObject ?? throw new InvalidDataException("invalid_project");
                var groupIdentity = new JObject { ["name"] = Property(item, "name")?.DeepClone(),
                    ["folderName"] = Property(item, "folderName")?.DeepClone(), ["type"] = Property(item, "type")?.DeepClone() };
                var hash = Revision(Encoding.UTF8.GetBytes(groupIdentity.ToString(Formatting.None)));
                var occurrence = occurrences.GetValueOrDefault(hash) + 1; occurrences[hash] = occurrence;
                var savedId = Property(item, "taskCenterTaskId")?.Value<string>();
                string taskId;
                if (!string.IsNullOrWhiteSpace(savedId) && usedIds.Add(savedId)) taskId = savedId;
                else
                {
                    taskId = "project:" + hash + ":" + occurrence;
                    while (!usedIds.Add(taskId)) taskId += ":duplicate";
                }
                tasks.Add(new(taskId, Property(item, "name")?.ToString() ?? "",
                    Property(item, "status")?.ToString() == "Enabled", tasks.Count + 1, "group"));
            }
        }
        if (oneDragon && Property(doc, "taskOrder") is JArray taskOrder && taskOrder.Count > 0)
        {
            // R3：TaskOrder 显式顺序投影；缺/空回退 TaskEnabledList 枚举序（同 R1 判型口径）
            var position = new Dictionary<string, int>(StringComparer.Ordinal);
            var orderIndex = 0;
            foreach (var token in taskOrder)
            {
                var key = token?.ToString();
                if (key != null && !position.ContainsKey(key)) position[key] = orderIndex++;
            }
            tasks = tasks.OrderBy(t => position.TryGetValue(t.TaskId, out var p) ? p : int.MaxValue).ToList();
        }
        return new(Revision(bytes), tasks, doc);
    }
}

