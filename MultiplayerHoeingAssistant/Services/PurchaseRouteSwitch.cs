using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>仅切换当前 BGI 数据目录的团购线路，与独立工具共用清单和互斥锁。</summary>
internal sealed class PurchaseRouteSwitch
{
    private static readonly string[] First = { @"枫丹高塔\前执行", @"茶叶\前执行", @"清籁丸\前执行", @"风息花\前执行" };
    private static readonly string[] Regions = { "度假村", "智障厅", "踏鞴砂" };
    private static readonly string[] LogStages = { @"度假村\后执行", @"智障厅\后执行", @"踏鞴砂\后执行", @"额外\前执行", @"额外\至冬" };
    private const string Header = "BGI-PurchaseRouteTest-v3\n";
    private const string LogFile = "团购短线-v3-仅记录环节.json";
    // 与独立工具 v3 逐字节兼容。原生后执行和额外目录不能为空，动作点仅记录日志。
    private static readonly byte[] LogRoute = Encoding.UTF8.GetBytes(
        @"{""info"":{""name"":""团购短线测试"",""type"":""collect"",""map_name"":""Teyvat""},""positions"":[" +
        @"{""id"":1,""type"":""actionOnly"",""x"":0,""y"":0,""move_mode"":""walk"",""action"":""log_output"",""action_params"":""团购短线测试，本环节跳过采集""}]}");

    private readonly string _live, _backup, _park, _receipt;
    private readonly SortedDictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _parked = new(), _installed = new(), _omit = new(), _logs = new();
    private readonly string _snapshot;
    internal bool HasBackup { get; }
    internal bool Legacy { get; }
    internal bool Enabled => HasBackup && !Legacy && _parked.Count > 0 && _parked.SetEquals(_omit) && _installed.SetEquals(_logs);

    internal PurchaseRouteSwitch(string user)
    {
        if (!Path.IsPathFullyQualified(user)) throw new InvalidDataException("请检查本机 BGI 数据目录。");
        _live = Path.Combine(user, @"JsScript\ArtifactsGroupPurchasing\assets\ArtifactsPath");
        _backup = Path.Combine(user, "BGI-PurchaseRouteTest");
        _park = Path.Combine(_backup, "files");
        _receipt = Path.Combine(_backup, "original.sha256");
        CheckPath(_live);
        CheckPath(_park);
        CheckPath(_receipt);
        if (!Directory.Exists(_live)) throw new InvalidDataException("未找到本机狗粮团购线路，请先安装团购资源包。");
        ReadTree(_live, "", false);
        if (Directory.Exists(_park)) ReadTree(_park, "", true);
        HasBackup = File.Exists(_receipt);
        var saved = HasBackup ? File.ReadAllText(_receipt) : "";
        Legacy = HasBackup && !saved.StartsWith(Header, StringComparison.Ordinal);
        // 仅有 v3 清单且内容完全匹配时才接管临时文件，避免误删订阅更新。
        foreach (var stage in LogStages)
        {
            var key = Path.Combine(stage, LogFile);
            if (!_files.TryGetValue(key, out var hash) || Legacy) continue;
            if (!HasBackup || _parked.Contains(key) || hash != Hash(LogRoute))
                throw new InvalidDataException($"测试文件同名或已修改，已保留原件：{key}");
            _installed.Add(key);
            _files.Remove(key);
        }
        _snapshot = string.Join("\n", _files.Select(x => x.Value + "  " + x.Key));
        if (HasBackup ? saved != (Legacy ? _snapshot : Header + _snapshot) : _parked.Count != 0)
            throw new InvalidDataException("线路与备份清单不一致，请保留备份并检查订阅更新。");
        if (!Legacy) SelectRoutes();
    }

    private static void CheckPath(string path)
    {
        for (string? p = path; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
        {
            try
            {
                if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"线路目录含链接，未切换：{p}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private void ReadTree(string root, string relative, bool stored)
    {
        foreach (var entry in new DirectoryInfo(Path.Combine(root, relative)).EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"线路目录含链接：{entry.Name}");
            var key = Path.Combine(relative, entry.Name);
            if (entry is DirectoryInfo) ReadTree(root, key, stored);
            else if (entry.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                if (!_files.TryAdd(key, Hash(File.ReadAllBytes(entry.FullName))))
                    throw new InvalidDataException($"原目录和备份有同名文件，已保留两份，请检查订阅更新：{key}");
                if (stored) _parked.Add(key);
            }
        }
    }

    private void SelectRoutes()
    {
        // 1P 四选一；2P～4P 只留交接传送，完全不碰占位文件。
        foreach (var stage in First.Concat(Regions.Select(r => r + @"\前执行")).Concat(LogStages))
        {
            var first = First.Contains(stage);
            string? best = null;
            var shortest = int.MaxValue;
            var routes = new List<string>();
            foreach (var key in _files.Keys.Where(k => k.StartsWith(stage + @"\", StringComparison.OrdinalIgnoreCase)))
            {
                var name = Path.GetFileNameWithoutExtension(key);
                if (name.StartsWith("9999", StringComparison.Ordinal) && name.EndsWith("T人点", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_parked.Contains(key) ? _park : _live, key)));
                    if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("positions", out var points)
                        || points.ValueKind != JsonValueKind.Array || points.GetArrayLength() == 0
                        || points.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("type", out var type)
                            || type.ValueKind != JsonValueKind.String)) continue;
                    routes.Add(key);
                    if (!first || points.GetArrayLength() >= shortest || !points[0].GetProperty("type").ValueEquals("teleport") || name.Contains("复位程序")) continue;
                    if (!points.EnumerateArray().Any(p => p.GetProperty("type").ValueEquals("target")
                        || p.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String && action.ValueEquals("combat_script"))) continue;
                    best = key;
                    shortest = points.GetArrayLength();
                }
                catch (JsonException) { } // 非线路文件仍留在原处。
            }
            if (routes.Count == 0) continue;
            if (first && best == null)
            {
                if (!HasBackup) throw new InvalidDataException($"{stage} 未找到可独立起跑的采集线，请检查订阅包。");
                continue;
            }
            if (LogStages.Contains(stage)) _logs.Add(Path.Combine(stage, LogFile));
            _omit.UnionWith(routes.Where(route => route != best));
        }
    }

    private void Move(string from, string to, string key)
    {
        var source = Path.Combine(from, key);
        var target = Path.Combine(to, key);
        CheckPath(source);
        CheckPath(target);
        if (Hash(File.ReadAllBytes(source)) != _files[key]) throw new IOException($"线路已变化，未移动：{key}");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(source, target);
    }

    private void Publish(string path, byte[] bytes)
    {
        CheckPath(path);
        var temp = Path.Combine(_backup, Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(true);
        }
        try { File.Move(temp, path); }
        finally { File.Delete(temp); }
    }

    private void RemoveLog(string key)
    {
        var path = Path.Combine(_live, key);
        CheckPath(path);
        if (!File.ReadAllBytes(path).SequenceEqual(LogRoute)) throw new IOException($"测试文件发生变化，已保留：{key}");
        File.Delete(path);
    }

    internal PurchaseRouteSwitch SetEnabled(string user, bool enable)
    {
        if (!Path.Combine(user, "BGI-PurchaseRouteTest").Equals(_backup, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("本机 BGI 数据目录已变化，请重新读取。");
        var gate = Path.Combine(_backup, "switch.lock");
        CheckPath(gate);
        Directory.CreateDirectory(_backup);
        using var lease = new FileStream(gate, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        var plan = new PurchaseRouteSwitch(user);
        if (enable ? plan.Enabled : !plan.HasBackup) return plan;
        if (plan._snapshot != _snapshot || plan.Legacy != Legacy || !plan._parked.SetEquals(_parked) || !plan._installed.SetEquals(_installed))
            throw new InvalidOperationException("本机线路已变化，请重新读取。");
        if (enable) return plan.Shorten(user);
        plan.Restore(user);
        return new PurchaseRouteSwitch(user);
    }

    private PurchaseRouteSwitch Shorten(string user)
    {
        if (HasBackup) throw new InvalidOperationException("请先关闭短线模式，恢复上次暂存的线路。");
        if (_omit.Count == 0) throw new InvalidOperationException("未找到可缩短的团购线路。");
        // 先落盘清单再移动原件。中断后即使只完成部分移动，仍可按清单恢复。
        Publish(_receipt, Encoding.UTF8.GetBytes(Header + _snapshot));
        var moved = new List<string>();
        var created = new List<string>();
        try
        {
            foreach (var key in _omit) { Move(_live, _park, key); moved.Add(key); }
            foreach (var key in _logs) { Publish(Path.Combine(_live, key), LogRoute); created.Add(key); }
            var result = new PurchaseRouteSwitch(user);
            if (!result.Enabled || result._snapshot != _snapshot) throw new IOException("缩线后文件核对失败。");
            return result;
        }
        catch
        {
            foreach (var key in created) RemoveLog(key);
            foreach (var key in moved) Move(_park, _live, key);
            throw;
        }
    }

    private void Restore(string user)
    {
        foreach (var key in _installed) RemoveLog(key);
        foreach (var key in _parked) Move(_park, _live, key);
        var result = new PurchaseRouteSwitch(user);
        if (!result.HasBackup || result._parked.Count != 0 || result._installed.Count != 0 || result._snapshot != _snapshot)
            throw new IOException("恢复尚未完成，请保留备份并重试。");
        File.Move(_receipt, Path.Combine(_backup, $"restored-{DateTime.Now:yyyyMMdd-HHmmss-fff}.sha256"));
    }
}
