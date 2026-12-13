using System.IO;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.Services;

// Opaque identifiers provided by the host. The coordinator never receives them.
internal sealed record HostedLaunchTarget(string Id, string Revision);
internal enum HostedLaunchOutcome { NotStarted, Connected, Unknown }
internal sealed record HostedLaunchResult(HostedLaunchOutcome Outcome, string Message);

internal sealed partial class HostLaunchAgent
{
    private sealed record HostedReservation(LocalHostPair Pair, HostLaunchJob Job, LocalHostAction Action,
        LocalHostRun Run, LocalHostRun? Previous, DateTimeOffset? PreviousCooling, DateTimeOffset? ReservedCooling);

    private int _hostedInFlight;
    private bool _hostedSuspended;
    private readonly Dictionary<string, int> _hostedPacingGroups = new(StringComparer.Ordinal);

    internal bool TrySuspendHosted()
    {
        lock (_gate)
        {
            if (_hostedInFlight != 0) return false;
            _hostedSuspended = true;
            return true;
        }
    }

    internal void ResumeHosted()
    {
        lock (_gate) _hostedSuspended = false;
    }

    private static bool IsHostedAddress(string? server) => Uri.TryCreate(server?.Trim(), UriKind.Absolute, out var address) &&
        (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp && address.IsLoopback) &&
        address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0;

    private static bool ValidHostedAction(LocalHostAction action) => action.HostedTarget is { } target &&
        ValidKey(action.Id) && ValidKey(target.Id) && ValidKey(target.Revision) && ValidUid(action.Uid) &&
        action.Path == "" && action.Arguments == "" && !action.Batch && action.CloseCommand is null &&
        action.CloseKind is (null or "session") && action.AllowedDeviceIds is { Count: 1 } devices && ValidKey(devices[0]);

    // Called under _gate, after the original poll's identity, pause, pacing and receipt checks.
    private HostLaunchReceipt? ReserveHostedLaunch(LocalHostPair pair, HostLaunchJob job, LocalHostAction action,
        out HostedReservation? reservation)
    {
        reservation = null;
        if (!ValidHostedAction(action) || job.Operation != "start" || pair.RoomCode is null || job.RoomCode != pair.RoomCode ||
            job.Uid != action.Uid || action.AllowedDeviceIds?.Contains(pair.DeviceId) != true ||
            !ValidKey(job.RequestId) || !ValidKey(job.LeaseId))
            return new(job.RequestId, false, Result: "stale");

        var previous = _settings.Runs.GetValueOrDefault(action.Id);
        if (previous is not null)
        {
            if (previous.DeviceId != pair.DeviceId || previous.RoomCode != pair.RoomCode || previous.Uid != job.Uid ||
                previous.RequestId == job.RequestId || previous.LeaseId == job.LeaseId)
                return new(job.RequestId, false, Result: "stale");
            // Do not automatically replay after an unknown dispatch, including after a process restart.
            if (previous.State == LocalHostRunState.Starting)
            {
                ActionCompleted?.Invoke(action.Id, "上一次连接结果待核对。核对目标桌面后可在本机清除启动记录。");
                return new(job.RequestId, false, Result: "stale");
            }
            if (job.Pacing?.Bypass != true && job.ReplacesConnectedLease != previous.LeaseId &&
                DateTimeOffset.UtcNow - previous.StartedAt < TimeSpan.FromMinutes(3))
                return new(job.RequestId, false, Result: "stale");
        }

        var run = new LocalHostRun(pair.DeviceId, pair.RoomCode, job.Uid, job.LeaseId, job.RequestId,
            DateTimeOffset.UtcNow, LocalHostRunState.Starting, CloseAuthorized: false);
        var next = WithRun(WithPair(_settings, pair), action.Id, run);
        DateTimeOffset? priorCooling = null, reservedCooling = null;
        if (job.Pacing is { Group.Length: > 0, IntervalSeconds: > 0 and <= 3600 } pacing)
        {
            priorCooling = next.CooldownUntil?.GetValueOrDefault(pacing.Group);
            next = ReserveInterval(next, pacing);
            reservedCooling = next.CooldownUntil![pacing.Group];
        }
        try { Save(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ActionCompleted?.Invoke(action.Id, "无法保存启动记录，未发起桌面连接。");
            return new(job.RequestId, false, Retryable: true, Result: "failed");
        }
        reservation = new(pair, job, action, run, previous, priorCooling, reservedCooling);
        ++_hostedInFlight;
        if (reservedCooling.HasValue && job.Pacing is { } assigned)
            _hostedPacingGroups[assigned.Group] = _hostedPacingGroups.GetValueOrDefault(assigned.Group) + 1;
        return null;
    }

    private async Task<bool> ExecuteHostedAsync(HostedReservation reservation, CancellationToken ct)
    {
        try { return await CompleteHostedAsync(reservation, ct).ConfigureAwait(false); }
        finally
        {
            lock (_gate)
            {
                --_hostedInFlight;
                if (reservation.ReservedCooling.HasValue && reservation.Job.Pacing is { } assigned)
                {
                    if (_hostedPacingGroups[assigned.Group] == 1) _hostedPacingGroups.Remove(assigned.Group);
                    else --_hostedPacingGroups[assigned.Group];
                }
            }
        }
    }

    private async Task<bool> CompleteHostedAsync(HostedReservation reservation, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var (owner, job, action, run, previous, priorCooling, reservedCooling) = reservation;
        bool Authorized()
        {
            lock (_gate)
                return !lifetime.IsCancellationRequested && !_settings.Paused && !_hostedSuspended && Current(owner) is { Paused: false } pair
                    && pair.RoomCode == owner.RoomCode && _settings.Actions.Any(a => ReferenceEquals(a, action))
                    && _settings.Runs.GetValueOrDefault(action.Id) == run;
        }

        HostedLaunchResult result;
        if (!Authorized()) result = new(HostedLaunchOutcome.NotStarted, "请求已暂停或本机授权已变化。");
        else
        {
            try { result = await _hostedLaunch!(action.HostedTarget!, Authorized, lifetime.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException or UnauthorizedAccessException)
            { result = new(HostedLaunchOutcome.Unknown, "连接结果待核对，没有重复发起。"); }
        }
        lock (_gate)
        {
            if (_settings.Runs.GetValueOrDefault(action.Id) != run) return false;
            var pair = Current(owner);
            if (result.Outcome == HostedLaunchOutcome.Unknown)
            {
                // Let the original delivery window report unknown. Do not send a false failed/started receipt.
                if (pair is not null) Record(pair, $"请求={job.RequestId} 连接结果待核对，保留防重记录");
                ActionCompleted?.Invoke(action.Id, result.Message);
                return false;
            }
            if (result.Outcome == HostedLaunchOutcome.Connected)
                _settings = WithRun(_settings, action.Id, run with { State = LocalHostRunState.Started });
            else
            {
                _settings = WithRun(_settings, action.Id, previous);
                if (reservedCooling.HasValue && job.Pacing is { } pacing && _settings.CooldownUntil is { } cooldowns &&
                    cooldowns.GetValueOrDefault(pacing.Group) == reservedCooling.Value)
                {
                    var restored = new Dictionary<string, DateTimeOffset>(cooldowns, StringComparer.Ordinal);
                    if (priorCooling > DateTimeOffset.UtcNow) restored[pacing.Group] = priorCooling!.Value;
                    else restored.Remove(pacing.Group);
                    _settings = _settings with { CooldownUntil = restored };
                }
            }
            ActionCompleted?.Invoke(action.Id, result.Message);
            if (pair is null || pair.RoomCode != owner.RoomCode)
            {
                Save(_settings);
                return false;
            }
            bool started = result.Outcome == HostedLaunchOutcome.Connected;
            return SaveReceipt(pair, job, new(job.RequestId, started, Result: started ? null : "failed"));
        }
    }
}
