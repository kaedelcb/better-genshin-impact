using BetterGenshinImpact.Core.Input;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Model.Area;
using Fischless.GameCapture;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;
using System.Net.NetworkInformation;
using BetterGenshinImpact.GameTask.Common.Job;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.AutoFight.Assets;
using System.Linq;
using BetterGenshinImpact.Core.Recognition;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.AutoWood.Assets;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.Core.Simulator.Extensions;

namespace BetterGenshinImpact.GameTask.Common;

public partial class TaskControl
{
    // 读取任务占用状态不需要初始化完整应用；首次实际记录日志时再获取服务。
    private static readonly Lazy<ILogger> TaskLogger = new(() => App.GetLogger<TaskControl>());
    public static ILogger Logger => TaskLogger.Value;

    public static readonly SemaphoreSlim TaskSemaphore = new(1, 1);
    
    private static DateTime _lastCheckTime = DateTime.MinValue;
    private static DateTime _lastCheckTimeEnter = DateTime.MinValue;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(TaskContext.Instance().Config.OtherConfig.NetworkDetectionInterval);
    private static readonly TimeSpan CheckIntervalWin = TimeSpan.FromSeconds(30);
    // 网络检查门控（spec network-check-ping-concurrent-reuse-crash-fix）：
    // Wait(0) 非阻塞抢门，保证同一时刻只有一个 CheckNetworkStatusAsync 执行者，
    // 消除对 Ping 实例的并发重入以及 _lastCheckTime/_networkFailureCount/IsSuspendedByNetwork 的并发竞态。
    private static readonly SemaphoreSlim _networkCheckGate = new(1, 1);
    // 恢复单飞门控（spec network-recovery-statemachine-never-exits-suspend-fix / D-2）：
    // 与 _networkCheckGate（5s 检查门控）区分。Wait(0) 抢门标记"恢复进行中"，
    // 抢不到说明已有一个 NetworkRecovery.Start 在跑 → 本次跳过，不重启、不重置 RecoveryNetworkDone。
    private static readonly SemaphoreSlim _networkRecoveryGate = new(1, 1);
    private static readonly bool NetworkDetectionConfig = TaskContext.Instance().Config.OtherConfig.NetworkDetectionConfig;
    private static int _networkFailureCount = 0;

    // 网络恢复自锁修复（spec network-recovery-statemachine-never-exits-suspend-fix）：
    // NetworkRecovery.Start 通过 WaitForElement* → TaskControl.Delay → NewRetry.Do(() => TrySuspend())
    // 重入 TrySuspend；此时 IsSuspendedByNetwork 仍为 true，重入的 TrySuspend 会在 while 循环里
    // 无限 Thread.Sleep 空转不返回，导致 Delay 不返回、Start 永远走不到结尾清除标志 => 死锁。
    // 用 AsyncLocal 标记"当前执行栈正处于网络恢复中"（能随 await 流转到 Start 内部所有 Delay），
    // 恢复栈内的 TrySuspend 不因 IsSuspendedByNetwork 阻塞，使恢复得以跑到终点解除暂停。
    // 顶层任务循环不设此标志，继续等待直到恢复真正完成。
    private static readonly AsyncLocal<bool> _inNetworkRecovery = new();

    private static RecognitionObject GetConfirmRa(bool isOcrMatch = false,params string[] targetText)
    {
        using var screenArea = CaptureToRectArea();
        var x = (int)(screenArea.Width * 0.3);
        var y = (int)(screenArea.Height * 0.1);
        var width = (int)(screenArea.Width * 0.65);
        var height = (int)(screenArea.Height * 0.87);
        
        return isOcrMatch ? RecognitionObject.OcrMatch(x, y, width, height, targetText) : 
            RecognitionObject.Ocr(x, y, width, height);
    }
    
    public static bool IsSuspendedByNetwork { get; set; } = false;
    
    public static bool IsSuspendedByWindow { get; set; } = false;

    private static bool _isBless = false;

    private static async Task CheckNetworkStatusAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // 门控：非阻塞抢门。抢不到说明已有一个检查在跑，本次立即返回（等价于被节流跳过，
        // 符合 §3.2 preservation：同一时刻只跑一个，其余跳过）。
        if (!_networkCheckGate.Wait(0))
        {
            return;
        }

        try
        {
            if (DateTime.UtcNow - _lastCheckTime < CheckInterval)
            {
                if (DateTime.UtcNow - _lastCheckTimeEnter > CheckIntervalWin)
                { 
                    _lastCheckTimeEnter = DateTime.UtcNow;
                    using var qq = CaptureToRectArea();
                    using var okRa = qq.Find(AutoFightAssets.Get(qq).ConfirmRaZ);
                    using var enterRa = qq.Find(AutoWoodAssets.Instance.ExitSwitchRo);
                    //如果现在是4点到4点5分内
                    if (DateTime.UtcNow.Hour == 4 && DateTime.UtcNow.Minute >= 0 && DateTime.UtcNow.Minute < 3)
                    {
                        if ((Bv.IsInBlessingOfTheWelkinMoon(qq)) && !_isBless)   
                        {
                            try
                            {
                                Logger.LogInformation("空月任务4点检测执行");
                                _isBless = true;
                                new BlessingOfTheWelkinMoonTask().Start(CancellationToken.None).Wait(10000);
                            }
                            catch (TaskCanceledException)
                            {
                                Logger.LogWarning("空月任务执行取消");
                            }
                            catch (TimeoutException)
                            {
                                Logger.LogWarning("空月任务执行超时");
                            }
                            catch (Exception ex)
                            {
                                Logger.LogError(ex, "空月任务执行失败");
                            }
                            finally
                            {
                                Logger.LogDebug("空月任务4点检测执行完毕");
                            }
                        }
                    }
                    
                    if (okRa.IsExist()|| enterRa.IsExist())
                    {
                        var enter = qq.FindMulti(GetConfirmRa());
                        using var enterDone = enter.FirstOrDefault(t =>
                            Regex.IsMatch(t.Text, "连接已断开") || Regex.IsMatch(t.Text, "点击进入") || Regex.IsMatch(t.Text, "更新通知"));
                        if (enterDone != null)
                        {
                            IsSuspendedByWindow = true;
                            Logger.LogWarning("点击: {enterDone.Text}",enterDone.Text);
                            if (!ct.CanBeCanceled && enterRa.IsExist()) enterDone.Click();
                        }
                        else
                        {
                            return;
                        }
                    }
                    
                }
                else
                {
                    return;
                }
            }
            
            _lastCheckTime = DateTime.UtcNow;

            var isSuspend = false; 
            try
            {
                using var ping = new Ping();
                var reply = ct.CanBeCanceled
                    ? await ping.SendPingAsync(TaskContext.Instance().Config.OtherConfig.NetworkDetectionUrl, 1000).WaitAsync(ct)
                    : ping.Send(TaskContext.Instance().Config.OtherConfig.NetworkDetectionUrl);
                ct.ThrowIfCancellationRequested();
                isSuspend = reply.Status != IPStatus.Success;
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                Logger.LogError(ex, "网络状态检查：错误");
                isSuspend = true;
            }

            ct.ThrowIfCancellationRequested();

            // 恢复触发逻辑移出 ping 的 try/catch：无论 ping.Send 成功还是抛异常（如 DNS 解析失败），
            // 只要处于挂起态就驱动 NetworkRecovery.Start，使真实网络恢复后能自愈解除挂起。
            // spec network-recovery-skipped-on-ping-dns-exception-fix
            // 用独立 try/catch/finally 包裹，保持原语义：
            //  - 恢复块自身抛出的异常同样被吞并记为失败（原来恢复块在 ping 的 try 内，异常由同一 catch(Exception) 捕获）；
            //  - 失败计数/归零逻辑放在 finally，保证无论恢复块是否抛异常都执行（等价原内层 finally）。
            var enteredRecovery = false;
            var recoverySucceeded = false;
            try
            {
                if (NetworkRecoveryDecisions.ShouldEnterRecovery(IsSuspendedByNetwork, IsSuspendedByWindow))
                {
                    enteredRecovery = true;
                    if (ct.CanBeCanceled) IsSuspendedByNetwork = true;
                    Logger.LogWarning(IsSuspendedByWindow ? "窗口弹窗状态恢复中..." : "网络恢复中...");

                    // 单飞门控（D-2）：Wait(0) 抢恢复门。抢不到 => 已有一个 Start 在跑 => 本次跳过，
                    // 绝不重复启动、绝不触发 Start 开头的 RecoveryNetworkDone=false 重置。
                    if (NetworkRecoveryDecisions.ShouldStartNewRecovery(recoveryInProgress: !_networkRecoveryGate.Wait(0)))
                    {
                        try
                        {
                            // D-1：不再 .Wait(10000) 截断，await 让 Start 跑到自身终点
                            // （内部 WaitForElementAppear(PaimonMenuRo, ..., 60, 1000) 60s 上限兜底）。
                            // 关键：置 AsyncLocal 标志，使 Start 内部所有经 Delay 重入的 TrySuspend
                            // 不因 IsSuspendedByNetwork 阻塞（否则恢复流程自锁，永远走不到结尾清除标志）。
                            _inNetworkRecovery.Value = true;
                            if (ct.CanBeCanceled)
                                await RecoverNetworkWithProtectionAsync(ct);
                            else
                                await NetworkRecovery.Start(CancellationToken.None);
                        }
                        finally
                        {
                            _inNetworkRecovery.Value = false;
                            _networkRecoveryGate.Release();
                        }
                    }
                    else
                    {
                        Logger.LogDebug("网络恢复已在进行中，跳过重复启动");
                    }

                    // D-3：解除权威信号来自恢复流程成功（RecoveryNetworkDone），与 ping 解耦。
                    recoverySucceeded = NetworkRecovery.RecoveryNetworkDone;
                }
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                Logger.LogError(ex, "网络状态检查：错误");
                // 恢复器自身异常不能反复重建60秒预算；保留现场，显式等待用户继续。
                if (ct.CanBeCanceled) await WaitForEnvironmentUserAsync(ct);
            }
            finally
            {
                ct.ThrowIfCancellationRequested();
                var pingFailed = isSuspend; // isSuspend 此时即首个 ping(www.baidu.com) 是否失败/抛异常

                if (NetworkRecoveryDecisions.ShouldClearNetworkSuspend(recoverySucceeded, enteredRecovery, pingFailed))
                {
                    _networkFailureCount = 0;
                    IsSuspendedByNetwork = false;
                }
                else if (NetworkRecoveryDecisions.ShouldCountPingFailure(recoverySucceeded, enteredRecovery, pingFailed))
                {
                    _networkFailureCount++;
                    if (_networkFailureCount >= 3 && (!ct.CanBeCanceled || !HasRecentVerifiedGameResponse))
                    {
                        try
                        {
                            using var ping2 = new Ping();
                            var reply2 = ct.CanBeCanceled
                                ? await ping2.SendPingAsync("www.qq.com", 1000).WaitAsync(ct)
                                : ping2.Send("www.qq.com");
                            ct.ThrowIfCancellationRequested();
                            if (reply2.Status != IPStatus.Success)
                            {
                                IsSuspendedByNetwork = true;
                            }
                        }
                        catch (Exception ex)
                        {
                            ct.ThrowIfCancellationRequested();
                            Logger.LogError(ex, "网络状态检查：错误");
                            IsSuspendedByNetwork = true;
                        }
                    }
                }
                // 其余情形（进入恢复但未成功且非"未进入+ping失败"）：静默保持现状，
                // 不清除也不累加，等下一轮单飞恢复继续推进。
            }
            return;
        }
        finally
        {
            // 无论走哪个 return（节流跳过 / 窗口分支 / 正常完成 / 异常），都保证释放门控，绝不死锁。
            _networkCheckGate.Release();
        }
    }

    // 超时等待期间的网络可达判定：任一检测地址 ping 通即可，只读不发键鼠。
    private static async Task<bool> IsEnvironmentNetworkReachableAsync(CancellationToken ct)
    {
        foreach (var host in new[] { TaskContext.Instance().Config.OtherConfig.NetworkDetectionUrl, "www.qq.com" })
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(host)) continue;
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(host, 1000).WaitAsync(ct);
                if (reply.Status == IPStatus.Success) return true;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        return false;
    }

    public static void CheckAndSleep(int millisecondsTimeout)
    {
        InputHub.ThrowIfOperationCancelled();
        TrySuspend();
        CheckAndActivateGameWindow();
        InputHub.WaitInOperation(millisecondsTimeout);
    }

    public static void Sleep(int millisecondsTimeout)
    {
        InputHub.ThrowIfOperationCancelled();
        NewRetry.Do(() =>
        {
            InputHub.ThrowIfOperationCancelled();
            TrySuspend();
            CheckAndActivateGameWindow();
        }, TimeSpan.FromSeconds(1), 100);
        InputHub.WaitInOperation(millisecondsTimeout);
    }

    private static bool IsKeyPressed(User32.VK key)
    {
        // 获取按键状态
        var state = User32.GetAsyncKeyState((int)key);

        // 检查高位是否为 1（表示按键被按下）
        return (state & 0x8000) != 0;
    }

    public static void TrySuspend(CancellationToken ct = default)
    {
        if (!InputHub.CurrentOperationToken.HasValue)
        {
            TrySuspendCore(ct);
            ThrowIfTeleportStepInterrupted(ct);
            return;
        }

        using var operationLink = InputHub.CombineOperationToken(ct, out var combined);
        try
        {
            InputHub.ThrowIfOperationCancelled();
            TrySuspendCore(combined);
            ThrowIfTeleportStepInterrupted(combined);
            InputHub.ThrowIfOperationCancelled();
        }
        catch (OperationCanceledException)
        {
            InputHub.ThrowIfOperationCancelled();
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static void TrySuspendCore(CancellationToken ct)
    {
        ct = GetEnvironmentToken(ct);
        ct.ThrowIfCancellationRequested();
        if (NetworkDetectionConfig) ScheduleNetworkCheck();
        if (_inNetworkRecovery.Value)
        {
            // 主任务/保护调用已经持有暂停状态；恢复线程只服从用户暂停，不能重复改写恢复点和拾取计数。
            while (RunnerContext.Instance.IsSuspend)
            {
                if (ct.WaitHandle.WaitOne(100)) ct.ThrowIfCancellationRequested();
            }
            ct.ThrowIfCancellationRequested();
            return;
        }
        // 恢复自锁修复：若当前执行栈正处于网络恢复中（AsyncLocal 标志），本次 TrySuspend
        // 不把"网络暂停"计入阻塞条件——否则恢复流程的 Delay 会在此永久空转，导致恢复自锁。
        // 手动暂停（RunnerContext.Instance.IsSuspend）仍然生效。
        var networkBlocking = IsSuspendedByNetwork && !_inNetworkRecovery.Value;
        if (!RunnerContext.Instance.IsSuspend && !networkBlocking) return;
        var suspended = false;
        var acknowledged = false;
        var suspendables = RunnerContext.Instance.SuspendableDictionary.Values.ToArray();
        try
        {
            while (RunnerContext.Instance.IsSuspend || (IsSuspendedByNetwork && !_inNetworkRecovery.Value))
            {
                ct.ThrowIfCancellationRequested();
                if (RunnerContext.Instance.IsSuspend && _environmentLifetime == null)
                {
                    IsSuspendedByNetwork = false;
                    NetworkRecovery.RecoveryNetworkDone = true;
                }
                if (!suspended)
                {
                    RunnerContext.Instance.StopAutoPick();
                    suspended = true;
                    if (_environmentLifetime != null) InputHub.ReleaseAll();
                    InputHub.WaitInOperation(300); // 等暂停快捷键释放。
                    foreach (User32.VK key in Enum.GetValues(typeof(User32.VK)))
                    {
                        if (IsKeyPressed(key)) InputHub.Foreground.Keyboard.KeyUp(key);
                    }
                    Logger.LogWarning(IsSuspendedByNetwork ? "网络检测失败触发暂停，等待解除" : "快捷键触发暂停，等待解除");
                    foreach (var item in suspendables) item.Suspend();
                    SetTeleportStepPaused(true);
                    Interlocked.Increment(ref _environmentPauseDepth);
                    acknowledged = true;
                }
                if (IsSuspendedByNetwork) ScheduleNetworkCheck();
                if (ct.WaitHandle.WaitOne(100)) ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            if (suspended)
            {
                if (acknowledged)
                {
                    Interlocked.Decrement(ref _environmentPauseDepth);
                    SetTeleportStepPaused(false);
                }
                foreach (var item in suspendables) item.Resume();
                RunnerContext.Instance.ResumeAutoPick();
                if (!ct.IsCancellationRequested) Logger.LogWarning("暂停已经解除");
            }
        }
    }

    // throwOnForegroundLost：Cfg=Off 严格模式下，前台不是原神时是否抛 RetryException。
    //  - 默认 true = 现有行为，Sleep/Delay/CheckAndSleep 调用方不传参，逐字节不变
    //    （它们外层有 NewRetry.Do(..., 1s, 100) 节流，严格模式抛异常是用户预期）。
    //  - 仅 CaptureGameImage 恢复循环传 false：不抛异常、不抢焦点、直接 return，
    //    让循环继续走到尾部 200ms Thread.Sleep 节流后重试，从根因消除零延迟忙循环。
    // 决议见 spec focus-lost-minimized-capture-busyloop-crash-fix / bugfix.md §Resolved Decisions D-2。
    /// <summary>
    /// 薄转发：实现已整体搬入 WindowFocusRecoveryService（T1 批量收口 E2，方法体逐 token 一致搬移）。
    /// 签名不变 → Sleep/Delay/CheckAndSleep/CaptureGameImage 五处调用点零改动。
    /// </summary>
    private static void CheckAndActivateGameWindow(bool throwOnForegroundLost = true)
    {
        WindowFocusRecoveryService.CheckAndActivateGameWindow(throwOnForegroundLost);
    }

    public static void Sleep(int millisecondsTimeout, CancellationToken ct)
    {
        if (InputHub.CurrentOperationToken.HasValue)
        {
            using var operationLink = InputHub.CombineOperationToken(ct, out var combined);
            try
            {
                if (!PrepareOperationWait(millisecondsTimeout, combined)) return;
                InputHub.WaitInOperation(millisecondsTimeout, ct);
                InputHub.ThrowIfOperationCancelled();
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                InputHub.ThrowIfOperationCancelled();
                ct.ThrowIfCancellationRequested();
                throw;
            }
            return;
        }

        if (ct.IsCancellationRequested)
        {
            throw new NormalEndException("取消自动任务");
        }

        if (millisecondsTimeout <= 0)
        {
            return;
        }

        NewRetry.Do(() =>
        {
            if (ct.IsCancellationRequested)
            {
                throw new NormalEndException("取消自动任务");
            }
            TrySuspend(ct);
            CheckAndActivateGameWindow();
        }, TimeSpan.FromSeconds(1), 100);
        Thread.Sleep(millisecondsTimeout);
        if (ct.IsCancellationRequested)
        {
            throw new NormalEndException("取消自动任务");
        }
    }

    public static async Task Delay(int millisecondsTimeout, CancellationToken ct)
    {
        if (InputHub.CurrentOperationToken.HasValue)
        {
            using var operationLink = InputHub.CombineOperationToken(ct, out var combined);
            try
            {
                if (!PrepareOperationWait(millisecondsTimeout, combined)) return;
                await InputHub.DelayInOperation(millisecondsTimeout, ct);
                InputHub.ThrowIfOperationCancelled();
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                InputHub.ThrowIfOperationCancelled();
                ct.ThrowIfCancellationRequested();
                throw;
            }
            return;
        }

        if (ct is { IsCancellationRequested: true })
        {
            throw new NormalEndException("取消自动任务");
        }

        if (millisecondsTimeout <= 0)
        {
            return;
        }

        NewRetry.Do(() =>
        {
            if (ct is { IsCancellationRequested: true })
            {
                throw new NormalEndException("取消自动任务");
            }
            TrySuspend(ct);
            CheckAndActivateGameWindow();
        }, TimeSpan.FromSeconds(1), 100);
        await Task.Delay(millisecondsTimeout, ct);
        if (ct is { IsCancellationRequested: true })
        {
            throw new NormalEndException("取消自动任务");
        }
    }

    private static bool PrepareOperationWait(int millisecondsTimeout, CancellationToken ct)
    {
        InputHub.ThrowIfOperationCancelled();
        ct.ThrowIfCancellationRequested();
        if (millisecondsTimeout <= 0) return false;
        NewRetry.Do(() =>
        {
            InputHub.ThrowIfOperationCancelled();
            ct.ThrowIfCancellationRequested();
            TrySuspend(ct);
            CheckAndActivateGameWindow();
        }, TimeSpan.FromSeconds(1), 100);
        return true;
    }

    /// <summary>
    /// 模拟长按指定动作。使用 try/finally 块确保在任务被取消或发生异常时，按键也能安全释放，防止卡键。
    /// </summary>
    /// <param name="action">需要模拟的游戏动作（如元素战技、普通攻击等）</param>
    /// <param name="holdMs">长按持续的时间（毫秒）</param>
    /// <param name="ct">用于监控任务取消的取消令牌</param>
    public static async Task SimulateHoldActionAsync(GIActions action, int holdMs, CancellationToken ct)
    {
        try
        {
            InputHub.Foreground.SimulateAction(action, KeyType.KeyDown);
            await Delay(holdMs, ct);
        }
        finally
        {
            InputHub.Foreground.SimulateAction(action, KeyType.KeyUp);        
        }
    }

    /// <summary>
    /// 模拟长按元素战技（如万叶长E）。包含释放前摇、长按以及释放后的缓冲延时。
    /// </summary>
    /// <param name="holdMs">元素战技按住的时间（毫秒）</param>
    /// <param name="ct">用于监控任务取消的取消令牌</param>
    /// <param name="releaseLeftMouseBefore">是否在按下元素战技前先松开鼠标左键，避免输入冲突，默认 true</param>
    /// <param name="releaseLeftMouseDelayMs">松开鼠标左键后的缓冲时间（毫秒），默认 10ms</param>
    /// <param name="postKeyUpDelayMs">元素战技释放后的缓冲时间（毫秒），默认 50ms</param>
    public static async Task SimulateHoldElementalSkillAsync(
        int holdMs,
        CancellationToken ct,
        bool releaseLeftMouseBefore = true,
        int releaseLeftMouseDelayMs = 10,
        int postKeyUpDelayMs = 50)
    {
        if (releaseLeftMouseBefore)
        {
            InputHub.Foreground.Mouse.LeftButtonUp();
            await Delay(releaseLeftMouseDelayMs, ct);
        }

        await SimulateHoldActionAsync(GIActions.ElementalSkill, holdMs, ct);   
        await Delay(postKeyUpDelayMs, ct);
    }

    /// <summary>
    /// 模拟鼠标左键连续点击循环（如万叶长E后的下落攻击）。双层 try/finally 设计以确保无论在循环的哪个阶段发生取消或异常，鼠标左键都会被强制释放。
    /// </summary>
    /// <param name="repeatCount">需要循环点击的次数</param>
    /// <param name="ct">用于监控任务取消的取消令牌</param>
    /// <param name="preUpDelayMs">每次点击前，预先抬起左键后的缓冲延时（毫秒），默认 10ms</param>
    /// <param name="downHoldMs">鼠标左键按下的保持时间（毫秒），默认 35ms</param>
    /// <param name="postUpDelayMs">每次点击完成后的等待时间（毫秒），默认 50ms</param>
    public static async Task SimulateMouseLeftClickLoopAsync(
        int repeatCount,
        CancellationToken ct,
        int preUpDelayMs = 10,
        int downHoldMs = 35,
        int postUpDelayMs = 50)
    {
        try
        {
            for (var i = 0; i < repeatCount; i++)
            {
                InputHub.Foreground.Mouse.LeftButtonUp();
                await Delay(preUpDelayMs, ct);
                InputHub.Foreground.Mouse.LeftButtonDown();
                try
                {
                    await Delay(downHoldMs, ct);
                }
                finally
                {
                    InputHub.Foreground.Mouse.LeftButtonUp();
                }

                await Delay(postUpDelayMs, ct);
            }
        }
        finally
        {
            InputHub.Foreground.Mouse.LeftButtonUp();
        }
    }

    public static Mat CaptureGameImage(IGameCapture? gameCapture) => CaptureGameFrame(gameCapture).Frame;

    private static GameCaptureFrame CaptureGameFrame(IGameCapture? gameCapture, Action? beforeRecovery = null)
    {
        ThrowIfTeleportStepInterrupted();
        // 第 1 次尝试（正常路径，零延迟、零日志、零副作用）
        var image = gameCapture?.Capture();
        if (image != null) return image;
        beforeRecovery?.Invoke(); // 仅持有跨点移动键的调用方提供；等待截图恢复前先收回输入。
        if (RecoveryProbeToken.Value.CanBeCanceled)
        {
            RecoveryProbeToken.Value.ThrowIfCancellationRequested();
            throw new RetryException("环境恢复期间截图暂不可用");
        }

        // 截图失败恢复（30s 恢复窗 / 焦点驱动 / session 重建）整体在 CaptureRecoveryService
        // （新文件，决策+执行体+信号位同域单文件，PR 零冲突；见 G4.3）
        return CaptureRecoveryService.RecoverAndCaptureFrame(gameCapture);
    }

    public static Mat? CaptureGameImageNoRetry(IGameCapture? gameCapture)
    {
        return gameCapture?.Capture()?.Frame;
    }

    /// <summary>
    /// 自动判断当前运行上下文中截图方式，并选择合适的截图方式返回
    /// </summary>
    /// <returns></returns>
    public static ImageRegion CaptureToRectArea(bool forceNew = false) => CaptureToRectArea(null);

    internal static ImageRegion CaptureToRectArea(Action? beforeRecovery)
    {
        var capture = TaskContext.Instance().Runtime?.Capture
                      ?? throw new InvalidOperationException("截图器未初始化!");
        var frame = CaptureGameFrame(capture, beforeRecovery);
        var content = new CaptureContent(frame.Frame, 0, 0);
        content.CaptureRectArea.CaptureFrameIdentity = frame.FrameIdentity;
        return content.CaptureRectArea;
    }
}
