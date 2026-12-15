using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services.Gateway;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Services;

// 同一助手身份只保留最后一轮。首次写入 BGI 前先固定原进程及停止版本，
// 断线后按同一键查询，绝不拿新进程的“查无任务”证明旧作业没有执行。
internal sealed class PotRoundWork
{
    public required string Identity { get; init; }
    public required string RoundId { get; init; }
    public required string Uid { get; init; }
    public BgiEpoch? Epoch { get; set; }
    public long? StopVersion { get; set; }
    public string? Handle { get; set; }
    public PotReport? Report { get; set; }
    public bool Cancel { get; set; }
    public string Key => $"pot/{RoundId}/{Uid}";
    private string? _lastSaved;
    private static string FileName(string identity) => Path.Combine(AssistantDataDirectory.ExecutionRoot,
        "pot-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32] + ".json");

    internal static PotRoundWork Load(string identity, string uid, string roundId)
    {
        var path = FileName(identity);
        if (File.Exists(path))
        {
            var previous = JsonSerializer.Deserialize<PotRoundWork>(File.ReadAllText(path));
            if (previous == null || previous.Identity != identity || previous.Uid != uid)
                throw new InvalidDataException("罐子记录身份无法核对，未启动新任务");
            if (previous.RoundId == roundId) return previous;
        }
        return new() { Identity = identity, RoundId = roundId, Uid = uid };
    }

    internal void Save()
    {
        var json = JsonSerializer.Serialize(this);
        if (_lastSaved == json) return;
        if (!LocalPeerSyncService.WriteFileAtomic(FileName(Identity), json))
            throw new IOException("本机罐子派工记录未保存，等待恢复");
        _lastSaved = json;
    }

    internal void Reject(string reason)
    {
        if (Epoch != null) throw new InvalidOperationException("已提交的罐子轮次须先核对原作业");
        Report = new(RoundId, "released", "rejected", reason);
        Save();
    }

    private sealed record ExchangeResponse(PotReport? Report);

    internal async Task AdvanceAsync(BgiExternalClient client, PotAssignment assignment,
        Func<bool> current, CancellationToken ct)
    {
        if (Report?.Stage == "released" || assignment.Round.RoundId != RoundId || !current()) return;
        if (client.ServerEpoch is not { } epoch) return;
        Cancel |= assignment.Cancel;
        if (Epoch == null)
        {
            // 已放行必有本机 prepared 回执；丢失本地记录不能按全新轮次再跑一次。
            if (assignment.Permit)
                throw new InvalidDataException("已放行的罐子轮次缺少原作业记录，不重新开采");
            if (Cancel) { Reject("本轮启动已撤销"); return; }
            if (!client.HasCapability("pot.v1") || !client.HasCapability(BgiExternalClient.StateContinuationCapability))
            { Reject("请更新该成员的 BGI 后再运行罐子"); return; }
            var stop = await client.ReadStateContinuationStopVersionAsync(epoch, ct);
            if (stop == null || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch) || !current()) return;
            StopVersion = stop;
            Epoch = epoch;
        }
        Save();
        if (!CoordinatedBatchLoop.SameEpoch(Epoch, epoch))
        {
            if (CommandExecutor.ProbeOriginalBgiProcess(Epoch) != false) return;
            var solo = await client.SendCommandAsync("ext.pot.solo", null, TimeSpan.FromSeconds(4), ct);
            if (!solo.Success || solo.Data == null || !current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
            using var body = JsonDocument.Parse(solo.Data);
            var root = body.RootElement;
            if (root.TryGetProperty("solo", out var single) && single.ValueKind == JsonValueKind.True)
            {
                Report = new(RoundId, "released", Report?.Result ?? "failed", "原 BGI 已退出，已核实不在队伍中");
                Save();
            }
            return;
        }

        var job = await client.QueryTaskQueueStatusByKeyAsync(Key, ct);
        if (!current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch) || job == null) return;
        var bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc };
        if (job.TaskHandle is { Length: > 0 } handle) Handle = handle;
        if (job.Status == "not_found" && Handle == null && !Cancel && Report == null)
        {
            var result = await client.SendCommandAsync("ext.pot.start", new
            {
                round = assignment.Round, expectedUid = Uid, idempotencyKey = Key,
                expectedStopVersion = StopVersion, bgiEpoch, takeoverTicket = (string?)null
            }, TimeSpan.FromSeconds(8), ct);
            if (!current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
            if (!result.Success)
            {
                // 先以同键撤销（含尚在管道里的请求），再根据撤销回执释放世界。
                Cancel = true;
                Report = new(RoundId, "starting", Reason: result.ErrorMessage ?? "启动未获确认，正在核对原请求");
            }
            else if (result.Data != null)
            {
                using var body = JsonDocument.Parse(result.Data);
                if (body.RootElement.TryGetProperty("taskHandle", out var id)) Handle = id.GetString();
            }
            Save();
        }
        if (!current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
        var exchange = await client.SendCommandAsync("ext.pot.exchange", new
        {
            roundId = RoundId, idempotencyKey = Key, bgiEpoch,
            permit = assignment.Permit && !Cancel, cancel = Cancel
        }, TimeSpan.FromSeconds(5), ct);
        if (!current() || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
        if (exchange is not { Success: true, Data: { } data })
            throw new IOException(exchange.ErrorMessage ?? "等待原罐子作业回执");
        var next = JsonSerializer.Deserialize<ExchangeResponse>(data, GatewayJson.Options)?.Report;
        if (next?.RoundId == RoundId)
        {
            Report = next;
            Save();
        }
    }
}
