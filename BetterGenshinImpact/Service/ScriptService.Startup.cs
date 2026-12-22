using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.GameLoading;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Service.Execution;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Service;

public partial class ScriptService
{
    /// <summary>
    /// 未就绪一段时间后先尝试一次"返回主界面"（Esc 关闭设置、地图、弹窗等页面），再继续检测。
    /// </summary>
    private static async Task SoftRecoverToMainUiAsync(CancellationToken ct, Action verifyOwnership, Action verifyNoUpdate)
    {
        using var pause = TaskTriggerDispatcher.Instance().PauseForInference();
        verifyOwnership();
        if (!SystemControl.IsGenshinImpactActive())
        {
            verifyNoUpdate();
            SystemControl.ActivateWindow();
            await Task.Delay(500, ct);
        }
        TaskControl.Logger.LogInformation("联机组队阶段游戏仍未就绪，尝试返回主界面一次");
        verifyOwnership();
        await new BetterGenshinImpact.GameTask.Common.Job.ReturnMainUiTask().Start(ct, _ =>
        {
            verifyNoUpdate();
            return Task.FromResult(TimeSpan.Zero);
        });
    }

    /// <summary>
    /// 联机组队阶段游戏长时间进不了主界面：关闭游戏并按 1920x1080 窗口化参数重启一次。
    /// 返回 false 表示没有重启（取不到启动路径等），游戏保持原状。
    /// </summary>
    private static async Task<bool> RestartGameForStartupAsync(GameRuntimeService runtime,
        BetterGenshinImpact.Core.Config.GenshinStartConfig cfg, CancellationToken ct, Action verifyOwnership, Action verifyNoUpdate)
    {
        // 先取启动路径，取不到就不关游戏，避免关了拉不起来。
        string? exePath = null;
        try
        {
            if (runtime.Current?.Window is BetterGenshinImpact.GameTask.Runtime.Win32.Win32GameWindow w)
            {
                using var p = System.Diagnostics.Process.GetProcessById(w.ProcessId);
                exePath = p.MainModule?.FileName;
            }
        }
        catch (Exception ex)
        {
            TaskControl.Logger.LogDebug(ex, "读取游戏进程路径失败，改用配置的安装路径");
        }
        if (string.IsNullOrEmpty(exePath) || !System.IO.File.Exists(exePath)) exePath = cfg.InstallPath;
        if (string.IsNullOrEmpty(exePath) || !System.IO.File.Exists(exePath))
        {
            TaskControl.Logger.LogWarning("联机组队阶段游戏长时间未就绪，但无法确定游戏启动路径，未重启游戏");
            return false;
        }

        verifyNoUpdate();
        TaskControl.Logger.LogWarning("联机组队阶段游戏 {Seconds} 秒仍未进入主界面，按 1920x1080 窗口化参数重启游戏一次（原因：卡在登录/弹窗页面或分辨率不符）",
            cfg.MultiplayerRestartGameAfterSeconds);
        // 不取消当前任务令牌：调用者自己就是等待中的启动任务。
        await runtime.StopAsync(cancelRunningTasks: false);
        verifyOwnership();
        runtime.CloseGame();
        // 等旧进程完全退出再拉起新的，避免二次拉起。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (SystemControl.FindGenshinImpactHandle() != IntPtr.Zero && sw.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(500, ct);
        }
        if (SystemControl.FindGenshinImpactHandle() != IntPtr.Zero)
        {
            TaskControl.Logger.LogWarning("旧游戏进程未能退出，放弃重启");
            return false;
        }
        verifyOwnership();
        var hWnd = await SystemControl.StartFromLocalAsync(exePath, forceStandardResolution: true);
        if (hWnd == IntPtr.Zero) return false;
        verifyOwnership();
        return await runtime.StartAsync(ct);
    }

    public static Task<TaskRunResult> StartGameTask(bool waitForMainUi = true)
        => StartGameTask(waitForMainUi, remoteColdStart: false);

    internal static async Task<TaskRunResult> StartGameTask(bool waitForMainUi, bool remoteColdStart)
    {
        var scope = ExecutionScope.Current;
        var stopVersion = ExecutionScope.StopVersionNow;
        var context = CancellationContext.Instance;
        // 地图编辑器可能尚未创建任务上下文；普通任务在调用前已经 Set()。
        var taskToken = context.IsDisposed ? CancellationToken.None : context.Token;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            taskToken, scope?.Token ?? CancellationToken.None);
        var ct = lifetime.Token;
        void VerifyOwnership()
        {
            ct.ThrowIfCancellationRequested();
            scope?.ThrowIfStopped();
            scope?.Purchase?.CheckWindow();
            if (stopVersion != ExecutionScope.StopVersionNow)
                throw new OperationCanceledException("启动等待已被停止", ct);
        }

        try
        {
            var runtime = App.GetService<GameRuntimeService>()!;
            var waitingLogged = false;
            var windowRecoveryLogged = false;
            var overlayRecovery = remoteColdStart ? new RemoteStartOverlayRecovery() : null;
            // 只在联机锄地批次（组队阶段）启用；单人任务和手动任务保持原行为。
            var restartCfg = waitForMainUi && BetterGenshinImpact.Service.Execution.CoordinatedHoeingScope.IsActive
                             && TaskContext.Instance().Config.GenshinStartConfig is { RestartGameWhenNotReadyInMultiplayer: true } cfg
                ? cfg : null;
            if (scope?.Purchase is { } purchase) await purchase.WaitForInputAsync(ct);
            await GameTaskStartupGate.PrepareWithResourceUpdateAsync(waitForMainUi,
                token => runtime.IsRunning ? Task.FromResult(true)
                    : remoteColdStart ? runtime.StartForRemoteColdGroupAsync(token) : runtime.StartAsync(token),
                (token, waitingForUpdate, inspect) =>
                {
                    // 与实时自动开门逐帧互斥，避免两边使用同一旧画面同时点击。
                    // 每帧结束即释放，保留现有 B 服登录、适龄提示等实时处理。
                    using var pause = TaskTriggerDispatcher.Instance().PauseForInference();
                    VerifyOwnership();
                    if (runtime.Current is not { } bound || !TaskContext.Instance().IsInitialized) return;
                    using var purchaseInput = scope?.Purchase == null ? null
                        : BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing.PurchaseInput.Begin(token);
                    var remoteWindow = overlayRecovery != null ? bound.Window as Win32GameWindow : null;
                    void VerifyWindow()
                    {
                        VerifyOwnership();
                        if (!ReferenceEquals(runtime.Current, bound) || bound.StopRequested
                            || (bound.Kind == GameRuntimeKind.Win32Window && (!bound.Window.IsAlive || !RemoteGameForeground.IsBoundWindow(bound.Window))))
                            throw new InvalidOperationException("启动等待期间游戏窗口已失效，未执行任务");
                    }

                    VerifyWindow();
                    // 已绑定的游戏也可能被最小化。先还原窗口，普通任务先确认前台；远程冷启动仍由原有的系统界面交接负责。
                    if (!PrepareStartupWindow(bound.Window, RunnerContext.Instance.IsSuspend,
                            requireForeground: remoteWindow == null && !waitingForUpdate, VerifyWindow))
                    {
                        if (!windowRecoveryLogged && !RunnerContext.Instance.IsSuspend)
                        {
                            windowRecoveryLogged = true;
                            TaskControl.Logger.LogInformation("游戏窗口最小化或未在前台，正在恢复窗口并等待新画面");
                        }
                        return;
                    }
                    var wasForeground = remoteWindow?.IsForeground ?? true;
                    // 窗口恢复后沿用截图器的有界恢复（必要时重建 session）；更新期间或远程前台未确认时只探测画面。
                    using var frame = CaptureStartupFrame(bound, noRetry: waitingForUpdate || !wasForeground);
                    var observation = frame == null ? default
                        : GameResourceUpdateDetector.Observe(frame, recognizeNonUpdate: waitingForUpdate);
                    VerifyWindow();
                    if (frame != null) windowRecoveryLogged = false;
                    inspect(observation, requireMainUi =>
                    {
                        if (RunnerContext.Instance.IsSuspend || scope?.Purchase?.Progress.Paused == true) return false;
                        if (remoteWindow != null && (!overlayRecovery!.PrepareGameForeground(remoteWindow, VerifyWindow, TaskControl.Logger)
                                                     || !wasForeground)) return false;
                        if (frame == null || bound.Window.IsMinimized
                            || (bound.Window.RequiresForeground && !bound.Window.IsForeground)) return false;
                        var ready = CheckStartupScreen(frame, VerifyWindow, remoteWindow, requireMainUi);
                        if (!ready && !waitingLogged)
                        {
                            waitingLogged = true;
                            TaskControl.Logger.LogInformation("游戏尚未就绪，等待登录、加载和领奖完成后执行任务（普通等待最长5分钟，可随时停止）");
                        }
                        return ready;
                    });
                }, ct, VerifyOwnership,
                restartGame: restartCfg == null ? null : (token, verifyNoUpdate) => RestartGameForStartupAsync(runtime, restartCfg, token, VerifyOwnership, verifyNoUpdate),
                restartAfter: restartCfg == null ? null : TimeSpan.FromSeconds(Math.Max(30, restartCfg.MultiplayerRestartGameAfterSeconds)),
                softRecover: restartCfg == null ? null : (token, verifyNoUpdate) => SoftRecoverToMainUiAsync(token, VerifyOwnership, verifyNoUpdate),
                softRecoverAfter: restartCfg == null ? null : TimeSpan.FromSeconds(Math.Min(60, Math.Max(30, restartCfg.MultiplayerRestartGameAfterSeconds) / 2)),
                logger: TaskControl.Logger, waitForPurchase: scope?.Purchase is { } run ? run.WaitForInputAsync : null,
                canRecover: () => !windowRecoveryLogged && !RunnerContext.Instance.IsSuspend
                    && runtime.Current?.Window is { IsMinimized: false } window
                    && (!window.RequiresForeground || window.IsForeground));
            VerifyOwnership();
            return TaskRunResult.Ran;
        }
        catch (OperationCanceledException) when (scope?.Purchase is { Stopped: false })
        {
            // 仅启动步骤中断，未收到本轮撤销。环境失效由持有原窗口身份的配置组单独上报。
            scope.Observe(TaskRunResult.Failed);
            TaskControl.Logger.LogWarning("团购启动等待中断，未进入配置组，正在核对原游戏窗口");
            return TaskRunResult.Failed;
        }
        catch (OperationCanceledException)
        {
            var result = scope?.Result == TaskRunResult.Preempted ? TaskRunResult.Preempted : TaskRunResult.Cancelled;
            scope?.Observe(result);
            TaskControl.Logger.LogInformation("启动等待已取消，未开始执行任务");
            return result;
        }
        catch (Exception ex)
        {
            scope?.Observe(TaskRunResult.Failed);
            TaskControl.Logger.LogError(ex, "游戏启动准备失败，未开始执行任务：{Message}", ex.Message);
            return TaskRunResult.Failed;
        }
    }

    /// <summary>
    /// 外部前置（账号核对等）发现游戏刚由 BGI 冷启动时调用：沿用任务启动同一套就绪判断，
    /// 处理登录/领奖界面并等待游戏进入可操作界面（普通等待最长5分钟，资源更新单独等待，跟随调用方令牌取消）。
    /// </summary>
    internal static Task WaitColdStartedGameReadyAsync(CancellationToken ct)
        => WaitColdStartedGameReadyAsync(App.GetService<GameRuntimeService>()!, ct);

    internal static Task WaitColdStartedGameReadyAsync(GameRuntimeService runtime, CancellationToken ct,
        GameRuntime? exited = null, Action? verifyRecovery = null, bool allowRuntimeStart = true,
        GameResourceUpdateWait? existingResourceUpdateWait = null)
    {
        var waitingLogged = false;
        var requiredBinding = allowRuntimeStart ? null : runtime.Current;
        void Verify()
        {
            ct.ThrowIfCancellationRequested();
            verifyRecovery?.Invoke();
            if (requiredBinding != null && !ReferenceEquals(runtime.Current, requiredBinding))
                throw new InvalidOperationException("等待重新登录时游戏运行绑定已变更");
        }

        return GameTaskStartupGate.PrepareWithResourceUpdateAsync(true,
            token => !allowRuntimeStart ? Task.FromResult(exited == null && requiredBinding != null)
                : exited != null ? runtime.StartAfterGameExitAsync(exited, token)
                : runtime.IsRunning ? Task.FromResult(true) : runtime.StartAsync(token),
            (token, waitingForUpdate, inspect) =>
            {
                using var pause = TaskTriggerDispatcher.Instance().PauseForInference();
                Verify();
                if (runtime.Current is not { } active || !TaskContext.Instance().IsInitialized) return;
                // 旧锄地令牌已取消，或正保护资源更新：截图暂不可用时继续等，不执行旧任务的截图恢复。
                using var frame = CaptureStartupFrame(active, noRetry: waitingForUpdate || exited != null || !allowRuntimeStart);
                if (frame == null) return;
                var observation = GameResourceUpdateDetector.Observe(frame, recognizeNonUpdate: waitingForUpdate);
                Verify();
                inspect(observation, requireMainUi =>
                {
                    var ready = CheckStartupScreen(frame, Verify, requireMainUi: requireMainUi || !allowRuntimeStart);
                    if (exited == null && !ready && !waitingLogged)
                    {
                        waitingLogged = true;
                        TaskControl.Logger.LogInformation("游戏刚启动，等待登录、加载和领奖完成后再核对账号（普通等待最长5分钟，可随时停止）");
                    }
                    return ready;
                });
            }, ct, verifyRecovery, logger: TaskControl.Logger, existingResourceUpdateWait: existingResourceUpdateWait);
    }

    // 启动指令主动准备窗口，不依赖运行期间的失焦恢复开关。恢复请求后必须等下一轮新画面。
    internal static bool PrepareStartupWindow(IGameWindow window, bool paused, bool requireForeground, Action verifyOwnership)
    {
        verifyOwnership();
        if (paused) return false;
        if (!window.IsMinimized && (!requireForeground || !window.RequiresForeground || window.IsForeground)) return true;
        verifyOwnership();
        window.Activate();
        return false;
    }

    private static ImageRegion? CaptureStartupFrame(GameRuntime runtime, bool noRetry)
    {
        if (!noRetry) return TaskControl.CaptureToRectArea();
        if (!runtime.Window.IsAlive || !runtime.Capture.IsCapturing)
            throw new InvalidOperationException("等待游戏就绪时游戏或截图器已停止");
        var captured = runtime.Capture.Capture();
        if (captured == null) return null;
        try
        {
            var frame = new CaptureContent(captured.Frame, 0, 0).CaptureRectArea;
            frame.CaptureFrameIdentity = captured.FrameIdentity;
            return frame;
        }
        catch
        {
            captured.Dispose();
            throw;
        }
    }

    private static bool CheckStartupScreen(ImageRegion frame, Action verifyOwnership, IGameWindow? remoteWindow = null, bool requireMainUi = false)
    {
        // 沿用 UID 登录准备的识别资源；先处理登录/领奖遮挡，再判断原有的游戏内就绪界面。
        using var chooseEnter = frame.Find(RecognitionAssets.Get("GameLoading", "ChooseEnterGame", frame));
        using var enterGame = frame.Find(RecognitionAssets.Get("GameLoading", "EnterGame", frame));
        using var primogem = frame.Find(ElementRecognition.Get("Primogem", frame));
        Action? click = null;
        string? screenName = null;
        if (chooseEnter.IsExist())
        {
            click = () => chooseEnter.Click();
            screenName = "进入游戏确认";
        }
        else if (enterGame.IsExist())
        {
            click = () => enterGame.Click();
            screenName = "登录界面";
        }
        else if (Bv.IsInBlessingOfTheWelkinMoon(frame) || primogem.IsExist())
        {
            click = () => GameCaptureRegion.GameRegion1080PPosClick(100, 100);
            screenName = "月卡或原石领取界面";
        }

        if (click is null && (Bv.IsInMainUi(frame) || (!requireMainUi && (Bv.IsInAnyClosableUi(frame) || Bv.IsInDomain(frame)))))
        {
            if (remoteWindow == null) return true;
            verifyOwnership();
            return remoteWindow.IsForeground;
        }

        verifyOwnership();
        if (!(remoteWindow?.IsForeground ?? SystemControl.IsGenshinImpactActive()))
        {
            // 远程冷启动回到前台闸门，不能使用切换前的识别结果点游戏。
            if (remoteWindow == null) SystemControl.ActivateWindow();
            return false;
        }
        if (click is not null)
        {
            verifyOwnership();
            if (ExecutionScope.Current?.Purchase?.Progress.Paused == true) return false;
            click();
            TaskControl.Logger.LogInformation("任务启动前：识别到{Screen}，点击后等待游戏就绪", screenName);
        }
        // 未识别的画面只等待，不对加载画面盲按 Esc/Enter。
        return false;
    }
}
