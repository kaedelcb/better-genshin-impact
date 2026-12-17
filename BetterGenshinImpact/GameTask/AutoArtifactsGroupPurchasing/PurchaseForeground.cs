using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Service.Execution;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;

/// <summary>团购准备阶段只等原窗口，既不重排配置组，也不把一次激活请求当成已获得前台。</summary>
internal static class PurchaseForeground
{
    internal static async Task PrepareAsync(ArtifactsGroupPurchasingScope round, GameRuntime runtime, CancellationToken ct,
        int settleMs = 100)
    {
        var owner = ExecutionScope.Current;
        var window = runtime.Window;
        var handle = window.Handle;
        var overlay = new RemoteStartOverlayRecovery(duringTask: true);
        void Verify()
        {
            owner?.Purchase?.CheckWindow();
            ct.ThrowIfCancellationRequested();
            owner?.ThrowIfStopped();
            if (!ReferenceEquals(round, ArtifactsGroupPurchasingScope.Current) || runtime.StopRequested)
                throw new OperationCanceledException("团购轮次已更换或游戏已停止，停止前台交接", ct);
            if (!ReferenceEquals(runtime, TaskContext.Instance().Runtime) || !window.IsAlive || handle == 0 || window.Handle != handle
                || handle != TaskContext.Instance().GameHandle || !RemoteGameForeground.IsBoundWindow(window))
            {
                owner?.Purchase?.ObserveWindowLoss();
                throw new PurchaseEnvironmentLostException();
            }
        }
        var requested = false;
        await WaitAsync(round, Verify, () => window.IsForeground && !window.IsMinimized,
            () => RunnerContext.Instance.IsSuspend || TaskControl.IsSuspendedByNetwork,
            () => overlay.PrepareGameForeground(window, Verify, TaskControl.Logger),
            attempt =>
            {
                requested = true;
                TaskControl.Logger.LogInformation("[团购前台] 等待绑定窗口 {Target}，当前前台 {Foreground}，已尝试 {Count} 次，保留本轮",
                    handle, SystemControl.GetForegroundWindowHandle(), attempt);
            }, ct, settleMs).ConfigureAwait(false);
        if (requested) TaskControl.Logger.LogInformation("[团购前台] 已确认原神窗口 {Target} 稳定在前台，继续原任务", handle);
    }

    internal static async Task WaitAsync(ArtifactsGroupPurchasingScope round, Action verify, Func<bool> focused,
        Func<bool> paused, Action activate, Action<int> report, CancellationToken ct, int settleMs,
        Func<int, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        var attempts = 0;
        async Task VerifyRoundAsync()
        {
            var snapshot = await round.Channel.ReadAsync(round.Context, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            verify();
            if (snapshot?.CollectionTimedOut == true || !round.Context.IsHost && snapshot?.Members.Any(m =>
                m.Uid == round.Context.LocalUid && (m.Released || m.RegionInvalid || m.ReleaseRequested)) == true)
                throw new ArtifactsGroupPurchasingIncompleteException("团购准备已结束，停止前台交接");
        }
        for (var poll = 0; ; poll++)
        {
            ct.ThrowIfCancellationRequested();
            verify();
            if (poll % 4 == 0) await VerifyRoundAsync().ConfigureAwait(false);
            if (!paused() && focused())
            {
                await delay(settleMs, ct).ConfigureAwait(false);
                await VerifyRoundAsync().ConfigureAwait(false);
                if (!paused() && focused()) return;
            }
            else if (poll % 4 == 0 && !paused())
            {
                activate();
                if (++attempts == 1 || attempts % 10 == 0) report(attempts);
            }
            await delay(250, ct).ConfigureAwait(false);
        }
    }
}
