using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;

namespace BetterGenshinImpact.Service.Execution;

/// <summary>团购组自己的暂停和普通项目进度。原生路线由原生执行器和房间核对，不使用普通组游标。</summary>
internal sealed class PurchaseGroupProgress
{
    private sealed record Saved(string Assignment, bool Paused, Dictionary<string, bool> Items);
    private static readonly object Gate = new();
    private static PurchaseGroupProgress? _last;
    private static volatile PurchaseGroupProgress? _active;
    private readonly string _file;
    private readonly string _assignment;
    private readonly Dictionary<string, bool> _items = new();
    private volatile bool _paused;
    private bool _dirty;
    private volatile TaskCompletionSource _continued = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile PurchaseResumeCheck? _resumeCheck;

    internal static bool ManuallyPaused => _active?.Paused == true;
    internal bool ManualPauseRequested => _paused;
    internal bool Paused => _paused || _resumeCheck is { Pending: true, ReadingUid: false };
    internal Task NextContinue => _continued.Task;
    internal void ThrowIfResumeFailed() => _resumeCheck?.ThrowIfFailed();

    internal bool CanSendInput(bool companion)
    {
        if (Paused || companion && _resumeCheck?.Pending == true) return false;
        ThrowIfResumeFailed();
        return true;
    }

    internal PurchaseResumeCheck? WatchContinues(Task first, Func<CancellationToken, Task> verify,
        CancellationToken token, Action? interrupt = null)
    {
        // 嵌套配置组沿用外层的校验，避免两个任务同时操作 UID 菜单。
        if (_resumeCheck != null) return null;
        return _resumeCheck = new PurchaseResumeCheck(this, first, verify, token, interrupt);
    }

    internal static PurchaseGroupProgress Open(string assignment)
    {
        lock (Gate)
        {
            if (_active is { } active && active._assignment == assignment) return active;
            if (_last?._assignment == assignment) return _last;
            var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(assignment)));
            return _last = new PurchaseGroupProgress(assignment,
                Path.Combine(Global.UserRoot, "ArtifactsGroupPurchasing", "groups", name + ".json"));
        }
    }

    internal PurchaseGroupProgress(string assignment, string file)
    {
        _file = file;
        _assignment = assignment;
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(file));
            if (saved?.Assignment != assignment || saved.Items == null)
                throw new InvalidDataException("团购原派工进度身份不符，保留原件");
            _paused = saved.Paused;
            _items = saved.Items;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
    }

    internal void Activate() => _active = this;
    internal void Deactivate()
    {
        if (ReferenceEquals(_active, this)) _active = null;
        _resumeCheck = null;
        lock (Gate) { if (_dirty) Save(); }
    }

    internal bool TogglePause(long stopVersion, Func<bool>? current = null, bool temporaryPause = false)
    {
        bool Valid() => ExecutionScope.StopVersionNow == stopVersion && current?.Invoke() != false;
        lock (Gate)
        {
            if (!Valid()) return false;
            if (!_paused && !temporaryPause)
            {
                _paused = true; // 先拦截本机输入。写入失败不能让调用端确认已持久化。
                if (Save()) return true;
                _ = RetryPauseAsync(NextContinue, Valid);
                return false;
            }

            // 写入过程中不放行。失败或原句柄失效时仍保留暂停，补写绝不代替人工继续。
            if (_paused && !Save(paused: false)) return false;
            if (!Valid())
            {
                if (_paused) Save();
                return false;
            }
            var previous = _continued;
            _continued = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _paused = false;
            previous.TrySetResult();
            return true;
        }
    }

    private async Task RetryPauseAsync(Task pending, Func<bool> valid)
    {
        // 同步暂停中的主任务可能根本不会回到 WaitForContinueAsync。
        for (var delay = 500; ; delay = Math.Min(delay * 2, 5000))
        {
            await Task.Delay(delay).ConfigureAwait(false);
            lock (Gate)
            {
                if (!_dirty || !_paused || pending != NextContinue || !valid()) return;
                if (!ReferenceEquals(_active, this) && !ReferenceEquals(_last, this)) return;
                if (Save()) return;
            }
        }
    }

    internal async Task WaitForContinueAsync(CancellationToken token)
    {
        while (Paused) await Task.Delay(100, token);
        token.ThrowIfCancellationRequested();
        ThrowIfResumeFailed();
    }

    internal static string ItemKey(ScriptGroupProject project, int row, int insertion, int repeat,
        ScriptGroupProject? target = null)
    {
        // 优先项目在周期过滤后的下标不稳定。同一源项目插在两个目标之前仍是两次不同的执行。
        static object Identity(ScriptGroupProject item, int index) => !string.IsNullOrWhiteSpace(item.TaskCenterTaskId)
            ? new { group = item.GroupInfo?.Name, item.TaskCenterTaskId }
            : new { group = item.GroupInfo?.Name, item.Type, item.FolderName, item.Name, index };
        if (insertion >= 0 && target != null && (!string.IsNullOrWhiteSpace(project.TaskCenterTaskId)
            || !string.IsNullOrWhiteSpace(target.TaskCenterTaskId)))
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                source = Identity(project, insertion), target = Identity(target, row), repeat
            })));

        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            group = project.GroupInfo?.Name, project.TaskCenterTaskId, project.Type, project.FolderName, project.Name,
            index = insertion < 0 && !string.IsNullOrWhiteSpace(project.TaskCenterTaskId) ? -1 : row,
            insertion, repeat
        })));
    }

    // 普通任务有副作用。运行前先记尝试，结束后另记成功。上次中断的项目保留缺项，不自动重放。
    internal bool TryBegin(string key, out bool completed)
    {
        lock (Gate)
        {
            if (_items.TryGetValue(key, out completed)) return false;
            _items.Add(key, false);
            if (Save()) return true;
            _items.Remove(key);
            throw new IOException("未能保存本轮普通项目的启动位置，已跳过该项以免重复执行");
        }
    }

    internal void Complete(string key)
    {
        lock (Gate)
        {
            _items[key] = true;
            Save();
        }
    }

    private bool Save(bool? paused = null)
    {
        _dirty = true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(new Saved(_assignment, paused ?? _paused, _items)));
                File.Move(temp, _file, overwrite: true);
                _dirty = false;
                return true;
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.WriteLine("[狗粮团购] 组进度暂未写入，保留内存现场：" + ex.Message);
            return false;
        }
    }
}
