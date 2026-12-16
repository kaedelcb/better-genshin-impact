using System;
using System.Threading;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Service.Execution;

namespace BetterGenshinImpact.GameTask.Common;

/// <summary>将开始菜单/搜索的前台交接限制在实际运行的任务和绑定的游戏窗口内。</summary>
internal sealed class RunningTaskForegroundRecovery : IDisposable
{
    private static RunningTaskForegroundRecovery? _active;
    private readonly ExecutionScope _scope;
    private readonly GameRuntime _runtime;
    private readonly IGameWindow _window;
    private readonly CancellationToken _ct;
    private readonly object _gate = new();
    private readonly RemoteStartOverlayRecovery _overlay = new(duringTask: true);
    private long _nextBackgroundCheck;
    private int _disposed;

    private RunningTaskForegroundRecovery(ExecutionScope scope, GameRuntime runtime, CancellationToken ct)
    {
        _scope = scope;
        _runtime = runtime;
        _window = runtime.Window;
        _ct = ct;
    }

    internal static RunningTaskForegroundRecovery? Begin(ExecutionScope scope, GameRuntime? runtime, CancellationToken ct)
    {
        if (runtime is not { Kind: GameRuntimeKind.Win32Window, Window.RequiresForeground: true }) return null;
        var recovery = new RunningTaskForegroundRecovery(scope, runtime, ct);
        return Interlocked.CompareExchange(ref _active, recovery, null) is null ? recovery : null;
    }

    internal static void Observe(GameRuntime runtime)
    {
        var active = Volatile.Read(ref _active);
        if (active != null && ReferenceEquals(active._runtime, runtime)) _ = active.Step(background: true);
    }

    internal static bool? TryRecover(GameRuntime? runtime)
    {
        var active = Volatile.Read(ref _active);
        return active != null && ReferenceEquals(active._runtime, runtime) ? active.Step(background: true) : null;
    }

    internal static void BeforeGameInput(nint gameHandle)
    {
        var active = Volatile.Read(ref _active);
        if (active == null || gameHandle != active._window.Handle || !ReferenceEquals(ExecutionScope.Current, active._scope)
            || active._window.IsForeground || !TaskContext.Instance().Config.OtherConfig.RestoreFocusOnLostEnabled) return;

        // 换队等前置脚本在工作线程发输入；不占用 UI 线程等焦点，也不重启脚本。
        if (ArtifactsGroupPurchasingScope.Current is { Preparing: true } round && !TaskControl.IsSuspendedByNetwork
            && System.Windows.Application.Current?.Dispatcher.CheckAccess() != true)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(active._ct, active._scope.Token,
                InputHub.CurrentOperationToken ?? default);
            active.CheckTask();
            PurchaseForeground.PrepareAsync(round, active._runtime, lifetime.Token).GetAwaiter().GetResult();
            active.CheckTask();
            InputHub.ThrowIfOperationCancelled();
            if (active._window.IsForeground && !RunnerContext.Instance.IsSuspend) return;
        }

        var deadline = Environment.TickCount64 + 10_000;
        var nextOrdinaryActivation = Environment.TickCount64;
        WaitForForegroundForInput(
            () => active._window.IsForeground && !RunnerContext.Instance.IsSuspend,
            () => { active.CheckTask(); InputHub.ThrowIfOperationCancelled(); },
            () =>
            {
                var now = Environment.TickCount64;
                if (active.Step(background: false) is null && now >= nextOrdinaryActivation && active.CanAct())
                {
                    // 非系统菜单不发 Esc；走既有原神窗口激活，仍等实际前台，不能把按键给别的应用。
                    WindowFocusRecoveryService.CheckAndActivateGameWindow(throwOnForegroundLost: false);
                    nextOrdinaryActivation = now + 1000;
                }
            },
            () => Environment.TickCount64 >= deadline || System.Windows.Application.Current?.Dispatcher.CheckAccess() == true,
            () => InputHub.WaitInOperation(100, active._ct));
    }

    internal static void WaitForForegroundForInput(Func<bool> isReady, Action verifyTask, Action requestRecovery,
        Func<bool> waitLimitReached, Action wait)
    {
        while (true)
        {
            verifyTask();
            if (isReady()) return;
            requestRecovery();
            verifyTask();
            if (isReady()) return;
            if (waitLimitReached()) throw new RetryException("原神未获得前台或任务已暂停，本次未发送游戏输入");
            wait();
        }
    }

    private bool? Step(bool background)
    {
        // 已经在前台且没有待对账的交接，是截图轮询的常见零开销路径。
        lock (_gate)
        {
            if (_window.IsForeground && !_overlay.HasPendingHandoff) return null;
            if (!CanAct()) return _overlay.HasPendingHandoff ? false : null;
            var now = Environment.TickCount64;
            if (now < _nextBackgroundCheck && (background || _overlay.HasPendingHandoff) && !_window.IsForeground)
                return _overlay.HasPendingHandoff ? false : null;
            _nextBackgroundCheck = now + 200;
            try
            {
                return _overlay.RecoverDuringTask(_window, () =>
                {
                    if (!CanAct() || !_window.IsAlive || !RemoteGameForeground.IsBoundWindow(_window))
                        throw new OperationCanceledException("运行中前台恢复已停止或目标窗口失效");
                }, TaskControl.Logger);
            }
            catch (OperationCanceledException)
            {
                return _overlay.HasPendingHandoff ? false : null;
            }
        }
    }

    internal static bool CanRecover(bool enabled, bool paused, bool stopped, bool networkWaiting, bool ownsRuntime)
        => enabled && !paused && !stopped && !networkWaiting && ownsRuntime;

    private bool CanAct() => CanRecover(TaskContext.Instance().Config.OtherConfig.RestoreFocusOnLostEnabled,
        RunnerContext.Instance.IsSuspend, _ct.IsCancellationRequested || CancellationContext.Instance.IsCancellationRequested
        || Volatile.Read(ref _disposed) != 0,
        TaskControl.IsSuspendedByNetwork, ReferenceEquals(TaskContext.Instance().Runtime, _runtime) && _scope.IsCurrentOwner);

    private void CheckTask()
    {
        _ct.ThrowIfCancellationRequested();
        _scope.ThrowIfStopped();
        if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(TaskContext.Instance().Runtime, _runtime))
            throw new OperationCanceledException("任务窗口已解绑，不发送游戏输入");
    }

    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
        Interlocked.CompareExchange(ref _active, null, this);
        // 等在途的一次检查退出，避免输入越过任务生命周期。
        lock (_gate) { }
    }
}
