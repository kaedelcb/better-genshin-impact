using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>仅调用本机注册的网易 UU 客户端。被请求端只能执行 EnsureReadyAsync。</summary>
internal sealed class UuRemoteClient
{
    internal static readonly SemaphoreSlim StartupGate = new(1, 1);
    private readonly Func<string[], string?, CancellationToken, Task<JsonNode?>> _run;
    private readonly Action _launch;

    internal UuRemoteClient(Func<string[], string?, CancellationToken, Task<JsonNode?>> run, Action launch)
        => (_run, _launch) = (run, launch);

    internal static UuRemoteClient Installed()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Netease\GameViewerSetup");
        if (key?.GetValue("instDir") is not string root || !Path.IsPathFullyQualified(root) || root.StartsWith(@"\\"))
            throw new InvalidOperationException("未找到 UU 远程，请先安装 Windows 完整版。");
        var bin = Path.Combine(root, "bin");
        var app = Path.Combine(bin, "GameViewer.exe");
        var cli = Path.Combine(bin, "uuyc-cli.exe");
        if (!File.Exists(app) || !File.Exists(cli) || FileVersionInfo.GetVersionInfo(cli) is
            { FileMajorPart: < 4 } or { FileMajorPart: 4, FileMinorPart: < 43 })
            throw new InvalidOperationException("请将 UU 远程更新至 4.43 或更高版本。");
        // 冷启动时部分版本的 CLI 连接不上主进程，并不一定返回同一退出码。
        return new((args, code, ct) => args[0] == "status" && !RunningInThisSession()
            ? Task.FromResult<JsonNode?>(null) : RunAsync(cli, args, code, ct), () =>
        {
            using var process = Process.Start(new ProcessStartInfo(app) { WorkingDirectory = bin, UseShellExecute = false });
        });
    }

    private static bool RunningInThisSession()
    {
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName("GameViewer");
        try { return processes.Any(p => p.SessionId == current.SessionId); }
        catch (InvalidOperationException) { return false; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static ProcessStartInfo CliStartInfo(string cli, string[] args)
    {
        var info = new ProcessStartInfo(cli)
        {
            WorkingDirectory = Path.GetDirectoryName(cli)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--json");
        return info;
    }

    private static async Task<JsonNode?> RunAsync(string cli, string[] args, string? code, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(CliStartInfo(cli, args)) ?? throw new IOException();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            if (code != null) await process.StandardInput.WriteLineAsync(code.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            await errors; // 不把 UU 输出（可能包含凭据）写入日志或提示。
            var text = await output;
            if (process.ExitCode == 102) return null;
            if (process.ExitCode != 0) throw new InvalidOperationException(process.ExitCode switch
            {
                101 => "请先在本机登录 UU 远程。",
                110 => "对方 UU 不在线，请确认对方已打开 UU。",
                118 or 119 => "UU 验证超时或未通过，请核对验证码及对方确认提示。",
                _ => $"UU 未完成请求（{process.ExitCode}），请查看 UU 窗口。"
            });
            var json = JsonNode.Parse(text);
            return json?["success"]?.GetValue<bool>() == true ? json["data"] : null;
        }
        finally
        {
            if (!process.HasExited) process.Kill(); // 仅回收本次创建的短时 CLI，不结束 UU 主程序。
        }
    }

    internal async Task EnsureReadyAsync(bool controller, Func<bool> stillAllowed, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(17));
        await StartupGate.WaitAsync(timeout.Token);
        try
        {
            var started = false;
            while (true)
            {
                var data = await _run(["status"], null, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                if (!stillAllowed()) throw new OperationCanceledException();
                if (data == null && !started)
                {
                    _launch();
                    started = true;
                }
                if (data?["serviceStatus"]?.ToString() == "running" && data["networkStatus"]?.ToString() == "connected")
                {
                    if (controller && data["isLoggedIn"]?.GetValue<bool>() != true)
                        throw new InvalidOperationException("请先在本机登录 UU 远程。");
                    return;
                }
                await Task.Delay(500, timeout.Token);
            }
        }
        finally { StartupGate.Release(); }
    }

    internal async Task<string> ConnectAsync(UuShortcut entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!entry.Bound || !entry.AssistId.All(char.IsAsciiDigit) || entry.Code.Any(char.IsControl))
            throw new InvalidOperationException("请先核对 UU 控制号和验证码。");
        var submitted = await _run(["assist", "start", entry.AssistId, "--code-stdin"], entry.Code, ct);
        if (submitted == null) return "UU 未确认收到请求，请查看 UU 窗口。";
        // 提交和连接是不同状态；不自动重发，未知格式也不推断为已接管。
        for (var i = 0; i < 5; i++)
        {
            await Task.Delay(700, ct);
            var result = await _run(["assist", "status", entry.AssistId], null, ct);
            if (result?["items"] is not JsonArray items) break;
            var item = items.FirstOrDefault(x => x?["assistId"]?.ToString() == entry.AssistId);
            switch (item?["status"]?.ToString() ?? item?["connectionState"]?.ToString())
            {
                case "connected": return "UU 已连接。";
                case "failed": case "denied": return "UU 未能连接，请核对验证码和对方的协助设置。";
            }
        }
        return "已发起协助，连接结果请查看 UU 窗口。";
    }
}
