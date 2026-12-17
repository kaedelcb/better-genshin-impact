using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.Execution;

internal sealed class PurchaseEnvironmentLostException()
    : Exception("团购绑定的游戏进程意外退出或原窗口已失效，等待按原派工核对进度")
{
    internal const string Code = "purchase_environment_lost";
}

/// <summary>仅随正式团购组存在，保留原窗口身份，避免把截图器的意外解绑当成人工停止。</summary>
internal sealed class PurchaseGroupExecution : IDisposable
{
    private readonly ExecutionScope _owner;
    private readonly GameRuntimeService _service;
    private readonly long _initialStop;
    private GameRuntime? _bound;
    private long _unexpectedExitVersion;
    private volatile bool _windowLost;
    internal PurchaseGroupProgress Progress { get; }

    // 进程变化时作业键末段会变。是否同一份派工由轮次、本人和 StartRound 指令共同确定。
    internal static string? Assignment(JObject? data)
    {
        if (data?["artifactsGroupPurchasing"] is not JObject payload
            || data["retainUntilAcknowledged"] is not JValue { Value: true }
            || ExecutionRequestContract.ReadExpectedStopVersion(data) == null || data["bgiEpoch"] is not JObject
            || string.IsNullOrWhiteSpace(InstanceIpcProtocol.GetStringOrNull(data, "groupName"))
            || InstanceIpcProtocol.GetStringOrNull(data, "taskId") != null
            || InstanceIpcProtocol.GetStringOrNull(data, "coordinatedHoeing") != null
            || InstanceIpcProtocol.GetStringOrNull(data, "idempotencyKey") is not { } key) return null;
        ArtifactsGroupPurchasingContext? context;
        try { context = payload.ToObject<ArtifactsGroupPurchasingContext>(); }
        catch (Newtonsoft.Json.JsonException) { return null; }
        if (context?.MemberNames is not { Count: 4 } members || string.IsNullOrWhiteSpace(context.LocalUid)
            || string.IsNullOrWhiteSpace(context.RoundId) || string.IsNullOrWhiteSpace(context.HostUid)
            || !members.ContainsKey(context.LocalUid) || !members.ContainsKey(context.HostUid)
            || ExecutionRequestContract.ReadExpectedUid(data) is { } expected && expected.Trim() != context.LocalUid) return null;
        var prefix = $"purchase/{context.RoundId}/{context.LocalUid}/";
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var end = key.IndexOf('/', prefix.Length);
        if (end <= prefix.Length || !key.EndsWith("/" + JobRegistry.CurrentEpoch.StartTicksUtc, StringComparison.Ordinal)) return null;
        return key[..end];
    }

    internal static bool IsNative(ScriptGroupProject project) => project is
        { Type: "SoloTask", Name: AutoArtifactsGroupPurchasingTask.TaskName };

    internal static int EffectiveRepeatCount(ScriptGroupProject project) =>
        IsNative(project) ? Math.Min(1, project.RunNum) : project.RunNum;

    internal static List<ScriptGroupProject> SelectProjects(ScriptGroup group, int startFromIndex)
    {
        // 一轮只有一份原生采集责任。只合并本次执行副本中的重复项，不限制或修改用户组。
        var task = group.Projects.FirstOrDefault(p => IsNative(p) && p.Status == "Enabled" && p.RunNum > 0
            && p.Index >= startFromIndex);
        if (task == null || startFromIndex < 0)
            throw new InvalidOperationException("本轮指定起点无法覆盖原生狗粮团购任务");
        // SkipFlag 只在本次执行副本中生效。保留 NextFlag 和任务中心起点，避免组内 JS 保存时覆盖用户选择。
        foreach (var project in group.Projects)
            project.SkipFlag = project.Index < startFromIndex || IsNative(project) && !ReferenceEquals(project, task);
        return group.Projects.ToList();
    }

    internal PurchaseGroupExecution(ExecutionScope owner, GameRuntimeService service, PurchaseGroupProgress progress)
    {
        _owner = owner;
        _service = service;
        _initialStop = service.StopVersion;
        Progress = progress;
        owner.Purchase = this;
        service.UnexpectedGameExit += OnExit;
        service.Started += OnStarted;
        _bound = service.Current;
        progress.Activate();
    }

    private void OnStarted(object? sender, EventArgs args) => _bound ??= _service.Current;
    private void OnExit(GameRuntime lost)
    {
        if (_bound == null || ReferenceEquals(_bound, lost))
            Interlocked.Exchange(ref _unexpectedExitVersion, Interlocked.Read(ref lost.UnexpectedExitVersion));
    }

    // OnRuntimeLost 本身也会推进运行环境版本。只有主动解绑、更新的停止或原执行根撤销能压过意外退出。
    internal bool Stopped => _owner.Token.IsCancellationRequested || _owner.StopVersion != ExecutionScope.StopVersionNow
        || _owner.Result == TaskRunResult.Preempted || _bound?.StopRequested == true
        || RuntimeStopped(_initialStop, Interlocked.Read(ref _unexpectedExitVersion), _service.StopVersion, _bound != null);

    internal static bool RuntimeStopped(long initial, long exit, long current, bool bound)
        => exit > 0 ? current > exit : !bound && current != initial;

    internal void ObserveWindowLoss() => _windowLost = true;

    internal bool EnvironmentLost
    {
        get
        {
            if (Stopped) return false;
            if (!_windowLost && _bound is { } game && (!ReferenceEquals(game, _service.Current) || !game.Window.IsAlive
                || game.Kind == GameRuntimeKind.Win32Window && !RemoteGameForeground.IsBoundWindow(game.Window)))
                ObserveWindowLoss();
            return IsEnvironmentLost(Stopped, Interlocked.Read(ref _unexpectedExitVersion) > 0, _windowLost);
        }
    }

    internal static bool IsEnvironmentLost(bool stopped, bool unexpectedExit, bool windowLost)
        => !stopped && (unexpectedExit || windowLost);

    internal void CheckWindow()
    {
        if (Stopped) throw new OperationCanceledException("本次团购已停止或让位", _owner.Token);
        if (EnvironmentLost) throw new PurchaseEnvironmentLostException();
        Progress.ThrowIfResumeFailed();
    }

    internal PurchaseResumeCheck? WatchContinues(Task first, CancellationTokenSource leaf) =>
        Progress.WatchContinues(first, async ct =>
        {
            await WaitForInputAsync(ct);
            if (!ReferenceEquals(ExecutionScope.Current, _owner) || ArtifactsGroupPurchasingScope.Current == null)
                throw new OperationCanceledException("原团购作业已退出", ct);
            await VerifyAfterContinueAsync(readToken => OneDragon.ExpectedUidGate.VerifyOrThrowAsync(_owner.ExpectedUid, readToken),
                () => GameTask.Common.TaskControl.IsSuspendedByNetwork && !Progress.Paused, ct);
            CheckWindow();
            _owner.ThrowIfStopped();
        }, leaf.Token, leaf.Cancel);

    // 网络恢复也服从本组暂停。若 UID 菜单中的同步延时反过来等待网络恢复，撤销本次读取并保留未确认结果。
    internal static async Task VerifyAfterContinueAsync(Func<CancellationToken, Task> verify, Func<bool> networkBlocked,
        CancellationToken ct)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task CheckNetworkAsync()
        {
            try
            {
                while (!networkBlocked()) await Task.Delay(100, read.Token).ConfigureAwait(false);
                await read.CancelAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        }
        var monitor = CheckNetworkAsync();
        try
        {
            read.Token.ThrowIfCancellationRequested();
            await verify(read.Token).ConfigureAwait(false);
            read.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && read.IsCancellationRequested)
        {
            throw new PrerequisiteFailedException(JobErrorCodes.PrerequisiteOutcomeUnknown,
                "团购继续时网络恢复尚未完成，不能复核当前账号，已停止本组输入");
        }
        finally
        {
            await read.CancelAsync().ConfigureAwait(false);
            await monitor.ConfigureAwait(false);
        }
    }

    internal async Task WaitForInputAsync(CancellationToken token)
    {
        await Progress.WaitForContinueAsync(token);
        CheckWindow();
        _owner.ThrowIfStopped();
    }

    public void Dispose()
    {
        _service.UnexpectedGameExit -= OnExit;
        _service.Started -= OnStarted;
        _owner.Purchase = null;
        Progress.Deactivate();
    }
}

/// <summary>从组内等待继续信号。主线程可能同步停在 TrySuspend，不能让它负责发起复验。</summary>
internal sealed class PurchaseResumeCheck : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly Task _worker;
    private readonly AsyncLocal<Task?> _reading = new();
    private readonly PurchaseGroupProgress _progress;
    private volatile Task _verified;
    private volatile ExceptionDispatchInfo? _failure;

    internal PurchaseResumeCheck(PurchaseGroupProgress progress, Task first, Func<CancellationToken, Task> verify,
        CancellationToken token, Action? interrupt)
    {
        _progress = progress;
        _verified = first;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _worker = WatchAsync(verify, _lifetime.Token, interrupt);
    }

    // UID 读取会重入暂停检查。仅本次读取链可通过，新的人工暂停仍然生效。
    internal bool ReadingUid => _reading.Value == _verified;
    internal bool Pending => _verified != _progress.NextContinue && _failure == null;
    internal void ThrowIfFailed() => _failure?.Throw();

    private async Task WatchAsync(Func<CancellationToken, Task> verify, CancellationToken token, Action? interrupt)
    {
        try
        {
            while (true)
            {
                await _verified.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var next = _progress.NextContinue;
                _reading.Value = _verified;
                await verify(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // 复验期间再次暂停并继续，旧结果不能放行，下一次等待会立即收到新信号。
                _verified = next;
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            // 先保存真实原因。只打断捕获的叶子任务，让仍在等网络或按键的同步循环也能退出。
            _failure = ExceptionDispatchInfo.Capture(error);
            interrupt?.Invoke();
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await _worker.ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
