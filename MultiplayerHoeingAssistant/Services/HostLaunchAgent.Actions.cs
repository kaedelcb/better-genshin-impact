using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record LocalHostCommand(string Path, string Arguments, bool Batch);

internal sealed record LocalHostAction(string Id, string Name, string Path, string Arguments, bool Batch,
    string? CloseKind = null, string? Uid = null, IReadOnlyList<string>? AllowedDeviceIds = null,
    LocalHostCommand? CloseCommand = null, HostedLaunchTarget? HostedTarget = null)
{
    public override string ToString() => Name;
}

internal enum LocalHostRunState { Starting, Started, Closing, CloseSent }
internal sealed record LocalHostRun(string DeviceId, string? RoomCode, string? Uid, string? LeaseId,
    string RequestId, DateTimeOffset StartedAt, LocalHostRunState State, bool CloseAuthorized);

internal sealed partial class HostLaunchAgent
{
    private static bool ValidUid(string? uid) => uid is { Length: >= 1 and <= 16 } && uid.All(char.IsAsciiDigit);

    // 以本次配对的设备标识授权。同名房间、更换服务器或重新配对都不能继承关闭权限。
    private static HostLaunchActionInfo Describe(LocalHostAction action, LocalHostPair pair) =>
        pair.RoomCode is not null && action.AllowedDeviceIds?.Contains(pair.DeviceId) == true && ValidUid(action.Uid)
        && (action.HostedTarget is not null || action.CloseKind == "session" || action.CloseKind == "custom" && action.CloseCommand is not null)
            ? new(action.Id, action.Name, action.CloseKind, action.Uid)
            : new(action.Id, action.Name);

    private static bool ValidFile(string path, bool batch) => !string.IsNullOrWhiteSpace(path)
        && Path.IsPathFullyQualified(path) && File.Exists(path) && (!batch || !path.Contains('%'))
        && Path.GetExtension(path).Equals(batch ? ".bat" : ".exe", StringComparison.OrdinalIgnoreCase);

    public void SaveAction(LocalHostAction action)
    {
        bool hosted = action.HostedTarget is not null;
        if (hosted != (_hostedLaunch is not null))
            throw new InvalidOperationException("动作执行方式与当前启动器不匹配。");
        if (hosted && !ValidHostedAction(action))
            throw new InvalidOperationException("请选择受授权的本机账号、房间和游戏 UID。");
        if (action.Name is not { Length: >= 1 and <= 64 } || !hosted && !ValidFile(action.Path, action.Batch))
            throw new InvalidOperationException(hosted ? "动作名称必须为 1 至 64 个字符。" : "请填写动作名称，选择本机有效的 EXE 或 BAT 文件。BAT 路径不能含 %。");
        if (action.CloseKind is not (null or "custom" or "session"))
            throw new InvalidOperationException("请选择关闭方式。");
        if (action.CloseKind is not null && !ValidUid(action.Uid))
            throw new InvalidOperationException("请填写对应小号的游戏 UID，需为 1 到 16 位数字。");
        if (action.CloseKind == "custom" && (action.CloseCommand is not { } close || !ValidFile(close.Path, close.Batch)))
            throw new InvalidOperationException("请选择本机有效的关闭程序或脚本。BAT 路径不能含 %。");
        if (action.CloseKind != "custom") action = action with { CloseCommand = null };
        if (action.CloseKind is null && !hosted) action = action with { Uid = null, AllowedDeviceIds = null };
        lock (_gate)
        {
            if (action.AllowedDeviceIds?.Any(id => !_settings.Pairings.Any(p => p.DeviceId == id && p.RoomCode is not null)) == true)
                throw new InvalidOperationException("配对已变更，请重新选择允许关闭的房间。");
            var existing = _settings.Actions.ToList();
            var index = existing.FindIndex(a => a.Id == action.Id);
            var next = _settings;
            if (index < 0)
            {
                if (existing.Count >= 40) throw new InvalidOperationException("最多可登记 40 个本机动作。");
                existing.Add(action);
            }
            else
            {
                var old = existing[index];
                // 启动后换程序、换号、换关闭动作或撤权，旧请求都不能调用新的动作。
                if (next.Runs.TryGetValue(action.Id, out var run) && (old.Path != action.Path || old.Arguments != action.Arguments
                    || old.Batch != action.Batch || old.CloseKind != action.CloseKind || old.Uid != action.Uid
                    || old.CloseCommand != action.CloseCommand || old.HostedTarget != action.HostedTarget
                    || action.AllowedDeviceIds?.Contains(run.DeviceId) != true))
                    next = WithRun(next, action.Id, run with { CloseAuthorized = false });
                existing[index] = action;
            }
            Save(next with { Actions = existing });
        }
    }

    public void RemoveAction(string id)
    {
        lock (_gate) Save(WithRun(_settings, id, null) with { Actions = _settings.Actions.Where(a => a.Id != id).ToArray() });
    }

    private static LocalHostSettings WithRun(LocalHostSettings settings, string id, LocalHostRun? run)
    {
        var runs = new Dictionary<string, LocalHostRun>(settings.Runs, StringComparer.Ordinal);
        if (run is null) runs.Remove(id);
        else runs[id] = run;
        return settings with { Runs = runs };
    }

    internal void ConfirmExited(string id, LocalHostRun expected)
    {
        lock (_gate)
        {
            if (_settings.Runs.GetValueOrDefault(id) != expected)
                throw new InvalidOperationException("启动记录已变化，请重新核实小号状态。");
            Save(WithRun(_settings, id, null));
            if (_settings.Pairings.FirstOrDefault(p => p.DeviceId == expected.DeviceId) is { } pair) Record(pair, "本机已确认退出，清除启动记录");
            ActionCompleted?.Invoke(id, "已按本机确认清除本次启动记录，可以重新启动。");
        }
    }

    private static LocalHostSettings ReserveInterval(LocalHostSettings settings, HostLaunchPolicy pacing)
    {
        var now = DateTimeOffset.UtcNow;
        var until = (settings.CooldownUntil ?? []).Where(entry => entry.Value > now)
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        until[pacing.Group] = now.AddSeconds(pacing.IntervalSeconds);
        return settings with { CooldownUntil = until };
    }

    private HostLaunchReceipt Execute(LocalHostPair pair, HostLaunchJob job, LocalHostAction action)
    {
        var previous = _settings.Runs.GetValueOrDefault(action.Id);
        HostLaunchReceipt Reject(string message)
        {
            Record(pair, message);
            ActionCompleted?.Invoke(action.Id, $"{pair.RoomCode ?? pair.Name} · 「{action.Name}」{message}");
            return new(job.RequestId, false, Result: "stale");
        }

        if (string.IsNullOrWhiteSpace(job.RequestId) || job.Operation is not ("start" or "close"))
            return Reject("请求无效，未执行。");
        var closing = job.Operation == "close";
        LocalHostCommand command;
        LocalHostRun? pending;
        if (closing)
        {
            // session 只向小号助手声明能力。宿主从不操作 Windows 会话，也不接受远端路径或参数。
            if (Describe(action, pair).CloseKind != "custom" || action.CloseCommand is not { } close
                || job.RoomCode != pair.RoomCode || job.Uid != action.Uid || string.IsNullOrWhiteSpace(job.LeaseId)
                || previous is not { State: LocalHostRunState.Started, CloseAuthorized: true } || previous.DeviceId != pair.DeviceId
                || previous.RoomCode != job.RoomCode || previous.Uid != job.Uid || previous.LeaseId != job.LeaseId)
                return Reject("关闭授权或本次启动归属不符，已拒绝。");
            command = close;
            pending = previous with { RequestId = job.RequestId, State = LocalHostRunState.Closing };
        }
        else
        {
            if (action.Uid is not null && job.Uid is not null && job.Uid != action.Uid)
                return Reject("与绑定的游戏 UID 不符，未启动。");
            var holder = job.Pacing?.Group == "purchase-holder" || action.CloseKind is not null
                || job.RoomCode is not null && ValidUid(job.Uid) && !string.IsNullOrWhiteSpace(job.LeaseId);
            if (previous is not null)
            {
                if (previous.DeviceId != pair.DeviceId || previous.RoomCode is not null && previous.RoomCode != pair.RoomCode
                    || previous.Uid is not null && previous.Uid != job.Uid)
                    return Reject("已有其他房间或小号的启动记录，请由小号助手切房。若已退出，请在本机确认。");
                if (previous.RequestId == job.RequestId || previous.LeaseId is not null && previous.LeaseId == job.LeaseId)
                    return Reject("本次请求已处理，请核实当前状态。");
                // 只解除同一账号上次已进房的首次上线等待，不跳过 PollAsync 的同机间隔。
                var rejoining = job.ReplacesConnectedLease is { Length: > 0 } connected && connected == previous.LeaseId
                    && job.RoomCode == previous.RoomCode && job.Uid == previous.Uid;
                if (job.Pacing?.Bypass != true && (previous.State is LocalHostRunState.Starting or LocalHostRunState.Closing
                    || previous.State == LocalHostRunState.Started && !rejoining && DateTimeOffset.UtcNow - previous.StartedAt < TimeSpan.FromMinutes(3)))
                    return Reject("正在等待本次结果。核实后可单独重试。");
            }
            command = new(action.Path, action.Arguments, action.Batch);
            pending = holder ? new(pair.DeviceId, pair.RoomCode, job.Uid, job.LeaseId,
                job.RequestId, DateTimeOffset.UtcNow, LocalHostRunState.Starting,
                CloseAuthorized: job.RoomCode == pair.RoomCode && job.Uid == action.Uid
                    && Describe(action, pair).CloseKind == "custom" && !string.IsNullOrWhiteSpace(job.LeaseId)) : null;
        }

        // 发起进程前先落盘。若在发起与回执间重启，保留待核实状态，不自动重放或放行关闭。
        var original = _settings;
        var reserved = WithPair(original, pair);
        if (pending is not null) reserved = WithRun(reserved, action.Id, pending);
        var interval = !closing && job.Pacing is { Group.Length: > 0, IntervalSeconds: > 0 and <= 3600 } ? job.Pacing : null;
        if (interval is not null) reserved = ReserveInterval(reserved, interval);
        if (pending is not null || interval is not null)
        {
            try { Save(reserved); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ActionCompleted?.Invoke(action.Id, "无法写入执行记录，未执行。请检查写入权限。");
                return new(job.RequestId, false, Retryable: true, Result: "failed");
            }
        }
        if (_stop.IsCancellationRequested)
        {
            if (!ReferenceEquals(_settings, original)) Save(original);
            throw new OperationCanceledException(_stop.Token);
        }
        var result = Launch(command, action.Name, closing, test: false, pair);
        if (!result.Started) _settings = original;
        else
        {
            if (pending is not null)
                _settings = WithRun(_settings, action.Id, pending with
                {
                    State = closing ? LocalHostRunState.CloseSent : LocalHostRunState.Started
                });
            if (interval is not null)
            {
                _cooldowns[interval.Group] = (Stopwatch.GetTimestamp(), TimeSpan.FromSeconds(interval.IntervalSeconds));
                _settings = ReserveInterval(_settings, interval);
            }
        }
        ActionCompleted?.Invoke(action.Id, $"{pair.RoomCode ?? pair.Name} · {result.Message}");
        return new(job.RequestId, result.Started, result.Retryable,
            Result: !result.Started ? "failed" : closing ? "closeSent" : null);
    }

    // 本机试用只能执行已经保存的动作，不提交房间回执。
    internal void TestAction(string id, bool close = false, LocalHostRun? expected = null)
    {
        lock (_gate)
        {
            _stop.Token.ThrowIfCancellationRequested();
            if (close && IsIsolated)
                throw new InvalidOperationException("隔离运行时禁用试关闭。");
            if (_settings.Runs.GetValueOrDefault(id) != expected)
                throw new InvalidOperationException("启动记录已变化，请重新核实小号状态。");
            var action = _settings.Actions.First(a => a.Id == id);
            var command = new LocalHostCommand(action.Path, action.Arguments, action.Batch);
            if (close)
            {
                if (action.CloseKind != "custom" || action.CloseCommand is not { } custom)
                    throw new InvalidOperationException("仅可试用自定义关闭动作。");
                command = custom;
            }
            if (expected is not null)
                Save(WithRun(_settings, id, expected with { CloseAuthorized = false,
                    State = close ? LocalHostRunState.Closing : LocalHostRunState.Starting }));
            var result = Launch(command, action.Name, close, test: true);
            if (expected is not null)
            {
                var run = !result.Started ? expected : close ? expected with { CloseAuthorized = false, State = LocalHostRunState.CloseSent } : null;
                Save(WithRun(_settings, id, run));
            }
            if (expected != null && _settings.Pairings.FirstOrDefault(p => p.DeviceId == expected.DeviceId) is { } pair)
                Record(pair, $"本机{(close ? "试关闭" : "试启动")}，{(result.Started ? "动作已发出" : "失败")}");
            ActionCompleted?.Invoke(id, result.Message);
        }
    }

    private (bool Started, bool Retryable, string Message) Launch(LocalHostCommand command, string name, bool closing, bool test, LocalHostPair? pair = null)
    {
        try
        {
            if (!ValidFile(command.Path, command.Batch)) throw new FileNotFoundException();
            if (_simulate != null) return (_simulate(command), false, "隔离验证");
            if (closing && IsIsolated) return (false, false, "隔离环境不执行关闭动作");
            var start = new ProcessStartInfo
            {
                FileName = command.Batch ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : command.Path,
                Arguments = command.Batch ? $"/d /v:off /s /c \"\"{command.Path}\"\"" : command.Arguments,
                WorkingDirectory = Path.GetDirectoryName(command.Path)!,
                UseShellExecute = false,
                CreateNoWindow = command.Batch
            };
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
            return (true, false, closing ? $"已发出「{name}」关闭动作，请在本机确认是否退出。"
                : test ? $"已发起「{name}」试启动，请在本机确认。" : $"已发起「{name}」，请在房间确认小号上线。");
        }
        catch (Win32Exception e)
        {
            if (pair != null) Record(pair, $"执行失败，Windows 错误 {e.NativeErrorCode}");
            return (false, e.NativeErrorCode is 32 or 33 or 170 or 1237, $"「{name}」执行失败，Windows 错误 {e.NativeErrorCode}。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (pair != null) Record(pair, $"本机未执行，请检查文件路径和权限（{e.GetType().Name}）");
            return (false, false, $"「{name}」未执行，请检查文件路径和权限。");
        }
    }
}
