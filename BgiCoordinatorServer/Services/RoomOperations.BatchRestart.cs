using System.Security.Cryptography;
using System.Text.Json;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Models;
using Microsoft.AspNetCore.DataProtection;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    // 凭据只在原执行端内存中短期持有，不能代替入房认证或其他成员的确认。
    private readonly IDataProtector? _restartProtector;
    private readonly Guid _serviceInstance = Guid.NewGuid();
    private sealed record RestartGrant(Guid Server, string Group, string Uid, string Instance, string Token,
        string RequestKey, CoordinatedBatchSnapshot Original, DateTime ExpiresUtc);
    private sealed record RestartVote(RestartGrant Grant, string Connection, bool Failed, DateTime SeenUtc);
    private readonly Dictionary<string, Dictionary<string, RestartVote>> _restartVotes = new(StringComparer.Ordinal);

    // 旧进程凭据最多还能存在十分钟。批次尚不存在时，人工停止或重置也必须撤销等待中的确认。
    private readonly DateTime _restartWindowEnd = DateTime.UtcNow.AddMinutes(10);
    private readonly HashSet<(string Group, string Uid)> _revokedRestarts = [];

    private bool RestartWindowOpen()
    {
        if (DateTime.UtcNow < _restartWindowEnd) return true;
        _restartVotes.Clear();
        _revokedRestarts.Clear();
        return false;
    }

    private void RevokeRestart(string group, IEnumerable<string> targets)
    {
        if (!RestartWindowOpen()) return;
        foreach (var uid in targets)
        {
            _revokedRestarts.Add((group, uid));
            if (_restartVotes.TryGetValue(group, out var votes))
            {
                if (uid == "*") _restartVotes.Remove(group);
                else votes.Remove(uid);
            }
        }
    }

    private string? IssueRestartProof(string group, ControlRoomPlayer player, string token,
        CoordinatedBatchState state, CoordinatedBatchSnapshot snapshot)
    {
        if (_restartProtector is null || string.IsNullOrWhiteSpace(player.ClientInstanceId)) return null;
        try
        {
            var grant = new RestartGrant(_serviceInstance, group, player.PlayerUid, player.ClientInstanceId,
                token, state.RequestLookupKey, snapshot, DateTime.UtcNow.AddMinutes(10));
            return _restartProtector.Protect(JsonSerializer.Serialize(grant));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidOperationException)
        {
            _logger.LogWarning("联机批次 {BatchId} 无法签发重启凭据，保持原执行", state.BatchId);
            return null;
        }
    }

    // 仅在 _batchGate 内、当前房间没有任何批次时调用。普通更新和所有旧端均不能直接重建批次。
    private CoordinatedBatchState ConfirmInterruptedBatch(string group, ControlRoomPlayer player, string token,
        string batchId, int generation, int index, int attempt, string layout, string result, string stage,
        string proof, string evidence)
    {
        var uid = player.PlayerUid;
        if (_restartProtector is null || proof.Length is 0 or > 65536 || !RestartWindowOpen() || stage != "takeoverConfirmed"
            || (result, evidence) is not (("", "active") or ("failed", "incomplete") or ("", "pending")))
            throw new InvalidOperationException("batch_not_found");
        RestartGrant? grant;
        try { grant = JsonSerializer.Deserialize<RestartGrant>(_restartProtector.Unprotect(proof)); }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        { throw new InvalidOperationException("batch_restart_proof_invalid"); }
        var now = DateTime.UtcNow;
        if (grant is null || grant.Server == _serviceInstance || grant.Group != group || grant.Uid != uid
            || grant.Instance != player.ClientInstanceId || grant.Token != token || grant.ExpiresUtc <= now
            || grant.Original is not { Phase: "running", PriorityRecovery: true, QuickCommandKey: "" } original
            || original.BatchId != batchId || original.Generation != generation || original.Index != index
            || original.Attempt != attempt || !original.ParticipantUids.Contains(uid, StringComparer.Ordinal)
            || layout != string.Join(",", original.Bindings[uid].Select(i => i.Type)) || IsPurchaseRoom(group)
            || IsPotRoom(group) || IsChuanSanRoom(group) || original.ParticipantUids.Any(PotMemberBusy)
            || _batchRequests.ContainsKey(grant.RequestKey) || _controlBatches.Count >= 4096 || _batchRequests.Count >= 16384
            || _revokedRestarts.Contains((group, "*"))
            || original.ParticipantUids.Any(id => _revokedRestarts.Contains((group, id)))
            || _controlBatches.Any(p => !p.Value.IsTerminal && original.ParticipantUids.Any(p.Value.BlocksAdmissionInOtherRoom)))
            throw new InvalidOperationException("batch_restart_not_authorized");

        if (!_restartVotes.TryGetValue(group, out var votes))
        {
            if (_restartVotes.Count >= 4096) throw new InvalidOperationException("batch_capacity");
            _restartVotes[group] = votes = new(StringComparer.Ordinal);
        }
        foreach (var expired in votes.Where(p => now - p.Value.SeenUtc > TimeSpan.FromSeconds(15)
                     || p.Value.Grant.ExpiresUtc <= now).Select(p => p.Key).ToArray()) votes.Remove(expired);
        if (evidence == "pending") votes.Remove(uid);
        else votes[uid] = new(grant, player.ConnectionId, result == "failed", now);
        var players = _roomManager.GetCoordinatedStartPlayers(group);
        foreach (var id in original.ParticipantUids)
        {
            if (!votes.TryGetValue(id, out var vote) || vote.Grant.Server != grant.Server
                || vote.Grant.Original.BatchId != batchId || vote.Grant.Original.Index != index
                || vote.Grant.Original.Attempt != attempt) throw new InvalidOperationException("batch_restart_waiting");
            var matches = players.Where(p => p.Online && p.PlayerUid == id).ToArray();
            if (matches.Length != 1 || matches[0].ConnectionId != vote.Connection
                || matches[0].ClientInstanceId != vote.Grant.Instance || matches[0].OnlineHoeingGroupNames.Count == 0)
                throw new InvalidOperationException("batch_restart_waiting");
            var current = matches[0];
            if (_capabilityLookup?.Supports(vote.Connection, GatewayProtocol.HoeingPriorityRecoveryCapability) != true
                || !current.OnlineHoeingGroupNames.SequenceEqual(original.Bindings[id].Select(b => b.Name))
                || !original.Bindings[id].Select(b => b.Type).SequenceEqual(current.OnlineHoeingGroupTypes.Count == 0
                    ? Enumerable.Repeat("group", current.OnlineHoeingGroupNames.Count) : current.OnlineHoeingGroupTypes))
                throw new InvalidOperationException("batch_restart_binding_changed");
            _routePackagePolicy?.RequireVersion(current.BgiVersion);
        }
        var confirmed = original.ParticipantUids.Select(id => votes[id]).ToArray();
        var failed = confirmed.FirstOrDefault(v => v.Failed);
        if (failed is null) throw new InvalidOperationException("batch_restart_waiting");
        _routePackagePolicy?.RequireConfigured();
        var state = CoordinatedBatchState.ReattachRunning(confirmed.MaxBy(v => v.Grant.Original.Revision)!.Grant.Original,
            grant.RequestKey, confirmed.ToDictionary(v => v.Grant.Uid, v => v.Grant.Instance),
            confirmed.ToDictionary(v => v.Grant.Uid, v => v.Grant.Token), now);
        // 让既有失败处理通知仍在运行的成员退出。不能直接递增 Attempt，也不能在这里开新任务。
        state.Apply(failed.Grant.Uid, failed.Grant.Token, batchId, layout, index, attempt, "failed", now,
            "takeoverConfirmed", "hoeing_incomplete");
        // 短时连续开队后重启，按当前秒初始化的计数可能低于旧代次。后续人工操作仍须取得更新的代次。
        var previous = Volatile.Read(ref _nextBatchGeneration);
        while (previous < generation && Interlocked.CompareExchange(ref _nextBatchGeneration, generation, previous) != previous)
            previous = Volatile.Read(ref _nextBatchGeneration);
        _restartVotes.Remove(group);
        _controlBatches.Add(group, state);
        _batchRequests.Add(grant.RequestKey, state);
        _logger.LogInformation("已核实原队伍的锄地中断，交回全队异常重跑：{BatchId}，项 {Index}，尝试 {Attempt}",
            batchId, index, attempt);
        return state;
    }
}
