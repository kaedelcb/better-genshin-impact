using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Gateway;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;

public partial class MultiplayerCoordinator
{
    internal string PreviousEmptyPickup { get; set; } = "";
    internal bool PickupRoundEnded { get; private set; }

    internal async Task<bool> ReportPickupAsync(string point, string previous, bool? obtained, string? incompleteReason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OwnsCurrentRoom || !_config.EnablePickupStop) return false;
        var empty = obtained == false;
        _logger.LogInformation("[联机][采集] {Point} {Result}", point,
            obtained == true ? "有新增获得，重新计数" : !empty ? $"检测不完整，重新计数（{incompleteReason}）" :
            previous.Length == 0 ? "本机空采 1/2" : "本机空采 2/2，核对全员结果");
        var round = PositionRendezvousRound;
        var epoch = _ownedRoomEpoch;
        var decision = await _client.ReportPickupAsync(epoch, round, point, empty ? previous : "", empty, ct);
        ct.ThrowIfCancellationRequested();
        if (!OwnsCurrentRoom || round != PositionRendezvousRound) return false;
        if (decision == "skip" && empty && previous.Length != 0)
        {
            PickupRoundEnded = true;
            _logger.LogInformation("[联机][采集] 全员连续两个采集点无新增获得，提前结束当前世界");
            return true;
        }
        PreviousEmptyPickup = empty && decision == "continue" ? point : "";
        return false;
    }
}

public partial class CoordinatorClient
{
    internal async Task<string> ReportPickupAsync(long? epoch, int round, string point, string previous,
        bool empty, CancellationToken ct)
    {
        // 普通点只上报一次。仅两次空采的候选点等待同伴，丢失回执可用同一标识重取决定。
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(previous.Length == 0 ? 3 : 20));
        try
        {
            while (_gateway != null && CurrentRoomEpoch == epoch)
            {
                budget.Token.ThrowIfCancellationRequested();
                if (IsConnected)
                {
                    try
                    {
                        var result = await _gateway.InvokeCommandAsync(GatewayProtocol.Names.PickupReport,
                            new { round, point, previous, empty }, null, budget.Token);
                        var decision = result.GetString("decision");
                        if (decision != "pending") return decision;
                    }
                    catch (Exception ex) when (previous.Length != 0 && ex is not GatewayErrorException
                        && !budget.IsCancellationRequested)
                    {
                        _logger.LogDebug(ex, "[联机][采集] 正在重新确认采集点结果");
                    }
                }
                await Task.Delay(350, budget.Token);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("[联机][采集] 未确认全员判定，本点不计入空采：{Reason}", ex.Message);
        }
        return "";
    }
}
