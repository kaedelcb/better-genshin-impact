using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>嘟嘟可统一设置（P3 尾巴收口：卡死阈值 + 截图设置 + 全部静音 集中持久化）。</summary>
public class DodocoSettings
{
    public const int DefaultIncidentRetentionCount = 50;
    /// <summary>卡死判定阈值（分钟）：任务运行中但日志超时无新行 → 疑似卡死。默认 3。</summary>
    [JsonPropertyName("stallThresholdMinutes")] public int StallThresholdMinutes { get; set; } = 3;
    /// <summary>截图自动刷新间隔（秒）：1/3/5/10 之一。默认 3（仅在开启自动刷新时生效）。</summary>
    [JsonPropertyName("screenshotIntervalSeconds")] public int ScreenshotIntervalSeconds { get; set; } = 3;
    /// <summary>截图自动刷新开关（默认手动）。</summary>
    [JsonPropertyName("screenshotAutoRefresh")] public bool ScreenshotAutoRefresh { get; set; }
    /// <summary>截图缩略宽度（像素，高度等比缩放，JPEG 质量 ~70）。默认 1280。</summary>
    [JsonPropertyName("thumbnailWidth")] public int ThumbnailWidth { get; set; } = 1280;
    /// <summary>全部静音：异常监控/卡死心跳只记录不红点/不响铃/不弹托盘。</summary>
    [JsonPropertyName("muteAll")] public bool MuteAll { get; set; }
    /// <summary>共享截图宽度（像素，高度等比缩放，JPEG 质量 ~75）：480/960/1280/1920 之一。默认 1280（480 在 1080p 屏上字完全看不清，仅作省流量兜底）。</summary>
    [JsonPropertyName("shareScreenshotWidth")] public int ShareScreenshotWidth { get; set; } = 1280;
    /// <summary>共享我的实时日志：开启后允许房间成员订阅本机 BGI 实时日志（观众驱动，500ms 合批）。
    /// 默认开——联机小队就是用来互相盯的；在意的人可手动关。</summary>
    [JsonPropertyName("shareRealtimeLog")] public bool ShareRealtimeLog { get; set; } = true;
    /// <summary>省流模式：被订阅时只转发 INF/WRN/ERR，丢弃 DBG。默认 false（全级别，含 DBG）。</summary>
    [JsonPropertyName("shareLogInfoOnly")] public bool ShareLogInfoOnly { get; set; }
    /// <summary>共享我的完整日志文件：开启后允许房间成员请求本机日志文件列表并下载（gzip 分块传输）。
    /// 默认开——注意完整日志可能包含本机路径等环境信息，在意的人可手动关。</summary>
    [JsonPropertyName("shareLogFiles")] public bool ShareLogFiles { get; set; } = true;
    /// <summary>允许同房成员远程访问异常监控及日报；默认关闭。</summary>
    [JsonPropertyName("shareDodocoWeb")] public bool ShareDodocoWeb { get; set; }
    /// <summary>允许低频控制本机主屏。默认开启，已保存的关闭选择优先。</summary>
    [JsonPropertyName("allowDesktopControl")] public bool AllowDesktopControl { get; set; } = true;
    /// <summary>事发录像总开关：开启后本机 BGI 运行期间后台按设定间隔截帧进环形缓冲；
    /// 命中标了"存快照"的监控规则时保存事发前后帧 + 触发日志到 log/incidents/。默认关。</summary>
    [JsonPropertyName("incidentSnapshotEnabled")] public bool IncidentSnapshotEnabled { get; set; }
    /// <summary>事发录像·环形缓冲时长（秒）：5~60，默认 10。缓冲时长决定"事发前"最多能回溯多久。</summary>
    [JsonPropertyName("incidentBufferSeconds")] public int IncidentBufferSeconds { get; set; } = 10;
    /// <summary>事发录像·截图间隔（秒）：0.5~5，默认 1。间隔越小缓冲帧越多、磁盘/CPU 开销越大。</summary>
    [JsonPropertyName("incidentCaptureIntervalSeconds")] public double IncidentCaptureIntervalSeconds { get; set; } = 1;
    /// <summary>事发录像·保存事发前秒数：1~20，默认 3（实际可存上限受环形缓冲时长限制）。</summary>
    [JsonPropertyName("incidentPreSeconds")] public int IncidentPreSeconds { get; set; } = 3;
    /// <summary>事发录像·保存事发后秒数：1~20，默认 3（触发后继续补采该时长的帧再封盘）。</summary>
    [JsonPropertyName("incidentPostSeconds")] public int IncidentPostSeconds { get; set; } = 3;
    /// <summary>事发录像保留次数：默认 50，0 表示不自动清理；超出时删除最旧的事件目录。</summary>
    [JsonPropertyName("incidentRetentionCount")] public int IncidentRetentionCount { get; set; } = DefaultIncidentRetentionCount;
}

/// <summary>
/// 嘟嘟可设置持久化服务：%APPDATA%/NexusBGI/dodoco_settings.json
/// （与 dodoco_watch_rules.json 同目录，跟随 AssistConfigManager 的配置目录约定）。
/// 读写均线程安全；Save 失败静默（设置丢失不影响主流程）。
/// </summary>
public sealed class DodocoSettingsService
{
    private readonly string _path;
    private readonly object _lock = new();
    private bool _configTransferActive;
    internal void SetConfigTransferActive(bool active)
    {
        lock (_lock) _configTransferActive = active;
    }
    private DodocoSettings _settings = new();

    /// <summary>设置变更通知（UI 线程订阅后自行刷新绑定）。</summary>
    public event Action? SettingsChanged;

    public DodocoSettingsService() : this(AssistantDataDirectory.Root) { }

    internal DodocoSettingsService(string dir)
    {
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "dodoco_settings.json");
        Load();
    }

    /// <summary>当前设置快照（副本，改了不影响持久化，需经 Update 写回）。</summary>
    public DodocoSettings Current
    {
        get
        {
            lock (_lock)
                return new DodocoSettings
                {
                    StallThresholdMinutes = _settings.StallThresholdMinutes,
                    ScreenshotIntervalSeconds = _settings.ScreenshotIntervalSeconds,
                    ScreenshotAutoRefresh = _settings.ScreenshotAutoRefresh,
                    ThumbnailWidth = _settings.ThumbnailWidth,
                    MuteAll = _settings.MuteAll,
                    ShareScreenshotWidth = _settings.ShareScreenshotWidth,
                    ShareRealtimeLog = _settings.ShareRealtimeLog,
                    ShareLogInfoOnly = _settings.ShareLogInfoOnly,
                    ShareLogFiles = _settings.ShareLogFiles,
                    ShareDodocoWeb = _settings.ShareDodocoWeb,
                    AllowDesktopControl = _settings.AllowDesktopControl,
                    IncidentSnapshotEnabled = _settings.IncidentSnapshotEnabled,
                    IncidentBufferSeconds = _settings.IncidentBufferSeconds,
                    IncidentCaptureIntervalSeconds = _settings.IncidentCaptureIntervalSeconds,
                    IncidentPreSeconds = _settings.IncidentPreSeconds,
                    IncidentPostSeconds = _settings.IncidentPostSeconds,
                    IncidentRetentionCount = _settings.IncidentRetentionCount
                };
        }
    }

    /// <summary>修改并立即持久化。mutate 里改副本，保存后触发 SettingsChanged。</summary>
    public void Update(Action<DodocoSettings> mutate)
    {
        lock (_lock)
        {
            if (_configTransferActive) return;
            mutate(_settings);
            SaveLocked();
        }
        SettingsChanged?.Invoke();
    }

    /// <summary>远程设置写入：先原子落盘，成功后才替换内存；失败不会宣称成功。</summary>
    public bool TryUpdate(Action<DodocoSettings> mutate)
    {
        lock (_lock)
        {
            if (_configTransferActive) return false;
            var copy = JsonSerializer.Deserialize<DodocoSettings>(JsonSerializer.Serialize(_settings))!;
            mutate(copy);
            var json = JsonSerializer.Serialize(copy, new JsonSerializerOptions { WriteIndented = true });
            if (!LocalPeerSyncService.WriteFileAtomic(_path, json)) return false;
            _settings = copy;
        }
        SettingsChanged?.Invoke();
        return true;
    }

    /// <summary>导入事务中只重载内存，不回写默认值或旧配置。</summary>
    internal void ReloadConfigTransferSettings()
    {
        lock (_lock)
        {
            _settings = File.Exists(_path)
                ? JsonSerializer.Deserialize<DodocoSettings>(File.ReadAllText(_path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("导入设置为空")
                : new DodocoSettings();
            NormalizeLocked();
        }
        SettingsChanged?.Invoke();
    }

    internal byte[] ExportConfigTransferSnapshot()
    {
        lock (_lock)
            return JsonSerializer.SerializeToUtf8Bytes(_settings, new JsonSerializerOptions { WriteIndented = true });
    }

    private void Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_path))
                {
                    var json = File.ReadAllText(_path);
                    _settings = JsonSerializer.Deserialize<DodocoSettings>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new DodocoSettings();
                    NormalizeLocked();
                    return;
                }
            }
            catch { /* 损坏则重建默认 */ }

            _settings = new DodocoSettings();
            // 迁移：P2 的"全部静音"曾存在 dodoco_watch_rules.json 里，首次建仓时沿用旧值
            try
            {
                var rulesPath = Path.Combine(Path.GetDirectoryName(_path)!, "dodoco_watch_rules.json");
                if (File.Exists(rulesPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(rulesPath));
                    if (doc.RootElement.TryGetProperty("muteAll", out var m) && m.ValueKind == JsonValueKind.True)
                        _settings.MuteAll = true;
                }
            }
            catch { /* 迁移失败用默认 false */ }
            NormalizeLocked();
            SaveLocked();
        }
    }

    /// <summary>数值域矫正（防止手改 JSON 出非法值）。</summary>
    private void NormalizeLocked()
    {
        if (_settings.StallThresholdMinutes < 1) _settings.StallThresholdMinutes = 3;
        if (_settings.ScreenshotIntervalSeconds is not (1 or 3 or 5 or 10)) _settings.ScreenshotIntervalSeconds = 3;
        if (_settings.ThumbnailWidth is < 320 or > 3840) _settings.ThumbnailWidth = 1280;
        if (_settings.ShareScreenshotWidth is not (480 or 960 or 1280 or 1920)) _settings.ShareScreenshotWidth = 1280;
        if (_settings.IncidentBufferSeconds is < 5 or > 60) _settings.IncidentBufferSeconds = 10;
        if (double.IsNaN(_settings.IncidentCaptureIntervalSeconds) ||
            _settings.IncidentCaptureIntervalSeconds is < 0.5 or > 5) _settings.IncidentCaptureIntervalSeconds = 1;
        if (_settings.IncidentPreSeconds is < 1 or > 20) _settings.IncidentPreSeconds = 3;
        if (_settings.IncidentPostSeconds is < 1 or > 20) _settings.IncidentPostSeconds = 3;
        if (_settings.IncidentRetentionCount < 0) _settings.IncidentRetentionCount = DodocoSettings.DefaultIncidentRetentionCount;
    }

    private void SaveLocked()
    {
        try
        {
            using var writing = ConfigFileWriteGate.Acquire(_path);
            File.WriteAllText(_path,
                JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DodocoSettingsService] 保存失败: {ex.Message}");
        }
    }
}
