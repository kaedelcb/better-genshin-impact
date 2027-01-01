using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MultiplayerHoeingAssistant.Services;

// This record belongs only to the ordinary control-room online edge. The purchase
// registration, direct room-switch records and accepted batch checkpoints own their
// respective execution paths; this file contains no execution or task queue state.
internal sealed record OrdinaryOnlineOrigin(string Target, string BgiDirectory, bool Pot,
    DateTimeOffset? RequestedAtUtc, long? IntentTimestamp, long? ClockOriginUtc,
    BgiEpoch? Epoch, long? StopVersion, string? WorkflowRunId)
{
    public string? RoomInstanceId { get; init; }
    // A configuration-group switch belongs to the exact BGI executable, not just its directory.
    public string? RoomSwitchBgiPath { get; init; }
}

internal enum OrdinaryOnlinePhase { WaitingDispatch, DispatchPossible, Registered, BatchAccepted, Consumed, Withdrawn }
internal enum OrdinaryOnlineStopDecision { Current, Stopped, Unknown }

internal sealed record OrdinaryPendingOnlineIntent(string Id, OrdinaryOnlineOrigin Origin, int Generation,
    int RawGeneration, int RawHighWater, string Mode)
{
    public int Version { get; init; } = 1;
    public OrdinaryOnlinePhase Phase { get; init; }
    public string? DispatchConnection { get; init; }
    public string? DispatchServerEpoch { get; init; }
    public string? RoomInstanceId { get; init; }
    public string? BatchId { get; init; }
    public bool WithdrawalConfirmed { get; init; }
    internal bool Closed => Phase is OrdinaryOnlinePhase.Consumed or OrdinaryOnlinePhase.Withdrawn;
    internal bool CanReport => !Closed && Phase != OrdinaryOnlinePhase.BatchAccepted;

    internal bool CanSendOn(string connection, bool stableReceiptReplay = false)
        => CanReport && (DispatchConnection is null || DispatchConnection == connection || stableReceiptReplay);

    internal bool HasOriginalServerReplayProof(string? state, string? epoch)
        => DispatchServerEpoch != null && epoch != null && (Origin.Pot
            // Pot's executor receipts are durable per registration scope/UID/instance.
            // The caller has already verified the original room registration.
            ? state == "not_seen"
            : DispatchServerEpoch == epoch && state is ("pending" or "not_seen"));

    internal static long ClockOrigin(long now, long utcTicks) => utcTicks - Stopwatch.GetElapsedTime(0, now).Ticks;

    // A stop version is comparable only inside its original process. Across BGI
    // replacement, compare the original intent time with the persisted stop time
    // (not with the new process's zero stop counter). A different OS boot/clock
    // or an unconfirmed process exit is not authority to create a new request.
    internal OrdinaryOnlineStopDecision CompareStop(BgiEpoch current, ManualStopFence fence,
        long now, long utcTicks, Func<BgiEpoch, bool?> originalAlive)
    {
        if (fence.Epoch != WorkflowStopAuthority.Epoch(current) || fence.Version < 0
            || fence.Frequency != Stopwatch.Frequency) return OrdinaryOnlineStopDecision.Unknown;
        var sameEpoch = Origin.Epoch != null && WorkflowStopAuthority.Epoch(Origin.Epoch) == fence.Epoch;
        if (sameEpoch && Origin.StopVersion is { } originalVersion && originalVersion != fence.Version)
            return originalVersion < fence.Version ? OrdinaryOnlineStopDecision.Stopped : OrdinaryOnlineStopDecision.Unknown;
        if (Origin.Epoch is { } previous && !sameEpoch && originalAlive(previous) != false)
            return OrdinaryOnlineStopDecision.Unknown;
        if (Origin.IntentTimestamp is not { } intended || intended <= 0 || intended > now
            || Origin.ClockOriginUtc is not { } clock || Math.Abs((double)clock - ClockOrigin(now, utcTicks)) > TimeSpan.FromSeconds(5).Ticks)
            return sameEpoch && Origin.StopVersion == fence.Version && Origin.StopVersion.HasValue
                ? OrdinaryOnlineStopDecision.Current : OrdinaryOnlineStopDecision.Unknown;
        if (fence.LastManualStopTimestamp >= intended || fence.PreviousPurchaseStopTimestamp >= intended)
            return OrdinaryOnlineStopDecision.Stopped;
        return !sameEpoch && !fence.PreviousStopHistoryKnown
            ? OrdinaryOnlineStopDecision.Unknown : OrdinaryOnlineStopDecision.Current;
    }
}

internal sealed class OrdinaryPendingOnlineStore(string path)
{
    internal OrdinaryPendingOnlineIntent? Load()
    {
        OrdinaryPendingOnlineIntent? record;
        try { record = JsonSerializer.Deserialize<OrdinaryPendingOnlineIntent>(File.ReadAllBytes(path)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (record is not { Version: 1, Generation: > 0 and < int.MaxValue, RawGeneration: >= 0, RawHighWater: >= 0,
                Id.Length: > 0, Origin.Target.Length: > 0, Origin.BgiDirectory.Length: > 0 }
            || record.RawHighWater < record.RawGeneration || !Enum.IsDefined(record.Phase)
            || record.Mode is not ("command" or "scheduled")
            || record.Origin.StopVersion is < 0 || record.Origin.Epoch is { ProcessId: <= 0 } or { StartTicksUtc: <= 0 }
            || record.Origin.RoomInstanceId is { } boundRoom && boundRoom != record.RoomInstanceId
            || (record.Phase is OrdinaryOnlinePhase.DispatchPossible or OrdinaryOnlinePhase.Registered or OrdinaryOnlinePhase.BatchAccepted)
                && string.IsNullOrWhiteSpace(record.DispatchConnection)
            || record.Phase == OrdinaryOnlinePhase.BatchAccepted && string.IsNullOrWhiteSpace(record.BatchId)
            || record.WithdrawalConfirmed && record.Phase != OrdinaryOnlinePhase.Withdrawn)
            throw new InvalidDataException("普通上线待派发记录身份不完整");
        return record;
    }

    // Write before sending. Replacing the whole record keeps the generation, original
    // stop facts and send boundary in one atomic snapshot; a tombstone keeps the raw
    // BGI edge from being reconsidered fresh after a later Assistant restart.
    internal void Save(OrdinaryPendingOnlineIntent record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, record);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); } catch { }
        }
    }
}
