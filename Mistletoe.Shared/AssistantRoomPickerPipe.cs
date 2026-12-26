using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mistletoe.Shared;

/// <summary>同一 Windows 用户和登录会话的 BGI 向助手请求选房；只返回名称和选择来源，不传房间凭据。</summary>
internal static class AssistantRoomPickerPipe
{
    internal const string RoomNamesCommand = "remote_config.room_names";
    internal const string Unavailable = "无法读取执行端房间。请确认监控端与执行端助手已更新、正在运行，并连接同一控制房间。";
    private const int MaxReplyBytes = 32 * 1024;
    private const int ScopeSize = 64;
    private static readonly int SessionId = Process.GetCurrentProcess().SessionId;

    internal static string PathScope(string root) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant())));

    internal sealed record ExecutionRoom(string Name, string Code, string Uid, string Type, string Registration, string Revision,
        string[] Groups, Dictionary<string, string> Rules);
    internal sealed record Reply(string[] Names, string? SourceId = null, string? Error = null)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ExecutionRoom? ActiveExecution { get; init; }
    }
    internal sealed record Room(string? Id, string? Name, string? RoomCode);

    internal static string[] SelectNames(IEnumerable<Room?> rooms) => rooms.OfType<Room>()
        .Where(room => !string.IsNullOrWhiteSpace(room.Name))
        .GroupBy(room => room.Name!, StringComparer.OrdinalIgnoreCase)
        .Where(group => group.Count() == 1)
        .Select(group => group.First())
        .Where(room => room.Name is { Length: <= 64 } name && name == name.Trim() && !string.IsNullOrWhiteSpace(room.Id)
            && room.RoomCode is { Length: >= 1 and <= 128 } code && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        .Select(room => room.Name!).ToArray();

    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("无法确认房间列表请求的 Windows 用户。");
    }

    internal static string PipeName(string root) => $"BetterGI.Assistant.RoomPicker.v1.s{SessionId}.{PathScope(root)[..24]}";

    internal static NamedPipeServerStream CreateServer(string pipeName)
    {
        var user = CurrentUser();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, MaxReplyBytes, security);
    }

    internal static async Task ServeAsync(NamedPipeServerStream pipe, Func<string, CancellationToken, Task<Reply>> readRooms, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            try
            {
                if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var session) || session != SessionId) continue;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(6));
                var scope = new byte[ScopeSize];
                await pipe.ReadExactlyAsync(scope, limit.Token).ConfigureAwait(false);
                var scopeText = Encoding.ASCII.GetString(scope);
                if (!scopeText.All(char.IsAsciiHexDigitUpper)) continue;
                var reply = await readRooms(scopeText, limit.Token).ConfigureAwait(false);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
                if (bytes.Length > MaxReplyBytes) bytes = JsonSerializer.SerializeToUtf8Bytes(new Reply([], Error: Unavailable));
                await pipe.WriteAsync(BitConverter.GetBytes(bytes.Length), limit.Token).ConfigureAwait(false);
                await pipe.WriteAsync(bytes, limit.Token).ConfigureAwait(false);
                // Disconnect discards any unread bytes; wait for the bounded client acknowledgement.
                await pipe.ReadExactlyAsync(new byte[1], limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            finally { pipe.Disconnect(); }
        }
    }

    internal static async Task<Reply> ReadAsync(string pipeName, string userScope)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
            await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
            if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var session) || session != SessionId
                || !CurrentUser().Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
                return new Reply([], Error: Unavailable);
            if (userScope.Length != ScopeSize || !userScope.All(char.IsAsciiHexDigitUpper)) return new Reply([], Error: Unavailable);
            await pipe.WriteAsync(Encoding.ASCII.GetBytes(userScope), limit.Token).ConfigureAwait(false);
            var header = new byte[sizeof(int)];
            await pipe.ReadExactlyAsync(header, limit.Token).ConfigureAwait(false);
            var length = BitConverter.ToInt32(header);
            if (length is <= 0 or > MaxReplyBytes) return new Reply([], Error: Unavailable);
            var data = new byte[length];
            await pipe.ReadExactlyAsync(data, limit.Token).ConfigureAwait(false);
            await pipe.WriteAsync(new byte[1], limit.Token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<Reply>(data) is { Names: not null } reply
                ? reply : new Reply([], Error: Unavailable);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException
            or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return new Reply([], Error: Unavailable);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);
}
