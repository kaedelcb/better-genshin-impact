using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MultiplayerHoeingAssistant.Services;

// 快捷方式和反向启动授权相互独立。不能把它们放入房间配置、导出包或网络消息。
internal sealed record UuShortcut(string Uid, string Name, string AssistId, string Code, bool AllowLaunch)
{
    public bool Bound => AssistId.Length != 0 && Code.Length != 0;
    public override string ToString() => Name;
}

internal sealed class UuShortcutStore
{
    private readonly byte[] _scope;
    private readonly string _path;

    internal UuShortcutStore(string server, string room, string owner)
    {
        if (!RoomServerAddress.TryNormalize(server, out var address) || string.IsNullOrWhiteSpace(room)
            || string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("请先选择联机房间");
        _scope = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { address, room, owner }));
        var root = AssistantDataDirectory.IsExplicit ? AssistantDataDirectory.Root :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusBGI");
        _path = Path.Combine(root, "UuShortcuts", Convert.ToHexString(_scope) + ".dat");
    }

    // 房间成员自己的选择，和逐个队友代开 UU 的授权分开保存。不随助手配置导出。
    // 默认允许，只有成员自己关闭（明确写入 deny）后才拒绝。
    internal bool AllowsConsoleRequests
    {
        get
        {
            try { return !File.Exists(_path + ".console") || File.ReadAllText(_path + ".console") != "deny"; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }
    }

    internal bool SetConsoleRequests(bool allow) =>
        LocalPeerSyncService.WriteFileAtomic(_path + ".console", allow ? "allow" : "deny");

    internal List<UuShortcut> Read()
    {
        if (!File.Exists(_path)) return [];
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(_path), _scope, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<List<UuShortcut>>(bytes) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal UuShortcut? Find(string uid) => Read().SingleOrDefault(x => x.Uid == uid);

    internal void Save(UuShortcut entry, UuShortcut? previous)
    {
        using var gate = ConfigFileWriteGate.Acquire(_path);
        var entries = Read();
        if (entries.SingleOrDefault(x => x.Uid == entry.Uid) != previous)
            throw new InvalidOperationException("设置已在其他窗口更改，请重新打开。");
        entries.RemoveAll(x => x.Uid == entry.Uid);
        if (entry.Bound || entry.AllowLaunch) entries.Add(entry);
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
