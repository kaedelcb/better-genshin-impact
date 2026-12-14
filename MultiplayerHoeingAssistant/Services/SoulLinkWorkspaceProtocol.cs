using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MultiplayerHoeingAssistant.Services;

// Local v1 protocol: a length-prefixed JSON frame, max 4 KiB. Keep compatible on both sides.
internal sealed record WorkspaceCommand(string Command, long Owner = 0, int X = 0, int Y = 0,
    int Width = 0, int Height = 0, bool Visible = true, string? Page = null, int Version = 1);
internal sealed record WorkspaceReply(bool Ok, string Message, bool CanExit = false, int Version = 1);

internal static class SoulLinkWorkspaceProtocol
{
    private const int Limit = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static string PipeName(string exe, int sessionId)
    {
        var normalized = Path.GetFullPath(exe).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"SoulLink.Workspace.v1.{sessionId}.{Convert.ToHexString(hash.AsSpan(0, 16))}";
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct) where T : class
    {
        var size = new byte[4];
        await stream.ReadExactlyAsync(size, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length is < 1 or > Limit) throw new InvalidDataException("Invalid workspace frame length.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(body, Json) ?? throw new InvalidDataException("Invalid workspace frame.");
    }

    internal static async Task WriteAsync<T>(Stream stream, T item, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(item, Json);
        if (body.Length > Limit) throw new InvalidDataException("Workspace frame too large.");
        var frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
