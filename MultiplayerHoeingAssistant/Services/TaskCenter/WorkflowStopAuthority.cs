using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record ManualStopFence(string Epoch, long Version, long? LastManualStopTimestamp, long Frequency)
{
    internal long? PreviousPurchaseStopTimestamp { get; init; }
    // 老端无此字段仍按原契约；新版明确无法读到持久记录时不能把未知当成无停止。
    internal bool PreviousStopHistoryKnown { get; init; } = true;
    internal long? PurchaseStopTimestamp => LastManualStopTimestamp ?? PreviousPurchaseStopTimestamp;
}
internal sealed class StopAuthorityUnknownException(string message) : Exception(message);

internal static class WorkflowStopAuthority
{
    internal const string Capability = "execution.manualStopFence.v1";
    internal const string Operation = "ext.execution.manualStopFence";
    internal static string? Epoch(BgiEpoch? epoch) => epoch is null ? null : $"{epoch.ProcessId}:{epoch.StartTicksUtc}";

    // Original intent remains immutable. Each replacement is appended only by the
    // batch recovery path after the old process has exited and the shared stop is checked.
    internal static WorkflowStopAuthorityRecord? ForEpoch(WorkflowRunRecord run, string? epoch)
    {
        if (run.StopAuthority is not { } original) return null;
        if (epoch == original.Epoch) return original;
        return run.PriorityProcessContinuations.Where(c => c.Authority.Epoch == epoch).Select(c => c.Authority)
            .Concat(run.AccountPreparationProcessContinuations.Where(c => c.Authority.Epoch == epoch).Select(c => c.Authority))
            .SingleOrDefault();
    }

    internal static WorkflowStopAuthorityRecord? Current(WorkflowRunRecord run)
    {
        if (run.AccountPreparationProcessContinuations.Count == 0)
            return run.PriorityProcessContinuations.LastOrDefault()?.Authority ?? run.StopAuthority;
        var current = run.StopAuthority;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (current is not null && seen.Add(current.Epoch))
        {
            var next = run.PriorityProcessContinuations.Where(c => c.PreviousEpoch == current.Epoch).Select(c => c.Authority)
                .Concat(run.AccountPreparationProcessContinuations.Where(c => c.PreviousEpoch == current.Epoch).Select(c => c.Authority))
                .ToList();
            if (next.Count == 0) return current;
            if (next.Count != 1) return null;
            current = next[0];
        }
        return null; // 冲突或循环不得签发当前停止授权。
    }

    internal static bool TryEpoch(string? value, out BgiEpoch epoch)
    {
        epoch = new();
        var parts = value?.Split(':');
        if (parts is not { Length: 2 } || !int.TryParse(parts[0], out var pid) || pid <= 0
            || !long.TryParse(parts[1], out var ticks) || ticks <= 0) return false;
        epoch = new() { ProcessId = pid, StartTicksUtc = ticks };
        return true;
    }

    internal static async Task<ManualStopFence?> QueryAsync(IBgiExecutionPort port, CancellationToken ct)
    {
        if (!port.IsReady || !port.HasCapability(Capability)) return null;
        var before = Epoch(port.ServerEpoch);
        var response = await port.SendCommandAsync(Operation, null, ct).ConfigureAwait(false);
        return Parse(response, before, Epoch(port.ServerEpoch));
    }

    internal static ManualStopFence? Parse(BgiExternalResponse response, string? before, string? after)
    {
        if (!response.Success || response.Data is null || before is null || before != after) return null;
        try
        {
            using var doc = JsonDocument.Parse(response.Data);
            var data = doc.RootElement;
            var e = data.GetProperty("bgiEpoch");
            var epoch = $"{e.GetProperty("processId").GetInt32()}:{e.GetProperty("startTicksUtc").GetInt64()}";
            var version = data.GetProperty("stopVersion").GetInt64();
            var frequency = data.GetProperty("monotonicFrequency").GetInt64();
            // The real BGI wire omits nullable fields; version zero still proves no manual stop.
            long? last = data.TryGetProperty("lastManualStopTimestamp", out var timestamp)
                && timestamp.ValueKind != JsonValueKind.Null ? timestamp.GetInt64() : null;
            if (epoch != before || version < 0 || frequency != Stopwatch.Frequency
                || (version > 0 && last is null) || (version == 0 && last is not null)) return null;
            return new(epoch, version, last, frequency)
            {
                PreviousPurchaseStopTimestamp = data.TryGetProperty("previousPurchaseStopTimestamp", out var previous)
                    && previous.ValueKind == JsonValueKind.Number && previous.TryGetInt64(out var stamp) && stamp > 0 ? stamp : null,
                PreviousStopHistoryKnown = !data.TryGetProperty("previousStopHistoryKnown", out var known)
                    || known.ValueKind == JsonValueKind.True
            };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { return null; }
    }

    internal static WorkflowStopAuthorityRecord FromExplicitIntent(ManualStopFence fence, string intentId, long timestamp)
    {
        if (string.IsNullOrWhiteSpace(intentId) || timestamp <= 0)
            throw new InvalidOperationException("启动意图缺少有效身份或时间");
        if (fence.LastManualStopTimestamp >= timestamp)
            throw new StartupSourceStoppedException("启动意图已被手动停止撤销；需要新的明确启动操作");
        return new(fence.Epoch, fence.Version, intentId, timestamp, fence.Frequency);
    }
}
