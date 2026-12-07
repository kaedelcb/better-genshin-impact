using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Models;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;

internal sealed class PositionRendezvousRedirectException : Exception { }

public partial class MultiplayerCoordinator
{
    private (string SyncId, long Started)? _positionRendezvousWait;
    internal int PositionRendezvousRound { get; set; }
    internal bool CanRequestPositionRendezvous(int routeIndex) => _config.EnableMutualWaitCollectiveSkip
        && !IsRouteAnchorActive && OwnsCurrentRoom && !IsExitTriggered && !IsAbortRequested
        && routeIndex >= 0 && routeIndex + 1 < ExecutableRouteCount;

    private bool CanAcceptPositionRendezvous(CollectiveSkipRequest request) =>
        PositionRendezvousRound >= 0 && request.FightRoomEpoch is { } epoch && epoch == _client.CurrentRoomEpoch
        && request.SkipId.StartsWith($"{CollectiveSkipRequest.PositionRendezvousPrefix}{PositionRendezvousRound}:", StringComparison.Ordinal)
        && request.TargetProgress > 0 && request.TargetProgress % 1_000_000 == 0
        && request.TargetProgress / 1_000_000 < ExecutableRouteCount
        && !IsExitTriggered && !IsAbortRequested && OwnsCurrentRoom;

    private bool HasPositionRendezvousAhead(long progress)
    {
        if (progress < 0) return false;
        lock (_collectiveSkipLock)
            return _pendingCollectiveSkip is { IsPositionRendezvous: true } request
                && progress < request.TargetProgress && CanAcceptPositionRendezvous(request);
    }

    private TimeSpan? GetPositionRendezvousRemaining(string syncId) =>
        _positionRendezvousWait is { } wait && wait.SyncId == syncId
            ? TimeSpan.FromTicks(Math.Max(0, (CoordinatorClient.StrictSyncBudget - Stopwatch.GetElapsedTime(wait.Started)).Ticks))
            : null;

    private void CompletePositionRendezvous(string syncId, long progress)
    {
        if (_positionRendezvousWait?.SyncId == syncId) _positionRendezvousWait = null;
        if (progress <= 0 || progress % 1_000_000 != 0 || !syncId.EndsWith("_tp_0_0", StringComparison.Ordinal)) return;
        lock (_collectiveSkipLock)
        {
            if (_activeCollectiveSkip is { IsPositionRendezvous: true } active && active.TargetProgress == progress)
                _activeCollectiveSkip = null;
            if (_pendingCollectiveSkip is { IsPositionRendezvous: true } pending && pending.TargetProgress == progress)
            {
                _handledCollectiveSkipIds.TryAdd(pending.SkipId, 0);
                _pendingCollectiveSkip = null;
                Interlocked.Exchange(ref _remoteSkipRequested, 0);
            }
        }
    }

    internal async Task RequestPositionRendezvousAsync(int routeIndex, string syncId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var round = PositionRendezvousRound;
        var target = (routeIndex + 1L) * 1_000_000;
        _positionRendezvousWait = (syncId, Stopwatch.GetTimestamp());
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CoordinatorClient.StrictSyncBudget);
        try
        {
            while (true)
            {
                await EnsureExecutionAllowedAsync(budget.Token);
                try { await _client.RequestPositionRendezvousAsync(routeIndex, syncId, round, budget.Token); }
                catch (OperationCanceledException) when (budget.IsCancellationRequested) { throw; }
                catch (Exception ex) { _logger.LogDebug(ex, "[定位恢复] 集合请求未获响应：{SyncId}", syncId); }

                // 命令回执只表示服务器处理了请求（旧服务器也会回复）。必须收到本轮的目标指令才动身。
                for (int probe = 0; probe < 5; probe++)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    lock (_collectiveSkipLock)
                    {
                        if (_pendingCollectiveSkip is { IsPositionRendezvous: true } request
                            && request.TargetProgress == target && CanAcceptPositionRendezvous(request)) return;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), budget.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            var reason = $"定位恢复未取得原房间集合指令: {syncId}";
            _ = TriggerCoordinatedStop(IsHost, reason);
            throw new MultiplayerSessionFailedException(reason);
        }
    }
}
