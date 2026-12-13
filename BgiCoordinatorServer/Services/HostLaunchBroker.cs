using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

/// <summary>Executes no commands itself. Callers own their authorization and business completion rules.</summary>
public sealed partial class HostLaunchBroker(string path, TimeProvider? clock = null, ILogger<HostLaunchBroker>? logger = null)
{
    private void TraceHolder(string scope, string message)
    {
        if (logger == null) return;
        using var room = logger.BeginScope(new RoomLogScopeSnapshot([RoomCode(scope)]));
        logger.LogInformation("[小号管理] {Message}", message);
    }

    private readonly object _gate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    // 同机游戏启动共用冷却组，其他动作可不传节流策略。
    private const string PurchaseCaller = "purchase-holder";
    private static HostLaunchPolicy Pacing(HolderLaunchSettings settings) => new(PurchaseCaller, settings.IntervalSeconds);
    private static readonly TimeSpan DeliveryWindow = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan QueueLifetime = TimeSpan.FromMinutes(10);
    private static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool IsKey(string? value) => Guid.TryParseExact(value, "N", out _);
    private readonly Dictionary<string, (string Scope, DateTimeOffset Expires)> _codes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeviceRuntime> _runtime = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Scope, string Caller, string Target), Work> _work = [];
    internal sealed record Target(string Key, string DeviceId, string ActionId);
    private Registry? _registry;

    private sealed record Device(string Id, string Scope, string Name, string TokenHash);
    private sealed record Registry(Dictionary<string, Device> Devices, Dictionary<string, HolderLaunchSettings> Rooms);
    private sealed class DeviceRuntime
    {
        public DateTimeOffset Seen;
        public bool Paused;
        public bool SupportsManagement;
        public bool? Shared;
        public HostLogFile[] LogFiles = [];
        public Dictionary<string, DateTimeOffset> NextStarts { get; } = new(StringComparer.Ordinal);
        public IReadOnlyList<HostLaunchActionInfo> Actions = [];
    }
    private sealed class Work(Target target, bool manual, DateTimeOffset now, bool followRoom)
    {
        // 仅团购自动需求由房间在线事实决定是否继续等待。一次性请求仍有有效期。
        public bool FollowRoom { get; set; } = followRoom;
        public Target Target { get; } = target;
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public bool Manual { get; set; } = manual;
        public HostLaunchPolicy? Pacing { get; set; }
        public DateTimeOffset Enqueued { get; } = now;
        public DateTimeOffset Expires { get; set; } = now + QueueLifetime;
        public DateTimeOffset Changed { get; set; } = now;
        public DateTimeOffset ReservedUntil { get; set; }
        public int Attempts { get; set; }
        public bool RetryAllowed { get; set; } = true;
        public string Status { get; set; } = "queued";
    }

    private Registry Load() => _registry ??= File.Exists(path)
        ? JsonSerializer.Deserialize<Registry>(File.ReadAllText(path)) ?? throw new IOException("启动器配置为空")
        : new Registry(new(StringComparer.Ordinal), new(StringComparer.Ordinal));

    private void Save(Registry next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".writing";
        File.WriteAllText(temp, JsonSerializer.Serialize(next));
        File.Move(temp, path, overwrite: true);
        _registry = next;
    }

    private DeviceRuntime DeviceState(string id)
    {
        if (!_runtime.TryGetValue(id, out var state)) _runtime[id] = state = new();
        return state;
    }

    internal bool IsConfigured(string scope)
    {
        lock (_gate) return Load().Rooms.ContainsKey(scope);
    }

    internal string MakePairCode(string scope)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var key in _codes.Where(p => p.Value.Expires <= now || p.Value.Scope == scope).Select(p => p.Key).ToArray())
                _codes.Remove(key);
            var code = Secret();
            _codes.Add(code, (scope, now.AddMinutes(10)));
            return code;
        }
    }

    public HostLaunchPairReply? Pair(HostLaunchPairRequest request)
    {
        if (request.Code is not { Length: 32 } || request.Name?.Trim() is not { Length: >= 1 and <= 64 } name) return null;
        lock (_gate)
        {
            if (!_codes.TryGetValue(request.Code, out var pair) || pair.Expires <= _clock.GetUtcNow()) return null;
            var current = Load();
            if (current.Devices.Values.Count(d => d.Scope == pair.Scope) >= 20) return null;
            var id = Guid.NewGuid().ToString("N");
            var token = Secret() + Secret();
            var devices = new Dictionary<string, Device>(current.Devices, StringComparer.Ordinal)
                { [id] = new(id, pair.Scope, name, Hash(token)) };
            Save(current with { Devices = devices });
            _codes.Remove(request.Code);
            return new(id, token, RoomCode(pair.Scope));
        }
    }

    private static string RoomCode(string scope) => scope.Split(':', 2)[0];

    internal bool Unpair(string id, string token)
    {
        lock (_gate)
        {
            if (Authenticate(id, token) is not { } device) return false;
            var current = Load();
            var devices = new Dictionary<string, Device>(current.Devices, StringComparer.Ordinal);
            devices.Remove(id);
            var rooms = new Dictionary<string, HolderLaunchSettings>(current.Rooms, StringComparer.Ordinal);
            if (rooms.TryGetValue(device.Scope, out var settings))
                rooms[device.Scope] = settings with { Bindings = settings.Bindings.Where(b => b.DeviceId != id).ToArray() };
            Save(current with { Devices = devices, Rooms = rooms });
            ForgetLogs(device);
            _runtime.Remove(id);
            var state = State(device.Scope);
            foreach (var entry in state.Runs.Where(p => p.Value.Binding.DeviceId == id).ToArray()) state.Runs.Remove(entry.Key);
            SaveActivity();
            foreach (var key in _work.Where(w => w.Value.Target.DeviceId == id).Select(w => w.Key).ToArray())
                _work.Remove(key);
            return true;
        }
    }

    internal HolderLaunchSettings ReadSettings(string scope)
    {
        lock (_gate) return Load().Rooms.GetValueOrDefault(scope) ?? new(false, []);
    }

    internal bool SetSettings(string scope, HolderLaunchSettings settings, IReadOnlyCollection<string> holderUids)
    {
        if (settings.Bindings is not { Count: <= 64 } bindings || bindings.Count > holderUids.Count
            || settings.IntervalSeconds is < 0 or > 3600) return false;
        lock (_gate)
        {
            var current = Load();
            if (bindings.Any(b => b is null || !holderUids.Contains(b.Uid) || !IsKey(b.DeviceId) || !IsKey(b.ActionId)
                    || current.Devices.GetValueOrDefault(b.DeviceId)?.Scope != scope)
                || bindings.Select(b => b.Uid).Distinct().Count() != bindings.Count
                || bindings.Select(b => (b.DeviceId, b.ActionId)).Distinct().Count() != bindings.Count) return false;
            var rooms = new Dictionary<string, HolderLaunchSettings>(current.Rooms, StringComparer.Ordinal) { [scope] = settings };
            Save(current with { Rooms = rooms });
            var activity = State(scope);
            var runs = activity.Runs;
            var activeRules = settings.EffectiveRules() ?? [];
            activity.Delayed.RemoveAll(d => !activeRules.Any(r => RuleId(r) == d.Rule)
                || d.ReconnectInstance != null && (!current.Rooms.TryGetValue(scope, out var previous)
                    || previous.StopMode != settings.StopMode
                    || !previous.Bindings.Any(b => b.Uid == d.Uid && bindings.Contains(b))));
            foreach (var run in runs.Values.Where(r => r.Instruction is { Automatic: true, Operation: "stop" }
                         && r.Status is "stopping" or "waitingIdle" or "closeQueued"))
            {
                if (settings.StopMode != run.Instruction.Mode || !activeRules.Any(r => r.Operation == "stop"
                    && (r.Targets is not { Count: > 0 } || r.Targets.Contains(run.Binding.Uid))))
                {
                    Supersede(scope, run);
                    run.Suppressed = false;
                }
            }
            foreach (var entry in runs.Where(p => !Current(p.Value, settings)).ToArray())
            {
                Supersede(scope, entry.Value);
                runs.Remove(entry.Key);
            }
            SaveActivity();
            return true;
        }
    }

    internal void Observe(string scope, IReadOnlyCollection<string> holders, IReadOnlySet<string> online, bool hasMain, bool seedAutomatic)
    {
        lock (_gate)
        {
            var settings = ReadSettings(scope);
            foreach (var (key, work) in _work.Where(k => k.Key.Scope == scope && k.Key.Caller == PurchaseCaller).ToArray())
            {
                var targetStillNeeded = !online.Contains(key.Target) && holders.Contains(key.Target);
                var stillBound = targetStillNeeded && settings.Bindings.Any(b => ToTarget(b) == work.Target);
                Refresh(work, _clock.GetUtcNow());
                work.FollowRoom &= stillBound && settings.Automatic && hasMain;
                var eligible = stillBound && (work.Manual || work.FollowRoom);
                if (work.Status == "dispatching")
                {
                    // Keep the lease for the receipt, but changing demand must not allow an automatic replay.
                    work.RetryAllowed &= eligible;
                    continue;
                }
                if (!targetStillNeeded || work.Status == "queued" && !eligible) _work.Remove(key);
            }
            if (seedAutomatic && hasMain && settings.Automatic)
                Enqueue(scope, PurchaseCaller, settings.Bindings.Where(b => holders.Contains(b.Uid) && !online.Contains(b.Uid))
                    .Select(ToTarget), manual: false, Pacing(settings));
        }
    }

    private static Target ToTarget(HolderLaunchBinding binding) => new(binding.Uid, binding.DeviceId, binding.ActionId);

    // Caller names keep business keys separate; callers must authorize the scope before invoking this API.
    internal void Enqueue(string scope, string caller, IEnumerable<Target> targets, bool manual, HostLaunchPolicy? pacing = null)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var target in targets)
            {
                if (!IsKey(target.DeviceId) || !IsKey(target.ActionId)
                    || Load().Devices.GetValueOrDefault(target.DeviceId)?.Scope != scope) continue;
                var key = (scope, caller, target.Key);
                var followRoom = caller == PurchaseCaller && !manual;
                if (_work.TryGetValue(key, out var existing))
                {
                    Refresh(existing, now);
                    if (existing.Status == "dispatching") continue;
                    if (existing.Target == target)
                    {
                        if (existing.Status == "queued")
                        {
                            if (manual)
                            {
                                existing.Manual = true;
                                existing.Expires = now + QueueLifetime;
                            }
                            existing.FollowRoom |= followRoom;
                            if (pacing?.Bypass == true) existing.Pacing = pacing;
                            continue;
                        }
                        // 「启动全部」只补缺。尚在等上线或回执不明时，只有单号明确重启才可覆盖。
                        var bulk = caller == PurchaseCaller && pacing?.Bypass != true;
                        if (bulk && existing.Status == "unknown") continue;
                        if ((!manual || bulk) && existing.Status is "started" or "unknown"
                            && now - existing.Changed < TimeSpan.FromMinutes(3)) continue;
                    }
                }
                _work[key] = new(target, manual, now, followRoom) { Pacing = pacing };
            }
        }
    }

    internal void StartHolders(string scope, IReadOnlyCollection<string> holders, IReadOnlySet<string> online, string? uid)
    {
        lock (_gate)
            Enqueue(scope, PurchaseCaller, ReadSettings(scope).Bindings.Where(b => holders.Contains(b.Uid)
                && !online.Contains(b.Uid) && (uid is null || uid == b.Uid)).Select(ToTarget), manual: true,
                Pacing(ReadSettings(scope)) with { Bypass = uid is not null });
    }

    private static void Refresh(Work work, DateTimeOffset now)
    {
        if (work.Status == "dispatching" && now - work.Changed >= DeliveryWindow) work.Status = "unknown";
        if (work.Status != "queued" || now < work.Expires) return;
        if (!work.FollowRoom) work.Status = "expired";
        else if (work.Manual)
        {
            // 手动插队到期后，仍有效的团购自动需求按正常间隔执行。
            work.Manual = false;
            if (work.Pacing is { } pacing) work.Pacing = pacing with { Bypass = false };
        }
    }

    internal HolderLaunchRoomReply View(string scope, IReadOnlyCollection<string> holders, IReadOnlySet<string> online)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var settings = ReadSettings(scope);
            var devices = Load().Devices.Values.Where(d => d.Scope == scope).Select(d =>
            {
                var state = DeviceState(d.Id);
                var connected = now - state.Seen < TimeSpan.FromSeconds(15);
                return new HolderLaunchDevice(d.Id, d.Name, connected, state.Actions, connected && state.Paused, state.SupportsManagement);
            }).ToArray();
            foreach (var (_, work) in _work.Where(w => w.Key.Scope == scope && w.Key.Caller == PurchaseCaller)) Refresh(work, now);
            var rows = holders.Select(uid =>
            {
                var binding = settings.Bindings.FirstOrDefault(b => b.Uid == uid);
                var work = _work.GetValueOrDefault((scope, PurchaseCaller, uid));
                if (online.Contains(uid)) return new HolderLaunchRow(uid, "online");
                if (binding is null) return new HolderLaunchRow(uid, "unbound");
                if (work is not null && work.Target == ToTarget(binding) && work.Status != "queued")
                    return new(uid, work.Status == "started" && now - work.Changed >= TimeSpan.FromMinutes(3) ? "notOnline" : work.Status);
                if (work is null || work.Target != ToTarget(binding))
                    return new(uid, devices.Any(d => d.Id == binding.DeviceId && d.Online) ? "offline" : "deviceOffline");
                var wait = work.Pacing is { Bypass: false } pacing
                    ? DeviceState(binding.DeviceId).NextStarts.GetValueOrDefault(pacing.Group) : default;
                return new(uid, "queued", wait > now ? wait : null);
            }).ToArray();
            return new(settings, devices, rows);
        }
    }

    private Device? Authenticate(string id, string token) => IsKey(id) && token is { Length: 64 }
        && Load().Devices.TryGetValue(id, out var device) && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(device.TokenHash), Encoding.ASCII.GetBytes(Hash(token))) ? device : null;

    internal string? AuthenticatedScope(string id, string token)
    {
        lock (_gate) return Authenticate(id, token)?.Scope;
    }

    public HostLaunchNext? Poll(string id, string token, HostLaunchPoll poll)
    {
        if (!IsKey(id) || token is not { Length: 64 } || poll.Actions is not { Count: <= 40 }) return null;
        lock (_gate)
        {
            if (Authenticate(id, token) is not { } device) return null;
            var now = _clock.GetUtcNow();
            var state = DeviceState(id);
            UpdateLogSharing(device, state, poll);
            state.Seen = now;
            state.Paused = !poll.CanStart;
            state.SupportsManagement = poll.SupportsManagement;
            state.Actions = poll.Actions.Where(a => a is not null && IsKey(a.Id) && a.Name is { Length: >= 1 and <= 64 })
                .DistinctBy(a => a.Id).ToArray();
            var jobs = _work.Where(w => w.Key.Scope == device.Scope && w.Value.Target.DeviceId == id).Select(w => w.Value).ToArray();
            foreach (var work in jobs) Refresh(work, now);
            if (poll.Receipt is { } receipt && jobs.FirstOrDefault(w => w.Id == receipt.RequestId && w.Status is "dispatching" or "unknown") is { } handled)
            {
                handled.Changed = now;
                if (!receipt.Started && receipt.Deferred) handled.Attempts--;
                var retry = handled.RetryAllowed && (receipt.Deferred || receipt.Retryable && handled.Attempts < 2);
                handled.Status = receipt.Started ? "started" : retry ? "queued" : receipt.Result == "stale" ? "stale" : "failed";
                if (handled.Status == "queued")
                {
                    handled.Id = Guid.NewGuid().ToString("N");
                    Refresh(handled, now);
                }
                TraceHolder(device.Scope, $"启动器回执 UID={handled.Target.Key} 请求={receipt.RequestId} 状态={handled.Status}");
                TrackDeviceWork(device.Scope, handled);
                if (receipt.Started && handled.Pacing is { } used) state.NextStarts[used.Group] = now.AddSeconds(used.IntervalSeconds);
                else if (!receipt.Started && handled.Pacing is { Bypass: false } failed
                    && state.NextStarts.GetValueOrDefault(failed.Group) == handled.ReservedUntil)
                    state.NextStarts.Remove(failed.Group); // No actual launch, so unrelated targets need not wait.
            }
            var available = poll.CanStart && !jobs.Any(w => w.Status == "dispatching");
            if (ProcessClose(device, state, poll, available) is { } close) return new(close, RoomCode(device.Scope));
            if (!available) return LogPoll(device);
            foreach (var job in jobs.Where(w => w.Status == "queued").OrderByDescending(w => w.Pacing?.Bypass == true)
                .ThenByDescending(w => w.Manual).ThenBy(w => w.Attempts).ThenBy(w => w.Enqueued))
            {
                if (job.Pacing is { Bypass: false, IntervalSeconds: > 0 } pacing && (state.NextStarts.GetValueOrDefault(pacing.Group) > now
                    || poll.CoolingGroups?.Contains(pacing.Group) == true)) continue;
                job.Changed = now;
                if (!state.Actions.Any(a => a.Id == job.Target.ActionId && (string.IsNullOrEmpty(a.Uid) || a.Uid == job.Target.Key)))
                { job.Status = "missingAction"; TrackDeviceWork(device.Scope, job); continue; }
                job.Status = "dispatching";
                job.Attempts++;
                if (job.Pacing is { Bypass: false, IntervalSeconds: > 0 } reserved)
                    state.NextStarts[reserved.Group] = job.ReservedUntil = now.AddSeconds(reserved.IntervalSeconds) + DeliveryWindow;
                TrackDeviceWork(device.Scope, job);
                TraceHolder(device.Scope, $"派发启动 UID={job.Target.Key} 请求={job.Id}");
                var run = State(device.Scope).Runs.GetValueOrDefault(job.Target.Key);
                return new(new(job.Id, job.Target.ActionId, job.Pacing, Uid: job.Target.Key,
                    RoomCode: RoomCode(device.Scope), LeaseId: job.Id,
                    ReplacesConnectedLease: run?.Lease == job.Id ? run.ConnectedLease : null), RoomCode(device.Scope));
            }
            return LogPoll(device);
        }
    }
}
