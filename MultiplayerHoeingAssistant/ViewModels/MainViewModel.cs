using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.AspNetCore.SignalR.Client;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;
using Timer = System.Threading.Timer;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel : INotifyPropertyChanged
{
    private SignalRClient? _signalRClient;
    private IpcClient? _ipcClient;
    private BgiProcessMonitor? _processMonitor;
    private CommandExecutor? _commandExecutor;
    private AssistConfig? _config;
    private AssistConfigManager? _configManager;
    private MemberConfigCacheManager? _cacheManager;
    /// <summary>远程配置组编辑会话状态机（契约见 Docs/远程配置组编辑-实施方案.md §5）。</summary>
    private RemoteConfigEditService? _remoteConfigEditService;
    /// <summary>上线锄地完成动作的远程读写通道；成员卡还会核对原房间、执行端实例及机器。</summary>
    private TaskPolicySyncService? _taskPolicySync;
    /// <summary>[远端任务回执 2026-11] 发起方挂起的回执等待会话：CommandId → 等待中的目标 UID 集合。
    /// 目标机回执到达按 CommandId+TargetUid 核销；15s 超时后剩余目标卡片显示"已发送（无回执）"。
    /// 仅 UI 线程读写（ExecuteLocalCommandAsync 由按钮命令触发、回执处理已 Marshal 到 Dispatcher）。</summary>
    private readonly Dictionary<string, PendingCommandResult> _pendingCommandResults = new();
    /// <summary>全局状态重置的代际栅栏：迟到旧 AllReady/reset 回调不得再次启动或取消新一轮。</summary>
    private int _resetFenceGeneration;
    private int _resetRoomRefreshRunning;
    /// <summary>远端 reset_state 执行回执：一次重置事务按 resetId+目标 UID 等待，超时只报告未确认。</summary>
    private readonly Dictionary<string, TaskCompletionSource<CommandResult>> _pendingResetAcks = new();
    private readonly object _resetAckGate = new();
    private readonly SemaphoreSlim _localResetGate = new(1, 1);

    /// <summary>[远端任务回执] 一次远端 start 下发的挂起等待会话。</summary>
    private sealed class PendingCommandResult
    {
        public required string Cmd { get; init; }
        public required string TaskName { get; init; }
        /// <summary>尚未收到回执的目标 UID（收到即移除；空 = 全部核销）。</summary>
        public required HashSet<string> RemainingUids { get; init; }
    }

    private string _roomCode = "";
    private bool _isConnected;
    private string _lastLoggedProgress = "";
    /// <summary>[JS进度探针] 上次留痕指纹（去重）：脚本在跑线路但 BGI 未产出进度文本时定位断点。</summary>
    private string? _lastJsProgressProbeKey;
    /// <summary>[监控采集探针] 上次留痕的执行端快照指纹（去重，仅在变化时打日志）。</summary>
    private string? _lastObserverProbeKey;
    private Timer? _statusTimer;
    private Timer? _retryTimer;
    private Timer? _onlineTimer;
    private Timer? _resumeTimeoutTimer;
    /// <summary>[冷却倒计时] 防抖拦截提示的 1s 节拍计时器（DispatcherTimer，与项目其他 VM 展示刷新同款）：
    /// 仅防抖冷却窗口内运行，窗口结束自动停表清空文本；null = 未点亮过/已停。</summary>
    private System.Windows.Threading.DispatcherTimer? _debounceCountdownTimer;
    /// <summary>[P1] 上线意图生命周期状态机（Idle/Armed/Executing）：收编原散落本类 12 处直接赋值点的
    /// _isOnlineReady/_onlineMode/_localOnlineGeneration/_genLock/_lastOnlineGeneration/
    /// _lastProcessedAllReadyGeneration/_lastReportedOnlineGen/_lastOnlineEventReportedAtUtc/
    /// _pendingOnlineReportGen/_onlineBaselineInitialized/_manuallyClearedOnline 与 generation 持久化的全部读写。
    /// 事故背景：异常路径漏改残留状态曾劫持后续行为（幻影上线循环、幻影开锄）。网络 IO 留在本类。</summary>
    private readonly OnlineIntentLifecycle _intentLifecycle;
    /// <summary>记录定时上线今天是否已触发过（按日期去重，设定新时间时重置）。
    /// [实机修复 2026-09-05] 持久化到 assistant-online-fired-date.txt：重启不再失忆（原实现重启即复位，
    /// 1:00 的定时 1:30 打开助手会被"补触发"上线——非用户意图）。</summary>
    private DateTime _lastScheduledFireDate = DateTime.MinValue;
    /// <summary>定时上线补触发宽限窗：到点后超过此时长才看到 = 当时人不在/没开机，跳过今日不再补上线。</summary>
    private static readonly TimeSpan ScheduledFireGrace = TimeSpan.FromMinutes(15);
    // [P1] 本地 generation（_localOnlineGeneration/_genLock）、边沿基线（_lastOnlineGeneration）、
    // AllReady 守卫（_lastProcessedAllReadyGeneration）、上报跟踪（_lastReportedOnlineGen/
    // _lastOnlineEventReportedAtUtc/_pendingOnlineReportGen/_onlineBaselineInitialized/
    // OnlineEdgeFreshnessWindow/OnlineReportDebounce）已全部收编进 OnlineIntentLifecycle。
    /// <summary>[P1b] 当前 AllReady 批次句柄（收编原 fire-and-forget 批次与共享 bool _isAllReadySequenceCancelled：
    /// 外部"用户手动停止"改为取消当前批次 CTS；新一轮 AllReady 到达先取消旧批次再启动）。</summary>
    private OnlineHoeingBatch? _activeBatch;
    /// <summary>[P1b] _activeBatch 读写锁（批次在后台线程完结，新一轮判定在 SignalR 回调线程）。</summary>
    private readonly object _batchGate = new();
    /// <summary>[P1b] _teardownDoneGeneration 读写锁。</summary>
    private readonly object _teardownGate = new();
    /// <summary>[P1b] 最近一次策略收尾实际执行时间（UTC）：10s 恢复定时器的无批次键直接路径据此去重——
    /// 批次末尾收尾与 autoHoeingRunning 边沿几乎同时命中时，30s 内的迟到边沿直接跳过；
    /// 超过 30s 判定为无关手动会话，正常执行。读写均须在 _teardownGate 下。</summary>
    private DateTime _lastTeardownUtc = DateTime.MinValue;
    // [P2 仲裁] 原 _isBgiRestarting 重入守卫已删除：崩溃重启收编进 BgiProcessMonitor 仲裁器，
    // SemaphoreSlim 串行化全部杀/启操作，守卫语义重复且 async 等待期间长占位会挡住合法重启。
    /// <summary>重入守卫：ReportStatusAsync 触发源众多（10s 定时器、连接恢复、ext 事件等约 20 处），
    /// 且单轮可能卡在 IPC 读上超过 10s；不设防会并发叠加 → 同一秒多条"ReportControlStatusAsync 调用失败"
    /// 日志风暴 + 每轮各持一条命名管道连接。状态是快照语义，跳过本轮由下一轮补齐即可。</summary>
    private int _reportStatusRunning;
    /// <summary>重入守卫：连点"刷新房间"/切模式并发跑多轮 RefreshAsync 会互相 Dispose 对方刚建好的
    /// 连接（_signalRClient 是共享字段），后到的刷新会把先到的成功成果拆掉。串行化即可。</summary>
    private int _refreshRunning;
    /// <summary>重入守卫：重试定时器回调里 ConnectAsync 的 StartAsync 对"假死服务器"（TCP 通、应用不应答）
    /// 可能挂到协商超时（~100s）才返回，周期 10s 不设防会叠加多条半开连接——服务器恢复时可能同时
    /// 成功多条，只有最后一条被 _signalRClient 收留，其余成幽灵连接占用服务端组。两个重试定时器
    /// （首次连接/刷新后重建）互不同时存活，共用此守卫。</summary>
    private int _retryRunning;
    /// <summary>[P1] 手动清除上线抑制标志已收编进 OnlineIntentLifecycle.ManuallyClearedOnline。</summary>
    private bool _wasAutoHoeingRunning;

    /// <summary>成员角色头像池（按加入顺序循环分配，file=资源名，ring=元素色描边）。</summary>
    private static readonly (string file, string ring)[] AvatarPool =
    {
        ("Ayaka", "#9FD1E8"), ("Kazuha", "#6FD8CE"), ("Ganyu", "#9FD1E8"), ("Yoimiya", "#E88A6F"),
        ("Shougun", "#C9A0E8"), ("Furina", "#8FC1E8"), ("Zhongli", "#D9A84E"), ("Nahida", "#A8D878"),
    };

    public ObservableCollection<MemberViewModel> Members { get; } = new();
    public ObservableCollection<string> CommandLogs { get; } = new();

    /// <summary>本机 BGI 进程是否在运行（嘟嘟可中间态提示用；进程监控未启动时视为未运行）。</summary>
    public bool IsBgiRunning => _processMonitor?.IsBgiRunning == true;

    private string _commandLogsText = "";
    public string CommandLogsText
    {
        get => _commandLogsText;
        set { _commandLogsText = value; OnPropertyChanged(); }
    }

    public string RoomCode
    {
        get => _roomCode;
        set
        {
            if (_roomCode != value) InvalidateCoordinatedControlContext();
            _roomCode = value;
            OnPropertyChanged();
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        set { _isConnected = value; OnPropertyChanged(); }
    }

    private string _onlineDebounceCountdownText = "";
    /// <summary>[冷却倒计时] 命令上线 60s 防抖拦截提示文本（如"重复触发冷却 42s"）：
    /// 空串 = 不显示（XAML 侧绑空串隐藏）。仅发生 Debounced 拦截后点亮，窗口结束自动清空。</summary>
    public string OnlineDebounceCountdownText
    {
        get => _onlineDebounceCountdownText;
        set { if (_onlineDebounceCountdownText == value) return; _onlineDebounceCountdownText = value; OnPropertyChanged(); }
    }

    private bool _isIpcSessionUntrusted;
    /// <summary>
    /// IPC 管道是否不可信：命名管道指向了其他 Windows 会话的 BGI 实例，或无法确认对端会话归属。
    /// 为 true 时状态轮询忽略管道返回的 task.status、控制指令被阻断，标题栏显示"跨会话"警告徽章。
    /// </summary>
    public bool IsIpcSessionUntrusted
    {
        get => _isIpcSessionUntrusted;
        private set { if (_isIpcSessionUntrusted == value) return; _isIpcSessionUntrusted = value; OnPropertyChanged(); }
    }

    /// <summary>
    /// 根据本轮 IPC 握手结果更新 <see cref="IsIpcSessionUntrusted"/>，并做边沿检测：
    /// 仅在可信状态发生变化时打日志，避免 10 秒轮询刷屏。
    /// </summary>
    private void UpdateIpcSessionTrust(IpcClient ipcClient)
    {
        var untrusted = !ipcClient.IsSessionTrusted;
        if (untrusted == IsIpcSessionUntrusted) return;
        IsIpcSessionUntrusted = untrusted;

        if (untrusted)
        {
            var localSid = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            AddLog(ipcClient.SessionCheck == IpcSessionCheck.CrossSession
                ? $"[IPC] 警告：命名管道指向了其他 Windows 会话的 BGI 实例（对端 Session={ipcClient.RemoteSessionId?.ToString() ?? "?"} PID={ipcClient.RemoteProcessId?.ToString() ?? "?"}，本会话 Session={localSid}），其任务状态已忽略、控制指令已阻断。请检查是否存在多会话多开"
                : "[IPC] 警告：无法确认管道对端 BGI 所属会话（Ping 握手未通过），按不可信处理：任务状态已忽略、控制指令已阻断");
        }
        else
        {
            AddLog("[IPC] 管道对端已确认为本会话的 BGI 实例，任务状态恢复采信");
        }
    }

    private AppPage _currentPage;
    /// <summary>当前内容区页面（三态导航：Home=成员列表主页 / Settings=设置页 / Dodoco=嘟嘟可日志监控）。</summary>
    public AppPage CurrentPage
    {
        get => _currentPage;
        set
        {
            if (_currentPage == value) return;
            _currentPage = value;
            UpdateHoeingPagePerfView();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsShowingSettings));
        }
    }

    /// <summary>是否正在显示设置页面（兼容旧二态写法；读=CurrentPage==Settings，写=true→Settings / false→Home）</summary>
    public bool IsShowingSettings
    {
        get => _currentPage == AppPage.Settings;
        set => CurrentPage = value ? AppPage.Settings : AppPage.Home;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>刷新（重新加载页面）完成后触发，供 MainWindow 重建标签区 / 刷新成员卡片 UI。</summary>
    public event Action? RefreshCompleted;

    /// <summary>
    /// 成员在线状态在 OnPlayersUpdated 原地更新（不触发 CollectionChanged）后触发一次，
    /// 供 DodocoViewModel 重新评估日志订阅（成员离线退订 / 上线重订）。始终在 UI 线程触发。
    /// </summary>
    public event Action? MemberOnlineChanged;

    public RelayCommand StopCommand => new(OnStop);
    public RelayCommand StartBgiCommand => new(OnStartBgi);
    public RelayCommand StartGroupCommand => new(OnStartGroup, CanStartCardTask);
    public RelayCommand StartOneClickCommand => new(OnStartOneClick, CanStartCardTask);
    public RelayCommand ExecuteHotkeyCommand => new(OnExecuteHotkey);
    public RelayCommand CloseGameCommand => new(OnCloseGame);
    public RelayCommand ExitCommand => new(_ => OnExit());
    public RelayCommand RefreshCommand => new(_ => _ = RefreshAsync());
    public RelayCommand ShowOnlineHistoryCommand => new(OnShowOnlineHistory);
    public RelayCommand ScheduledOnlineCommand => new(OnScheduledOnline);
    public RelayCommand ClearOnlineCommand => new(OnClearOnline);
    public RelayCommand ResetStateCommand => new(OnResetState);
    public RelayCommand ClearOnlineHistoryCommand => new(OnClearOnlineHistory);
    public RelayCommand BindHoeingGroupCommand => new(OnBindHoeingGroup);
    /// <summary>远程编辑成员配置组（成员卡片昵称右侧 ⚙ 按钮）。</summary>
    public RelayCommand RemoteConfigEditCommand => new(OnRemoteConfigEdit);
    /// <summary>打开当前登录房间的 BGI 更新窗口。</summary>
    public RelayCommand OpenUpdateBgiCommand => new(OnOpenUpdateBgi);
    public RelayCommand ClearLogCommand => new(_ => ClearLog());

    /// <summary>切换执行/监控模式（点击连接徽章触发）</summary>
    public RelayCommand SwitchModeCommand => new(_ => _ = SwitchModeAsync());

    /// <summary>总开关：手动切换单机/在线（离线优先原则：服务器是可选增强；弹窗确认；选择持久化，重启保持）。</summary>
    public RelayCommand ToggleStandaloneModeCommand => new(_ => _ = ToggleStandaloneModeAsync());

    // ===== 一键快捷命令（给所有在线成员下发执行绑定配置组/一条龙）=====
    public RelayCommand QuickLegendCommand => new(_ => _ = ExecuteQuickCommandAsync("一键传奇"));
    public RelayCommand QuickShieldCommand => new(_ => _ = ExecuteQuickCommandAsync("一键次数盾"));
    public RelayCommand QuickEliteCommand => new(_ => _ = ExecuteQuickCommandAsync("一键精英"));
    public RelayCommand QuickMultiCommand => new(_ => _ = ExecuteQuickCommandAsync("一键小怪"));
    public RelayCommand QuickCustomCommand => new(_ => _ = ExecuteQuickCommandAsync("一键自定义"));
    /// <summary>一键锄地：向所有选中成员下发执行绑定的联机锄地配置组（按顺序执行）。</summary>
    public bool IsChuanSanRoom => !IsStandaloneMode && _config?.ActiveRoomProfile?.RoomType == Mistletoe.Shared.ControlRoomType.ChuanSan;
    private const string ChuanSanNotReady = "传三请使用一键传三，不使用普通锄地上线和快捷配置组。";
    public RelayCommand QuickHoeingCommand => new(_ => _ = ExecuteQuickHoeingAsync());

    /// <summary>打开设置页面（切换右侧内容区为设置页）。</summary>
    public RelayCommand OpenSettingsCommand => new(_ => ToggleSettings());

    /// <summary>打开嘟嘟可页面（日志与监控系统，切换右侧内容区为 DodocoPage）。</summary>
    public RelayCommand ShowDodocoCommand => new(_ => CurrentPage = AppPage.Dodoco);

    /// <summary>打开槲寄生页面（调度器，切换右侧内容区为 MistletoePage）。</summary>
    public RelayCommand ShowMistletoeCommand => new(_ => CurrentPage = AppPage.Mistletoe);

    /// <summary>
    /// InitializeAsync 全部完成后触发（SignalR 首连已发起）。供槲寄生启动中心做"助手启动后自动执行流程"的挂点。
    /// </summary>
    public event Action? Initialized;

    /// <summary>打开房间设置弹窗（复用 SettingsWindow）。</summary>
    public RelayCommand OpenRoomSettingsCommand => new(_ => OpenRoomSettings());

    /// <summary>关闭设置页面（返回成员列表主页）。</summary>
    public RelayCommand CloseSettingsCommand => new(_ => IsShowingSettings = false);

    /// <summary>一键导出全部助手设置（设置页·配置迁移卡片）。</summary>
    public RelayCommand ExportAllSettingsCommand => new(_ => ExportAllSettings());

    /// <summary>一键导入全部助手设置（设置页·配置迁移卡片）。</summary>
    public RelayCommand ImportAllSettingsCommand => new(_ => ImportAllSettings());

    /// <summary>[P1] 显式构造函数：创建上线意图状态机（构造内恢复持久化的本地 generation）。
    /// 不能用字段内联初始化——C# 字段初始化器不能引用实例方法 AddLog（CS0236）。</summary>
    public MainViewModel()
    {
        _intentLifecycle = new OnlineIntentLifecycle(AddLog);
        Members.CollectionChanged += (_, _) => RebuildDisplayedMembers();
    }

    public async Task InitializeAsync()
    {
        _configManager = new AssistConfigManager();
        _config = _configManager.Load();
        // 助手所有房间连接读取 BGI「联机服务器设置」里的统一房间服务器地址（按当前 BGI 路径查找 User\config.json）
        MultiplayerHoeingAssistant.Services.UnifiedRoomServer.BgiPathProvider = () => _config?.BgiPath;
        _cacheManager = new MemberConfigCacheManager();

        // 配置加载完成后刷新设置页绑定（否则 UI 初次绑定时 _config 为 null，控件显示未选/未读状态）
        RefreshSetupBindings();

        // 免责声明：首次启动弹窗，用户必须勾选同意才能继续
        if (!_config.DisclaimerAccepted)
        {
            var accepted = DisclaimerWindow.ShowDisclaimer();
            if (accepted)
            {
                _config.DisclaimerAccepted = true;
                _configManager.Save(_config);
            }
            else
            {
                Application.Current.Shutdown();
                return;
            }
        }

        // 设置弹窗：联机模式下配置不完整（缺密码 / 缺 TeamUids / 缺 PlayerName / 缺 PlayerUid），弹出一次性设置弹窗。
        // [离线优先] 单机模式（手动单机或服务器地址留空）下联机字段留空合法，不弹窗、不阻断启动
        if (!IsStandaloneMode
            && (string.IsNullOrEmpty(_config.PlayerName)
            || string.IsNullOrEmpty(_config.PlayerUid)))
        {
            var newConfig = SettingsWindow.ShowSettingsDialog(_config, validate: ValidateSettingsConnectionChange);
            if (newConfig == null)
            {
                MessageBox.Show("设置已取消，请重新启动助手完成配置。");
                Application.Current.Shutdown();
                return;
            }
            InvalidateChangedControlSettings(newConfig);
            _config = newConfig;
            _configManager.Save(_config);
            NotifyModeBindings(); // 首启设置弹窗可能改了遥控器模式，同步刷新模式显隐绑定
        }

        // 生成房间码
        RoomCode = _config.EffectiveRoomCode;

        // S3：generation 持久化恢复已收编进 OnlineIntentLifecycle 构造函数（语义不变：重启不复位）。

        // [实机修复 2026-09-05] 定时上线"已触发日期"持久化恢复：重启不失忆，
        // 到点已过且超出宽限窗的场景（如设 1:00、1:30 才打开助手）不再被补触发上线。
        _lastScheduledFireDate = _config.ScheduledOnlineLastFireDate?.Date ?? DateTime.MinValue;
        LoadAssistantRoomSwitchRecord();
        LoadRoomOrchestrationExecution();
        NotifyRoomProfiles();
        if (_configManager.RoomProfileMigrationWarning is { Length: > 0 } warning) AddLog(warning);

        // 普通启动保留旧定时上线行为；正式包的手动入口只读取旧值，不在启动时武装。
        if (App.LaunchIntent.AllowsAutomaticStartup)
        {
            if (!string.IsNullOrEmpty(_config.ScheduledOnlineTime))
                _intentLifecycle.NoteScheduledOnlineConfigured();
        }
        else
        {
            AddLog("[槲寄生] 本次手动打开已有计划，未自动运行启动流程或武装定时上线；可按开始或恢复继续。");
        }

        // 生成实例标识（UUID），用于服务端区分同 UID 的多个连接实例
        if (string.IsNullOrEmpty(_config.ClientInstanceId))
        {
            _config.ClientInstanceId = Guid.NewGuid().ToString("N");
            _configManager?.Save(_config);
        }

        // 在 BGI 事件和首帧快照到达前恢复本房间的重置基线。
        if (_config.ActiveRoomProfile?.IsPurchaseRoom == true) GetPurchaseState(create: true);
        InitializeTaskCenterCompatibility();
        // Ordinary online replay stores only the original edge until pot/batch admission.
        // Restore its raw baseline before any status snapshot or online scheduler callback.
        LoadOrdinaryOnlineRecord();
        if (App.LaunchIntent.AllowsAutomaticStartup) StartOnlineScheduler();

        // 根据配置应用模式运行时（启动/跳过 BGI 进程监控）。与 SwitchModeAsync 共享同一逻辑。
        ApplyModeRuntime(_config.ObserverMode);
        StartBgiUpdateCoordinationWatcher();
        StartLocalConfigChannel();
        StartRoomPickerPipe();
        StartLocalCenterChannel();

        // [离线优先] 本地状态采集循环先于服务器连接启动：采集是本机 IPC 事实源，不依赖 SignalR
        EnsureStatusTimerStarted();

        // 自愿开启的单次更新检查，不等待网络结果再连接房间。
        _ = CheckForBgiUpdateOnStartupAsync();

        // 连接 SignalR（单机模式下由 ConnectSignalRAsync 入口门控直接跳过）
        await PrepareManagedHolderAsync();
        await ConnectSignalRAsync();
        StartManagedHolderLoop();
        StartPotRoomLoop();
        SyncRoomViewSessions();
        RebuildDisplayedMembers();

        // 槲寄生启动中心挂点：初始化全部完成后广播（自动执行启动流程监听此事件）
        Initialized?.Invoke();
    }

    /// <summary>[P1] onlineGeneration 边沿入口（事件帧/快照/v2 轮询共用）：状态判定全部收口到
    /// OnlineIntentLifecycle.ApplyEdge（BGI 重启归零下行对齐、双来源对齐写盘、2 分钟新鲜度窗、60s 防抖）；
    /// 意图被接受（Accepted）时由本类完成 SignalR 上报（网络 IO 不进状态机）。</summary>
    private void ApplyOnlineGenerationEdge(int gen, DateTime? triggeredAtUtc = null, string? workflowRunId = null,
        string? jobId = null, string? submissionKey = null, long? stopVersion = null, BgiEpoch? epoch = null,
        long? monotonicTimestamp = null)
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null) return;
        if (IsChuanSanRoom) return;
        var committed = Volatile.Read(ref _roomSwitchCommittedAtUtc);
        if (committed != 0 && (!triggeredAtUtc.HasValue || triggeredAtUtc.Value.ToUniversalTime().Ticks <= committed)) return;
        if (SuppressPersistedRoomOrchestrationSignal(gen, triggeredAtUtc, epoch)) return;
        if (HandleRoomOrchestrationOnlineSignal(gen, triggeredAtUtc, workflowRunId, jobId, submissionKey, stopVersion, epoch, monotonicTimestamp)) return;
        if (workflowRunId is not null && !TaskCenterHost.VerifyFlowRoomDependency(workflowRunId))
        {
            AddLog("BGI 上线未提交：原任务中心流程的房间连接未确认");
            return;
        }
        var purchase = IsArtifactsPurchaseRoom || CurrentPurchaseGroup != null || _config?.ActiveRoomProfile?.RoomType == Mistletoe.Shared.ControlRoomType.Purchase;
        var ordinary = purchase ? null : CaptureOrdinaryOnlineOrigin(local: false, triggeredAtUtc, monotonicTimestamp, epoch, stopVersion, workflowRunId);
        if (ordinary != null && (Volatile.Read(ref _ordinaryStopInProgress) != 0 || _localResetGate.CurrentCount == 0)) return;
        var purchaseState = purchase ? GetPurchaseState(true) : null;
        var edgeResult = _intentLifecycle.ApplyEdge(gen, triggeredAtUtc, out var genToReport, null, null, monotonicTimestamp,
            purchase: purchase, ordinary: ordinary);
        if (purchaseState != null && gen is > 0 and < int.MaxValue && gen > purchaseState.LastRawGeneration)
        {
            purchaseState.LastRawGeneration = gen;
            if (edgeResult == OnlineEdgeResult.Accepted)
            {
                purchaseState.RegistrationPending = true;
                purchaseState.ClearManualWork();
            }
            else SavePurchaseState(purchaseState);
        }
        if (edgeResult == OnlineEdgeResult.Accepted)
        {
            CancelRoomOrchestrationPending("本机产生新的普通命令上线", revokeOnline: false);
            _workflowOnlineOrigin = workflowRunId is null ? null : new(genToReport, workflowRunId, CurrentControlContext());
            _ = ReportOnlineEventTrackedAsync(genToReport);
        }
        else if (edgeResult == OnlineEdgeResult.Debounced)
        {
            // [冷却倒计时] 防抖拦截只记日志时用户完全无感知（反复触发看不到冷却），点亮 UI 倒计时
            LightUpOnlineDebounceCountdown();
        }
    }

    /// <summary>[冷却倒计时] 防抖拦截后点亮（或重置）倒计时：冷却基准是状态机的 _lastOnlineEventReportedAtUtc，
    /// 口径为"只在发生拦截后显示"（窗口内无拦截不打扰）。调用方可能在后台线程（状态轮询/ext 事件），
    /// DispatcherTimer 必须在 UI 线程操作，故走 BeginInvoke。</summary>
    private void LightUpOnlineDebounceCountdown()
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            _debounceCountdownTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _debounceCountdownTimer.Tick -= OnDebounceCountdownTick;
            _debounceCountdownTimer.Tick += OnDebounceCountdownTick;
            RefreshOnlineDebounceCountdown();
            _debounceCountdownTimer.Start();
        });
    }

    private void OnDebounceCountdownTick(object? sender, EventArgs e) => RefreshOnlineDebounceCountdown();

    /// <summary>[冷却倒计时] 刷新剩余秒数（UI 线程）：窗口内显示"重复触发冷却 Ns"（向上取整），
    /// 窗口结束自动清空文本并停表。</summary>
    private void RefreshOnlineDebounceCountdown()
    {
        var remaining = _intentLifecycle.GetDebounceRemaining();
        if (remaining <= TimeSpan.Zero)
        {
            OnlineDebounceCountdownText = "";
            _debounceCountdownTimer?.Stop();
        }
        else
        {
            OnlineDebounceCountdownText = $"重复触发冷却 {(int)Math.Ceiling(remaining.TotalSeconds)}s";
        }
    }

    /// <summary>[冷却倒计时] 停掉倒计时并清空文本（Shutdown/切遥控器模式时调用，防泄漏与残留显示）。
    /// DispatcherTimer 只能在其 Dispatcher 线程操作，调用方可能不在 UI 线程，做 CheckAccess 守卫。</summary>
    private void StopOnlineDebounceCountdown()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            _debounceCountdownTimer?.Stop();
            OnlineDebounceCountdownText = "";
        }
        else
        {
            dispatcher.BeginInvoke(() =>
            {
                _debounceCountdownTimer?.Stop();
                OnlineDebounceCountdownText = "";
            });
        }
    }

    /// <summary>[B157] 上报上线事件并跟踪结果：送达则记入状态机送达台账（防抖与重连补报基准）；
    /// 未送达（无客户端/未连接/调用失败）则挂起待补报，由 10s 轮询与重连钩子自动补报。
    /// 替代旧的 fire-and-forget 静默丢弃（那是"偶发执行了不上线"的直接根因）。</summary>
    private async Task<bool> ReportOnlineEventTrackedAsync(int gen, string? expectedOrchestrationIntentId = null,
        Func<bool>? resetStillCurrent = null)
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null || resetStillCurrent?.Invoke() == false || !_intentLifecycle.IsCurrentIntent(gen)) return false;
        if (expectedOrchestrationIntentId is null && _intentLifecycle.ReadOrdinaryPending(gen) is { } pending)
            return await ReportOrdinaryOnlineAsync(pending, resetStillCurrent);
        var orchestration = GetRoomOrchestrationOnlineOrigin(gen);
        if (orchestration?.IntentId != expectedOrchestrationIntentId) return false;
        var client = _signalRClient;
        if (client == null)
        {
            _intentLifecycle.NoteReportPending(gen);
            return false;
        }
        var roomIdentity = client.ControlContext;
        var potStopVersion = Volatile.Read(ref _potStopVersion);
        if (orchestration is not null && !await VerifyRoomOrchestrationOnlineReportAsync(gen, orchestration.IntentId)) return false;
        if (!ReferenceEquals(client, _signalRClient) || client.ControlContext != roomIdentity || RoomSwitchBlocksRoomOperations
            || !_intentLifecycle.IsCurrentIntent(gen)) return false;
        var ok = await client.ReportOnlineEventAsync(gen, true, () => _intentLifecycle.IsCurrentIntent(gen)
            && ReferenceEquals(client, _signalRClient) && client.ControlContext == roomIdentity
            && !RoomSwitchBlocksRoomOperations && resetStillCurrent?.Invoke() != false,
            intentTimestamp: IsPotRoom ? _intentLifecycle.ReadArmedIntentTimestamp(gen) : null);
        if (!ReferenceEquals(client, _signalRClient) || client.ControlContext != roomIdentity || RoomSwitchBlocksRoomOperations) return false;
        if (resetStillCurrent?.Invoke() == false || !_intentLifecycle.IsCurrentIntent(gen))
        {
            // 正常团购个人结清或罐子消费不是人工撤回，迟到回执不能取消已经受理的工作。
            var completedPurchase = _purchaseState is { Revoked: false, OnlineGeneration: 0, CompletedBatchId: not null } finished
                && finished.Identity == PurchaseIdentity() && finished.LastGeneration == gen;
            var consumed = (completedPurchase || IsPotRoom && potStopVersion == Volatile.Read(ref _potStopVersion))
                && resetStillCurrent?.Invoke() != false;
            if (ok && !consumed) await client.ReportOnlineEventAsync(gen, false);
            return ok && consumed;
        }
        if (orchestration is not null && !await VerifyRoomOrchestrationOnlineReportAsync(gen, orchestration.IntentId))
        {
            if (ok) await RetractRoomOrchestrationOnlineReportAsync(gen, client, orchestration.IntentId);
            return false;
        }
        if (ok)
        {
            _intentLifecycle.NoteReportDelivered(gen);
            if (orchestration is not null) NoteRoomOrchestrationOnlineReported(gen, orchestration.IntentId);
        }
        else
        {
            _intentLifecycle.NoteReportPending(gen);
            AddLog($"[联机上线] 未取得服务端的登记确认，已保留这次请求，等待连接恢复或下次轮询时补报（登记号={gen}）");
        }
        return ok;
    }

    /// <summary>[B157] 上线意图补报：断线时服务端已清零本成员上线事件（RemoveFromControlRoom），
    /// 只重发状态不补报事件会让本成员从就绪集合静默消失（UI 显示已上线但服务端不算就绪）。
    /// 服务端按 generation 边沿去重（gen ≤ 槽位且未消费时忽略），重复补报安全。
    /// 调用点：连接恢复钩子、10s 状态轮询（仅挂起待补报时）。</summary>
    private async Task ReReportOnlineIntentIfNeededAsync()
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null || _signalRClient is not { IsConnected: true } client) return;
        // Ordinary records reconcile against the current server and BGI fence
        // after the status cycle; never fall through to the untracked legacy resend.
        if (_intentLifecycle.ReadOrdinaryPending() is not null) return;
        if (!_intentLifecycle.TryGetReReportGen(out var gen)) return;
        var orchestration = GetRoomOrchestrationOnlineOrigin(gen);
        if (orchestration is not null && !await VerifyRoomOrchestrationOnlineReportAsync(gen, orchestration.IntentId)) return;
        if (orchestration is null && _workflowOnlineOrigin is { } origin && origin.Generation == gen)
        {
            if (origin.ControlContext != CurrentControlContext())
            {
                RevokeFlowOnline("原流程房间已变化");
                return;
            }
            var dependency = TaskCenterHost.ReadFlowRoomDependency(origin.RunId);
            if (dependency != true)
            {
                // 未确认可能只是原计划记录或连接暂不可读，保留同一上线请求，直到依赖恢复或明确撤销。
                if (dependency == false) RevokeFlowOnline("原流程已停止或失效");
                else _intentLifecycle.NoteReportPending(gen);
                return;
            }
        }
        if (!ReferenceEquals(client, _signalRClient) || RoomSwitchBlocksRoomOperations || !_intentLifecycle.IsCurrentIntent(gen)) return;
        if (await ReportOnlineEventTrackedAsync(gen, orchestration?.IntentId))
            AddLog($"已向服务端补报上线意图（generation={gen}）");

        void RevokeFlowOnline(string reason)
        {
            lock (_purchaseOnlineGate)
            {
                if (!_intentLifecycle.RevokeArmedIntent(gen, reason)) return;
                if (_purchaseState is { Revoked: false } state && state.Identity == PurchaseIdentity()
                    && state.OnlineGeneration == gen && state.LastGeneration == gen)
                    RevokePurchaseState(state);
            }
        }
    }

    /// <summary>config.list 解析结果（v2 轮询与 ext 长连接两条路径共用，字段语义逐条对齐）。</summary>
    private sealed record ConfigListPollResult(
        List<string> ConfigGroups,
        List<string> OneClickConfigs,
        Dictionary<string, List<string>> ConfigGroupTasks,
        Dictionary<string, List<string>> OneClickTasks,
        Dictionary<string, List<object>> ConfigGroupTasksWithStatus,
        Dictionary<string, List<object>> OneClickTasksWithStatus,
        List<object> Hotkeys);

    private static ConfigListPollResult ParseConfigListData(JsonElement data)
    {
        var configGroups = new List<string>();
        var oneClickConfigs = new List<string>();
        var configGroupTasks = new Dictionary<string, List<string>>();
        var oneClickTasks = new Dictionary<string, List<string>>();
        var configGroupTasksWithStatus = new Dictionary<string, List<object>>();
        var oneClickTasksWithStatus = new Dictionary<string, List<object>>();
        var hotkeys = new List<object>();

        if (data.TryGetProperty("configGroups", out var groups))
            configGroups = JsonSerializer.Deserialize<List<string>>(groups.GetRawText()) ?? [];
        if (data.TryGetProperty("oneClickConfigs", out var oneClick))
            oneClickConfigs = JsonSerializer.Deserialize<List<string>>(oneClick.GetRawText()) ?? [];
        if (data.TryGetProperty("configGroupTasks", out var gTasks) && gTasks.ValueKind == JsonValueKind.Object)
            configGroupTasks = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(gTasks.GetRawText()) ?? [];
        if (data.TryGetProperty("oneClickTasks", out var oTasks) && oTasks.ValueKind == JsonValueKind.Object)
            oneClickTasks = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(oTasks.GetRawText()) ?? [];
        if (data.TryGetProperty("configGroupTasksWithStatus", out var gTasksWs) && gTasksWs.ValueKind == JsonValueKind.Object)
            configGroupTasksWithStatus = JsonSerializer.Deserialize<Dictionary<string, List<object>>>(gTasksWs.GetRawText()) ?? [];
        if (data.TryGetProperty("oneClickTasksWithStatus", out var oTasksWs) && oTasksWs.ValueKind == JsonValueKind.Object)
            oneClickTasksWithStatus = JsonSerializer.Deserialize<Dictionary<string, List<object>>>(oTasksWs.GetRawText()) ?? [];
        if (data.TryGetProperty("hotkeys", out var hks) && hks.ValueKind == JsonValueKind.Array)
            hotkeys = JsonSerializer.Deserialize<List<object>>(hks.GetRawText()) ?? [];

        return new ConfigListPollResult(
            configGroups, oneClickConfigs, configGroupTasks, oneClickTasks,
            configGroupTasksWithStatus, oneClickTasksWithStatus, hotkeys);
    }

    /// <summary>task.status 解析结果（v2 轮询与 ext 事件驱动快照共用，字段语义逐条对齐）。</summary>
    internal sealed record TaskStatusPollResult(
        bool BgiRunning,
        bool TaskPaused,
        bool TaskStatusAvailable,
        string? TaskStatusBgiEpoch,
        long? StateRevision,
        string? CurrentTaskName,
        string? CurrentTaskGroupName,
        string? CurrentRouteDisplay,
        string? CurrentScriptRouteName,
        bool AutoHoeingRunning,
        string? AutoHoeingProgress,
        string? ScriptTaskProgress,
        bool WasCancelled,
        int RoomPlayerCount = 0,
        string? FriendshipProgress = null,
        bool ExecutionIdentityAvailable = false,
        Guid? ExecutionInstanceId = null,
        long? ExecutionStateRevision = null,
        Guid? ExecutionRunId = null,
        Guid? ExecutionJobId = null,
        string? ExecutionKind = null,
        string? ExecutionSource = null,
        string? ExecutionName = null,
        bool? ExecutionStopRequested = null);

    internal static TaskStatusPollResult ParseTaskStatusData(JsonElement sdata)
    {
        var bgiRunning = false;
        var taskPaused = false;
        var hasValidRunning = false;
        var taskStatusAvailable = false;
        string? taskStatusBgiEpoch = null;
        long? stateRevision = null;
        string? currentTaskName = null;
        string? currentTaskGroupName = null;
        string? currentRouteDisplay = null;
        string? currentScriptRouteName = null;
        var executionIdentityAvailable = false;
        Guid? executionInstanceId = null;
        long? executionStateRevision = null;
        Guid? executionRunId = null;
        Guid? executionJobId = null;
        string? executionKind = null;
        string? executionSource = null;
        string? executionName = null;
        bool? executionStopRequested = null;
        var autoHoeingRunning = false;
        string? autoHoeingProgress = null;
        string? scriptTaskProgress = null;
        string? friendshipProgress = null;
        var wasCancelled = false;

        if (sdata.TryGetProperty("running", out var running)
            && running.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            bgiRunning = running.GetBoolean();
            hasValidRunning = true;
        }
        if (sdata.TryGetProperty("bgiEpoch", out var epoch)
            && epoch.ValueKind == JsonValueKind.Object
            && epoch.TryGetProperty("processId", out var processId)
            && processId.ValueKind == JsonValueKind.Number
            && processId.TryGetInt32(out var pid)
            && pid > 0
            && epoch.TryGetProperty("startTicksUtc", out var startTicks)
            && startTicks.ValueKind == JsonValueKind.Number
            && startTicks.TryGetInt64(out var ticks)
            && ticks > 0)
        {
            taskStatusBgiEpoch = $"{pid}:{ticks}";
        }
        if (sdata.TryGetProperty("stateRevision", out var revision)
            && revision.ValueKind == JsonValueKind.Number
            && revision.TryGetInt64(out var parsedRevision)
            && parsedRevision >= 0)
            stateRevision = parsedRevision;
        taskStatusAvailable = hasValidRunning && taskStatusBgiEpoch is not null;
        if (taskStatusAvailable && bgiRunning
            && TryReadBoolean(sdata, "taskPaused", out var parsedPause))
            taskPaused = parsedPause;
        if (taskStatusAvailable && bgiRunning
            && sdata.TryGetProperty("executionIdentityAvailable", out var identityAvailable)
            && identityAvailable.ValueKind == JsonValueKind.True
            && TryReadGuidN(sdata, "executionInstanceId", out var parsedInstanceId)
            && TryReadPositiveLong(sdata, "executionStateRevision", out var parsedExecutionRevision)
            && TryReadGuidN(sdata, "executionRunId", out var parsedRunId)
            && TryReadNullableGuidN(sdata, "executionJobId", out var parsedJobId)
            && TryReadNonEmptyString(sdata, "executionKind", out var parsedKind)
            && TryReadNonEmptyString(sdata, "executionSource", out var parsedSource)
            && TryReadNonEmptyString(sdata, "executionName", out var parsedName)
            && TryReadBoolean(sdata, "executionStopRequested", out var parsedStopRequested))
        {
            executionIdentityAvailable = true;
            executionInstanceId = parsedInstanceId;
            executionStateRevision = parsedExecutionRevision;
            executionRunId = parsedRunId;
            executionJobId = parsedJobId;
            executionKind = parsedKind;
            executionSource = parsedSource;
            executionName = parsedName;
            executionStopRequested = parsedStopRequested;
        }
        // 任务停止后（bgiRunning=false），taskName 可能仍有残留值，必须忽略避免状态停留
        if (bgiRunning && sdata.TryGetProperty("taskName", out var tn) && tn.ValueKind == JsonValueKind.String)
            currentTaskName = tn.GetString();
        // 最近一次任务是否被用户手动取消（BGI 置位后保留到下个任务启动；桌宠"嫌弃"表情与
        // 配置组取消检测共用，旧 BGI 无此字段时保持 false）
        if (sdata.TryGetProperty("wasCancelled", out var wc) && wc.ValueKind == JsonValueKind.True)
            wasCancelled = true;
        if (sdata.TryGetProperty("autoHoeingRunning", out var hoeing))
            autoHoeingRunning = hoeing.GetBoolean();
        // 进度文本不再要求 autoHoeingRunning：JS 脚本任务（如锄地一条龙）经 dispatcher.SetTaskProgress
        // 上报的进度也走 autoHoeingProgress 字段（BGI 侧仅在锄地或脚本任务实际运行时才产出，无残留风险）
        if (sdata.TryGetProperty("autoHoeingProgress", out var progress)
            && progress.ValueKind == JsonValueKind.String)
            autoHoeingProgress = progress.GetString();
        if (bgiRunning && sdata.TryGetProperty("scriptTaskProgress", out var scriptProgress)
            && scriptProgress.ValueKind == JsonValueKind.String)
            scriptTaskProgress = scriptProgress.GetString();
        // 兼容旧 BGI：脚本进度此前复用 autoHoeingProgress；原生锄地运行时不得误判为脚本进度。
        if (scriptTaskProgress == null && bgiRunning && !autoHoeingRunning)
            scriptTaskProgress = autoHoeingProgress;
        // 好感任务进度文本（BGI FriendshipProgress 合成；旧 BGI 无此字段 → null，桌宠回退本地计时+日志轮次）
        if (bgiRunning && sdata.TryGetProperty("friendshipProgress", out var fpp)
            && fpp.ValueKind == JsonValueKind.String)
            friendshipProgress = fpp.GetString();
        // 读取配置组名与线路展示文本（新增字段，旧 BGI 无此字段时保持 null）
        if (bgiRunning && sdata.TryGetProperty("groupName", out var gn) && gn.ValueKind == JsonValueKind.String)
            currentTaskGroupName = gn.GetString();
        if (bgiRunning && sdata.TryGetProperty("currentRouteDisplay", out var rd) && rd.ValueKind == JsonValueKind.String)
            currentRouteDisplay = rd.GetString();
        // 配置组内脚本任务（JS/地图追踪）当前线路名（旧 BGI 无此字段 → null，显示退回"配置组 · 任务名"）
        if (bgiRunning && sdata.TryGetProperty("currentScriptRouteName", out var srn) && srn.ValueKind == JsonValueKind.String)
            currentScriptRouteName = srn.GetString();
        // SignalR 房间当前人数（旧 BGI 无此字段 → 0，chip 优雅降级回上线人数显示）
        var roomPlayerCount = 0;
        if (sdata.TryGetProperty("roomPlayerCount", out var rpc) && rpc.ValueKind == JsonValueKind.Number)
            roomPlayerCount = rpc.GetInt32();

        return new TaskStatusPollResult(
            bgiRunning, taskPaused, taskStatusAvailable, taskStatusBgiEpoch, stateRevision, currentTaskName, currentTaskGroupName,
            currentRouteDisplay, currentScriptRouteName, autoHoeingRunning, autoHoeingProgress, scriptTaskProgress, wasCancelled,
            roomPlayerCount, friendshipProgress, executionIdentityAvailable, executionInstanceId, executionStateRevision,
            executionRunId, executionJobId, executionKind, executionSource, executionName, executionStopRequested);
    }

    private static bool TryReadGuidN(JsonElement data, string propertyName, out Guid value)
    {
        value = Guid.Empty;
        return data.TryGetProperty(propertyName, out var element)
               && element.ValueKind == JsonValueKind.String
               && Guid.TryParseExact(element.GetString(), "N", out value)
               && value != Guid.Empty;
    }

    private static bool TryReadNullableGuidN(JsonElement data, string propertyName, out Guid? value)
    {
        value = null;
        if (!data.TryGetProperty(propertyName, out var element) || element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(element.GetString(), "N", out var parsed)
            || parsed == Guid.Empty)
            return false;
        value = parsed;
        return true;
    }

    private static bool TryReadPositiveLong(JsonElement data, string propertyName, out long value)
    {
        value = 0;
        return data.TryGetProperty(propertyName, out var element)
               && element.ValueKind == JsonValueKind.Number
               && element.TryGetInt64(out value)
               && value > 0;
    }

    private static bool TryReadNonEmptyString(JsonElement data, string propertyName, out string? value)
    {
        value = null;
        if (!data.TryGetProperty(propertyName, out var element)
            || element.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(element.GetString()))
            return false;
        value = element.GetString();
        return true;
    }

    private static bool TryReadBoolean(JsonElement data, string propertyName, out bool value)
    {
        value = false;
        if (!data.TryGetProperty(propertyName, out var element)
            || element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        value = element.GetBoolean();
        return true;
    }

    private static TaskExecutionIdentitySnapshot? ToCurrentExecution(
        TaskStatusPollResult status, bool statusAvailable)
    {
        if (!statusAvailable || !status.ExecutionIdentityAvailable
            || status.ExecutionInstanceId is not { } instanceId
            || status.ExecutionStateRevision is not { } revision
            || status.ExecutionRunId is not { } runId
            || status.ExecutionKind is not { Length: > 0 } kind
            || status.ExecutionSource is not { Length: > 0 } source
            || status.ExecutionName is not { Length: > 0 } name
            || status.ExecutionStopRequested is not { } stopRequested)
            return null;
        return new TaskExecutionIdentitySnapshot(instanceId, revision, runId, status.ExecutionJobId,
            kind, source, name, stopRequested);
    }

    internal static bool IsStatusEpochForProcess(TaskStatusPollResult status, int processId, long processStartTicksUtc)
        => processId > 0 && processStartTicksUtc > 0 && status.TaskStatusAvailable
           && string.Equals(status.TaskStatusBgiEpoch, $"{processId}:{processStartTicksUtc}", StringComparison.Ordinal);

    internal static bool IsDelayedHoeingTeardownAuthorized(JsonElement confirmed, string? expectedEpoch,
        string? expectedTicket, string? currentTicket)
    {
        if (string.IsNullOrWhiteSpace(expectedEpoch) || string.IsNullOrWhiteSpace(expectedTicket)
            || !string.Equals(expectedTicket, currentTicket, StringComparison.Ordinal)) return false;
        var status = ParseTaskStatusData(confirmed);
        return status.TaskStatusAvailable
               && string.Equals(status.TaskStatusBgiEpoch, expectedEpoch, StringComparison.Ordinal)
               && confirmed.TryGetProperty("suspendedTakeoverTicket", out var ticket)
               && ticket.ValueKind == JsonValueKind.String
               && string.Equals(ticket.GetString(), expectedTicket, StringComparison.Ordinal)
               && confirmed.TryGetProperty("autoHoeingRunning", out var hoeing)
               && hoeing.ValueKind == JsonValueKind.False
               && confirmed.TryGetProperty("hasSuspendedTaskContext", out var context)
               && context.ValueKind == JsonValueKind.True;
    }

    internal static bool IsTaskStatusPublishable(ControlStatus status, DateTimeOffset nowUtc,
        bool fromExternal, string? observedExternalEpoch, string? currentExternalEpoch)
    {
        if (!status.HasFreshTaskStatus(nowUtc)) return false;
        if (!fromExternal) return true;
        return observedExternalEpoch is not null
               && currentExternalEpoch is not null
               && string.Equals(status.TaskStatusBgiEpoch, observedExternalEpoch, StringComparison.Ordinal)
               && string.Equals(observedExternalEpoch, currentExternalEpoch, StringComparison.Ordinal);
    }

    private static void InvalidateTaskStatus(ControlStatus status)
    {
        status.TaskStatusAvailable = false;
        status.TaskPaused = false;
        status.TaskStatusObservedAtUtc = null;
        status.CurrentExecution = null;
    }

    /// <summary>本地状态采集循环（10s）幂等启动。[离线优先] 采集独立于 SignalR 连接运行：
    /// 单机模式下 LatestLocalStatus 也持续刷新（槲寄生条件/电子狗/任务中心状态卡片的数据源），
    /// SignalR 只是采集结果的上报出口之一（ReportStatusCoreAsync 末尾 null 守卫跳过）。</summary>
    private void EnsureStatusTimerStarted()
    {
        _statusTimer ??= new Timer(async _ =>
        {
            // Periodic reconciliation observes the existing batch only. It never
            // starts BGI or resends an old business task.
            using var maintenance = TaskCenterDriveAuthority.EnterHostMaintenance();
            ObserveOnlineTask(RetryFinishedCoordinatedCleanupAsync(), "本机旧批次清理巡检");
            await ReportStatusAsync();
        }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    private async Task ReportStatusAsync()

    {
        if (!CanEditConfiguration) return;
        // 防重入：多源并发触发时只跑一轮（详见 _reportStatusRunning 注释）
        if (Interlocked.CompareExchange(ref _reportStatusRunning, 1, 0) != 0) return;
        try
        {
            // 首次恢复房间批次的查询失败时，连接可能仍在线；心跳也接续已确认的团购后继。
            ResumeUnsentPurchasePost();
            await ReportStatusCoreAsync();
        }
        catch (Exception ex)
        {
            // 本轮采集若在发布新快照前异常，旧 TaskRunning=false 不能继续作为空闲证据。
            if (LatestLocalStatus is { } last)
            {
                InvalidateTaskStatus(last);
            }
            try { AddLog($"状态采集失败，任务占用事实已标记未知: {ex.GetType().Name}: {ex.Message}"); }
            catch { /* 关机期间日志不可用不改变失效结果 */ }
        }
        finally
        {
            _reportStatusRunning = 0;
            ObserveOnlineTask(ResumeOrdinaryOnlineAsync(), "普通上线原请求核对");
        }
    }

    private async Task ReportStatusCoreAsync()
    {
        // 快照到局部变量：RefreshAsync/GoStandaloneAsync 会把 _signalRClient 置 null 并 Dispose，
        // 裸用字段会在方法中途踩 NullReferenceException（"状态上报失败: Object reference not set..."）
        // [离线优先] signalRClient 为 null 不再整轮早退：本地采集（IPC/ext → LatestLocalStatus）是槲寄生
        // 条件/电子狗的事实源，单机模式也必须运行；仅末尾 SignalR 上报段以 null 守卫跳过。
        var signalRClient = _signalRClient;

        // 即使后继任务已经结束，目标房间仍在等人时也要核验原上线授权。
        if (_intentLifecycle.ArmedOnlineGeneration is { } armed && IsRoomOrchestrationOnlineGeneration(armed))
            await VerifyRoomOrchestrationOnlineReportAsync(armed);

        // [B157] 上线事件上报失败的待补报重试（每 10s 一跳）：旧实现 fire-and-forget 静默丢弃后
        // 客户端已自认"已上线"，不再重试——偶发断线即永久不上线。服务端按 gen 边沿去重，重试安全。
        if (_intentLifecycle.PendingOnlineReportGen > 0)
        {
            _ = ReReportOnlineIntentIfNeededAsync();
        }

        List<string> configGroups = [];
        List<string> oneClickConfigs = [];
        Dictionary<string, List<string>> configGroupTasks = [];
        Dictionary<string, List<string>> oneClickTasks = [];
        Dictionary<string, List<object>> configGroupTasksWithStatus = [];
        Dictionary<string, List<object>> oneClickTasksWithStatus = [];
        List<object> hotkeys = [];
        var autoHoeingRunning = false;
        var autoHoeingProgress = (string?)null;
        var scriptTaskProgress = (string?)null;
        var friendshipProgress = (string?)null;
        var currentTaskName = (string?)null;
        var currentTaskGroupName = (string?)null;
        var currentRouteDisplay = (string?)null;
        var currentScriptRouteName = (string?)null;
        var wasCancelled = false;
        var roomPlayerCount = 0;

        var bgiRunning = false;
        var taskPaused = false;
        var taskStatusAvailable = false;
        string? taskStatusBgiEpoch = null;
        DateTimeOffset? taskStatusObservedAtUtc = null;
        TaskExecutionIdentitySnapshot? currentExecution = null;
        var taskStatusFromExternal = false;
        string? taskStatusExpectedExternalEpoch = null;
        // 本轮 IPC 会话校验结果：不可信（跨会话/无法确认）时不采信管道返回的任何任务状态
        var ipcSessionTrusted = true;

        // 遥控器（监控）模式：不采配置组缓存、不做锄地边沿/上线检测等控制面状态机，
        // 但仍轻量拉取本机执行端 task.status 快照填充 LatestLocalStatus——
        // 否则同机执行端在跑任务时桌宠面板（LatestLocalStatus 数据源）全为 "-"，无法感知执行端情况。
        // observer 的状态上报服务端本就丢弃（不入成员表），多出的任务字段无上报副作用。
        if (_config?.ObserverMode == true)
        {
            IsIpcSessionUntrusted = false; // 遥控器模式不连本机管道，清除可能残留的跨会话警告
            try
            {
                var observerResp = await SendBgiIpcPreferredAsync("task.status", null);
                if (observerResp is { Success: true } && !string.IsNullOrEmpty(observerResp.Data))
                {
                    var observerStatus = ParseTaskStatusData(JsonSerializer.Deserialize<JsonElement>(observerResp.Data));
                    bgiRunning = observerStatus.BgiRunning;
                    taskPaused = observerStatus.TaskPaused;
                    taskStatusAvailable = observerStatus.TaskStatusAvailable;
                    taskStatusBgiEpoch = observerStatus.TaskStatusBgiEpoch;
                    taskStatusObservedAtUtc = taskStatusAvailable ? DateTimeOffset.UtcNow : null;
                    currentExecution = ToCurrentExecution(observerStatus, taskStatusAvailable);
                    currentTaskName = observerStatus.CurrentTaskName;
                    currentTaskGroupName = observerStatus.CurrentTaskGroupName;
                    currentRouteDisplay = observerStatus.CurrentRouteDisplay;
                    currentScriptRouteName = observerStatus.CurrentScriptRouteName;
                    // autoHoeingRunning 保持 false：不触碰锄地结束边沿机（监控端不应触发策略收尾）；
                    // 进度/线路仅作展示，LatestLocalStatus 面板可见即可
                    autoHoeingProgress = observerStatus.AutoHoeingProgress;
                    scriptTaskProgress = observerStatus.ScriptTaskProgress;
                    friendshipProgress = observerStatus.FriendshipProgress;
                    wasCancelled = observerStatus.WasCancelled;
                    roomPlayerCount = observerStatus.RoomPlayerCount;
                    // [监控采集探针] 仅在状态变化时留痕，便于排查"监控端看不到执行端状态"
                    var key = $"running={bgiRunning} task={currentTaskName} group={currentTaskGroupName}";
                    if (key != _lastObserverProbeKey)
                    {
                        _lastObserverProbeKey = key;
                        AddLog($"[监控采集] 执行端快照 {key}");
                    }
                }
                else
                {
                    // [监控采集探针] 通道不可用/查询失败：仅在失败状态变化时留痕（连续失败不刷屏）
                    var failKey = $"不可用:{(observerResp == null ? "no-channel" : observerResp.ErrorMessage ?? "无响应")}";
                    if (failKey != _lastObserverProbeKey)
                    {
                        _lastObserverProbeKey = failKey;
                        AddLog($"[监控采集] task.status {failKey}");
                    }
                }
            }
            catch (Exception observerEx)
            {
                // [监控采集探针] 异常也留痕
                AddLog($"[监控采集] 采集异常: {observerEx.Message}");
            }
        }
        else
        {
            // 加载缓存，用于 IPC 失败时回退
            var cache = _cacheManager?.Load();
            bool hasCache = cache != null && (cache.ConfigGroups.Count > 0 || cache.OneClickConfigs.Count > 0);

            // [切片4/R5] ext 通道仍由事件与 revision 跳号维护快照；另在本地 10s 状态轮询中刷新一次，
            // 使准入使用的快照具有明确观测时间，而不是无限期复用最后一次事件缓存。
            // config.list 走 ext 长连接（不再每轮新建管道）；
            // 通道不可用（老 BGI/未连接/刚断线）→ 原 v2 轮询路径（兜底，逐字节保留）
            if (await TryEstablishExternalChannelAsync())
            {
                // SDK 的 ext.hello 已完成同会话校验（跨会话在 SDK 侧即被拒绝），通道 Ready 即可信
                ipcSessionTrusted = true;
                UpdateExtSessionTrust();
                await _externalClient!.RefreshStatusSnapshotAsync("assistant-status-poll").ConfigureAwait(false);

                IpcResponse? extConfigResponse = null;
                try
                {
                    if (BgiExternalClient.TryMapToExtOperation("config.list", out var extListOp))
                    {
                        var extResp = await _externalClient!.SendCommandAsync(extListOp);
                        extConfigResponse = new IpcResponse
                        {
                            Success = extResp.Success,
                            Data = extResp.Data,
                            ErrorMessage = extResp.ErrorMessage,
                            ErrorCode = extResp.ErrorCode,
                        };
                    }
                }
                catch (Exception ex)
                {
                    AddLog($"[ext] config.list 通道异常: {ex.Message}（本轮回退缓存）");
                }

                if (extConfigResponse is { Success: true, Data: { } extCfgData })
                {
                    var parsed = ParseConfigListData(JsonSerializer.Deserialize<JsonElement>(extCfgData));
                    configGroups = parsed.ConfigGroups;
                    oneClickConfigs = parsed.OneClickConfigs;
                    configGroupTasks = parsed.ConfigGroupTasks;
                    oneClickTasks = parsed.OneClickTasks;
                    configGroupTasksWithStatus = parsed.ConfigGroupTasksWithStatus;
                    oneClickTasksWithStatus = parsed.OneClickTasksWithStatus;
                    hotkeys = parsed.Hotkeys;

                    // 成功 → 更新缓存（无论数据是否为空，都是 BGI 当前真实状态）
                    _cacheManager?.Save(new MemberConfigCache
                    {
                        ConfigGroups = configGroups,
                        OneClickConfigs = oneClickConfigs,
                        ConfigGroupTasksWithStatus = configGroupTasksWithStatus,
                        OneClickTasksWithStatus = oneClickTasksWithStatus,
                        Hotkeys = hotkeys,
                        LastUpdated = DateTime.UtcNow
                    });
                }
                else
                {
                    AddLog($"ext config.list 失败: {extConfigResponse?.ErrorMessage ?? "无响应"}");
                    if (hasCache)
                    {
                        configGroups = cache!.ConfigGroups;
                        oneClickConfigs = cache!.OneClickConfigs;
                        configGroupTasksWithStatus = cache!.ConfigGroupTasksWithStatus;
                        oneClickTasksWithStatus = cache!.OneClickTasksWithStatus;
                        hotkeys = cache!.Hotkeys;
                    }
                }

                // 任务状态：事件驱动快照缓存（字段解析与 v2 task.status 轮询同款）
                string? extStatusJson;
                DateTimeOffset? extStatusObservedAtUtc;
                lock (_latestExtStatusGate)
                {
                    extStatusJson = _latestExtStatusJson;
                    extStatusObservedAtUtc = _latestExtStatusObservedAtUtc;
                }
                if (extStatusJson is not null)
                {
                    try
                    {
                        var parsedStatus = ParseTaskStatusData(JsonSerializer.Deserialize<JsonElement>(extStatusJson));
                        bgiRunning = parsedStatus.BgiRunning;
                        taskPaused = parsedStatus.TaskPaused;
                        var nowUtc = DateTimeOffset.UtcNow;
                        var snapshotAge = extStatusObservedAtUtc is { } observedAt
                            ? nowUtc - observedAt
                            : Timeout.InfiniteTimeSpan;
                        var serverEpoch = _externalClient?.ServerEpoch;
                        var expectedEpoch = serverEpoch is null
                            ? null
                            : $"{serverEpoch.ProcessId}:{serverEpoch.StartTicksUtc}";
                        taskStatusFromExternal = true;
                        taskStatusExpectedExternalEpoch = expectedEpoch;
                        taskStatusAvailable = parsedStatus.TaskStatusAvailable
                            && parsedStatus.StateRevision.HasValue
                            && snapshotAge >= TimeSpan.Zero
                            && snapshotAge <= ControlStatus.TaskStatusFreshnessWindow
                            && string.Equals(parsedStatus.TaskStatusBgiEpoch, expectedEpoch, StringComparison.Ordinal);
                        taskStatusBgiEpoch = parsedStatus.TaskStatusBgiEpoch;
                        taskStatusObservedAtUtc = taskStatusAvailable ? extStatusObservedAtUtc : null;
                        currentExecution = ToCurrentExecution(parsedStatus, taskStatusAvailable);
                        currentTaskName = parsedStatus.CurrentTaskName;
                        currentTaskGroupName = parsedStatus.CurrentTaskGroupName;
                        currentRouteDisplay = parsedStatus.CurrentRouteDisplay;
                        currentScriptRouteName = parsedStatus.CurrentScriptRouteName;
                        autoHoeingRunning = parsedStatus.AutoHoeingRunning;
                        autoHoeingProgress = parsedStatus.AutoHoeingProgress;
                        scriptTaskProgress = parsedStatus.ScriptTaskProgress;
                        friendshipProgress = parsedStatus.FriendshipProgress;
                        wasCancelled = parsedStatus.WasCancelled;
                        roomPlayerCount = parsedStatus.RoomPlayerCount;
                    }
                    catch
                    {
                        // 快照解析失败：本轮任务状态保持默认值，下一轮事件刷新会自愈
                    }
                }
                // 事件缓存缺失、过期或纪元不符时，直接查询已验证身份的 BGI。
                // 监控/日志链路独立于此缓存；不能因此把仍在执行的任务上报成空闲。
                if (!taskStatusAvailable)
                {
                    var directStatusResponse = await SendBgiIpcPreferredAsync("task.status", null);
                    if (directStatusResponse is { Success: true, Data: { } directStatusData })
                    {
                        try
                        {
                            var directStatus = ParseTaskStatusData(JsonSerializer.Deserialize<JsonElement>(directStatusData));
                            if (directStatus.TaskStatusAvailable)
                            {
                                bgiRunning = directStatus.BgiRunning;
                                taskPaused = directStatus.TaskPaused;
                                taskStatusAvailable = true;
                                taskStatusBgiEpoch = directStatus.TaskStatusBgiEpoch;
                                taskStatusObservedAtUtc = DateTimeOffset.UtcNow;
                                currentExecution = ToCurrentExecution(directStatus, true);
                                currentTaskName = directStatus.CurrentTaskName;
                                currentTaskGroupName = directStatus.CurrentTaskGroupName;
                                currentRouteDisplay = directStatus.CurrentRouteDisplay;
                                currentScriptRouteName = directStatus.CurrentScriptRouteName;
                                autoHoeingRunning = directStatus.AutoHoeingRunning;
                                autoHoeingProgress = directStatus.AutoHoeingProgress;
                                scriptTaskProgress = directStatus.ScriptTaskProgress;
                                friendshipProgress = directStatus.FriendshipProgress;
                                wasCancelled = directStatus.WasCancelled;
                                roomPlayerCount = directStatus.RoomPlayerCount;
                                taskStatusFromExternal = false; // 直接查询已校验响应身份
                            }
                        }
                        catch (JsonException)
                        {
                            // 无法解析的响应保持不可考；服务端保留最后一次有效任务事实直到超时。
                        }
                    }
                }
            }
            else
            {
            try
            {
                using var ipcClient = CreateConfiguredIpcClient();
                await ipcClient.ConnectAsync(2000);

                // 会话校验：多用户多开时命名管道按用户 SID 共享，可能被其他会话先启动的 Primary BGI 独占，
                // 此时管道返回的 config.list / task.status 都是"别人会话的 BGI"的数据，一律不采信
                ipcSessionTrusted = ipcClient.IsSessionTrusted;
                UpdateIpcSessionTrust(ipcClient);

                if (!ipcSessionTrusted)
                {
                    // 不可信 → 配置回退缓存（与 IPC 失败路径一致），任务状态保持默认值（bgiRunning=false 等）
                    if (hasCache)
                    {
                        configGroups = cache!.ConfigGroups;
                        oneClickConfigs = cache!.OneClickConfigs;
                        configGroupTasksWithStatus = cache!.ConfigGroupTasksWithStatus;
                        oneClickTasksWithStatus = cache!.OneClickTasksWithStatus;
                        hotkeys = cache!.Hotkeys;
                    }
                }
                else
                {
                var response = await ipcClient.SendCommandAsync(new IpcRequest { OpCode = "config.list" });
                if (response.Success && !string.IsNullOrEmpty(response.Data))
                {
                    var parsed = ParseConfigListData(JsonSerializer.Deserialize<JsonElement>(response.Data));
                    configGroups = parsed.ConfigGroups;
                    oneClickConfigs = parsed.OneClickConfigs;
                    configGroupTasks = parsed.ConfigGroupTasks;
                    oneClickTasks = parsed.OneClickTasks;
                    configGroupTasksWithStatus = parsed.ConfigGroupTasksWithStatus;
                    oneClickTasksWithStatus = parsed.OneClickTasksWithStatus;
                    hotkeys = parsed.Hotkeys;

                    // IPC 成功 → 更新缓存（无论数据是否为空，都是 BGI 当前真实状态）
                    _cacheManager?.Save(new MemberConfigCache
                    {
                        ConfigGroups = configGroups,
                        OneClickConfigs = oneClickConfigs,
                        ConfigGroupTasksWithStatus = configGroupTasksWithStatus,
                        OneClickTasksWithStatus = oneClickTasksWithStatus,
                        Hotkeys = hotkeys,
                        LastUpdated = DateTime.UtcNow
                    });
                }
                else
                {
                    AddLog($"IPC config.list 失败: {response.ErrorMessage ?? "无响应"}");
                    // IPC 失败（BGI 不可达）→ 回退到缓存
                    if (hasCache)
                    {
                        configGroups = cache!.ConfigGroups;
                        oneClickConfigs = cache!.OneClickConfigs;
                        configGroupTasksWithStatus = cache!.ConfigGroupTasksWithStatus;
                        oneClickTasksWithStatus = cache!.OneClickTasksWithStatus;
                        hotkeys = cache!.Hotkeys;
                    }
                }

                // 轮询 task.status 获取当前任务状态
                var statusResp = await ipcClient.SendCommandAsync(new IpcRequest { OpCode = "task.status" });
                if (statusResp.Success && !string.IsNullOrEmpty(statusResp.Data))
                {
                    var parsedStatus = ParseTaskStatusData(JsonSerializer.Deserialize<JsonElement>(statusResp.Data));
                    bgiRunning = parsedStatus.BgiRunning;
                    taskPaused = parsedStatus.TaskPaused;
                    taskStatusAvailable = parsedStatus.TaskStatusAvailable
                        && IpcClient.IsTaskStatusFromRemoteProcess(statusResp.Data,
                            ipcClient.RemoteProcessId, ipcClient.RemoteProcessStartTicksUtc);
                    taskStatusBgiEpoch = parsedStatus.TaskStatusBgiEpoch;
                    taskStatusObservedAtUtc = taskStatusAvailable ? DateTimeOffset.UtcNow : null;
                    currentExecution = ToCurrentExecution(parsedStatus, taskStatusAvailable);
                    currentTaskName = parsedStatus.CurrentTaskName;
                    currentTaskGroupName = parsedStatus.CurrentTaskGroupName;
                    currentRouteDisplay = parsedStatus.CurrentRouteDisplay;
                    currentScriptRouteName = parsedStatus.CurrentScriptRouteName;
                    autoHoeingRunning = parsedStatus.AutoHoeingRunning;
                    autoHoeingProgress = parsedStatus.AutoHoeingProgress;
                    scriptTaskProgress = parsedStatus.ScriptTaskProgress;
                    friendshipProgress = parsedStatus.FriendshipProgress;
                    wasCancelled = parsedStatus.WasCancelled;
                    roomPlayerCount = parsedStatus.RoomPlayerCount;
                }
                } // end else（IPC 会话可信）
            }
            catch (Exception ex)
            {
                // [IPC_PROBE] 探针：记录 IPC 失败时的管道名、当前会话、进程信息，用于诊断"全程不间断 IPC 不可用"的原因
                var pipeName = CreateConfiguredIpcClient().GetPipeName();
                var sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
                var pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                AddLog($"IPC 不可用: {ex.Message} [IPC_PROBE] pipe={pipeName} session={sessionId} pid={pid} type={ex.GetType().Name}");
                // IPC 异常 → 回退到缓存
                if (hasCache)
                {
                    configGroups = cache!.ConfigGroups;
                    oneClickConfigs = cache!.OneClickConfigs;
                    configGroupTasksWithStatus = cache!.ConfigGroupTasksWithStatus;
                    oneClickTasksWithStatus = cache!.OneClickTasksWithStatus;
                    hotkeys = cache!.Hotkeys;
                }
            }
            } // end else（v2 兜底轮询路径）
        }

        // 进度文本变化时写日志（仅自己看）
        if (!string.IsNullOrEmpty(autoHoeingProgress) && autoHoeingProgress != _lastLoggedProgress)
        {
            _lastLoggedProgress = autoHoeingProgress;
            AddLog(autoHoeingProgress!);
        }

        // [JS进度探针] 脚本任务在跑线路但 BGI 未产出进度文本（SetTaskProgress 未生效/脚本未上报）：
        // 状态指纹变化时留痕，用于实跑定位「只见线路名不见 N/M 进度」的断点；恢复有值时留痕一次消除
        var jsProbeKey = bgiRunning && currentScriptRouteName != null && string.IsNullOrEmpty(scriptTaskProgress) && string.IsNullOrEmpty(autoHoeingProgress)
            ? $"missing route={currentScriptRouteName}"
            : "ok";
        if (jsProbeKey != _lastJsProgressProbeKey)
        {
            _lastJsProgressProbeKey = jsProbeKey;
            if (jsProbeKey != "ok")
                AddLog($"[脚本进度] BGI 正在执行线路「{currentScriptRouteName}」，本次状态没有进度文字；不能据此判断线路已停止");
            else if (!string.IsNullOrEmpty(scriptTaskProgress) || !string.IsNullOrEmpty(autoHoeingProgress))
                AddLog("[脚本进度] 已收到 BGI 上报的进度文字");
        }

        OnlineHoeingBatch? visibleBatch;
        lock (_batchGate) visibleBatch = _activeBatch;
        var status = new ControlStatus
        {
            HoeingBatchId = visibleBatch?.BatchId ?? _lastHoeingBatchId,
            HoeingStartPhase = visibleBatch?.Phase ?? _lastHoeingStartPhase,
            HoeingStartMessage = visibleBatch?.Message ?? _lastHoeingStartMessage,
            HoeingCompletionAction = CoordinatedCompletionAction.FromSettings(SnapshotOnlineHoeingPolicy(), _config),
            PlayerUid = _config!.PlayerUid,
            PlayerName = _config.PlayerName,
            BgiStatus = _config?.ObserverMode == true ? "observer" : (_processMonitor?.IsBgiRunning == true ? "running" : "stopped"),
            // 本机 BGI 版本：执行端快照优先（BGI 运行中），未运行回退读 BgiPath 的 ProductVersion；都取不到为空串
            BgiVersion = BgiVersionResolver.Resolve(_externalClient?.BgiVersion, _config?.BgiPath) ?? "",
            ConfigGroups = configGroups,
            OneClickConfigs = oneClickConfigs,
            ConfigGroupTasks = configGroupTasks,
            OneClickTasks = oneClickTasks,
            ConfigGroupTasksWithStatus = configGroupTasksWithStatus,
            OneClickTasksWithStatus = oneClickTasksWithStatus,
            Hotkeys = hotkeys,
            TaskRunning = bgiRunning,
            TaskPaused = taskPaused && taskStatusAvailable && bgiRunning,
            TaskStatusAvailable = taskStatusAvailable,
            TaskStatusBgiEpoch = taskStatusBgiEpoch,
            TaskStatusObservedAtUtc = taskStatusObservedAtUtc,
            CurrentExecution = currentExecution,
            CurrentTaskName = currentTaskName,
            CurrentTaskGroupName = currentTaskGroupName,
            CurrentRouteDisplay = currentRouteDisplay,
            CurrentScriptRouteName = currentScriptRouteName,
            AutoHoeingRunning = autoHoeingRunning,
            AutoHoeingProgress = autoHoeingProgress,
            ScriptTaskProgress = scriptTaskProgress,
            FriendshipProgress = friendshipProgress,
            WasCancelled = wasCancelled,
            RoomPlayerCount = roomPlayerCount,
            OnlineReady = _intentLifecycle.IsOnlineReady,
            OnlineMode = _intentLifecycle.OnlineMode,
            ScheduledOnlineTime = _config?.ScheduledOnlineTime ?? "",
            OnlineHoeingGroupNames = _config?.OnlineHoeingGroupNames ?? [],
            OnlineHoeingGroupTypes = _config?.OnlineHoeingGroupTypes ?? [],
            QuickCommands = _config?.QuickCommands ?? new(),
            ExpectedHoeingPlayers = _config?.ExpectedHoeingPlayers ?? 4
        };

        // 检测"联机锄地上线"任务已执行（通过 onlineGeneration 代序号边沿检测 + recentTaskName 降级）
        // 优先读 onlineGeneration（新字段），比状态机内边沿基线大才触发（边沿检测）。
        // 如果 onlineGeneration 不存在，降级到 recentTaskName 电平检测（旧 BGI 兼容）。
        // 触发后上报服务端（ReportOnlineEvent），由服务端状态机做就绪判断，助手端不做本地状态决策。
        // [切片1] ext 事件通道可用时 online.triggered 由事件驱动（A5：秒级到达 vs 10s 轮询），跳过本段 v2 轮询；
        // 通道不可用（老 BGI/未连接）时 TryEstablishExternalChannelAsync 返回 false，走原有轮询路径，行为逐字节不变
        if (!await TryEstablishExternalChannelAsync())
        try
        {
            using var recentTaskClient = CreateConfiguredIpcClient();
            await recentTaskClient.ConnectAsync(2000);
            // 跨会话/无法确认时跳过：不能把其他会话 BGI 的 onlineGeneration / recentTaskName 误报为"我上线了"
            if (recentTaskClient.IsSessionTrusted)
            {
            var statusResp = await recentTaskClient.SendCommandAsync(new IpcRequest { OpCode = "task.status" });
            if (statusResp.Success && IpcClient.IsTaskStatusFromRemoteProcess(
                    statusResp.Data, recentTaskClient.RemoteProcessId, recentTaskClient.RemoteProcessStartTicksUtc))
            {
                var sdata = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(statusResp.Data);
                    // 优先读 onlineGeneration（新字段，边沿检测）
                    if (sdata.TryGetProperty("onlineGeneration", out var ogEl) && ogEl.ValueKind == System.Text.Json.JsonValueKind.Number)
                    {
                        var gen = ogEl.GetInt32();
                        // [B157] 首见边沿新鲜度校验用：onlineTriggeredAt（UTC ISO）
                        DateTime? triggeredAt = null;
                        if (sdata.TryGetProperty("onlineTriggeredAt", out var taEl)
                            && taEl.ValueKind == System.Text.Json.JsonValueKind.String
                            && DateTime.TryParse(taEl.GetString(), out var taVal))
                        {
                            triggeredAt = taVal.Kind == DateTimeKind.Utc ? taVal : taVal.ToUniversalTime();
                        }
                        // [P1] 首见判定收编进状态机；边沿检测/基线同步/双来源对齐/防抖/上报全部收口到共享方法（与快照路径同款语义）
                        ApplyOnlineGenerationEdge(gen, triggeredAt, ReadBgiOnlineWorkflowRunId(sdata, "onlineWorkflowRunId"),
                            ReadBgiOnlineString(sdata, "onlineJobId"), ReadBgiOnlineString(sdata, "onlineSubmissionKey"),
                            ReadBgiOnlineStopVersion(sdata, "onlineStopVersion"), ReadBgiOnlineEpoch(sdata),
                            ReadBgiOnlineStopVersion(sdata, "onlineMonotonicTimestamp"));
                        // 同步本地已构造的 status 对象，防止后续 ReportControlStatusAsync 用旧值覆盖服务端
                        status.OnlineReady = _intentLifecycle.IsOnlineReady;
                        status.OnlineMode = _intentLifecycle.OnlineMode;
                    }
                    // 降级：读 recentTaskName（旧 BGI 兼容）
                    else if (sdata.TryGetProperty("recentTaskName", out var rtn) && rtn.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var recentTask = rtn.GetString() ?? "";
                        if (recentTask == "联机锄地上线" && !_intentLifecycle.IsOnlineReady
                            && Volatile.Read(ref _roomSwitchCommittedAtUtc) == 0)
                        {
                            _ = MarkOnlineAsync("command");
                        }
                    }
            }
            } // end if（IPC 会话可信才探测上线事件）
        }
        catch
        {
            // IPC 不可用时不影响
        }

        // 检测联机锄地是否结束（autoHoeingRunning 从 true 变为 false）
        // 通过 IPC 查询 BGI 是否有中断上下文，不使用 _config 引用
        // IPC 会话不可信时跳过：autoHoeingRunning 此时恒为默认值 false，
        // 若之前同会话锄地中突变为跨会话，边沿条件会误触发"锄地结束"并启动恢复定时器，必须压住
        var edgeExternalEpoch = _externalClient?.ServerEpoch is { } edgeServerEpoch
            ? $"{edgeServerEpoch.ProcessId}:{edgeServerEpoch.StartTicksUtc}"
            : null;
        var edgeStatusTrusted = IsTaskStatusPublishable(status, DateTimeOffset.UtcNow,
            taskStatusFromExternal, taskStatusExpectedExternalEpoch, edgeExternalEpoch);
        if (!ipcSessionTrusted || !edgeStatusTrusted)
        {
            // 状态未知时保留上一轮边沿基线，不能制造“已结束”边沿。
        }
        else if (_wasAutoHoeingRunning && !autoHoeingRunning)
        {
            // 检查 BGI 是否有中断上下文（[切片4] ext 通道优先，v2 短连接兜底）
            bool hasContext = false;
            string? edgeTicket = null;
            var edgeOriginEpoch = status.TaskStatusBgiEpoch;
            try
            {
                var ctxResp = await SendBgiIpcPreferredAsync("task.status", null);
                if (ctxResp is { Success: true } && !string.IsNullOrEmpty(ctxResp.Data))
                {
                    var ctxData = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(ctxResp.Data);
                    var contextStatus = ParseTaskStatusData(ctxData);
                    if (string.Equals(contextStatus.TaskStatusBgiEpoch, edgeOriginEpoch, StringComparison.Ordinal)
                        && ctxData.TryGetProperty("hasSuspendedTaskContext", out var hsc)
                        && hsc.ValueKind == System.Text.Json.JsonValueKind.True
                        && ctxData.TryGetProperty("suspendedTakeoverTicket", out var contextTicket)
                        && contextTicket.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        edgeTicket = contextTicket.GetString();
                        hasContext = !string.IsNullOrWhiteSpace(edgeTicket)
                            && string.Equals(edgeTicket, _commandExecutor?.TakeoverTicketSnapshot, StringComparison.Ordinal);
                    }
                }
            }
            catch
            {
                // IPC 不可用时跳过
            }

            if (hasContext)
            {
                // 联机锄地已结束，在助手房间内显示恢复提示（不弹窗）
                var policyAtEdge = SnapshotOnlineHoeingPolicy();
                AddLog($"联机锄地已结束，10 秒后按任务冲突策略（{policyAtEdge.PolicyDisplayName}）处置被中断的原任务...");
                // [P1b] 捕获边沿时刻的批次句柄：本定时器与批次末尾收尾可能同时命中同一轮，
                // 必须走同一"恰好一次"守卫（RunSpecified 策略双执行会重复启动指定任务）
                OnlineHoeingBatch? batchAtEdge;
                lock (_batchGate) { batchAtEdge = _activeBatch; }
                // 启动恢复定时器（10 秒后按策略收尾：恢复 / 清上下文停止 / 清上下文并启动指定任务）
                _resumeTimeoutTimer?.Dispose();
                _resumeTimeoutTimer = new System.Threading.Timer(async _ =>
                {
                    // [A0 容错 2026-09-13] Timer 回调 = async void，任何分支漏 catch 的异常
                    // 都会逃逸成 AppDomain 未处理异常（进程终止），这里统一兜底留痕。
                    try
                    {
                    if (_commandExecutor != null)
                    {
                        if (!string.Equals(_commandExecutor.TakeoverTicketSnapshot, edgeTicket, StringComparison.Ordinal))
                        {
                            AddLog("接管票据已变化，跳过迟到的联机锄地自动收尾");
                            return;
                        }
                        var confirmation = await SendBgiIpcPreferredAsync("task.status", null);
                        if (confirmation is not { Success: true } || string.IsNullOrWhiteSpace(confirmation.Data))
                        {
                            AddLog("联机锄地结束状态无法复核，暂停自动收尾");
                            return;
                        }
                        var confirmed = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(confirmation.Data);
                        if (!IsDelayedHoeingTeardownAuthorized(confirmed, edgeOriginEpoch, edgeTicket,
                                _commandExecutor.TakeoverTicketSnapshot))
                        {
                            AddLog("联机锄地结束条件已变化，跳过自动收尾");
                            return;
                        }
                        // [任务冲突策略] 第二个恢复触发器（10s 轮询边沿检测）：与批次内收尾走同一策略闭环
                        if (batchAtEdge != null)
                        {
                            await ApplyPolicyTeardownOnceAsync(batchAtEdge, "联机锄地", userCancelled: false, edgeTicket);
                        }
                        else
                        {
                            TaskCenterHost? pendingHost;
                            lock (_taskCenterHostGate) pendingHost = _taskCenterHost;
                            if (pendingHost?.HasUnsettledOnlineHoeingHandoff == true)
                            {
                                AddLog("[任务中心] 原计划接管责任仍在，手动锄地收尾定时器不另发恢复请求");
                                return;
                            }
                            // 非 AllReady 批次的锄地（如手动启动）：无批次键可比对——若 30s 内刚实际执行过
                            // 策略收尾（批次末尾收尾与本边沿几乎同时的双执行场景），跳过迟到边沿；
                            // 超过 30s 判定为无关手动会话，保持原行为直接收尾
                            bool recentlyDone;
                            lock (_teardownGate) { recentlyDone = (DateTime.UtcNow - _lastTeardownUtc) < TimeSpan.FromSeconds(30); }
                            if (recentlyDone)
                            {
                                AddLog("刚完成策略收尾，跳过迟到边沿");
                            }
                            else
                            {
                                await _commandExecutor.ApplyPolicyTeardownAsync(SnapshotOnlineHoeingPolicy(), "联机锄地", userCancelled: false, AddLog, edgeTicket);
                                lock (_teardownGate) { _lastTeardownUtc = DateTime.UtcNow; }
                            }
                        }
                    }
                    }
                    catch (Exception ex)
                    {
                        try { AddLog($"[A0 容错] 恢复定时器回调未预期异常（已拦截，防 async void 逃逸）: {ex.Message}"); }
                        catch { /* 日志自身失败（关机竞态）不再上抛 */ }
                    }
                }, null, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(-1));
            }
            _wasAutoHoeingRunning = autoHoeingRunning;
        }

        // 状态上报放 try-catch 内：连接断开时（如 ServerTimeout 后）InvokeAsync 会抛异常，
        // 若漏掉会作为未观察任务异常冒泡到全局 TaskScheduler.UnobservedTaskException → App 弹"未处理异常"框。
        // 这里捕获并仅记日志（断线状态已由 Closed 事件同步 IsConnected=false，右上角徽章变"离线"）。
        // 嘟嘟可卡死心跳检测用：缓存最近一次本地任务状态快照（10s 状态轮询产物，不新起 IPC）。
        var currentExternalEpoch = _externalClient?.ServerEpoch is { } currentServerEpoch
            ? $"{currentServerEpoch.ProcessId}:{currentServerEpoch.StartTicksUtc}"
            : null;
        if (!IsTaskStatusPublishable(status, DateTimeOffset.UtcNow, taskStatusFromExternal,
                taskStatusExpectedExternalEpoch, currentExternalEpoch))
            InvalidateTaskStatus(status);
        var localVersionChanged = LatestLocalStatus?.BgiVersion != status.BgiVersion;
        LatestLocalStatus = status;
        if (localVersionChanged && _startupBgiUpdate != null && !_disposing)
            Application.Current?.Dispatcher.BeginInvoke(new Action(NotifyRemoteUpdateStateChanged));
        // [离线优先] 单机模式/刷新重建窗口 signalRClient 为 null：跳过上报，采集结果已落 LatestLocalStatus
        if (signalRClient == null || !ReferenceEquals(signalRClient, _signalRClient) || RoomSwitchBlocksRoomOperations) return;
        ObserveOnlineTask(PollArtifactsPurchaseRoomAsync(signalRClient, configGroupTasksWithStatus), "团购房间状态刷新");
        try
        {
            await signalRClient.ReportControlStatusAsync(status);
        }
        catch (Exception ex)
        {
            AddLog($"状态上报失败（连接不可用）: {ex.Message}");
        }
    }

    /// <summary>标记已上线并上报服务端。返回 false 表示上线事件未送达服务端（无客户端/未连接），
    /// 定时器路径据此不标记当天已触发、下跳 30 秒自动重试（S2）；非定时路径调用方可忽略返回值。
    /// [P1] 连接就绪判定留在本方法（依赖 SignalRClient）；gen 自增+写盘+清零守卫+置 Armed 收口进状态机。</summary>
    private async Task<bool> MarkOnlineAsync(string mode)
    {
        if (IsChuanSanRoom) { AddLog(ChuanSanNotReady); return false; }
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null) return false;
        if (!TryEnterConfigTransferOperation("online", out var transferOperation))
        {
            AddLog(ConfigTransferBlockedMessage); return false;
        }
        using var configTransferOperation = transferOperation;
        // 上报上线事件，驱动服务端 AllReady（全员就绪）检查
        if (_signalRClient == null)
        {
            return false;
        }
        // S2：上报前检查连接状态——未连接时 ReportOnlineEventAsync 会静默丢弃事件，
        // 这里不增 generation、不置 Armed，返回 false 让定时器路径下跳 30 秒自动重试。
        // （旧实现先置 _isOnlineReady=true 再判连接，未连接时残留"本地已上线但服务端不知道"
        // 的幻影状态，recentTaskName 降级路径因此被 !IsOnlineReady 挡住永不重试——事故根因之一。）
        if (!_signalRClient.IsConnected)
        {
            AddLog(mode == "scheduled"
                ? "已到定时上线时间，但服务器未连接，将在 30 秒后重试"
                : "上线事件未上报：服务器未连接");
            return false;
        }

        // [P1] 状态跃迁（置 Armed）、gen 自增+写盘、清零 AllReady 执行守卫，全部在状态机内完成
        if (!_signalRClient.SupportsCoordinatedStart)
        {
            AddLog("上线锄地未受理：服务端不支持统一开始协议，请更新配套服务端");
            return false;
        }
        OnlineHoeingBatch? previous;
        lock (_batchGate) previous = _activeBatch;
        if (previous is { IsAlive: true, RunTask.IsCompleted: true } && _coordinatedCleanupAckGate.CurrentCount > 0)
            await RetryCoordinatedCleanupAsync(previous);
        bool activeHoeing;
        lock (_batchGate) activeHoeing = _activeBatch is { IsAlive: true } active
            && (!HasPurchaseResetContext || !active.LocalExecutionReleased);
        if (activeHoeing)
        {
            AddLog("已有联机批次正在执行或清理，本次普通上线不会重新开锄");
            // 定时尚未受理，保留原闹钟，让既有宽限窗内的检查继续等清理完成。
            return mode != "scheduled";
        }
        CancelRoomOrchestrationPending("本机产生新的上线意图", revokeOnline: false);
        var ordinary = CaptureOrdinaryOnlineOrigin(local: true);
        if (ordinary != null && (Volatile.Read(ref _ordinaryStopInProgress) != 0 || _localResetGate.CurrentCount == 0)) return false;
        var gen = _intentLifecycle.RaiseLocalIntent(mode, null, null, ordinary: ordinary);
        AddLog($"[联机上线] 已生成{(mode == "scheduled" ? "定时" : "本机")}上线请求，等待服务端登记（登记号={gen}）");
        // 立即上报服务端，让卡片实时更新（不等下一次 10 秒轮询）
        try
        {
            await ReportStatusAsync();
        }
        catch
        {
            // 上报失败不影响上线状态标记
        }

        try
        {
            // [B157] 走跟踪上报：送达记入防抖基准/重连补报基准；未送达挂起待补报（10s 轮询重试）
            if (await ReportOnlineEventTrackedAsync(gen))
            {
                AddLog($"[联机上线] 服务端已确认上线登记；是否开锄，以后续批次记录为准（登记号={gen}）");
            }
        }
        catch (Exception ex)
        {
            AddLog($"上报上线事件失败: {ex.Message}");
        }
        return true;
    }

    // [P1] 本地 generation 持久化（LocalGenerationFilePath/LoadPersistedLocalGeneration/PersistLocalGeneration）
    // 已随状态机搬入 OnlineIntentLifecycle。

    private void PersistScheduledFireDate(DateTime date)
    {
        if (_config is not { } config) return;
        config.ScheduledOnlineLastFireDate = date.Date;
        _configManager?.Save(config);
    }

    private void ClearPersistedScheduledFireDate()
    {
        if (_config is not { } config) return;
        config.ScheduledOnlineLastFireDate = null;
        _configManager?.Save(config);
    }

    /// <summary>启动定时上线定时器（每 30 秒检查一次）。
    /// 不依赖上线状态（避免状态残留阻塞），改用按天去重防止重复触发。</summary>
    private void StartOnlineScheduler()
    {
        _onlineTimer?.Dispose();
        _onlineTimer = new Timer(async _ =>
        {
            // S4：async void 回调整体兜底——未处理异常会杀进程，这里捕获后仅记日志。
            try
            {
                if (!TryEnterConfigTransferOperation("scheduled_online", out var transferOperation)) return;
                using var configTransferOperation = transferOperation;
                using var roomEffect = TryEnterAssistantRoomEffect();
                if (_config == null || roomEffect is null) return;
                // 监控模式：本机不占成员名额也不参与上线（服务端成员表无本端条目，上报是 no-op），
                // 跳过避免本地误打"已上线(scheduled)"日志误导；给执行端设定时上线走弹窗远程下发，不经本定时器
                if (_config.ObserverMode) return;
                if (string.IsNullOrEmpty(_config.ScheduledOnlineTime)) return;

                // 用户手动清除上线后，抑制定时自动上线（除非重新设定定时上线清除标志）。
                // 静默 return：不每 30 秒刷日志（S1）。
                if (_intentLifecycle.ManuallyClearedOnline) return;

                var now = DateTime.Now;
                if (!TimeSpan.TryParse(_config.ScheduledOnlineTime, out var targetTime)) return;

                var target = now.Date.Add(targetTime);
                if (now < target) return;                              // 还没到点
                if (_lastScheduledFireDate == now.Date) return;        // 今天已触发过（或已判定过期跳过）

                // [实机修复 2026-09-05] 补触发宽限窗：到点后超过 15 分钟才看到 = 当时人不在/没开机，
                // "补上线"非用户意图（实机病例：设 1:00，1:30 打开助手被直接上线）。过期即消费今日额度。
                if (now - target > ScheduledFireGrace)
                {
                    _lastScheduledFireDate = now.Date;
                    PersistScheduledFireDate(now.Date);
                    AddLog($"已过定时上线时间 {_config.ScheduledOnlineTime} 超过 {(int)ScheduledFireGrace.TotalMinutes} 分钟，今日自动上线已跳过（需要上线请手动操作）");
                    return;
                }

                // S4：先置触发标记防 30 秒重入双触发；S2：上报失败（断线）时回滚，下跳 30 秒自动重试（仍在宽限窗内才重试）。
                _lastScheduledFireDate = now.Date;
                PersistScheduledFireDate(now.Date);
                if (!await MarkOnlineAsync("scheduled"))
                {
                    _lastScheduledFireDate = DateTime.MinValue;
                    ClearPersistedScheduledFireDate();
                }
            }
            catch (Exception ex)
            {
                AddLog($"定时上线检查异常: {ex.Message}");
            }
        }, null, TimeSpan.Zero, TimeSpan.FromSeconds(30));
    }

    private async Task SendAckAsync(RemoteCommand originalCmd, string status, string message)
    {
        var client = _signalRClient;
        if (client is null || !string.IsNullOrEmpty(originalCmd.RoomCode) && originalCmd.RoomCode != client.CurrentRoomCode) return;
        var ack = new RemoteCommand
        {
            RoomCode = originalCmd.RoomCode,
            Cmd = "ack",
            Sender = _config?.PlayerName ?? "",
            SenderUid = _config?.PlayerUid ?? "",
            Target = [originalCmd.SenderUid],
            CommandId = originalCmd.CommandId,
            Params = new Dictionary<string, object> { { "status", status }, { "message", message } }
        };
        await client.SendRemoteCommandAsync(ack);
    }

    /// <summary>
    /// [远端任务回执 2026-11] 目标机执行完 start_group / start_oneclick 后，把启动结果经
    /// control.reportCommandResult 回传服务端（服务端按 SenderUid 回投发起方，卡片显示成败）。
    /// 与既有 SendAckAsync（cmd="ack" 走 RemoteCommand 转发）并存：ack 链路不变，回执是纯加法新通道。
    /// 旧服务端/断线由 SignalRClient 内部降级停发；本方法自身绝不抛异常（调用点在 async void 与其 catch 块里）。
    /// </summary>
    private async Task MaybeSendCommandResultAsync(RemoteCommand originalCmd, string status, string? errorCode, string message, CommandResult? executionResult = null)
    {
        try
        {
            if (_signalRClient == null) return;
            if (originalCmd.Cmd is not ("start_group" or "start_oneclick" or "set_task_enabled")) return;
            // Params 值经 SignalR 反序列化可能是 JsonElement；其 ToString() 对 String 类型即原文（不带引号）
            var taskName = originalCmd.Params?.GetValueOrDefault(
                originalCmd.Cmd == "start_group" ? "groupName" : "configName")?.ToString() ?? "";
            await _signalRClient.ReportCommandResultAsync(new RemoteCommandResult
            {
                CommandId = originalCmd.CommandId,
                Cmd = originalCmd.Cmd,
                SenderUid = originalCmd.SenderUid,
                TargetUid = _config?.PlayerUid ?? "",
                TargetName = _config?.PlayerName ?? "",
                Status = status,
                ErrorCode = errorCode,
                Message = message,
                TaskName = taskName,
                ConfigRevision = executionResult?.ConfigRevision,
                TargetProcessId = executionResult?.TargetProcessId,
                TargetStartTicksUtc = executionResult?.TargetStartTicksUtc
            });
        }
        catch (Exception ex)
        {
            // 回执发送自身失败（关机竞态等）只留痕，绝不上抛
            try { AddLog($"[回执] 上报启动结果失败（已忽略，不影响本地执行）: {ex.Message}"); }
            catch { }
        }
    }

    // ===== 远程配置组编辑（契约见 Docs/远程配置组编辑-实施方案.md §1/§2/§5）=====

    // ===== 启动时检查 BGI 更新 =====

    private bool _startupBgiUpdateAttempted;
    private CancellationTokenSource? _startupBgiUpdateRequest;
    private BgiRemoteUpdateInfo? _startupBgiUpdate;
    private string? _startupBgiUpdateSourceId;

    public bool CheckBgiUpdatesOnStartup
    {
        get => _config?.CheckBgiUpdatesOnStartup == true;
        set
        {
            if (_config == null || !CanEditConfiguration || _config.CheckBgiUpdatesOnStartup == value) return;
            _config.CheckBgiUpdatesOnStartup = value;
            if (!value)
            {
                var previous = _startupBgiUpdateRequest;
                _startupBgiUpdateRequest = null;
                previous?.Cancel();
                _startupBgiUpdate = null;
                _startupBgiUpdateSourceId = null;
            }
            SaveConfigToDisk();
            OnPropertyChanged();
            NotifyRemoteUpdateStateChanged();
            if (value)
            {
                _startupBgiUpdateAttempted = true;
                _ = CheckBgiUpdateAsync();
            }
        }
    }

    /// <summary>只提示比本机安装目录中的版本新的包。覆盖后可立即读到磁盘的新版本。</summary>
    public bool RemoteUpdateAvailable => CheckBgiUpdatesOnStartup && _startupBgiUpdate is { } info
        && BgiUpdateDecisions.IsNewerThanLocal(info.NameInfo, InstalledBgiVersion);

    public string? InstalledBgiVersion => BgiVersionResolver.FromExecutable(_config?.BgiPath) ?? ResolveLocalBgiVersion();

    public string? AvailableBgiUpdateSourceId => RemoteUpdateAvailable ? _startupBgiUpdateSourceId : null;

    public void NotifyRemoteUpdateStateChanged()
    {
        OnPropertyChanged(nameof(RemoteUpdateAvailable));
        OnPropertyChanged(nameof(InstalledBgiVersion));
    }

    /// <summary>每次启动只调用一次；运行中勾选设置也会单独检查一次。</summary>
    internal Task CheckForBgiUpdateOnStartupAsync()
    {
        if (_startupBgiUpdateAttempted) return Task.CompletedTask;
        _startupBgiUpdateAttempted = true;
        return CheckBgiUpdateAsync();
    }

    private async Task CheckBgiUpdateAsync()
    {
        if (_disposing || _startupBgiUpdateRequest != null || _config is not { CheckBgiUpdatesOnStartup: true } config) return;

        using var cancellation = new CancellationTokenSource();
        _startupBgiUpdateRequest = cancellation;
        try
        {
            var source = BgiUpdateSources.SelectStartupSource(config);
            var result = await BgiRemoteUpdateService.FetchSourceAsync(source, cancellation.Token);
            if (!ReferenceEquals(_startupBgiUpdateRequest, cancellation) || cancellation.IsCancellationRequested
                || _disposing || !CheckBgiUpdatesOnStartup) return;
            _startupBgiUpdate = result.Packages.FirstOrDefault();
            _startupBgiUpdateSourceId = source.Id;
            NotifyRemoteUpdateStateChanged();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_disposing && ReferenceEquals(_startupBgiUpdateRequest, cancellation)) AddLog($"[更新] 更新检查未完成：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_startupBgiUpdateRequest, cancellation)) _startupBgiUpdateRequest = null;
        }
    }

    /// <summary>
    /// 打开"更新BGI"弹窗（成员卡 UID 右侧版本徽章点击）。
    /// 监控端上的同 UID 卡片指向执行端，不能把它当成本机安装。
    /// </summary>
    private void OnOpenUpdateBgi(object? parameter)
    {
        if (!CanEditConfiguration) { AddLog(ConfigTransferBlockedMessage); return; }
        var member = parameter as MemberViewModel;
        if (member is { IsActiveRoomMember: false } or { IsReadOnlyView: true }) return;
        var window = new UpdateBgiWindow(this, member) { Owner = Application.Current.MainWindow };
        window.ShowDialog();
    }

    /// <summary>配置落盘（"更新BGI"弹窗持久化包目录/排除目录/备份勾选用）。失败仅记日志，不打断弹窗流程。</summary>
    public void SaveConfigToDisk()
    {
        if (_config == null) return;
        try
        {
            _configManager?.Save(_config);
        }
        catch (Exception ex)
        {
            AddLog($"保存配置失败: {ex.Message}");
        }
    }

    /// <summary>解析本机 BGI 版本号（执行端快照优先，未运行回退读 BgiPath 的 ProductVersion）。
    /// "更新BGI"弹窗首行与更新完成后刷新用。</summary>
    public string? ResolveLocalBgiVersion()
        => BgiVersionResolver.Resolve(_externalClient?.BgiVersion, _config?.BgiPath);

    /// <summary>
    /// 确保本机 BGI 可用（远程编辑开窗前置）：BGI 未运行时按配置路径自动拉起，
    /// 并轮询等待 IPC 管道就绪（最长 90 秒，BGI 冷启动可能较慢）。返回 true = IPC 已可连接。
    /// 监控模式下无 _processMonitor/_commandExecutor，直接按配置的 BgiPath 启动，不依赖模式。
    /// </summary>
    private async Task<bool> EnsureLocalBgiReadyAsync()
    {
        try
        {
            if (BgiProcessMonitor.GetCurrentSessionBgiProcesses().Length == 0)
            {
                var bgiPath = _config?.BgiPath;
                if (string.IsNullOrEmpty(bgiPath) || !File.Exists(bgiPath))
                {
                    AddLog("无法自动启动 BGI：未配置 BGI 路径或文件不存在（请先在设置中配置 BGI 路径）");
                    return false;
                }
                if (_processMonitor != null)
                {
                    // 执行模式：走标准启动路径（含启动探针日志与 OnBgiStarted 事件）
                    if (!_processMonitor.RestartBgi()) return false;
                }
                else
                {
                    if (!BgiPackageUpdateService.TryLaunchWhileNotInstalling(bgiPath, () => Process.Start(new ProcessStartInfo
                    {
                        FileName = bgiPath,
                        UseShellExecute = true
                    }))) return false;
                }
                AddLog("已自动启动 BGI，等待其就绪...");
            }

            // 轮询等待 IPC 就绪（进程可能刚拉起，管道尚未监听）
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var ipc = CreateConfiguredIpcClient();
                    await ipc.ConnectAsync(3000);
                    return true;
                }
                catch
                {
                    await Task.Delay(2000);
                }
            }
            AddLog("等待本机 BGI IPC 就绪超时（90 秒）");
            return false;
        }
        catch (Exception ex)
        {
            AddLog($"自动启动 BGI 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 处理 remote_config.pull：对方请求拉取本机某个配置组。
    /// IPC config.pull_group → 回 remote_config.data（Target=[对方 UID]，CommandId 原样，Params 全 string）。
    /// </summary>
    private async Task<RemoteCommand> HandleRemoteConfigPullAsync(RemoteCommand cmd)
    {
        var groupName = GetRemoteParam(cmd.Params, "groupName") ?? "";
        var ok = "false";
        string? error = null;
        string? packageJson = null;

        try
        {
            // [切片4] ext.config.pullGroup 优先（长连接），v2 config.pull_group 短连接兜底
            var resp = await SendConfigBgiIpcAsync("config.pull_group", JsonSerializer.Serialize(new { groupName }));
            if (resp is { Success: true } && !string.IsNullOrEmpty(resp.Data))
            {
                using var doc = JsonDocument.Parse(resp.Data);
                if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True
                    && doc.RootElement.TryGetProperty("package", out var pkgEl) && pkgEl.ValueKind == JsonValueKind.Object)
                {
                    ok = "true";
                    packageJson = pkgEl.GetRawText();
                }
                else if (doc.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                {
                    error = errEl.GetString() ?? "未知错误";
                }
                else
                {
                    error = "BGI 返回数据格式不完整";
                }
            }
            else
            {
                error = resp?.ErrorMessage ?? "BGI 未返回数据";
            }
        }
        catch (Exception ex)
        {
            error = $"本机 BGI IPC 不可用: {ex.Message}";
        }

        AddLog(ok == "true"
            ? $"已将配置组「{groupName}」的配置发送给 {cmd.Sender}"
            : $"远程拉取配置组「{groupName}」失败（来自 {cmd.Sender}）: {error}");

        var replyParams = ok == "true"
            ? new Dictionary<string, object> { ["ok"] = "true", ["packageJson"] = packageJson! }
            : new Dictionary<string, object> { ["ok"] = "false", ["error"] = error ?? "未知错误" };
        var reply = new RemoteCommand
        {
            Cmd = "remote_config.data",
            Sender = _config?.PlayerName ?? "",
            SenderUid = _config?.PlayerUid ?? "",
            Target = [cmd.SenderUid],
            CommandId = cmd.CommandId,
            Params = replyParams
        };
        return reply;
    }

    /// <summary>
    /// 处理 remote_config.push：对方回传编辑后的配置。
    /// IPC config.apply_group → 回 remote_config.push_result（ok/message 全 string）。
    /// </summary>
    private async Task<RemoteCommand> HandleRemoteConfigPushAsync(RemoteCommand cmd)
    {
        var groupName = GetRemoteParam(cmd.Params, "groupName") ?? "";

        // 组装 IPC payload：可选字段仅在有值时携带
        var payloadDict = new Dictionary<string, string>
        {
            ["groupName"] = groupName,
            ["baseMd5"] = GetRemoteParam(cmd.Params, "baseMd5") ?? ""
        };
        foreach (var key in new[] { "scriptGroupConfigJson", "soloTaskName", "soloTaskSettingsJson" })
        {
            var v = GetRemoteParam(cmd.Params, key);
            if (!string.IsNullOrEmpty(v)) payloadDict[key] = v;
        }

        // [R2.2] 携带修订号 → 透传并声明整组写入合同（BGI 侧强制校验；旧 BGI 忽略未知字段，行为不变）
        var expectedRevision = GetRemoteParam(cmd.Params, "expectedConfigRevision");
        if (!string.IsNullOrEmpty(expectedRevision))
        {
            payloadDict["expectedConfigRevision"] = expectedRevision;
            payloadDict["configWriteContract"] = "1";
        }

        var ok = "false";
        string message;
        string? appliedRevision = null;
        try
        {
            // [切片4] ext.config.applyGroup 优先（长连接），v2 config.apply_group 短连接兜底
            var resp = await SendConfigBgiIpcAsync("config.apply_group", JsonSerializer.Serialize(payloadDict));
            if (resp is { Success: true } && !string.IsNullOrEmpty(resp.Data))
            {
                using var doc = JsonDocument.Parse(resp.Data);
                ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True
                    ? "true" : "false";
                message = doc.RootElement.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
                    ? msgEl.GetString() ?? "" : "";
                // [R2.2] 写后真实修订随回执返回，供监控端链式发起 revision 守卫的后续操作
                if (doc.RootElement.TryGetProperty("configRevision", out var revEl) && revEl.ValueKind == JsonValueKind.String)
                {
                    appliedRevision = revEl.GetString();
                }
            }
            else
            {
                message = resp?.ErrorMessage ?? "BGI 未返回结果";
            }
        }
        catch (Exception ex)
        {
            message = $"本机 BGI IPC 不可用: {ex.Message}";
        }

        AddLog(ok == "true"
            ? $"收到 {cmd.Sender} 远程修改的配置组「{groupName}」，已应用。{message}"
            : $"收到 {cmd.Sender} 远程修改的配置组「{groupName}」，应用失败：{message}");

        var reply = new RemoteCommand
        {
            Cmd = "remote_config.push_result",
            Sender = _config?.PlayerName ?? "",
            SenderUid = _config?.PlayerUid ?? "",
            Target = [cmd.SenderUid],
            CommandId = cmd.CommandId,
            Params = appliedRevision != null
                ? new Dictionary<string, object> { ["ok"] = ok, ["message"] = message, ["configRevision"] = appliedRevision }
                : new Dictionary<string, object> { ["ok"] = ok, ["message"] = message }
        };
        return reply;
    }

    /// <summary>
    /// 从 RemoteCommand.Params 安全取出字符串值。
    /// SignalR 反序列化后 value 可能是 string 或 JsonElement，需分别处理（同 CommandExecutor.GetStringParam）。
    /// </summary>
    private static string? GetRemoteParam(Dictionary<string, object>? dict, string key)
    {
        if (dict == null || !dict.TryGetValue(key, out var val) || val == null) return null;
        if (val is string s) return s;
        if (val is JsonElement je)
        {
            return je.ValueKind == JsonValueKind.String ? je.GetString() : je.ToString();
        }
        return val.ToString();
    }

    /// <summary>
    /// 处理 task_policy.pull：读取本机完成后动作；成员卡定向读取同时回传本房间的团购等待期间任务。
    /// 回 task_policy.data（Params 全 string）。
    /// </summary>
    internal async Task<RemoteCommand?> HandleTaskPolicyPullAsync(RemoteCommand cmd)
    {
        MemberBindingTarget? binding;
        try { binding = VerifyMemberBindingTarget(cmd, requireProfile: false); }
        catch (InvalidOperationException ex)
        {
            return TaskPolicyReply(cmd, "task_policy.data", new() { ["ok"] = "false", ["message"] = ex.Message });
        }
        if (GetRemoteParam(cmd.Params, "cancelCatalogRefresh") is { Length: > 0 } cancelledId)
        {
            CancelCompletionCatalogRefresh(cmd.SenderUid, cancelledId);
            return null;
        }
        var policySnapshot = SnapshotOnlineHoeingPolicy();
        var replyParams = CompletionPolicyFields.Parameters(policySnapshot);
        var readPurchaseBulkRoute = GetRemoteParam(cmd.Params, TaskPolicySyncService.ReadPurchaseBulkRouteField) == "true";
        // 只在明确寻址到本执行端、首次读取或保存前复核时返回可选去向；不发送档案密码或本机路径。
        if ((binding != null || readPurchaseBulkRoute) && GetRemoteParam(cmd.Params, "catalogType") == null)
        {
            if (binding != null)
                replyParams[MemberBindingTarget.ChoicesField] = JsonSerializer.Serialize(RoomSwitchCompletion.Choices(_config!, binding.ProfileId));
            if (_config?.ActiveRoomProfile is { } profile)
            {
                replyParams[TaskPolicySyncService.PurchaseWaitingTaskField] = JsonSerializer.Serialize(profile.ArtifactsPurchaseWaitingTask);
                replyParams["artifactsPurchaseGroup"] = ArtifactsPurchaseBinding.FindGroup(_config.OnlineHoeingGroupNames,
                    _config.OnlineHoeingGroupTypes, LatestLocalStatus?.ConfigGroupTasksWithStatus, profile.ArtifactsPurchaseGroup) ?? "";
            }
        }
        if (policySnapshot.RoomSwitch != null)
            replyParams["roomSwitchDescription"] = CoordinatedCompletionAction.FromSettings(policySnapshot, _config).Description;
        replyParams["ok"] = "true"; // 配置快照读取成功；目录是否就绪仅由 catalog.Target/Error 表达。
        if (readPurchaseBulkRoute && GetRemoteParam(cmd.Params, "catalogType") == null && _config is { ObserverMode: false } executionConfig)
        {
            // 只在人工团购确认窗口读取执行端的当日记录；不启动 BGI，也不使用之前团购报名中的A/B缓存。
            var identity = MemberBindingTarget.ForExecutor(executionConfig);
            replyParams[TaskPolicySyncService.PurchaseBulkRouteField] = await ReadTodayPurchaseBulkRouteAsync(executionConfig.PlayerUid) ?? "";
            if (_config is not { ObserverMode: false } current || MemberBindingTarget.ForExecutor(current) != identity)
                return TaskPolicyReply(cmd, "task_policy.data", new() { ["ok"] = "false", ["message"] = "读取期间执行端或房间已变化。" });
            replyParams[TaskPolicySyncService.PurchaseCompletionDescriptionField] = ArtifactsPurchaseBinding.CompletionDescription(CoordinatedCompletionAction.FromSettings(policySnapshot, executionConfig));
            return TaskPolicyReply(cmd, "task_policy.data", replyParams, binding);
        }
        if (binding != null && GetRemoteParam(cmd.Params, "catalogType") == null
            && GetRemoteParam(cmd.Params, "memberBindingSettingsOnly") == "true")
            return TaskPolicyReply(cmd, "task_policy.data", replyParams, binding); // 打开绑定和保存前复核不必等待旧任务的 BGI 目录。
        var catalogType = GetRemoteParam(cmd.Params, "catalogType") ?? _config?.OnlineHoeingSpecifiedTaskType ?? "group";
        var catalogName = GetRemoteParam(cmd.Params, "catalogName") ?? _config?.OnlineHoeingSpecifiedTaskName ?? "";
        var catalogWorkflowId = GetRemoteParam(cmd.Params, "catalogWorkflowId") ?? _config?.OnlineHoeingSpecifiedWorkflowId ?? "";
        CompletionTargetCatalog catalog;
        if (GetRemoteParam(cmd.Params, "ensureBgiReady") == "true" && catalogType is ("group" or "onedragon"))
        {
            using var cancellation = new CancellationTokenSource();
            var key = (cmd.SenderUid, cmd.CommandId);
            if (!TryRegisterCompletionCatalogRefresh(key, cancellation))
                catalog = new([], null, "该目录刷新请求正在执行，请等待原请求结果。");
            else
            {
                try
                {
                    catalog = cmd.ExpiresAtUtc <= DateTimeOffset.UtcNow
                        ? new([], null, "目录刷新请求已过期，未启动 BGI。")
                        : await RefreshCompletionCatalogAsync(catalogType, catalogName, catalogWorkflowId, cancellation.Token, cmd.ExpiresAtUtc);
                }
                finally { _completionCatalogRefreshes.TryRemove(key, out _); }
            }
        }
        else
            catalog = await GetCompletionTargetCatalogService().LoadAsync(catalogType, catalogName, catalogWorkflowId);
        if (binding != null && (_config is not { ObserverMode: false } owner || MemberBindingTarget.ForExecutor(owner) != binding))
            return TaskPolicyReply(cmd, "task_policy.data", new() { ["ok"] = "false", ["message"] = "读取期间执行端或房间已变化，请重新打开绑定。" });
        replyParams["catalog"] = JsonSerializer.Serialize(catalog);
        return TaskPolicyReply(cmd, "task_policy.data", replyParams, binding);
    }

    private MemberBindingTarget? VerifyMemberBindingTarget(RemoteCommand cmd, bool requireProfile)
    {
        if (cmd.Params?.ContainsKey(MemberBindingTarget.VersionField) != true) return null;
        var binding = _config is { ObserverMode: false } config ? MemberBindingTarget.ForExecutor(config) : null;
        return binding?.AcceptsRequest(cmd, requireProfile) == true ? binding
            : throw new InvalidOperationException("成员的执行端或来源房间已变化，请重新打开绑定。");
    }

    private RemoteCommand TaskPolicyReply(RemoteCommand request, string kind, Dictionary<string, object> fields,
        MemberBindingTarget? binding = null)
    {
        var reply = new RemoteCommand
        {
            Cmd = kind, RoomCode = request.RoomCode, Sender = _config?.PlayerName ?? "", SenderUid = _config?.PlayerUid ?? "",
            Target = [request.SenderUid], CommandId = request.CommandId, Params = fields
        };
        if (binding == null && request.Params?.ContainsKey(MemberBindingTarget.VersionField) == true && _config is { } owner)
            binding = MemberBindingTarget.ForExecutor(owner); // 拒绝也只标记实际执行端，绝不回显请求中未经确认的身份。
        binding?.StampReply(reply);
        return reply;
    }

    /// <summary>
    /// 处理 task_policy.push：保存本房间已编辑的完成后动作及/或团购等待期间任务。
    /// 回 task_policy.push_result（ok/message 全 string）。
    /// </summary>
    internal async Task<RemoteCommand> HandleTaskPolicyPushAsync(RemoteCommand cmd)
    {
        var ok = false;
        var message = "无可应用字段（参数为空或非法）";
        var version = GetRemoteParam(cmd.Params, "completionStartVersion");
        var editsWaiting = cmd.Params?.ContainsKey(TaskPolicySyncService.PurchaseWaitingTaskField) == true;
        var editsCompletion = !editsWaiting || cmd.Params?.ContainsKey("policy") == true;
        MemberBindingTarget? binding = null;
        try
        {
            var baseline = CaptureOnlineHoeingEdit();
            binding = VerifyMemberBindingTarget(cmd, requireProfile: true);
            var current = baseline.Completion;
            var policy = GetRemoteParam(cmd.Params, "policy");
            var type = GetRemoteParam(cmd.Params, "specifiedType");
            var name = GetRemoteParam(cmd.Params, "specifiedName");
            if (_config == null || _configManager == null || _config.ObserverMode)
                throw new InvalidOperationException("本机执行端配置存储未就绪。");
            if (editsCompletion && policy is not ("resume" or "stop" or "runSpecified" or "switchRoom")) throw new InvalidOperationException("未知完成后动作。");
            var expectedRevision = GetRemoteParam(cmd.Params, "expectedCompletionRevision");
            if (policy == "switchRoom" && (binding == null || version != CompletionTargetCatalogService.Version || string.IsNullOrEmpty(expectedRevision)))
                throw new InvalidOperationException("请先从此成员的执行端重新读取房间和完成动作，再保存切房设置。");
            if (editsWaiting && (binding == null || _config.ActiveRoomProfile == null
                || version != CompletionTargetCatalogService.Version || string.IsNullOrEmpty(expectedRevision)))
                throw new InvalidOperationException("请先读取本执行端的来源房间及等待期间任务，再保存设置。");
            var before = CompletionPolicyFields.Parameters(current);
            if (editsWaiting) before[TaskPolicySyncService.PurchaseWaitingTaskField] = baseline.PurchaseWaitingTaskJson;
            if ((editsCompletion && current.RoomSwitch != null || expectedRevision != null) &&
                expectedRevision != TaskPolicySyncService.CompletionEditRevision(key => before.GetValueOrDefault(key)?.ToString(), editsCompletion, editsWaiting))
                throw new InvalidOperationException(editsWaiting ? "等待期间任务或完成动作已变化，请重新读取后保存。"
                    : "完成动作已变化或未经确认，请重新读取后保存。");
            TaskConflictPolicySettings? candidate = null;
            if (editsCompletion)
            {
                if (type is not ("group" or "onedragon" or "workflow") || name == null) throw new InvalidOperationException("指定任务类型或名称不合法。");
                if (!int.TryParse(GetRemoteParam(cmd.Params, "specifiedPriority"), System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var priority)) throw new InvalidOperationException("任务优先级必须是 32 位整数。");
                if (version != null && version != "1") throw new InvalidOperationException("不支持的执行起点协议版本。");
                var fields = new[] { "specifiedStartMode", "specifiedStartTaskId", "specifiedStartTaskName", "specifiedConfigRevision", "specifiedWorkflowId" };
                if (version == "1" && fields.Any(f => GetRemoteParam(cmd.Params, f) == null)) throw new InvalidOperationException("执行起点参数不完整，未保存任何字段。");
                if (version == null && (type == "workflow" || current.SpecifiedStartMode != "default" || current.SpecifiedTaskType == "workflow"
                        || fields.Any(f => GetRemoteParam(cmd.Params, f) != null)))
                    throw new InvalidOperationException("旧端不支持计划表或执行起点，请升级后重试。");
                candidate = new TaskConflictPolicySettings
                {
                    Policy = PolicyFromString(policy), RoomSwitch = CompletionPolicyFields.RoomSwitchFromParameters(k => GetRemoteParam(cmd.Params, k)),
                    SpecifiedTaskType = type, SpecifiedTaskName = name, SpecifiedTaskPriority = priority,
                    SpecifiedStartMode = GetRemoteParam(cmd.Params, "specifiedStartMode") ?? "default",
                    SpecifiedStartTaskId = GetRemoteParam(cmd.Params, "specifiedStartTaskId") ?? "",
                    SpecifiedStartTaskName = GetRemoteParam(cmd.Params, "specifiedStartTaskName") ?? "",
                    SpecifiedConfigRevision = GetRemoteParam(cmd.Params, "specifiedConfigRevision") ?? "",
                    SpecifiedWorkflowId = GetRemoteParam(cmd.Params, "specifiedWorkflowId") ?? ""
                };
                if (candidate.SpecifiedStartMode is not ("default" or "beginning" or "node"))
                    throw new InvalidOperationException("未知执行起点。");
                if (candidate.HasSpecifiedTask && version == CompletionTargetCatalogService.Version
                    && candidate.SpecifiedStartMode is not ("beginning" or "node"))
                    throw new InvalidOperationException("新设置必须明确选择从头或从某个任务开始。");
                if (CompletionPolicyFields.ValidateRoomSwitch(_config, baseline.ProfileId, candidate) is { } roomError)
                    throw new InvalidOperationException(roomError);
                // 仅指定任务查执行端目录；切房后待命/直接上线不依赖 BGI 任务，也不触发启动。
                var validation = candidate.HasSpecifiedTask ? await GetCompletionTargetCatalogService().ValidateAsync(
                    candidate.RoomSwitch == null ? candidate : candidate.PostSwitchTask()) : null;
                if (validation != null) throw new InvalidOperationException(validation);
            }
            TaskConflictPolicySettings? purchaseWaitingTask = null;
            if (editsWaiting)
            {
                purchaseWaitingTask = JsonSerializer.Deserialize<TaskConflictPolicySettings>(GetRemoteParam(cmd.Params, TaskPolicySyncService.PurchaseWaitingTaskField) ?? "null");
                if (purchaseWaitingTask == null || purchaseWaitingTask.RoomSwitch != null
                    || purchaseWaitingTask.Policy is not (TaskConflictPolicy.Stop or TaskConflictPolicy.RunSpecified))
                    throw new InvalidOperationException("未知团购等待期间任务设置。");
                if (purchaseWaitingTask.Policy == TaskConflictPolicy.RunSpecified)
                {
                    if (purchaseWaitingTask.SpecifiedStartMode is not ("beginning" or "node"))
                        throw new InvalidOperationException("等待期间任务必须明确选择执行起点。");
                    if (await GetCompletionTargetCatalogService().ValidateAsync(purchaseWaitingTask) is { } waitingError)
                        throw new InvalidOperationException(waitingError);
                }
            }
            List<string>? names = null, types = null;
            var bindingRevision = GetRemoteParam(cmd.Params, "expectedBindingRevision");
            if (cmd.Params?.ContainsKey("memberBindingNames") == true || cmd.Params?.ContainsKey("memberBindingTypes") == true || bindingRevision != null)
            {
                if (binding == null || string.IsNullOrWhiteSpace(bindingRevision) || string.IsNullOrWhiteSpace(expectedRevision))
                    throw new InvalidOperationException("未确认原绑定及完成动作版本，未保存任何字段。");
                names = JsonSerializer.Deserialize<List<string>>(GetRemoteParam(cmd.Params, "memberBindingNames") ?? "null");
                types = JsonSerializer.Deserialize<List<string>>(GetRemoteParam(cmd.Params, "memberBindingTypes") ?? "null");
                var layout = OnlineHoeingBindingValidator.Validate(names, types);
                if (!layout.IsValid || types == null || types.Count != names?.Count)
                    throw new InvalidOperationException("绑定名单或类型无效，未保存任何字段。" + string.Join("；", layout.Errors));
            }
            SaveOnlineHoeingRoomFields(names, types, candidate, baseline, expectedBindingRevision: bindingRevision,
                purchaseWaitingTask: purchaseWaitingTask);
            ok = true;
            message = editsWaiting ? "已应用狗粮团购" + (editsCompletion ? "完成后动作及" : "") + "等待期间任务（已持久化）"
                : "已应用上线锄地完成后动作（已持久化）";
            _ = ReportStatusAsync();
        }
        catch (Exception ex) { message = ex.Message; }
        AddLog($"收到 {cmd.Sender} 远程修改任务策略：{message}");

        var saved = ok ? CaptureOnlineHoeingEdit() : null;
        var result = saved != null ? CompletionPolicyFields.Parameters(saved.Completion)
            : new Dictionary<string, object> { ["completionStartVersion"] = CompletionTargetCatalogService.Version };
        if (saved != null && editsWaiting)
            result[TaskPolicySyncService.PurchaseWaitingTaskField] = saved.PurchaseWaitingTaskJson;
        if (saved != null && cmd.Params?.ContainsKey("memberBindingNames") == true)
        {
            result["memberBindingNames"] = JsonSerializer.Serialize(saved.Names);
            result["memberBindingTypes"] = JsonSerializer.Serialize(saved.Types);
        }
        result["ok"] = ok ? "true" : "false";
        result["message"] = message;
        return TaskPolicyReply(cmd, "task_policy.push_result", result, binding);
    }

    private void OnStop(object? parameter)
    {
        if (parameter is MemberViewModel other && IsOtherRoomCard(other))
        {
            var roomLabel = ResolveOtherRoomLabel(other.SourceRoomProfileId, other.RoomLabel);
            var (otherConfirmed, _, otherCloseBgi) = ShowStopStartConfirmDialogCore(
                "确认停止", $"停止「{roomLabel}」中 {other.PlayerName} 的当前执行、待执行任务和自动续跑？",
                showCloseBgi: true, showBroadcastAll: false);
            if (!otherConfirmed) return;
            var stopParams = new Dictionary<string, object> { ["stopScope"] = "all" };
            if (otherCloseBgi) stopParams["closeBgi"] = "true";
            _ = SendOtherRoomCardCommandAsync(other, "stop", stopParams,
                expiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(2),
                customLogMessage: $"已向「{roomLabel}」的 {other.PlayerName} 发送停止命令");
            return;
        }
        // 停止前弹窗确认，可选择是否发送给所有人执行（参考"清除上线"，见 ShowClearOnlineConfirmDialog）
        var (confirmed, broadcastAll, closeBgi) = ShowStopStartConfirmDialogCore("确认全部停止", "停止当前执行、待执行任务和自动续跑？", showCloseBgi: true);
        if (!confirmed) return; // 用户取消

        if (broadcastAll)
        {
            // 本机先执行；远端投递与本机停止并行，不以房间在线快照决定能否停止自己。
            _ = ExecuteUserStopAsync(null, broadcastAll: true, closeBgi: closeBgi);
            return;
        }

        if (parameter is MemberViewModel member)
        {
            _ = ExecuteUserStopAsync([member.PlayerUid], closeBgi: closeBgi);
        }
        else
        {
            _ = ExecuteUserStopAsync(GetSelectedTargets().Append(_config?.PlayerUid ?? "").ToList(), closeBgi: closeBgi);
        }
    }

    /// <summary>停止/启动 BGI 确认弹窗（深色鎏金主题，样式参考 ShowClearOnlineConfirmDialog）。
    /// 返回值：confirmed=是否确认，broadcastAll=是否发送给所有人执行。</summary>
    private (bool confirmed, bool broadcastAll) ShowStopStartConfirmDialog(string title, string message)
    {
        var (confirmed, broadcastAll, _) = ShowStopStartConfirmDialogCore(title, message, showCloseBgi: false);
        return (confirmed, broadcastAll);
    }

    private (bool confirmed, bool broadcastAll, bool closeBgi) ShowStopStartConfirmDialogCore(
        string title, string message, bool showCloseBgi, bool showBroadcastAll = true, bool fitMessage = false)
    {
        bool confirmed = false, broadcastAll = false, closeBgi = false;
        var window = new Window
        {
            Title = title,
            Width = fitMessage ? 420 : 330,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        MemberDialogTheme.Apply(window);
        if (fitMessage)
        {
            window.MaxHeight = Math.Max(240, SystemParameters.WorkArea.Height - 24);
            window.MinHeight = Math.Min(290, window.MaxHeight);
            QuickHoeingConfirmationWindow.FitToOwnerWorkArea(window);
        }
        var panel = new Grid { Margin = new Thickness(20) };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0 标题
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) }); // 1 间距
        panel.RowDefinitions.Add(new RowDefinition { Height = fitMessage ? new GridLength(1, GridUnitType.Star) : GridLength.Auto }); // 2 提示文字
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) }); // 3 间距
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 4 同步勾选框
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) }); // 5 按钮上方间距
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 6 按钮

        var titleLabel = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetRow(titleLabel, 0);
        panel.Children.Add(titleLabel);

        var tip = new TextBlock
        {
            Text = message,
            FontSize = 12,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xB1, 0xD4)),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        if (fitMessage)
        {
            tip.LineHeight = 20;
            var messageScroll = new ScrollViewer
            {
                Content = tip, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Grid.SetRow(messageScroll, 2);
            panel.Children.Add(messageScroll);
        }
        else
        {
            Grid.SetRow(tip, 2);
            panel.Children.Add(tip);
        }

        var syncCheckBox = new System.Windows.Controls.CheckBox
        {
            Content = "发送给所有人执行",
            FontSize = 12,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xB1, 0xD4)),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsChecked = false
        };
        syncCheckBox.Checked += (_, _) => broadcastAll = true;
        syncCheckBox.Unchecked += (_, _) => broadcastAll = false;
        var checkPanel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        if (showBroadcastAll)
        {
            checkPanel.Children.Add(syncCheckBox);
        }
        if (showCloseBgi)
        {
            var closeBgiCheckBox = new System.Windows.Controls.CheckBox
            {
                Content = "同时关闭 BGI",
                ToolTip = "停止任务后结束对应执行端的 BGI 进程（默认不勾选）",
                FontSize = 12,
                Margin = new Thickness(0, showBroadcastAll ? 6 : 0, 0, 0),
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xB1, 0xD4)),
                HorizontalAlignment = HorizontalAlignment.Left,
                IsChecked = false
            };
            closeBgiCheckBox.Checked += (_, _) => closeBgi = true;
            closeBgiCheckBox.Unchecked += (_, _) => closeBgi = false;
            checkPanel.Children.Add(closeBgiCheckBox);
        }
        Grid.SetRow(checkPanel, 4);
        panel.Children.Add(checkPanel);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        btnPanel.Children.Add(new Button
        {
            Content = "取消",
            Width = 80, Height = 30,
            Margin = new Thickness(0, 0, 10, 0),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)),
            BorderThickness = new Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)),
            Cursor = System.Windows.Input.Cursors.Hand
        });
        ((Button)btnPanel.Children[^1]).Click += (_, _) => window.Close();

        var okBtn = new Button
        {
            Content = "确定",
            Width = 80, Height = 30,
            FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        okBtn.Background = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        okBtn.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16));
        okBtn.Click += (_, _) =>
        {
            confirmed = true;
            window.Close();
        };
        btnPanel.Children.Add(okBtn);

        Grid.SetRow(btnPanel, 6);
        panel.Children.Add(btnPanel);

        window.Content = panel;
        window.ShowDialog();
        return (confirmed, broadcastAll, closeBgi);
    }

    /// <summary>统计不在线成员并弹窗提醒（缓存问题：离线成员收不到命令，可能使用过时数据）。
    /// 返回是否有在线成员可下发。</summary>
    private bool WarnOfflineMembers()
    {
        var offline = Members.Where(m => !m.Online).Select(m => m.PlayerName).ToList();
        if (offline.Count > 0)
        {
            var names = string.Join("、", offline);
            MessageBox.Show($"有 {offline.Count} 个成员不在线，命令可能因使用缓存数据而无法生效：\n{names}\n（不在线成员收不到命令）",
                "离线成员提醒", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        return Members.Any(m => m.Online);
    }

    private void OnStartBgi(object? parameter)
    {
        if (parameter is MemberViewModel other && IsOtherRoomCard(other))
        {
            var roomLabel = ResolveOtherRoomLabel(other.SourceRoomProfileId, other.RoomLabel);
            var (otherConfirmed, _, _) = ShowStopStartConfirmDialogCore(
                "确认启动 BGI", $"确定要启动「{roomLabel}」中 {other.PlayerName} 的 BGI 吗？",
                showCloseBgi: false, showBroadcastAll: false);
            if (!otherConfirmed) return;
            _ = SendOtherRoomCardCommandAsync(other, "start_bgi",
                customLogMessage: $"向「{roomLabel}」的 {other.PlayerName} 下发启动 BGI");
            return;
        }
        // 启动前弹窗确认，可选择是否发送给所有人执行（参考"清除上线"，见 ShowClearOnlineConfirmDialog）
        var (confirmed, broadcastAll) = ShowStopStartConfirmDialog("确认启动 BGI", "确定要启动 BGI 吗？");
        if (!confirmed) return; // 用户取消

        if (broadcastAll)
        {
            // 缓存问题：不在线成员收不到广播命令，弹窗提醒（缓存数据可能过时）
            if (!WarnOfflineMembers())
            {
                AddLog("没有在线成员，未发送启动命令");
                return;
            }
            // 发送给所有人执行：广播 Target=[*]（含本机，各自通过 OnRemoteCommand 执行）
            if (_signalRClient != null)
            {
                var cmd = new RemoteCommand
                {
                    Cmd = "start_bgi",
                    Sender = _config?.PlayerName ?? "",
                    SenderUid = _config?.PlayerUid ?? "",
                    Target = ["*"],
                    CommandId = "remote_" + DateTime.Now.Ticks
                };
                AddLog("已发送启动 BGI 命令给所有成员");
                _ = _signalRClient.SendRemoteCommandAsync(cmd);
            }
            else
            {
                AddLog("SignalR 未连接，无法发送启动 BGI 命令给所有成员");
            }
            return;
        }

        // 点别人：远程下发 start_bgi
        if (parameter is MemberViewModel member && member.PlayerUid != _config?.PlayerUid)
        {
            if (_signalRClient != null)
            {
                var cmd = new RemoteCommand
                {
                    Cmd = "start_bgi",
                    Sender = _config?.PlayerName ?? "",
                    SenderUid = _config?.PlayerUid ?? "",
                    Target = [member.PlayerUid],
                    CommandId = "remote_" + DateTime.Now.Ticks
                };
                AddLog($"向 {member.PlayerName} 下发启动 BGI");
                _ = _signalRClient.SendRemoteCommandAsync(cmd);
            }
            else
            {
                AddLog("SignalR 未连接，无法向下发启动 BGI 命令");
            }
            return;
        }

        // 点自己卡片（或未指定）：
        if (_config?.ObserverMode == true)
        {
            // 监控模式：无本地 BGI，通过 SignalR 只发给与自己同 UID 的执行端
            if (_signalRClient != null)
            {
                var cmd = new RemoteCommand
                {
                    Cmd = "start_bgi",
                    Sender = _config.PlayerName ?? "",
                    SenderUid = _config.PlayerUid,
                    Target = [_config.PlayerUid],
                    CommandId = "remote_" + DateTime.Now.Ticks
                };
                AddLog("监控模式: 向执行端下发启动 BGI");
                _ = _signalRClient.SendRemoteCommandAsync(cmd);
            }
            else
            {
                AddLog("SignalR 未连接，无法下发启动 BGI 命令");
            }
        }
        else
        {
            // 执行模式：本地启动本机 BGI
            _ = ExecuteLocalCommandAsync("start_bgi", null, null);
        }
    }

    private void OnExecuteHotkey(object? parameter)
    {
        if (parameter is MemberViewModel member && member.Hotkeys.Count > 0)
        {
            var selected = ShowHotkeySelectDialog(member.Hotkeys);
            if (!string.IsNullOrEmpty(selected))
            {
                if (IsOtherRoomCard(member))
                {
                    _ = SendOtherRoomCardCommandAsync(member, "hotkey_execute",
                        new Dictionary<string, object> { { "hotkeyConfigName", selected } });
                }
                else
                {
                    var args = new Dictionary<string, object> { ["hotkeyConfigName"] = selected };
                    if (selected == "SuspendHotkey" && IsArtifactsPurchaseRoom && _purchaseView is { } purchase)
                    {
                        var current = purchase.Members.FirstOrDefault(m => m.Uid == member.PlayerUid);
                        args["purchasePauseInstruction"] = current?.StartInstructionId ?? "";
                    }
                    _ = ExecuteLocalCommandAsync("hotkey_execute", args, [member.PlayerUid]);
                }
            }
        }
        else
        {
            AddLog("该成员没有可用的快捷键");
        }
    }

    private void OnCloseGame(object? parameter)
    {
        if (parameter is MemberViewModel member)
        {
            if (IsOtherRoomCard(member))
            {
                var roomLabel = ResolveOtherRoomLabel(member.SourceRoomProfileId, member.RoomLabel);
                var otherResult = MemberDialogTheme.ShowYesNo(Application.Current.MainWindow,
                    $"确定要关闭「{roomLabel}」中 {member.PlayerName} 的游戏吗？", "关闭游戏");
                if (otherResult == MessageBoxResult.Yes)
                {
                    _ = SendOtherRoomCardCommandAsync(member, "close_game");
                }
                return;
            }
            var result = MemberDialogTheme.ShowYesNo(Application.Current.MainWindow, "确定要关闭该成员的游戏吗？", "关闭游戏");
            if (result == MessageBoxResult.Yes)
            {
                _ = ExecuteLocalCommandAsync("close_game", null, [member.PlayerUid]);
            }
        }
    }

    /// <summary>显示该成员当天的上线消费记录（各自卡片只显示自己的）。</summary>
    private void OnShowOnlineHistory(object? parameter)
    {
        if (parameter is MemberViewModel member)
        {
            if (member.OnlineHistory == null || member.OnlineHistory.Count == 0)
            {
                ShowOnlineHistoryDialog("上线记录", "暂无上线记录", member);
                return;
            }

            // 格式化记录：上线方式 + 上线时间 + 消费时间
            var lines = member.OnlineHistory
                .OfType<System.Text.Json.JsonElement>()
                .Select(h =>
                {
                    var mode = h.TryGetProperty("mode", out var m) ? m.GetString() ?? "unknown" : "unknown";
                    var online = h.TryGetProperty("onlineTime", out var ot) ? ot.GetString() ?? "" : "";
                    var consume = h.TryGetProperty("consumeTime", out var ct) ? ct.GetString() ?? "" : "";
                    var modeText = mode == "scheduled" ? "定时" : mode == "command" ? "命令" : mode;
                    return $"· {modeText} 上线 {online} → 联机 {consume}";
                }).ToList();

            var content = lines.Count > 0 ? string.Join("\n", lines) : "暂无上线记录";
            // 若记录是匿名对象（非 JsonElement），兜底解析
            if (content == "暂无上线记录" && member.OnlineHistory.Count > 0)
            {
                var alt = member.OnlineHistory.Select(h => h.ToString()).ToList();
                content = string.Join("\n", alt);
            }
            ShowOnlineHistoryDialog("当天上线记录", content, member);
        }
    }

    /// <summary>打开定时上线设置弹窗（设定 HH:mm，保存到本地配置并重启定时器、立即上报）。</summary>
    private void OnScheduledOnline(object? parameter)
    {
        if (parameter is MemberViewModel other && IsOtherRoomCard(other))
        {
            var roomLabel = ResolveOtherRoomLabel(other.SourceRoomProfileId, other.RoomLabel);
            var (otherTime, _) = ShowScheduledOnlineTimeDialog(other.ScheduledOnlineTime ?? "", showSyncToAll: false);
            if (otherTime == null) return;
            _ = SendOtherRoomCardCommandAsync(other, "set_scheduled_online_time",
                new Dictionary<string, object> { { "scheduledOnlineTime", otherTime } },
                customLogMessage: string.IsNullOrEmpty(otherTime)
                    ? $"已向「{roomLabel}」的 {other.PlayerName} 下发清除定时上线"
                    : $"向「{roomLabel}」的 {other.PlayerName} 下发定时上线时间: {otherTime}");
            return;
        }
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null) return;
        if (_config == null) return;
        var targetMember = parameter as MemberViewModel;
        var isSelf = targetMember == null || targetMember.PlayerUid == _config.PlayerUid;

        // 弹窗选时间（self 和 remote 共享同一个弹窗）
        var (time, syncToAll) = ShowScheduledOnlineTimeDialog(isSelf ? _config.ScheduledOnlineTime : "");
        if (time == null) return; // 用户取消

        if (syncToAll)
        {
            // 同步给所有成员：先更新本地 config 与卡片，再发给房间内所有在线成员（含遥控器模式的执行端）
            ApplyScheduledOnlineTime(time);
            if (_signalRClient != null)
            {
                var cmd = new RemoteCommand
                {
                    Cmd = "set_scheduled_online_time",
                    Sender = _config.PlayerName ?? "",
                    SenderUid = _config.PlayerUid,
                    Target = ["*"],
                    CommandId = "local_" + DateTime.Now.Ticks,
                    Params = new Dictionary<string, object> { { "scheduledOnlineTime", time } }
                };
                AddLog(string.IsNullOrEmpty(time)
                    ? "已清除所有成员的定时上线（同步给所有成员）"
                    : $"已将定时上线时间 {time} 同步给所有成员");
                _ = _signalRClient.SendRemoteCommandAsync(cmd);
            }
        }
        else if (isSelf)
        {
            if (_config?.ObserverMode == true)
            {
                // 遥控器模式：先更新本地 config 与卡片，再发给执行端；
                // 否则本地 _config.ScheduledOnlineTime 保持旧值，OnPlayersUpdated 会用旧值覆盖广播的新时间
                ApplyScheduledOnlineTime(time);
                if (_signalRClient != null)
                {
                    var cmd = new RemoteCommand
                    {
                        Cmd = "set_scheduled_online_time",
                        Sender = _config.PlayerName ?? "",
                        SenderUid = _config.PlayerUid,
                        Target = [_config.PlayerUid],
                        CommandId = "local_" + DateTime.Now.Ticks,
                        Params = new Dictionary<string, object> { { "scheduledOnlineTime", time } }
                    };
                    AddLog($"遥控器模式: 向执行端下发定时上线时间: {time}");
                    _ = _signalRClient.SendRemoteCommandAsync(cmd);
                }
            }
            else
            {
                ApplyScheduledOnlineTime(time);
            }
        }
        else if (_signalRClient != null)
        {
            var cmd = new RemoteCommand
            {
                Cmd = "set_scheduled_online_time",
                Sender = _config.PlayerName ?? "",
                SenderUid = _config.PlayerUid,
                Target = [targetMember!.PlayerUid],
                CommandId = "local_" + DateTime.Now.Ticks,
                Params = new Dictionary<string, object> { { "scheduledOnlineTime", time } }
            };
            AddLog($"向 {targetMember.PlayerName} 下发定时上线时间: {time}");
            _ = _signalRClient.SendRemoteCommandAsync(cmd);
        }
    }

    /// <summary>重置状态：终止当前联机批次，并清理本机 BGI 接管票据/执行纪元。</summary>
    private async void OnResetState(object? parameter)
    {
        try { await ResetStateAsync(parameter); }
        catch (Exception ex)
        {
            // WPF 命令必须观察异常；服务端/本机/成员可能已部分执行，不能显示成功。
            try { AddLog("[状态重置] 未完全确认，保留当前现场并检查运行记录：" + ex); }
            catch { /* UI 正在关闭时，异常也不能再次逃逸到 DispatcherUnhandledException。 */ }
        }
    }

    private async Task ResetStateAsync(object? parameter)
    {
        if (parameter is MemberViewModel other && IsOtherRoomCard(other))
        {
            if (!TryGetOtherRoomSession(other, out var originalSession, out var roomLabel)) return;
            var (otherConfirmed, _, _, afterResetOnline) = ShowClearOnlineConfirmDialog(isSelf: false, resetState: true,
                showAllCheckbox: false, showOnlineAfterReset: true,
                customTip: $"将向「{roomLabel}」中的 {other.PlayerName} 发送单人状态重置请求（仅重置该成员，不影响当前登录房间与本机）。确定继续吗？");
            if (!otherConfirmed || !TryGetOtherRoomSession(other, out var currentSession, out _)
                || !ReferenceEquals(currentSession, originalSession)) return;
            await ResetOtherRoomCardStateAsync(other, afterResetOnline);
            return;
        }
        await ResetStateRequestAsync(parameter);
    }

    private async Task ResetStateRequestAsync(object? parameter)
    {
        if (_config == null) return;
        var targetMember = parameter as MemberViewModel;
        var isSelf = targetMember == null || targetMember.PlayerUid == _config.PlayerUid;
        var originalRoom = GetConfiguredResetRoom();
        var originalProfile = _config.ActiveRoomProfileId;
        var originalContext = CurrentControlContext();
        var purchaseReset = HasPurchaseResetContext;
        var potReset = IsPotRoom;
        var selfUid = _config.PlayerUid;
        var selectedUid = targetMember?.PlayerUid ?? selfUid;
        var observer = _config.ObserverMode == true;
        if (purchaseReset && observer)
        {
            if (_signalRClient is not { IsControlRoomReady: true } monitor)
            {
                AddLog("[状态重置] 监控端未连接目标团购房，请连接后选择重置范围");
                return;
            }
            await RefreshPurchaseMonitorRoomAsync(monitor, waitForCurrent: true);
            if (originalContext != CurrentControlContext() || !HasPurchaseResetContext || IsPurchaseViewHistorical)
            {
                AddLog("[状态重置] 目标团购房间角色尚未确认，请等待同步后重试");
                return;
            }
        }
        var (confirmed, resetAll, purchaseChoice, onlineAfterReset) = ShowClearOnlineConfirmDialog(isSelf, resetState: true,
            purchaseChoices: purchaseReset ? CapturePurchaseResetChoices(selectedUid) : null,
            showOnlineAfterReset: !IsStandaloneMode);
        if (!confirmed || originalRoom != GetConfiguredResetRoom() || originalProfile != _config.ActiveRoomProfileId
            || selfUid != _config.PlayerUid || observer != (_config.ObserverMode == true)
            || originalContext != CurrentControlContext() || purchaseReset != HasPurchaseResetContext || potReset != IsPotRoom) return;
        if (purchaseReset && (purchaseChoice == null || purchaseChoice.Targets.Length == 0
            || !CapturePurchaseResetChoices(selectedUid).Any(choice => choice.Scope == purchaseChoice.Scope
                && choice.Targets.ToHashSet(StringComparer.Ordinal).SetEquals(purchaseChoice.Targets))))
        {
            AddLog("[状态重置] 团购房间成员或角色已变化，请重新确认重置范围");
            return;
        }
        if (purchaseReset) resetAll = purchaseChoice!.Scope != "member";
        var requestedTargets = purchaseChoice?.Targets ?? (resetAll ? ["*"] : [selectedUid]);
        var resetLocal = IsExecutorMode && (purchaseReset ? requestedTargets.Contains(selfUid, StringComparer.Ordinal) : isSelf || resetAll);
        bool InOriginalRoom() => !_disposing && originalRoom == GetConfiguredResetRoom()
            && originalProfile == _config?.ActiveRoomProfileId && _config?.PlayerUid == selfUid
            && (_config.ObserverMode == true) == observer && (!purchaseReset || originalContext == CurrentControlContext());
        // 确认后立即撤回冲突的旧开锄，包括监控端仍在接续的请求。只串行刷新和授权。
        if (!purchaseReset) CancelBeginForReset(resetAll ? null : selectedUid);
        if (!purchaseReset) await _resetRequestGate.WaitAsync();
        using var admission = purchaseReset ? null : new ActionDisposable(() => _resetRequestGate.Release());
        if (!InOriginalRoom()) return;
        var cardResets = purchaseReset
            ? requestedTargets.Select(uid => BeginCardReset(originalProfile, uid)).ToArray()
            : [BeginCardReset(originalProfile, resetAll ? null : selectedUid)];
        using var cardReset = new ActionDisposable(() => { foreach (var card in cardResets) card.Dispose(); });
        if (resetLocal)
        {
            CancelWaitingAssistantRoomSwitch();
            CancelRoomOrchestrationPending("本机用户重置状态", revokeOnline: true);
        }
        var resetContext = CurrentControlContext();
        var resetRequestTime = System.Diagnostics.Stopwatch.GetTimestamp();
        var resetId = "reset_" + Guid.NewGuid().ToString("N");
        var ordinaryAll = resetAll && !purchaseReset && !IsPotRoom;
        IReadOnlyList<string>? roomTargets = null;
        IReadOnlyList<string>? confirmedPurchaseTargets = null;
        string? localBatchId = null;
        using var currentReset = purchaseReset ? TrackPurchaseReset(resetId, requestedTargets) : null;
        var expectedGeneration = 0;
        lock (_batchGate) expectedGeneration = _activeBatch?.Generation ?? 0;
        expectedGeneration = Math.Max(expectedGeneration, _intentLifecycle.LastProcessedAllReadyGeneration);
        string expectedBatchId;
        lock (_batchGate) expectedBatchId = _activeBatch?.Start?.BatchId ?? targetMember?.HoeingBatchId ?? "";
        if (!purchaseReset || resetLocal)
            AdvanceCoordinatedResetFence(expectedGeneration, resetContext);
        var serverResetGeneration = expectedGeneration;
        var serverResetConfirmed = false;
        bool waitingForMembers;
        lock (_resetAckGate) waitingForMembers = _pendingResetAcks.Count > 0;
        var purchaseLocalReset = purchaseReset && resetLocal
            ? RequestLocalExecutionResetAsync(resetId, expectedBatchId, expectedGeneration,
                explicitPurchaseReset: true, needsPurchaseServerReset: true, requestedAt: resetRequestTime, resetAll: resetAll,
                onlineAfterReset: onlineAfterReset)
            : null;

        // 先封住旧批次，再重建房间连接、接收完整成员状态；避免沿用失效身份发送重置。
        // 刷新失败也要继续本机清理，不能把断线变成无法重置本机的条件。
        // 仍有其他成员在本连接上回报时不要换掉回执通道。
        if (!IsStandaloneMode && !purchaseReset && !(waitingForMembers && _signalRClient?.IsControlRoomReady == true))
        {
            AddLog("[状态重置] 正在刷新房间连接和成员状态...");
            bool roomRefreshed;
            Interlocked.Exchange(ref _resetRoomRefreshRunning, 1);
            try { roomRefreshed = await RefreshAsync(); }
            finally { Interlocked.Exchange(ref _resetRoomRefreshRunning, 0); }
            AddLog(roomRefreshed
                ? "[状态重置] 房间状态已刷新，继续重置执行状态"
                : "[状态重置] 房间刷新未确认，将继续清理；服务端和远端结果以实际回执为准");
        }

        // 服务端先失效共享批次；即使后续某个助手没有响应，也不会继续被服务端批次推进。
        if (InOriginalRoom() && !IsStandaloneMode && _signalRClient is { } resetClient)
        {
            try
            {
                using var resetBudget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var ct = resetBudget.Token;
                if (ordinaryAll)
                {
                    // 授权、发送、等待共用一次快照。旧服务端也能按显式名单处理跨批次成员。
                    var snapshot = await resetClient.ReadRoomSnapshotAsync(ct);
                    if (snapshot is not { Full: true, Players: { } players })
                        throw new IOException("未取得本房成员快照");
                    roomTargets = players.Where(p => p.Online).Select(p => p.PlayerUid)
                        .Where(uid => !string.IsNullOrWhiteSpace(uid)).Distinct(StringComparer.Ordinal).ToArray();
                    if (roomTargets.Count == 0 && observer)
                    {
                        AddLog("[状态重置] 房间没有在线执行端，未发送重置");
                        return;
                    }
                    if (!observer && !roomTargets.Contains(selfUid)) roomTargets = [.. roomTargets, selfUid];
                }
                var current = await resetClient.GetCurrentCoordinatedBatchAsync(ct);
                if (!InOriginalRoom() || !ReferenceEquals(resetClient, _signalRClient))
                    throw new IOException("重置目标房间连接已变化");
                if (current != null) expectedBatchId = current.BatchId;
                var targets = purchaseReset ? CurrentPurchaseResetTargets(resetId) : roomTargets ?? requestedTargets;
                if (targets.Count == 0)
                {
                    if (purchaseLocalReset != null) await purchaseLocalReset;
                    return;
                }
                var reset = await resetClient.ResetCoordinatedBatchAsync(
                    resetId, targets,
                    expectedGeneration: current?.Generation,
                    expectedBatchId: current?.BatchId, ct: ct, onlineAfterReset: onlineAfterReset);
                if (reset.Reason == "stale_reset")
                {
                    if (!purchaseReset)
                    {
                        AddLog("[状态重置] 当前批次已改变，旧重置请求未执行；当前任务保持运行");
                        return;
                    }
                    throw new IOException("房间旧批次身份变化，本机团购重置将继续并补办原房登记");
                }
                if (!InOriginalRoom() || !ReferenceEquals(resetClient, _signalRClient) || reset.ResetId != resetId)
                    throw new IOException("重置回执所属房间或请求已变化");
                serverResetConfirmed = true;
                if (onlineAfterReset && !reset.OnlineAfterReset)
                {
                    AddLog("[状态重置] 服务端未确认重置后上线选项，请核对协调服务端版本");
                    if (!purchaseReset) onlineAfterReset = false;
                }
                if (purchaseReset) confirmedPurchaseTargets = reset.TargetUids;
                localBatchId = ordinaryAll && current?.ParticipantUids.Contains(selfUid) != true ? "" : reset.BatchId;
                if (purchaseLocalReset != null && InOriginalRoom())
                    RecordPurchaseRoomResetConfirmed(resetId);
                serverResetGeneration = reset.Generation; // Forward the exact server grant, not a local high-water mark.
                expectedBatchId = reset.BatchId;
                if (!purchaseReset || purchaseLocalReset != null)
                    AdvanceCoordinatedResetFence(serverResetGeneration, resetContext);
                var missing = reset.MissingRegistrationUids.Count == 0
                    ? "无"
                    : string.Join(",", reset.MissingRegistrationUids);
                AddLog(reset.Found
                    ? $"[状态重置] 服务端已处理普通联机批次重置 resetId={resetId}，批次={reset.BatchId}，未登记成员={missing}"
                    : $"[状态重置] 服务端已处理目标就绪重置 resetId={resetId}，没有普通联机批次；团购轮次另行核对执行与退队");
            }
            catch (Exception ex)
            {
                AddLog($"[状态重置] 服务端批次失效未确认，将继续执行本地/远程清理：{ex.Message}");
            }
        }
        else
        {
            AddLog("[状态重置] SignalR 未连接，未能通知服务端；继续执行本地清理");
        }

        if (!InOriginalRoom())
        {
            if (purchaseLocalReset != null) await purchaseLocalReset;
            AddLog("[状态重置] 原房间或账号已切换，结束原房重置请求");
            return;
        }
        if (purchaseReset && !serverResetConfirmed && purchaseLocalReset == null)
        {
            // 团购房的实时命令必须有服务端授权。只补办原房、原目标，不向新连接盲发无授权命令。
            AddLog("[状态重置] 等待原团购房间连接恢复，将继续提交目标成员的重置请求");
            await RetryRemotePurchaseResetAsync(resetId, expectedBatchId, expectedGeneration, InOriginalRoom, onlineAfterReset);
            return;
        }
        if (!purchaseReset && onlineAfterReset && !serverResetConfirmed)
            AddLog("[状态重置] 服务端尚未确认原房间重置授权，本次仅清理，未安排自动上线");
        if (purchaseReset)
        {
            // 服务端已保存所选成员的授权；实时命令只发给本房当前在线的原目标，离线成员由服务端规则处理。
            var remaining = CurrentPurchaseResetTargets(resetId);
            var authorized = remaining.Intersect(confirmedPurchaseTargets ?? [], StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            var onlineTargets = Members.Where(m => m.Online && authorized.Contains(m.PlayerUid)
                    && (observer || m.PlayerUid != selfUid)).Select(m => m.PlayerUid).Distinct(StringComparer.Ordinal).ToArray();
            var remoteReset = serverResetConfirmed
                ? SendAndWaitResetAcksAsync(resetId, onlineTargets, serverResetGeneration, expectedBatchId)
                : Task.FromResult<IReadOnlyList<string>>(onlineTargets);
            var localResult = purchaseLocalReset == null ? null : await purchaseLocalReset;
            var missing = await remoteReset;
            if (serverResetConfirmed)
                AddLog($"[状态重置] 已受理{purchaseChoice!.Label}，在线复位结果："
                    + (localResult == null ? "" : localResult.Status == "success" ? "本机已复位；" : "本机未确认：" + localResult.Message + "；")
                    + (onlineTargets.Length == 0 ? "无在线远端目标" : missing.Count == 0 ? "在线远端已复位" : "未确认成员=" + string.Join(",", missing))
                    + "。离线成员按角色及原轮任务处理。");
            else AddLog("[状态重置] 本机复位结果：" + (localResult?.Message ?? "尚未确认") + "；等待原房服务端授权");
            return;
        }
        var remoteTargets = resetAll
            ? (roomTargets ?? Members.Where(m => m.Online).Select(m => m.PlayerUid).ToArray())
                .Where(uid => !string.IsNullOrWhiteSpace(uid) && (observer || uid != selfUid))
                .Distinct(StringComparer.Ordinal).ToArray()
            : !isSelf || observer ? new[] { selectedUid } : Array.Empty<string>();
        // 这里只等待房间授权。各端的实际复位和回执独立进行，后续人工命令可以立即接管。
        admission?.Dispose();
        if (!serverResetConfirmed && (observer || !isSelf && !resetAll))
        {
            AddLog("[状态重置] 未取得原房间授权，未向远端发送重置");
            return;
        }

        if (resetAll)
        {
            AddLog("[状态重置] 正在并行恢复本机和所有在线成员的执行环境");
            // 所有人包含本机，与从哪张成员卡进入无关；不让一个成员的冷启动拖住其他成员。
            if (ordinaryAll) cardReset.Dispose();
            async Task<CommandResult> ResetSelfAsync()
            {
                if (observer) return new() { Status = "success", Message = "监控端无需本机复位" };
                using var localCard = ordinaryAll ? BeginCardReset(originalProfile, selfUid) : null;
                return await RequestLocalExecutionResetAsync(resetId, localBatchId ?? expectedBatchId, serverResetGeneration,
                    requestedAt: resetRequestTime, onlineAfterReset: onlineAfterReset && serverResetConfirmed);
            }
            var localReset = ResetSelfAsync();
            var remoteReset = serverResetConfirmed && _signalRClient != null
                ? SendAndWaitResetAcksAsync(resetId, remoteTargets, serverResetGeneration, expectedBatchId)
                : Task.FromResult<IReadOnlyList<string>>(remoteTargets);
            var localResult = await localReset;
            var missing = await remoteReset;
            AddLog(serverResetConfirmed && localResult.Status == "success" && missing.Count == 0
                ? "[状态重置] 所有在线执行端已恢复，可以重新发起联机锄地"
                : "[状态重置] 尚有恢复未完成：服务端="
                    + (serverResetConfirmed ? "已处理" : "未连接或未确认") + "；本机="
                    + (localResult.Status == "success" ? "已恢复" : localResult.Message)
                    + (missing.Count == 0 ? "" : "；未确认成员=" + string.Join(",", missing)));
            return;
        }

        if (isSelf)
        {
            if (_config.ObserverMode == true)
            {
                if (_signalRClient != null)
                {
                    var missing = await SendAndWaitResetAcksAsync(resetId, remoteTargets, serverResetGeneration, expectedBatchId);
                    if (missing.Count > 0) AddLog("[状态重置] 远端执行端未确认：" + string.Join(",", missing));
                }
                else
                    AddLog("[状态重置] 遥控器未连接，无法通知对应执行端");
            }
            else
            {
                await RequestLocalExecutionResetAsync(resetId, expectedBatchId, serverResetGeneration, requestedAt: resetRequestTime, onlineAfterReset: onlineAfterReset && serverResetConfirmed);
            }
        }
        else if (_signalRClient != null)
        {
            var missing = await SendAndWaitResetAcksAsync(resetId, remoteTargets, serverResetGeneration, expectedBatchId);
            AddLog(missing.Count == 0
                ? $"[状态重置] {targetMember!.PlayerName} 已完成全局复位"
                : $"[状态重置] {targetMember!.PlayerName} 未确认复位");
        }
    }

    private async Task<IReadOnlyList<string>> SendAndWaitResetAcksAsync(string resetId,
        IReadOnlyList<string> targets, int generation, string? batchId)
    {
        if (targets.Count == 0) return [];
        if (_signalRClient is not { IsControlRoomReady: true } client || _config == null) return targets;
        var profile = _config.ActiveRoomProfileId;
        RegisterResetAckWaiters(resetId, targets);
        void OnDelivery(string id, int count, string[]? delivered, string message)
        {
            // 服务器返回的是投递结果。只有执行端自身的 ack 可以报告执行成功。
            if (id != resetId || delivered == null && count != 0) return;
            lock (_resetAckGate)
                foreach (var uid in targets)
                    if (delivered?.Contains(uid, StringComparer.Ordinal) != true
                        && _pendingResetAcks.TryGetValue($"{id}\0{uid}", out var waiter))
                        waiter.TrySetResult(new() { Status = "failed", ErrorCode = "reset_not_delivered",
                            Message = string.IsNullOrEmpty(message) ? "服务器未确认投递重置" : message });
        }
        async Task TrackCardAsync(string uid)
        {
            using var card = BeginCardReset(profile, uid);
            Task<CommandResult> pending;
            lock (_resetAckGate) pending = _pendingResetAcks[$"{resetId}\0{uid}"].Task;
            await pending;
        }
        var cards = Task.WhenAll(targets.Select(TrackCardAsync));
        client.OnCommandDelivery += OnDelivery;
        try
        {
            await SendResetStateCommandAsync(client, resetId, targets, generation, batchId);
            return await WaitForResetAcksAsync(resetId, targets);
        }
        catch (Exception ex)
        {
            AddLog("[状态重置] 成员复位命令发送或回执未确认：" + ex.Message);
            return targets.Distinct(StringComparer.Ordinal).ToArray();
        }
        finally
        {
            client.OnCommandDelivery -= OnDelivery;
            lock (_resetAckGate)
                foreach (var uid in targets)
                {
                    if (_pendingResetAcks.Remove($"{resetId}\0{uid}", out var pending))
                        pending.TrySetResult(new() { Status = "failed", Message = "重置结果未确认" });
                    if (_latestResetByMember.GetValueOrDefault((profile, uid)) == resetId)
                        _latestResetByMember.Remove((profile, uid));
                }
            await cards;
        }
    }

    private async Task SendResetStateCommandAsync(SignalRClient client, string resetId, IReadOnlyList<string> targets,
        int generation, string? batchId)
    {
        if (!ReferenceEquals(client, _signalRClient) || _config == null || !client.IsControlRoomReady)
            throw new IOException("重置目标房间连接已变化");
        var parameters = new Dictionary<string, object> { ["resetId"] = resetId };
        if (generation > 0) parameters["generation"] = generation;
        if (!string.IsNullOrWhiteSpace(batchId)) parameters["batchId"] = batchId;
        await client.SendRemoteCommandAsync(new RemoteCommand
        {
            Cmd = "reset_state",
            Sender = _config.PlayerName ?? "",
            SenderUid = _config.PlayerUid,
            Target = targets.ToList(),
            CommandId = resetId,
            Params = parameters
        });
    }

    private readonly Dictionary<(string Profile, string Uid), string> _latestResetByMember = new();

    private void RegisterResetAckWaiters(string resetId, IReadOnlyList<string> targetUids)
    {
        lock (_resetAckGate)
        {
            foreach (var uid in targetUids.Distinct(StringComparer.Ordinal))
            {
                var member = (_config!.ActiveRoomProfileId, uid);
                if (_latestResetByMember.TryGetValue(member, out var prior)
                    && _pendingResetAcks.TryGetValue($"{prior}\0{uid}", out var old))
                    old.TrySetResult(new() { Status = "cancelled", ErrorCode = "reset_superseded", Message = "已由新的重置请求接管" });
                _latestResetByMember[member] = resetId;
                _pendingResetAcks[$"{resetId}\0{uid}"] =
                    new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private async Task<IReadOnlyList<string>> WaitForResetAcksAsync(string resetId,
        IReadOnlyList<string> targetUids)
    {
        var targets = targetUids.Distinct(StringComparer.Ordinal).ToArray();
        if (targets.Length == 0) return [];
        List<(string Uid, Task<CommandResult> Task)> waiters;
        lock (_resetAckGate)
        {
            waiters = targets.Select(uid => (uid,
                _pendingResetAcks[$"{resetId}\0{uid}"].Task)).ToList();
        }

        try
        {
            await Task.WhenAll(waiters.Select(w => w.Task)).WaitAsync(TimeSpan.FromSeconds(90));
        }
        catch (TimeoutException) { }
        catch (Exception ex) { AddLog("[状态重置] 等待远端复位回执异常：" + ex.Message); }

        var missing = new List<string>();
        var failures = new List<string>();
        lock (_resetAckGate)
        {
            foreach (var waiter in waiters)
            {
                if (!waiter.Task.IsCompletedSuccessfully || waiter.Task.Result.Status != "success")
                {
                    missing.Add(waiter.Uid);
                    failures.Add(waiter.Uid + "：" + (waiter.Task.IsCompletedSuccessfully
                        ? waiter.Task.Result.Message : "等待恢复结果超时，未冒认恢复成功"));
                }
            }
        }
        foreach (var failure in failures) AddLog("[状态重置] " + failure);
        return missing;
    }

    private void CompleteResetAck(RemoteCommand command)
    {
        var status = command.Params?.GetValueOrDefault("status")?.ToString() ?? "failed";
        var message = command.Params?.GetValueOrDefault("message")?.ToString() ?? "";
        lock (_resetAckGate)
        {
            if (_pendingResetAcks.TryGetValue($"{command.CommandId}\0{command.SenderUid}", out var waiter))
                waiter.TrySetResult(new CommandResult { Status = status, Message = message });
        }
    }

    /// <summary>清除已上线状态（不清除定时闹钟）。点自己卡清自己；点别人卡远程下发清除。
    /// 弹窗确认：可勾选"同时清除所有成员已上线状态"（仅清 OnlineReady，保留上线记录 OnlineHistory）。</summary>
    private async void OnClearOnline(object? parameter)
    {
        if (parameter is MemberViewModel other && IsOtherRoomCard(other))
        {
            var roomLabel = ResolveOtherRoomLabel(other.SourceRoomProfileId, other.RoomLabel);
            var (otherConfirmed, _, _, _) = ShowClearOnlineConfirmDialog(isSelf: false, resetState: false,
                showAllCheckbox: false,
                customTip: $"确定要清除「{roomLabel}」中 {other.PlayerName} 的已上线状态吗？");
            if (!otherConfirmed) return;
            _ = SendOtherRoomCardCommandAsync(other, "clear_online", new Dictionary<string, object>(),
                customLogMessage: $"向「{roomLabel}」的 {other.PlayerName} 下发清除上线");
            return;
        }
        if (_config == null) return;
        var targetMember = parameter as MemberViewModel;
        var isSelf = targetMember == null || targetMember.PlayerUid == _config.PlayerUid;

        // 清除前弹窗确认，可选择是否同步清除所有成员已上线状态
        var (confirmed, clearAll, _, _) = ShowClearOnlineConfirmDialog(isSelf);
        if (!confirmed) return; // 用户取消
        SupersedeRemotePurchaseResets(clearAll ? ["*"] : [targetMember?.PlayerUid ?? _config.PlayerUid]);

        if (clearAll)
        {
            // 一键清除所有成员：先清本地（自己或遥控器执行端），再广播给所有成员
            if (isSelf)
            {
                if (_config?.ObserverMode == true)
                {
                    if (_signalRClient != null)
                    {
                        var cmd = new RemoteCommand
                        {
                            Cmd = "clear_online",
                            Sender = _config.PlayerName ?? "",
                            SenderUid = _config.PlayerUid,
                            Target = [_config.PlayerUid],
                            CommandId = "local_" + DateTime.Now.Ticks,
                            Params = new Dictionary<string, object>()
                        };
                        AddLog("遥控器模式: 向执行端下发清除上线");
                        _ = _signalRClient.SendRemoteCommandAsync(cmd);
                    }
                }
                else
                {
                    await ClearLocalOnline();
                }
            }
            if (_signalRClient != null)
            {
                var cmd = new RemoteCommand
                {
                    Cmd = "clear_online",
                    Sender = _config.PlayerName ?? "",
                    SenderUid = _config.PlayerUid,
                    Target = ["*"],
                    CommandId = "local_" + DateTime.Now.Ticks,
                    Params = new Dictionary<string, object>()
                };
                AddLog("已清除所有成员的已上线状态（同步给所有成员）");
                _ = _signalRClient.SendRemoteCommandAsync(cmd);
            }
            return;
        }

        if (isSelf)
        {
            if (_config?.ObserverMode == true)
            {
                // 遥控器模式：发给执行端（同 UID 的另一端）
                if (_signalRClient != null)
                {
                    var cmd = new RemoteCommand
                    {
                        Cmd = "clear_online",
                        Sender = _config.PlayerName ?? "",
                        SenderUid = _config.PlayerUid,
                        Target = [_config.PlayerUid],
                        CommandId = "local_" + DateTime.Now.Ticks,
                        Params = new Dictionary<string, object>()
                    };
                    AddLog($"遥控器模式: 向执行端下发清除上线");
                    _ = _signalRClient.SendRemoteCommandAsync(cmd);
                }
            }
            else
            {
                await ClearLocalOnline();
            }
        }
        else if (_signalRClient != null)
        {
            var cmd = new RemoteCommand
            {
                Cmd = "clear_online",
                Sender = _config.PlayerName ?? "",
                SenderUid = _config.PlayerUid,
                Target = [targetMember!.PlayerUid],
                CommandId = "local_" + DateTime.Now.Ticks,
                Params = new Dictionary<string, object>()
            };
            AddLog($"向 {targetMember.PlayerName} 下发清除上线");
            _ = _signalRClient.SendRemoteCommandAsync(cmd);
        }
    }

    /// <summary>清除上线确认弹窗（深色鎏金主题）。
    /// 返回值：confirmed=是否确认，clearAll=是否同时清除所有成员已上线状态。</summary>
    private (bool confirmed, bool clearAll, PurchaseResetChoice? purchaseChoice, bool onlineAfterReset) ShowClearOnlineConfirmDialog(bool isSelf, bool resetState = false,
        bool showAllCheckbox = true, string? customTip = null, PurchaseResetChoice[]? purchaseChoices = null, bool showOnlineAfterReset = false)
    {
        bool confirmed = false, clearAll = false, onlineAfterReset = false;
        var purchaseChoice = purchaseChoices?.FirstOrDefault();
        var window = new Window
        {
            Title = resetState ? "重置状态" : "清除上线",
            Width = resetState ? 430 : 300,
            MinHeight = 180,
            // 重置提示在窄窗口下会换行；让客户区按实际内容增长，避免按钮行被固定高度裁掉。
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        MemberDialogTheme.Apply(window);
        var panel = new Grid { Margin = new Thickness(20) };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0 标题
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) }); // 1 间距
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2 提示文字
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) }); // 3 间距
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 4 同步勾选框
        panel.RowDefinitions.Add(new RowDefinition { Height = showOnlineAfterReset ? GridLength.Auto : new GridLength(16) }); // 5 重置后上线
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 6 按钮

        var titleLabel = new TextBlock
        {
            Text = resetState ? "确认重置状态" : "确认清除上线",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetRow(titleLabel, 0);
        panel.Children.Add(titleLabel);

        var tip = new TextBlock
        {
            Text = purchaseChoice?.Tip ?? customTip ?? (resetState
                ? "将先刷新房间连接和成员状态（单机模式跳过），再停止本机正在运行的单机和联机任务，清空任务中心运行状态，并恢复到可以重新组织联机锄地的初始状态。勾选下方选项后，还会向当前房间成员发送同样的重置请求。确定继续吗？"
                : "确定要清除已上线状态吗？"),
            FontSize = 12,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xB1, 0xD4)),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(tip, 2);
        panel.Children.Add(tip);
        var originalTip = tip.Text;

        var syncCheckBox = new System.Windows.Controls.CheckBox
        {
            Content = resetState ? "同时重置所有成员（停止其任务并恢复初始状态）" : "同时清除所有成员已上线状态",
            FontSize = 12,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xB1, 0xD4)),
            HorizontalAlignment = resetState ? HorizontalAlignment.Left : HorizontalAlignment.Center,
            Margin = resetState ? new Thickness(4, 0, 4, 0) : new Thickness(0),
            MinHeight = resetState ? 26 : 0,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsChecked = false,
            Visibility = showAllCheckbox && purchaseChoices == null ? Visibility.Visible : Visibility.Collapsed
        };
        syncCheckBox.Checked += (_, _) => clearAll = true;
        syncCheckBox.Unchecked += (_, _) => clearAll = false;
        Grid.SetRow(syncCheckBox, 4);
        panel.Children.Add(syncCheckBox);
        void UpdateResetTip()
        {
            if (purchaseChoice != null)
                tip.Text = onlineAfterReset
                    ? "清除所选成员的旧报名和任务，复位并确认回到单人世界后自动上线。离线成员恢复连接后补办。"
                    : purchaseChoice.Tip;
            else
                tip.Text = onlineAfterReset
                    ? originalTip + "\n重置成功并确认原任务已结清后，所选在线执行端自动上线。"
                    : originalTip;
        }
        if (purchaseChoices != null)
        {
            var choices = new StackPanel { Margin = new Thickness(4, 0, 4, 12) };
            foreach (var choice in purchaseChoices)
            {
                var option = new RadioButton
                {
                    Content = choice.Label,
                    GroupName = "PurchaseResetScope",
                    FontSize = 13,
                    Foreground = syncCheckBox.Foreground,
                    Margin = new Thickness(0, 4, 0, 4),
                    MinHeight = 26,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    IsChecked = choice == purchaseChoice,
                    IsEnabled = choice.Targets.Length > 0
                };
                if (!option.IsEnabled) option.ToolTip = "尚无已确认的该类成员";
                option.Checked += (_, _) => { purchaseChoice = choice; UpdateResetTip(); };
                choices.Children.Add(option);
            }
            Grid.SetRow(choices, 4);
            panel.Children.Add(choices);
        }
        if (resetState && showOnlineAfterReset)
        {
            var onlineCheckBox = new CheckBox
            {
                Content = "重置后上线", FontSize = purchaseChoices == null ? syncCheckBox.FontSize : 13,
                Foreground = syncCheckBox.Foreground, HorizontalAlignment = HorizontalAlignment.Left,
                IsChecked = false, Margin = new Thickness(4, 8, 4, 16),
                MinHeight = 26, VerticalContentAlignment = VerticalAlignment.Center
            };
            onlineCheckBox.Checked += (_, _) => { onlineAfterReset = true; UpdateResetTip(); };
            onlineCheckBox.Unchecked += (_, _) => { onlineAfterReset = false; UpdateResetTip(); };
            Grid.SetRow(onlineCheckBox, 5);
            panel.Children.Add(onlineCheckBox);
        }

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        btnPanel.Children.Add(new Button
        {
            Content = "取消",
            Width = 80, Height = 30,
            Margin = new Thickness(0, 0, 10, 0),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)),
            BorderThickness = new Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)),
            Cursor = System.Windows.Input.Cursors.Hand
        });
        ((Button)btnPanel.Children[^1]).Click += (_, _) => window.Close();

        var okBtn = new Button
        {
            Content = "确定",
            Width = 80, Height = 30,
            FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        okBtn.Background = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        okBtn.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16));
        okBtn.Click += (_, _) =>
        {
            confirmed = true;
            window.Close();
        };
        btnPanel.Children.Add(okBtn);

        Grid.SetRow(btnPanel, 6);
        panel.Children.Add(btnPanel);

        window.Content = panel;
        window.ShowDialog();
        return (confirmed, clearAll, purchaseChoice, onlineAfterReset);
    }

    /// <summary>本地清除已上线状态：状态机复位为 Idle 并封口边沿基线，然后上报服务端。
    /// [P1] 状态部分（含 int.MaxValue 封口语义）收编进 OnlineIntentLifecycle；BGI 实际 gen 的 IPC 读取留在本类。</summary>
    private async Task ClearLocalOnline(bool preserveScheduledOnline = false)
    {
        // 重置在确认时已撤销旧开始。物理重建结束时不能再撤销期间新下达的开始。
        if (!preserveScheduledOnline) CancelPendingCoordinatedBegin();
        var roomClient = _signalRClient;
        var pendingOrdinary = _intentLifecycle.ReadOrdinaryPending();
        var onlineGeneration = _intentLifecycle.ArmedOnlineGeneration
            ?? (pendingOrdinary != null && OrdinaryTargetMatches(pendingOrdinary) ? (int?)pendingOrdinary.Generation : null);
        CancelArtifactsPurchaseIntent(fromReset: preserveScheduledOnline);
        CancelWaitingAssistantRoomSwitch();
        CancelRoomOrchestrationPending("本机清除上线或重置", revokeOnline: true);
        // 清除当前上线及挂起补报；仅“清除上线”置手动抑制，状态重置保留未来定时的原有决定。
        if (preserveScheduledOnline)
            _intentLifecycle.OnResetCleared();
        else
            _intentLifecycle.OnManualCleared();
        // 关键：把边沿基线提升到当前 BGI 的 onlineGeneration 值，
        // 这样 ReportStatusAsync 的边沿探测（gen > 基线）不再触发重复上线。
        // 但真正的命令上线（BGI 新执行"联机锄地上线"，generation 递增）仍能触发（新值 > 当前值）。
        // 读取失败时用一个很大的值兜底（保证本会话内不再被旧 generation 触发）。

        // 遥控器模式：本机没有 BGI 进程，跳过 IPC 调用（避免死锁），直接设最大兜底值
        if (_config?.ObserverMode == true)
        {
            _intentLifecycle.SealBaselineAfterManualClear(int.MaxValue);
        }
        else
        {
            try
            {
                // [切片4] ext 通道优先，v2 短连接兜底
                var resp = await SendBgiIpcPreferredAsync("task.status", null);
                if (resp is { Success: true } && !string.IsNullOrEmpty(resp.Data))
                {
                    var sdata = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(resp.Data);
                    if (sdata.TryGetProperty("onlineGeneration", out var og)
                        && og.ValueKind == System.Text.Json.JsonValueKind.Number)
                    {
                        // 按 BGI 实际 gen 封口：BGI 后续新触发（gen 递增）仍可解除封口上线
                        _intentLifecycle.SealBaselineAfterManualClear(og.GetInt32());
                    }
                    else
                    {
                        _intentLifecycle.SealBaselineAfterManualClear(int.MaxValue);
                    }
                }
                else
                {
                    _intentLifecycle.SealBaselineAfterManualClear(int.MaxValue);
                }
            }
            catch
            {
                _intentLifecycle.SealBaselineAfterManualClear(int.MaxValue);
            }
        }

        var self = Members.FirstOrDefault(m => m.PlayerUid == _config?.PlayerUid);
        if (self != null)
        {
            self.OnlineReady = false;
            self.OnlineMode = "none";
        }
        AddLog(preserveScheduledOnline ? "[状态重置] 已清除当前上线状态，定时上线设置保持不变" : "已清除上线状态");
        if (onlineGeneration is > 0 && roomClient is { IsControlRoomReady: true }
            && ReferenceEquals(roomClient, _signalRClient)
            && !await roomClient.ReportOnlineEventAsync(onlineGeneration.Value, false))
            AddLog("服务端尚未确认撤回本轮上线，切房前仍需等待其结清");
        _ = ReportStatusAsync();
    }

    /// <summary>
    /// 本机“重置状态”收口：取消当前批次、清理上线边沿，再按 BGI 纪元安全释放接管权。
    /// 释放失败时保留票据并把不确定性显示出来，禁止静默当作成功。
    /// </summary>
    private async Task<CommandResult> ResetLocalExecutionStateCoreAsync(string? resetId, string? expectedBatchId, int expectedGeneration,
        bool explicitPurchaseReset = false, bool needsPurchaseServerReset = false, long? requestedAt = null,
        PurchaseResetRecovery? pendingPurchaseReset = null, bool resetAll = false, bool onlineAfterReset = false)
    {
        // This is an explicit reset request, not a continuation of the driver it
        // is about to revoke. The room/generation fence below still applies.
        using var requestAuthority = TaskCenterDriveAuthority.EnterHostMaintenance();
        var purchaseIdentity = HasPurchaseResetContext ? PurchaseIdentity() : null;
        var cancelVersion = Volatile.Read(ref _purchaseWithdrawalVersion);
        var entryContext = CurrentControlContext();
        var ordinary = purchaseIdentity == null && !explicitPurchaseReset && pendingPurchaseReset == null;
        long requestVersion = 0;
        int resetOnlineGeneration = 0;
        Func<bool>? resetOnlineStillCurrent = null;
        if (ordinary)
        {
            lock (_batchGate)
            {
                if (IsCoordinatedResetStale(expectedBatchId, expectedGeneration))
                    return new() { Status = "failed", ErrorCode = "stale_reset", Message = "批次身份已改变，未影响当前任务" };
                // 本机按钮已在确认时撤回原请求，远程指令则在首次收到时撤回。
                if (!requestedAt.HasValue) CancelBeginForReset(_config?.PlayerUid);
                requestVersion = Interlocked.Increment(ref _localResetVersion);
            }
        }
        // 正在重建的 BGI 必须先退出临界区。后到的人工重置接手续办，不因占用直接失败。
        await _localResetGate.WaitAsync();
        Interlocked.Increment(ref _ordinaryStopInProgress);
        try
        {
            if (ordinary && (_disposing || entryContext != CurrentControlContext()
                || requestVersion != Volatile.Read(ref _localResetVersion)))
                return new() { Status = "cancelled", ErrorCode = "reset_superseded", Message = "原房间已切换或已有更新的重置请求" };
            var chuanSanReset = IsChuanSanRoom;
            if (chuanSanReset) CancelLocalChuanSan(onlineAfterReset);
            if (IsPotRoom) CancelLocalPot();
            var potStopVersion = Volatile.Read(ref _potStopVersion);
            // 同一请求的补办若在排队时已经结清或让位，不得再影响新房或当前驱动。
            bool StillCurrent() => (purchaseIdentity == null || purchaseIdentity == PurchaseIdentity()
                    && cancelVersion == Volatile.Read(ref _purchaseWithdrawalVersion))
                && (pendingPurchaseReset == null || _purchaseState is { } original
                    && IsCurrentPurchaseReset(original, pendingPurchaseReset)
                    && original.ResetRecovery is { ExecutionReady: false })
                && (!explicitPurchaseReset || !resetAll || pendingPurchaseReset != null
                    || resetId != null && CurrentPurchaseResetTargets(resetId).Contains(_config?.PlayerUid ?? "", StringComparer.Ordinal));
            if (!StillCurrent()) return SupersededPurchaseReset();
            var resetContext = CurrentControlContext();
            OnlineHoeingBatch? batchToWait;
            lock (_batchGate)
            {
                var independentPurchaseReset = HasPurchaseResetContext && string.IsNullOrEmpty(expectedBatchId)
                    && _activeBatch is not { IsAlive: true, LocalExecutionReleased: false };
                if (!explicitPurchaseReset && !independentPurchaseReset && IsCoordinatedResetStale(expectedBatchId, expectedGeneration))
                    return new CommandResult { Status = "failed", ErrorCode = "stale_reset", Message = "批次身份已改变，未影响当前任务" };
                AdvanceCoordinatedResetFence(expectedGeneration);
                batchToWait = _activeBatch;
            }
            if (!explicitPurchaseReset && pendingPurchaseReset == null && requestedAt is { } issuedAt && HasPurchaseResetContext)
            {
                var state = GetPurchaseState(create: true);
                long? stoppedAt = null;
                if (GetBoundTaskCenterClient() is { ServerEpoch: { } epoch } peer)
                {
                    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try
                    {
                        var fence = await peer.ReadStateContinuationStopFenceAsync(epoch, budget.Token);
                        stoppedAt = fence?.PurchaseStopTimestamp;
                    }
                    catch (Exception ex) { ObservePurchaseError("重置前停止状态暂不可读：" + ex.Message); }
                }
                if (!StillCurrent()) return SupersededPurchaseReset();
                var now = Stopwatch.GetTimestamp();
                var manualAt = state?.LastManualStartTimestamp;
                var resetAt = state?.LastPurchaseResetTimestamp;
                var reason = stoppedAt >= issuedAt ? "人工停止"
                    : manualAt > issuedAt && manualAt <= now ? "人工启动"
                    : resetAt > issuedAt && resetAt <= now && state?.LastPurchaseResetId != resetId ? "其他重置" : null;
                if (reason != null)
                {
                    AddLog($"[状态重置] {resetId} 已让位给{reason}，本机计时值：请求={issuedAt}，停止={stoppedAt}，启动={manualAt}，重置={resetAt}，当前={now}，上次重置={state?.LastPurchaseResetId}");
                    if (state != null && state.Identity == PurchaseIdentity() && resetId is { } obsolete)
                    {
                        state.MarkHandled(obsolete);
                        SavePurchaseState(state);
                    }
                    return new() { Status = "cancelled", ErrorCode = "reset_superseded", Message = $"晚到的重置已被更新的{reason}取代" };
                }
            }
            // 等待本机重置锁或查询停止状态时，切房轮询可能已确认该重置早于新的一键锄地。
            if (!explicitPurchaseReset && pendingPurchaseReset == null && resetId != null && purchaseIdentity != null
                && _purchaseState is { } currentPurchase && currentPurchase.Identity == purchaseIdentity)
            {
                if (currentPurchase.IsHandled(resetId)) return SupersededPurchaseReset();
                AddLog($"[状态重置] 执行团购重置 {resetId}，代次={expectedGeneration}，原批次={expectedBatchId}，上线={_intentLifecycle.ArmedOnlineGeneration}，轮次={currentPurchase.Round?.Context.RoundId}，接管={currentPurchase.Ticket != null}，已释放={currentPurchase.TakeoverReleased}，发送门关闭={currentPurchase.SendGateClosed}");
            }
            CancelWaitingAssistantRoomSwitch();
            CancelRoomOrchestrationPending("本机状态重置", revokeOnline: true);
            (ArtifactsPurchaseLocalState State, PurchaseResetRecovery Recovery)? purchaseReset;
            if (pendingPurchaseReset is { } pending)
            {
                if (_purchaseState is not { } current || !IsCurrentPurchaseReset(current, pending))
                    return new() { Status = "cancelled", ErrorCode = "reset_superseded", Message = "原团购重置已被更新操作撤销" };
                purchaseReset = (current, pending);
            }
            else purchaseReset = BeginLocalPurchaseReset(resetId, expectedBatchId, expectedGeneration,
                needsPurchaseServerReset, requestedAt, resetAll, onlineAfterReset);
            if (purchaseReset == null) CancelArtifactsPurchaseIntent();
            var resetWithdrawalVersion = Volatile.Read(ref _purchaseWithdrawalVersion);
            if (_commandExecutor == null)
            {
                if (purchaseReset == null) await ClearLocalOnline(preserveScheduledOnline: true);
                const string message = "本机执行器尚未就绪";
                AddLog(purchaseReset == null ? "[状态重置] " + message : "[状态重置] " + message + "，会继续恢复团购");
                return new() { Status = "failed", ErrorCode = "executor_unavailable", Message = message };
            }
            if (!ordinary) CancelPendingCoordinatedBegin();
            _intentLifecycle.OnResetCleared();
            _intentLifecycle.SealBaselineAfterManualClear(int.MaxValue);
            _resumeTimeoutTimer?.Dispose();
            _resumeTimeoutTimer = null;
            // 优先封住新发送；任务中心暂不可用时，人工重置仍先停止和重建物理执行端。
            TaskCenterHost? resetHost = null;
            var closeGate = Task.CompletedTask;
            using var gateBudget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                resetHost = TaskCenterHost;
                closeGate = resetHost.BeginManualResetAsync(gateBudget.Token);
            }
            catch (Exception ex) when (purchaseReset != null)
            { AddLog("[状态重置] 任务中心暂不可用，先执行 BGI 重置：" + ex.Message); }
            var physicalReset = _commandExecutor.ForceResetAllAsync(AddLog,
                (deadline, ct) => TryProbeExternalChannelAsync(deadline, true, ct, preserveConfiguredPath: true),
                confirmRebuilt: purchaseReset?.Recovery.BgiRebuilt == true);
            if (resetHost is { } host)
            {
                try
                {
                    using var authority = host.EnterExecutionAuthorityScope();
                    ObserveOnlineTask(Task.Run(() => host.StopAllRunsForUserAsync()), "状态重置旧驱动停止");
                }
                catch (Exception ex) when (purchaseReset != null)
                { AddLog("[状态重置] 旧驱动停止待核对，继续等待 BGI 复位：" + ex.Message); }
            }
            var cancelBatch = batchToWait?.CancelForManualResetAsync() ?? Task.CompletedTask;
            ObserveOnlineTask(cancelBatch, "状态重置旧批次取消");
            try { StopAllAutomationRequested?.Invoke(); }
            catch (Exception ex) { AddLog("[状态重置] 自动流程取消异常：" + ex.Message); }
            var result = await physicalReset;
            // 撤销报名不能跳过已重建进程的任务中心收尾，否则发送门会一直关闭。
            var superseded = purchaseReset is { } purchase && (result.Status == "success" || result.ErrorCode == "bgi_reset_not_ready")
                && !RecordPurchaseBgiRebuilt(purchase.State, purchase.Recovery);
            if (result.ErrorCode == "cancelled_user" && purchaseReset is { } stopped
                && IsCurrentPurchaseReset(stopped.State, stopped.Recovery)) CancelArtifactsPurchaseIntent();
            try { await closeGate; }
            catch (Exception ex) when (purchaseReset != null)
            { AddLog("[状态重置] 旧任务中心屏障未确认，继续按物理复位处理：" + ex.Message); }
            // 旧驱动只须被隔离。本机团购恢复不依赖服务端收据或再次查询旧 BGI。
            if (purchaseReset == null) await ClearLocalOnline(preserveScheduledOnline: true);
            if (resetHost == null)
                return new() { ErrorCode = "task_center_unavailable", Message = "任务中心尚待恢复，已保留本机团购重置进度" };
            var taskCenterReset = await resetHost.ForceAbandonOnlineHoeingForManualResetAsync(
                "全局状态重置", openSendGate: result.Status == "success");
            if (taskCenterReset.Abandoned > 0)
                AddLog($"[状态重置] 已人工放弃并隔离 {taskCenterReset.Abandoned} 条旧联机接管，历史与未知结果保留");
            if (result.Status == "success" && !taskCenterReset.SendGateOpened)
            {
                result.Status = "failed";
                result.ErrorCode = "task_center_gate_not_open";
                result.Message = "BGI 已复位，但任务中心复位屏障尚未确认，发送闸门保持关闭；请查看任务中心日志";
            }
            if (result.Status == "success") batchToWait?.ConfirmManualResetExecutionReleased();
            if (result.Status == "success" && batchToWait?.RunTask is { IsCompleted: false } unfinished)
                ObserveOnlineTask(unfinished, "状态重置已隔离的旧批次");
            CommandResult? worldReset = null;
            if (result.Status == "success" && purchaseReset is { } rebooted)
            {
                var baseline = ReadPurchaseResetBaseline(result.RawData);
                superseded |= !RecordPurchaseExecutionIsolated(rebooted.State, rebooted.Recovery, baseline);
                if (batchToWait is not null)
                    _intentLifecycle.FinishCoordinatedBatch(batchToWait.BatchId, "团购重置已确认本机执行退出");
                if (!superseded)
                    worldReset = await CompletePurchaseResetWorldAsync(rebooted.State, rebooted.Recovery, baseline);
            }
            if (result.Status == "success" && !string.IsNullOrWhiteSpace(resetId)
                && !string.IsNullOrWhiteSpace(expectedBatchId) && !IsStandaloneMode)
            {
                var receipt = new ManualResetCleanupReceipt(resetId, expectedBatchId, expectedGeneration, resetContext);
                if (batchToWait is not null) batchToWait.PendingManualResetCleanup = receipt;
                try
                {
                    await ConfirmManualResetReceiptAsync(receipt);
                }
                catch (Exception ex)
                {
                    result.Status = "failed"; result.ErrorCode = "reset_cleanup_unconfirmed";
                    result.Message = "本机已复位，服务端同批清理未确认：" + ex.Message;
                }
            }
            if (result.Status == "success") CompleteLocalManualReset(batchToWait, expectedBatchId);
            if (superseded || worldReset?.ErrorCode == "reset_superseded") return SupersededPurchaseReset();
            if (worldReset != null && result.Status == "success")
            {
                worldReset.RawData = result.RawData;
                result = worldReset;
            }
            else if (worldReset is { Status: not "success" }) result.Message += "；" + worldReset.Message;
            if (result.Status == "success" && chuanSanReset && onlineAfterReset && resetId != null
                && IsChuanSanRoom && entryContext == CurrentControlContext() && !RoomSwitchHasPendingRequest
                && requestVersion == Volatile.Read(ref _localResetVersion) && potStopVersion == Volatile.Read(ref _potStopVersion))
            {
                RememberChuanSanReset(resetId);
                result.Message += "；等待传三房间核对原批次并重新核号";
            }
            if (result.Status == "success" && onlineAfterReset && !IsStandaloneMode && ordinary && !chuanSanReset)
            {
                resetOnlineStillCurrent = () => !_disposing && !IsStandaloneMode && entryContext == CurrentControlContext() && !RoomSwitchHasPendingRequest
                    && requestVersion == Volatile.Read(ref _localResetVersion)
                    && potStopVersion == Volatile.Read(ref _potStopVersion)
                    && resetWithdrawalVersion == Volatile.Read(ref _purchaseWithdrawalVersion);
                lock (_purchaseOnlineGate)
                {
                    if (resetOnlineStillCurrent() && _ordinaryStopInProgress == 1)
                    {
                        resetOnlineGeneration = _intentLifecycle.RaiseLocalIntent("command", null, null, onlyIfIdle: true,
                            ordinary: CaptureOrdinaryOnlineOrigin(local: true));
                        if (resetOnlineGeneration > 0) _intentLifecycle.NoteReportPending(resetOnlineGeneration);
                    }
                }
                if (resetOnlineGeneration > 0)
                {
                    result.Message += "；已生成上线请求，等待服务端登记";
                    AddLog("[状态重置] 状态重置完成，正在重新上线");
                }
            }
            AddLog(result.Status == "success"
                ? $"[状态重置] 本机执行状态已收口：{result.Message}"
                : $"[状态重置] 本机执行状态未完全收口：{result.Message}");
            return result;
        }
        catch (Exception ex)
        {
            AddLog("[状态重置] 本机停止或任务中心收口未确认：" + ex);
            return new CommandResult { Status = "failed", ErrorCode = "reset_unconfirmed", Message = "本机停止或任务中心收口未确认：" + ex.Message };
        }
        finally
        {
            Interlocked.Decrement(ref _ordinaryStopInProgress);
            _localResetGate.Release();
            if (resetOnlineGeneration > 0 && _intentLifecycle.ArmedOnlineGeneration == resetOnlineGeneration
                && entryContext == CurrentControlContext())
                ObserveOnlineTask(ReportOnlineEventTrackedAsync(resetOnlineGeneration, resetStillCurrent: resetOnlineStillCurrent), "重置后上线");
        }
    }

    private void ClearLog()
    {
        CommandLogs.Clear();
        CommandLogsText = "";
    }

    /// <summary>清除指定成员的已联机记录（OnlineHistory），清自己和清他人通用入口。</summary>
    private async void OnClearOnlineHistory(object? parameter)
    {
        if (parameter is MemberViewModel member)
        {
            await ClearOnlineHistoryInternalAsync(member);
        }
    }

    /// <summary>清除指定成员的 OnlineHistory，通过 SignalR 通知服务端清空并广播。</summary>
    private async Task ClearOnlineHistoryInternalAsync(MemberViewModel member)
    {
        if (IsOtherRoomCard(member))
        {
            await ClearOtherRoomOnlineHistoryAsync(member);
            return;
        }
        if (_signalRClient == null)
        {
            AddLog("清除记录失败：SignalR 未连接（_signalRClient == null）");
            return;
        }
        try
        {
            await _signalRClient.ClearOnlineHistoryAsync(member.PlayerUid);
            AddLog($"已清除 {member.PlayerName} 的联机记录");

            // 如果是清自己，重置本地状态以允许重新上线
            if (_config != null && member.PlayerUid == _config.PlayerUid)
            {
                _lastScheduledFireDate = DateTime.MinValue;
                _intentLifecycle.NoteOnlineHistoryCleared(); // [P1] 解除手动清除抑制
                AddLog("已重置本地状态，可重新上线");
            }
        }
        catch (Exception ex)
        {
            AddLog($"清除记录失败: {ex.Message}");
        }
    }

    /// <summary>定时上线时间弹窗（深色鎏金主题，时/分 ListBox 选择）。
    /// 返回值：time=null 用户取消，""=清除定时上线，"HH:mm"=设定时间；syncToAll=是否同步给所有成员。</summary>
    private (string? time, bool syncToAll) ShowScheduledOnlineTimeDialog(string currentTime, bool showSyncToAll = true)
    {
        // 解析当前已设定时间作初始选择（兼容 HH:mm 与单数 H:mm）
        int initHour = -1, initMinute = 0;
        if (TimeSpan.TryParse(currentTime, out var cur))
        {
            initHour = cur.Hours;
            initMinute = cur.Minutes;
        }

        var window = new Window
        {
            Title = "定时上线",
            Width = 340, Height = 380,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        MemberDialogTheme.Apply(window);
        var panel = new Grid { Margin = new Thickness(20) };
        string? result = null; // 确定后回填选定的 "HH:mm"；取消保持 null
        bool syncToAll = false; // 勾选"同步给所有成员"
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 0 标题
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) }); // 1 间距
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 2 时/分选择器（Star 限高，按 §21.5 防按钮被顶出）
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) }); // 3 间距
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 4 提示文字
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 5 同步勾选框行
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 6 按钮（固定底部，永不溢出）

        var titleLabel = new TextBlock
        {
            Text = "设定定时上线时间",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetRow(titleLabel, 0);
        panel.Children.Add(titleLabel);

        // 时/分选择器：用两个并排 ListBox（复用 §21 深色 ListBox 样式，白字深底可读；ComboBox 白底弹层看不清，禁用）
        var darkItem = (Style)window.FindResource("MemberDialogTimeItem");
        var hourBox = new System.Windows.Controls.ListBox
        {
            // 高度由外围 Grid 的 Star 行约束（§21.5），内部自动出现滚动条
            Width = 72,
            FontSize = 15,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0xD4, 0xAF, 0x37)),
            BorderThickness = new Thickness(1),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0x26, 0x23, 0x4E)),
            ItemContainerStyle = darkItem
        };
        for (var h = 0; h < 24; h++) hourBox.Items.Add(h.ToString("00"));
        hourBox.SelectedIndex = initHour is >= 0 and < 24 ? initHour : DateTime.Now.Hour;
        hourBox.ScrollIntoView(hourBox.SelectedItem);

        var minuteBox = new System.Windows.Controls.ListBox
        {
            // 高度由外围 Grid 的 Star 行约束（§21.5），内部自动出现滚动条
            Width = 72,
            FontSize = 15,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0xD4, 0xAF, 0x37)),
            BorderThickness = new Thickness(1),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0x26, 0x23, 0x4E)),
            ItemContainerStyle = darkItem
        };
        for (var m = 0; m < 60; m++) minuteBox.Items.Add(m.ToString("00"));
        minuteBox.SelectedIndex = initMinute is >= 0 and < 60 ? initMinute : 0;
        minuteBox.ScrollIntoView(minuteBox.SelectedItem);

        var colon = new TextBlock
        {
            Text = ":", FontSize = 20, FontWeight = FontWeights.Bold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 2)
        };
        var picker = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        picker.Children.Add(hourBox);
        picker.Children.Add(colon);
        picker.Children.Add(minuteBox);
        Grid.SetRow(picker, 2);
        panel.Children.Add(picker);

        var tip = new TextBlock
        {
            Text = "选择到点自动上线的时刻（时 : 分）",
            FontSize = 11,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xB1, 0xD4)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetRow(tip, 4);
        panel.Children.Add(tip);

        // 同步给所有成员勾选框
        var syncCheckBox = new System.Windows.Controls.CheckBox
        {
            Content = "同步给所有成员",
            FontSize = 12,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0xB1, 0xD4)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
            IsChecked = false,
            Visibility = showSyncToAll ? Visibility.Visible : Visibility.Collapsed
        };
        syncCheckBox.Checked += (_, _) => syncToAll = true;
        syncCheckBox.Unchecked += (_, _) => syncToAll = false;
        Grid.SetRow(syncCheckBox, 5);
        panel.Children.Add(syncCheckBox);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        btnPanel.Children.Add(new Button
        {
            Content = "取消",
            Width = 80, Height = 30,
            Margin = new Thickness(0, 0, 10, 0),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)),
            BorderThickness = new Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)),
            Cursor = System.Windows.Input.Cursors.Hand
        });
        // 取消
        ((Button)btnPanel.Children[^1]).Click += (_, _) => window.Close();

        // 清除定时上线按钮（深色，危险操作）。点击后 result="" 表示清除。
        btnPanel.Children.Add(new Button
        {
            Content = "清除定时",
            Width = 88, Height = 30,
            Margin = new Thickness(0, 0, 10, 0),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x8E, 0x6E, 0x6E)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0xB0, 0x9A)),
            BorderThickness = new Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x66, 0xD4, 0x6E, 0x6E)),
            Cursor = System.Windows.Input.Cursors.Hand
        });
        ((Button)btnPanel.Children[^1]).Click += (_, _) => { result = ""; window.Close(); };

        var okBtn = new Button
        {
            Content = "确定",
            Width = 80, Height = 30,
            FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        okBtn.Background = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        okBtn.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16));
        okBtn.Click += (_, _) =>
        {
            var hh = hourBox.SelectedIndex is >= 0 and < 24 ? hourBox.SelectedIndex : DateTime.Now.Hour;
            var mm = minuteBox.SelectedIndex is >= 0 and < 60 ? minuteBox.SelectedIndex : 0;
            result = $"{hh:00}:{mm:00}";
            window.Close();
        };
        btnPanel.Children.Add(okBtn);

        Grid.SetRow(btnPanel, 6);
        panel.Children.Add(btnPanel);

        window.Content = panel;
        window.ShowDialog();
        return (result, syncToAll);
    }

    /// <summary>应用定时上线时间：写配置、保存、更新自身卡片、重启定时器并立即上报。
    /// 设定新时间时重置按天去重标记，让新设定能正常触发。</summary>
    private void ApplyScheduledOnlineTime(string time)
    {
        if (!CanEditConfiguration) { AddLog(ConfigTransferBlockedMessage); return; }
        SetConfirmedScheduledOnlineTime(time);
        _configManager?.Save(_config);

        // 手动设定/清除定时上线 = 用户主动操作，清除"已手动清除上线"抑制标志，允许重新上线
        _intentLifecycle.NoteScheduledOnlineConfigured();

        // 定时上线语义 = 闹钟：设/清时间只更新闹钟显示，不改变当前上线状态。
        // 是否上线由状态机 IsOnlineReady 决定（定时到点/命令上线才触发 MarkOnlineAsync 置 Armed）；
        // 清除上线请用"清除上线"按钮。
        var self = Members.FirstOrDefault(m => m.PlayerUid == _config.PlayerUid);
        if (self != null)
        {
            self.ScheduledOnlineTime = time;
        }

        // 重置按天去重标记，让新设定的时间能正常触发
        _lastScheduledFireDate = DateTime.MinValue;
        ClearPersistedScheduledFireDate();

        // 若设定的时刻已过（now >= target），抑制今天的重复触发（避免"设定过去时间立即上线"导致状态瞬间残留），
        // 下次在明天同一时刻触发。[实机修复 2026-09-05] 该抑制一并持久化，重启后仍有效。
        if (!string.IsNullOrEmpty(time)
            && TimeSpan.TryParse(time, out var tgt)
            && DateTime.Now >= DateTime.Now.Date.Add(tgt))
        {
            _lastScheduledFireDate = DateTime.Now.Date;
            PersistScheduledFireDate(DateTime.Now.Date);
        }

        // 重启定时器（StartOnlineScheduler 内部会 Dispose 旧的）
        StartOnlineScheduler();

        AddLog(string.IsNullOrEmpty(time) ? "已清除定时上线" : $"已设定定时上线: {time}");
        _ = ReportStatusAsync();
    }

    /// <summary>显示上线记录弹窗（深色鎏金主题，与绑定锄地配置组弹窗一致）。</summary>
    private void ShowOnlineHistoryDialog(string title, string content, MemberViewModel? member)
    {
        var window = new Window
        {
            Title = title,
            Width = 460, Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        MemberDialogTheme.Apply(window);
        var panel = new Grid { Margin = new Thickness(20) };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleLabel = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetRow(titleLabel, 0);
        Grid.SetColumnSpan(titleLabel, 2);
        panel.Children.Add(titleLabel);

        var contentBox = new TextBox
        {
            Text = content,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0xD4, 0xAF, 0x37)),
            BorderThickness = new Thickness(1),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0x26, 0x23, 0x4E)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF2, 0xFA)),
            FontSize = 13,
            Padding = new Thickness(10, 8, 10, 8)
        };
        Grid.SetRow(contentBox, 2);
        Grid.SetColumnSpan(contentBox, 2);
        panel.Children.Add(contentBox);

        // 清除记录按钮（左侧）
        if (member != null)
        {
            var clearBtn = new Button
            {
                Content = "清除记录",
                Width = 80, Height = 30,
                HorizontalAlignment = HorizontalAlignment.Left,
                FontWeight = FontWeights.SemiBold,
                BorderThickness = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand,
                Background = new System.Windows.Media.LinearGradientBrush
                {
                    StartPoint = new System.Windows.Point(0, 0),
                    EndPoint = new System.Windows.Point(1, 1),
                    GradientStops =
                    {
                        new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xE8, 0x6D, 0x6D), 0),
                        new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0x37, 0x37), 1)
                    }
                },
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xF0, 0xF0))
            };
            clearBtn.Click += (_, _) =>
            {
                window.Close();
                _ = ClearOnlineHistoryInternalAsync(member);
            };
            Grid.SetRow(clearBtn, 3);
            Grid.SetColumn(clearBtn, 0);
            panel.Children.Add(clearBtn);
        }

        var okBtn = new Button
        {
            Content = "确定",
            Width = 80, Height = 30,
            HorizontalAlignment = HorizontalAlignment.Right,
            FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        okBtn.Background = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        okBtn.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16));
        okBtn.Click += (_, _) => window.Close();
        Grid.SetRow(okBtn, 3);
        Grid.SetColumn(okBtn, 1);
        panel.Children.Add(okBtn);

        window.Content = panel;
        window.ShowDialog();
    }

    // 同 UID 也可能是另一台执行端；旁观房间无论 UID 是否相同都只经该房间的会话远程编辑。
    internal static bool EditsLocalMemberBinding(AssistConfig config, MemberViewModel? member, string machineId) =>
        !config.ObserverMode && (member == null || member.IsActiveRoomMember && member.PlayerUid == config.PlayerUid
            && !string.IsNullOrWhiteSpace(member.ClientInstanceId) && member.ClientInstanceId == config.ClientInstanceId
            && (string.IsNullOrWhiteSpace(member.MachineId) || member.MachineId == machineId));

    /// <summary>打开联机锄地配置组绑定弹窗（多选）。所有人可编辑。</summary>
    private async void OnBindHoeingGroup(object? parameter)
    {
        var targetMember = parameter as MemberViewModel;
        var isOtherRoom = IsOtherRoomCard(targetMember);
        using var roomEffect = isOtherRoom ? null : TryEnterAssistantRoomEffect();
        if (!isOtherRoom && roomEffect is null) return;
        if (_config == null) return;
        if (!TryEnterConfigTransferOperation("bind_hoeing_group", out var transferOperation))
        { AddLog(ConfigTransferBlockedMessage); return; }
        using var configTransferOperation = transferOperation;

        IRoomSpectatorSession? otherSession = null;
        string? otherRoomLabel = null;
        TaskPolicySyncService? otherPolicySync = null;
        IDisposable? otherPolicyRegistration = null;
        if (isOtherRoom)
        {
            if (!TryGetOtherRoomSession(targetMember!, out otherSession, out otherRoomLabel)) return;
            (otherPolicySync, otherPolicyRegistration) = EnterOtherRoomTaskPolicySync(otherSession);
        }
        using var _otherPolicyCleanup = otherPolicyRegistration;

        // 判断目标：点自己的卡片还是别人的（其他房间卡片一律按远端成员处理，绝不写本机配置）
        var isSelf = !isOtherRoom && (targetMember == null || targetMember.PlayerUid == _config.PlayerUid);
        var editsLocal = EditsLocalMemberBinding(_config, targetMember, HostMachineIdentity.Current);
        var editBaseline = CaptureOnlineHoeingEdit();
        var editControlContext = CurrentControlContext();
        var bindingMember = targetMember ?? Members.FirstOrDefault(m => m.PlayerUid == editBaseline.Uid && m.BgiStatus != "observer");
        var bindingTargetUid = bindingMember?.PlayerUid ?? editBaseline.Uid;
        var bindingTarget = editsLocal || bindingMember == null ? null : new MemberBindingTarget(bindingTargetUid,
            bindingMember.ClientInstanceId, bindingMember.MachineId, otherSession?.RoomCode ?? editBaseline.RoomCode);
        IReadOnlyList<RoomSwitchCompletion>? switchChoices = editsLocal ? RoomSwitchCompletion.Choices(_config, editBaseline.ProfileId) : null;
        var policySync = editsLocal ? null : otherPolicySync ?? GetTaskPolicySync();
        var rawSelected = editsLocal ? editBaseline.Names : bindingMember?.OnlineHoeingGroupNames?.ToArray() ?? [];
        var savedTypes = editsLocal ? editBaseline.Types : bindingMember?.OnlineHoeingGroupTypes?.ToArray() ?? [];
        bool SameBindingContext() => isOtherRoom
            ? otherSession != null && otherSession.IsConnected && _roomSpectators.TryGetValue(otherSession.ProfileId, out var session)
                && ReferenceEquals(session, otherSession)
            : editControlContext == CurrentControlContext() && editBaseline.MatchesIdentity(_config);

        Task<Dictionary<string, string>?> PullMemberPolicyAsync(string? type = null, string? name = null, string? workflowId = null,
            CancellationToken ct = default, bool refresh = false) => SameBindingContext()
                ? policySync!.PullMemberAsync(bindingTargetUid, bindingTarget, type, name, workflowId, ct, refresh)
                : Task.FromResult<Dictionary<string, string>?>(null);

        // 只在编辑本执行端时查本机 BGI；远程卡片使用所选执行端上报的名称。
        List<string> allGroups = [];
        List<string> allOneClicks = [];
        Dictionary<string, List<object>> purchaseTaskDefinitions = editsLocal ? LatestLocalStatus?.ConfigGroupTasksWithStatus ?? []
            : bindingMember?.ConfigGroupTasksWithStatus ?? [];
        if (editsLocal)
        {
            try
            {
                // [切片4] ext 通道优先，v2 短连接兜底
                var resp = await SendBgiIpcPreferredAsync("config.list", null);
                if (resp is { Success: true } && !string.IsNullOrEmpty(resp.Data))
                {
                    var data = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(resp.Data);
                    purchaseTaskDefinitions = ParseConfigListData(data).ConfigGroupTasksWithStatus;
                    if (data.TryGetProperty("configGroups", out var groups) && groups.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var g in groups.EnumerateArray()) allGroups.Add(g.GetString() ?? "");
                    }
                    if (data.TryGetProperty("oneClickConfigs", out var oneClicks) && oneClicks.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var oc in oneClicks.EnumerateArray()) allOneClicks.Add(oc.GetString() ?? "");
                    }
                }
            }
            catch { /* IPC 不可用时仍可只编辑完成后动作。 */ }
        }
        else if (bindingMember != null)
        {
            allGroups = (bindingMember.ConfigGroups ?? []).Where(g => !string.IsNullOrEmpty(g)).ToList();
            allOneClicks = (bindingMember.OneClickConfigs ?? []).Where(o => !string.IsNullOrEmpty(o)).ToList();
        }
        var isCached = !editsLocal && bindingMember != null && (!bindingMember.Online || bindingMember.BgiStatus != "running");

        // [任务策略] 「完成后动作」初始值：执行端改自己=读本机持久化配置；
        // 编辑其他执行端先定向拉取其当前配置；超时不显示可保存的默认值。
        // [fix 2026-09-13] 遥控器模式改自己必须实拉：权威副本在执行端，本机 _config 只是镜像，
        // 历史上初始值直接读本机镜像导致监控端打开自己的绑定弹窗恒显示"恢复执行"（本次回归根因）。
        // 路由依据：pull 只投执行端连接（FR-3，监控端不收执行类命令），回复按 47116892 双投回监控端。
        var initialCompletion = editsLocal ? editBaseline.Completion : new TaskConflictPolicySettings();
        var confirmedPurchaseGroup = editsLocal ? _config?.ActiveRoomProfile?.ArtifactsPurchaseGroup : null;
        var initialPurchaseWaiting = editsLocal
            ? JsonSerializer.Deserialize<TaskConflictPolicySettings>(editBaseline.PurchaseWaitingTaskJson) ?? new TaskConflictPolicySettings()
            : null;
        IReadOnlyDictionary<string, object>? remoteCompletionBaseline = null;
        string? remoteSwitchDescription = null;
        var completionStartSupported = true;
        // 未取得执行端权威配置时不发送默认值，也不以监控端档案充当目标。
        var policyPullFailed = false;
        var policyPullDesc = isSelf ? "执行端" : targetMember?.PlayerName ?? "对方";
        if (!editsLocal)
        {
            var policyConnected = isOtherRoom ? otherSession is { IsConnected: true } : _signalRClient is { IsConnected: true };
            if (bindingMember is { Online: true, BgiStatus: not "observer" } && policyConnected)
            {
                AddLog($"正在拉取 {policyPullDesc} 的上线锄地「完成后动作」配置...");
                var pulled = await PullMemberPolicyAsync();
                if (pulled != null)
                {
                    completionStartSupported = pulled.GetValueOrDefault("completionStartVersion") == CompletionTargetCatalogService.Version;
                    if (bindingTarget != null && completionStartSupported)
                    {
                        bindingTarget = bindingTarget.AdoptRoomChoices(pulled, out var remoteChoices);
                        switchChoices = remoteChoices;
                        confirmedPurchaseGroup = pulled.GetValueOrDefault("artifactsPurchaseGroup");
                        if (bindingTarget.ProfileId.Length > 0 && pulled.GetValueOrDefault(TaskPolicySyncService.PurchaseWaitingTaskField) is { } waitingJson)
                        {
                            try { initialPurchaseWaiting = JsonSerializer.Deserialize<TaskConflictPolicySettings>(waitingJson) ?? new TaskConflictPolicySettings(); }
                            catch (JsonException) { AddLog($"{policyPullDesc} 的等待期间任务配置暂无法读取，请重新打开绑定。"); }
                        }
                    }
                    remoteCompletionBaseline = pulled.ToDictionary(p => p.Key, p => (object)p.Value, StringComparer.Ordinal);
                    remoteSwitchDescription = pulled.GetValueOrDefault("roomSwitchDescription");
                    initialCompletion = new TaskConflictPolicySettings
                    {
                        Policy = PolicyFromString(pulled.GetValueOrDefault("policy")),
                        RoomSwitch = CompletionPolicyFields.RoomSwitchFromParameters(key => pulled.GetValueOrDefault(key)),
                        SpecifiedTaskType = pulled.GetValueOrDefault("specifiedType") ?? "group",
                        SpecifiedTaskName = pulled.GetValueOrDefault("specifiedName") ?? "",
                        SpecifiedTaskPriority = int.TryParse(pulled.GetValueOrDefault("specifiedPriority"),
                            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture,
                            out var pulledPriority) ? pulledPriority : 0,
                        SpecifiedStartMode = pulled.GetValueOrDefault("specifiedStartMode") ?? "default",
                        SpecifiedStartTaskId = pulled.GetValueOrDefault("specifiedStartTaskId") ?? "",
                        SpecifiedStartTaskName = pulled.GetValueOrDefault("specifiedStartTaskName") ?? "",
                        SpecifiedConfigRevision = pulled.GetValueOrDefault("specifiedConfigRevision") ?? "",
                        SpecifiedWorkflowId = pulled.GetValueOrDefault("specifiedWorkflowId") ?? ""
                    };
                }
                else
                {
                    policyPullFailed = true;
                    AddLog($"拉取 {policyPullDesc} 的策略配置超时/失败，完成后动作暂不能保存");
                }
            }
            else
            {
                policyPullFailed = true;
                AddLog($"{policyPullDesc} 不在线或连接不可用，「完成后动作」暂不能保存");
            }
        }

        if (policyPullFailed) completionStartSupported = false;

        // 构建可排序的深色主题绑定弹窗
        // 使用与主窗口一致的深色原神主题风格
        // 高度自适应：不再写死 Height，改为按内容 SizeToContent=Height 量测后钳到工作区上限
        // （内容超限时由下方两个列表回收剩余空间，见 Loaded 回调）。历史 bug：写死 720 且
        // NoResize，内容一长（如新增的拉取失败警告条）上下就被屏幕/窗口边裁掉，按钮够不到。
        var window = new System.Windows.Window
        {
            Title = "绑定联机锄地配置组",
            Width = 460,
            SizeToContent = System.Windows.SizeToContent.Height,
            WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner,
            Owner = System.Windows.Application.Current?.MainWindow,
            WindowStyle = System.Windows.WindowStyle.SingleBorderWindow,
            ResizeMode = System.Windows.ResizeMode.CanResize,
            MinWidth = 460,
            MaxWidth = 720,
            // 下限：标题 + 一小段列表 + 按钮至少可见（实际会被工作区封顶下调，见 SourceInitialized）
            MinHeight = 320,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        MemberDialogTheme.Apply(window);

        // 滚动条统一为整体鎏金细窄款：把 App.xaml 的 GoldScrollViewer 作为"隐式样式"放进弹窗资源，
        // 覆盖弹窗内所有未显式指定样式的 ScrollViewer —— 含中间区、两个 ListBox 模板内部的
        // ScrollViewer、以及「完成后动作」下拉框 Popup 里的列表，避免出现系统默认灰白滚动条。
        // 与 DodocoPage.xaml 的隐式 ScrollViewer 样式同一做法（该模式已在该页验证可用）。
        // 必须在构建/挂载内容之前设置，隐式样式才能对整棵树生效。
        if (Application.Current?.TryFindResource("GoldScrollViewer") is Style goldScrollViewer)
        {
            window.Resources[typeof(System.Windows.Controls.ScrollViewer)] = goldScrollViewer;
        }

        // 颜色常量
        var gold = System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D);
        var goldDeep = System.Windows.Media.Color.FromRgb(0xC9, 0xA5, 0x3F);
        var dim = System.Windows.Media.Color.FromRgb(0x9C, 0x97, 0xC0);
        var white = System.Windows.Media.Color.FromRgb(0xF4, 0xF2, 0xFA);
        var cardBg = System.Windows.Media.Color.FromArgb(0xCC, 0x26, 0x23, 0x4E);
        var cardEdge = System.Windows.Media.Color.FromArgb(0x47, 0xD4, 0xAF, 0x37);

        var panel = new System.Windows.Controls.Grid { Margin = new System.Windows.Thickness(16) };
        // 三段式布局：标题/缓存提示（固定）｜可滚动内容区（占满剩余）｜按钮（固定钉底）。
        // 关键：中间区必须能滚动——200% 缩放下逻辑工作区只有 672 DIP，窗口再"自适应"也放不下全部内容，
        // 没有滚动容器时 WPF 只会把超出部分裁掉（表现为底部按钮被截），Star 行救不了：
        // 内容的最小高度之和一旦超过可用高度，裁剪不可避免。
        panel.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto }); // 标题
        panel.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto }); // 缓存提示
        panel.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) }); // 可滚动内容（已选/可选列表 + 完成后动作 + 警告）
        panel.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new System.Windows.GridLength(10) }); // 间距
        panel.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto }); // 按钮（钉底，永不被裁）

        // 标题
        var titleLabel = new System.Windows.Controls.TextBlock
        {
            Text = "绑定联机锄地配置组",
            FontSize = 15,
            FontWeight = System.Windows.FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(gold),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new System.Windows.Thickness(0, 0, 0, 0)
        };
        System.Windows.Controls.Grid.SetRow(titleLabel, 0);
        panel.Children.Add(titleLabel);

        // 如果是缓存数据，添加提示行（与 ShowConfigSelectionDialog 样式一致）
        if (isCached)
        {
            var cacheHint = new System.Windows.Controls.TextBlock
            {
                Text = "⚠ 该成员 BGI 未连接，以下为缓存配置，执行前请确认 BGI 已启动",
                FontSize = 11,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD9, 0xA8, 0x4E)),
                TextWrapping = System.Windows.TextWrapping.Wrap,
                Margin = new System.Windows.Thickness(0, 4, 0, 4)
            };
            System.Windows.Controls.Grid.SetRow(cacheHint, 1);
            panel.Children.Add(cacheHint);
        }

        // ========== 可滚动内容区（已选列表 + 可选列表 + 完成后动作 + 拉取失败警告）==========
        // 内容放 StackPanel，外层套 ScrollViewer：内容装得下时自然铺开不显示滚动条，
        // 装不下（高缩放/小屏/条目多）时中间区滚动，标题与底部按钮始终可见可点。
        var scrollContent = new System.Windows.Controls.StackPanel();

        // 绑定契约必须在用户编辑时可见：服务端原先只在批次注册后以 batch_layout_mismatch 拒绝，
        // 这里提前说明“每个位置的类型/顺序一致”与“名称可不同”的边界，避免把业务名称误当成硬匹配键。
        var bindingRuleHint = new System.Windows.Controls.Border
        {
            CornerRadius = new System.Windows.CornerRadius(6),
            BorderThickness = new System.Windows.Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x55, 0xE8, 0xC9, 0x6D)),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x24, 0xE8, 0xC9, 0x6D)),
            Padding = new System.Windows.Thickness(8, 6, 8, 6),
            Margin = new System.Windows.Thickness(0, 0, 0, 8)
        };
        var bindingRuleText = new System.Windows.Controls.TextBlock
        {
            Text = "配置组须包含「锄地一条龙」任务，各成员绑定数量和顺序须一致。",
            FontSize = 10.5,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0xDC, 0xA0)),
            TextWrapping = System.Windows.TextWrapping.Wrap
        };
        bindingRuleHint.Child = bindingRuleText;
        scrollContent.Children.Add(bindingRuleHint);

        // ========== 已选配置组列表（带排序） ==========
        var selectedBorder = new System.Windows.Controls.Border
        {
            CornerRadius = new System.Windows.CornerRadius(8),
            BorderThickness = new System.Windows.Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(cardEdge),
            Background = new System.Windows.Media.SolidColorBrush(cardBg),
            Padding = new System.Windows.Thickness(8)
        };

        var selectedInnerPanel = new System.Windows.Controls.StackPanel();

        var selectedHeader = new System.Windows.Controls.TextBlock
        {
            Text = "已选配置组（上下箭头排序）",
            FontSize = 11,
            Foreground = new System.Windows.Media.SolidColorBrush(gold),
            Margin = new System.Windows.Thickness(4, 2, 0, 6)
        };
        selectedInnerPanel.Children.Add(selectedHeader);

        var selectedListBox = new System.Windows.Controls.ListBox
        {
            // 高度随条目自适应：MinHeight 保证空列表也占位，MaxHeight 防止条目过多时把窗口顶爆
            MinHeight = 60,
            MaxHeight = 220,
            BorderThickness = new System.Windows.Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            FontSize = 12
        };
        System.Windows.Controls.ScrollViewer.SetVerticalScrollBarVisibility(selectedListBox, System.Windows.Controls.ScrollBarVisibility.Auto);
        System.Windows.Controls.ScrollViewer.SetHorizontalScrollBarVisibility(selectedListBox, System.Windows.Controls.ScrollBarVisibility.Disabled);
        // 当前已选配置组列表（可修改的副本）。改别人时用对方的已选配置组（来自服务端同步），改自己用本机绑定。
        // 遥控器模式：从执行端成员取已绑定的配置组（本机无 BGI，无本地配置）。
        // [fix 2026-09-13] 已选回填必须带 [配置]/[一条龙] 类型前缀：配置与广播里只存裸名，
        // 裸名回填后保存解析（无前缀→默认 group）会把一条龙绑定静默翻成配置组，
        // 下次触发按 start_group 下发 → BGI 报"配置组不存在"（实机事故：[一条龙]联机锄地
        // 在改「完成后动作」的保存中被翻成配置组）。类型来源：本机改自己用
        // _config.OnlineHoeingGroupTypes（权威）；其余按可选列表归属推断；两头都不在的陈旧条目原样展示。
        string PrefixSelected(string name, string? type)
        {
            if (type == "onedragon") return "[一条龙]" + name;
            if (type == "group") return "[配置]" + name;
            if (allOneClicks.Contains(name)) return "[一条龙]" + name;
            if (allGroups.Contains(name)) return "[配置]" + name;
            return name;
        }
        var currentSelected = new System.Collections.ObjectModel.ObservableCollection<string>(
            rawSelected.Select((n, i) => PrefixSelected(n, savedTypes.Length > i ? savedTypes[i] : null)));
        var initialSelection = currentSelected.ToArray();
        var purchaseRoomProfile = isOtherRoom ? _config?.RoomProfiles.FirstOrDefault(p => p.Id == otherSession!.ProfileId) : _config?.ActiveRoomProfile;
        string[] SelectedGroupNames() => currentSelected.Where(s => !s.StartsWith("[一条龙]", StringComparison.Ordinal))
            .Select(s => s.StartsWith("[配置]", StringComparison.Ordinal) ? s[4..] : s).ToArray();
        bool IsPurchaseSelection()
        {
            var groupNames = SelectedGroupNames();
            if (ArtifactsPurchaseBinding.FindGroup(groupNames, null, purchaseTaskDefinitions, confirmedPurchaseGroup) != null) return true;
            // 只有未修改的原绑定且类型暂不可读时，用已确认房间用途维持界面；不把房名/新组名当作任务类型。
            return groupNames.Length > 0 && !ArtifactsPurchaseBinding.ResolveGroup(groupNames, null, purchaseTaskDefinitions).Known
                && currentSelected.SequenceEqual(initialSelection)
                && (purchaseRoomProfile?.ArtifactsPurchaseSettings != null || !isOtherRoom && IsArtifactsPurchaseRoom);
        }
        var expectedBindingRevision = OnlineHoeingBindingRevision(rawSelected, savedTypes);

        // 先声明可选列表框（供 RefreshAvailableList 使用）
        var availableListBox = new System.Windows.Controls.ListBox
        {
            // 同已选列表：随条目自适应，上限防止顶爆窗口
            MinHeight = 60,
            MaxHeight = 220,
            BorderThickness = new System.Windows.Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            FontSize = 12
        };
        System.Windows.Controls.ScrollViewer.SetVerticalScrollBarVisibility(availableListBox, System.Windows.Controls.ScrollBarVisibility.Auto);
        System.Windows.Controls.ScrollViewer.SetHorizontalScrollBarVisibility(availableListBox, System.Windows.Controls.ScrollBarVisibility.Disabled);

        // 刷新可选列表（排除已选的）
        System.Action RefreshAvailableList = null!;
        RefreshAvailableList = () =>
        {
            availableListBox.Items.Clear();
            // 配置组（前缀 [配置]）
            foreach (var g in allGroups)
            {
                if (currentSelected.Contains("[配置]" + g)) continue;
                var item = new System.Windows.Controls.ListBoxItem
                {
                    Content = "[配置]" + g,
                    Background = System.Windows.Media.Brushes.Transparent,
                    BorderThickness = new System.Windows.Thickness(0),
                    Foreground = new System.Windows.Media.SolidColorBrush(dim),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Padding = new System.Windows.Thickness(8, 2, 8, 2)
                };
                availableListBox.Items.Add(item);
            }
            // 一条龙（前缀 [一条龙]）
            foreach (var o in allOneClicks)
            {
                if (currentSelected.Contains("[一条龙]" + o)) continue;
                var item = new System.Windows.Controls.ListBoxItem
                {
                    Content = "[一条龙]" + o,
                    Background = System.Windows.Media.Brushes.Transparent,
                    BorderThickness = new System.Windows.Thickness(0),
                    Foreground = new System.Windows.Media.SolidColorBrush(dim),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Padding = new System.Windows.Thickness(8, 2, 8, 2)
                };
                availableListBox.Items.Add(item);
            }
        };

        // 刷新已选列表
        System.Action rebuildSelectedList = null!;
        rebuildSelectedList = () =>
        {
            selectedListBox.Items.Clear();
            for (int idx = 0; idx < currentSelected.Count; idx++)
            {
                var gName = currentSelected[idx];
                var item = new System.Windows.Controls.ListBoxItem
                {
                    Background = System.Windows.Media.Brushes.Transparent,
                    BorderThickness = new System.Windows.Thickness(0),
                    Padding = new System.Windows.Thickness(4, 2, 4, 2),
                    Focusable = false
                };

                var row = new System.Windows.Controls.Grid();
                row.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = System.Windows.GridLength.Auto }); // 序号
                row.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) }); // 名称
                row.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = System.Windows.GridLength.Auto }); // 上移
                row.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = System.Windows.GridLength.Auto }); // 下移
                row.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = System.Windows.GridLength.Auto }); // 删除

                // 序号徽章（金色胶囊）
                var badge = new System.Windows.Controls.Border
                {
                    CornerRadius = new System.Windows.CornerRadius(9),
                    Background = new System.Windows.Media.SolidColorBrush(gold),
                    Width = 22, Height = 22,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center,
                    Margin = new System.Windows.Thickness(0, 0, 6, 0)
                };
                var badgeText = new System.Windows.Controls.TextBlock
                {
                    Text = (idx + 1).ToString(),
                    FontSize = 11,
                    FontWeight = System.Windows.FontWeights.SemiBold,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16)),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center
                };
                badge.Child = badgeText;
                System.Windows.Controls.Grid.SetColumn(badge, 0);
                row.Children.Add(badge);

                // 配置组名称
                var nameText = new System.Windows.Controls.TextBlock
                {
                    Text = gName,
                    FontSize = 12,
                    Foreground = new System.Windows.Media.SolidColorBrush(white),
                    VerticalAlignment = System.Windows.VerticalAlignment.Center,
                    TextTrimming = System.Windows.TextTrimming.CharacterEllipsis,
                    ToolTip = gName,
                    Margin = new System.Windows.Thickness(0, 0, 6, 0)
                };
                System.Windows.Controls.Grid.SetColumn(nameText, 1);
                row.Children.Add(nameText);

                // 上移按钮
                var upBtn = new System.Windows.Controls.Button
                {
                    Content = "↑",
                    Width = 24, Height = 24,
                    Padding = new Thickness(0),
                    FontSize = 12,
                    FontWeight = System.Windows.FontWeights.Bold,
                    Foreground = new System.Windows.Media.SolidColorBrush(dim),
                    Background = System.Windows.Media.Brushes.Transparent,
                    BorderThickness = new System.Windows.Thickness(1),
                    BorderBrush = System.Windows.Media.Brushes.Transparent,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = "上移",
                    IsEnabled = idx > 0,
                    Margin = new System.Windows.Thickness(0, 0, 2, 0)
                };
                var capturedIdx = idx;
                var capturedName = gName;
                upBtn.Click += (_, _) =>
                {
                    var ci = currentSelected.IndexOf(capturedName);
                    if (ci > 0)
                    {
                        currentSelected.Move(ci, ci - 1);
                        rebuildSelectedList();
                        // 同步从可选列表取消选中该配置组
                        RefreshAvailableList();
                    }
                };
                System.Windows.Controls.Grid.SetColumn(upBtn, 2);
                row.Children.Add(upBtn);

                // 下移按钮
                var downBtn = new System.Windows.Controls.Button
                {
                    Content = "↓",
                    Width = 24, Height = 24,
                    Padding = new Thickness(0),
                    FontSize = 12,
                    FontWeight = System.Windows.FontWeights.Bold,
                    Foreground = new System.Windows.Media.SolidColorBrush(dim),
                    Background = System.Windows.Media.Brushes.Transparent,
                    BorderThickness = new System.Windows.Thickness(1),
                    BorderBrush = System.Windows.Media.Brushes.Transparent,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = "下移",
                    IsEnabled = idx < currentSelected.Count - 1,
                    Margin = new System.Windows.Thickness(0, 0, 2, 0)
                };
                downBtn.Click += (_, _) =>
                {
                    var ci = currentSelected.IndexOf(capturedName);
                    if (ci < currentSelected.Count - 1)
                    {
                        currentSelected.Move(ci, ci + 1);
                        rebuildSelectedList();
                        RefreshAvailableList();
                    }
                };
                System.Windows.Controls.Grid.SetColumn(downBtn, 3);
                row.Children.Add(downBtn);

                // 删除按钮
                var delBtn = new System.Windows.Controls.Button
                {
                    Content = "✕",
                    Width = 24, Height = 24,
                    Padding = new Thickness(0),
                    FontSize = 12,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0x8A, 0x6F)),
                    Background = System.Windows.Media.Brushes.Transparent,
                    BorderThickness = new System.Windows.Thickness(1),
                    BorderBrush = System.Windows.Media.Brushes.Transparent,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = "移除"
                };
                delBtn.Click += (_, _) =>
                {
                    currentSelected.Remove(capturedName);
                    rebuildSelectedList();
                    RefreshAvailableList();
                };
                System.Windows.Controls.Grid.SetColumn(delBtn, 4);
                row.Children.Add(delBtn);

                item.Content = row;
                selectedListBox.Items.Add(item);
            }
        };

        rebuildSelectedList();

        selectedInnerPanel.Children.Add(selectedListBox);
        selectedBorder.Child = selectedInnerPanel;
        scrollContent.Children.Add(selectedBorder);

        // ========== 可选配置组列表 ==========
        var availableBorder = new System.Windows.Controls.Border
        {
            CornerRadius = new System.Windows.CornerRadius(8),
            BorderThickness = new System.Windows.Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)),
            Padding = new System.Windows.Thickness(8),
            Margin = new System.Windows.Thickness(0, 10, 0, 0) // 原 Grid 行间距改由 Margin 提供
        };

        var availableInnerPanel = new System.Windows.Controls.StackPanel();

        var availableHeader = new System.Windows.Controls.TextBlock
        {
            Text = "可选配置组（点击添加）",
            FontSize = 11,
            Foreground = new System.Windows.Media.SolidColorBrush(dim),
            Margin = new System.Windows.Thickness(4, 2, 0, 2)
        };
        availableInnerPanel.Children.Add(availableHeader);

        // 添加任务说明
        var taskDesc = new System.Windows.Controls.TextBlock
        {
            Text = "[配置] = 上线任务（定时上线后自动执行）  [一条龙] = 一键锄地（手动触发）",
            FontSize = 10,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0x97, 0xC0)),
            TextWrapping = System.Windows.TextWrapping.Wrap,
            Margin = new System.Windows.Thickness(4, 0, 0, 4)
        };
        availableInnerPanel.Children.Add(taskDesc);

        // 保留事件绑定到已声明的 availableListBox
        // 点击可选列表项，添加到已选
        availableListBox.PreviewMouseDown += (sender, e) =>
        {
            var item = (e.OriginalSource as System.Windows.FrameworkElement)?.DataContext as System.Windows.Controls.ListBoxItem;
            if (item == null)
            {
                // 尝试从点击位置获取 ListBoxItem
                var dep = e.OriginalSource as System.Windows.DependencyObject;
                while (dep != null && !(dep is System.Windows.Controls.ListBoxItem))
                    dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
                if (dep is System.Windows.Controls.ListBoxItem li)
                    item = li;
            }
            // 通过命中测试找 ListBoxItem
            if (item == null)
            {
                var pos = e.GetPosition(availableListBox);
                var hit = availableListBox.InputHitTest(pos) as System.Windows.DependencyObject;
                while (hit != null && !(hit is System.Windows.Controls.ListBoxItem))
                    hit = System.Windows.Media.VisualTreeHelper.GetParent(hit);
                if (hit is System.Windows.Controls.ListBoxItem li2)
                    item = li2;
            }
            if (item != null && item.Content is string gName && !string.IsNullOrEmpty(gName))
            {
                currentSelected.Add(gName);
                rebuildSelectedList();
                RefreshAvailableList();
            }
        };

        RefreshAvailableList();

        availableInnerPanel.Children.Add(availableListBox);
        availableBorder.Child = availableInnerPanel;
        scrollContent.Children.Add(availableBorder);

        // 完成动作和等待期间任务共用被编辑执行端的目录，监控端不查本机任务。
        async Task<CompletionTargetCatalog?> LoadBindingCatalogAsync(string type, string name, string workflowId)
        {
            if (editsLocal) return await GetCompletionTargetCatalogService().LoadAsync(type, name, workflowId);
            var data = await PullMemberPolicyAsync(type, name, workflowId);
            if (data?.GetValueOrDefault("completionStartVersion") != CompletionTargetCatalogService.Version)
                return new CompletionTargetCatalog([], null, "执行端未确认执行起点协议，请更新并重新打开绑定。");
            var json = data.GetValueOrDefault("catalog");
            return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<CompletionTargetCatalog>(json);
        }
        async Task<CompletionTargetCatalog?> RefreshBindingCatalogAsync(string type, string name, string workflowId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CompletionTargetCatalog catalog;
            if (editsLocal)
                catalog = await RefreshCompletionCatalogAsync(type, name, workflowId, ct);
            else
            {
                var data = await PullMemberPolicyAsync(type, name, workflowId, ct, refresh: true);
                ct.ThrowIfCancellationRequested();
                if (data?.GetValueOrDefault("completionStartVersion") != CompletionTargetCatalogService.Version)
                    return new CompletionTargetCatalog([], null, "执行端未确认目录刷新，请确认目标成员在线并重试。");
                var json = data.GetValueOrDefault("catalog");
                catalog = (string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<CompletionTargetCatalog>(json))
                    ?? new CompletionTargetCatalog([], null, "执行端未返回任务目录，未确认刷新成功。");
            }
            ct.ThrowIfCancellationRequested();
            catalog = CompletionTargetCatalogService.ValidateExplicitRefreshCatalog(type, catalog);
            // 与完成动作面板使用同一份新目录；绑定项的可选列表和保存校验不能仍用旧缓存。
            if (catalog.ConfigGroups is { } groups && catalog.OneClickConfigs is { } oneClicks)
            {
                allGroups = groups.ToList();
                allOneClicks = oneClicks.ToList();
                RefreshAvailableList();
            }
            return catalog;
        }
        var completionScopeHint = (!editsLocal && !policyPullFailed && switchChoices == null ? "\n未取得可编辑的房间目录；请确认执行端已更新并重新打开绑定。" : "")
            + (string.IsNullOrWhiteSpace(remoteSwitchDescription) ? "" : "\n执行端当前已保存：" + remoteSwitchDescription);
        var completionPanel = new CompletionActionPanel(
            initialCompletion, allGroups, allOneClicks,
            "全员就绪触发上线锄地时会打断当前任务。" + (editsLocal
                ? "此处设置本机锄地正常完成后的动作。目标房间来自本机已保存的档案。"
                : $"此处设置 {policyPullDesc} 锄地正常完成后的动作。房间和任务来自该成员的执行端，保存至该执行端。")
                + completionScopeHint,
            LoadBindingCatalogAsync, completionStartSupported, () => NewDarkCombo(),
            refreshCatalog: RefreshBindingCatalogAsync, roomSwitchChoices: switchChoices);
        // A failed pull does not establish a default Stop/Resume. Show the last reported
        // summary, explicitly as unconfirmed, rather than a misleading disabled editor.
        if (policyPullFailed) completionPanel.Root.Visibility = Visibility.Collapsed;
        scrollContent.Children.Add(completionPanel.Root);
        CompletionActionPanel? waitingPanel = null;
        var waitingUnavailable = new TextBlock
        {
            Text = "未取得该执行端的等待期间任务配置，请确认助手已更新且在线，然后重新打开绑定。",
            FontSize = 11, Foreground = new System.Windows.Media.SolidColorBrush(dim),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed
        };
        scrollContent.Children.Add(waitingUnavailable);
        // 角色以绑定所来源的房间已有共享设置为准；未同步角色时仍允许设置主号任务。
        var ordinaryBindingHint = bindingRuleText.Text;
        var ordinaryCompletionHint = completionPanel.DescriptionBlock.Text;
        void RefreshPurchaseBindingControls()
        {
            var purchase = IsPurchaseSelection();
            titleLabel.Text = window.Title = purchase ? "绑定狗粮团购配置组" : "绑定联机锄地配置组";
            bindingRuleText.Text = purchase ? "配置组须包含「狗粮团购」任务。" : ordinaryBindingHint;
            completionPanel.DescriptionBlock.Text = purchase
                ? "主号个人配置组结清（包括批发B跳过及业务超时）后执行；占位小号等全批结清。"
                    + (editsLocal ? "" : $"\n此处设置 {policyPullDesc} 的团购完成后动作。房间和任务来自该成员的执行端，保存至该执行端。")
                    + completionScopeHint
                : ordinaryCompletionHint;
            var bindingRoles = isOtherRoom ? purchaseRoomProfile?.ArtifactsPurchaseSettings
                : EffectivePurchaseSettings(purchaseRoomProfile?.ArtifactsPurchaseSettings, _purchaseView);
            var showWaiting = purchase && bindingRoles?.HolderUids.Contains(bindingTargetUid) != true;
            if (showWaiting && initialPurchaseWaiting != null)
            {
                if (waitingPanel == null)
                {
                    waitingPanel = new CompletionActionPanel(initialPurchaseWaiting,
                        allGroups, allOneClicks, (editsLocal ? "本机主号" : "所选主号") + "上线但未轮到时执行；已有普通任务则继续原任务，轮到时按正常接管处理。"
                            + (editsLocal ? "" : "\n任务来自该成员的执行端，设置保存至该执行端的本房间档案。"),
                        LoadBindingCatalogAsync, createCombo: () => NewDarkCombo(), refreshCatalog: RefreshBindingCatalogAsync,
                        waitingTaskOnly: true);
                    scrollContent.Children.Add(waitingPanel.Root);
                }
                waitingPanel.Root.Visibility = Visibility.Visible;
            }
            else if (waitingPanel != null) waitingPanel.Root.Visibility = Visibility.Collapsed;
            waitingUnavailable.Visibility = showWaiting && initialPurchaseWaiting == null ? Visibility.Visible : Visibility.Collapsed;
        }
        currentSelected.CollectionChanged += (_, _) => RefreshPurchaseBindingControls();
        RefreshPurchaseBindingControls();

        // 未确认执行端当前配置时只提示重读，不提供默认值覆盖入口。
        var policyWarnBox = new System.Windows.Controls.Border
        {
            CornerRadius = new System.Windows.CornerRadius(6),
            BorderThickness = new System.Windows.Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD9, 0x77, 0x4E)),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x33, 0xD9, 0x77, 0x4E)),
            Padding = new System.Windows.Thickness(8, 6, 8, 6),
            Margin = new System.Windows.Thickness(0, 0, 0, 8),
            Visibility = policyPullFailed ? Visibility.Visible : Visibility.Collapsed
        };
        var policyWarnPanel = new System.Windows.Controls.StackPanel();
        var lastReportedAction = bindingMember?.HoeingCompletionAction;
        policyWarnPanel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = $"未取到 {policyPullDesc} 当前的「完成后动作」配置。请确认执行端在线并重新打开绑定，再保存完成后动作。"
                + (lastReportedAction == null ? "" : "\n最后上报（待核对）：" + lastReportedAction.Description),
            FontSize = 11,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0xB0, 0x8A)),
            TextWrapping = System.Windows.TextWrapping.Wrap
        });
        policyWarnBox.Child = policyWarnPanel;
        scrollContent.Children.Add(policyWarnBox);

        // 内容装入 ScrollViewer（垂直按需出滚动条；水平禁用，避免换行文本被拉成横向滚动）
        var contentScroll = new System.Windows.Controls.ScrollViewer
        {
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Disabled,
            Padding = new System.Windows.Thickness(0, 0, 2, 0), // 给滚动条留一点空隙
            Content = scrollContent
        };
        // 显式套用鎏金样式（不依赖隐式查找时机），保证这个主滚动条一定不是系统默认款
        if (Application.Current?.TryFindResource("GoldScrollViewer") is Style goldSvStyle)
            contentScroll.Style = goldSvStyle;
        System.Windows.Controls.Grid.SetRow(contentScroll, 2);
        panel.Children.Add(contentScroll);

        // ========== 按钮栏 ==========
        var btnPanel = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new System.Windows.Thickness(0, 10, 0, 0)
        };
        System.Windows.Controls.Grid.SetRow(btnPanel, 4);

        var cancelBtn = new System.Windows.Controls.Button
        {
            Content = "取消",
            Width = 80,
            Height = 30,
            Margin = new System.Windows.Thickness(0, 0, 8, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)),
            BorderThickness = new System.Windows.Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0))
        };
        cancelBtn.Click += (_, _) => window.Close();

        // 鎏金保存按钮
        var saveBtn = new System.Windows.Controls.Button
        {
            Content = "保存",
            Width = 80,
            Height = 30,
            Cursor = System.Windows.Input.Cursors.Hand,
            FontWeight = System.Windows.FontWeights.SemiBold,
            BorderThickness = new System.Windows.Thickness(0)
        };
        // 鎏金渐变背景
        saveBtn.Background = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        saveBtn.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16));
        // 远程保存依赖本窗口持有的原房间会话；不要在等待执行端回执时释放它。
        window.Closing += (_, e) => { if (!saveBtn.IsEnabled) e.Cancel = true; };
        saveBtn.Click += async (_, _) =>
        {
            if (!SameBindingContext())
            {
                MessageBox.Show("编辑期间房间连接或运行角色已变化，请关闭后重新打开绑定。", "绑定无法保存");
                return;
            }
            var selected = currentSelected.ToList();
            var bindingChanged = !selected.SequenceEqual(initialSelection, StringComparer.Ordinal);

            // 解析带前缀的名字为 (Name, Type) 元组
            var names = new List<string>();
            var types = new List<string>();
            foreach (var item in selected)
            {
                if (item.StartsWith("[一条龙]"))
                {
                    names.Add(item.Substring(5));
                    types.Add("onedragon");
                }
                else if (item.StartsWith("[配置]"))
                {
                    names.Add(item.Substring(4));
                    types.Add("group");
                }
                else
                {
                    // 无前缀（兼容旧数据/陈旧条目）：按可选列表归属推断类型，
                    // 防止一条龙被静默翻成配置组；两头都不在才默认 group
                    names.Add(item);
                    types.Add(allOneClicks.Contains(item) ? "onedragon" : "group");
                }
            }

            // 绑定校验前置到保存：名称/类型必须一一对应、类型不能未知、同类型同名不能重复，
            // 且当前列表可确认时必须确实存在。这样错误不会等到批次注册后才变成模糊的 layout 拒绝。
            var bindingValidation = OnlineHoeingBindingValidator.Validate(
                names, types, allGroups, allOneClicks, checkAvailability: bindingChanged);
            if (bindingChanged && !bindingValidation.IsValid)
            {
                MessageBox.Show(
                    "当前绑定不符合联机锄地规则：\n• " + string.Join("\n• ", bindingValidation.Errors),
                    "绑定无法保存", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 当前房间已经上报的在线成员如果有绑定，保存时直接校验结构；未上线成员暂不阻止配置，
            // 但一旦参加同一轮批次，服务端仍会要求其满足同一布局。
            string? layoutConflict = null;
            IEnumerable<(string PlayerName, bool OnlineReady, List<string>? GroupNames, List<string>? GroupTypes)> peerBindings = isOtherRoom
                ? GetOtherRoomPeersSnapshot(targetMember!)
                    .Where(p => p.Online && p.PlayerUid != bindingTargetUid && p.BgiStatus != "observer")
                    .Select(p => (p.PlayerName, p.OnlineReady, p.OnlineHoeingGroupNames, p.OnlineHoeingGroupTypes))
                : Members
                    .Where(m => m.Online && m.PlayerUid != bindingTargetUid && m.BgiStatus != "observer")
                    .Select(m => (m.PlayerName, m.OnlineReady, m.OnlineHoeingGroupNames, m.OnlineHoeingGroupTypes));
            var purchaseGroup = ArtifactsPurchaseBinding.FindGroup(names, types, purchaseTaskDefinitions, confirmedPurchaseGroup);
            var purchaseSelection = purchaseGroup != null || IsPurchaseSelection();
            foreach (var other in peerBindings.Where(_ => bindingChanged && !purchaseSelection))
            {
                var otherNames = other.GroupNames ?? [];
                if (otherNames.Count == 0)
                {
                    if (other.OnlineReady)
                        layoutConflict = $"成员「{other.PlayerName}」已经处于本轮上线状态，但还没有绑定任何项目。请先为其绑定至少一项。";
                }
                else
                {
                    var otherValidation = OnlineHoeingBindingValidator.Validate(
                        otherNames, other.GroupTypes);
                    layoutConflict = OnlineHoeingBindingValidator.CompareLayout(
                        bindingValidation, otherValidation, $"成员「{other.PlayerName}」");
                }

                if (layoutConflict != null) break;
            }
            if (layoutConflict != null)
            {
                // 调整全体绑定数量（例如 2 项改 3 项）时，逐个修改必然有一段时间不一致。
                // 允许用户确认后强制保存；服务端开批时仍按 batch_layout_mismatch 校验，结构未统一前该轮不会开始。
                var force = MessageBox.Show(
                    layoutConflict + "\n\n" +
                    "如果你正在统一调整所有成员的绑定数量或结构（例如大家从 2 项改为 3 项），可以选择「是」强制保存当前成员，然后逐个修改其他成员。\n\n" +
                    "注意：\n" +
                    "• 强制保存后，在所有参加本轮的在线成员结构一致之前，联机锄地无法开始（服务端会拒绝该批次）。\n" +
                    "• 请务必把其他所有成员都改成相同的数量和类型/顺序。\n\n" +
                    "是否强制保存？\n「是」= 强制保存　「否」= 返回修改",
                    "绑定结构不一致", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (force != MessageBoxResult.Yes) return;
                AddLog($"已选择继续保存结构不一致的绑定（{targetMember?.PlayerName ?? _config?.PlayerName ?? "本机"}：{OnlineHoeingBindingValidator.DescribeLayout(bindingValidation.Types)}）；所有成员结构统一前无法开始联机锄地");
            }

            if (!completionPanel.TryGetChanges(out var completion, out var completionError))
            {
                MessageBox.Show(completionError, "完成后动作无法保存", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (completion?.HasSpecifiedTask == true && editsLocal)
            {
                completionError = await GetCompletionTargetCatalogService().ValidateAsync(completion.RoomSwitch != null
                    ? completion.PostSwitchTask() : completion);
                if (completionError != null)
                {
                    MessageBox.Show(completionError, "完成后动作无法保存", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
            var completionDesc = completion == null ? null : CoordinatedCompletionAction.FromSettings(completion).Description;
            TaskConflictPolicySettings? purchaseWaiting = null;
            if (purchaseSelection && waitingPanel?.Root.Visibility == Visibility.Visible)
            {
                if (!waitingPanel.TryGetChanges(out purchaseWaiting, out var waitingError))
                { MessageBox.Show(waitingError, "等待期间任务无法保存", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                if (editsLocal && purchaseWaiting?.Policy == TaskConflictPolicy.RunSpecified
                    && await GetCompletionTargetCatalogService().ValidateAsync(purchaseWaiting) is { } invalidWaiting)
                { MessageBox.Show(invalidWaiting, "等待期间任务无法保存", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            }

            if (editsLocal)
            {
                try
                {
                    if (bindingChanged || completion != null || purchaseWaiting != null)
                    {
                        SaveOnlineHoeingRoomFields(bindingChanged ? names : null, bindingChanged ? types : null,
                            completion, editBaseline, updateArtifactsPurchaseBinding: bindingChanged, artifactsPurchaseGroup: purchaseGroup,
                            purchaseWaitingTask: purchaseWaiting);
                        if (bindingChanged) AddLog(purchaseGroup != null
                            ? $"已绑定狗粮团购配置组: {string.Join(" → ", names)}"
                            : $"已绑定联机锄地配置组（按顺序执行）: {string.Join(" → ", names)}");
                        if (completion != null) AddLog($"已保存{(purchaseSelection ? "团购" : "上线锄地")}「完成后动作」: {completionDesc}");
                        if (purchaseWaiting != null) AddLog("[狗粮团购] 已保存本机等待期间任务");
                        _ = ReportStatusAsync();
                    }
                    window.Close();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "绑定或完成后动作未确认保存", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return;
            }

            if (string.IsNullOrWhiteSpace(bindingTargetUid) || bindingMember == null || !SameBindingContext()
                || (isOtherRoom ? otherSession is not { IsConnected: true } : _signalRClient is not { IsConnected: true }))
            {
                MessageBox.Show("原房间连接或成员不可用，未发送绑定设置。", "绑定无法保存");
                return;
            }
            var pushName = isOtherRoom ? $"「{otherRoomLabel}」的 {policyPullDesc}" : policyPullDesc;
            var combined = bindingChanged && (completion != null || purchaseWaiting != null) && bindingTarget is { ProfileId.Length: > 0 };
            scrollContent.IsEnabled = cancelBtn.IsEnabled = saveBtn.IsEnabled = false;
            try
            {
                if (bindingChanged && !combined)
                {
                    var command = new RemoteCommand
                    {
                        Cmd = "bind_hoeing_group", Sender = _config?.PlayerName ?? "",
                        SenderUid = otherSession?.SpectatorUid ?? editBaseline.Uid, Target = [bindingTargetUid],
                        CommandId = Guid.NewGuid().ToString("N"), Params = new()
                        {
                            ["groupNames"] = names, ["groupTypes"] = types, ["groupIndex"] = 0,
                            ["expectedBindingRevision"] = expectedBindingRevision
                        }
                    };
                    bindingTarget?.Address(command);
                    if (isOtherRoom)
                    {
                        if (!await otherSession!.SendRemoteCommandAsync(command))
                            throw new InvalidOperationException("原房间连接已断开，绑定名单未发送。");
                    }
                    else await _signalRClient!.SendRemoteCommandAsync(command);
                    AddLog($"已向 {pushName} 发送绑定名单（尚未确认执行端保存）：{string.Join(" → ", names)}");
                }
                if (completion != null || purchaseWaiting != null)
                {
                    var parameters = completion != null ? CompletionPolicyFields.Parameters(completion)
                        : new Dictionary<string, object> { ["completionStartVersion"] = CompletionTargetCatalogService.Version };
                    if (purchaseWaiting != null)
                        parameters[TaskPolicySyncService.PurchaseWaitingTaskField] = JsonSerializer.Serialize(purchaseWaiting);
                    if (combined)
                    {
                        // 同时编辑名单和任务策略，在执行端一次核对、落盘；不能先改半份绑定。
                        parameters["memberBindingNames"] = JsonSerializer.Serialize(names);
                        parameters["memberBindingTypes"] = JsonSerializer.Serialize(types);
                        parameters["expectedBindingRevision"] = expectedBindingRevision;
                    }
                    if (completion != null) AddLog($"正在向 {pushName} 回传{(purchaseGroup != null ? "狗粮团购" : "上线锄地")}「完成后动作」：{completionDesc}");
                    if (purchaseWaiting != null) AddLog($"正在向 {pushName} 回传狗粮团购等待期间任务");
                    var result = await policySync!.PushMemberAsync(bindingTargetUid, bindingTarget, parameters, remoteCompletionBaseline);
                    if (result is not { ok: true }) throw new InvalidOperationException(result?.message ?? "执行端保存未确认，请重新打开绑定核对。");
                    if (completion != null) AddLog($"{pushName} 已确认保存：{completionDesc}");
                    if (purchaseWaiting != null) AddLog($"{pushName} 已确认保存等待期间任务");
                    // 旧的普通动作继续镜像；房间档案和个人等待任务绝不写入监控端的档案。
                    if (completion != null && isSelf && _config?.ObserverMode == true && completion.RoomSwitch == null
                        && initialCompletion.RoomSwitch == null && editBaseline.Completion.RoomSwitch == null)
                    {
                        try { SaveOnlineHoeingRoomFields(null, null, completion, editBaseline, allowObserverMirror: true); }
                        catch (Exception ex) { throw new InvalidOperationException("执行端已保存，但本机镜像未确认：" + ex.Message); }
                    }
                }
                else AddLog("完成后动作未修改，保留原设置。");
                saveBtn.IsEnabled = true;
                window.Close();
            }
            catch (Exception ex)
            {
                AddLog($"{pushName} 的绑定保存结果：{ex.Message}");
                MessageBox.Show(ex.Message, "绑定或完成后动作未确认保存", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally { scrollContent.IsEnabled = cancelBtn.IsEnabled = saveBtn.IsEnabled = true; }
        };

        btnPanel.Children.Add(cancelBtn);
        btnPanel.Children.Add(saveBtn);
        panel.Children.Add(btnPanel);
        window.Content = panel;

        // 高度自适应 + 位置钳制：按内容量测（SizeToContent=Height），并用"所在显示器的逻辑工作区"封顶。
        // DPI 关键点：2560x1344 @200% 缩放下逻辑工作区只有 1280x672 DIP（rcWork 已排除任务栏），
        // 内容自然高度约 730 DIP，超出即被裁；而 CenterOwner 只按属主窗口居中、根本不管任务栏，
        // 属主靠下时弹窗底部会直接伸进任务栏被盖住——所以尺寸和位置都必须显式钳到工作区内。
        // 中间区是 ScrollViewer，装不下时滚动而非裁剪，按钮永远可见。
        // 显示器按 Owner 定位：此刻弹窗自身尚未居中，用自身句柄可能取到错误的屏幕。
        var owner = window.Owner;
        window.SourceInitialized += (_, _) =>
        {
            if (Helpers.DpiAwarenessController.GetLogicalWorkAreaRect(window, owner) is not { } wa) return;
            const double margin = 12;
            double maxW = Math.Max(300, wa.Width - margin * 2);
            double maxH = Math.Max(240, wa.Height - margin * 2);
            window.MaxWidth = Math.Min(window.MaxWidth, maxW);
            window.MaxHeight = maxH;
            // 极端小屏下 Min 不得大过 Max，否则 WPF 以 Min 为准又会被裁
            if (window.MinWidth > maxW) window.MinWidth = maxW;
            if (window.MinHeight > maxH) window.MinHeight = maxH;
            // 首帧位置：尚无量测高度，用最坏情况（MaxHeight）先摆一个必定落在工作区内的位置
            Helpers.DpiAwarenessController.PlaceWithinWorkArea(window, wa, maxH, margin);
        };

        // 兜底 + 收口：SourceInitialized 取不到工作区时再钳一次；随后按真实高度重新摆正，
        // 并把 SizeToContent 转 Manual —— 否则 CanResize 下用户拖拽高度会被 SizeToContent
        // 立刻按内容复原（表现为"拉不动"）。
        window.Loaded += (_, _) =>
        {
            var wa = Helpers.DpiAwarenessController.GetLogicalWorkAreaRect(window);
            if (wa is { } area)
            {
                if (double.IsPositiveInfinity(window.MaxHeight))
                {
                    double maxH = Math.Max(240, area.Height - 24);
                    window.MaxHeight = maxH;
                    if (window.MinHeight > maxH) window.MinHeight = maxH;
                }
            }
            if (window.SizeToContent != System.Windows.SizeToContent.Manual)
            {
                window.SizeToContent = System.Windows.SizeToContent.Manual;
                window.Height = window.ActualHeight;
            }
            // 量测完成后按真实高度重新居中一次（高度已 ≤ 工作区，故必然完全可见）
            if (wa is { } area2)
                Helpers.DpiAwarenessController.PlaceWithinWorkArea(window, area2, window.ActualHeight, 12);
            // 诊断探针：实机核对"封顶值/最终高度/位置/是否仍被任务栏盖住"
            Helpers.DpiAwarenessController.LogDialogMetrics(
                "bind_dialog/Loaded",
                $"max={window.MaxHeight:F1} actual={window.ActualHeight:F1} min={window.MinHeight:F1} " +
                $"top={window.Top:F1} bottom={window.Top + window.ActualHeight:F1} " +
                $"workBottom={(wa is { } a3 ? a3.Bottom : -1):F1} scrollable={contentScroll.ScrollableHeight:F1}");
        };

        window.ShowDialog();
    }

    /// <summary>
    /// 代码构建弹窗共用的深色下拉框。优先应用 App.xaml 应用级资源中的 GoldComboBox/GoldComboItem
    /// 暗色金样式（含下拉弹出层配色，见 App.xaml）；应用未初始化等极端情况下找不到资源时，
    /// 退化为手工配色的深色框（下拉弹出层为系统默认样式，仅兜底）。
    /// </summary>
    private static ComboBox NewDarkCombo(double width = 0)
    {
        var combo = new ComboBox
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x23, 0x4E)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF2, 0xFA)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0xD4, 0xAF, 0x37)),
            BorderThickness = new Thickness(1),
            FontSize = 12,
            Padding = new Thickness(6, 3, 6, 3),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (Application.Current?.TryFindResource("GoldComboBox") is Style comboStyle)
            combo.Style = comboStyle;
        if (Application.Current?.TryFindResource("GoldComboItem") is Style itemStyle)
            combo.ItemContainerStyle = itemStyle;
        if (width > 0) combo.Width = width;
        return combo;
    }

    /// <summary>完全退出助手软件（先弹确认框）。</summary>
    private void OnExit()
    {
        var result = MessageBox.Show("是否完全退出 Nexus-BGI 联机助手？", "退出确认",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result == MessageBoxResult.Yes)
        {
            Application.Current.Shutdown();
        }
    }

    /// <summary>
    /// 应用完全退出时集中释放后台资源，避免进程残留（任务管理器里 MultiplayerHoeingAssistant.exe 反复存留）。
    /// Application.Shutdown() 会同步触发 App.OnExit，再由 App 在此调用本方法：
    /// 逐项断开 SignalR 连接、停止全部业务定时器、释放进程监控与命令执行器。
    /// 仅新增清理逻辑，不改变进程退出前任何现有功能行为（对运行中状态零影响）。
    /// </summary>
    public void Shutdown()
    {
        _disposing = true; // R4.8 二轮（阻断4）：此后的日志回调跳过 UI 派发，避免与退出路径等待互等
        Interlocked.Exchange(ref _hoeingPagePerfLog, null)?.Dispose();
        _potLifetime.Cancel();
        _potTimer?.Dispose();
        StopManagedHolderLoop();
        StopAllRoomSpectators();
        StopRoomOrchestrationMonitor();
        CancelWaitingAssistantRoomSwitch();
        StopBgiRoomMailbox();
        _startupBgiUpdateRequest?.Cancel();
        StopBgiUpdateCoordinationWatcher();
        DisposeRegisters();
        StopSignalRRecovery();
        // R4.10 终审复核（重要2/3）退出协议：捕获段前移——同锁内「标志置位（幂等）+捕获引用+字段脱离」原子完成，
        // 后续任何清理抛异常都不得跳过宿主收敛（finally 保证到达）；锁外有界 ShutdownAsync（不持锁等待异步关闭）；
        // 此后 getter 见 _disposing 拒绝重建；退出前已取得宿主的调用方由宿主自身 _shutdown 守卫响亮拒绝新工作。
        // 口径：已消除首访构造漏捕获竞态；已捕获实例进入 best-effort 关闭（锁外最多等 12s，超时仅结束本次等待、不终止关闭任务）。
        TaskCenterHost? hostToShutdown;
        lock (_taskCenterHostGate)
        {
            _disposing = true; // 幂等（上行已置位）；与取引用/置空同临界区
            hostToShutdown = _taskCenterHost;
            _taskCenterHost = null;
        }
        try
        {
        _roomPickerStop?.Cancel();
        _localConfigChannel?.Dispose();
        _localCenterChannel?.Dispose();
        _localConfigChannel = null;
        // 断开 SignalR 连接（HubConnection 未 Dispose 会持有网络连接/心跳定时资源）
        var signalR = _signalRClient;
        _signalRClient = null;
        if (signalR != null)
        {
            // OnExit 是同步回调，无法阻塞等待；以 fire-and-forget 异步断开。
            // 内部已 try-catch 观察异常，避免退出路径产生未观察任务异常触发全局弹窗。
            _ = ReleaseSignalRAsync(signalR);
        }

        // 停止全部业务定时器（状态上报 10s / 首次连接失败重试 10s / 定时上线 30s / 恢复原任务 10s / [冷却倒计时] 防抖倒计时 1s）
        _statusTimer?.Dispose();
        _statusTimer = null;
        _purchaseTimer?.Dispose();
        _purchaseTimer = null;
        _retryTimer?.Dispose();
        _retryTimer = null;
        _onlineTimer?.Dispose();
        _onlineTimer = null;
        _resumeTimeoutTimer?.Dispose();
        _resumeTimeoutTimer = null;
        StopOnlineDebounceCountdown();
        _debounceCountdownTimer = null;

        // 释放进程监控（内部 5 秒守护 Timer）与命令执行器（依赖进程监控）
        _processMonitor?.Dispose();
        _processMonitor = null;
        _commandExecutor = null;

        }
        finally
        {
            // [R4.8] 任务中心宿主退出收敛（在飞运行终态化为 Unknown/Interrupted，内部 10s 预算）；
            // 线程池等待避免 UI 同步上下文死锁；退出路径异常吞掉不阻断进程退出
            try
            {
                if (hostToShutdown is { } tc)
                    Task.Run(tc.ShutdownAsync).Wait(TimeSpan.FromSeconds(12));
            }
            catch { /* 退出路径不阻断 */ }
            finally
            {
                // Host cancellation and exit observation still need the original IPC client.
                _externalClient?.Dispose();
                _externalClient = null;
            }
        }
    }

    /// <summary>后台异步断开 SignalR 连接；退出路径异常仅写日志，不影响进程退出。</summary>
    private static async Task ReleaseSignalRAsync(SignalRClient client)
    {
        try
        {
            await client.DisposeAsync();
        }
        catch (Exception ex)
        {
            // 退出路径：连接关闭失败不影响进程退出，仅记录到助手运行日志
            try
            {
                var logDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "log");
                System.IO.Directory.CreateDirectory(logDir);
                var logPath = System.IO.Path.Combine(logDir, $"assistant_runtime.{DateTime.Now:yyyy-MM-dd}.s{System.Diagnostics.Process.GetCurrentProcess().SessionId}.log");
                System.IO.File.AppendAllText(logPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [EXIT_CLEANUP] SignalR 断开失败: {ex.Message}\n");
            }
            catch
            {
                // 日志写入失败不影响退出
            }
        }
    }

    /// <summary>
    /// 刷新助手所有状态：断开并重建 SignalR 连接（重新加入控制房间，服务端会重新广播所有
    /// 玩家最新状态 → OnPlayersUpdated 刷新成员列表），等效于"重新加载页面"，用于界面异常时恢复。
    /// 刷新期间保留本机配置、本机命令执行器与连接参数（ServerUrl/房间码/密码/UID/队UID）。
    /// </summary>
    private async Task<bool> RefreshAsync()
    {
        if (RoomSwitchBlocksRoomOperations) return false;
        if (!TryEnterConfigTransferOperation("connection_refresh", out var transferOperation)) return false;
        using var configTransferOperation = transferOperation;
        // 离线优先：单机模式下不发起连接，刷新无意义（本地状态采集循环独立运行，不靠刷新驱动）
        if (IsStandaloneMode)
        {
            AddLog("当前为单机模式，刷新已忽略（切到在线后再刷新）");
            return false;
        }
        // 防重入：连点"刷新房间"时后到的刷新不能把先建好的连接 Dispose 掉（详见 _refreshRunning 注释）
        if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0) return false;
        // 先建立新连接再切换所有权。旧连接在新连接成功前继续承载联机批次和远程控制，
        // 避免刷新动作制造“控制房间未连接”的人为断档。
        SignalRClient? old = null;
        SignalRClient? pendingClient = null;
        try
        {
            AddLog("正在刷新助手状态...");
            // 1. 停止首次连接失败的重试 Timer，避免与重建后的重试叠加。
            //    [离线优先] 状态采集 Timer（_statusTimer）刻意不停：采集是本地事实源，刷新期间继续刷新快照；
            //    定时器统一经 EnsureStatusTimerStarted 幂等启动，无重复上报风险。
            StopSignalRRecovery();
            _retryTimer?.Dispose();
            _retryTimer = null;

            // 2. 用同一份连接参数预建连接（重新加入房间 → 服务端重新广播所有玩家最新状态）。
            //    [F9-2] 创建/接线/参数/接管已收拢为共用原语（见 MainViewModel.SignalR.cs）
            old = _signalRClient;
            if (_config != null)
            {
                pendingClient = CreateWiredSignalRClient();
                using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await ConnectSignalRWithConfigAsync(pendingClient, connectTimeout.Token,
                    "刷新完成，已重新建立连接", fireRefreshCompleted: true);
                // 刷新连接在飞期间用户切到离线：销毁刚到手的连接，不接管
                if (IsStandaloneMode)
                {
                    await pendingClient.DisposeAsync();
                    pendingClient = null;
                    IsConnected = false;
                    AddLog("单机模式已开启，放弃本次刷新建立的连接");
                    return false;
                }
                // The serialized connection helper has already adopted this client.
                pendingClient = null; // 所有权已移交 _signalRClient
                if (old != null && !ReferenceEquals(old, _signalRClient))
                {
                    try { await old.DisposeAsync(); } catch { /* 旧连接清理不影响新连接 */ }
                }
                RefreshRoomSpectators();
                return _signalRClient is { IsControlRoomReady: true };
            }
        }
        catch (Exception ex)
        {
            if (pendingClient != null)
            {
                try { await pendingClient.DisposeAsync(); } catch { /* 销毁失败不影响重试 */ }
            }
            // 新连接失败时，健康的旧连接仍是有效控制面；只有旧连接也已失效才交给重试链。
            if (old is { IsControlRoomReady: true, IsRetired: false }
                && old.ControlContext == CurrentControlContext()
                && ReferenceEquals(_signalRClient, old) && !IsStandaloneMode)
            {
                _signalRClient = old;
                IsConnected = true;
                AddLog($"刷新失败，保留现有控制连接: {ex.Message}");
            }
            else
            {
                if (old != null && ReferenceEquals(_signalRClient, old))
                    _signalRClient = null;
                try { if (old != null) await old.DisposeAsync(); } catch { /* 旧连接清理不影响重试 */ }
                IsConnected = false;
                AddLog($"刷新失败: {ex.Message}");
                // 刷新失败后回到 10 秒重试；连接尝试本身有 20 秒上限，不再把助手挂在无界等待中。
                if (!IsStandaloneMode)
                    StartSignalRRetryTimer(fireRefreshCompletedOnSuccess: true);
            }
        }
        finally
        {
            _refreshRunning = 0;
        }
        return false;
    }

    /// <summary>服务端因超时清除了本机当前武装中的上线意图时，同步将本地状态机归零，避免残留 Armed。</summary>
    private void SyncServerExpiredOnlineIntent(SignalRClient client, ControlRoomPlayer player)
    {
        if (!ReferenceEquals(client, _signalRClient) || RoomSwitchBlocksRoomOperations || !IsExecutorMode) return;
        if (_config is null || !string.Equals(player.PlayerUid, _config.PlayerUid, StringComparison.Ordinal)) return;
        if (!string.IsNullOrEmpty(player.ClientInstanceId)
            && !string.Equals(player.ClientInstanceId, _config.ClientInstanceId, StringComparison.Ordinal)) return;
        if (player.OnlineReady || player.ExpiredOnlineEventGeneration <= 0) return;
        // 控制房租约超时不是用户撤回；团购先向原房间查询实际登记、派工与停止事实。
        if (IsArtifactsPurchaseRoom && _purchaseState is { Revoked: false, OnlineGeneration: > 0 } state
            && state.Identity == PurchaseIdentity() && state.OnlineGeneration == player.ExpiredOnlineEventGeneration
            && _intentLifecycle.ArmedOnlineGeneration == state.OnlineGeneration)
        {
            ObserveOnlineTask(PollArtifactsPurchaseRoomAsync(client), "控制房上线过期后复核团购");
            return;
        }
        // A recoverable ordinary lease is just a transport reservation; its stable
        // generation may still be waiting. Ask the original server instead of
        // treating lease expiry as an explicit stop.
        if (_intentLifecycle.ReadOrdinaryPending(player.ExpiredOnlineEventGeneration) is { DispatchServerEpoch: not null, Origin.Pot: false } pending)
        {
            _intentLifecycle.NoteReportPending(pending.Generation);
            ObserveOnlineTask(ResumeOrdinaryOnlineAsync(), "服务端租约过期后核对原上线");
            return;
        }
        _intentLifecycle.OnServerOnlineExpired(player.ExpiredOnlineEventGeneration);
    }

    /// <summary>把 SignalR 的成员/命令/入房被拒事件接到 MainViewModel（在重建连接时复用同一组订阅逻辑）。</summary>
    private void WireSignalRClient(SignalRClient client)
    {
        // 绑定日志回调（探针日志输出到助手界面）
        client.OnLog = msg => Application.Current.Dispatcher.Invoke(() => AddLog(msg));
        WireMistletoeWeb(client);
        WireRoomExecutionSettings(client);
        client.CanReceiveUuLaunch = () => !_disposing && !RoomSwitchBlocksRoomOperations && ReferenceEquals(client, _signalRClient)
            && _config is { ObserverMode: false } config && config.PlayerUid == client.DesktopControlUid
            && RoomCode == client.CurrentRoomCode && RoomServerAddress.Same(config.ServerUrl, client.CurrentServerUrl);

        client.OnPlayersUpdated += update =>
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (!AcceptAssistantRoomMembers(client, update)) return;
                var perfLog = _hoeingPagePerfLog;
                var perfStart = perfLog?.Timestamp() ?? 0;
                // 单成员合并/新增：已存在按 uid 原地逐字段更新，不存在则轮换头像新增到末尾。
                void UpsertMember(ControlRoomPlayer np)
                {
                    var existing = Members.FirstOrDefault(m => m.PlayerUid == np.PlayerUid);
                    if (existing != null)
                    {
                        existing.ApplyAvatar(np.Avatar, client.CurrentServerUrl, _config?.BypassSystemProxy == true);
                        existing.PlayerName = np.PlayerName;
                        existing.ClientInstanceId = np.ClientInstanceId;
                        existing.MachineId = np.MachineId;
                        existing.Online = np.Online;
                        existing.IsSelf = np.PlayerUid == _config?.PlayerUid;
                        existing.IsObserverMode = IsObserverMode;
                        existing.BgiStatus = np.BgiStatus;
                        existing.BgiVersion = np.BgiVersion;
                        existing.ConfigGroups = np.ConfigGroups;
                        existing.OneClickConfigs = np.OneClickConfigs;
                        existing.AutoHoeingRunning = np.AutoHoeingRunning;
                        existing.AutoHoeingProgress = np.AutoHoeingProgress;
                        existing.ScriptTaskProgress = np.ScriptTaskProgress;
                        existing.FriendshipProgress = np.FriendshipProgress;
                        existing.TaskRunning = np.TaskRunning;
                        existing.TaskStatusAvailable = np.TaskStatusAvailable;
                        existing.TaskPaused = np.TaskPaused;
                        existing.ApplyHoeingStatus(np.HoeingBatchId, np.HoeingStartPhase,
                            np.HoeingStartMessage, np.HoeingCompletionWaitReleased);
                        existing.HoeingCompletionAction = np.HoeingCompletionAction;
                        existing.CurrentTaskName = np.CurrentTaskName;
                        existing.CurrentTaskGroupName = np.CurrentTaskGroupName;
                        existing.CurrentRouteDisplay = np.CurrentRouteDisplay;
                        existing.CurrentScriptRouteName = np.CurrentScriptRouteName;
                        existing.Hotkeys = np.Hotkeys;
                        existing.ConfigGroupTasksWithStatus = np.ConfigGroupTasksWithStatus;
                        existing.OneClickTasksWithStatus = np.OneClickTasksWithStatus;
                        existing.OnlineReady = np.OnlineReady;
                        existing.OnlineMode = np.OnlineMode;
                        existing.ScheduledOnlineTime = np.ScheduledOnlineTime;
                        existing.ExpectedHoeingPlayers = np.ExpectedHoeingPlayers;
                        existing.OnlineHoeingGroupNames = np.OnlineHoeingGroupNames ?? [];
                        existing.OnlineHoeingGroupTypes = np.OnlineHoeingGroupTypes ?? [];
                        existing.QuickCommands = np.QuickCommands ?? new();
                        existing.OnlineHistory = np.OnlineHistory;
                        return;
                    }
                    var (file, ring) = AvatarPool[Members.Count % AvatarPool.Length];
                    var member = new MemberViewModel
                    {
                        PlayerUid = np.PlayerUid,
                        PlayerName = np.PlayerName,
                        ClientInstanceId = np.ClientInstanceId,
                        MachineId = np.MachineId,
                        IsSelf = np.PlayerUid == _config?.PlayerUid,
                        IsObserverMode = IsObserverMode,
                        Online = np.Online,
                        BgiStatus = np.BgiStatus,
                        BgiVersion = np.BgiVersion,
                        ConfigGroups = np.ConfigGroups,
                        OneClickConfigs = np.OneClickConfigs,
                        AutoHoeingRunning = np.AutoHoeingRunning,
                        AutoHoeingProgress = np.AutoHoeingProgress,
                        ScriptTaskProgress = np.ScriptTaskProgress,
                        FriendshipProgress = np.FriendshipProgress,
                        TaskRunning = np.TaskRunning,
                        TaskStatusAvailable = np.TaskStatusAvailable,
                        TaskPaused = np.TaskPaused,
                        HoeingCompletionAction = np.HoeingCompletionAction,
                        CurrentTaskName = np.CurrentTaskName,
                        CurrentTaskGroupName = np.CurrentTaskGroupName,
                        CurrentRouteDisplay = np.CurrentRouteDisplay,
                        CurrentScriptRouteName = np.CurrentScriptRouteName,
                        Hotkeys = np.Hotkeys,
                        ConfigGroupTasksWithStatus = np.ConfigGroupTasksWithStatus,
                        OneClickTasksWithStatus = np.OneClickTasksWithStatus,
                        OnlineReady = np.OnlineReady,
                        OnlineMode = np.OnlineMode,
                        ScheduledOnlineTime = np.ScheduledOnlineTime,
                        ExpectedHoeingPlayers = np.ExpectedHoeingPlayers,
                        // 新建分支必须与上方更新分支字段对齐：增量广播下状态不变的成员不会再被下发，
                        // 这里漏掉的字段（曾漏 OnlineHoeingGroupNames/QuickCommands）会永远停在默认值，
                        // 表现为"绑定弹窗看不到别人的已选配置组"（服务端数据是真的，本端 Add 路径丢了）。
                        OnlineHoeingGroupNames = np.OnlineHoeingGroupNames ?? [],
                        OnlineHoeingGroupTypes = np.OnlineHoeingGroupTypes ?? [],
                        QuickCommands = np.QuickCommands ?? new(),
                        OnlineHistory = np.OnlineHistory,
                        AvatarPath = $"pack://application:,,,/Assets/Images/{file}.png",
                        AvatarRing = ring,
                        IsSelected = true
                    };
                    member.ApplyAvatar(np.Avatar, client.CurrentServerUrl, _config?.BypassSystemProxy == true);
                    member.ApplyHoeingStatus(np.HoeingBatchId, np.HoeingStartPhase,
                        np.HoeingStartMessage, np.HoeingCompletionWaitReleased);
                    Members.Add(member);
                }

                if (update.Full)
                {
                    // 全量：不在服务端列表中的成员移除；其余按服务端广播顺序 upsert
                    // （已存在成员原地更新保持显示位置，新成员按服务端顺序追加到末尾，
                    //  确保显示顺序与加入顺序一致）。
                    var keep = new HashSet<string>((update.Players ?? []).Select(p => p.PlayerUid));
                    for (int i = Members.Count - 1; i >= 0; i--)
                    {
                        if (!keep.Contains(Members[i].PlayerUid))
                        {
                            Members.RemoveAt(i);
                        }
                    }
                    foreach (var p in update.Players ?? [])
                    {
                        UpsertMember(p);
                    }
                }
                else
                {
                    // 增量：changed 逐个 upsert，removed 按 uid 移除；
                    // 不在 changed/removed 中的成员保持不变，不做全量 reconcile。
                    foreach (var p in update.Changed ?? [])
                    {
                        UpsertMember(p);
                    }
                    if (update.Removed is { Count: > 0 })
                    {
                        var removedSet = new HashSet<string>(update.Removed);
                        for (int i = Members.Count - 1; i >= 0; i--)
                        {
                            if (removedSet.Contains(Members[i].PlayerUid))
                            {
                                Members.RemoveAt(i);
                            }
                        }
                    }
                }

                foreach (var p in (update.Full ? update.Players : update.Changed) ?? [])
                {
                    SyncServerExpiredOnlineIntent(client, p);
                }

                UpdateRemoteCenterTargets(update);

                // 监控端：检测执行端（同 UID 的成员）联机锄地进度变化，输出到冒险日志
                if (_config?.ObserverMode == true)
                {
                    var execMember = Members.FirstOrDefault(m => m.PlayerUid == _config?.PlayerUid);
                    var visibleProgress = execMember?.ScriptTaskProgress ?? execMember?.AutoHoeingProgress;
                    if (visibleProgress != null
                        && visibleProgress != _lastLoggedProgress)
                    {
                        _lastLoggedProgress = visibleProgress;
                        AddLog(visibleProgress);
                    }
                }

                // 成员 Online 状态是原地更新（不触发 CollectionChanged），这里先重建展示列表，再通知一次，
                // 让 DodocoViewModel 重新评估日志订阅（离线退订 / 上线重订）。
                RebuildDisplayedMembers();
                MemberOnlineChanged?.Invoke();
                perfLog?.RecordMemberUpdate(perfStart, update.Full,
                    (update.Full ? update.Players : update.Changed)?.Count ?? 0, update.Removed?.Count ?? 0);
            });
        };

        client.OnAllReadyConfirmed += generation =>
        {
            if (!ReferenceEquals(client, _signalRClient) || RoomSwitchBlocksRoomOperations) return;
            ObserveOnlineTask(OnAllReadyConfirmedInternal(generation), "全员就绪启动");
        };
        client.OnHoeingBatchStart += batch =>
        {
            // 重置前刷新只取房间状态，补查到的旧批次不得趁此重新启动执行。
            if (Volatile.Read(ref _resetRoomRefreshRunning) == 0
                && ReferenceEquals(_signalRClient, client) && client.IsControlRoomReady
                && client.ControlContext == CurrentControlContext())
                ObserveOnlineTask(OnCoordinatedBatchStartAsync(batch), "联机开始受理");
        };
        client.OnHoeingBatchState += state =>
        {
            if (ReferenceEquals(_signalRClient, client) && client.IsControlRoomReady
                && client.ControlContext == CurrentControlContext())
            {
                using var notificationAuthority = TaskCenterDriveAuthority.EnterHostMaintenance();
                if (state.Source == "online" && _config?.PlayerUid is { } uid
                    && state.IntentGenerations.TryGetValue(uid, out var intentGeneration)
                    && (state.CleanupComplete || state.Members.Any(m => m.Uid == uid && m.Stage == "cleaned")))
                    _intentLifecycle.NoteOrdinaryBatchTerminal(state.BatchId, intentGeneration);
                OnCoordinatedBatchState(state);
            }
        };
        client.OnCoordinatedAuthorityReady += () =>
        {
            if (!ReferenceEquals(_signalRClient, client) || !client.IsControlRoomReady
                || client.ControlContext != CurrentControlContext()) return;
            using var notificationAuthority = TaskCenterDriveAuthority.EnterHostMaintenance();
            OnlineHoeingBatch? pending;
            lock (_batchGate) pending = _activeBatch;
            if (pending is not null && (pending.LocalExecutionReleased || pending.RunTask?.IsCompleted == true))
                ObserveOnlineTask(RetryCoordinatedCleanupAsync(pending), "重连后批次清理确认");
            ResumeUnsentPurchasePost();
        };

        client.OnAllReadyConfirmReceived += generation =>
        {
            if (!ReferenceEquals(client, _signalRClient) || RoomSwitchBlocksRoomOperations) return;
            ObserveOnlineTask(ConfirmAllReadyAndStartAsync(generation), "全员就绪确认");
        };

        client.OnAllReadyAbort += (generation, targetUids, reason) =>
        {
            if (!ReferenceEquals(client, _signalRClient) || RoomSwitchBlocksRoomOperations) return;
            // 服务端中止/手动重置先取消本地批次；其 finally 会继续走
            // takeoverTicket/执行纪元收口。只复位本端上线状态仍受 targetUids 约束。
            // [B157] 服务端确认超时放弃本轮（缺人不开锄）：仅当本端是本轮参与者才复位本地"已上线"。
            // 旧实现服务端耗尽后无任何通知，_isOnlineReady 永久残留，后续命令上线全被客户端守卫吞掉。
            if (!targetUids.Contains(_config?.PlayerUid)) return;
            if (generation <= ReadCoordinatedResetFence())
                return;
            if (_intentLifecycle.ReadOrdinaryPending() is { DispatchServerEpoch: not null, Origin.Pot: false })
            {
                // Abort contains the team's minimum generation, not this member's
                // exact edge. Read the stable receipt before clearing a newer request.
                AddLog($"[联机开始] 房间报告本轮未启动（{HoeingLogText.Reason(reason ?? "", diagnostic: true)}），核对本机原请求结果");
                ObserveOnlineTask(ResumeOrdinaryOnlineAsync(), "核对服务端放弃的上线代次");
                return;
            }
            lock (_batchGate)
            {
                // v2只接受携带BatchId的状态通知，旧上线generation不能取消当前批次。
                if (_activeBatch?.Start is not null) return;
                // 迟到旧代 Abort 不能取消新代批次。
                if (_activeBatch is { } active && active.Generation != generation)
                    return;
                _activeBatch?.Cancel();
            }
            // [P1] 复位+清挂起补报收口进状态机；本就不在上线状态时无需处理
            if (!_intentLifecycle.OnAllReadyAborted()) return;
            var detail = string.IsNullOrWhiteSpace(reason)
                ? "服务器未提供原因"
                : HoeingLogText.Reason(reason, diagnostic: true);
            if (reason == "participant_batch_active_in_another_room")
                AddLog($"本轮联机开锄未启动（generation={generation}，{reason}）：参与成员仍被其他房间的批次占用。确认原房间清理并完成切房后，可重新执行“联机锄地上线”。");
            else
                AddLog($"本轮联机开锄未启动：{detail}。服务端已结束这次请求；处理后可重新执行“联机锄地上线”（上线代次={generation}）");
            _ = ReportStatusAsync();
        };

        client.OnRemoteCommand += async cmd =>
        {
            // [A0 容错 2026-09-13] 事件回调 = async void，约 15 个 Cmd 分支难以逐一保证
            // 不抛；任何逃逸异常都会变成 AppDomain 未处理异常（进程终止），这里整体兜底留痕。
            try
            {
            if (!ReferenceEquals(client, _signalRClient) || cmd.RoomCode != RoomCode) return;
            if (cmd.Cmd == "task_policy.pull" && cmd.Params?.ContainsKey(TaskPolicySyncService.MemberRoomSwitchField) == true)
            {
                using var memberSwitchAuthority = TaskCenterDriveAuthority.EnterHostMaintenance();
                await Application.Current.Dispatcher.InvokeAsync(() => HandleMemberRoomSwitchCommandAsync(client, cmd)).Task.Unwrap();
                return;
            }
            using var roomEffect = cmd.Cmd == "stop" ? null : TryEnterAssistantRoomEffect();
            if (roomEffect is null && cmd.Cmd != "stop") return;
            if (!ReferenceEquals(client, _signalRClient) || cmd.RoomCode != RoomCode
                || cmd.ExpiresAtUtc is { } expires && expires <= DateTimeOffset.UtcNow) return;
            // Network requests are independent of the driver which established
            // the connection. Identity/expiry checks above are still required.
            using var requestAuthority = TaskCenterDriveAuthority.EnterHostMaintenance();
            if (cmd.Cmd == RemoteCenterProtocol.ReplyCommand)
            {
                CompleteRemoteCenterReply(cmd);
                return;
            }
            if (cmd.Cmd == RemoteCenterProtocol.RequestCommand)
            {
                var reply = await Application.Current.Dispatcher.InvokeAsync(
                    () => HandleRemoteCenterRequestAsync(cmd)).Task.Unwrap();
                if (reply != null && ReferenceEquals(client, _signalRClient) && client.IsConnected && !RoomSwitchBlocksRoomOperations)
                    await client.SendRemoteCenterCommandAsync(reply);
                return;
            }
            if (cmd.Cmd == "ack")
            {
                // 显示 ack 确认日志（不执行、不回 ack，阻断循环）
                var msg = cmd.Params?.GetValueOrDefault("message")?.ToString() ?? "";
                CompleteResetAck(cmd);
                AddLog($"确认: {cmd.Sender} - {msg}");
                return;
            }

            var transferCommand = cmd.Cmd is "remote_config.data" or "remote_config.push_result"
                or "task_policy.data" or "task_policy.push_result" ? "stop" : cmd.Cmd;
            if (!TryEnterConfigTransferOperation(transferCommand, out var transferOperation))
            {
                await SendAckAsync(cmd, "failed", ConfigTransferBlockedMessage);
                await MaybeSendCommandResultAsync(cmd, "failed", "config_transfer_in_progress", ConfigTransferBlockedMessage);
                return;
            }
            using var configTransferOperation = transferOperation;

            // ===== 远程配置组编辑（契约见 Docs/远程配置组编辑-实施方案.md §1）：4 个新 Cmd =====
            // remote_config.data / remote_config.push_result：转给远程编辑会话状态机（不刷日志，结果由流程方法统一报）
            if (cmd.Cmd is "remote_config.data" or "remote_config.push_result")
            {
                if (_remoteConfigEditService == null || !_remoteConfigEditService.TryComplete(cmd.CommandId, cmd))
                {
                    // 超时后迟到/重复回复/无进行中会话：记一行日志便于排查（不影响主流程）
                    AddLog($"收到迟到或无法关联的远程配置回复（{cmd.Cmd}，CommandId={cmd.CommandId}，来自 {cmd.Sender}），已忽略");
                }
                return;
            }

            // remote_config.pull：对方请求拉取本机某个配置组 → IPC config.pull_group → 回 remote_config.data
            if (cmd.Cmd == "remote_config.pull")
            {
                var reply = await HandleRemoteConfigPullAsync(cmd);
                if (_signalRClient != null) await _signalRClient.SendRemoteCommandAsync(reply);
                return;
            }

            // remote_config.push：对方回传编辑后的配置 → IPC config.apply_group → 回 remote_config.push_result
            if (cmd.Cmd == "remote_config.push")
            {
                var reply = await HandleRemoteConfigPushAsync(cmd);
                if (_signalRClient != null) await _signalRClient.SendRemoteCommandAsync(reply);
                return;
            }

            // ===== 任务策略远程互改（task_policy.*，模式复刻 remote_config.*，服务器零改动）=====
            // task_policy.data / task_policy.push_result：转给策略同步会话状态机（按 CommandId 关联 TCS）
            if (cmd.Cmd is "task_policy.data" or "task_policy.push_result")
            {
                if (_taskPolicySync == null || !_taskPolicySync.TryComplete(cmd.CommandId, cmd))
                {
                    AddLog($"收到迟到或无法关联的任务策略回复（{cmd.Cmd}，CommandId={cmd.CommandId}，来自 {cmd.Sender}），已忽略");
                }
                return;
            }

            // task_policy.pull：对方请求拉取本机上线锄地「完成后动作」配置 → 回 task_policy.data
            if (cmd.Cmd == "task_policy.pull")
            {
                if (await HandleTaskPolicyPullAsync(cmd) is { } data) await client.SendRemoteCommandAsync(data);
                return;
            }

            // task_policy.push：对方回传编辑后的上线锄地「完成后动作」→ 应用并落盘 → 回 task_policy.push_result
            if (cmd.Cmd == "task_policy.push")
            {
                await client.SendRemoteCommandAsync(await HandleTaskPolicyPushAsync(cmd));
                return;
            }

            // bind_hoeing_group 命令：直接在助手本地处理，不走 BGI IPC
            if (cmd.Cmd == "bind_hoeing_group")
            {
                var groupNames = cmd.Params?.GetValueOrDefault("groupNames");
                if (groupNames is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    // 不再过滤空项：过滤会改变位置，导致发送端与接收端的 layout 失去对应关系。
                    var names = je.EnumerateArray().Select(e => e.ValueKind == System.Text.Json.JsonValueKind.String
                        ? e.GetString() ?? "" : "").ToList();
                    // 读取类型列表（兼容旧命令不传 groupTypes）
                    var types = new List<string>();
                    var hasTypes = false;
                    if (cmd.Params?.TryGetValue("groupTypes", out var typesObj) == true
                        && typesObj is System.Text.Json.JsonElement typesJe
                        && typesJe.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        hasTypes = true;
                        types = typesJe.EnumerateArray().Select(e => e.ValueKind == System.Text.Json.JsonValueKind.String
                            ? e.GetString() ?? "" : "").ToList();
                    }
                    var bindingValidation = OnlineHoeingBindingValidator.Validate(
                        names, hasTypes ? types : null);
                    if (!bindingValidation.IsValid)
                    {
                        var reason = string.Join("；", bindingValidation.Errors);
                        AddLog($"拒绝不规范的联机锄地绑定（来自 {cmd.Sender}）：{reason}");
                        await SendAckAsync(cmd, "failed", $"绑定不符合联机规则：{reason}");
                        return;
                    }
                    names = bindingValidation.Names.ToList();
                    types = bindingValidation.Types.ToList();
                    if (_config != null)
                    {
                        try
                        {
                            var baseline = CaptureOnlineHoeingEdit();
                            _ = VerifyMemberBindingTarget(cmd, requireProfile: true);
                            SaveOnlineHoeingRoomFields(names, types, null, baseline,
                                expectedBindingRevision: GetRemoteParam(cmd.Params, "expectedBindingRevision"));
                        }
                        catch (Exception ex)
                        {
                            AddLog($"收自 {cmd.Sender} 的绑定未确认保存：{ex.Message}");
                            await SendAckAsync(cmd, "failed", ex.Message);
                            return;
                        }
                        AddLog($"收到绑定联机锄地配置组: {string.Join(", ", names)}（来自 {cmd.Sender}）");
                        await ReportStatusAsync();
                        await SendAckAsync(cmd, "success", $"已绑定: {string.Join(", ", names)}");
                    }
                    else
                    {
                        await SendAckAsync(cmd, "failed", "配置组列表为空或配置不可用");
                    }
                }
                else
                {
                    await SendAckAsync(cmd, "failed", "解析配置组列表失败");
                }
                return;
            }

            // set_quick_command 命令：接收端保存快捷指令绑定到本地并持久化
            if (cmd.Cmd == "set_quick_command")
            {
                var key = cmd.Params?.GetValueOrDefault("key")?.ToString();
                var value = cmd.Params?.GetValueOrDefault("value")?.ToString();
                if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(value) && _config is { } config
                    && _configManager is { } manager)
                {
                    var saved = false;
                    try
                    {
                        using var writing = manager.AcquireWriteGate();
                        if (ReferenceEquals(config, _config))
                        {
                            var hadPrevious = config.QuickCommands.TryGetValue(key, out var previous);
                            config.QuickCommands[key] = value;
                            saved = manager.TrySave(config);
                            if (!saved)
                            {
                                if (hadPrevious) config.QuickCommands[key] = previous!;
                                else config.QuickCommands.Remove(key);
                                config.ActiveRoomProfile?.Capture(config);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException)
                    { AddLog("快捷指令配置暂不可写：" + ex.Message); }
                    if (saved)
                    {
                        var isOneClick = value.StartsWith("ONEDRAGON:");
                        var displayValue = isOneClick ? value["ONEDRAGON:".Length..]
                            : value.StartsWith("GROUP:") ? value["GROUP:".Length..] : value;
                        AddLog($"收到绑定 {key}: {(isOneClick ? "一条龙" : "配置组")}「{displayValue}」（来自 {cmd.Sender}）");
                        await SendAckAsync(cmd, "success", $"{key} 已绑定: {value}");
                    }
                    else await SendAckAsync(cmd, "failed", "快捷指令配置未确认保存，请重新读取后重试");
                }
                else
                {
                    await SendAckAsync(cmd, "failed", "参数不完整或配置不可用");
                }
                return;
            }

            // set_scheduled_online_time 命令：接收端保存定时上线时间到本地并重启定时器
            if (cmd.Cmd == "set_scheduled_online_time")
            {
                // 注意：SignalR 反序列化 Dictionary<string,object> 的 value 是 JsonElement 而非 string，
                // 必须兼容 JsonElement / string / null，否则 as string 得到 null → 被误判为"清除"。
                object? tv = cmd.Params?.GetValueOrDefault("scheduledOnlineTime");
                var timeStr = tv switch
                {
                    null => "",
                    string s => s,
                    System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String => je.GetString() ?? "",
                    _ => tv.ToString() ?? ""
                };
                if (_config != null)
                {
                    // 空串 = 清除定时上线；非空 = 设定
                    ApplyScheduledOnlineTime(timeStr);
                    AddLog($"收到远程定时上线时间:{(string.IsNullOrEmpty(timeStr) ? "（已清除）" : $" {timeStr}")}（来自 {cmd.Sender}）");
                    await SendAckAsync(cmd, "success", string.IsNullOrEmpty(timeStr) ? "已清除定时上线" : $"已设定定时上线: {timeStr}");
                }
                else
                {
                    await SendAckAsync(cmd, "failed", "配置不可用");
                }
                return;
            }

            // reset_state 命令：终止本地批次、清除上线边沿并安全收口 takeoverTicket。
            // 服务端 resetId 已先失效共享批次；这里不再回调服务端 reset，避免命令回环。
            if (cmd.Cmd == "reset_state")
            {
                if (cmd.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                {
                    await SendAckAsync(cmd, "failed", "重置命令已过期，未影响当前任务");
                    return;
                }
                if (_config != null)
                {
                    var resetId = cmd.Params?.GetValueOrDefault("resetId")?.ToString() ?? cmd.CommandId;
                    var resetGeneration = 0;
                    if (cmd.Params?.GetValueOrDefault("generation") is { } generationValue
                        && int.TryParse(generationValue.ToString(), out var parsedGeneration))
                        resetGeneration = parsedGeneration;
                    var resetBatchId = cmd.Params?.GetValueOrDefault("batchId")?.ToString();
                    // Join an in-flight/completed reset before checking successor identity.
                    // Core rechecks the grant atomically after acquiring the local reset gate.
                    DateTimeOffset? requestedAt = DateTimeOffset.TryParse(cmd.Params?.GetValueOrDefault("purchaseResetRequestedAtUtc")?.ToString(),
                        out var time) ? time : null;
                    // 服务端团购重置可早于首次房间状态同步；仍要保留小号自动恢复步骤。
                    CommandResult result;
                    if (requestedAt is { } issued && GetPurchaseState(create: true) is { } purchaseState)
                    {
                        purchaseState.IsPurchaseRoom = true;
                        result = await ReceivePurchaseResetAsync(client, purchaseState, resetId, resetBatchId, resetGeneration, issued);
                    }
                    else result = await RequestLocalExecutionResetAsync(resetId, resetBatchId, resetGeneration,
                        requestedAt: PurchaseResetTimestamp(requestedAt),
                        onlineAfterReset: resetGeneration > 0 && bool.TryParse(cmd.Params?.GetValueOrDefault("onlineAfterReset")?.ToString(), out var rearm) && rearm);
                    await SendAckAsync(cmd, result.Status, result.Message);
                }
                else
                {
                    await SendAckAsync(cmd, "failed", "配置不可用");
                }
                return;
            }

            // clear_online 命令：清除该成员的已上线状态（定时触发或命令触发产生的；不清除定时闹钟）
            if (cmd.Cmd == "clear_online")
            {
                if (_config != null)
                {
                    await ClearLocalOnline();
                    AddLog($"收到远程清除上线（来自 {cmd.Sender}）");
                    await SendAckAsync(cmd, "success", "已清除上线");
                }
                else
                {
                    await SendAckAsync(cmd, "failed", "配置不可用");
                }
                return;
            }

            // 快捷命令：若 Params 带 key，则用 key 查自己绑定的配置组/一条龙，替换传下来的值
            // 这样每个队友执行的是自己绑定的配置，而不是房主绑定的。
            if (cmd.Cmd is "start_group" or "start_oneclick"
                && cmd.Params?.ContainsKey("key") == true
                && _config != null)
            {
                var key = cmd.Params["key"]?.ToString();

                // 特殊处理"一键锄地"：key="一键锄地" 时，遍历自己的 OnlineHoeingGroupNames 依次执行
                if (key == "一键锄地")
                {
                    await SendAckAsync(cmd, "failed", "旧一键锄地命令未执行，请更新控制端和服务端后使用统一批次开始");
                    AddLog("一键锄地未接受：缺少统一批次身份，未中断当前任务");
                    return;
                }

                if (!string.IsNullOrEmpty(key) && _config.QuickCommands.TryGetValue(key, out var localBinding) && !string.IsNullOrEmpty(localBinding))
                {
                    var isOneClick = localBinding.StartsWith("ONEDRAGON:");
                    var localValue = isOneClick ? localBinding["ONEDRAGON:".Length..] : localBinding["GROUP:".Length..];
                    cmd.Params[isOneClick ? "configName" : "groupName"] = localValue;
                    AddLog($"已替换为本地绑定: {key} → {(isOneClick ? "一条龙" : "配置组")}「{localValue}」");
                }
                else
                {
                    // 未绑定本地快捷命令，回退到房主传下来的值执行
                    AddLog($"本地未绑定{key}，回退到房主传下来的值执行");
                }
            }

            if (_commandExecutor != null || IsAllStop(cmd) && IsExecutorMode)
            {
                var result = await ExecuteCommandWithHoeingStopAsync(cmd);
                await SendAckAsync(cmd, result.Status, result.Message);
                // [远端任务回执] start_group/start_oneclick 额外经新通道回执给发起方卡片（内部已过滤命令名、不抛异常）
                await MaybeSendCommandResultAsync(cmd, result.Status, result.ErrorCode, result.Message, result);
            }
            }
            catch (Exception ex)
            {
                try { AddLog($"[A0 容错] 远程命令处理未预期异常（已拦截，防 async void 逃逸）: {cmd?.Cmd} {ex.Message}"); }
                catch { /* 日志自身失败（关机竞态）不再上抛 */ }
                // [远端任务回执] 兜底异常也要让发起方看到失败（否则静默失败无感知）；方法内部不抛
                if (cmd != null)
                {
                    await MaybeSendCommandResultAsync(cmd, "failed", "unhandled_exception", $"远程命令处理未预期异常: {ex.Message}");
                }
            }
        };

        client.OnRemoteCommandResult += result =>
        {
            if (ReferenceEquals(client, _signalRClient) && !RoomSwitchBlocksRoomOperations) OnRemoteCommandResultReceived(result);
        };

        client.OnJoinRejected += reason =>
        {
            if (!client.IsRetired && (ReferenceEquals(client, _signalRClient)
                || ReferenceEquals(client, _pendingControlClient)))
                AddLog("加入控制房间失败：" + reason);
        };
    }

    private string? ShowHotkeySelectDialog(List<object> hotkeys)
    {
        var options = new List<(string Label, string? ConfigName)>();
        foreach (var hk in hotkeys)
        {
            if (hk is System.Text.Json.JsonElement je)
            {
                var configName = je.TryGetProperty("configName", out var cn) ? cn.GetString() : null;
                var funcName = je.TryGetProperty("functionName", out var fn) ? fn.GetString() ?? "" : "";
                var hotkeyText = je.TryGetProperty("hotkeyText", out var ht) ? ht.GetString() ?? "" : "";
                options.Add(($"{funcName} ({hotkeyText})", configName));
            }
        }
        if (options.Count == 0) return null;

        var dialog = RemoteConfigGroupSelectWindow.CreateForExecution(
            options.Select(option => option.Label), "快捷键", isCached: false, confirmText: "执行");
        dialog.Owner = Application.Current.MainWindow;
        return dialog.ShowDialog() == true && dialog.SelectedIndex >= 0
            ? options[dialog.SelectedIndex].ConfigName : null;
    }

    private void OnStartGroup(object? parameter)
    {
        if (parameter is MemberViewModel member)
        {
            // 打开选择配置组对话框
            var groupName = ShowConfigSelectionDialog("配置组", member.ConfigGroups, member);
            if (string.IsNullOrEmpty(groupName)) return;

            // 从本机 BGI 读取该配置组的任务列表（联机场景 4 台配置通常一致；其他房间仅用该成员快照）
            _ = StartGroupWithTaskListAsync(groupName, member);
        }
    }

    private void OnStartOneClick(object? parameter)
    {
        if (parameter is MemberViewModel member)
        {
            var configName = ShowConfigSelectionDialog("一条龙", member.OneClickConfigs, member);
            if (string.IsNullOrEmpty(configName)) return;

            _ = StartOneClickWithTaskListAsync(configName, member);
        }
    }

    private async Task StartGroupWithTaskListAsync(string groupName, MemberViewModel member)
    {
        if (RejectStartDuringCardReset(member)) return;
        var isOtherRoom = IsOtherRoomCard(member);
        Func<Dictionary<string, object>, Task>? sendTaskEnabledOverride = isOtherRoom
            ? param => SendOtherRoomCardCommandAsync(member, "set_task_enabled", param)
            : null;
        Task DispatchStart(string startFrom)
        {
            if (RejectStartDuringCardReset(member)) return Task.CompletedTask;
            var parameters = new Dictionary<string, object>
            {
                { "groupName", groupName },
                { "startFromIndex", int.TryParse(startFrom, out var sfi) ? sfi : 0 }
            };
            return isOtherRoom
                ? SendOtherRoomCardCommandAsync(member, "start_group", parameters, trackStartReceipt: true)
                : ExecuteLocalCommandAsync("start_group", parameters, [member.PlayerUid]);
        }

        try
        {
            var (taskList, tasksWithStatus, missReason) = await GetTaskListAsync(groupName, isOneClick: false, targetMember: member);
            if (missReason != null) AddLog($"{missReason}；本次改为手动填写起始序号");
            var startFrom = ShowStartFromDialog(groupName, taskList, isOneClick: false, tasksWithStatus: tasksWithStatus,
                targetUids: [member.PlayerUid], sourceMember: member, fallbackReason: missReason,
                sendTaskEnabledOverride: sendTaskEnabledOverride);
            if (startFrom == null) return; // 用户取消
            _ = DispatchStart(startFrom);
        }
        catch (Exception ex)
        {
            AddLog($"读取配置组任务列表失败: {ex.Message}");
            var startFrom = ShowStartFromDialog(groupName, null, fallbackReason: $"读取任务清单异常：{ex.Message}",
                sendTaskEnabledOverride: sendTaskEnabledOverride);
            if (startFrom == null) return; // 用户取消
            _ = DispatchStart(startFrom);
        }
    }

    private async Task StartOneClickWithTaskListAsync(string configName, MemberViewModel member)
    {
        if (RejectStartDuringCardReset(member)) return;
        var isOtherRoom = IsOtherRoomCard(member);
        Func<Dictionary<string, object>, Task>? sendTaskEnabledOverride = isOtherRoom
            ? param => SendOtherRoomCardCommandAsync(member, "set_task_enabled", param)
            : null;
        Task DispatchStart(string startFrom)
        {
            if (RejectStartDuringCardReset(member)) return Task.CompletedTask;
            // R3 原生身份：一条龙起点为 GUID taskId（"0"=从头开始，不携带该字段）
            var oneClickParam = new Dictionary<string, object> { { "configName", configName } };
            if (startFrom != "0") oneClickParam["startFromTaskId"] = startFrom;
            return isOtherRoom
                ? SendOtherRoomCardCommandAsync(member, "start_oneclick", oneClickParam, trackStartReceipt: true)
                : ExecuteLocalCommandAsync("start_oneclick", oneClickParam, [member.PlayerUid]);
        }

        try
        {
            var (taskList, tasksWithStatus, missReason) = await GetTaskListAsync(configName, isOneClick: true, targetMember: member);
            if (missReason != null) AddLog($"{missReason}；本次改为手动填写起始序号");
            var startFrom = ShowStartFromDialog(configName, taskList, isOneClick: true, tasksWithStatus: tasksWithStatus,
                targetUids: [member.PlayerUid], sourceMember: member, fallbackReason: missReason,
                sendTaskEnabledOverride: sendTaskEnabledOverride);
            if (startFrom == null) return; // 用户取消
            _ = DispatchStart(startFrom);
        }
        catch (Exception ex)
        {
            AddLog($"读取一条龙任务列表失败: {ex.Message}");
            var startFrom = ShowStartFromDialog(configName, null, fallbackReason: $"读取任务清单异常：{ex.Message}",
                sendTaskEnabledOverride: sendTaskEnabledOverride);
            if (startFrom == null) return; // 用户取消
            _ = DispatchStart(startFrom);
        }
    }

    /// <summary>
    /// 从配置标签点击直接启动（跳过下拉选择框，直接弹"从此处开始执行"）。
    /// </summary>
    public async Task StartGroupFromConfigAsync(MemberViewModel member, string configName)
    {
        await StartGroupWithTaskListAsync(configName, member);
    }

    /// <summary>
    /// 从配置标签点击直接启动一条龙（跳过下拉选择框，直接弹"从此处开始执行"）。
    /// </summary>
    public async Task StartOneClickFromConfigAsync(MemberViewModel member, string configName)
    {
        await StartOneClickWithTaskListAsync(configName, member);
    }

    /// <summary>
    /// 取"即将执行这份配置的那个人"的任务清单与启用状态。
    ///
    /// 取数优先级（原则：谁执行，谁那台机器的文件才是事实源——index/status 来自他本机 config.list，
    /// 回传的 set_task_enabled / startFromIndex 也正是他消费）：
    ///   ① 被点成员自己上报的清单快照（ConfigGroupTasksWithStatus / OneClickTasksWithStatus）；
    ///   ② 执行模式：本机 BGI config.list（点自己时最新；点别人时保留"4 机配置一致"兜底）；
    ///   ③ 被点成员快照兜底（执行模式点自己且本机 IPC 不可用时）；
    ///   ④ 监控模式：本机无 BGI → 同 UID 执行端成员条目（遥控端与执行端同号，沿用既有行为，带重试等同步）。
    ///
    /// [回归背景] 历史实现只读 ①之外 的"本机/同 UID 执行端"，从不看被点成员：
    /// 只有当两边配置组【恰好同名】时才能显示出任务列表，一旦对方改名、各机配置各用一套名字，
    /// 或同 UID 执行端离线，就静默退化成"填写数字"弹窗——表现为"以前能看到别人的任务列表，
    /// 现在点别人的配置组/一条龙全部变成填数字"。故此处以被点成员快照为第一优先。
    ///
    /// 彻底取不到时返回 MissReason，调用方必须留日志（禁止静默降级）。
    /// </summary>
    private async Task<(List<string>? Tasks, List<object>? TasksWithStatus, string? MissReason)> GetTaskListAsync(
        string configName, bool isOneClick, MemberViewModel? targetMember)
    {
        var kind = isOneClick ? "一条龙" : "配置组";
        if (IsOtherRoomCard(targetMember))
        {
            var (otherTasks, otherTasksWithStatus) = await TryMemberTaskListAsync(targetMember!, configName, isOneClick);
            if (otherTasks != null) return (otherTasks, otherTasksWithStatus, null);
            var roomLabel = ResolveOtherRoomLabel(targetMember!.SourceRoomProfileId, targetMember.RoomLabel);
            var targetName = string.IsNullOrEmpty(targetMember.PlayerName) ? targetMember.PlayerUid : targetMember.PlayerName;
            return (null, null, $"未取到「{roomLabel}」中 {targetName} 的{kind}「{configName}」任务清单（对方尚未上报）");
        }
        var selfUid = _config?.PlayerUid ?? "";
        // "点自己"：执行模式下自己那台机器用本机直读最新；监控模式下同 UID 条目就是执行端，等同别人处理
        var isSelfTarget = targetMember != null && !string.IsNullOrEmpty(selfUid)
            && targetMember.PlayerUid == selfUid;
        var triedTargetSnapshot = false;

        // ① 别人：以被点成员自己上报的清单为准（历史实现的最大缺口）
        if (targetMember != null && !isSelfTarget)
        {
            triedTargetSnapshot = true;
            var (tasks, tasksWithStatus) = await TryMemberTaskListAsync(targetMember, configName, isOneClick);
            if (tasks != null) return (tasks, tasksWithStatus, null);
        }

        // ② 执行模式：本机 BGI 直读
        if (_config?.ObserverMode != true)
        {
            var (tasks, tasksWithStatus) = await ReadLocalBgiTaskListAsync(configName, isOneClick);
            if (tasks != null) return (tasks, tasksWithStatus, null);
        }

        // ③ 被点成员快照兜底（执行模式点自己时本机 IPC 不可用；或上面的快照稍后才到）
        if (targetMember != null && !triedTargetSnapshot)
        {
            var (tasks, tasksWithStatus) = await TryMemberTaskListAsync(targetMember, configName, isOneClick);
            if (tasks != null) return (tasks, tasksWithStatus, null);
        }

        // ④ 监控模式：同 UID 执行端（重试循环：最多 5 次，每次等 1 秒，应对执行端数据尚未同步到遥控端的场景）
        if (_config?.ObserverMode == true)
        {
            for (var retry = 0; retry < 5; retry++)
            {
                var executor = Members.FirstOrDefault(m => m.PlayerUid == selfUid && m.Online
                    && (m.ConfigGroups?.Count > 0 || m.OneClickConfigs?.Count > 0));
                if (executor == null)
                {
                    if (retry < 4) await Task.Delay(1000);
                    continue;
                }
                var (tasks, tasksWithStatus) = await TryMemberTaskListAsync(executor, configName, isOneClick);
                if (tasks != null) return (tasks, tasksWithStatus, null);
                break;
            }
        }

        var who = string.IsNullOrEmpty(targetMember?.PlayerName) ? "目标成员" : targetMember!.PlayerName;
        var missReason = _config?.ObserverMode == true
            ? $"未取到 {who} 的{kind}「{configName}」任务清单（对方尚未上报该{kind}，且同 UID 执行端离线或无同名{kind}）"
            : $"未取到 {who} 的{kind}「{configName}」任务清单（对方尚未上报该{kind}，且本机 BGI 也无同名{kind}）";
        return (null, null, missReason);
    }

    /// <summary>
    /// 成员上报快照 → 任务清单（任务名列表 + 带状态条目）。
    /// 名单里有这个名字但任务字典还没到 → 数据还在同步路上，最多等两拍（800ms/拍）。
    /// 只认"名字列表里有该配置名且字典有值"的快照，避免把空清单当成有效清单而误判为"任务全空"。
    /// </summary>
    private static async Task<(List<string>? Tasks, List<object>? TasksWithStatus)> TryMemberTaskListAsync(
        MemberViewModel member, string configName, bool isOneClick)
    {
        for (var attempt = 0; ; attempt++)
        {
            var (tasks, tasksWithStatus) = ExtractMemberTaskList(member, configName, isOneClick);
            if (tasks != null) return (tasks, tasksWithStatus);

            // 数据在同步路上的判据：该成员名单里有这个配置名、且他本人还在线
            var names = isOneClick ? member.OneClickConfigs : member.ConfigGroups;
            if (attempt >= 2 || !member.Online || names?.Contains(configName) != true)
                return (null, null);
            await Task.Delay(800);
        }
    }

    /// <summary>成员上报快照 → 任务名列表 + 带状态条目（List&lt;object&gt; 经 JSON 往返后元素是 JsonElement）。</summary>
    private static (List<string>? Tasks, List<object>? TasksWithStatus) ExtractMemberTaskList(
        MemberViewModel member, string configName, bool isOneClick)
    {
        var dict = isOneClick ? member.OneClickTasksWithStatus : member.ConfigGroupTasksWithStatus;
        if (dict == null || !dict.TryGetValue(configName, out var statusList) || statusList == null)
            return (null, null);

        var tasks = statusList
            .Select(s => s is System.Text.Json.JsonElement je && je.TryGetProperty("name", out var n)
                ? n.GetString() ?? "" : "")
            .Where(n => !string.IsNullOrEmpty(n))
            .ToList();
        if (tasks.Count == 0) return (null, statusList);
        return (tasks, statusList);
    }

    /// <summary>
    /// 本机 BGI config.list（ext 通道优先，v2 短连接兜底）→ 指定配置组/一条龙的任务清单。
    /// </summary>
    private async Task<(List<string>? Tasks, List<object>? TasksWithStatus)> ReadLocalBgiTaskListAsync(
        string configName, bool isOneClick)
    {
        // [切片4] ext 通道优先，v2 短连接兜底（传输失败返回 null，与原"返回 (null, null)"语义一致）
        var response = await SendBgiIpcPreferredAsync("config.list", null);
        if (response is not { Success: true } || string.IsNullOrEmpty(response.Data))
            return (null, null);

        var data = JsonSerializer.Deserialize<JsonElement>(response.Data);
        var dictKey = isOneClick ? "oneClickTasks" : "configGroupTasks";
        var dictStatusKey = isOneClick ? "oneClickTasksWithStatus" : "configGroupTasksWithStatus";

        List<string>? tasks = null;
        if (data.TryGetProperty(dictKey, out var taskDict)
            && taskDict.ValueKind == JsonValueKind.Object
            && taskDict.TryGetProperty(configName, out var taskArr))
        {
            tasks = JsonSerializer.Deserialize<List<string>>(taskArr.GetRawText()) ?? [];
        }

        List<object>? tasksWithStatus = null;
        if (data.TryGetProperty(dictStatusKey, out var statusDict)
            && statusDict.ValueKind == JsonValueKind.Object
            && statusDict.TryGetProperty(configName, out var statusArr))
        {
            tasksWithStatus = JsonSerializer.Deserialize<List<object>>(statusArr.GetRawText()) ?? [];
        }

        // 本机没有这个配置名（或清单为空）→ 返回 null，交由上层继续走兜底并在最终失败时留日志
        if (tasks == null || tasks.Count == 0) return (null, tasksWithStatus);
        return (tasks, tasksWithStatus);
    }

    private async Task ExecuteLocalCommandAsync(string cmd, Dictionary<string, object>? param, List<string>? targetUids)
    {
        if (!TryEnterConfigTransferOperation(cmd, out var transferOperation))
        {
            AddLog(ConfigTransferBlockedMessage); return;
        }
        using var configTransferOperation = transferOperation;
        if (cmd == "stop")
        {
            await ExecuteUserStopAsync(targetUids ?? GetSelectedTargets());
            return;
        }
        var selfUid = _config?.PlayerUid ?? "";
        var targets = (targetUids ?? GetSelectedTargets())
            .Where(t => !string.IsNullOrEmpty(t)).Distinct().ToList();

        RemoteCommand NewCmd(List<string> target) => new()
        {
            Cmd = cmd,
            Sender = _config?.PlayerName ?? "",
            SenderUid = selfUid,
            Target = target,
            CommandId = "local_" + Guid.NewGuid().ToString("N"),
            Params = cmd == "stop" ? FreezeStopTargets(target, param) : param
        };

        if (_commandExecutor == null)
        {
            // 遥控器模式：无本地 BGI，全部目标（含同 UID 的执行端）都走 SignalR
            if (_config?.ObserverMode == true)
            {
                if (targets.Count == 0)
                {
                    AddLog("没有在线且被选中的成员，未发送命令");
                    return;
                }
                if (_signalRClient != null)
                {
                    AddLog($"遥控器模式: 通过 SignalR 发送 {cmd} 命令");
                    await _signalRClient.SendRemoteCommandAsync(NewCmd(targets));
                }
                else
                {
                    AddLog("SignalR 未连接，无法发送命令");
                }
            }
            return;
        }

        // 执行模式：按目标分流——自己走本地 IPC，别人走 SignalR 定向下发。
        // （历史 bug：以前不管点谁的卡片都在本机执行，"给别人启动任务"从未真正生效）
        var selfTargeted = targets.Count == 0 || targets.Contains(selfUid);
        var remoteTargets = targets.Where(t => t != selfUid).ToList();

        if (selfTargeted)
        {
            // 有本地 BGI：走本地 IPC 执行
            var result = await ExecuteCommandWithHoeingStopAsync(FreezeLocalStop(NewCmd([selfUid])));
            AddLog($"命令结果: {result.Message}");
        }
        if (remoteTargets.Count > 0)
        {
            if (_signalRClient != null)
            {
                var names = string.Join("、",
                    remoteTargets.Select(u => Members.FirstOrDefault(m => m.PlayerUid == u)?.PlayerName ?? u));
                AddLog($"已向 {names} 远程下发 {cmd} 命令");
                var remoteCmd = NewCmd(remoteTargets);
                // [远端任务回执] start_group/start_oneclick 登记挂起等待，回执/15s 超时驱动卡片结果展示
                TrackPendingCommandResult(remoteCmd, remoteTargets);
                await _signalRClient.SendRemoteCommandAsync(remoteCmd);
            }
            else
            {
                AddLog("SignalR 未连接，无法向远程成员下发命令");
            }
        }
        if (!selfTargeted && remoteTargets.Count == 0)
        {
            AddLog("没有有效目标，命令未执行");
        }
    }

    /// <summary>
    /// [远端任务回执 2026-11] 发起方登记一次远端 start 下发的挂起回执等待（仅 start_group/start_oneclick），
    /// 目标成员卡片先显示"等待回执…"；回执到达由 OnRemoteCommandResultReceived 核销，
    /// 15s 未核销的目标显示"已发送（无回执）"（老助手/老服务端/断线的降级表现）。
    /// 仅 UI 线程调用（ExecuteLocalCommandAsync 在 Dispatcher 同步上下文上运行）。
    /// </summary>
    private void TrackPendingCommandResult(RemoteCommand cmd, List<string> remoteTargets)
    {
        if (cmd.Cmd is not ("start_group" or "start_oneclick")) return;
        var taskName = cmd.Params?.GetValueOrDefault(
            cmd.Cmd == "start_group" ? "groupName" : "configName")?.ToString() ?? "";
        _pendingCommandResults[cmd.CommandId] = new PendingCommandResult
        {
            Cmd = cmd.Cmd,
            TaskName = taskName,
            RemainingUids = new HashSet<string>(remoteTargets)
        };
        var kindText = cmd.Cmd == "start_group" ? "配置组" : "一条龙";
        foreach (var uid in remoteTargets)
        {
            var member = Members.FirstOrDefault(m => m.PlayerUid == uid);
            if (member != null)
            {
                member.RemoteStartResult = $"{kindText}「{taskName}」已下发，等待回执…";
                member.RemoteStartResultState = "pending";
            }
        }
        _ = ExpirePendingCommandResultAsync(cmd.CommandId);
    }

    /// <summary>[远端任务回执] 15s 超时兜底：仍未核销的目标标记"已发送（无回执）"。自身绝不抛异常。</summary>
    private async Task ExpirePendingCommandResultAsync(string commandId)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15));
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (!_pendingCommandResults.TryGetValue(commandId, out var pending)) return;
                _pendingCommandResults.Remove(commandId);
                foreach (var uid in pending.RemainingUids)
                {
                    var member = Members.FirstOrDefault(m => m.PlayerUid == uid);
                    // 只覆盖仍是 pending 的卡片（回执先到、超时后到的竞态下不改写真实结果）
                    if (member != null && member.RemoteStartResultState == "pending")
                    {
                        member.RemoteStartResult = "已发送（无回执）";
                        member.RemoteStartResultState = "noreceipt";
                    }
                }
            });
        }
        catch
        {
            // 超时任务自身异常（关机竞态等）不影响主流程
        }
    }

    /// <summary>
    /// [远端任务回执] 发起方收到目标机启动结果回执：核销挂起会话 + 更新目标成员卡片 + 记日志。
    /// 挂起会话已超时被移除的迟到回执同样更新卡片（真实终态覆盖"已发送（无回执）"）；
    /// 非本机跟踪的 CommandId（广播快捷指令等）只记日志。自身绝不抛异常（事件回调）。
    /// </summary>
    private void OnRemoteCommandResultReceived(RemoteCommandResult result)
    {
        try
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                var displayName = string.IsNullOrEmpty(result.TargetName) ? result.TargetUid : result.TargetName;
                var statusText = result.Status switch
                {
                    "success" => $"启动成功：{result.TaskName}",
                    "cancelled" => $"执行被取消：{result.TaskName}",
                    _ => $"启动失败：{(string.IsNullOrEmpty(result.Message) ? result.Status : result.Message)}"
                };
                AddLog($"[回执] {displayName} {result.Cmd}「{result.TaskName}」→ {statusText}");

                if (_pendingCommandResults.TryGetValue(result.CommandId, out var pending))
                {
                    pending.RemainingUids.Remove(result.TargetUid);
                    if (pending.RemainingUids.Count == 0)
                    {
                        _pendingCommandResults.Remove(result.CommandId);
                    }
                }

                var member = Members.FirstOrDefault(m => m.PlayerUid == result.TargetUid);
                if (member != null)
                {
                    member.RemoteStartResult = statusText;
                    member.RemoteStartResultState = result.Status == "success" ? "success" : "failed";
                }
            });
        }
        catch
        {
            // 回执展示失败不影响任何主流程
        }
    }

    /// <summary>
    /// [槲寄生·启动中心] 本机 BGI 命令执行入口（仅供 StartupFlowRunner 注入使用）。
    /// 与 ExecuteLocalCommandAsync 的区别：不选目标、不广播 SignalR，只对本机 BGI；
    /// "kill_bgi" 是启动中心私有 cmd（强杀本会话 BGI 进程），其余透传 CommandExecutor。
    /// 监控端无本地 BGI：直接返回失败结果，由调用方记日志按节点策略处理。
    /// </summary>
    internal async Task<CommandResult> ExecuteLocalBgiCommandAsync(string cmd, Dictionary<string, object>? param)
    {
        if (!TryEnterConfigTransferOperation(cmd, out var transferOperation))
        {
            return ConfigTransferRejectedResult();
        }
        using var configTransferOperation = transferOperation;
        if (_config?.ObserverMode == true)
        {
            return new CommandResult { Status = "failed", Message = "监控端无本地 BGI，该节点已跳过" };
        }

        if (cmd == "kill_bgi")
        {
            if (_processMonitor == null)
                return new CommandResult { Status = "failed", Message = "未配置 BGI 路径，无法关闭 BGI" };
            // [P2 仲裁] 收编到仲裁器：信号量串行 + 有意杀死抑制（防守护把本次强杀误判为崩溃再拉起）
            // + 等进程真正退净；杀不掉（提权）时如实返回失败
            var killed = await _processMonitor.KillBgiControlledAsync("启动中心 kill_bgi 节点");
            return killed
                ? new CommandResult { Status = "success", Message = "已强制结束当前会话的 BGI 进程" }
                : new CommandResult { Status = "failed", Message = "无法终止现有 BGI 进程（可能提权运行），请手动关闭 BGI 后重试" };
        }

        if (_commandExecutor == null)
        {
            return new CommandResult { Status = "failed", Message = "未配置 BGI 路径，无法执行 BGI 命令" };
        }

        NoteRoomOrchestrationNewIntent("启动中心产生新的本机执行意图");
        var selfUid = _config?.PlayerUid ?? "";
        return await _commandExecutor.ExecuteAsync(new RemoteCommand
        {
            Cmd = cmd,
            Sender = _config?.PlayerName ?? "",
            SenderUid = selfUid,
            Target = [selfUid],
            CommandId = "startup_" + Guid.NewGuid().ToString("N"),
            Params = param
        });
    }

    /// <summary>从本机 BGI 或在线成员读配置组与一条龙名称列表（用于一键命令绑定选择）。</summary>
    private async Task<(List<string> groups, List<string> oneClicks)> GetLocalConfigsAsync()
    {
        List<string> groups = [];
        List<string> oneClicks = [];

        // 遥控器模式：从在线成员获取配置组/一条龙列表
        if (_config?.ObserverMode == true)
        {
            var target = Members.FirstOrDefault(m => m.PlayerUid == _config.PlayerUid && m.Online
                && (m.ConfigGroups?.Count > 0 || m.OneClickConfigs?.Count > 0));
            if (target != null)
            {
                groups = target.ConfigGroups?.Where(g => !string.IsNullOrEmpty(g)).ToList() ?? [];
                oneClicks = target.OneClickConfigs?.Where(o => !string.IsNullOrEmpty(o)).ToList() ?? [];
            }
            return (groups, oneClicks);
        }

        try
        {
            // [切片4] ext 通道优先，v2 短连接兜底
            var response = await SendBgiIpcPreferredAsync("config.list", null);
            if (response is { Success: true } && !string.IsNullOrEmpty(response.Data))
            {
                var data = JsonSerializer.Deserialize<JsonElement>(response.Data);
                if (data.TryGetProperty("configGroups", out var g) && g.ValueKind == JsonValueKind.Array)
                    groups = JsonSerializer.Deserialize<List<string>>(g.GetRawText()) ?? [];
                if (data.TryGetProperty("oneClickConfigs", out var oc) && oc.ValueKind == JsonValueKind.Array)
                    oneClicks = JsonSerializer.Deserialize<List<string>>(oc.GetRawText()) ?? [];
            }
        }
        catch (Exception ex)
        {
            AddLog($"读取本机配置列表失败: {ex.Message}");
        }
        return (groups, oneClicks);
    }

    /// <summary>根据模式应用运行时边界（创建/销毁 BGI 进程监控和命令执行器）。</summary>
    private void ApplyModeRuntime(bool observerMode)
    {
        if (observerMode)
        {
            _processMonitor?.Dispose();
            _processMonitor = null;
            _commandExecutor = null;
            // [P1] 复位上线状态/清挂起补报/基线封口 int.MaxValue（避免切回执行模式后边沿检测自动触发上线），
            // 全部收口进状态机
            _intentLifecycle.OnModeSwitched();
            // [冷却倒计时] 切遥控器模式后不再跑边沿检测，停掉残留倒计时显示
            StopOnlineDebounceCountdown();
            AddLog("遥控器模式已启用，跳过 BGI 进程监控");
        }
        else if (!string.IsNullOrEmpty(_config?.BgiPath))
        {
            _processMonitor = new BgiProcessMonitor(_config.BgiPath, AddLog, BgiPackageUpdateService.TryLaunchWhileNotInstalling);
            // [P1] 原 OnBgiStarted 处理器（`_lastOnlineGeneration = 0`）已整体删除、不再订阅：
            // BGI 重启后的 0 快照由 OnlineIntentLifecycle 的本会话 generation 高水位忽略；
            // 新触发会继续使用持久化的递增 generation。主动清零基线会把旧高 gen 残留
            // 当成新边沿，曾放大成幻影上线，因此不再在进程重启回调里清零。
            _processMonitor.OnBgiCrashed += async () =>
            {
                // [P2 仲裁] 崩溃重启收编到仲裁器：原 Interlocked 重入守卫（_isBgiRestarting）已删除——
                // 仲裁器 SemaphoreSlim 已串行化全部杀/启操作（含回退重启与 kill_bgi），双守卫语义重复，
                // 且 async 等待（杀+等退净最长十余秒）期间 Interlocked 长时间占位会挡住合法重启。
                // async void 事件处理器必须 try/catch 兜底，异常不能逃逸出事件回调。
                // [常开守护 2026-09-11] 守护判定已改为电平式（没进程就拉起），本处理器不再有"补判"场景。
                try
                {
                    AddLog("BGI 已崩溃，自动重启");
                    var restarted = await _processMonitor.RestartBgiControlledAsync(null, "崩溃守护");
                    if (!restarted)
                    {
                        // 两种失败：旧进程杀不掉（提权）／启动调用失败。守护保持常开，冷却后会自动重试，不再静默。
                        AddLog("崩溃自动重启未完成（无法终止残留进程或启动失败，详见上方日志）；守护将在冷却结束后自动重试");
                        return;
                    }
                    AddLog("BGI 已自动重启");
                    _ = ReportStatusAsync();
                }
                catch (Exception ex)
                {
                    AddLog($"崩溃自动重启异常: {ex.Message}");
                }
            };
            if (_config.GuardBgi)
            {
                _processMonitor.Start();
            }
            // [P3 对账] isBatchInFlight：供 CommandExecutor 区分"批次在跑的中断上下文"（无损拒绝保护）
            // 与"孤儿残留上下文"（对账清除），判定以 _activeBatch 存活为准
            _commandExecutor = new CommandExecutor(_processMonitor, _config.BgiPath, () => _externalClient,
                AddLog, () =>
                {
                    if (HasLocalCoordinatedExecutionResponsibility || HasPurchaseExecutionResponsibility()) return true;
                    if (HasReleasedLocalCoordinatedBatch) return false;
                    TaskCenterHost? host;
                    lock (_taskCenterHostGate) host = _taskCenterHost;
                    return host?.HasUnsettledOnlineHoeingHandoff == true;
                }, recoverOnlineHandoff: async () =>
                {
                    await RetryFinishedCoordinatedCleanupAsync();
                    await TaskCenterHost.RecoverOnlineHandoffsBeforeStartAsync();
                },
                roomOrchestrationAdmission: (request, ct) => TaskCenterHost.AdmitRoomOrchestrationStartAsync(request, ct));
        }
    }

    /// <summary>切换执行/监控模式。点击右上角连接徽章触发。</summary>
    private async Task SwitchModeAsync()
    {
        if (!CanEditConfiguration) { AddLog(ConfigTransferBlockedMessage); return; }
        if (_config == null) return;
        var targetObserver = !_config.ObserverMode;
        var modeName = targetObserver ? "监控" : "执行";

        if (!ShowModeSwitchConfirm(modeName)) return;

        _config.ObserverMode = targetObserver;
        _configManager?.Save(_config);
        ApplyModeRuntime(targetObserver);
        NotifyModeBindings();
        AddLog($"已切换为{modeName}模式，正在重建连接...");
        await RefreshAsync();
    }

    /// <summary>切换模式确认弹窗（深色鎏金主题）。</summary>
    private bool ShowModeSwitchConfirm(string modeName) => ShowSwitchConfirmDialog(
        $"切换为{modeName}模式",
        modeName == "监控"
            ? "切换为监控模式后，本机 BGI 进程将继续运行，但助手将不再监控 BGI 状态。是否继续切换？"
            : "切换为执行模式后，助手将重新监控本机 BGI 状态并参与联机任务。是否继续切换？");

    /// <summary>通用切换确认弹窗（深色鎏金主题；总开关/子开关/执行监控切换共用）。</summary>
    private bool ShowSwitchConfirmDialog(string title, string tipText)
    {
        var window = new Window
        {
            Title = title,
            Width = 380, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        MemberDialogTheme.Apply(window);
        var panel = new Grid { Margin = new Thickness(20) };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleLabel = new TextBlock
        {
            Text = title,
            FontSize = 15, FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetRow(titleLabel, 0);
        panel.Children.Add(titleLabel);

        var tip = new TextBlock
        {
            Text = tipText,
            FontSize = 12,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0x97, 0xC0)),
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(tip, 2);
        panel.Children.Add(tip);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancelBtn = new Button
        {
            Content = "取消", Width = 80, Height = 30, Margin = new Thickness(0, 0, 10, 0),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)),
            BorderThickness = new Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        var okBtn = new Button
        {
            Content = "确定切换", Width = 80, Height = 30,
            FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand
        };
        okBtn.Background = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        okBtn.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16));
        btnPanel.Children.Add(cancelBtn);
        btnPanel.Children.Add(okBtn);
        Grid.SetRow(btnPanel, 4);
        panel.Children.Add(btnPanel);

        window.Content = panel;
        bool result = false;
        okBtn.Click += (_, _) => { result = true; window.Close(); };
        cancelBtn.Click += (_, _) => window.Close();
        window.ShowDialog();
        return result;
    }

    /// <summary>打开设置弹窗（复用首次配置向导 SettingsWindow）。</summary>
    /// <summary>切换设置页面显示（成员列表 ↔ 设置页）。</summary>
    private void ToggleSettings()
    {
        IsShowingSettings = !IsShowingSettings;
    }

    /// <summary>打开房间设置弹窗（复用 SettingsWindow）。</summary>
    private void OpenRoomSettings()
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null || RoomSwitchHasPendingRequest) return;
        if (!CanEditConfiguration) { AddLog(ConfigTransferBlockedMessage); return; }
        if (_config == null || _configManager == null) return;
        var newConfig = SettingsWindow.ShowSettingsDialog(_config, validate: ValidateSettingsConnectionChange);
        if (newConfig != null) ApplySavedAssistantSettings(newConfig);
        }

    /// <summary>当前配置（供 XAML 绑定启动策略开关/下拉选择）。</summary>
    public AssistConfig? Config => _config;

    /// <summary>设置迁移服务（打包/解包 %APPDATA%/NexusBGI 全部设置 JSON）。</summary>
    private readonly ConfigTransferService _configTransfer = new();

    /// <summary>退出本进程并延时拉起新实例：单实例互斥体按进程存在，必须等旧进程退出后新进程才能启动成功。</summary>
    private static void RestartAssistant()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            MessageBox.Show("无法定位助手程序，请手动重新打开。");
            return;
        }
        // 更新 BGI 时被占用的助手文件会被改名为 “xxx.exe.old-时间戳”，运行中的进程路径可能随之变化；
        // 重启必须启动更新后的新文件，所以还原成原始文件名。
        var renamedAside = System.Text.RegularExpressions.Regex.Match(exe, @"\.old-\d{17}$");
        if (renamedAside.Success)
        {
            var original = exe[..renamedAside.Index];
            if (File.Exists(original)) exe = original;
        }
        try
        {
            // cmd 延时约 1 秒再启动，等旧进程退出释放单实例互斥体
            Process.Start(new ProcessStartInfo("cmd.exe",
                $"/c ping -n 3 -w 500 127.0.0.1 > nul & start \"\" \"{exe}\"")
            { CreateNoWindow = true, UseShellExecute = false });
        }
        catch
        {
            MessageBox.Show("自动重启失败，请手动重新打开助手。");
        }
        Application.Current.Shutdown();
    }

    /// <summary>总开关·有效单机模式（离线优先原则）：手动单机开关 或 服务器地址留空（空地址必定是单机模式）。
    /// 单机时完全不发起服务器连接；本地功能（槲寄生/本机日志/本机 IPC/跨会话只读查询）不受影响。</summary>
    public bool IsStandaloneMode => _config != null && (_config.StandaloneMode || string.IsNullOrWhiteSpace(_config.ServerUrl));

    /// <summary>是否处于遥控器模式（ObserverMode=true）。供连接徽章 MultiDataTrigger 判断。</summary>
    public bool IsObserverMode => _config?.ObserverMode == true;

    /// <summary>执行模式（IsObserverMode 的反向，供 IsEnabled 绑定；正向属性免引入反向转换器）。</summary>
    public bool IsExecutorMode => !IsObserverMode;

    /// <summary>最近一次本地任务状态快照（10s 状态轮询的 task.status 产物）。
    /// 嘟嘟可卡死心跳检测用：只读缓存，不新起 IPC 轮询。</summary>
    public ControlStatus? LatestLocalStatus { get; private set; }

    /// <summary>最近一次联机上线代序号（onlineGeneration 边沿检测的最近已处理值，[P1] 转发状态机快照）。
    /// 嘟嘟可批次统计用做批次键；int.MaxValue 为"未知"兜底值，调用方应视为拿不到。</summary>
    public int? CurrentOnlineGeneration => _intentLifecycle.CurrentOnlineGeneration;

    /// <summary>SignalR 客户端出口（可能为 null，懒解析即可）。嘟嘟可 P5 截图汇聚用。</summary>
    internal SignalRClient? SignalR => _signalRClient;

    /// <summary>随 BGI 启动（开关，切换即保存，不执行即时窗口动作）。
    /// 生效时机：BGI 下次启动时由 BGI 主程序读取配置并拉起助手。</summary>
    public bool AutoLaunchWithBgi
    {
        get => _config?.AutoLaunchWithBgi ?? false;
        set
        {
            if (_config != null && _config.AutoLaunchWithBgi != value)
            {
                _config.AutoLaunchWithBgi = value;
                SaveConfig();
                OnPropertyChanged();
                // 注意：不再执行即时生效（不调 App.SetAutoLaunchWithBgi）。
                // 用户明确要求：勾选开关只保存配置，不应立即隐藏/弹窗窗口。
                // 生效时机由 BGI 侧 TryAutoLaunchAssistant 在下次 BGI 启动时完成。
            }
        }
    }

    /// <summary>开机自启动：系统登记成功后才更新设置。</summary>
    public bool AutoLaunchOnBoot
    {
        get => _config?.AutoLaunchOnBoot ?? false;
        set
        {
            if (_config is null || _config.AutoLaunchOnBoot == value) return;
            var result = ConfigureAutoStartup(value, AutoLaunchOnBootModeIndex);
            if (!result.Success) ReportAutoStartupFailure(result);
        }
    }

    internal Func<bool, bool, bool, AutoStartupRegistrationResult> AutoStartupApply { get; set; }
        = (enabled, minimized, allowElevation) => enabled
            ? App.RegisterAutoStartup(minimized, allowElevation)
            : App.UnregisterAutoStartup(allowElevation);

    internal AutoStartupRegistrationResult ConfigureAutoStartup(bool enabled, int modeIndex, bool allowElevation = true)
    {
        if (_configTransferInProgress) return new(false, ConfigTransferBlockedMessage);
        if (_config is null) return new(false, "助手配置尚未加载，请稍后重试。");
        if (modeIndex is not (0 or 1)) return new(false, "启动方式无效，请重新选择弹窗或托盘。");
        var previousEnabled = _config.AutoLaunchOnBoot;
        var previousMinimized = _config.AutoLaunchOnBootMinimized;
        var result = AutoStartupApply(enabled, modeIndex == 1, allowElevation);
        if (result.Success)
        {
            _config.AutoLaunchOnBoot = enabled;
            _config.AutoLaunchOnBootMinimized = modeIndex == 1;
            var persistence = PersistAutoStartupSettings();
            if (!persistence.Success)
            {
                _config.AutoLaunchOnBoot = previousEnabled;
                _config.AutoLaunchOnBootMinimized = previousMinimized;
                var restoreConfiguration = PersistAutoStartupSettings();
                var restoreRegistration = AutoStartupApply(previousEnabled, previousMinimized, allowElevation);
                var restored = restoreConfiguration.Success && restoreRegistration.Success;
                result = new(false, persistence.Message + (restored
                    ? " 已恢复原来的自启动设置。"
                    : " 原设置未能完整恢复，实际自启动状态未确认："
                        + restoreConfiguration.Message + " " + restoreRegistration.Message)) { StateUnconfirmed = !restored };
            }
        }
        // 失败时通知绑定读回旧值，不能把取消授权显示为已开启。
        OnPropertyChanged(nameof(AutoLaunchOnBoot));
        OnPropertyChanged(nameof(AutoLaunchOnBootModeIndex));
        return result;
    }

    internal Func<AutoStartupRegistrationResult>? AutoStartupPersist { get; set; }

    private AutoStartupRegistrationResult PersistAutoStartupSettings()
    {
        try
        {
            if (AutoStartupPersist is not null) return AutoStartupPersist();
            if (_configManager is null || _config is null)
                return new(false, "助手配置尚未加载，无法保存登录自启动设置。");
            SaveConfig();
            using var document = System.Text.Json.JsonDocument.Parse(_configManager.ReadRawJson());
            var root = document.RootElement;
            if (root.TryGetProperty("autoLaunchOnBoot", out var enabled)
                && enabled.GetBoolean() == _config.AutoLaunchOnBoot
                && root.TryGetProperty("autoLaunchOnBootMinimized", out var minimized)
                && minimized.GetBoolean() == _config.AutoLaunchOnBootMinimized)
                return new(true, "登录自启动设置已保存并读回确认。");
            return new(false, "登录自启动设置保存后的读回不一致。");
        }
        catch (Exception ex)
        {
            return new(false, "登录自启动设置保存失败：" + ex.GetBaseException().Message);
        }
    }

    private void ReportAutoStartupFailure(AutoStartupRegistrationResult result)
    {
        AddLog("[登录自启动] " + result.Message);
        MessageBox.Show(result.Message, "登录自启动设置未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>守护 BGI（开关，切换即保存 + 即时生效）</summary>
    public bool GuardBgi
    {
        get => _config?.GuardBgi ?? false;
        set
        {
            if (_config != null && _config.GuardBgi != value)
            {
                _config.GuardBgi = value;
                SaveConfig();
                OnPropertyChanged();
                // 即时生效：开关切换立即启动/停止守护检测
                if (value)
                    _processMonitor?.Start();
                else
                    _processMonitor?.Stop();
            }
        }
    }

    /// <summary>随 BGI 启动模式：0=弹窗启动，1=静默缩小到托盘</summary>
    public int AutoLaunchWithBgiModeIndex
    {
        get => _config?.AutoLaunchWithBgiMinimized == true ? 1 : 0;
        set
        {
            if (_config != null)
            {
                var minimized = value == 1;
                if (_config.AutoLaunchWithBgiMinimized != minimized)
                {
                    _config.AutoLaunchWithBgiMinimized = minimized;
                    SaveConfig();
                }
                // 必须通知：启动中心与设置页绑同一属性，靠它跨页实时刷新
                OnPropertyChanged();
            }
        }
    }

    /// <summary>开机自启动模式：0=弹窗启动，1=静默缩小到托盘</summary>
    public int AutoLaunchOnBootModeIndex
    {
        get => _config?.AutoLaunchOnBootMinimized == true ? 1 : 0;
        set
        {
            if (_config != null)
            {
                var minimized = value == 1;
                if (_config.AutoLaunchOnBootMinimized != minimized)
                {
                    if (_config.AutoLaunchOnBoot)
                    {
                        var result = ConfigureAutoStartup(true, value);
                        if (!result.Success) ReportAutoStartupFailure(result);
                        return;
                    }
                    _config.AutoLaunchOnBootMinimized = minimized;
                    SaveConfig();
                }
                // 必须通知：启动中心与设置页绑同一属性，靠它跨页实时刷新
                OnPropertyChanged();
            }
        }
    }

    // ===== 上线锄地「完成后动作」（持久化：AssistConfig.onlineHoeingCompletion*；绑定弹窗配置）=====

    /// <summary>策略枚举 ↔ 持久化字符串映射（"resume"/"stop"/"runSpecified"）。</summary>
    private static string PolicyToString(TaskConflictPolicy policy) => policy switch
    {
        TaskConflictPolicy.Stop => "stop",
        TaskConflictPolicy.RunSpecified => "runSpecified",
        _ => "resume"
    };

    private static TaskConflictPolicy PolicyFromString(string? value) => value switch
    {
        "stop" or "switchRoom" => TaskConflictPolicy.Stop,
        "runSpecified" => TaskConflictPolicy.RunSpecified,
        _ => TaskConflictPolicy.Resume
    };

    /// <summary>[任务策略] 上线锄地完成后动作快照（持久化字段 → 不可变快照，传给 CommandExecutor 收尾用；
    /// 批次末尾与 10s resume 定时器两处共用）。</summary>
    private TaskConflictPolicySettings SnapshotOnlineHoeingPolicy()
    {
        lock (_onlineHoeingRoomSaveGate) return CompletionPolicyFields.Snapshot(_config);
    }

    private sealed record OnlineHoeingEditBaseline(string ProfileId, string Server, string RoomCode,
        string Uid, string InstanceId, bool ObserverMode, string BgiPath, string[] Names, string[] Types,
        TaskConflictPolicySettings Completion, string PurchaseWaitingTaskJson)
    {
        public bool MatchesIdentity(AssistConfig? config) => config != null && config.ActiveRoomProfileId == ProfileId
            && config.EffectiveRoomCode == RoomCode && RoomServerAddress.Same(config.ServerUrl, Server)
            && config.PlayerUid == Uid && config.ClientInstanceId == InstanceId && config.ObserverMode == ObserverMode;
    }

    private OnlineHoeingEditBaseline CaptureOnlineHoeingEdit()
    {
        lock (_onlineHoeingRoomSaveGate)
        {
            var config = _config ?? throw new InvalidOperationException("本机配置未就绪。");
            return new(config.ActiveRoomProfileId, config.ServerUrl, config.EffectiveRoomCode, config.PlayerUid, config.ClientInstanceId,
                config.ObserverMode, config.BgiPath, config.OnlineHoeingGroupNames?.ToArray() ?? [],
                config.OnlineHoeingGroupTypes?.ToArray() ?? [], CompletionPolicyFields.Snapshot(config),
                JsonSerializer.Serialize(config.ActiveRoomProfile?.ArtifactsPurchaseWaitingTask));
        }
    }

    private void SaveOnlineHoeingBindings(List<string> names, List<string> types)
        => SaveOnlineHoeingRoomFields(names, types, null);

    private void SaveOnlineHoeingPolicy(TaskConflictPolicySettings settings)
        => SaveOnlineHoeingRoomFields(null, null, settings);

    internal static string OnlineHoeingBindingRevision(IReadOnlyList<string> names, IReadOnlyList<string> types)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { names, types })));

    private readonly object _onlineHoeingRoomSaveGate = new();
    private readonly System.Windows.Threading.Dispatcher? _onlineHoeingCommitDispatcher =
        Application.Current?.Dispatcher.CheckAccess() == true ? Application.Current.Dispatcher : null;

    /// <summary>只修改本次编辑的字段，活动档案及运行字段作为一次落盘事务确认。</summary>
    private void SaveOnlineHoeingRoomFields(List<string>? names, List<string>? types,
        TaskConflictPolicySettings? completion, OnlineHoeingEditBaseline? baseline = null, bool allowObserverMirror = false,
        string? expectedBindingRevision = null, bool updateArtifactsPurchaseBinding = false,
        string? artifactsPurchaseGroup = null, TaskConflictPolicySettings? purchaseWaitingTask = null)
    {
        // 本机编辑器、远程策略与远程绑定使用同一同步提交点，不能在读回前发布半份新策略。
        if (_disposing || _onlineHoeingCommitDispatcher is { HasShutdownStarted: true })
            throw new InvalidOperationException("助手正在退出，未保存配置。");
        if (_onlineHoeingCommitDispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(() => SaveOnlineHoeingRoomFields(names, types, completion, baseline, allowObserverMirror,
                expectedBindingRevision, updateArtifactsPurchaseBinding, artifactsPurchaseGroup, purchaseWaitingTask));
            return;
        }
        lock (_onlineHoeingRoomSaveGate)
        {
            if (!CanEditConfiguration || RoomSwitchBlocksRoomOperations || _configManager == null || _config == null)
                throw new InvalidOperationException("配置存储或房间状态未就绪，未保存。");
            if (!TryEnterConfigTransferOperation("room_profile_edit", out var configWriteLease))
                throw new InvalidOperationException(ConfigTransferBlockedMessage);
            using var transferOperation = configWriteLease;
            using var writing = _configManager.AcquireWriteGate();
            var expectedRaw = _configManager.ReadRawJson();
            var current = _config;
            if (current.ObserverMode && !allowObserverMirror)
                throw new InvalidOperationException("遥控端不能直接修改本机执行端配置。");
            if (purchaseWaitingTask != null && current.ActiveRoomProfile == null)
                throw new InvalidOperationException("未确认等待期间任务的房间档案，未保存。");
            var editsSpecifiedTask = completion?.HasSpecifiedTask == true || purchaseWaitingTask?.HasSpecifiedTask == true;
            if (expectedBindingRevision != null && expectedBindingRevision != OnlineHoeingBindingRevision(
                current.OnlineHoeingGroupNames ?? [], current.OnlineHoeingGroupTypes ?? []))
                throw new InvalidOperationException("执行端绑定已变化，请重新打开窗口。");
            static bool SameCompletion(TaskConflictPolicySettings a, TaskConflictPolicySettings b)
            {
                var actual = CompletionPolicyFields.Parameters(b);
                return CompletionPolicyFields.Parameters(a).All(p => actual.TryGetValue(p.Key, out var value) && Equals(value, p.Value));
            }
            if (baseline != null)
            {
                if (!baseline.MatchesIdentity(current)
                    || (names != null || editsSpecifiedTask) && baseline.BgiPath != current.BgiPath
                    || names != null && (!baseline.Names.SequenceEqual(current.OnlineHoeingGroupNames ?? [])
                        || !baseline.Types.SequenceEqual(current.OnlineHoeingGroupTypes ?? []))
                    || completion != null && !SameCompletion(baseline.Completion, CompletionPolicyFields.Snapshot(current))
                    || purchaseWaitingTask != null && baseline.PurchaseWaitingTaskJson != JsonSerializer.Serialize(current.ActiveRoomProfile?.ArtifactsPurchaseWaitingTask))
                    throw new InvalidOperationException("房间或正在编辑的配置已变化，请重新打开后保存。");
            }
            if (completion != null && CompletionPolicyFields.ValidateRoomSwitch(current, current.ActiveRoomProfileId, completion) is { } error)
                throw new InvalidOperationException(error);
            // 在持有共享配置写入许可时从最新盘面构造定向更新，不能把无关房间或其它设置恢复到旧内存副本。
            var candidate = JsonSerializer.Deserialize<AssistConfig>(expectedRaw,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("无法读取最近保存的房间配置。");
            if (candidate.ActiveRoomProfileId != current.ActiveRoomProfileId
                || candidate.EffectiveRoomCode != current.EffectiveRoomCode
                || !RoomServerAddress.Same(candidate.ServerUrl, current.ServerUrl)
                || candidate.PlayerUid != current.PlayerUid || candidate.ClientInstanceId != current.ClientInstanceId || candidate.ObserverMode != current.ObserverMode
                || (names != null || editsSpecifiedTask) && candidate.BgiPath != current.BgiPath
                || names != null && (!(candidate.OnlineHoeingGroupNames ?? []).SequenceEqual(current.OnlineHoeingGroupNames ?? [])
                    || !(candidate.OnlineHoeingGroupTypes ?? []).SequenceEqual(current.OnlineHoeingGroupTypes ?? []))
                || completion != null && !SameCompletion(CompletionPolicyFields.Snapshot(candidate), CompletionPolicyFields.Snapshot(current))
                || purchaseWaitingTask != null && (candidate.ActiveRoomProfile == null || JsonSerializer.Serialize(candidate.ActiveRoomProfile.ArtifactsPurchaseWaitingTask)
                    != JsonSerializer.Serialize(current.ActiveRoomProfile?.ArtifactsPurchaseWaitingTask)))
                throw new InvalidOperationException("盘面房间身份或正在编辑的字段已变化，请重新读取后保存。");
            if (completion != null && CompletionPolicyFields.ValidateRoomSwitch(candidate, candidate.ActiveRoomProfileId, completion) is { } diskError)
                throw new InvalidOperationException(diskError);
            if (names != null)
            {
                candidate.OnlineHoeingGroupNames = names.ToList();
                candidate.OnlineHoeingGroupTypes = types?.ToList() ?? throw new InvalidDataException("缺少绑定类型。");
                candidate.OnlineHoeingGroupIndex = 0;
            }
            if (completion != null) CompletionPolicyFields.Apply(candidate, completion);
            if (names != null && !updateArtifactsPurchaseBinding && !current.ObserverMode)
            {
                artifactsPurchaseGroup = ArtifactsPurchaseBinding.FindGroup(names, types, LatestLocalStatus?.ConfigGroupTasksWithStatus,
                    current.ActiveRoomProfile?.ArtifactsPurchaseGroup);
                updateArtifactsPurchaseBinding = true;
            }
            if (candidate.ActiveRoomProfile is { } purchaseProfile)
            {
                if (updateArtifactsPurchaseBinding) purchaseProfile.ArtifactsPurchaseGroup = artifactsPurchaseGroup;
                if (purchaseWaitingTask != null) purchaseProfile.ArtifactsPurchaseWaitingTask = purchaseWaitingTask;
            }
            if (!_configManager.TrySave(candidate, expectedRaw)) throw new IOException("房间配置保存失败或已被更新，原运行配置未修改。");
            var saved = JsonSerializer.Deserialize<AssistConfig>(_configManager.ReadRawJson(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var expectedCompletion = CompletionPolicyFields.Snapshot(candidate);
            bool HasExpectedProfileCompletion(AssistantRoomProfile profile)
            {
                var profileFields = new AssistConfig();
                profile.ApplyCompletionTo(profileFields);
                return SameCompletion(expectedCompletion, CompletionPolicyFields.Snapshot(profileFields));
            }
            bool HasExpectedBindings(IReadOnlyList<string>? savedNames, IReadOnlyList<string>? savedTypes, int index)
                => (candidate.OnlineHoeingGroupNames ?? []).SequenceEqual(savedNames ?? [])
                    && (candidate.OnlineHoeingGroupTypes ?? []).SequenceEqual(savedTypes ?? [])
                    && candidate.OnlineHoeingGroupIndex == index;
            if (saved == null || saved.ActiveRoomProfileId != candidate.ActiveRoomProfileId
                || !HasExpectedBindings(saved.OnlineHoeingGroupNames, saved.OnlineHoeingGroupTypes, saved.OnlineHoeingGroupIndex)
                || !SameCompletion(expectedCompletion, CompletionPolicyFields.Snapshot(saved))
                || candidate.ActiveRoomProfile is { } profile && (saved.ActiveRoomProfile is not { } actualProfile
                    || actualProfile.Id != profile.Id || actualProfile.RoomCode != profile.RoomCode
                    || !RoomServerAddress.Same(saved.GetRoomServerUrl(actualProfile), candidate.GetRoomServerUrl(profile))
                    || !HasExpectedBindings(actualProfile.OnlineHoeingGroupNames, actualProfile.OnlineHoeingGroupTypes, actualProfile.OnlineHoeingGroupIndex)
                    || !HasExpectedProfileCompletion(actualProfile)
                    || purchaseWaitingTask != null && JsonSerializer.Serialize(actualProfile.ArtifactsPurchaseWaitingTask) != JsonSerializer.Serialize(purchaseWaitingTask)))
                throw new IOException("房间配置写入结果未确认，请重新读取核对。");
            if (names != null)
            {
                current.OnlineHoeingGroupNames = names.ToList();
                current.OnlineHoeingGroupTypes = types!.ToList();
                current.OnlineHoeingGroupIndex = 0;
            }
            if (completion != null) CompletionPolicyFields.Apply(current, completion);
            // 普通设置窗口会从档案 ApplyTo；必须立即同步，防止后来保存复活旧完成动作和旧绑定。
            if (current.ActiveRoomProfile is { } active)
            {
                if (names != null)
                {
                    active.OnlineHoeingGroupNames = current.OnlineHoeingGroupNames?.ToList() ?? [];
                    active.OnlineHoeingGroupTypes = current.OnlineHoeingGroupTypes?.ToList() ?? [];
                    active.OnlineHoeingGroupIndex = current.OnlineHoeingGroupIndex;
                }
                if (completion != null) active.CaptureCompletion(current);
                if (updateArtifactsPurchaseBinding) active.ArtifactsPurchaseGroup = artifactsPurchaseGroup;
                if (purchaseWaitingTask != null) active.ArtifactsPurchaseWaitingTask = purchaseWaitingTask;
            }
        }
        // Update only the confirmed local card fields; no spectator connection or selection changes.
        if (_config is { ObserverMode: false } local && Members.FirstOrDefault(m => m.IsSelf) is { } self)
        {
            if (names != null)
            {
                self.OnlineHoeingGroupNames = names.ToList();
                self.OnlineHoeingGroupTypes = types!.ToList();
            }
            if (completion != null)
                self.HoeingCompletionAction = CoordinatedCompletionAction.FromSettings(SnapshotOnlineHoeingPolicy(), local);
        }
        // The orchestration page derives from actual saved room data; do not refresh/rebuild room connections.
        OnPropertyChanged(nameof(Config));
        OnPropertyChanged(nameof(ActiveRoomProfile));
    }

    /// <summary>目录初始化只读保存的计划；不经 TaskCenterHost getter 的旧配置迁移路径。</summary>
    private CompletionTargetCatalogService GetCompletionTargetCatalogService()
    {
        var store = new WorkflowStore(WorkflowStore.DefaultFlowsDir());
        var client = GetBoundTaskCenterClient();
        return new CompletionTargetCatalogService(store.List, store.LoadSnapshot,
            client == null ? null : new BgiExternalCatalogTransport(client, AddLog));
    }

    /// <summary>任务策略远程互改通道（惰性构造，与 RemoteConfigEditService 同模式）。</summary>
    private TaskPolicySyncService GetTaskPolicySync()
        => _taskPolicySync ??= new TaskPolicySyncService(
            sendAsync: async rc =>
            {
                var client = _signalRClient;
                if (client == null || !client.IsConnected) return false;
                await client.SendRemoteCommandAsync(rc);
                return true;
            },
            getSelfUid: () => _config?.PlayerUid ?? "",
            getSelfName: () => _config?.PlayerName ?? "");

    private void SaveConfig()
    {
        _configManager?.Save(_config!);
    }

    /// <summary>
    /// 配置加载后刷新设置页绑定（否则 UI 初次绑定时 _config 为 null，控件显示未选/未读状态）。
    /// 在 InitializeAsync 里 _config 加载完成后调用。
    /// </summary>
    private void RefreshSetupBindings()
    {
        OnPropertyChanged(nameof(ConfigurationScheduledOnlineMessage));
        OnPropertyChanged(nameof(ConfigurationTransferStatusMessage));
        NotifyStartupPreferences();
        // 启动策略配置可能在界面创建后才加载。
        OnPropertyChanged(nameof(AutoLaunchWithBgi));
        OnPropertyChanged(nameof(AutoLaunchOnBoot));
        OnPropertyChanged(nameof(GuardBgi));
        OnPropertyChanged(nameof(CheckBgiUpdatesOnStartup));
        NotifyRemoteUpdateStateChanged();
        OnPropertyChanged(nameof(AutoLaunchWithBgiModeIndex));
        OnPropertyChanged(nameof(AutoLaunchOnBootModeIndex));
        // （上线锄地「完成后动作」已移至绑定弹窗、按键策略移至按键设置弹窗，均为代码构建弹窗，不走设置页绑定刷新）
        // 模式派生属性同样依赖 _config，初次绑定发生在配置加载前，必须一并刷新
        // （缺这两条曾导致：监控模式下按 IsExecutorMode 隐藏设置的绑定永远停在初值 Visible）
        NotifyModeBindings();
    }

    /// <summary>模式派生属性通知：_config 加载/替换后调用，驱动依赖 ObserverMode 的 UI 显隐。</summary>
    private void NotifyModeBindings()
    {
        RestorePurchaseMonitorMemory();
        OnPropertyChanged(nameof(IsObserverMode));
        OnPropertyChanged(nameof(IsExecutorMode));
        OnPropertyChanged(nameof(FirstPageSummary));
        NotifyRoomOrchestrationModeProperties();
        foreach (var member in Members) member.IsObserverMode = IsObserverMode;
        // 服务器地址/单机开关变化同样影响派生属性（设置弹窗清空地址 = 单机模式）
        OnPropertyChanged(nameof(IsStandaloneMode));
    }

    private void OpenSettings()
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null || RoomSwitchHasPendingRequest) return;
        if (!CanEditConfiguration) { AddLog(ConfigTransferBlockedMessage); return; }
        if (_config == null || _configManager == null) return;
        var newConfig = SettingsWindow.ShowSettingsDialog(_config, validate: ValidateSettingsConnectionChange);
        if (newConfig != null) ApplySavedAssistantSettings(newConfig);
    }

    /// <summary>配置一个一键按钮的绑定（弹窗选配置组或一条龙）。返回 true 表示绑定成功。
    /// 绑别人时列表取该成员上报的配置缓存（targetMember.ConfigGroups/OneClickConfigs），
    /// 不用本机列表——各成员的 BGI 配置清单不同，绑错名字对方执行时找不到配置。</summary>
    private async Task<bool> BindQuickCommandAsync(string key, MemberViewModel? targetMember = null)
    {
        using var roomEffect = TryEnterAssistantRoomEffect();
        if (roomEffect is null) return false;
        if (_config == null || _configManager == null) return false;
        List<string> groups;
        List<string> oneClicks;
        var bindingOther = targetMember != null && targetMember.PlayerUid != _config.PlayerUid;
        if (bindingOther)
        {
            // 绑别人：用对方周期上报的配置清单（可能是缓存，BGI 未连时为空或过期）
            groups = (targetMember!.ConfigGroups ?? []).Where(g => !string.IsNullOrEmpty(g)).ToList();
            oneClicks = (targetMember.OneClickConfigs ?? []).Where(o => !string.IsNullOrEmpty(o)).ToList();
            if (groups.Count == 0 && oneClicks.Count == 0)
            {
                MessageBox.Show($"未获取到 {targetMember.PlayerName} 的配置组/一条龙列表（对方 BGI 未连接或未上报）");
                return false;
            }
        }
        else
        {
            (groups, oneClicks) = await GetLocalConfigsAsync();
            if (groups.Count == 0 && oneClicks.Count == 0)
            {
                MessageBox.Show("无法读取本机 BGI 的配置组/一条龙列表，请确认 BGI 已启动且已同步脚本");
                return false;
            }
        }

        var names = new List<string>();
        names.AddRange(groups.Select(g => "[配置组] " + g));
        names.AddRange(oneClicks.Select(o => "[一条龙] " + o));

        var dialog = new Window
        {
            Title = $"绑定 {key}",
            Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        MemberDialogTheme.Apply(dialog);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = bindingOther
                ? $"为 {targetMember!.PlayerName} 的「{key}」选择要执行的配置组或一条龙（列表来自对方上报）："
                : $"为「{key}」选择要执行的配置组或一条龙：",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            Margin = new Thickness(0, 0, 0, 12),
            TextWrapping = TextWrapping.Wrap
        });
        var list = new ListBox
        {
            ItemsSource = names, Height = 260, FontSize = 13,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0xD4, 0xAF, 0x37)),
            BorderThickness = new Thickness(1),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0x26, 0x23, 0x4E)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF2, 0xFA))
        };
        panel.Children.Add(list);
        var bindBtnBg = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        var okBtn = new Button { Content = "绑定", Width = 120, Margin = new Thickness(0, 12, 8, 0), FontWeight = FontWeights.SemiBold, Background = bindBtnBg, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16)), BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand };
        var cancelBtn = new Button { Content = "取消", Width = 120, Margin = new Thickness(8, 12, 0, 0), Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)), Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)), BorderThickness = new Thickness(1), BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)), Cursor = System.Windows.Input.Cursors.Hand };
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        btnRow.Children.Add(okBtn);
        btnRow.Children.Add(cancelBtn);
        panel.Children.Add(btnRow);
        dialog.Content = panel;

        string? selected = null;
        okBtn.Click += (_, _) => { selected = list.SelectedItem?.ToString(); dialog.DialogResult = true; };
        // 双击选择
        list.MouseDoubleClick += (_, _) => { selected = list.SelectedItem?.ToString(); dialog.DialogResult = true; };
        cancelBtn.Click += (_, _) => dialog.DialogResult = false;

        if (dialog.ShowDialog() == true && !string.IsNullOrEmpty(selected))
        {
            // 去掉"[配置组] "/"[一条龙] "前缀
            var value = selected.StartsWith("[配置组] ") ? selected["[配置组] ".Length..]
                        : selected.StartsWith("[一条龙] ") ? selected["[一条龙] ".Length..] : selected;
            var isOneClick = selected.StartsWith("[一条龙] ");
            if (targetMember == null || targetMember.PlayerUid == _config?.PlayerUid)
            {
                // 绑自己：直接保存
                var boundValue = (isOneClick ? "ONEDRAGON:" : "GROUP:") + value;
                _config.QuickCommands[key] = boundValue;
                _configManager.Save(_config);
                AddLog($"{key} 已绑定: {value} ({(isOneClick ? "一条龙" : "配置组")})");
                // 同步更新 MemberViewModel 的 QuickCommands，使弹窗能立即反映绑定状态
                if (targetMember != null)
                {
                    targetMember.QuickCommands[key] = boundValue;
                }
                // 遥控器模式：本机没有 BGI，绑"自己"实际是绑同 UID 的执行端，
                // 必须推送 set_quick_command 让执行端保存新绑定，否则执行端读旧值执行。
                if (_config?.ObserverMode == true && _signalRClient != null)
                {
                    var cmd = new RemoteCommand
                    {
                        Cmd = "set_quick_command",
                        Sender = _config?.PlayerName ?? "",
                        SenderUid = _config?.PlayerUid ?? "",
                        Target = [targetMember?.PlayerUid ?? _config?.PlayerUid ?? ""],
                        CommandId = "quickcmd_" + DateTime.Now.Ticks,
                        Params = new Dictionary<string, object>
                        {
                            { "key", key },
                            { "value", boundValue },
                            { "isOneClick", isOneClick }
                        }
                    };
                    await _signalRClient.SendRemoteCommandAsync(cmd);
                    AddLog($"遥控模式：已向执行端下发绑定 {key}：{value}");
                }
            }
            else
            {
                // 绑别人：下发远程命令
                var cmd = new RemoteCommand
                {
                    Cmd = "set_quick_command",
                    Sender = _config?.PlayerName ?? "",
                    SenderUid = _config?.PlayerUid ?? "",
                    Target = [targetMember.PlayerUid],
                    CommandId = "quickcmd_" + DateTime.Now.Ticks,
                    Params = new Dictionary<string, object>
                    {
                        { "key", key },
                        { "value", (isOneClick ? "ONEDRAGON:" : "GROUP:") + value },
                        { "isOneClick", isOneClick }
                    }
                };
                AddLog($"向 {targetMember.PlayerName} 下发绑定 {key}：{(isOneClick ? "一条龙" : "配置组")}「{value}」");
                if (_signalRClient != null)
                    await _signalRClient.SendRemoteCommandAsync(cmd);
            }
            return true;
        }
        return false;
    }

    /// <summary>执行一键命令：始终弹分成员列弹窗，可配置各成员绑定并执行。</summary>
    private async Task ExecuteQuickCommandAsync(string key)
    {
        if (IsChuanSanRoom) { AddLog(ChuanSanNotReady); return; }
        if (!CanOperateDisplayedRoom) return;
        if (_config == null || _configManager == null || _signalRClient == null)
        {
            MessageBox.Show("助手未初始化或未连接");
            return;
        }
        // 始终弹分成员列弹窗，无论是否有绑定
        await ShowQuickCommandBindForMembersDialog(key);
    }

    /// <summary>显示一键命令的确认弹窗（含"修改"按钮）。返回 confirm/cancel/modify。</summary>
    private string ShowQuickConfirmDialog(string key, string value, bool isOneClick, int onlineCount)
    {
        var dialog = new Window
        {
            Title = $"确认下发",
            Width = 440,
            Height = 190,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = $"确认对 {onlineCount} 个在线成员下发「{key}」→ 本机{(isOneClick ? "一条龙" : "配置组")}「{value}」？",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            TextWrapping = TextWrapping.Wrap
        });
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 0) };
        var confirmBtnBg = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        var cancelBtn = new Button { Content = "取消", Width = 90, Margin = new Thickness(0, 0, 8, 0), Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)), Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)), BorderThickness = new Thickness(1), BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)), Cursor = System.Windows.Input.Cursors.Hand };
        var modifyBtn = new Button { Content = "修改", Width = 90, Margin = new Thickness(0, 0, 8, 0), Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)), Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)), BorderThickness = new Thickness(1), BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)), Cursor = System.Windows.Input.Cursors.Hand };
        var confirmBtn = new Button { Content = "确认", Width = 90, FontWeight = FontWeights.SemiBold, Background = confirmBtnBg, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16)), BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand };
        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(modifyBtn);
        btnRow.Children.Add(confirmBtn);
        panel.Children.Add(btnRow);
        dialog.Content = panel;

        string result = "cancel";
        confirmBtn.Click += (_, _) => { result = "confirm"; dialog.DialogResult = true; };
        modifyBtn.Click += (_, _) => { result = "modify"; dialog.DialogResult = true; };
        cancelBtn.Click += (_, _) => { result = "cancel"; dialog.DialogResult = true; };
        if (dialog.ShowDialog() == true) return result;
        return "cancel";
    }

    /// <summary>快捷指令分成员绑定弹窗：显示所有在线成员，各自可绑定配置组/一条龙，底部"确认执行"完成下发。</summary>
    private async Task ShowQuickCommandBindForMembersDialog(string key)
    {
        var onlineMembers = Members.Where(m => m.Online).ToList();
        if (onlineMembers.Count == 0)
        {
            MessageBox.Show("没有在线成员可配置");
            return;
        }

        var context = CurrentControlContext();
        var dialog = CreateQuickCommandBindingWindow(key, onlineMembers);
        dialog.Owner = Application.Current.MainWindow;
        if (dialog.ShowDialog() != true) return;
        if (context != CurrentControlContext() || RoomSwitchBlocksRoomOperations)
        {
            AddLog("确认窗口的房间已变化，请重新确认快捷指令。");
            return;
        }
        await ExecuteBoundQuickCommandAsync(key, onlineMembers, dialog.UseCompletionActions,
            dialog.ConfirmedCompletionActions, dialog.ConfirmedTargetUids);
    }

    private CoordinatedCompletionAction? MemberCompletionAction(MemberViewModel member)
        => member.PlayerUid == _config?.PlayerUid && IsExecutorMode
            ? CoordinatedCompletionAction.FromSettings(SnapshotOnlineHoeingPolicy(), _config) : member.HoeingCompletionAction;

    private string QuickCommandBinding(string key, MemberViewModel member)
        => member.PlayerUid == _config?.PlayerUid && IsExecutorMode
            ? _config?.QuickCommands?.GetValueOrDefault(key) ?? ""
            : member.QuickCommands?.GetValueOrDefault(key) ?? "";

    internal QuickCommandBindingWindow CreateQuickCommandBindingWindow(string key, IReadOnlyList<MemberViewModel> onlineMembers)
    {
        // Freeze exactly what these member rows show. Status broadcasts arriving while the
        // window is open are not another user confirmation of a different completion action.
        var displayedActions = onlineMembers.Distinct().ToDictionary(m => m, MemberCompletionAction);
        MemberViewModel[] Selected() => onlineMembers
            .Where(m => m.IsSelected && m.Online && ParseQuickCommandBinding(QuickCommandBinding(key, m)) != null).ToArray();
        CoordinatedCompletionAction?[] Actions() => Selected()
            .Select(m => displayedActions[m]).ToArray();
        var completionChoice = new CompletionActionChoicePanel(
            _signalRClient?.SupportsQuickCommandCompletion == true && _signalRClient.SupportsCompletionChoice, Actions(), isQuickCommand: true);
        var dialog = new QuickCommandBindingWindow(completionChoice)
        {
            Title = $"为成员配置「{key}」",
            Width = 620,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        MemberDialogTheme.Apply(dialog);
        QuickHoeingConfirmationWindow.ReserveFourMemberHeight(dialog);
        QuickHoeingConfirmationWindow.FitToOwnerWorkArea(dialog);
        var panel = new Grid { Margin = new Thickness(20) };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: 标题
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 1: 成员卡片
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: 完成动作
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 3: 按钮

        // 标题
        panel.Children.Add(new TextBlock
        {
            Text = $"为在线成员配置「{key}」",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });

        // 纵向成员卡片与一键锄地确认弹窗保持一致，长动作说明使用整行宽度。
        var memberList = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        // A switch action can include a long target name and post-switch task summary.
        // Keep the full confirmation accessible without moving the fixed action buttons.
        var memberScroll = new ScrollViewer
        {
            Content = memberList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(memberScroll, 1);
        panel.Children.Add(memberScroll);

        var bindingLabels = new Dictionary<string, TextBlock>();
        string DisplayBinding(string binding) => string.IsNullOrEmpty(binding) ? "未绑定"
            : ParseQuickCommandBinding(binding) is { } parsed
                ? $"{(parsed.Type == "onedragon" ? "一条龙" : "配置组")} · {parsed.Name}" : binding;
        foreach (var member in onlineMembers)
        {
            var cardPanel = new StackPanel();
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var info = new StackPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            header.Children.Add(info);
            cardPanel.Children.Add(header);

            // 成员名
            info.Children.Add(new TextBlock
            {
                Text = $"{member.PlayerName}",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF2, 0xFA)),
                TextWrapping = TextWrapping.Wrap
            });

            // 当前绑定显示：自己优先从持久化配置读（_config 不会因服务端广播覆盖而丢失），别人从 MemberViewModel 读
            var isSelfMember = member.PlayerUid == _config?.PlayerUid;
            var currentBinding = isSelfMember
                ? (_config?.QuickCommands?.GetValueOrDefault(key) ?? "")
                : (member.QuickCommands?.GetValueOrDefault(key) ?? "");
            var bindingLabel = new TextBlock
            {
                Text = DisplayBinding(currentBinding),
                FontSize = 11,
                Foreground = new System.Windows.Media.SolidColorBrush(string.IsNullOrEmpty(currentBinding)
                    ? System.Windows.Media.Color.FromRgb(0xD9, 0xA8, 0x4E)
                    : System.Windows.Media.Color.FromRgb(0x9C, 0x97, 0xC0)),
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            bindingLabels[member.PlayerUid] = bindingLabel;
            info.Children.Add(bindingLabel);

            // 选择按钮
            var selectBtn = new Button
            {
                Content = "选择绑定",
                Width = 100,
                Height = 28,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)),
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)),
                BorderThickness = new Thickness(1),
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            var capturedMember = member;
            selectBtn.Click += async (_, _) =>
            {
                await BindQuickCommandAsync(key, capturedMember);
                // 刷新绑定显示
                var newBinding = capturedMember.QuickCommands?.GetValueOrDefault(key) ?? "";
                bindingLabels[capturedMember.PlayerUid].Text = DisplayBinding(newBinding);
                bindingLabels[capturedMember.PlayerUid].Foreground = new System.Windows.Media.SolidColorBrush(string.IsNullOrEmpty(newBinding)
                    ? System.Windows.Media.Color.FromRgb(0xD9, 0xA8, 0x4E)
                    : System.Windows.Media.Color.FromRgb(0x9C, 0x97, 0xC0));
                completionChoice.UpdateAvailability(_signalRClient?.SupportsQuickCommandCompletion == true
                    && _signalRClient.SupportsCompletionChoice, Actions());
            };
            Grid.SetColumn(selectBtn, 1);
            header.Children.Add(selectBtn);
            var displayed = displayedActions[member];
            var actionText = "锄地后动作：" + (displayed?.Description ?? "尚未上报（需重新读取该成员）")
                + (displayed?.Policy == "switchRoom" ? "（仅实际联机锄地正常完成后）" : "");
            cardPanel.Children.Add(new TextBlock
            {
                Text = actionText, ToolTip = actionText,
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D))
            });

            memberList.Children.Add(new Border
            {
                Child = cardPanel, Style = (Style)dialog.FindResource("MemberDialogCard")
            });
        }

        Grid.SetRow(completionChoice, 2);
        panel.Children.Add(completionChoice);

        // 按钮
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetRow(btnRow, 3);
        var cancelBtn = new Button
        {
            Content = "取消", Width = 90, Height = 32, Margin = new Thickness(0, 0, 8, 0),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)),
            BorderThickness = new Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        var executeBtn = new Button
        {
            Content = "确认执行", Width = 110, Height = 32, FontWeight = FontWeights.SemiBold,
            Cursor = System.Windows.Input.Cursors.Hand, BorderThickness = new Thickness(0)
        };
        executeBtn.Background = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        executeBtn.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16));
        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(executeBtn);
        panel.Children.Add(btnRow);

        dialog.Content = panel;

        dialog.ConfirmButton = executeBtn;
        executeBtn.Click += (_, _) =>
        {
            if (dialog.UseCompletionActions)
            {
                var selected = Selected();
                if (selected.Length == 0 || selected.Select(m => m.PlayerUid).Distinct(StringComparer.Ordinal).Count() != selected.Length
                    || selected.Any(m => displayedActions[m]?.IsValid() != true))
                {
                    MessageBox.Show("已选成员或可确认的完成动作已变化，请重新确认快捷指令。", "快捷指令未确认");
                    return;
                }
                dialog.ConfirmedTargetUids = selected.Select(m => m.PlayerUid).ToArray();
                dialog.ConfirmedCompletionActions = selected.ToDictionary(m => m.PlayerUid,
                    m => displayedActions[m]!, StringComparer.Ordinal);
            }
            dialog.DialogResult = true;
        };
        cancelBtn.Click += (_, _) => dialog.DialogResult = false;
        return dialog;
    }

    internal static CoordinatedHoeingBinding? ParseQuickCommandBinding(string? value)
    {
        var type = value?.StartsWith("ONEDRAGON:", StringComparison.Ordinal) == true ? "onedragon"
            : value?.StartsWith("GROUP:", StringComparison.Ordinal) == true ? "group" : null;
        if (type == null) return null;
        var name = value![(type == "onedragon" ? "ONEDRAGON:".Length : "GROUP:".Length)..];
        return string.IsNullOrWhiteSpace(name) ? null : new(name, type);
    }

    internal async Task ExecuteBoundQuickCommandAsync(string key, IReadOnlyList<MemberViewModel> onlineMembers,
        bool useCompletionActions, IReadOnlyDictionary<string, CoordinatedCompletionAction>? confirmedCompletionActions = null,
        IReadOnlyList<string>? confirmedTargetUids = null)
    {
        if (!TryEnterConfigTransferOperation("bound_quick_start", out var transferOperation))
        { AddLog(ConfigTransferBlockedMessage); return; }
        using var configTransferOperation = transferOperation;
        if (useCompletionActions)
        {
            var selected = onlineMembers.Where(m => (confirmedTargetUids == null ? m.IsSelected : confirmedTargetUids.Contains(m.PlayerUid)) && m.Online
                && ParseQuickCommandBinding(QuickCommandBinding(key, m)) != null).ToArray();
            if (selected.Length == 0) { AddLog("没有在线、被选中且已绑定任务的成员可下发"); return; }
            if (confirmedTargetUids != null && !selected.Select(m => m.PlayerUid).Order(StringComparer.Ordinal)
                    .SequenceEqual(confirmedTargetUids.Order(StringComparer.Ordinal)))
            {
                AddLog($"{key}未发送：确认的成员已变化，请重新确认。");
                return;
            }
            if (selected.Any(m => !CoordinatedCompletionAction.MatchesRoomSwitchConfirmation(
                    confirmedCompletionActions?.GetValueOrDefault(m.PlayerUid), MemberCompletionAction(m))))
            {
                AddLog($"{key}未发送：成员的切房动作未确认或已变化，请重新打开确认窗口。");
                return;
            }
            if (_signalRClient?.SupportsQuickCommandCompletion != true || !_signalRClient.SupportsCompletionChoice
                || selected.Any(m => MemberCompletionAction(m)?.IsValid() != true))
            {
                AddLog($"{key}未发送：服务端或成员尚不支持完成动作，或成员动作配置不完整");
                return;
            }
            var requestId = "quick_" + Guid.NewGuid().ToString("N");
            try
            {
                var batch = await BeginCoordinatedWithContinuationAsync(requestId,
                    selected.Select(m => m.PlayerUid).ToArray(), useCompletionActions: true, quickCommandKey: key,
                    confirmedCompletionActions: confirmedCompletionActions);
                AddLog($"{key}已受理，批次 {batch.BatchId}，完成后使用各成员绑定动作"
                    + (batch.ConfirmedCompletionActions.Values.Any(a => a.Policy == "switchRoom")
                        ? "；切房须有实际联机锄地成功证据并完成批次清理" : ""));
            }
            catch (OperationCanceledException) { AddLog($"{key}原开始请求已取消"); }
            catch (Services.Gateway.GatewayErrorException ex) { AddLog($"{key}开始流程收到服务端错误：{HoeingLogText.BeginError(ex)}。请以原批次记录为准（开始请求={requestId}）"); }
            catch (Exception ex)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var state = await _signalRClient.GetCurrentCoordinatedBatchAsync(timeout.Token);
                    AddLog(state?.RequestId == requestId
                        ? $"{key}已受理，批次 {state.BatchId}，当前阶段 {state.Phase}"
                        : $"{key}受理结果未确认，未自动重发：{ex.Message}");
                }
                catch { AddLog($"{key}受理结果未确认，未自动重发：{ex.Message}"); }
            }
            return;
        }
        var targets = GetSelectedTargets();
        if (targets.Count == 0)
        {
            MessageBox.Show("没有在线且被选中的成员可下发，请勾选要下发的在线成员");
            return;
        }
        await DispatchQuickCommandMembersAsync(onlineMembers, async member =>
        {
            // 自己优先从持久化配置读（_config 不会因服务端广播覆盖而丢失），别人从 MemberViewModel 读
            var binding = ParseQuickCommandBinding(QuickCommandBinding(key, member));
            if (binding == null) return;
            var isOneClick = binding.Type == "onedragon";
            var value = binding.Name;
            if (member.PlayerUid == _config?.PlayerUid)
            {
                if (_commandExecutor != null)
                {
                    var localCmd = new RemoteCommand
                    {
                        Cmd = isOneClick ? "start_oneclick" : "start_group",
                        Params = new Dictionary<string, object>
                        {
                            [isOneClick ? "configName" : "groupName"] = value,
                            ["startFromIndex"] = 0
                        }
                    };
                    CancelRoomOrchestrationPending("新的本机快捷指令", revokeOnline: false);
                    await _commandExecutor.ExecuteAsync(localCmd);
                }
                else
                {
                    // 遥控器模式：无本地 BGI，发给同 UID 的执行端
                    await SendQuickStartAsync(key, isOneClick, value, [member.PlayerUid]);
                }
            }
            else
            {
                await SendQuickStartAsync(key, isOneClick, value, [member.PlayerUid]);
            }
        });

        AddLog("分成员绑定指令已下发");
    }

    internal static Task DispatchQuickCommandMembersAsync(IReadOnlyList<MemberViewModel> members,
        Func<MemberViewModel, Task> dispatch)
    {
        // 本机 ExecuteAsync 等待的是任务终态，不能在逐成员循环中等待它，
        // 否则排在本机之后的队员直到本机任务结束或停止才会收到启动指令。
        // 先固定本次目标，再发起所有操作；保留统一等待，观察完成和异常而不丢弃任务。
        var selected = members.Where(m => m.IsSelected && m.Online).ToArray();
        return Task.WhenAll(selected.Select(async member => await dispatch(member)));
    }

    /// <summary>给选定的在线成员下发执行本机绑定的配置组/一条龙。</summary>
    private async Task SendQuickStartAsync(string key, bool isOneClick, string value, List<string> targets)
    {
        if (!TryEnterConfigTransferOperation("quick_start", out var transferOperation))
        {
            AddLog(ConfigTransferBlockedMessage); return;
        }
        using var configTransferOperation = transferOperation;
        if (_signalRClient == null) return;
        SupersedeRemotePurchaseResets(targets);
        var remoteCmd = new RemoteCommand
        {
            Cmd = isOneClick ? "start_oneclick" : "start_group",
            Sender = _config!.PlayerName,
            SenderUid = _config.PlayerUid,
            Target = targets,
            CommandId = key + "_" + DateTime.Now.Ticks,
            Params = new Dictionary<string, object>
            {
                [isOneClick ? "configName" : "groupName"] = value,
                ["startFromIndex"] = 0,
                ["key"] = key  // 新增：传入命令类型名，供队友查自己的绑定
            }
        };
        await _signalRClient.SendRemoteCommandAsync(remoteCmd);
        AddLog($"已向 {targets.Count} 个在线成员下发 {key}：执行{value}");
    }

    /// <summary>一键锄地：向所有选中成员下发执行他们各自绑定的联机锄地配置组。</summary>
    private async Task ExecuteQuickHoeingAsync()
    {
        if (!CanOperateDisplayedRoom) return;
        if (IsChuanSanRoom) { await StartChuanSanAsync(); return; }
        if (IsPotRoom) { await StartPotManualAsync(); return; }
        if (IsArtifactsPurchaseRoom || CurrentPurchaseGroup != null)
        { AddLog("狗粮团购按主号上线和房间轮值开始，不使用一键锄地。"); return; }
        if (!TryEnterConfigTransferOperation("quick_hoeing", out var transferOperation))
        {
            AddLog(ConfigTransferBlockedMessage); return;
        }
        using var configTransferOperation = transferOperation;
        var targets = GetSelectedTargets();
        if (targets.Count == 0)
        {
            AddLog("没有在线且被选中的成员可下发，请勾选要下发的在线成员");
            return;
        }

        if (_signalRClient == null) return;
        // 一键锄地是全局危险操作（给所有选中成员下发执行锄地配置组），先弹确认，
        // 说明确认后会发生什么，避免误触。
        var context = CurrentControlContext();
        var targetMembers = Members.Where(m => m.IsSelected && m.Online).ToList();
        var confirmation = ShowQuickHoeingConfirmDialog(targetMembers);
        if (!confirmation.Confirmed)
        {
            AddLog("已取消一键锄地下发");
            return;
        }
        if (context != CurrentControlContext() || RoomSwitchBlocksRoomOperations)
        {
            AddLog("一键锄地未发送：确认窗口的房间已变化，请重新确认。");
            return;
        }
        if (confirmation.UseCompletionActions && targets.Any(uid =>
                !CoordinatedCompletionAction.MatchesRoomSwitchConfirmation(
                    confirmation.ConfirmedCompletionActions?.GetValueOrDefault(uid),
                    Members.FirstOrDefault(m => m.PlayerUid == uid) is { } member ? MemberCompletionAction(member) : null)))
        {
            AddLog("一键锄地未发送：成员的切房动作未确认或已变化，请重新打开确认窗口。");
            return;
        }
        if (_signalRClient?.SupportsCoordinatedStart != true)
        {
            AddLog("一键锄地未发送：请先更新支持统一开锄的配套服务端");
            return;
        }
        var requestId = "hoeing_" + Guid.NewGuid().ToString("N");
        try
        {
            var batch = await BeginCoordinatedWithContinuationAsync(requestId, targets,
                useCompletionActions: confirmation.UseCompletionActions,
                confirmedCompletionActions: confirmation.ConfirmedCompletionActions);
            AddLog($"一键锄地已受理，批次 {batch.BatchId}，等待 {batch.ParticipantUids.Count} 名成员准备完成");
        }
        catch (OperationCanceledException) { AddLog("一键锄地原开始请求已取消"); }
        catch (Services.Gateway.GatewayErrorException ex)
        {
            AddLog($"一键锄地开始流程收到服务端错误：{HoeingLogText.BeginError(ex)}。实际受理及撤销结果以原批次记录为准（开始请求={requestId}）");
        }
        catch (Exception ex)
        {
            // 传输异常不能写成未受理；按原开始身份补查，绝不另造请求重发。
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var state = await _signalRClient.GetCurrentCoordinatedBatchAsync(timeout.Token);
                AddLog(state?.RequestId == requestId
                    ? $"一键锄地已受理，批次 {state.BatchId}，当前阶段 {state.Phase}"
                    : "一键锄地受理结果未确认，未自动重发：" + ex.Message);
            }
            catch { AddLog("一键锄地受理结果未确认，未自动重发：" + ex.Message); }
        }
    }

    /// <summary>动作说明直接取成员已有绑定设置；此处仅选择本次是否使用。</summary>
    internal QuickHoeingConfirmationWindow CreateQuickHoeingConfirmation(IReadOnlyList<MemberViewModel> targets)
        => new(targets.Select(m => new QuickHoeingConfirmationMember(m.PlayerUid,
            $"{m.PlayerName}（{m.DisplayUid}）", string.Join(" → ", m.OnlineHoeingGroupNames ?? []),
            MemberCompletionAction(m))).ToArray(),
            _signalRClient?.SupportsCompletionChoice == true);

    private QuickHoeingConfirmationWindow ShowQuickHoeingConfirmDialog(List<MemberViewModel> targets)
    {
        var dialog = CreateQuickHoeingConfirmation(targets);
        dialog.Owner = Application.Current.MainWindow;
        dialog.ShowDialog();
        return dialog;
    }

    private List<string> GetSelectedTargets()
    {
        // 只收"在线且被选中"的成员；离线或未勾选的一律不下发。
        // 返回空 = 无可下发目标（调用方据此提示并阻止）。
        return Members.Where(m => m.IsSelected && m.Online).Select(m => m.PlayerUid).ToList();
    }

    private string? ShowConfigSelectionDialog(string type, List<string> configs, MemberViewModel? member = null)
    {
        if (configs.Count == 0)
        {
            MessageBox.Show($"该成员没有可用的{type}配置");
            return null;
        }

        // 判断是否为缓存数据：BGI 未运行 或 离线
        bool isCached = member != null && (member.BgiStatus != "running" || !member.Online);

        var dialog = RemoteConfigGroupSelectWindow.CreateForExecution(configs, type, isCached);
        dialog.Owner = Application.Current.MainWindow;
        return dialog.ShowDialog() == true ? dialog.SelectedGroup : null;
    }

    /// <param name="sourceMember">清单来源成员（用于提示"数据来自对方上次上报"）；null 表示本机 BGI 直读。</param>
    /// <param name="fallbackReason">清单取不到的原因（非 null = 已退化为手动填写起始序号），必须一并展示，禁止静默降级。</param>
    private string? ShowStartFromDialog(string configName, List<string>? taskList, bool isOneClick = false,
        List<object>? tasksWithStatus = null, List<string>? targetUids = null,
        MemberViewModel? sourceMember = null, string? fallbackReason = null,
        Func<Dictionary<string, object>, Task>? sendTaskEnabledOverride = null)
    {
        // 无任务列表时回退：配置组保持数字输入框；一条龙已切换 GUID 任务 ID 身份（R3），
        // 数字索引不再被 BGI 接受，无清单时按公版语义从头开始执行
        if (taskList == null || taskList.Count == 0)
        {
            if (isOneClick)
            {
                AddLog($"一条龙「{configName}」未获取到任务清单（{fallbackReason ?? "对方未上报"}），按公版语义从头开始执行");
                return "0";
            }
            return ShowStartFromDialogByIndex(configName, fallbackReason)?.ToString();
        }

        // 构建任务选择列表：第 0 项为"从头开始"，其余为真实任务名
        var options = new List<string> { "从头开始" };
        options.AddRange(taskList);

        var dialog = new Window
        {
            Title = "从此处开始执行",
            Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        MemberDialogTheme.Apply(dialog);

        var stack = new StackPanel { Margin = new Thickness(20) };

        // 标题
        stack.Children.Add(new TextBlock
        {
            Text = $"「{configName}」共 {taskList.Count} 个任务",
            FontSize = 15, FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(new TextBlock
        {
            Text = "选择从哪个任务开始（勾选切换启用状态）",
            FontSize = 12,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0x97, 0xC0)),
            Margin = new Thickness(0, 0, 0, 12)
        });

        // 来源提示：清单来自"离线成员的上次上报"时必须说清楚，避免把陈旧快照当成对方当前配置
        if (sourceMember is { Online: false })
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"⚠ {sourceMember.PlayerName} 当前离线，清单来自其上次上报，执行前请确认",
                FontSize = 11,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD9, 0xA8, 0x4E)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
        }

        // 任务列表（ListBox 单选，每行含 CheckBox）
        var listBox = new ListBox
        {
            Height = 300,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0xD4, 0xAF, 0x37)),
            BorderThickness = new Thickness(1),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0x26, 0x23, 0x4E)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF2, 0xFA)),
            FontSize = 13
        };
        for (var i = 0; i < options.Count; i++)
        {
            var isFirst = i == 0;
            // 获取启用状态与真实任务键（config.list 条目自带 index：配置组=项目 Index，一条龙=TaskEnabledList 键）
            var enabled = true;
            // R3 原生身份：一条龙任务键为 GUID 字符串 taskId；配置组保持数字任务键（字符串化）
            var taskKey = isOneClick ? "" : i.ToString();
            if (!isFirst && tasksWithStatus != null && i - 1 < tasksWithStatus.Count)
            {
                var statusInfo = tasksWithStatus[i - 1];
                if (statusInfo is System.Text.Json.JsonElement je)
                {
                    if (isOneClick)
                    {
                        // 一条龙采信条目自带 taskId（TaskEnabledList 的 GUID 键）；缺失则不可寻址
                        if (je.TryGetProperty("taskId", out var idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.String)
                            taskKey = idEl.GetString() ?? "";
                        enabled = je.TryGetProperty("enabled", out var enEl) ? enEl.GetBoolean() : true;
                    }
                    else
                    {
                        // 配置组仅采信 >0 的 index：老文件可能持久化了全 0 的 index，
                        // 采信 0 反而连 BGI 端"重排后按位置匹配"的兜底都配不上
                        if (je.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out var realKey) && realKey > 0)
                            taskKey = realKey.ToString();
                        enabled = je.TryGetProperty("status", out var stEl) ? stEl.GetString() != "Disabled" : true;
                    }
                }
            }
            listBox.Items.Add(new TaskListItemViewModel
            {
                Index = i,
                TaskKey = taskKey,
                Text = isFirst ? options[i] : $"{i}. {options[i]}",
                SubText = isFirst ? "第一个任务" : "",
                IsTask = !isFirst,
                IsEnabled = enabled
            });
        }
        listBox.SelectedIndex = 0;
        // 自定义 ItemTemplate 显示 CheckBox + 文本（双向绑定 IsEnabled）
        var itemTemplate = new DataTemplate();
        var factory = new FrameworkElementFactory(typeof(System.Windows.Controls.StackPanel));
        factory.SetValue(System.Windows.Controls.StackPanel.OrientationProperty, System.Windows.Controls.Orientation.Horizontal);
        var checkBox = new FrameworkElementFactory(typeof(System.Windows.Controls.CheckBox));
        checkBox.SetValue(FrameworkElement.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        checkBox.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        var cbBinding = new System.Windows.Data.Binding("IsEnabled")
        {
            Mode = System.Windows.Data.BindingMode.TwoWay,
            UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged
        };
        checkBox.SetBinding(System.Windows.Controls.CheckBox.IsCheckedProperty, cbBinding);
        factory.AppendChild(checkBox);
        var textBlock = new FrameworkElementFactory(typeof(System.Windows.Controls.TextBlock));
        textBlock.SetValue(FrameworkElement.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        textBlock.SetBinding(System.Windows.Controls.TextBlock.TextProperty, new System.Windows.Data.Binding("Text"));
        factory.AppendChild(textBlock);
        itemTemplate.VisualTree = factory;
        listBox.ItemTemplate = itemTemplate;
        stack.Children.Add(listBox);

        // 按钮区
        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var cancelBtn = new Button { Content = "取消", Width = 90, Height = 32, Margin = new Thickness(0, 0, 10, 0),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)),
            BorderThickness = new Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)),
            Cursor = System.Windows.Input.Cursors.Hand };
        var okBtn = new Button { Content = "确定", Width = 90, Height = 32,
            FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand };
        okBtn.Background = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        okBtn.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16));
        btnPanel.Children.Add(cancelBtn);
        btnPanel.Children.Add(okBtn);
        stack.Children.Add(btnPanel);

        dialog.Content = stack;

        var result = "0";
        bool confirmed = false;
        okBtn.Click += async (_, _) =>
        {
            // 保存期间禁用按钮：防止 await 未完成时用户重复点击确定/取消，
            // 导致重复下发或取消后 continuation 在已关闭窗口上设 DialogResult 抛异常
            okBtn.IsEnabled = false;
            cancelBtn.IsEnabled = false;

            if (listBox.SelectedItem is TaskListItemViewModel sel)
                // R3 原生身份：一条龙传 GUID taskId（无真实键/"从头开始"项 → "0"=从头开始）；
                // 配置组分支保持传位置序号不变（BGI 端有按位置重排兜底）。
                result = isOneClick
                    ? (string.IsNullOrEmpty(sel.TaskKey) ? "0" : sel.TaskKey)
                    : sel.Index.ToString();
            confirmed = true;

            // 收集启用状态变更并下发
            var changes = new Dictionary<string, bool>();
            for (var i = 1; i < listBox.Items.Count; i++)
            {
                if (listBox.Items[i] is TaskListItemViewModel item)
                {
                    var originalEnabled = true;
                    if (tasksWithStatus != null && i - 1 < tasksWithStatus.Count)
                    {
                        var statusInfo = tasksWithStatus[i - 1];
                        if (statusInfo is System.Text.Json.JsonElement je)
                        {
                            if (isOneClick)
                                originalEnabled = je.TryGetProperty("enabled", out var enEl) ? enEl.GetBoolean() : true;
                            else
                                originalEnabled = je.TryGetProperty("status", out var stEl) ? stEl.GetString() != "Disabled" : true;
                        }
                    }
                    if (item.IsEnabled != originalEnabled)
                    {
                        // 用真实任务键（TaskKey）下发，不用位置序号——删过/重排过任务后两者会错位；
                        // 一条龙无 GUID 键的条目不可寻址，跳过（BGI 端也不会接受数字索引）
                        if (isOneClick && string.IsNullOrEmpty(item.TaskKey)) continue;
                        changes[item.TaskKey] = item.IsEnabled;
                    }
                }
            }

            if (changes.Count > 0)
            {
                // 等所有保存完成再关弹窗：调用方在弹窗返回后立即发 start_group/start_oneclick，
                // fire-and-forget 会让 task.start 抢在 set_task_enabled 写盘前读旧状态（竞态）。
                // 本地 IPC 结果在 ExecuteLocalCommandAsync 内逐条打日志；远程由接收端 ack 回日志。
                var saveTasks = new List<Task>();
                foreach (var kv in changes)
                {
                    var param = new Dictionary<string, object>
                    {
                        { isOneClick ? "configName" : "groupName", configName },
                        { "enabled", kv.Value }
                    };
                    // R3：一条龙按 GUID taskId 寻址；配置组保持数字 taskIndex
                    if (isOneClick) param["taskId"] = kv.Key;
                    else param["taskIndex"] = int.Parse(kv.Key);
                    saveTasks.Add(sendTaskEnabledOverride != null
                        ? sendTaskEnabledOverride(param)
                        : ExecuteLocalCommandAsync("set_task_enabled", param, targetUids));
                }
                try
                {
                    await Task.WhenAll(saveTasks);
                    AddLog($"已更新 {changes.Count} 个任务的启用状态");
                }
                catch (Exception ex)
                {
                    AddLog($"保存任务启用状态异常: {ex.Message}");
                }
            }

            // 窗口可能已被用户用 X 关闭（await 期间），只在窗口仍在显示时设置 DialogResult
            if (dialog.IsLoaded)
                dialog.DialogResult = true;
        };
        cancelBtn.Click += (_, _) => { dialog.DialogResult = false; };
        dialog.ShowDialog();
        return confirmed ? result : null;
    }

    /// <summary>
    /// 无任务列表时的回退：数字输入框（保持旧行为）。
    /// </summary>
    private int? ShowStartFromDialogByIndex(string configName, string? fallbackReason = null)
    {
        var dialog = new Window
        {
            Title = "从此处开始执行",
            Width = 400, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            FontFamily = new System.Windows.Media.FontFamily("HarmonyOS Sans SC, Microsoft YaHei"),
            Background = new System.Windows.Media.LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0.5, 0),
                EndPoint = new System.Windows.Point(0.5, 1),
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x14, 0x15, 0x34), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x22, 0x1F, 0x4E), 0.6),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1B, 0x19, 0x43), 1)
                }
            }
        };
        MemberDialogTheme.Apply(dialog);
        var stack = new StackPanel { Margin = new Thickness(16) };
        stack.Children.Add(new TextBlock
        {
            Text = $"请选择从第几个任务开始执行（{configName}）:",
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xC9, 0x6D)),
            Margin = new Thickness(0, 0, 0, 12), TextWrapping = TextWrapping.Wrap
        });

        // 回退原因必须可见：历史上这条路径是完全静默的，用户只看到"变成填数字了"，无从判断是对方没上报、
        // 还是配置名不存在、还是执行端离线——这是"修好又坏、反复无从定位"的直接成因之一。
        if (!string.IsNullOrEmpty(fallbackReason))
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"⚠ {fallbackReason}",
                FontSize = 11,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD9, 0xA8, 0x4E)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
        }

        var numBox = new TextBox { Text = "0", Height = 36,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xCC, 0x26, 0x23, 0x4E)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xF2, 0xFA)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0xD4, 0xAF, 0x37)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 12) };
        stack.Children.Add(new TextBlock { Text = "0 = 从头开始，1 = 从第2个任务开始", FontSize = 11,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9C, 0x97, 0xC0)), Margin = new Thickness(0, 0, 0, 4) });
        stack.Children.Add(numBox);

        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var okBtn = new Button { Content = "确定", Width = 80, Height = 30, Margin = new Thickness(0, 0, 8, 0),
            FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand };
        okBtn.Background = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops =
            {
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xEF, 0xD6, 0x8A), 0),
                new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0xD4, 0xAF, 0x37), 1)
            }
        };
        okBtn.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x2F, 0x16));
        var cancelBtn = new Button { Content = "取消", Width = 80, Height = 30,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x2E, 0x6E, 0x6E, 0xB4)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC9, 0xC4, 0xE6)),
            BorderThickness = new Thickness(1),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x47, 0x9C, 0x97, 0xC0)),
            Cursor = System.Windows.Input.Cursors.Hand };
        btnPanel.Children.Add(okBtn);
        btnPanel.Children.Add(cancelBtn);
        stack.Children.Add(btnPanel);
        dialog.Content = stack;

        int result = 0;
        bool confirmed = false;
        okBtn.Click += (_, _) => { int.TryParse(numBox.Text, out result); confirmed = true; dialog.DialogResult = true; };
        cancelBtn.Click += (_, _) => dialog.DialogResult = false;
        dialog.ShowDialog();
        return confirmed ? result : null;
    }

    /// <summary>
    /// 创建 Apple 风 ListBox 行样式（无选中高亮边框、悬浮底色）。
    /// </summary>
    private static Style CreateListBoxItemStyle()
    {
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 1, 0, 1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 6, 8, 6)));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, System.Windows.Input.Cursors.Hand));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, System.Windows.Media.Brushes.Transparent));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.BackgroundProperty, System.Windows.Media.Brushes.Transparent));
        style.Setters.Add(new Setter(Control.ForegroundProperty, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1c, 0x1c, 0x1e))));

        var hoverTrigger = new Trigger { Property = ListBoxItem.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Control.BackgroundProperty, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xe8, 0xf1, 0xff))));
        style.Triggers.Add(hoverTrigger);

        var selTrigger = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selTrigger.Setters.Add(new Setter(Control.BackgroundProperty, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xd6, 0xe8, 0xff))));
        selTrigger.Setters.Add(new Setter(Control.ForegroundProperty, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1c, 0x1c, 0x1e))));
        selTrigger.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
        style.Triggers.Add(selTrigger);

        return style;
    }

    internal void AddLog(string message)
    {
        // R4.8 二轮（阻断4）：退出收敛期间/Dispatcher 已关闭时跳过 UI 更新，仅落文件（宿主 ShutdownAsync 日志回调不得与退出路径 Wait 互等）
        if (!_disposing && Application.Current?.Dispatcher is { HasShutdownStarted: false })
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                CommandLogs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
                if (CommandLogs.Count > 100)
                    CommandLogs.RemoveAt(CommandLogs.Count - 1);
                CommandLogsText = string.Join("\n", CommandLogs);
            });
        }

        // 同时写入文件：保存在助手程序目录 log/ 子目录，按日期 + Windows 会话 ID 分文件
        try
        {
            var logDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "log");
            System.IO.Directory.CreateDirectory(logDir);
            var logPath = System.IO.Path.Combine(logDir, $"assistant_runtime.{DateTime.Now:yyyy-MM-dd}.s{System.Diagnostics.Process.GetCurrentProcess().SessionId}.log");
            System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
        }
        catch
        {
            // 文件写入失败不应影响主流程
        }
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (name == nameof(ArtifactsPurchaseSummary))
        {
            OnPropertyChanged(nameof(ArtifactsPurchaseCounts));
            OnPropertyChanged(nameof(ArtifactsPurchaseHeaderToolTip));
            OnPropertyChanged(nameof(HasPurchaseFinalWait));
            OnPropertyChanged(nameof(PurchaseFinalWaitText));
            OnPropertyChanged(nameof(CanEndPurchaseFinalWait));
        }
    }

    /// <summary>查询只读任务状态；专供启动中心跨会话监控，不授予任何控制权限。</summary>
    public async Task<ControlStatus?> QueryReadOnlyTaskStatusAsync(StartupStep step, CancellationToken ct)
    {
        try
        {
            var targets = BgiProcessMonitor.SelectBgiProcesses(step.StatusSource, step.StatusTargetOrder, step.StatusTargetUser);
            if (targets.Length != 1)
            {
                foreach (var target in targets) target.Dispose();
                ct.ThrowIfCancellationRequested();
                if (IsExecutorMode)
                    AddLog("[IPC] 只读任务状态查询失败：目标会话没有唯一可查询的 BGI 实例");
                return null;
            }
            using var process = targets[0];
            return await QueryReadOnlyStatusByProcessAsync(process, ct);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            AddLog($"[IPC] 只读任务状态查询失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>本机记录：一台跨会话 BGI 执行端的只读任务快照（监控端桌宠面板数据源）。</summary>
    public sealed record LocalBgiExecutorStatus(
        int SessionId,
        string? UserName,
        bool TaskRunning,
        bool TaskPaused,
        string? CurrentTaskName,
        string? CurrentTaskGroupName,
        string? CurrentRouteDisplay,
        string? CurrentScriptRouteName,
        string? AutoHoeingProgress,
        string? ScriptTaskProgress,
        bool AutoHoeingRunning,
        bool WasCancelled,
        int RoomPlayerCount = 0,
        string? FriendshipProgress = null);

    /// <summary>
    /// 枚举本机全部 Windows 会话中的 BGI 实例，逐台查询其只读状态管道。
    /// 单机多会话部署下监控端感知执行端的本地通道：只读状态管道按 PID 命名、启动中心跨会话
    /// 监控同款机制（跨会话管道按 SID 隔离的问题对它不存在——它本来就直接按进程找管道）。
    /// 单实例不可达时跳过（不拖垮整轮）；全部不可达返回空表。
    /// </summary>
    public async Task<List<LocalBgiExecutorStatus>> QueryLocalExecutorsAsync(CancellationToken ct)
    {
        var result = new List<LocalBgiExecutorStatus>();
        var processes = BgiProcessMonitor.GetAllSessionBgiProcesses();
        var okCount = 0;
        try
        {
            foreach (var process in processes)
            {
                ct.ThrowIfCancellationRequested();
                ControlStatus? status = null;
                try
                {
                    status = await QueryReadOnlyStatusByProcessAsync(process, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // 该实例不可达（已退出/管道未就绪）：跳过，不拖垮其余实例
                }

                if (status == null) continue;
                okCount++;
                string? userName = null;
                try { userName = WindowsSessionIdentity.GetUserName(process.SessionId); }
                catch { /* 会话身份读取失败不影响状态展示 */ }
                result.Add(new LocalBgiExecutorStatus(
                    process.SessionId, userName, status.TaskRunning, status.TaskPaused,
                    status.CurrentTaskName, status.CurrentTaskGroupName,
                    status.CurrentRouteDisplay, status.CurrentScriptRouteName,
                    status.AutoHoeingProgress, status.ScriptTaskProgress, status.AutoHoeingRunning,
                    status.WasCancelled, status.RoomPlayerCount,
                    status.FriendshipProgress));
            }
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }

        // [执行端探测] 留痕（状态变化才记）：区分"没枚举到 BGI 进程"与"枚举到但管道查询失败"
        LastLocalExecutorFound = processes.Length;
        LastLocalExecutorOk = okCount;
        var probeKey = $"found={processes.Length} ok={okCount}";
        if (probeKey != _lastLocalExecutorProbeKey)
        {
            _lastLocalExecutorProbeKey = probeKey;
            AddLog($"[执行端探测] 本机 BGI 进程 {processes.Length} 台，状态查询成功 {okCount} 台");
        }
        return result;
    }

    /// <summary>[执行端探测] 上次轮询发现的本机 BGI 进程数（监控面板自诊断显示用）。</summary>
    public int LastLocalExecutorFound { get; private set; }

    /// <summary>[执行端探测] 上次轮询查询成功的实例数。</summary>
    public int LastLocalExecutorOk { get; private set; }

    /// <summary>[执行端探测] 上次留痕指纹（去重）。</summary>
    private string? _lastLocalExecutorProbeKey;

    /// <summary>按进程查询 BGI 只读状态管道（GET_STATUS 协议 + 实例身份校验，与启动中心同款）。</summary>
    private async Task<ControlStatus?> QueryReadOnlyStatusByProcessAsync(Process process, CancellationToken ct)
    {
        var expectedStartTicks = process.StartTime.ToUniversalTime().Ticks;
        var expectedSession = process.SessionId;
        var pipeName = $"BetterGI.v2.status-p{process.Id}";
        using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        WindowsSessionIdentity.VerifyPipeServer(pipe, process.Id);
        var request = System.Text.Encoding.UTF8.GetBytes("GET_STATUS\n");
        await pipe.WriteAsync(request, timeout.Token).ConfigureAwait(false);
        await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
        using var reader = new StreamReader(pipe, System.Text.Encoding.UTF8, false, 1024, true);
        var text = new System.Text.StringBuilder();
        var character = new char[1];
        while (true)
        {
            if (await reader.ReadAsync(character.AsMemory(), timeout.Token).ConfigureAwait(false) == 0)
                throw new EndOfStreamException("状态响应缺少结束标记");
            if (character[0] == '\n') break;
            if (text.Length >= 65536) throw new InvalidDataException("状态响应超过长度上限");
            text.Append(character[0]);
        }
        var json = text.ToString();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("processId").GetInt32() != process.Id
            || root.GetProperty("windowsSessionId").GetInt32() != expectedSession
            || root.GetProperty("processStartTicks").GetInt64() != expectedStartTicks
            || process.HasExited)
            throw new InvalidDataException("只读状态实例身份已变化，拒绝采信");
        if (root.GetProperty("running").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("任务状态缺少有效 running 字段");
        var parsed = ParseTaskStatusData(root);
        if (!IsStatusEpochForProcess(parsed, process.Id, expectedStartTicks))
            throw new InvalidDataException("只读任务状态 epoch 与已验证进程不一致，拒绝采信");
        return new ControlStatus
        {
            BgiStatus = parsed.BgiRunning ? "running" : "idle",
            TaskRunning = parsed.BgiRunning,
            TaskPaused = parsed.TaskPaused,
            TaskStatusAvailable = parsed.TaskStatusAvailable,
            TaskStatusBgiEpoch = parsed.TaskStatusBgiEpoch,
            TaskStatusObservedAtUtc = DateTimeOffset.UtcNow,
            CurrentExecution = ToCurrentExecution(parsed, parsed.TaskStatusAvailable),
            CurrentTaskName = parsed.CurrentTaskName,
            CurrentTaskGroupName = parsed.CurrentTaskGroupName,
            CurrentRouteDisplay = parsed.CurrentRouteDisplay,
            CurrentScriptRouteName = parsed.CurrentScriptRouteName,
            AutoHoeingRunning = parsed.AutoHoeingRunning,
            AutoHoeingProgress = parsed.AutoHoeingProgress,
            ScriptTaskProgress = parsed.ScriptTaskProgress,
            FriendshipProgress = parsed.FriendshipProgress,
            WasCancelled = parsed.WasCancelled,
            RoomPlayerCount = parsed.RoomPlayerCount
        };
    }
}

public class MemberViewModel : INotifyPropertyChanged
{
    public string PlayerUid { get; set; } = "";
    public string ClientInstanceId { get; set; } = "";
    public string MachineId { get; set; } = "";

    /// <summary>脱敏后的 UID（中间4位以 * 隐藏），用于 UI 显示。</summary>
    public string DisplayUid
    {
        get
        {
            if (string.IsNullOrEmpty(PlayerUid) || PlayerUid.Length < 9)
                return PlayerUid;
            return PlayerUid[..2] + "****" + PlayerUid[^3..];
        }
    }

    private string _bgiVersion = "";
    /// <summary>该成员本机 BGI 版本号（服务端 reportStatus 转发）。空串=未上报（UI 显示 "-"）。</summary>
    public string BgiVersion
    {
        get => _bgiVersion;
        set
        {
            if (_bgiVersion != value)
            {
                _bgiVersion = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BgiVersionDisplay));
            }
        }
    }

    /// <summary>版本徽章文本：未上报显示 "-"（空串会让徽章塌成一条缝）。</summary>
    public string BgiVersionDisplay => string.IsNullOrEmpty(BgiVersion) ? "-" : BgiVersion;

    /// <summary>未设置个性化头像时使用现有角色池。</summary>
    public string AvatarPath { get; set; } = "";
    private string _avatarRing = "#8FC1E8";
    public string AvatarRing { get => _avatarRing; set { if (_avatarRing != value) { _avatarRing = value; OnPropertyChanged(); } } }
    private System.Windows.Media.ImageSource? _avatarImage;
    public System.Windows.Media.ImageSource? AvatarImage => _avatarImage;
    internal BgiCoordinatorServer.Models.MemberAvatar? SelectedAvatar { get; private set; }
    private string? _defaultAvatarRing;
    internal string DefaultAvatarRing => _defaultAvatarRing ?? AvatarRing;
    private string? _avatarSourceKey;
    private DateTime _avatarRetryAfter;

    internal async void ApplyAvatar(BgiCoordinatorServer.Models.MemberAvatar? avatar, string server, bool bypassProxy)
    {
        _defaultAvatarRing ??= AvatarRing;
        var key = $"{server}|{bypassProxy}|{avatar?.Id}|{avatar?.Ring}";
        if (_avatarSourceKey == key && (_avatarRetryAfter == DateTime.MaxValue || DateTime.UtcNow < _avatarRetryAfter)) return;
        _avatarSourceKey = key;
        _avatarRetryAfter = DateTime.MaxValue;
        SelectedAvatar = avatar;
        try
        {
            // 先展示本地图，避免远程头像切换期间显示其他服务器的旧图。
            _avatarImage = new System.Windows.Media.Imaging.BitmapImage(new Uri(AvatarPath));
            AvatarRing = _defaultAvatarRing;
            if (BgiCoordinatorServer.Models.MemberAvatarCatalog.ValidRing(avatar?.Ring)) AvatarRing = avatar!.Ring;
            if (BgiCoordinatorServer.Models.MemberAvatarCatalog.Find(avatar?.Id) is { } choice)
                _avatarImage = MemberAvatarPictures.Character(choice.Id);
            OnPropertyChanged(nameof(AvatarImage));
            if (BgiCoordinatorServer.Models.MemberAvatarCatalog.IsCustom(avatar?.Id))
            {
                var image = await MemberAvatarPictures.LoadCustomAsync(server, avatar!.Id, bypassProxy);
                if (_avatarSourceKey != key) return;
                _avatarImage = image;
                OnPropertyChanged(nameof(AvatarImage));
            }
        }
        catch
        {
            if (_avatarSourceKey == key) _avatarRetryAfter = DateTime.UtcNow.AddSeconds(30);
        }
    }

    private string _playerName = "";
    public string PlayerName { get => _playerName; set { if (_playerName != value) { _playerName = value; OnPropertyChanged(); } } }

    private string _potStatus = "";
    public bool IsPotMember => _potStatus.Length != 0;
    public string PotStatus
    {
        get => _potStatus;
        set
        {
            if (_potStatus == value) return;
            _potStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsPotMember));
        }
    }

    private bool _isArtifactsPurchaseMember;
    public bool IsArtifactsPurchaseMember
    {
        get => _isArtifactsPurchaseMember;
        set
        {
            if (_isArtifactsPurchaseMember == value) return;
            _isArtifactsPurchaseMember = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OnlineBindingToolTip));
            OnPropertyChanged(nameof(TaskDisplayText));
        }
    }
    public string OnlineBindingToolTip => IsArtifactsPurchaseMember ? "绑定狗粮团购配置组（所有人可编辑）" : "绑定联机锄地配置组（所有人可编辑）";
    private string _artifactsPurchaseRole = "";
    public string ArtifactsPurchaseRole
    {
        get => _artifactsPurchaseRole;
        set
        {
            if (_artifactsPurchaseRole == value) return;
            _artifactsPurchaseRole = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ArtifactsPurchaseRoleText));
        }
    }
    public string ArtifactsPurchaseRoleText => ArtifactsPurchaseBinding.RoleText(ArtifactsPurchaseRole);
    private string _artifactsPurchaseStatus = "";
    public string ArtifactsPurchaseStatus
    {
        get => _artifactsPurchaseStatus;
        set { if (_artifactsPurchaseStatus == value) return; _artifactsPurchaseStatus = value; OnPropertyChanged(); }
    }

    private bool _online;
    public bool Online
    {
        get => _online;
        set
        {
            if (_online == value) return;
            _online = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanRemoteEdit));
            OnPropertyChanged(nameof(HoeingStartMessage));
            OnPropertyChanged(nameof(IsPostHoeingTaskRunning));
            OnPropertyChanged(nameof(IsPostHoeingTaskOffline));
            OnPropertyChanged(nameof(IsPostHoeingWaitReleased));
        }
    }

    /// <summary>成员 UID 是否与当前助手相同；不等于与助手处于同一 Windows 用户/会话。</summary>
    private bool _isSelf;
    public bool IsSelf
    {
        get => _isSelf;
        set
        {
            if (_isSelf == value) return;
            _isSelf = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanRemoteEdit));
            OnPropertyChanged(nameof(CanUpdateLocalBgi));
        }
    }

    private bool _isObserverMode;
    public bool IsObserverMode { get => _isObserverMode; set { if (_isObserverMode != value) { _isObserverMode = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanRemoteEdit)); } } }

    private string _sourceRoomProfileId = "";
    /// <summary>成员卡片所属房间档案 ID（多房间只读/汇总视图使用）。</summary>
    public string SourceRoomProfileId { get => _sourceRoomProfileId; set { if (_sourceRoomProfileId != value) { _sourceRoomProfileId = value; OnPropertyChanged(); } } }

    private string _roomLabel = "";
    /// <summary>成员卡片所属房间名（在「所有房间」视图下展示在设置齿轮右侧）。</summary>
    public string RoomLabel
    {
        get => _roomLabel;
        set
        {
            if (_roomLabel == value) return;
            _roomLabel = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RoomLabelToolTip));
        }
    }

    private bool _isActiveRoomMember = true;
    /// <summary>是否属于当前登录房间。</summary>
    public bool IsActiveRoomMember
    {
        get => _isActiveRoomMember;
        set
        {
            if (_isActiveRoomMember == value) return;
            _isActiveRoomMember = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanOperateCard));
            OnPropertyChanged(nameof(CanRemoteEdit));
            OnPropertyChanged(nameof(CanUpdateLocalBgi));
            OnPropertyChanged(nameof(RoomLabelToolTip));
        }
    }

    private bool _isReadOnlyView;
    /// <summary>是否来自非登录房间的旁观通道（视觉区分与非登录房归属标识；单卡片支持独立远控，不参与登录房批量勾选）。</summary>
    public bool IsReadOnlyView
    {
        get => _isReadOnlyView;
        set
        {
            if (_isReadOnlyView == value) return;
            _isReadOnlyView = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanOperateCard));
            OnPropertyChanged(nameof(CanRemoteEdit));
            OnPropertyChanged(nameof(CanUpdateLocalBgi));
            OnPropertyChanged(nameof(RoomLabelToolTip));
        }
    }

    private bool _showRoomLabel;
    /// <summary>是否在成员卡片名称行齿轮右侧显示房间标签（「所有房间」视图下全部成员卡片显示）。</summary>
    public bool ShowRoomLabel { get => _showRoomLabel; set { if (_showRoomLabel != value) { _showRoomLabel = value; OnPropertyChanged(); } } }

    /// <summary>单卡片远控操作是否允许发起（登录房与非登录房卡片均允许单卡操作；批量勾选另以 IsActiveRoomMember 控制）。</summary>
    public bool CanOperateCard => !string.IsNullOrEmpty(PlayerUid);

    /// <summary>仅当前登录房间的自机卡片允许点版本号打开本机 BGI 更新。</summary>
    public bool CanUpdateLocalBgi => IsSelf && IsActiveRoomMember;

    public string RoomLabelToolTip => string.IsNullOrWhiteSpace(RoomLabel)
        ? ""
        : IsActiveRoomMember
            ? $"所属房间：{RoomLabel}（当前登录房间）"
            : $"所属房间：{RoomLabel}（其他房间，支持单卡片远控）";

    /// <summary>登录房：监控端可编辑同 UID 执行端并探测本地离线成员，执行端禁编自己；其他房间：成员在线即支持远程配置编辑。</summary>
    public bool CanRemoteEdit => !string.IsNullOrEmpty(PlayerUid)
        && (IsActiveRoomMember ? (IsObserverMode || (!IsSelf && Online)) : Online);

    private string _bgiStatus = "unknown";
    public string BgiStatus { get => _bgiStatus; set { if (_bgiStatus != value) { _bgiStatus = value; OnPropertyChanged(); } } }

    private bool _autoHoeingRunning;
    public bool AutoHoeingRunning { get => _autoHoeingRunning; set { if (_autoHoeingRunning != value) { _autoHoeingRunning = value; OnPropertyChanged(); } } }

    private string? _autoHoeingProgress;
    public string? AutoHoeingProgress { get => _autoHoeingProgress; set { if (_autoHoeingProgress != value) { _autoHoeingProgress = value; OnPropertyChanged(); OnPropertyChanged(nameof(ProgressLineText)); } } }

    private string? _scriptTaskProgress;
    /// <summary>执行端 BGI 内部状态通道上报的 JS 脚本任务进度；不依赖日志。</summary>
    public string? ScriptTaskProgress { get => _scriptTaskProgress; set { if (_scriptTaskProgress != value) { _scriptTaskProgress = value; OnPropertyChanged(); OnPropertyChanged(nameof(ProgressLineText)); } } }

    /// <summary>成员状态墙统一进度行：脚本任务进度优先，否则显示原生锄地进度。</summary>
    public string? ProgressLineText => ScriptTaskProgress ?? AutoHoeingProgress;

    private string? _friendshipProgress;
    /// <summary>好感任务进度文本（服务端转发的执行端 ControlStatus.FriendshipProgress；旧链路无此字段为 null）。</summary>
    public string? FriendshipProgress { get => _friendshipProgress; set { if (_friendshipProgress != value) { _friendshipProgress = value; OnPropertyChanged(); } } }

    private bool _taskRunning;
    public bool TaskRunning { get => _taskRunning; set { if (_taskRunning != value) { _taskRunning = value; OnPropertyChanged(); OnPropertyChanged(nameof(TaskDisplayText)); } } }

    private bool? _taskStatusAvailable;
    public bool? TaskStatusAvailable { get => _taskStatusAvailable; set { if (_taskStatusAvailable != value) { _taskStatusAvailable = value; OnPropertyChanged(); OnPropertyChanged(nameof(TaskDisplayText)); } } }

    private bool _taskPaused;
    public bool TaskPaused { get => _taskPaused; set { if (_taskPaused != value) { _taskPaused = value; OnPropertyChanged(); } } }

    private string? _currentTaskName;
    public string? CurrentTaskName { get => _currentTaskName; set { if (_currentTaskName != value) { _currentTaskName = value; OnPropertyChanged(); OnPropertyChanged(nameof(TaskDisplayText)); } } }
    private string? _currentTaskGroupName;
    public string? CurrentTaskGroupName { get => _currentTaskGroupName; set { if (_currentTaskGroupName != value) { _currentTaskGroupName = value; OnPropertyChanged(); OnPropertyChanged(nameof(TaskDisplayText)); } } }
    private string? _currentRouteDisplay;
    public string? CurrentRouteDisplay { get => _currentRouteDisplay; set { if (_currentRouteDisplay != value) { _currentRouteDisplay = value; OnPropertyChanged(); OnPropertyChanged(nameof(TaskDisplayText)); OnPropertyChanged(nameof(RouteLineText)); } } }
    private string? _currentScriptRouteName;
    /// <summary>配置组内脚本任务（JS/地图追踪）当前执行的具体线路名；非脚本任务为 null。</summary>
    public string? CurrentScriptRouteName { get => _currentScriptRouteName; set { if (_currentScriptRouteName != value) { _currentScriptRouteName = value; OnPropertyChanged(); OnPropertyChanged(nameof(TaskDisplayText)); OnPropertyChanged(nameof(RouteLineText)); } } }

    /// <summary>成员状态墙「路线」行文本：脚本任务的具体线路名优先（JS 任务的任务名是脚本名，线路要单独一层），
    /// 否则显示联机锄地线路进度；都为空显示 -。</summary>
    public string RouteLineText => !string.IsNullOrEmpty(CurrentScriptRouteName)
        ? CurrentScriptRouteName!
        : !string.IsNullOrEmpty(CurrentRouteDisplay) ? CurrentRouteDisplay! : "-";

    /// <summary>任务执行中时显示的完整文本：groupName · taskName · 线路（空段跳过）；
    /// 联机锄地时当前线路非空则优先显示线路（锄地任务名冗余），脚本任务（JS/地图追踪）
    /// 因为任务名只是脚本名、线路才是关键信息，三者全上。</summary>
    public string? TaskDisplayText
    {
        get
        {
            if (!TaskRunning) return null;
            if (IsArtifactsPurchaseMember)
            {
                if (TaskStatusAvailable == false) return "线路待确认";
                if (!string.IsNullOrWhiteSpace(CurrentRouteDisplay)) return CurrentRouteDisplay;
                return string.IsNullOrWhiteSpace(CurrentScriptRouteName) ? "暂无线路" : CurrentScriptRouteName;
            }

            var parts = new List<string>();
            if (!string.IsNullOrEmpty(CurrentTaskGroupName)) parts.Add(CurrentTaskGroupName);
            if (!string.IsNullOrEmpty(CurrentScriptRouteName))
            {
                if (!string.IsNullOrEmpty(CurrentTaskName)) parts.Add(CurrentTaskName);
                parts.Add(CurrentScriptRouteName);
            }
            else
            {
                if (!string.IsNullOrEmpty(CurrentTaskName) && string.IsNullOrEmpty(CurrentRouteDisplay)) parts.Add(CurrentTaskName);
                if (!string.IsNullOrEmpty(CurrentRouteDisplay)) parts.Add(CurrentRouteDisplay);
            }
            var description = parts.Count > 0 ? string.Join(" · ", parts) : CurrentTaskName ?? "任务执行中";
            return TaskStatusAvailable == false ? $"{description}（待确认）" : description;
        }
    }
    private List<string> _configGroups = [];
    public List<string> ConfigGroups
    {
        get => _configGroups;
        set
        {
            // SignalR 反序列化每次都是新 List 引用：内容相同则不更新、不通知（避免标签区无谓重建闪烁）
            if (!ReferenceEquals(_configGroups, value) && !_configGroups.SequenceEqual(value))
            {
                _configGroups = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ConfigGroupsDisplay));
            }
        }
    }

    private List<string> _oneClickConfigs = [];
    public List<string> OneClickConfigs
    {
        get => _oneClickConfigs;
        set
        {
            if (!ReferenceEquals(_oneClickConfigs, value) && !_oneClickConfigs.SequenceEqual(value))
            {
                _oneClickConfigs = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(OneClickConfigsDisplay));
            }
        }
    }
    public Dictionary<string, List<object>> ConfigGroupTasksWithStatus { get; set; } = [];
    public Dictionary<string, List<object>> OneClickTasksWithStatus { get; set; } = [];
    public List<object> Hotkeys { get; set; } = [];
    private bool _isSelected = true;
    public bool IsSelected { get => _isSelected; set { _isSelected = value; OnPropertyChanged(); } }

    private bool _onlineReady;
    public bool OnlineReady { get => _onlineReady; set { if (_onlineReady != value) { _onlineReady = value; OnPropertyChanged(); } } }

    /// <summary>该成员上报的预期开锄人数（服务端广播透传；监控端 chip 分母取在线成员最小值，与服务端触发阈值同口径）。</summary>
    public int ExpectedHoeingPlayers { get; set; } = 4;

    private string _onlineMode = "none";
    public string OnlineMode { get => _onlineMode; set { if (_onlineMode != value) { _onlineMode = value; OnPropertyChanged(); } } }

    private string _scheduledOnlineTime = "";
    public string ScheduledOnlineTime { get => _scheduledOnlineTime; set { if (_scheduledOnlineTime != value) { _scheduledOnlineTime = value; OnPropertyChanged(); } } }

    private List<string> _onlineHoeingGroupNames = [];
    public List<string> OnlineHoeingGroupNames { get => _onlineHoeingGroupNames; set { if (!ReferenceEquals(_onlineHoeingGroupNames, value)) { _onlineHoeingGroupNames = value; OnPropertyChanged(); } } }

    private List<string> _onlineHoeingGroupTypes = [];
    /// <summary>联机锄地绑定类型列表；旧服务端/旧客户端缺失时按配置组兼容。</summary>
    public List<string> OnlineHoeingGroupTypes { get => _onlineHoeingGroupTypes; set { if (!ReferenceEquals(_onlineHoeingGroupTypes, value)) { _onlineHoeingGroupTypes = value; OnPropertyChanged(); } } }

    private Dictionary<string, string> _quickCommands = new();
    public Dictionary<string, string> QuickCommands { get => _quickCommands; set { if (!ReferenceEquals(_quickCommands, value)) { _quickCommands = value; OnPropertyChanged(); } } }

    private List<object> _onlineHistory = [];
    public List<object> OnlineHistory { get => _onlineHistory; set { if (!ReferenceEquals(_onlineHistory, value)) { _onlineHistory = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasOnlineToday)); } } }

    /// <summary>今天是否有上线消费记录（用于"已联机"状态显示：上线过且已消费）。</summary>
    public bool HasOnlineToday
    {
        get
        {
            if (_onlineHistory == null || _onlineHistory.Count == 0) return false;
            var today = DateTime.Now.ToString("yyyy-MM-dd");
            foreach (var h in _onlineHistory)
            {
                if (h is System.Text.Json.JsonElement je
                    && je.TryGetProperty("date", out var d)
                    && d.ValueKind == System.Text.Json.JsonValueKind.String
                    && d.GetString() == today)
                {
                    return true;
                }
            }
            return false;
        }
    }

    public string ConfigGroupsDisplay => ConfigGroups.Count > 0 ? string.Join(", ", ConfigGroups) : "无";
    public string OneClickConfigsDisplay => OneClickConfigs.Count > 0 ? string.Join(", ", OneClickConfigs) : "无";

    private string _remoteStartResult = "";
    /// <summary>[远端任务回执] 本机作为发起方时，该成员卡片上显示的最近一次远端启动结果文本
    /// （"等待回执…" / "启动成功：…" / "启动失败：…" / "已发送（无回执）"）；空串 = 无进行中/已结束的下发，UI 隐藏。</summary>
    private string? _hoeingBatchId;
    private string? _hoeingStartPhase;
    private string? _hoeingStartMessage;
    public string? HoeingBatchId { get => _hoeingBatchId; set { if (_hoeingBatchId != value) { _hoeingBatchId = value; OnPropertyChanged(); } } }
    public const string PostHoeingRunningMessage = "联机锄地已完成，后续任务执行中";
    public const string PostHoeingCompletedMessage = "联机锄地和后续任务全部完成。";
    public const string PostHoeingOfflineMessage = "成员已离线，任务结束状态未确认";
    public const string PostHoeingReleasedRunningMessage = "后续任务执行中，不影响下次联机锄地。";
    public const string PostHoeingOfflineReleasedMessage = "成员已离线，后续任务状态未确认，不影响下次联机锄地。";
    public const string PostHoeingHelp = "全员后续任务结束或停止后可再次联机锄地，个人任务不受影响。";

    private bool? _hoeingCompletionWaitReleased;
    public bool? HoeingCompletionWaitReleased
    {
        get => _hoeingCompletionWaitReleased;
        set
        {
            if (_hoeingCompletionWaitReleased == value) return;
            _hoeingCompletionWaitReleased = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HoeingStartMessage));
            OnPropertyChanged(nameof(IsPostHoeingTaskRunning));
            OnPropertyChanged(nameof(IsPostHoeingWaitReleased));
        }
    }

    public string? HoeingStartPhase
    {
        get => _hoeingStartPhase;
        set
        {
            if (_hoeingStartPhase == value) return;
            _hoeingStartPhase = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HoeingStartMessage));
            OnPropertyChanged(nameof(IsPostHoeingTaskRunning));
            OnPropertyChanged(nameof(IsPostHoeingTaskOffline));
            OnPropertyChanged(nameof(IsPostHoeingWaitReleased));
        }
    }
    public string? HoeingStartMessage
    {
        // 兼容尚未更新的远端助手，仅转换展示文字，不改变上报状态或执行结果。
        get => ConfirmedHoeingCompletionMessage is { } completed ? completed : IsPostHoeingTaskOffline
            ? IsPostHoeingWaitReleased ? PostHoeingOfflineReleasedMessage : PostHoeingOfflineMessage
            : IsPostHoeingWaitReleased && IsPostHoeingRunningReport ? PostHoeingReleasedRunningMessage
            : _hoeingStartMessage switch
        {
            "正在跟踪同一个绑定完成动作" => PostHoeingRunningMessage,
            "联机锄地已完整完成" => PostHoeingCompletedMessage,
            _ => HoeingLogText.Message(_hoeingStartMessage),
        };
        set
        {
            if (_hoeingStartMessage == value) return;
            _hoeingStartMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsPostHoeingTaskRunning));
            OnPropertyChanged(nameof(IsPostHoeingTaskOffline));
            OnPropertyChanged(nameof(IsPostHoeingWaitReleased));
        }
    }
    private string? _confirmedHoeingBatchId;
    private string? _confirmedHoeingCompletionMessage;
    private static bool IsConfirmedHoeingCompletion(string? phase, string? message) => phase == "completed"
        && message is PostHoeingCompletedMessage or "联机锄地已完整完成";
    private string? ConfirmedHoeingCompletionMessage => IsConfirmedHoeingCompletion(_hoeingStartPhase, _hoeingStartMessage)
        ? PostHoeingCompletedMessage
        : !Online && !string.IsNullOrWhiteSpace(_hoeingBatchId) && _hoeingBatchId == _confirmedHoeingBatchId
            ? _confirmedHoeingCompletionMessage : null;

    // Merge one coherent display snapshot. Shutdown/cleanup reports cannot undo an already confirmed result.
    internal void ApplyHoeingStatus(string? batchId, string? phase, string? message, bool? waitReleased)
    {
        var priorConfirmed = _confirmedHoeingCompletionMessage;
        if (string.IsNullOrWhiteSpace(batchId) || batchId != _confirmedHoeingBatchId
            || phase == "reset" || message == "联机状态已重置，可重新开始")
        {
            _confirmedHoeingBatchId = null;
            _confirmedHoeingCompletionMessage = null;
        }
        if (!string.IsNullOrWhiteSpace(batchId) && IsConfirmedHoeingCompletion(phase, message))
        {
            _confirmedHoeingBatchId = batchId;
            _confirmedHoeingCompletionMessage = PostHoeingCompletedMessage;
        }
        if (_hoeingBatchId == batchId && _hoeingStartPhase == phase && _hoeingStartMessage == message
            && _hoeingCompletionWaitReleased == waitReleased && priorConfirmed == _confirmedHoeingCompletionMessage) return;
        _hoeingBatchId = batchId;
        _hoeingStartPhase = phase;
        _hoeingStartMessage = message;
        _hoeingCompletionWaitReleased = waitReleased;
        OnPropertyChanged(nameof(HoeingBatchId));
        OnPropertyChanged(nameof(HoeingStartPhase));
        OnPropertyChanged(nameof(HoeingStartMessage));
        OnPropertyChanged(nameof(HoeingCompletionWaitReleased));
        OnPropertyChanged(nameof(IsPostHoeingTaskRunning));
        OnPropertyChanged(nameof(IsPostHoeingTaskOffline));
        OnPropertyChanged(nameof(IsPostHoeingWaitReleased));
    }

    // Offline is a connection fact. Keep the raw report for reconnects, but never present it as live work.
    private bool IsPostHoeingRunningReport => ConfirmedHoeingCompletionMessage is null && HoeingStartPhase == "completionPending"
        && _hoeingStartMessage is "正在跟踪同一个绑定完成动作" or PostHoeingRunningMessage;
    public bool IsPostHoeingWaitReleased => (HoeingCompletionWaitReleased == true
        || HoeingCompletionWaitReleased is null && HoeingStartPhase == "offlineCompletion")
        && (IsPostHoeingRunningReport || HoeingStartPhase == "offlineCompletion");
    public bool IsPostHoeingTaskOffline => !Online && ConfirmedHoeingCompletionMessage is null
        && (!string.IsNullOrWhiteSpace(_hoeingStartPhase) || !string.IsNullOrWhiteSpace(_hoeingStartMessage));
    public bool IsPostHoeingTaskRunning => Online && IsPostHoeingRunningReport && !IsPostHoeingWaitReleased;
    private CoordinatedCompletionAction? _hoeingCompletionAction;
    public CoordinatedCompletionAction? HoeingCompletionAction
    {
        get => _hoeingCompletionAction;
        set { if (_hoeingCompletionAction != value) { _hoeingCompletionAction = value; OnPropertyChanged(); } }
    }


    public string RemoteStartResult { get => _remoteStartResult; set { if (_remoteStartResult != value) { _remoteStartResult = value; OnPropertyChanged(); } } }

    private string _remoteStartResultState = "";
    /// <summary>[远端任务回执] 结果状态（pending / success / failed / noreceipt / ""），供 XAML 触发器配色。</summary>
    public string RemoteStartResultState { get => _remoteStartResultState; set { if (_remoteStartResultState != value) { _remoteStartResultState = value; OnPropertyChanged(); } } }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>强制触发全部可绑定属性通知（供刷新页面时即使数据未变也重建对应 UI 绑定）。</summary>
    public void NotifyAllPropertiesChanged()
    {
        OnPropertyChanged(nameof(PlayerName));
        OnPropertyChanged(nameof(DisplayUid));
        OnPropertyChanged(nameof(BgiVersion));
        OnPropertyChanged(nameof(BgiVersionDisplay));
        OnPropertyChanged(nameof(Online));
        OnPropertyChanged(nameof(HoeingStartPhase));
        OnPropertyChanged(nameof(HoeingStartMessage));
        OnPropertyChanged(nameof(IsPostHoeingTaskRunning));
        OnPropertyChanged(nameof(IsPostHoeingTaskOffline));
        OnPropertyChanged(nameof(HoeingCompletionWaitReleased));
        OnPropertyChanged(nameof(IsPostHoeingWaitReleased));
        OnPropertyChanged(nameof(BgiStatus));
        OnPropertyChanged(nameof(TaskRunning));
        OnPropertyChanged(nameof(TaskStatusAvailable));
        OnPropertyChanged(nameof(TaskPaused));
        OnPropertyChanged(nameof(CurrentTaskName));
        OnPropertyChanged(nameof(ScriptTaskProgress));
        OnPropertyChanged(nameof(ProgressLineText));
        OnPropertyChanged(nameof(ConfigGroups));
        OnPropertyChanged(nameof(OneClickConfigs));
        OnPropertyChanged(nameof(ConfigGroupsDisplay));
        OnPropertyChanged(nameof(OneClickConfigsDisplay));
        OnPropertyChanged(nameof(OnlineReady));
        OnPropertyChanged(nameof(OnlineMode));
        OnPropertyChanged(nameof(ScheduledOnlineTime));
        OnPropertyChanged(nameof(OnlineHoeingGroupNames));
        OnPropertyChanged(nameof(OnlineHoeingGroupTypes));
        OnPropertyChanged(nameof(CanRemoteEdit));
        OnPropertyChanged(nameof(RoomLabel));
        OnPropertyChanged(nameof(RoomLabelToolTip));
        OnPropertyChanged(nameof(IsActiveRoomMember));
        OnPropertyChanged(nameof(IsReadOnlyView));
        OnPropertyChanged(nameof(CanOperateCard));
        OnPropertyChanged(nameof(CanUpdateLocalBgi));
        OnPropertyChanged(nameof(ShowRoomLabel));
    }
}

public class RelayCommand : System.Windows.Input.ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => System.Windows.Input.CommandManager.RequerySuggested += value;
        remove => System.Windows.Input.CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
}
public class TaskListItemViewModel
{
    public int Index { get; set; }

    /// <summary>
    /// 真实任务键：配置组 = 位置序号（字符串化），一条龙 = R3 原生 GUID 任务 ID（taskId）。
    /// 取自任务清单返回条目（一条龙取 taskId 字段，配置组取 index 字段）；缺失时一条龙为空串（不可寻址，跳过）。
    /// set_task_enabled 下发必须用它而不是位置序号——删除/重排后位置序号会错位或静默落空。
    /// </summary>
    public string TaskKey { get; set; } = "";

    public string Text { get; set; } = "";
    public string SubText { get; set; } = "";
    public bool IsTask { get; set; }
    public bool IsEnabled { get; set; } = true;

    public override string ToString() => Text;
}
