using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;
using BetterGenshinImpact.GameTask.AutoHoeing;
using BetterGenshinImpact.GameTask.AutoOnline;
using BetterGenshinImpact.GameTask.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact.Service.ExternalInterface;

/// <summary>
/// 事件源轮询观察器（过渡实现，§3.6 桥接表）：
/// 只读 TaskSemaphore.CurrentCount 做 0↔1 边沿检测（与 task.start 等锁同款姿势，绝不 WaitAsync）、
/// lock(AutoHoeingProgress.Sync) 读锄地进度（不新增写）、NotifyOnlineTask 代序号边沿。
/// 只在存在事件订阅者时运行（ExternalInterfaceEventHub 控制生命周期），
/// 单机（无订阅者）零后台负载（A1）。远期可换引擎内真事件钩子，接口不变。
/// </summary>
internal sealed class ExternalInterfaceEventObserver
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan HoeingPushThrottle = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger;
    private readonly object _lifecycleLock = new();
    private CancellationTokenSource? _cts;

    // 边沿检测基线。仅观察器线程访问，无需加锁；
    // 读取内部单例时保持与 HandleTaskStatus 相同的防御姿势（try/catch、IsDisposed 在前）。
    private bool _lastRunning;
    private bool _lastTaskPaused;
    private string _lastProjectKey = string.Empty;
    private string? _lastRouteDisplay;
    private string? _lastPurchaseRoute;
    private int _lastOnlineGeneration;
    private DateTime _lastHoeingPushUtc = DateTime.MinValue;
    private string? _lastFriendshipText;
    private DateTime _lastFriendshipPushUtc = DateTime.MinValue;

    public ExternalInterfaceEventObserver()
    {
        try
        {
            _logger = System.Windows.Application.Current is App ? ReadDesktopLogger() : NullLogger.Instance;
        }
        catch
        {
            _logger = NullLogger.Instance;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static ILogger ReadDesktopLogger() => App.GetService<ILogger<ExternalInterfaceEventObserver>>() ?? (ILogger)NullLogger.Instance;

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _cts is not null;
            }
        }
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_cts is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            // 启动时同步基线：不补发"订阅之前"已发生的上线代序号（与助手轮询边沿语义一致）
            try
            {
                _lastOnlineGeneration = NotifyOnlineTask.CurrentGeneration;
                _lastRunning = TaskControl.TaskSemaphore.CurrentCount == 0;
                _lastTaskPaused = _lastRunning && IsTaskPaused();
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "ext.event 观察器启动基线读取失败，按默认值继续");
            }

            _ = Task.Run(() => LoopAsync(token), CancellationToken.None);
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    Tick();
                }
                catch (Exception exception)
                {
                    // 单轮异常绝不杀死观察器（内部单例可能处于半初始化态等瞬态故障）
                    _logger.LogDebug(exception, "ext.event 观察器单轮检测失败");
                }

                await Task.Delay(TickInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止（最后一个订阅者退订）
        }
    }

    private void Tick()
    {
        var hub = ExternalInterfaceEventHub.Instance;
        var now = DateTime.UtcNow;

        // 1. 任务运行边沿：CurrentCount 1→0 = task.started，0→1 = task.stopped
        var running = TaskControl.TaskSemaphore.CurrentCount == 0;
        if (running != _lastRunning)
        {
            _lastRunning = running;
            if (running)
            {
                var (taskName, groupName) = ReadCurrentTask();
                hub.Publish(
                    ExternalInterfaceEventNames.TaskStarted,
                    new { taskName, groupName });
                _lastProjectKey = string.Empty;
            }
            else
            {
                var wasCancelled = ReadWasCancelled();
                hub.Publish(
                    ExternalInterfaceEventNames.TaskStopped,
                    new { wasCancelled });
            }
        }

        // BGI 热键/网络暂停不释放任务槽，也不会触发 started/stopped；推送边沿让助手刷新快照。
        // task.suspended/resumed 是执行接管协议，不能复用为用户暂停事件。
        var taskPaused = running && IsTaskPaused();
        if (taskPaused != _lastTaskPaused)
        {
            _lastTaskPaused = taskPaused;
            hub.Publish(ExternalInterfaceEventNames.TaskPauseChanged, new { taskPaused });
        }

        // 2. 任务进度：当前脚本项目信息变化时推送
        if (running)
        {
            var (projectName, groupName, projectKey) = ReadCurrentProject();
            if (!string.IsNullOrEmpty(projectKey) && projectKey != _lastProjectKey)
            {
                _lastProjectKey = projectKey;
                hub.Publish(
                    ExternalInterfaceEventNames.TaskProgress,
                    new
                    {
                        groupName,
                        projectName,
                        // 配置组内脚本任务当前执行线路（纯增量字段，老助手忽略；助手端只借本事件触发快照刷新）
                        currentScriptRouteName = BetterGenshinImpact.Core.Script.ScriptRouteProgress.CurrentRouteName,
                        // JS 显式上报或 BGI 宿主适配器生成的进度文本（纯增量；无适配为 null）
                        scriptTaskProgress = BetterGenshinImpact.Core.Script.ScriptRouteProgress.ProgressText,
                        // 兼容旧助手：旧版本只识别 autoHoeingProgress。
                        autoHoeingProgress = BetterGenshinImpact.Core.Script.ScriptRouteProgress.ProgressText
                    });
            }
        }

        // 3. 锄地进度：currentRouteDisplay 变化且 1s 节流
        var routeDisplay = ReadCurrentRouteDisplay();
        if (!string.Equals(routeDisplay, _lastRouteDisplay, StringComparison.Ordinal)
            && (now - _lastHoeingPushUtc) >= HoeingPushThrottle)
        {
            _lastRouteDisplay = routeDisplay;
            if (!string.IsNullOrEmpty(routeDisplay))
            {
                _lastHoeingPushUtc = now;
                hub.Publish(
                    ExternalInterfaceEventNames.HoeingProgress,
                    new { currentRouteDisplay = routeDisplay });
            }
        }

        // 团购的线路退出也是变化：即使配置组继续跑后续项目，也要刷新并清除旧线。
        var purchaseRoute = ArtifactsGroupPurchasingRouteProgress.Current;
        if (!string.Equals(purchaseRoute, _lastPurchaseRoute, StringComparison.Ordinal))
        {
            _lastPurchaseRoute = purchaseRoute;
            hub.Publish(ExternalInterfaceEventNames.TaskProgress, new { currentRouteDisplay = purchaseRoute });
        }

        // 3.5 好感任务进度：文本变化且 1s 节流 → 发 task.progress 触发助手快照刷新。
        // 好感任务没有线路边沿（不发 2/3 号事件），执行端助手的 ext 快照会冻结在任务开始时刻，
        // 桌宠执行端面板恒显示旧值——监控端 GET_STATUS 轮询不受影响，本事件专补执行端。
        var friendshipText = BetterGenshinImpact.GameTask.AutoFriendship.FriendshipProgress.BuildDisplayText();
        if (!string.Equals(friendshipText, _lastFriendshipText, StringComparison.Ordinal)
            && (now - _lastFriendshipPushUtc) >= HoeingPushThrottle)
        {
            _lastFriendshipText = friendshipText;
            if (!string.IsNullOrEmpty(friendshipText))
            {
                _lastFriendshipPushUtc = now;
                hub.Publish(
                    ExternalInterfaceEventNames.TaskProgress,
                    new { friendshipProgress = friendshipText });
            }
        }

        // 4. 联机锄地上线：generation 边沿 + 30s 近因窗口（与 HandleTaskStatus 口径一致）
        var online = NotifyOnlineTask.ReadSignal();
        if (online.Generation > _lastOnlineGeneration
            && online.TriggeredAt != DateTime.MinValue
            && (now - online.TriggeredAt).TotalSeconds < ExternalInterfaceProtocol.OnlineRecentWindowSeconds)
        {
            _lastOnlineGeneration = online.Generation;
            hub.Publish(
                ExternalInterfaceEventNames.OnlineTriggered,
                new { generation = online.Generation, triggeredAt = online.TriggeredAt,
                    workflowRunId = online.WorkflowRunId?.ToString("N"), jobId = online.JobId?.ToString("N"),
                    submissionKey = online.SubmissionKey, stopVersion = online.StopVersion,
                    monotonicTimestamp = online.MonotonicTimestamp });
        }
    }

    private static bool IsTaskPaused()
        => BetterGenshinImpact.GameTask.RunnerContext.Instance.IsSuspend || TaskControl.IsSuspendedByNetwork;

    private static (string? taskName, string? groupName) ReadCurrentTask()
    {
        try
        {
            var ctx = BetterGenshinImpact.GameTask.RunnerContext.Instance;
            // 独立任务/一条龙默认条目优先：RunCurrentAsync 拿锁时写入；
            // taskProgress 在配置组跑完后残留旧项目名，不能让它盖住当前独立任务名
            if (!string.IsNullOrEmpty(ctx?.SoloTaskName))
            {
                return (ctx!.SoloTaskName, null);
            }
            if (ctx?.taskProgress != null)
            {
                return (
                    ctx.taskProgress.CurrentScriptGroupProjectInfo?.Name,
                    ctx.taskProgress.CurrentScriptGroupName);
            }

            return (BetterGenshinImpact.GameTask.TaskContext.Instance()?.CurrentScriptProject?.Name, null);
        }
        catch
        {
            return (null, null);
        }
    }

    private static (string? projectName, string? groupName, string projectKey) ReadCurrentProject()
    {
        try
        {
            var ctx = BetterGenshinImpact.GameTask.RunnerContext.Instance;
            var info = ctx?.taskProgress?.CurrentScriptGroupProjectInfo;
            if (info is null)
            {
                return (null, null, string.Empty);
            }

            var groupName = ctx!.taskProgress!.CurrentScriptGroupName;
            // 线路名与脚本进度都进 key：项目身份不变时，二者任一变化都要触发 task.progress，
            // 否则执行端事件快照会停在上一个阶段，只能等 10s 轮询刷新。
            var routeName = BetterGenshinImpact.Core.Script.ScriptRouteProgress.CurrentRouteName;
            var progressText = BetterGenshinImpact.Core.Script.ScriptRouteProgress.ProgressText;
            return (info.Name, groupName, $"{groupName}|{info.Index}|{info.Name}|{routeName}|{progressText}");
        }
        catch
        {
            return (null, null, string.Empty);
        }
    }

    private static string? ReadCurrentRouteDisplay()
    {
        try
        {
            lock (AutoHoeingProgress.Sync)
            {
                if (!AutoHoeingProgress.IsRunning || AutoHoeingProgress.TotalRoutes <= 0)
                {
                    return null;
                }

                return $"{AutoHoeingProgress.RoundPrefix}第{AutoHoeingProgress.CurrentRouteIndex}/{AutoHoeingProgress.TotalRoutes}条线路: {AutoHoeingProgress.RouteFileName}";
            }
        }
        catch
        {
            return null;
        }
    }

    private static bool ReadWasCancelled()
    {
        try
        {
            var cancellationContext = BetterGenshinImpact.Core.Script.CancellationContext.Instance;
            return !cancellationContext.IsDisposed && cancellationContext.WasCancelled;
        }
        catch
        {
            return false;
        }
    }
}
