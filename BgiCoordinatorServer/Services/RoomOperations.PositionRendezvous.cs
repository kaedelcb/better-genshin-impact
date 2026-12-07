using System.Globalization;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    internal const string PositionRendezvousPrefix = "position-rendezvous:";
    private const long RouteProgressUnit = 1_000_000;

    internal async Task<bool> RequestPositionRendezvousAsync(GatewayHandlerContext ctx, string routeId, string syncId, int round)
    {
        if (!routeId.StartsWith(PositionRendezvousPrefix, StringComparison.Ordinal)
            || !int.TryParse(routeId.AsSpan(PositionRendezvousPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var source))
            return false;

        var (room, roomCode) = _roomManager.GetRoomByConnectionId(ctx.ConnectionId);
        if (room == null || roomCode == null) return false;
        CollectiveSkipState command;
        lock (room)
        {
            if (room.CurrentWorldRound != round || !room.IsStarted || room.CoordinatedAbortBroadcasted
                || !room.AllowsRouteReport(ctx.ConnectionId) || room.BlocksRecoverySensitiveAdvance
                || room.RerunExecution?.BlocksLegacyAdvancement == true
                || room.HostConfig is not { EnableMutualWaitCollectiveSkip: true, EnableRouteAnchor: false }
                || !room.HostRouteListUploaded || source >= room.HostRouteList.Count - 1
                || !string.Equals(syncId, $"{room.HostRouteList[source + 1]}_tp_0_0", StringComparison.Ordinal)
                || room.BroadcastedSyncIds.Contains(syncId)) return false;

            var target = (source + 1L) * RouteProgressUnit;
            if (room.ActiveCollectiveSkip is { } active)
                return active.PositionRendezvousSyncId == syncId && active.TargetProgress == target
                    && active.RequiredConnectionIds.Contains(ctx.ConnectionId);

            var players = room.RouteExecutors.ToArray();
            var now = DateTime.UtcNow;
            if (!players.Any(p => p.ConnectionId == ctx.ConnectionId && p.CurrentProgress >= source * RouteProgressUnit
                                                              && p.CurrentProgress < target)
                || players.Any(p => p.CurrentProgress < 0 || p.CurrentProgress > target
                                  || !room.AllowsRouteReport(p.ConnectionId)
                                  || now - p.LastHeartbeat >= TimeSpan.FromMinutes(2))) return false;

            command = new CollectiveSkipState
            {
                SkipId = $"{PositionRendezvousPrefix}{round}:{++room.CollectiveSkipGeneration}-{Guid.NewGuid():N}",
                TargetProgress = target,
                PositionRendezvousSyncId = syncId,
                RequiredConnectionIds = players.Select(p => p.ConnectionId).ToHashSet(StringComparer.Ordinal),
                CreatedAt = now,
                BroadcastCount = 1,
            };
            room.ActiveCollectiveSkip = command;
            ArmCollectiveSkipApplyRetryTimerLocked(room, roomCode, command.SkipId);
        }

        _logger.LogInformation("[定位恢复] 原房间 {RoomCode} 集合到 {SyncId}，等待 {Count} 名执行成员传送完成",
            roomCode, syncId, command.RequiredConnectionIds.Count);
        await _broadcaster.BroadcastGroupAsync(roomCode, "RequestSkipToProgress",
            new { skipId = command.SkipId, targetProgress = command.TargetProgress }, command.TargetProgress);
        return true;
    }

    private async Task<bool> TryReportPositionRendezvousArrivalAsync(GatewayHandlerContext ctx, Room room, string roomCode,
        string syncId, long progress)
    {
        lock (room)
        {
            if (room.ActiveCollectiveSkip is not { PositionRendezvousSyncId: { } targetId } command || targetId != syncId)
                return false;
            // 抢报 progress=-1、普通 ReportArrival 或其他段的上报都不能替代实际传送完成。
            if (progress != command.TargetProgress || room.CoordinatedAbortBroadcasted || room.BlocksRecoverySensitiveAdvance
                || room.RerunExecution?.BlocksLegacyAdvancement == true
                || !room.AllowsRouteReport(ctx.ConnectionId) || !command.RequiredConnectionIds.Contains(ctx.ConnectionId)) return true;
            var player = room.RouteExecutors.FirstOrDefault(p => p.ConnectionId == ctx.ConnectionId);
            if (player == null || player.CurrentProgress > progress) return true;
            player.CurrentProgress = progress;
            player.IsAbnormal = false;
            player.TargetProgress = -1;
            ObserveRouteAnchorActivityLocked(room, player.PlayerUid, null, DateTime.UtcNow);
            command.AppliedConnectionIds.Add(ctx.ConnectionId);
            if (!command.RequiredConnectionIds.SetEquals(command.AppliedConnectionIds)) return true;

            room.BroadcastedSyncIds.Add(syncId);
            ResetConsecutiveCollectiveSkipCount(room, "position-rendezvous-arrived");
            ClearActiveCollectiveSkipLocked(room);
        }
        _roomManager.ClearArrivalSet(roomCode, syncId);
        _logger.LogInformation("[定位恢复] 原房间 {RoomCode} 在 {SyncId} 确认传送到齐", roomCode, syncId);
        await _broadcaster.BroadcastGroupAsync(roomCode, "AllArrived", new { syncPointId = syncId }, syncId);
        return true;
    }
}
