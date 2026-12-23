using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

// 登记实例只隔离设置、意图和回执。世界键是游戏日和区服 UID，不含房号、主小号身份或批次。
// 许可原子预留世界与主号额度。只有所有执行端明确未进入采集并实际释放后才允许退回预留。
internal sealed record PotHarvest(string BatchId, string RoundId, ImmutableDictionary<string, string> Results)
{
    // 旧版无此字段：已有许可仍按可能消耗处理。新版 "" 表示待核实的预留，false 可证明尚未开采。
    public ImmutableDictionary<string, bool> Starts { get; init; } = ImmutableDictionary<string, bool>.Empty;
}
internal sealed record PotRetry(DateTimeOffset AfterUtc, string Reason);
internal sealed record PotReceipt(string Instance, int Generation, string? BatchId);
internal sealed record PotBatch(string Id, DateOnly Day, DateTime MergeUntilUtc, ImmutableDictionary<string, string> Mains)
{
    public DateTimeOffset? CreatedAtUtc { get; init; }
    public ImmutableDictionary<string, DateTimeOffset> RequestedAt { get; init; } = ImmutableDictionary<string, DateTimeOffset>.Empty;
    public ImmutableDictionary<string, int> Generations { get; init; } = ImmutableDictionary<string, int>.Empty;
    public string? End { get; init; }
    public string? Wake { get; init; }
    public ImmutableHashSet<string> FailedStarts { get; init; } = ImmutableHashSet<string>.Empty;
    public ImmutableDictionary<string, PotRetry> Retry { get; init; } = ImmutableDictionary<string, PotRetry>.Empty;
    public ImmutableDictionary<string, string> UnavailableWorlds { get; init; } = ImmutableDictionary<string, string>.Empty;
    public ImmutableDictionary<string, string> Excluded { get; init; } = ImmutableDictionary<string, string>.Empty;
    public ImmutableDictionary<string, int> LastSeat { get; init; } = ImmutableDictionary<string, int>.Empty;

    // 旧记录只有合并截止时刻；取原时刻的下界，重启和重新排队都不能延后原授权。
    public DateTimeOffset RequestTime(string uid) => RequestedAt.GetValueOrDefault(uid,
        CreatedAtUtc ?? new DateTimeOffset(DateTime.SpecifyKind(MergeUntilUtc.AddSeconds(-1), DateTimeKind.Utc)));
}

internal sealed record PotDispatch(string BatchId, DateOnly Day, PotRound Round, ImmutableDictionary<string, string> Executors)
{
    // 没有条目表示从未下发过。响应发出前先保存 assigned，断线、超时均不能推断作业不存在。
    public ImmutableDictionary<string, PotReport> Reports { get; init; } = ImmutableDictionary<string, PotReport>.Empty;
    public ImmutableDictionary<string, DateTimeOffset> RequestedAt { get; init; } = ImmutableDictionary<string, DateTimeOffset>.Empty;
    public ImmutableDictionary<string, int> Generations { get; init; } = ImmutableDictionary<string, int>.Empty;
    public string? Cancel { get; init; }
    public ImmutableHashSet<string> ManualStops { get; init; } = ImmutableHashSet<string>.Empty;
    public bool Permitted { get; init; }

    public bool Holds(string uid) => Executors.ContainsKey(uid) && Reports.GetValueOrDefault(uid)?.Stage != "released"
        && (Cancel == null || Reports.ContainsKey(uid));
}

internal sealed record PotRoomState
{
    public PotRoomSettings? Settings { get; init; }
    public DateTimeOffset? SettingsChangedAtUtc { get; init; }
    public long IntentVersion { get; init; }
    public PotBatch? Batch { get; init; }
    public PotDispatch? Work { get; init; }
    public ImmutableDictionary<string, PotReceipt> Receipts { get; init; } = ImmutableDictionary<string, PotReceipt>.Empty;
    // 同 UID 更换执行端时保留原执行端的消费上限，重连不能把旧代次当成新罐子批次。
    public ImmutableDictionary<string, PotReceipt> ExecutorReceipts { get; init; } = ImmutableDictionary<string, PotReceipt>.Empty;

    public PotReceipt? ReceiptFor(string uid, string instance) => ExecutorReceipts.GetValueOrDefault(uid + "\0" + instance)
        ?? (Receipts.GetValueOrDefault(uid) is { } latest && latest.Instance == instance ? latest : null);

    public PotRoomState RecordReceipt(string uid, PotReceipt receipt)
    {
        var retained = ExecutorReceipts;
        if (Receipts.GetValueOrDefault(uid) is { } previous)
            retained = retained.SetItem(uid + "\0" + previous.Instance, previous);
        return this with { Receipts = Receipts.SetItem(uid, receipt),
            ExecutorReceipts = retained.SetItem(uid + "\0" + receipt.Instance, receipt) };
    }
    public ImmutableDictionary<string, string[]> Requests { get; init; } = ImmutableDictionary<string, string[]>.Empty;
    public ImmutableDictionary<string, string> Released { get; init; } = ImmutableDictionary<string, string>.Empty;
    public ImmutableHashSet<string> Stops { get; init; } = ImmutableHashSet<string>.Empty;
    public ImmutableDictionary<string, DateTimeOffset> LastStopAt { get; init; } = ImmutableDictionary<string, DateTimeOffset>.Empty;

    public bool Busy() => Work != null || Batch is { End: null };
    public bool Holds(string uid) => Work?.Holds(uid) == true || Batch?.Wake == uid;
}

internal sealed record PotLedger
{
    public ImmutableDictionary<string, PotRoomState> Rooms { get; init; } = ImmutableDictionary<string, PotRoomState>.Empty;
    public ImmutableDictionary<DateOnly, ImmutableDictionary<string, PotHarvest>> Days { get; init; }
        = ImmutableDictionary<DateOnly, ImmutableDictionary<string, PotHarvest>>.Empty;

    public ImmutableDictionary<string, PotHarvest> Uses(DateOnly day) =>
        Days.GetValueOrDefault(day) ?? ImmutableDictionary<string, PotHarvest>.Empty;

    public PotLedger Record(PotDispatch work, PotHarvest harvest) => this with
    {
        Days = Days.SetItem(work.Day, Uses(work.Day).SetItem(work.Round.HostUid, harvest))
    };

    public PotLedger ReturnUnusedWorld(PotDispatch work) => this with
    {
        Days = Days.SetItem(work.Day, Uses(work.Day).Remove(work.Round.HostUid))
    };
}

public sealed partial class ControlRoomAuth
{
    private sealed record PotFile(int Version, string Digest, JsonElement State);
    private string PotDirectory => Path.Combine(Path.GetDirectoryName(_path!)!, "pot");
    private static string PotDigest(JsonElement state) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions)));

    internal PotLedger ReadPotLedger()
    {
        if (_path == null) return new();
        // 仅未初始化过的目录可以从空记录开始。已有目录缺失文件、校验失败都必须暂停放行。
        try
        {
            using var input = File.OpenRead(Path.Combine(PotDirectory, "ledger.json"));
            if (JsonSerializer.Deserialize<PotFile>(input, JsonOptions) is not { Version: 1, State.ValueKind: JsonValueKind.Object } file
                || file.Digest != PotDigest(file.State) || !file.State.TryGetProperty("rooms", out _)
                || !file.State.TryGetProperty("days", out _) || file.State.Deserialize<PotLedger>(JsonOptions) is not { Rooms: not null, Days: not null } state)
                throw new JsonException("罐子房间记录校验失败");
            return state;
        }
        catch (DirectoryNotFoundException) { return new(); }
    }

    internal void SavePotLedger(PotLedger state)
    {
        if (_path == null) return;
        var payload = JsonSerializer.SerializeToElement(state, JsonOptions);
        SaveFile(Path.Combine(PotDirectory, "ledger.json"), new PotFile(1, PotDigest(payload), payload));
    }
}
