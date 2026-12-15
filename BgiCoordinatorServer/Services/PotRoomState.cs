using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

// 登记实例只隔离设置、意图和回执。世界键是游戏日和区服 UID，不含房号、主小号身份或批次。
// 许可本身就是所有跟跑主号的额度记录，不能分两次提交。空结果表示已经占用但尚未核清。
internal sealed record PotHarvest(string BatchId, string RoundId, ImmutableDictionary<string, string> Results);
internal sealed record PotReceipt(string Instance, int Generation, string? BatchId);
internal sealed record PotBatch(string Id, DateOnly Day, DateTime MergeUntilUtc, ImmutableDictionary<string, string> Mains)
{
    public string? End { get; init; }
    public string? Wake { get; init; }
    public ImmutableHashSet<string> FailedStarts { get; init; } = ImmutableHashSet<string>.Empty;
    public ImmutableDictionary<string, string> Excluded { get; init; } = ImmutableDictionary<string, string>.Empty;
    public ImmutableDictionary<string, int> LastSeat { get; init; } = ImmutableDictionary<string, int>.Empty;
}

internal sealed record PotDispatch(string BatchId, DateOnly Day, PotRound Round, ImmutableDictionary<string, string> Executors)
{
    // 没有条目表示从未下发过。响应发出前先保存 assigned，断线、超时均不能推断作业不存在。
    public ImmutableDictionary<string, PotReport> Reports { get; init; } = ImmutableDictionary<string, PotReport>.Empty;
    public string? Cancel { get; init; }
    public bool Permitted { get; init; }

    public bool Holds(string uid) => Executors.ContainsKey(uid) && Reports.GetValueOrDefault(uid)?.Stage != "released"
        && (Cancel == null || Reports.ContainsKey(uid));
}

internal sealed record PotRoomState
{
    public PotRoomSettings? Settings { get; init; }
    public PotBatch? Batch { get; init; }
    public PotDispatch? Work { get; init; }
    public ImmutableDictionary<string, PotReceipt> Receipts { get; init; } = ImmutableDictionary<string, PotReceipt>.Empty;
    public ImmutableDictionary<string, string[]> Requests { get; init; } = ImmutableDictionary<string, string[]>.Empty;
    public ImmutableDictionary<string, string> Released { get; init; } = ImmutableDictionary<string, string>.Empty;
    public ImmutableHashSet<string> Stops { get; init; } = ImmutableHashSet<string>.Empty;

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
