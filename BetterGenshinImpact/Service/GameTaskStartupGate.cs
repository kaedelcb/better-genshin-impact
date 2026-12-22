using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.GameLoading;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Service;

/// <summary>运行环境绑定与界面就绪是两个条件；每次启动独立确认，不能复用上次的就绪状态。</summary>
internal static class GameTaskStartupGate
{
    // probe 在持有本帧及其识别租约期间提交一次观察；只有闸门允许时才调用该帧的就绪检查/点击。
    // checkReady 的参数为是否必须核对真实主界面（曾等待资源更新）。无可用帧时提交 Unknown 及恒 false 的检查。
    internal delegate void FrameInspector(GameResourceUpdateObservation observation, Func<bool, bool> checkReady);
    internal delegate void ScreenProbe(CancellationToken ct, bool waitingForUpdate, FrameInspector inspect);

    private sealed class StartupRecoveryDeferredException : Exception
    {
    }

    // 保留原 bool 入口供无需资源更新探测的调用方和既有测试使用。
    internal static Task PrepareAsync(bool waitForMainUi,
        Func<CancellationToken, Task<bool>> ensureRuntime,
        Func<CancellationToken, bool> checkReady,
        CancellationToken ct,
        Action? verifyOwnership = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeProvider? timeProvider = null,
        TimeSpan? timeout = null,
        Func<CancellationToken, Task<bool>>? restartGame = null,
        TimeSpan? restartAfter = null,
        Func<CancellationToken, Task>? softRecover = null,
        TimeSpan? softRecoverAfter = null)
        => PrepareWithResourceUpdateAsync(waitForMainUi, ensureRuntime,
            (token, waitingForUpdate, inspect) => inspect(new(GameResourceUpdateState.NotUpdating), requireMainUi => checkReady(token)),
            ct, verifyOwnership, delay, timeProvider, timeout,
            restartGame == null ? null : (token, _) => restartGame(token), restartAfter,
            softRecover == null ? null : (token, _) => softRecover(token), softRecoverAfter);

    internal static async Task PrepareWithResourceUpdateAsync(bool waitForMainUi,
        Func<CancellationToken, Task<bool>> ensureRuntime,
        ScreenProbe probeScreen,
        CancellationToken ct,
        Action? verifyOwnership = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeProvider? timeProvider = null,
        TimeSpan? timeout = null,
        Func<CancellationToken, Action, Task<bool>>? restartGame = null,
        TimeSpan? restartAfter = null,
        Func<CancellationToken, Action, Task>? softRecover = null,
        TimeSpan? softRecoverAfter = null,
        ILogger? logger = null,
        GameResourceUpdateWait? existingResourceUpdateWait = null,
        Func<CancellationToken, Task>? waitForPurchase = null,
        Func<bool>? canRecover = null)
    {
        void Verify()
        {
            ct.ThrowIfCancellationRequested();
            verifyOwnership?.Invoke();
        }

        Verify();
        bool started;
        try { started = await ensureRuntime(ct); }
        catch
        {
            // 停止可能同时关闭窗口/截图器；此时以停止为准，不把它误记成启动故障。
            Verify();
            throw;
        }
        Verify();
        if (!started)
            throw new InvalidOperationException("游戏运行环境未就绪，未开始执行任务");

        // 七圣召唤、音游等由调用方明确选择的特殊入口，只准备运行环境。
        if (!waitForMainUi) return;

        delay ??= Task.Delay;
        timeProvider ??= TimeProvider.System;
        var limit = timeout ?? TimeSpan.FromMinutes(5);
        var start = timeProvider.GetTimestamp();
        var updateWait = existingResourceUpdateWait ?? new GameResourceUpdateWait(timeProvider, logger);
        var requireMainUi = false;
        long? updateExitFrame = null;

        GameResourceUpdateWaitStatus ObserveUpdate(GameResourceUpdateObservation observation)
        {
            Verify();
            var status = updateWait.Observe(observation, ct);
            if (status == GameResourceUpdateWaitStatus.Completed)
            {
                // 下载完成不是登录完成；给后续登录/加载完整的普通等待时间，并重新获取新帧。
                start = timeProvider.GetTimestamp();
                updateExitFrame = observation.FrameIdentity;
                requireMainUi = true;
            }
            return status;
        }

        void VerifyNoUpdateBeforeInput()
        {
            Verify();
            // 软恢复可能有多步输入。若中途看到更新，先记录到同一个等待器，再中断恢复，避免继续发送按键。
            probeScreen(ct, updateWait.IsWaiting, (observation, _) =>
            {
                if (ObserveUpdate(observation) != GameResourceUpdateWaitStatus.NotUpdating)
                    throw new StartupRecoveryDeferredException();
            });
            Verify();
            if (canRecover?.Invoke() == false) throw new StartupRecoveryDeferredException();
        }

        // 到点仍未就绪时只重启一次；重启后重新计时，给新游戏完整的就绪等待时间。
        // 软恢复（回到主界面）早于重启，只做一次；失败不影响后续重启。
        var softRecoverPending = softRecover != null && softRecoverAfter is { } soft && soft > TimeSpan.Zero;
        var restartPending = restartGame != null && restartAfter is { } after && after > TimeSpan.Zero;
        await Task.Run(async () =>
        {
            while (true)
            {
                Verify();
                if (waitForPurchase != null)
                {
                    var before = timeProvider.GetTimestamp();
                    await waitForPurchase(ct);
                    start += timeProvider.GetTimestamp() - before;
                    Verify();
                }
                var inspected = false;
                var ready = false;
                var recover = false;
                var restart = false;
                void Inspect(GameResourceUpdateObservation observation, Func<bool, bool> checkReady)
                {
                    if (inspected) throw new InvalidOperationException("一次启动探测不能重复提交同一游戏帧");
                    inspected = true;
                    if (ObserveUpdate(observation) != GameResourceUpdateWaitStatus.NotUpdating) return;

                    var elapsed = timeProvider.GetElapsedTime(start);
                    var fresh = !updateExitFrame.HasValue || observation.FrameIdentity != updateExitFrame;
                    if (fresh && observation.FrameIdentity.HasValue) updateExitFrame = null;
                    // 窗口尚在还原或任务暂停时，只等待窗口和新画面，保留原有的一次恢复/重启机会。
                    if (fresh && softRecoverPending && elapsed >= softRecoverAfter!.Value && canRecover?.Invoke() != false)
                    {
                        recover = true;
                        return;
                    }
                    if (fresh && restartPending && elapsed >= restartAfter!.Value && canRecover?.Invoke() != false)
                    {
                        restart = true;
                        return;
                    }
                    if (elapsed >= limit)
                        throw new TimeoutException("等待游戏就绪超时，登录、加载或领奖尚未完成（也请检查游戏分辨率是否为 1920x1080），未开始执行任务");

                    // 只有检查更新及超时/恢复决策之后才可在本帧识别登录按钮、点击或判定就绪。
                    if (fresh) ready = checkReady(requireMainUi);
                }

                try
                {
                    probeScreen(ct, updateWait.IsWaiting, Inspect);
                    if (!inspected) Inspect(default, _ => false);
                }
                catch
                {
                    Verify();
                    throw;
                }
                // 识别期间收到停止时，即使当前帧已是主界面，也不能放行旧任务。
                Verify();
                if (ready) return;

                if (recover)
                {
                    softRecoverPending = false;
                    try { await softRecover!(ct, VerifyNoUpdateBeforeInput); }
                    catch (StartupRecoveryDeferredException) { }
                    catch (GameResourceUpdateTimeoutException) { throw; }
                    catch (OperationCanceledException) { throw; }
                    catch { Verify(); }
                    Verify();
                    continue;
                }

                if (restart)
                {
                    restartPending = false;
                    bool restarted;
                    try { restarted = await restartGame!(ct, VerifyNoUpdateBeforeInput); }
                    catch (StartupRecoveryDeferredException)
                    {
                        // 停止运行环境前发现更新或窗口不可操作，本次尚未重启；窗口就绪后仍可按配置恢复。
                        restartPending = true;
                        continue;
                    }
                    catch
                    {
                        Verify();
                        throw;
                    }
                    Verify();
                    // 无法重启（取不到启动路径等）时不动游戏，按原超时规则继续等。
                    if (restarted) start = timeProvider.GetTimestamp();
                    continue;
                }

                // 点击后跨帧等待；所有等待绑定本次令牌，不读取后来任务替换的全局令牌。
                await delay(TimeSpan.FromSeconds(1), ct);
            }
        }, ct);
    }
}
