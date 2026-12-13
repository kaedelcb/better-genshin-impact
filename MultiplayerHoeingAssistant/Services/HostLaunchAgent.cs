using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record LocalHostReply(HostLaunchJob Job, HostLaunchReceipt Receipt);
internal sealed record LocalHostPair(string Server, string Name, string DeviceId, string Token, string? RoomCode = null,
    bool Paused = false, HostLaunchReceipt? Receipt = null, IReadOnlyList<LocalHostReply>? Recent = null, bool ShareLogs = false)
{
    public override string ToString() => $"{RoomCode ?? "待确认房间"} · {Name}";
}

internal sealed record LocalHostSettings(string Server, string Name, string DeviceId, string Token,
    IReadOnlyList<LocalHostAction> Actions, Dictionary<string, DateTimeOffset>? CooldownUntil = null)
{
    public IReadOnlyList<LocalHostPair> Pairings { get; init; } = [];
    public Dictionary<string, LocalHostRun> Runs { get; init; } = [];
    public bool Paused { get; init; }
}

internal sealed partial class HostLaunchAgent : IDisposable
{
    internal const string Executable = "小号启动器.exe";
    private readonly object _gate = new();
    private readonly string _settingsPath;
    private readonly HttpClient _http;
    private readonly Func<LocalHostCommand, bool>? _simulate;
    private readonly Func<HostedLaunchTarget, Func<bool>, CancellationToken, Task<HostedLaunchResult>>? _hostedLaunch;
    private readonly List<Task> _pollWorkers = [];
    private readonly CancellationTokenSource _stop = new();
    private LocalHostSettings _settings;
    private readonly Dictionary<string, (long Stamp, TimeSpan Interval)> _cooldowns = new(StringComparer.Ordinal);
    private bool _started;

    public event Action<string, string>? StatusChanged;
    public event Action<string, string>? ActionCompleted;
    public string? LoadError { get; }
    internal bool IsIsolated { get; }
    public LocalHostSettings Settings { get { lock (_gate) return _settings; } }
    public bool Paused
    {
        get => Settings.Paused;
        set
        {
            lock (_gate)
            {
                SavePause(_settings with { Paused = value }, value);
                foreach (var pair in _settings.Pairings) Record(pair, value ? "暂停全部接令" : "恢复全部接令");
            }
        }
    }

    public HostLaunchAgent(string? settingsPath = null) : this(settingsPath, new HttpClientHandler { AllowAutoRedirect = false }, null) { }

    internal HostLaunchAgent(string? settingsPath, HttpMessageHandler transport, Func<LocalHostCommand, bool>? simulate,
        Func<HostedLaunchTarget, Func<bool>, CancellationToken, Task<HostedLaunchResult>>? hostedLaunch = null)
    {
        if ((simulate != null || hostedLaunch != null) && (string.IsNullOrWhiteSpace(settingsPath) || !Path.IsPathFullyQualified(settingsPath)))
            throw new ArgumentException("模拟或内置动作必须指定独立配置的绝对路径。", nameof(settingsPath));
        if (simulate != null && hostedLaunch != null) throw new ArgumentException("试验回调不能代替宿主执行接口。");
        _http = new HttpClient(transport) { Timeout = TimeSpan.FromSeconds(8) };
        _simulate = simulate;
        _hostedLaunch = hostedLaunch;
        var isolatedRoot = Environment.GetEnvironmentVariable("NEXUSBGI_HOST_LAUNCHER_DATA_ROOT");
        IsIsolated = settingsPath is not null || !string.IsNullOrWhiteSpace(isolatedRoot);
        var dataRoot = !string.IsNullOrWhiteSpace(isolatedRoot) ? isolatedRoot
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusBGI", "HostLauncher");
        _settingsPath = settingsPath ?? Path.Combine(dataRoot, "settings.json");
        _settings = new("", Environment.MachineName, "", "", []);
        if (settingsPath is null && IsIsolated && !Path.IsPathFullyQualified(_settingsPath))
        {
            LoadError = "隔离目录需使用绝对路径，未加载本机配置。";
            return;
        }
        try
        {
            if (!File.Exists(_settingsPath)) return;
            var saved = JsonSerializer.Deserialize<LocalHostSettings>(File.ReadAllText(_settingsPath));
            if (saved is not { Actions: not null, Pairings: not null, Runs: not null }
                || saved.Actions.Any(a => a is null || string.IsNullOrEmpty(a.Id))
                || saved.Actions.DistinctBy(a => a.Id).Count() != saved.Actions.Count)
                throw new IOException("配置不完整");
            // 旧版只存一组凭据。先在内存接续，首次正常写入时再迁移，房间号由鉴权后的轮询补齐。
            if (!string.IsNullOrEmpty(saved.DeviceId))
            {
                var legacy = new LocalHostPair(saved.Server, saved.Name, saved.DeviceId, saved.Token);
                saved = saved with { DeviceId = "", Token = "", Pairings = [legacy, .. saved.Pairings] };
            }
            if (saved.Pairings.Any(p => p is null || !ValidKey(p.DeviceId) || string.IsNullOrWhiteSpace(p.Token)
                || string.IsNullOrWhiteSpace(p.Server) || p.RoomCode is not null && !ValidKey(p.RoomCode))
                || saved.Pairings.DistinctBy(p => p.DeviceId).Count() != saved.Pairings.Count)
                throw new IOException("配对配置不完整");
            if (_hostedLaunch is not null && (saved.Pairings.Any(p => !IsHostedAddress(p.Server))
                || saved.Actions.Any(a => !ValidHostedAction(a))))
                throw new IOException("内置启动器配置不允许使用旧版动作或未加密的远程配对地址。");
            _settings = saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = "无法读取本机配置，原文件未覆盖。请先修复启动器配置后重新打开。";
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _stop.IsCancellationRequested) return;
            _started = true;
            PruneLogs();
            foreach (var pair in _settings.Pairings)
            {
                Record(pair, $"启动器运行，版本 {typeof(HostLaunchAgent).Assembly.GetName().Version}");
                StartPolling(pair);
            }
        }
    }

    private void Save(LocalHostSettings next)
    {
        if (LoadError is not null) throw new IOException(LoadError);
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var nextPath = _settingsPath + ".writing";
        File.WriteAllText(nextPath, JsonSerializer.Serialize(next));
        File.Move(nextPath, _settingsPath, overwrite: true);
        _settings = next;
    }

    private static bool ValidKey(string? key) => key is { Length: > 0 and <= 128 }
        && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool IsPublicIp(Uri address)
    {
        if (!IPAddress.TryParse(address.DnsSafeHost, out var ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        // 公网服务地址排除私网、共享地址、回环、链路本地和保留网段。
        return ip.GetAddressBytes() switch
        {
            [0 or 10 or 127 or >= 224, _, _, _] => false,
            [100, >= 64 and <= 127, _, _] => false,
            [169, 254, _, _] or [172, >= 16 and <= 31, _, _] => false,
            [192, 0, 0 or 2, _] or [192, 88, 99, _] or [192, 168, _, _] => false,
            [198, 18 or 19, _, _] or [198, 51, 100, _] or [203, 0, 113, _] => false,
            [_, _, _, _] => true,
            [0x20, 0x01, 0x0d, 0xb8, ..] or [0x3f, 0xff, < 0x10, ..] => false, // IPv6 文档网段
            [>= 0x20 and <= 0x3f, ..] => ip.ScopeId == 0, // IPv6 全球单播 2000::/3
            _ => false
        };
    }

    private static Uri Endpoint(string server, string relative)
    {
        if (!Uri.TryCreate(server.Trim(), UriKind.Absolute, out var address)
            || !(address.Scheme == Uri.UriSchemeHttps
                || address.Scheme == Uri.UriSchemeHttp && (address.IsLoopback || IsPublicIp(address)))
            || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new InvalidOperationException("请填写 HTTPS 服务器地址。公网 IP 和本机回环地址可使用 HTTP。");
        return new Uri(server.Trim().TrimEnd('/') + "/api/host-launch/" + relative, UriKind.Absolute);
    }

    private static HttpRequestMessage DeviceRequest(LocalHostPair pair, string operation) =>
        new(HttpMethod.Post, Endpoint(pair.Server, pair.DeviceId + "/" + operation))
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", pair.Token) }
        };

    private LocalHostPair? Current(LocalHostPair pair) => _settings.Pairings.FirstOrDefault(p =>
        p.DeviceId == pair.DeviceId && p.Server == pair.Server && p.Token == pair.Token);

    private static LocalHostSettings WithPair(LocalHostSettings settings, LocalHostPair pair) => settings with
    {
        Pairings = settings.Pairings.Select(p => p.DeviceId == pair.DeviceId ? pair : p).ToArray()
    };

    public async Task PairAsync(string server, string code, string name, CancellationToken ct)
    {
        if (LoadError is not null) throw new IOException(LoadError);
        if (_hostedLaunch is not null && !IsHostedAddress(server))
            throw new InvalidOperationException("内置启动器的远程配对必须使用 HTTPS；本机测试可以用回环 HTTP。");
        if (name.Trim() is not { Length: >= 1 and <= 64 } || code.Trim().Length != 32)
            throw new InvalidOperationException("请填写设备名称和房间生成的 32 位配对码。");
        using var response = await _http.PostAsJsonAsync(Endpoint(server, "pair"),
            new HostLaunchPairRequest(code.Trim(), name.Trim()), ct);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new InvalidOperationException("配对码无效、已使用或已过期，请回房间重新生成。");
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<HostLaunchPairReply>(cancellationToken: ct);
        if (reply is null || !ValidKey(reply.DeviceId) || string.IsNullOrWhiteSpace(reply.Token)
            || reply.RoomCode is not null && !ValidKey(reply.RoomCode)) throw new IOException("服务端未确认配对");
        var pair = new LocalHostPair(server.Trim(), name.Trim(), reply.DeviceId, reply.Token, reply.RoomCode);
        lock (_gate)
        {
            if (_settings.Pairings.Any(p => p.DeviceId == pair.DeviceId))
                throw new InvalidOperationException("该设备标识已配对，原配对未更改。");
            Save(_settings with { Server = pair.Server, Name = pair.Name, Pairings = [.. _settings.Pairings, pair] });
            Record(pair, "已配对");
            if (_started && !_stop.IsCancellationRequested) StartPolling(pair);
        }
    }

    private void SavePause(LocalHostSettings next, bool paused)
    {
        // 写盘失败时本次暂停仍然有效。恢复接令则等配置保存成功后才生效。
        if (paused) _settings = next;
        Save(next);
    }

    public void SetRoomPaused(string deviceId, bool paused)
    {
        lock (_gate)
        {
            var pair = _settings.Pairings.First(p => p.DeviceId == deviceId);
            if (pair.Paused == paused) return;
            SavePause(WithPair(_settings, pair with { Paused = paused }), paused);
            Record(pair, paused ? "暂停接令" : "恢复接令");
        }
    }

    public async Task UnpairAsync(string deviceId, CancellationToken ct)
    {
        LocalHostPair pair;
        lock (_gate)
        {
            // 解除请求在途或回执丢失时，已领取的任务也不能执行。未确认解除的配对可以手动恢复。
            SetRoomPaused(deviceId, true);
            if (_settings.Pairings.Any(p => p.DeviceId == deviceId && p.ShareLogs)) SetLogSharing(deviceId, false);
            pair = _settings.Pairings.First(p => p.DeviceId == deviceId);
        }
        using var request = DeviceRequest(pair, "unpair");
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.NoContent)
            throw new InvalidOperationException($"服务器未确认解除配对（{(int)response.StatusCode}）。");
        lock (_gate)
        {
            if (Current(pair) is null) return;
            var next = _settings with
            {
                Pairings = _settings.Pairings.Where(p => p.DeviceId != deviceId).ToArray(),
                Actions = _settings.Actions.Select(a => a.AllowedDeviceIds?.Contains(deviceId) == true
                    ? a with { AllowedDeviceIds = a.AllowedDeviceIds.Where(id => id != deviceId).ToArray() } : a).ToArray()
            };
            // 解除配对不能证明程序已退出，保留防重记录，撤销这次启动的关闭权限。
            foreach (var (id, run) in next.Runs.Where(entry => entry.Value.DeviceId == deviceId))
                next = WithRun(next, id, run with { CloseAuthorized = false });
            _settings = next;
            Record(pair, "解除配对");
            Save(next);
        }
    }

    private bool IsCooling(string group) => _hostedPacingGroups.ContainsKey(group) || (_cooldowns.TryGetValue(group, out var cooldown)
        ? Stopwatch.GetElapsedTime(cooldown.Stamp) < cooldown.Interval
        : _settings.CooldownUntil?.GetValueOrDefault(group) > DateTimeOffset.UtcNow);

    private string[] CoolingGroups() => _cooldowns.Keys.Concat(_settings.CooldownUntil?.Keys.AsEnumerable() ?? [])
        .Concat(_hostedPacingGroups.Keys).Distinct(StringComparer.Ordinal).Where(IsCooling).ToArray();

    private void StartPolling(LocalHostPair pair)
    {
        _pollWorkers.RemoveAll(t => t.IsCompleted);
        _pollWorkers.Add(Task.Run(() => RunAsync(pair, _stop.Token)));
    }

    internal async Task StopHostedAsync()
    {
        Dispose();
        Task[] workers;
        lock (_gate) workers = _pollWorkers.ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    private async Task RunAsync(LocalHostPair identity, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            lock (_gate) if (Current(identity) is null) return;
            try { if (await PollAsync(identity, ct).ConfigureAwait(false)) continue; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Network(identity, "无法保存本机状态，请检查写入权限，正在重试。"); }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException)
            { Network(identity, "连接中断，正在重连。"); }
            try { await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task<bool> PollAsync(LocalHostPair identity, CancellationToken ct)
    {
        HostLaunchPoll poll;
        IReadOnlyList<LocalHostAction> actions;
        lock (_gate)
        {
            if (Current(identity) is not { } pair) return false;
            PruneLogs();
            actions = _hostedLaunch is null
                ? _settings.Actions.Where(a => a.HostedTarget is null).ToArray()
                : _settings.Actions.Where(a => ValidHostedAction(a) && a.AllowedDeviceIds?.Contains(pair.DeviceId) == true).ToArray();
            poll = new(actions.Select(a => Describe(a, pair)).ToArray(), pair.Receipt,
                !_settings.Paused && !_hostedSuspended && !pair.Paused, CoolingGroups(), SupportsManagement: true,
                ShareLogs: pair.ShareLogs, LogFiles: pair.ShareLogs ? ListLogs(pair) : null);
        }
        using var request = DeviceRequest(identity, "poll");
        request.Content = JsonContent.Create(poll);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            Network(identity, "未获授权，请在房间重新配对。");
            return false;
        }
        response.EnsureSuccessStatusCode();
        var next = await response.Content.ReadFromJsonAsync<HostLaunchNext>(cancellationToken: ct).ConfigureAwait(false)
            ?? throw new JsonException();
        HostedReservation? hostedReservation = null;
        lock (_gate)
        {
            if (Current(identity) is not { } pair || ct.IsCancellationRequested) return false;
            if (next.RoomCode is { } room && (!ValidKey(room) || pair.RoomCode is not null && room != pair.RoomCode))
            {
                Network(pair, "服务器返回的房间与配对不符，已拒绝接令。");
                return false;
            }
            var updated = pair with { RoomCode = pair.RoomCode ?? next.RoomCode, Receipt = null };
            if (poll.Receipt is { } sent && ValidKey(sent.RequestId)) Record(updated, $"回执已送达服务器 请求={sent.RequestId}");
            if (next.Job is not { } job)
            {
                if (pair != updated) Save(WithPair(_settings, updated));
                Network(pair, "在线");
                if (next.LogRequest is { } log && poll.ShareLogs == true) SendLog(updated, log);
                return false;
            }

            // 各房间独立等待网络。拿到任务后，在同一个宿主锁内重验暂停、动作版本、归属和间隔。
            var action = actions.FirstOrDefault(a => a.Id == job.ActionId);
            var requestId = ValidKey(job.RequestId) ? job.RequestId : "无效";
            var operation = job.Operation == "close" ? "关闭" : job.Operation == "start" ? "启动" : "无效";
            Record(updated, $"收到{operation}请求 UID={(ValidUid(job.Uid) ? job.Uid : "未指定")} 请求={requestId}");
            var cached = updated.Recent?.FirstOrDefault(r => r.Job.RequestId == job.RequestId);
            HostLaunchReceipt? receipt;
            if (cached is not null)
                receipt = cached.Job == job ? cached.Receipt : new(job.RequestId, false, Result: "stale");
            else if (!poll.CanStart || _settings.Paused || _hostedSuspended || pair.Paused)
                receipt = new(job.RequestId, false, Retryable: true, Deferred: true);
            else if (action is null || !_settings.Actions.Any(a => ReferenceEquals(a, action))
                || job.RoomCode is not null && job.RoomCode != updated.RoomCode)
                receipt = new(job.RequestId, false, Result: "stale");
            else if (job.Operation == "start" && job.Pacing is { Bypass: false, Group.Length: > 0, IntervalSeconds: > 0 } paced
                && IsCooling(paced.Group))
                receipt = new(job.RequestId, false, Retryable: true, Deferred: true);
            else if (action.HostedTarget is not null && _hostedLaunch is not null)
                receipt = ReserveHostedLaunch(updated, job, action, out hostedReservation);
            else receipt = Execute(updated, job, action);
            if (receipt is not null) return SaveReceipt(updated, job, receipt, cached is not null);
        }
        return await ExecuteHostedAsync(hostedReservation!, ct).ConfigureAwait(false);
    }

    private bool SaveReceipt(LocalHostPair pair, HostLaunchJob job, HostLaunchReceipt receipt, bool duplicate = false)
    {
        var operation = job.Operation == "close" ? "关闭" : job.Operation == "start" ? "启动" : "无效";
        var requestId = ValidKey(job.RequestId) ? job.RequestId : "无效";
        var outcome = receipt.Deferred ? "暂停或冷却中，退回待重试" : receipt.Started
            ? job.Operation == "close" ? "关闭动作已发出，退出待确认" : "启动动作已发出"
            : receipt.Result == "stale" ? "请求已失效或未授权" : "执行失败";
        Record(pair, $"{operation} 请求={requestId} {(duplicate ? "重复请求，复用原回执" : outcome)}");
        // 暂停退回的关闭任务会以原请求号重新派发，只缓存已处理的回执。
        var recent = receipt.Deferred || duplicate ? pair.Recent
            : (pair.Recent ?? []).Prepend(new LocalHostReply(job, receipt)).Take(40).ToArray();
        // 先保留内存回执。落盘失败时下次轮询仍能补交，磁盘上的执行前记录负责重启防重。
        _settings = WithPair(_settings, pair with { Receipt = receipt, Recent = recent });
        Save(_settings);
        Network(pair, "在线");
        return true;
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_gate) foreach (var pair in _settings.Pairings) Record(pair, "启动器退出");
        _http.Dispose();
    }
}
