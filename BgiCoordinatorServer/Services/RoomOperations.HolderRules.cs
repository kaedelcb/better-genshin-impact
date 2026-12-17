using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

// 不依赖主号在线或打开管理页。使用协调服务器时钟，设备离线时仍保留待发请求。
internal sealed class HolderScheduleService(HostLaunchBroker broker, RoomOperations rooms,
    ILogger<HolderScheduleService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var ticks = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            try
            {
                broker.ExpireLogTransfers();
                foreach (var scope in broker.TimedRooms())
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    try { rooms.RefreshHolderLaunch(scope); }
                    catch (Exception e) { logger.LogWarning(e, "小号定时规则等待下次核对"); }
                }
            }
            catch (Exception e) { logger.LogWarning(e, "小号设置暂时不可读"); }
        } while (await ticks.WaitForNextTickAsync(stoppingToken));
    }
}

public sealed partial class RoomOperations
{
    private void ObserveHolderBatch(string group, CoordinatedBatchSnapshot snapshot)
    {
        if (_hostLaunch == null || snapshot.Phase is not ("running" or "completed" or "aborted")
            || snapshot.Reason is "user_stop_all" or "manual_reset" or "begin_cancelled" or "unexpected_stop"
            || snapshot.Phase == "completed" && !snapshot.CleanupComplete) return;
        var phase = snapshot.Phase == "running" ? "start" : snapshot.Phase == "completed" && snapshot.Reason.Length == 0 ? "success" : "failed";
        HolderBatchEvent(group, new("hoeing", "联机锄地", snapshot.BatchId, phase), snapshot.ParticipantUids,
            snapshot.Phase == "completed");
    }

    private void ObserveHolderPurchase(string group, ArtifactsGroupPurchaseSnapshot snapshot, bool finished)
    {
        var participants = snapshot.Mains.Where(m => m.Participating).ToArray();
        var success = participants.All(m => m.Outcome is ArtifactsGroupPurchaseOutcome.Succeeded or ArtifactsGroupPurchaseOutcome.SkippedWholesaleB);
        HolderBatchEvent(group, new("purchase", "狗粮团购", snapshot.BatchId, !finished ? "start" : success ? "success" : "failed"),
            participants.Select(m => m.Uid).ToArray(), finished, snapshot);
    }

    private void HolderBatchEvent(string group, HolderTaskEvent evt, IReadOnlyCollection<string> participants, bool batchEnd,
        ArtifactsGroupPurchaseSnapshot? purchaseBatch = null)
    {
        if (_hostLaunch == null || !group.StartsWith("CTRL_", StringComparison.Ordinal)) return;
        try
        {
            lock (_batchGate)
            {
                var code = group[5..];
                if (_controlRoomAuth.GetHostLaunchScope(code) is not { } scope || !_hostLaunch.IsConfigured(scope)
                    || ReadHolderRoom(code, scope, purchaseBatch) is not { } room || room.Settings.Rules is not { Count: > 0 }
                    || room.Hoeing != (evt.Type == "hoeing")) return;
                if (room.Hoeing && _controlBatches.GetValueOrDefault(group)?.BatchId != evt.RunId) return;
                _hostLaunch.Evaluate(scope, room.AutomaticHolders, room.Mains, room.Online, Elsewhere(room), evt, participants, batchEnd);
            }
        }
        catch (Exception e) { _logger.LogWarning(e, "小号规则观察失败，原批次继续结清"); }
    }
}
