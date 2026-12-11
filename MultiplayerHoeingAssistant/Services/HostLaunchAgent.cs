using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record LocalHostAction(string Id, string Name, string Path, string Arguments, bool Batch)
{
    public override string ToString() => Name;
}
internal sealed record LocalHostSettings(string Server, string Name, string DeviceId, string Token,
    IReadOnlyList<LocalHostAction> Actions, Dictionary<string, DateTimeOffset>? CooldownUntil = null);

internal sealed class HostLaunchAgent : IDisposable
{
    internal const string Executable = "小号启动器.exe";
    private readonly object _gate = new();
    private readonly string _settingsPath;
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
    private readonly CancellationTokenSource _stop = new();
    private LocalHostSettings _settings;
    private readonly Dictionary<string, (long Stamp, TimeSpan Interval)> _cooldowns = new(StringComparer.Ordinal);
    private HostLaunchReceipt? _receipt;
    private bool _paused;
    private Task? _polling;

    public event Action<string>? StatusChanged;
    public event Action<string, string>? ActionCompleted;
    public string? LoadError { get; }
    public LocalHostSettings Settings { get { lock (_gate) return _settings; } }
    public bool Paused { get { lock (_gate) return _paused; } set { lock (_gate) _paused = value; } }

    public HostLaunchAgent(string? settingsPath = null)
    {
        var isolatedRoot = Environment.GetEnvironmentVariable("NEXUSBGI_HOST_LAUNCHER_DATA_ROOT");
        var dataRoot = !string.IsNullOrWhiteSpace(isolatedRoot) && Path.IsPathFullyQualified(isolatedRoot)
            ? isolatedRoot : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexusBGI", "HostLauncher");
        _settingsPath = settingsPath ?? Path.Combine(dataRoot, "settings.json");
        _settings = new("", Environment.MachineName, "", "", []);
        try
        {
            if (File.Exists(_settingsPath))
                _settings = JsonSerializer.Deserialize<LocalHostSettings>(File.ReadAllText(_settingsPath))
                    is { Actions: not null } saved ? saved : throw new IOException("配置不完整");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadError = "无法读取本机配置；原文件未覆盖。请先修复启动器配置后重新打开。";
        }
    }

    public void Start() { lock (_gate) _polling ??= Task.Run(() => RunAsync(_stop.Token)); }

    private void Save(LocalHostSettings next)
    {
        if (LoadError is not null) throw new IOException(LoadError);
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var nextPath = _settingsPath + ".writing";
        File.WriteAllText(nextPath, JsonSerializer.Serialize(next));
        File.Move(nextPath, _settingsPath, overwrite: true);
        _settings = next;
    }

    private static Uri Endpoint(string server, string relative)
    {
        if (!Uri.TryCreate(server.Trim(), UriKind.Absolute, out var address)
            || !(address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)
            || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new InvalidOperationException("请填写 HTTPS 服务器地址（仅本机测试可使用 HTTP）。");
        return new Uri(server.Trim().TrimEnd('/') + "/api/host-launch/" + relative, UriKind.Absolute);
    }

    public async Task PairAsync(string server, string code, string name, CancellationToken ct)
    {
        if (LoadError is not null) throw new IOException(LoadError);
        if (name.Trim() is not { Length: >= 1 and <= 64 } || code.Trim().Length != 32)
            throw new InvalidOperationException("请填写设备名称和团购房生成的 32 位配对码。");
        using var response = await _http.PostAsJsonAsync(Endpoint(server, "pair"),
            new HostLaunchPairRequest(code.Trim(), name.Trim()), ct);
        if (response.StatusCode == HttpStatusCode.BadRequest) throw new InvalidOperationException("配对码无效、已使用或已过期，请回房间重新生成。");
        response.EnsureSuccessStatusCode();
        var pair = await response.Content.ReadFromJsonAsync<HostLaunchPairReply>(cancellationToken: ct)
            ?? throw new IOException("服务端未确认配对");
        lock (_gate)
        {
            Save(_settings with { Server = server.Trim(), Name = name.Trim(), DeviceId = pair.DeviceId, Token = pair.Token });
            _receipt = null;
        }
    }

    public void SaveAction(LocalHostAction action)
    {
        if (action.Name is not { Length: >= 1 and <= 64 } || !Path.IsPathFullyQualified(action.Path) || !File.Exists(action.Path)
            || !ValidExtension(action) || action.Batch && action.Path.Contains('%'))
            throw new InvalidOperationException("请输入动作名称，选择本机有效的 EXE 或 BAT 文件；BAT 路径不能含 %。");
        lock (_gate)
        {
            var existing = _settings.Actions.ToList();
            var index = existing.FindIndex(a => a.Id == action.Id);
            if (index < 0)
            {
                if (existing.Count >= 40) throw new InvalidOperationException("最多可登记 40 个本机动作。");
                existing.Add(action);
            }
            else existing[index] = action;
            Save(_settings with { Actions = existing });
        }
    }

    private static bool ValidExtension(LocalHostAction action) => action.Batch
        ? Path.GetExtension(action.Path).Equals(".bat", StringComparison.OrdinalIgnoreCase)
        : Path.GetExtension(action.Path).Equals(".exe", StringComparison.OrdinalIgnoreCase);

    public void RemoveAction(string id)
    {
        lock (_gate) Save(_settings with { Actions = _settings.Actions.Where(a => a.Id != id).ToArray() });
    }

    private bool IsCooling(string group) => _cooldowns.TryGetValue(group, out var cooldown)
        ? Stopwatch.GetElapsedTime(cooldown.Stamp) < cooldown.Interval
        : _settings.CooldownUntil?.GetValueOrDefault(group) > DateTimeOffset.UtcNow;

    private string[] CoolingGroups() => _cooldowns.Keys.Concat(_settings.CooldownUntil?.Keys.AsEnumerable() ?? [])
        .Distinct(StringComparer.Ordinal).Where(IsCooling).ToArray();

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var settings = Settings;
            if (settings.DeviceId.Length != 0)
            {
                try { if (await PollAsync(settings, ct).ConfigureAwait(false)) continue; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidOperationException)
                { StatusChanged?.Invoke("与协调服务器连接中断，正在重连。"); }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> PollAsync(LocalHostSettings settings, CancellationToken ct)
    {
        HostLaunchPoll poll;
        lock (_gate) poll = new(settings.Actions.Select(a => new HostLaunchActionInfo(a.Id, a.Name)).ToArray(), _receipt, !_paused, CoolingGroups());
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(settings.Server, settings.DeviceId + "/poll"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
        request.Content = JsonContent.Create(poll);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            StatusChanged?.Invoke("设备未获授权，请在房间重新配对。");
            return false;
        }
        response.EnsureSuccessStatusCode();
        var next = await response.Content.ReadFromJsonAsync<HostLaunchNext>(cancellationToken: ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (_settings.DeviceId != settings.DeviceId || ct.IsCancellationRequested) return false;
            if (_receipt == poll.Receipt) _receipt = null;
            StatusChanged?.Invoke(_paused ? "已暂停接收启动动作" : "设备在线 · 连接协调服务器");
            if (next?.Job is { } job)
            {
                if (_paused)
                    _receipt = new(job.RequestId, false, Retryable: true, Deferred: true);
                else if (job.Pacing is { Bypass: false } paced && IsCooling(paced.Group))
                    _receipt = new(job.RequestId, false, Retryable: true);
                else Execute(job);
                return true; // Acknowledge immediately, rather than adding the polling interval to the launch spacing.
            }
            return false;
        }
    }

    // 本机试启动与正式接令复用同一份已保存动作。试启动不提交房间回执。
    internal void TestAction(string id)
    {
        lock (_gate)
        {
            var result = Launch(id, test: true);
            ActionCompleted?.Invoke(id, result.Message);
        }
    }

    private (bool Started, bool Retryable, string Message) Launch(string id, bool test = false)
    {
        var action = _settings.Actions.FirstOrDefault(a => a.Id == id);
        if (action is null) return (false, false, "未找到已保存的动作，请刷新后重试。");
        try
        {
            if (!ValidExtension(action) || !Path.IsPathFullyQualified(action.Path) || !File.Exists(action.Path)
                || action.Batch && action.Path.Contains('%')) throw new FileNotFoundException();
            var start = new ProcessStartInfo
            {
                FileName = action.Batch ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : action.Path,
                Arguments = action.Batch ? $"/d /v:off /s /c \"\"{action.Path}\"\"" : action.Arguments,
                WorkingDirectory = Path.GetDirectoryName(action.Path)!,
                UseShellExecute = false,
                CreateNoWindow = action.Batch
            };
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
            return (true, false, test ? $"已发起「{action.Name}」试启动，请在本机确认。"
                : $"已发起「{action.Name}」，请在团购房间确认小号上线。");
        }
        catch (Win32Exception e)
        {
            return (false, e.NativeErrorCode is 32 or 33 or 170 or 1237, $"「{action.Name}」启动失败，Windows 错误 {e.NativeErrorCode}。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return (false, false, $"「{action.Name}」未执行，请检查文件路径和权限。");
        }
    }

    private void Execute(HostLaunchJob job)
    {
        var result = Launch(job.ActionId);
        _receipt = new(job.RequestId, result.Started, result.Retryable);
        if (result.Started && job.Pacing is { Group.Length: > 0, IntervalSeconds: > 0 and <= 3600 } pacing)
        {
            var now = DateTimeOffset.UtcNow;
            _cooldowns[pacing.Group] = (Stopwatch.GetTimestamp(), TimeSpan.FromSeconds(pacing.IntervalSeconds));
            var until = (_settings.CooldownUntil ?? []).Where(entry => entry.Value > now)
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            until[pacing.Group] = now.AddSeconds(pacing.IntervalSeconds);
            var updated = _settings with { CooldownUntil = until };
            try { Save(updated); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _settings = updated;
                result.Message += " 本机时间记录写入失败，本次间隔仍有效。";
            }
        }
        ActionCompleted?.Invoke(job.ActionId, result.Message);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _http.Dispose();
    }
}
