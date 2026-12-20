using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer.Gateway;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;

public partial class MultiplayerCoordinator
{
    private readonly PotPickupStopState _pickupStopState = new();

    internal string PreviousEmptyPickup => _pickupStopState.PreviousEmptyPoint;
    internal bool PickupRoundEnded => _pickupStopState.Ended;

    internal string ConsumePreviousEmptyPickup() => _pickupStopState.ConsumePreviousEmptyPoint();

    internal async Task<bool> ReportPickupAsync(string point, string previous, bool? obtained, string? incompleteReason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var round = PositionRendezvousRound;
        _pickupStopState.BeginRound(round);
        if (!OwnsCurrentRoom || !_config.EnablePickupStop)
        {
            _logger.LogDebug("[联机][采集] 忽略上报 {Point}：房间归属={OwnsRoom}，提前停止开关={Enabled}",
                point, OwnsCurrentRoom, _config.EnablePickupStop);
            return false;
        }

        var empty = obtained == false;
        _logger.LogInformation("[联机][采集] {Point} {Result}", point,
            obtained == true ? "有新增获得，重新计数" : !empty ? $"检测不完整，重新计数（{incompleteReason}）" :
            previous.Length == 0 ? "本机空采 1/2" : "本机空采 2/2，核对全员结果");
        var epoch = _ownedRoomEpoch;
        var decision = await _client.ReportPickupAsync(epoch, round, point, empty ? previous : "", empty, ct);
        ct.ThrowIfCancellationRequested();
        if (!OwnsCurrentRoom || round != PositionRendezvousRound)
        {
            _logger.LogWarning("[联机][采集] 丢弃过期判定 {Point}：上报轮次={ReportRound}，当前轮次={CurrentRound}，仍持有房间={OwnsRoom}",
                point, round, PositionRendezvousRound, OwnsCurrentRoom);
            return false;
        }

        if (_pickupStopState.Apply(point, previous, empty, decision))
        {
            _logger.LogInformation("[联机][采集] 全员连续两个采集点无新增获得，提前结束当前世界");
            return true;
        }

        if (decision is not ("continue" or "pending" or "skip"))
            _logger.LogWarning("[联机][采集] 服务端返回未知判定 {Decision}，本点不计入连续空采", decision);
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
