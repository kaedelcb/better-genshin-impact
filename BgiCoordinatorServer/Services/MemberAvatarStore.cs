using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BgiCoordinatorServer.Models;

namespace BgiCoordinatorServer.Services;

/// <summary>同一协调服务器内按成员 UID 保存一份头像。替换时不保留旧图；自定义图片只接收固定尺寸 RGBA 像素。</summary>
public sealed class MemberAvatarStore
{
    private const int MaxEntries = 10000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record Stored(MemberAvatar Avatar, byte[]? Png);
    private readonly string _root;
    private readonly object _gate = new();
    // 常驻内存仅保留头像标识和描边；图片由客户端按需获取并缓存。
    private readonly Dictionary<string, MemberAvatar> _entries = new(StringComparer.Ordinal);
    private readonly ILogger<MemberAvatarStore> _logger;

    public MemberAvatarStore(string root, ILogger<MemberAvatarStore> logger)
    {
        _root = Path.GetFullPath(root);
        _logger = logger;
        // 头像不是房间连接的必需条件；目录暂时不可读时仍允许进入房间和执行任务。
        string[] files;
        try { files = Directory.Exists(_root) ? Directory.GetFiles(_root, "*.json") : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "无法读取成员头像存储，保留默认头像");
            files = [];
        }
        foreach (var file in files)
        {
            var key = Path.GetFileNameWithoutExtension(file);
            if (key.Length != 64 || !key.All(char.IsAsciiHexDigit)) continue;
            try
            {
                if (new FileInfo(file).Length > 100_000) continue;
                if (JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(file), JsonOptions) is { Avatar: { } avatar } entry
                    && MemberAvatarCatalog.ValidRing(avatar.Ring)
                    && (entry.Png is null && MemberAvatarCatalog.Find(avatar.Id) is not null
                        || entry.Png is { Length: > 0 and <= 67_000 } && MemberAvatarCatalog.IsCustom(avatar.Id)
                            && avatar.Id.StartsWith("custom-" + key + "-", StringComparison.Ordinal)))
                    _entries[key] = avatar;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogWarning(ex, "无法读取成员头像记录 {Key}", key);
            }
        }
    }

    private static string Key(string uid) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uid))).ToLowerInvariant();

    public MemberAvatar? Get(string uid)
    {
        lock (_gate) return _entries.GetValueOrDefault(Key(uid));
    }

    public byte[]? GetImage(string id)
    {
        if (!MemberAvatarCatalog.IsCustom(id)) return null;
        var key = id.Substring(7, 64);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var avatar) || avatar.Id != id) return null;
            try
            {
                var file = Path.Combine(_root, key + ".json");
                if (new FileInfo(file).Length > 100_000) return null;
                var entry = JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(file), JsonOptions);
                return entry?.Avatar == avatar && entry.Png is { Length: > 0 and <= 67_000 } ? entry.Png : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogWarning(ex, "读取成员头像图片失败");
                return null;
            }
        }
    }

    internal void Set(string uid, string id, byte[]? pixels, string? ring)
    {
        if (!ControlRoomAuth.IsMemberUid(uid)) throw new ArgumentException("成员 UID 无效");
        var key = Key(uid);
        Stored? entry;
        if (id == "" && pixels is null) entry = null;
        else if (id == "custom" && pixels is { Length: MemberAvatarCatalog.PixelBytes } && MemberAvatarCatalog.ValidRing(ring))
            entry = new(new($"custom-{key}-{Guid.NewGuid():N}", ring!), EncodePng(pixels));
        else if (pixels is null && MemberAvatarCatalog.Find(id) is { } choice)
            entry = new(new(choice.Id, choice.Ring), null);
        else throw new ArgumentException("头像参数无效，请重新选择图片");

        lock (_gate)
        {
            var path = Path.Combine(_root, key + ".json");
            if (entry is null)
            {
                try { File.Delete(path); }
                catch (DirectoryNotFoundException) { /* 尚无头像目录，本来就是默认头像。 */ }
                _entries.Remove(key);
                return;
            }
            if (!_entries.ContainsKey(key) && _entries.Count >= MaxEntries)
                throw new InvalidOperationException("协调服务器头像存储已达上限");
            Directory.CreateDirectory(_root);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(entry, JsonOptions));
                File.Move(temp, path, overwrite: true);
                _entries[key] = entry.Avatar;
            }
            finally { File.Delete(temp); }
        }
    }

    // 服务端自行编码固定尺寸像素，不解析上传文件、文件名、EXIF 或任意压缩图片。
    private static byte[] EncodePng(byte[] pixels)
    {
        using var output = new MemoryStream();
        output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, MemberAvatarCatalog.Size);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), MemberAvatarCatalog.Size);
        header[8] = 8; header[9] = 6; // RGBA
        WriteChunk(output, "IHDR", header);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            var stride = MemberAvatarCatalog.Size * 4;
            for (int offset = 0; offset < pixels.Length; offset += stride)
            {
                zlib.WriteByte(0); // 无行过滤
                zlib.Write(pixels, offset, stride);
            }
        }
        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        output.Write(number);
        var name = Encoding.ASCII.GetBytes(type);
        output.Write(name);
        output.Write(data);
        uint crc = uint.MaxValue;
        foreach (var bytes in new[] { name, data })
            foreach (byte b in bytes)
            {
                crc ^= b;
                for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
            }
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        output.Write(number);
    }
}
