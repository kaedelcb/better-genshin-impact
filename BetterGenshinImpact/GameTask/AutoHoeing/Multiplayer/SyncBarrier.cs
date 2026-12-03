#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;

public enum SyncBarrierWaitResult
{
    AllArrived,
    Failed,
    TimedOut,
}

/// <summary>
/// 同步屏障：在同步点等待所有玩家到达。
/// 简化版：移除路线跳过信号、等待点缓存等旧机制。
/// </summary>
public class SyncBarrier
{
    private readonly ILogger<SyncBarrier> _logger = App.GetLogger<SyncBarrier>();
    private readonly CoordinatorClient _client;
    private readonly int _defaultTimeoutSeconds;

    public SyncBarrier(CoordinatorClient client, int timeoutSeconds = 60)
    {
        _client = client;
        _defaultTimeoutSeconds = timeoutSeconds;
    }

    /// <summary>
    /// 等待集合点同步
    /// </summary>
    /// <param name="syncPointId">同步点ID</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>true=正常同步完成，false=失败或超时</returns>
    public async Task<bool> WaitAsync(string syncPointId, CancellationToken ct)
    {
        return await WaitForResultAsync(syncPointId, 0, _defaultTimeoutSeconds, ct)
            == SyncBarrierWaitResult.AllArrived;
    }

    /// <summary>
    /// 等待集合点同步（带超时参数）
    /// </summary>
    /// <param name="syncPointId">同步点ID</param>
    /// <param name="expectedCount">预期到达人数，0表示使用房间总人数</param>
    /// <param name="timeoutSeconds">超时秒数</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>true=正常同步完成，false=失败或超时</returns>
    public async Task<bool> WaitAsync(string syncPointId, int expectedCount, int timeoutSeconds, CancellationToken ct)
    {
        return await WaitForResultAsync(syncPointId, expectedCount, timeoutSeconds, ct)
            == SyncBarrierWaitResult.AllArrived;
    }

    /// <summary>
    /// 等待集合点并区分成功、专用门禁失败和超时。
    /// 旧 WaitAsync 保留 bool 语义；轮末神像门禁使用此结果，避免把失败当成普通超时或协同中止。
    /// </summary>
    public async Task<SyncBarrierWaitResult> WaitForResultAsync(
        string syncPointId, int expectedCount, int timeoutSeconds, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(timeoutSeconds);
        _logger.LogInformation("[联机集合] 正在等待集合点 {SyncId} 的到达确认，最多 {Timeout} 秒，等待人数：{Expected}",
            syncPointId, timeoutSeconds, expectedCount > 0 ? expectedCount.ToString() : "以房间人数为准");

        var tcs = new TaskCompletionSource<SyncBarrierWaitResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        Action<string>? handler = null;
        handler = (arrivedSyncPointId) =>
        {
            if (arrivedSyncPointId == syncPointId)
                tcs.TrySetResult(SyncBarrierWaitResult.AllArrived);
        };

        Action<string, string>? failureHandler = null;
        failureHandler = (failedSyncPointId, reason) =>
        {
            if (failedSyncPointId == syncPointId && tcs.TrySetResult(SyncBarrierWaitResult.Failed))
                _logger.LogWarning("[联机集合] 服务器报告集合点 {SyncId} 未通过，结束本次等待。原因：{Reason}", syncPointId, reason);
        };

        _client.AllArrived += handler;
        _client.SyncBarrierFailedReceived += failureHandler;
        Action<string>? roomClosedHandler = null;
        roomClosedHandler = (reason) =>
        {
            if (tcs.TrySetResult(SyncBarrierWaitResult.TimedOut))
                _logger.LogWarning("[联机集合] 房间已关闭，集合点 {SyncId} 未确认到齐。关房原因：{Reason}", syncPointId, reason);
        };
        _client.RoomClosed += roomClosedHandler;
        try
        {
            // 上报到达（带预期人数）
            await _client.ReportArrivalAsync(syncPointId, expectedCount);

            using var reg = linkedCts.Token.Register(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    if (tcs.TrySetCanceled(ct))
                        _logger.LogInformation("[联机集合] 已取消集合点 {SyncId} 的等待", syncPointId);
                }
                else
                {
                    if (tcs.TrySetResult(SyncBarrierWaitResult.TimedOut))
                        _logger.LogWarning("[联机集合] 集合点 {SyncId} 等待 {Timeout} 秒仍未确认到齐，本次等待超时", syncPointId, timeoutSeconds);
                }
            });

            // 在等待 AllArrived 期间，每 5 秒重试一次上报到达，弥补网络波动导致的上报丢失或错过广播
            const int retryIntervalMs = 5000;
            while (true)
            {
                var completed = await Task.WhenAny(tcs.Task, Task.Delay(retryIntervalMs, linkedCts.Token));
                if (completed == tcs.Task)
                {
                    // 收到 AllArrived（tcs.Task 完成）→ 退出循环
                    break;
                }
                // 超时/取消回调可能与 Delay 同时完成；不要在门禁已经结束后再次上报到达。
                if (tcs.Task.IsCompleted || linkedCts.IsCancellationRequested)
                    break;
                // 5 秒到了还没收到 AllArrived → 重试上报
                _logger.LogDebug("[联机集合] 仍在等待集合点 {SyncId} 的确认，重新上报本机已到达", syncPointId);
                await _client.ReportArrivalAsync(syncPointId, expectedCount);
            }

            var result = await tcs.Task;
            if (result == SyncBarrierWaitResult.AllArrived)
                _logger.LogInformation("[联机集合] 服务器已确认集合点 {SyncId} 到齐，结束等待", syncPointId);
            return result;
        }
        finally
        {
            _client.AllArrived -= handler;
            _client.SyncBarrierFailedReceived -= failureHandler;
            _client.RoomClosed -= roomClosedHandler;
        }
    }

    /// <summary>
    /// 重置状态（每轮开始时调用）
    /// </summary>
    public void Reset()
    {
        _logger.LogDebug("[SyncBarrier] 状态已重置");
    }

    public async ValueTask DisposeAsync()
    {
        // 简化实现，无资源需要释放
        await Task.CompletedTask;
    }
}
