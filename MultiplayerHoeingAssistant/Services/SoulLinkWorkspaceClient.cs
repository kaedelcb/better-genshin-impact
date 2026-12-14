using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record SoulLinkWorkspacePreference(bool Enabled = false, string Executable = "");

internal static class SoulLinkWorkspacePreferences
{
    private static string PathName => Path.Combine(AssistantDataDirectory.Root, "soullink-workspace.json");
    internal static event Action? Changed;

    internal static SoulLinkWorkspacePreference Read()
    {
        try
        {
            var path = PathName;
            if (!File.Exists(path)) return new();
            if (new FileInfo(path).Length > 16 * 1024) return new();
            return JsonSerializer.Deserialize<SoulLinkWorkspacePreference>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return new(); }
    }

    internal static void Save(SoulLinkWorkspacePreference value)
    {
        var path = PathName;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        Changed?.Invoke();
    }
}

internal sealed class SoulLinkWorkspaceClient : IDisposable
{
    private static readonly object LaunchGate = new();
    private static string? _startingExecutable;
    private static DateTimeOffset _startupDeadline;
    private readonly NamedPipeClientStream? _pipe;
    private readonly SoulLinkLegacyWorkspace? _legacy;
    private readonly SemaphoreSlim _exchange = new(1, 1);
    internal bool CanExit { get; private set; }
    internal bool UsesNativeTray => _legacy != null;

    private SoulLinkWorkspaceClient(NamedPipeClientStream pipe) => _pipe = pipe;
    private SoulLinkWorkspaceClient(SoulLinkLegacyWorkspace legacy) => _legacy = legacy;

    internal static void StartEnabledWorkspace(CancellationToken ct)
    {
        var preference = SoulLinkWorkspacePreferences.Read();
        if (!preference.Enabled || string.IsNullOrWhiteSpace(preference.Executable)) return;
        using var self = Process.GetCurrentProcess();
        StartOrReuse(ValidateExecutable(preference.Executable), self, ct);
    }

    internal static string ValidateExecutable(string file)
    {
        if (!Path.IsPathFullyQualified(file)) throw new InvalidOperationException("请选择 SoulLink.exe 的完整本机路径。");
        var executable = Path.GetFullPath(file);
        if (!File.Exists(executable) || !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("找不到所选 SoulLink 程序。");
        var version = FileVersionInfo.GetVersionInfo(executable);
        if (!string.Equals(version.ProductName, "SoulLink", StringComparison.OrdinalIgnoreCase) ||
            new Version(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart) < new Version(7, 3, 1))
            throw new InvalidOperationException("请选择 SoulLink 7.3.1 或支持工作区的更新版本。");
        return executable;
    }

    private static bool StartOrReuse(string executable, Process owner, CancellationToken ct)
    {
        lock (LaunchGate)
        {
            ct.ThrowIfCancellationRequested();
            var latest = SoulLinkWorkspacePreferences.Read();
            if (!latest.Enabled || !Path.IsPathFullyQualified(latest.Executable) ||
                !string.Equals(Path.GetFullPath(latest.Executable), executable, StringComparison.OrdinalIgnoreCase))
                throw new OperationCanceledException("SoulLink 工作区设置已改变。");
            // A shortcut clicked during normal startup joins the same launch, rather than starting a second process.
            bool legacy = UsesLegacyHost(executable);
            if (MightAlreadyBeRunning(executable, owner.SessionId, matchAnyProgramWithSameName: legacy))
                return string.Equals(_startingExecutable, executable, StringComparison.OrdinalIgnoreCase) &&
                    DateTimeOffset.UtcNow < _startupDeadline;

            ct.ThrowIfCancellationRequested();
            var info = new ProcessStartInfo(executable) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(executable)! };
            if (!legacy)
                info.ArgumentList.Add($"--assistant-workspace={owner.Id}:{owner.StartTime.ToUniversalTime().Ticks}");
            using var launched = Process.Start(info) ?? throw new InvalidOperationException("无法启动 SoulLink。");
            _startingExecutable = executable;
            _startupDeadline = DateTimeOffset.UtcNow.AddSeconds(25);
            return true;
        }
    }

    private static bool UsesLegacyHost(string executable)
    {
        var version = FileVersionInfo.GetVersionInfo(executable);
        // These versions use SoulLink's original IPC. A higher upstream version does not imply the fork's private workspace protocol.
        return (version.FileMajorPart, version.FileMinorPart, version.FileBuildPart) is (7, 3, 1) or (7, 5, 0);
    }

    internal static async Task<SoulLinkWorkspaceClient> OpenAsync(string file, WorkspaceCommand attach, CancellationToken ct)
    {
        var executable = ValidateExecutable(file);
        using var self = Process.GetCurrentProcess();
        if (UsesLegacyHost(executable))
        {
            StartOrReuse(executable, self, ct);
            return new SoulLinkWorkspaceClient(await SoulLinkLegacyWorkspace.OpenAsync(executable, attach, ct));
        }
        int sessionId = self.SessionId;
        string endpoint = SoulLinkWorkspaceProtocol.PipeName(executable, sessionId);
        var pipe = await ConnectAsync(endpoint, 450, ct).ConfigureAwait(false);
        if (pipe == null)
        {
            if (!StartOrReuse(executable, self, ct))
                throw new InvalidOperationException("SoulLink 已在运行，但未能连接工作区。请核对是否为同一 Windows 用户、同一会话及权限级别；未重复启动。");
            pipe = await ConnectAsync(endpoint, 25000, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("SoulLink 尚未就绪，或两边权限级别不同。未尝试停止该进程。");
        }
        try
        {
            var peer = WindowsSessionIdentity.GetPipeServerIdentity(pipe);
            using var host = Process.GetProcessById(peer.ProcessId);
            if (peer.SessionId != sessionId || !string.Equals(host.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase) ||
                host.StartTime.ToUniversalTime().Ticks != peer.StartTicksUtc || host.HasExited)
                throw new InvalidOperationException("工作区应答不是来自选定的本机 SoulLink 实例。");
            var client = new SoulLinkWorkspaceClient(pipe);
            var reply = await client.SendAsync(attach, ct).ConfigureAwait(false);
            if (!reply.Ok) throw new InvalidOperationException(reply.Message);
            client.CanExit = reply.CanExit;
            return client;
        }
        catch { pipe.Dispose(); throw; }
    }

    internal async Task<WorkspaceReply> SendAsync(WorkspaceCommand command, CancellationToken ct)
    {
        await _exchange.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_legacy != null) return await _legacy.SendAsync(command, ct).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await SoulLinkWorkspaceProtocol.WriteAsync(_pipe!, command, deadline.Token).ConfigureAwait(false);
            var reply = await SoulLinkWorkspaceProtocol.ReadAsync<WorkspaceReply>(_pipe!, deadline.Token).ConfigureAwait(false);
            if (reply.Version != 1) throw new InvalidDataException("SoulLink 工作区接口版本不兼容。");
            return reply;
        }
        catch { _pipe?.Dispose(); throw; }
        finally { _exchange.Release(); }
    }

    private static async Task<NamedPipeClientStream?> ConnectAsync(string name, int milliseconds, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync(milliseconds, ct).ConfigureAwait(false); return pipe; }
        catch (TimeoutException) { pipe.Dispose(); return null; }
        catch { pipe.Dispose(); throw; }
    }

    private static bool MightAlreadyBeRunning(string file, int sessionId, bool matchAnyProgramWithSameName = false)
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(file));
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (process.SessionId == sessionId && !process.HasExited &&
                        (matchAnyProgramWithSameName || process.MainModule?.FileName is not { } name ||
                         string.Equals(name, file, StringComparison.OrdinalIgnoreCase))) return true;
                }
                catch (Win32Exception) { return true; } // Cannot safely identify this instance: do not start another one.
                catch (InvalidOperationException) { }
            }
            return false;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public void Dispose()
    {
        _legacy?.Dispose();
        _pipe?.Dispose();
    }
}
