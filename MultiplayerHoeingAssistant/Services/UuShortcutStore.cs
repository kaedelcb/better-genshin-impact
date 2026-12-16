using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace MultiplayerHoeingAssistant.Services;

// 快捷方式和反向启动授权相互独立。不能把它们放入房间配置、导出包或网络消息。
internal sealed record UuShortcut(string Uid, string Name, string AssistId, string Code, bool AllowLaunch)
{
    public bool Bound => AssistId.Length != 0 && Code.Length != 0;
    internal bool NeedsChoice { get; init; }
    public override string ToString() => Name;
}

internal sealed record UuSavedChoice(string RoomName, UuShortcut Shortcut)
{
    public override string ToString() => $"{RoomName} · {Shortcut.AssistId}";
}

internal sealed class UuShortcutStore
{
    // 一次原子替换同时保存共享凭据和各房间的授权。空凭据和 false 覆盖旧版绑定和授权。
    private sealed record MemberSettings(string Name, string AssistId, string Code, Dictionary<string, bool> Rooms);
    private readonly string _server, _room, _owner, _directory;
    private readonly IReadOnlyDictionary<string, string> _legacyRooms;
    private readonly byte[] _scope;
    private readonly string _path;

    internal UuShortcutStore(string server, string room, string owner, IReadOnlyDictionary<string, string>? legacyRooms = null)
    {
        if (!RoomServerAddress.TryNormalize(server, out var address) || string.IsNullOrWhiteSpace(room)
            || string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("请先选择联机房间");
        (_server, _room, _owner) = (address, room, owner);
        _legacyRooms = legacyRooms ?? new Dictionary<string, string>();
        _scope = Scope(address, owner);
        var root = AssistantDataDirectory.IsExplicit ? AssistantDataDirectory.Root :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusBGI");
        _directory = Path.Combine(root, "UuShortcuts");
        _path = PathFor(_scope);
    }

    private static byte[] Scope(params string[] keys) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(keys));
    private string PathFor(byte[] scope) => Path.Combine(_directory, Convert.ToHexString(scope) + ".dat");

    private T Load<T>(byte[] scope) where T : class, new()
    {
        var path = PathFor(scope);
        if (!File.Exists(path)) return new();
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), scope, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // 只读同服已知房间的旧文件。列出队友时每个文件最多解密一次，其他房间的授权不参与合并。
    private IEnumerable<UuSavedChoice> LegacyChoices(IEnumerable<UuShortcut> current)
    {
        foreach (var entry in current.Where(x => x.Bound)) yield return new("当前房间", entry);
        foreach (var (room, name) in _legacyRooms)
        {
            if (room == _room) continue;
            List<UuShortcut> entries;
            try { entries = Load<List<UuShortcut>>(Scope(_server, room, _owner)); }
            catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                Helpers.RuntimeLog.WriteLine($"[UU] 已跳过无法读取的其他房间旧快捷方式（{ex.GetType().Name}）。");
                continue;
            }
            foreach (var old in entries.Where(x => x.Bound)) yield return new(name, old with { AllowLaunch = false });
        }
    }

    private sealed class Lookup(UuShortcutStore store, Dictionary<string, MemberSettings> saved)
    {
        private readonly Dictionary<string, UuShortcut> _current = store.Load<List<UuShortcut>>(
            Scope(store._server, store._room, store._owner)).ToDictionary(x => x.Uid);
        private ILookup<string, UuSavedChoice>? _legacy;

        internal List<UuShortcut> Read(IEnumerable<string> peers)
        {
            var known = saved.Where(p => p.Value.Rooms.ContainsKey(store._room)).Select(p => p.Key);
            return peers.Concat(_current.Keys).Concat(known).Distinct().Select(uid => Find(uid, out _)).OfType<UuShortcut>().ToList();
        }

        internal UuShortcut? Find(string uid, out List<UuSavedChoice> choices)
        {
            choices = [];
            var current = _current.GetValueOrDefault(uid);
            var allow = current?.AllowLaunch == true;
            if (saved.TryGetValue(uid, out var member))
            {
                var entry = new UuShortcut(uid, member.Name, member.AssistId, member.Code,
                    member.Rooms.GetValueOrDefault(store._room, allow));
                return entry.Bound || entry.AllowLaunch ? entry : null;
            }
            _legacy ??= store.LegacyChoices(_current.Values).ToLookup(x => x.Shortcut.Uid);
            choices = _legacy[uid].DistinctBy(x => (x.Shortcut.AssistId, x.Shortcut.Code)).ToList();
            if (choices.Count == 0) return current;
            var first = choices[0].Shortcut;
            return choices.Count == 1 ? first with { AllowLaunch = allow }
                : new UuShortcut(uid, current?.Name ?? first.Name, "", "", allow) { NeedsChoice = true };
        }
    }

    private Lookup ReadLookup() => new(this, Load<Dictionary<string, MemberSettings>>(_scope));
    internal List<UuShortcut> Read(IEnumerable<string> peers) => ReadLookup().Read(peers);
    internal UuShortcut? Find(string uid) => Find(uid, out _);
    internal UuShortcut? Find(string uid, out List<UuSavedChoice> choices) => ReadLookup().Find(uid, out choices);

    internal void Save(UuShortcut entry, UuShortcut? previous)
    {
        using var gate = ConfigFileWriteGate.Acquire(_path);
        var entries = Load<Dictionary<string, MemberSettings>>(_scope);
        if (new Lookup(this, entries).Find(entry.Uid, out _) != previous)
            throw new InvalidOperationException("设置已在其他窗口更改，请重新打开。");
        var rooms = entries.GetValueOrDefault(entry.Uid)?.Rooms ?? new Dictionary<string, bool>();
        rooms[_room] = entry.AllowLaunch;
        entries[entry.Uid] = new(entry.Name, entry.AssistId, entry.Code, rooms);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, ProtectedData.Protect(bytes, _scope, DataProtectionScope.CurrentUser));
            File.Move(temporary, _path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
