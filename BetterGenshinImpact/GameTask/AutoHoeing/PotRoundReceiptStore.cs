using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using Mistletoe.Shared;

namespace BetterGenshinImpact.GameTask.AutoHoeing;

// 原生罐子事实与 BGI 队列句柄、副作用许可是两件事。记录必须先于进入游戏队伍/采集，才能在进程退出后证明未执行。
internal sealed record PotRoundReceipt(string Key, string Fingerprint, PotProcessEpoch Epoch, long StopVersion,
    PotRound Round, string Uid, PotReport Report, bool PartyTouched = false);

internal sealed class PotRoundReceiptStore(string directory)
{
    internal static PotRoundReceiptStore OpenDefault() => new(Path.Combine(Global.UserRoot, "PotRoom", "receipts"));

    private string FileName(string key) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");

    internal PotRoundReceipt? Read(string key)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<PotRoundReceipt>(File.ReadAllText(FileName(key)));
            if (saved is null || saved.Key != key || saved.Round is null || saved.Report is null || saved.Epoch is null
                || saved.Key != $"pot/{saved.Round.RoundId}/{saved.Uid}" || saved.Report.RoundId != saved.Round.RoundId
                || saved.Epoch is not { ProcessId: > 0, StartTicksUtc: > 0 } || saved.StopVersion < 0
                || !new PotRoundRun(saved.Round, saved.Uid).ValidRoster())
                throw new InvalidDataException("罐子本机原轮记录身份不一致");
            return saved;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal void Save(PotRoundReceipt receipt)
    {
        Directory.CreateDirectory(directory);
        var path = FileName(receipt.Key);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(receipt));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // 旧进程确定退出之后仍只采用原生事实，不能把原生的半条线路或缺失记录猜成未开采/完成。
    internal static PotReport ReleasedAfterExit(string roundId, PotReport? recorded, bool? manualStop = null)
    {
        if (recorded?.Stage == "released") return recorded;
        if (recorded?.Stage == "finished" && recorded.Result != null) return recorded with { Stage = "released" };
        var known = recorded?.HarvestStarted;
        var result = known == false ? "failed" : known == true && recorded?.CompletedRoutes > 0 ? "partial" : "unknown";
        var reason = known == false ? "原作业已退出，确认尚未进入采集，等待续办"
            : "原作业已退出，未取得完整采集凭证，保留可能已使用的世界额度";
        return (recorded ?? new PotReport(roundId, "starting")) with
        { Stage = "released", Result = result, Reason = reason, ManualStop = manualStop ?? recorded?.ManualStop ?? false };
    }
}
