using System.Collections.ObjectModel;
using System.IO;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Globalization;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Threading;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

/// <summary>
/// 槲寄生 · 调度器主 ViewModel（当前落地「启动中心」与任务中心的 BGI 任务状态判断，其余子页为规划中占位）。
/// 手写 INPC（继承 ViewModelBase），构造注入 MainViewModel 引用（同 DodocoViewModel 模式）。
///
/// 启动中心定位：进入任务中心前的环境准备编排（树形分支流程：条件节点分出「是/否」两条子链，
/// 子链可嵌套条件；动作节点不含具体 BGI 任务——任务序列由「进入任务中心执行」节点交接）。
///
/// 双端差异（见《槲寄生调度器总计划》§1）：
/// - 监控端只显示「启动中心」Tab（任务中心/执行策略/三方接入整排隐藏，由 XAML 绑 IsExecutorMode 控制）；
/// - 启动中心两端都有，编排的是「本机」启动动作；监控端的 BGI 类节点由执行入口返回失败并记日志；
/// - 未连接时配置存本机 %APPDATA%/NexusBGI/startup-flow.json；连接指定执行端后复用其 UI，按修订双向同步流程、方案与开机设置。
/// </summary>
public sealed partial class MistletoeViewModel : ViewModelBase
{
    private readonly MainViewModel _mainVm;
    private readonly RemoteCenterTarget? _remoteTarget;
    private string? _remoteRevision;
    private string? _remoteSchemesRevision;
    private string? _remoteAutoLaunchRevision;
    private Task _remoteSaveTail = Task.CompletedTask;
    private Task _remoteSchemeSaveTail = Task.CompletedTask;
    private Task _remoteAutoLaunchSaveTail = Task.CompletedTask;
    private bool _remoteSaveFailed;
    private bool _remoteSchemeSaveFailed;
    private bool _remoteAutoLaunchSaveFailed;
    private bool _remoteAbandoned;
    private bool _remoteStartupStale;
    private bool _remoteStartupPending;
    public ObservableCollection<RemoteTriggerRowViewModel> RemoteTimerRows { get; } = [];
    public ObservableCollection<RemoteTriggerRowViewModel> RemoteWatchdogRows { get; } = [];
    public ObservableCollection<RemoteTriggerRowViewModel> RemoteLogRows { get; } = [];
    public System.Collections.IEnumerable DisplayedTimers => IsRemoteMode ? RemoteTimerRows : ArmedTimers;
    public System.Collections.IEnumerable DisplayedWatchdogs => IsRemoteMode ? RemoteWatchdogRows : ArmedWatchdogs;
    public System.Collections.IEnumerable DisplayedLogTriggers => IsRemoteMode ? RemoteLogRows : ArmedLogTriggers;
    public ObservableCollection<RemotePromptInfo> RemotePrompts { get; } = [];
    public bool HasRemotePrompts => IsRemoteMode && RemotePrompts.Count > 0;
    private RemotePromptInfo? _selectedRemotePrompt;
    public RemotePromptInfo? SelectedRemotePrompt
    { get => _selectedRemotePrompt; set => SetProperty(ref _selectedRemotePrompt, value); }
    public RelayCommand AnswerRemoteYesCommand => new(async _ => await AnswerRemotePromptAsync(true));
    public RelayCommand AnswerRemoteNoCommand => new(async _ => await AnswerRemotePromptAsync(false));
    private bool _remoteAutoLaunchOnBoot;
    private int _remoteAutoLaunchOnBootModeIndex;
    public bool IsRemoteMode => _remoteTarget is not null;
    public bool IsLocalObserverView => _mainVm.IsObserverMode && !IsRemoteMode;
    public RemoteCenterTarget? RemoteTarget => _remoteTarget;
    private readonly StartupFlowStore _store;
    private readonly StartupFlowSchemeStore _schemeStore;
    private readonly StartupFlowRunner _runner;
    /// <summary>本机 BGI 日志实时流（日志触发器用；由宿主注入，与嘟嘟可共享同一 tail 服务）。可为 null。</summary>
    private readonly BgiLogTailService? _logTail;
    private StartupFlowConfig _config;
    private CancellationTokenSource? _runCts;
    /// <summary>字段编辑的防抖保存（避免每敲一个字符写一次盘）。</summary>
    private readonly DispatcherTimer _saveDebounce;

    public MistletoeViewModel(MainViewModel mainVm, BgiLogTailService? logTail = null,
        RemoteCenterTarget? remoteTarget = null, RemoteStartupSnapshot? remoteSnapshot = null)
    {
        _mainVm = mainVm;
        _remoteTarget = remoteTarget;
        RoomSwitchChoicesProvider = new(() => _mainVm.ReadFlowRoomChoicesAsync(_remoteTarget));
        if (remoteTarget is null) _ = RoomSwitchChoicesProvider.RefreshAsync();
        _remoteSupportsStartupBgiLaunchModes = remoteSnapshot?.StartupBgiLaunchModesV1 == true;
        if (remoteTarget is null) mainVm.StopAllAutomationRequested += StopAllAutomation;
        if (remoteTarget is not null)
        {
            try { _remoteStartupPending = _mainVm.PendingCenterOperation(remoteTarget)?.Operation == "startup.run"; }
            catch { _remoteStartupStale = true; }
        }
        RemotePrompts.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRemotePrompts));
        _remoteRevision = remoteSnapshot?.Revision;
        _remoteSchemesRevision = remoteSnapshot?.SchemesRevision;
        _remoteAutoLaunchRevision = remoteSnapshot?.AutoLaunchRevision;
        _remoteHideBgi = remoteSnapshot?.HideBgi;
        _remoteQuickStart = remoteSnapshot?.QuickStart;
        _remoteQuickStartPending = remoteSnapshot?.HasPendingQuickStart == true;
        _remoteAutoLaunchOnBoot = remoteSnapshot?.AutoLaunchOnBoot ?? false;
        _remoteAutoLaunchOnBootModeIndex = remoteSnapshot?.AutoLaunchOnBootModeIndex ?? 0;
        _logTail = logTail;
        _store = new StartupFlowStore();
        _schemeStore = new StartupFlowSchemeStore();
        _config = remoteSnapshot?.Config ?? _store.Load();
        InitializeRegisters(remoteSnapshot?.Registers);
        _runner = new StartupFlowRunner(mainVm.ExecuteLocalBgiCommandAsync, EnterTaskCenterAsync, step => ArmTimer(step, null), ConfirmHandlerAsync, mainVm.AddLog,
            () => mainVm.LatestLocalStatus, step => ArmWatchdog(step, null), (step, ct) => mainVm.QueryReadOnlyTaskStatusAsync(step, ct),
            armLogTrigger: step => ArmLogTrigger(step, null),
            sourceAuthorityProvider: RefreshStartupSourceAsync,
            armTimerWithSource: (step, source) => ArmTimer(step, source),
            armWatchdogWithSource: (step, source) => ArmWatchdog(step, source),
            armLogWithSource: (step, source) => ArmLogTrigger(step, source),
            registerBank: _localRegisterService,
            jumpRoot: () => _config.Steps,
            isTriggerArmed: IsTriggerArmed,
            switchRoom: IsRemoteMode ? null : mainVm.ExecuteFlowRoomActionAsync,
            roomIdentityCurrent: IsRemoteMode ? null : mainVm.IsAssistantRoomIdentityCurrent,
            roomSourceAuthorityProvider: (source, required, ct) => _mainVm.TaskCenterHost.RefreshStartupStopAuthorityAsync(
                source, required, ct, allowBgiStartOrRebind: false),
            bgiCatalogProvider: IsRemoteMode ? null : ct => mainVm.LoadStartupBgiCatalogAsync(false, ct));
        _runner.NodeStateSink = OnNodeStateReported;
        RootChain = new StepChainViewModel(_config.Steps, this, parentCondition: null, branchName: "主流程");
        Renumber();
        foreach (var s in remoteSnapshot?.Schemes ?? _schemeStore.Load()) Schemes.Add(new SchemeItemViewModel(s));
        // R5.5／§2④a-1：统一触发器台账是**已挂载集合的投影**——集合变更（含 Replace/Reset/Move）由同步器按
        // `NotifyCollectionChangedAction` 正确处理；**实际撤销仍走各列表的「取消」按钮**（或 RevokeAllArmedTriggers），
        // 集合移除后台账条目随之消失；**范围如实**：此举只能保证「外部无法借集合/同步器只清投影」，不构成
        // 「撤销/通知/异步始终一致」的全称保证——取消入口以「先取消 CTS → 再移除 → finally 重建投影」收敛通知异常。台账**进程级**。
        _timerLedgerSync = new ArmedTriggerLedgerSync(TriggerLedger, "timer", TriggerOwnerKinds.StartupChain,
            TriggerScope.ProcessEphemeral, RevokeEntryText, item => item is ArmedTimerViewModel t
                ? new ArmedTriggerDescriptor(OwnerRefOf(t.Step), IntentOfArmed("timer", t.Step), "") : null);
        _watchdogLedgerSync = new ArmedTriggerLedgerSync(TriggerLedger, "watchdog", TriggerOwnerKinds.StartupChain,
            TriggerScope.ProcessEphemeral, RevokeEntryText, item => item is ArmedWatchdogViewModel d
                ? new ArmedTriggerDescriptor(OwnerRefOf(d.Step), IntentOfArmed("watchdog", d.Step), "") : null);
        _logLedgerSync = new ArmedTriggerLedgerSync(TriggerLedger, "log", TriggerOwnerKinds.StartupChain,
            TriggerScope.ProcessEphemeral, RevokeEntryText, item => item is ArmedLogTriggerViewModel g
                ? new ArmedTriggerDescriptor(OwnerRefOf(g.Step), IntentOfArmed("log", g.Step), "") : null);

        ArmedTimers = new ReadOnlyObservableCollection<ArmedTimerViewModel>(ArmedTimersMutable);
        ArmedWatchdogs = new ReadOnlyObservableCollection<ArmedWatchdogViewModel>(ArmedWatchdogsMutable);
        ArmedLogTriggers = new ReadOnlyObservableCollection<ArmedLogTriggerViewModel>(ArmedLogTriggersMutable);
        ArmedTimersMutable.CollectionChanged += (_, e) =>
        {
            _timerLedgerSync.OnCollectionChanged(e.Action, e.OldItems, e.NewItems, ArmedTimersMutable.Cast<object>().ToList());
            OnPropertyChanged(nameof(HasArmedTimers));
        };
        ArmedWatchdogsMutable.CollectionChanged += (_, e) =>
        {
            _watchdogLedgerSync.OnCollectionChanged(e.Action, e.OldItems, e.NewItems, ArmedWatchdogsMutable.Cast<object>().ToList());
            OnPropertyChanged(nameof(HasArmedWatchdogs));
        };
        ArmedLogTriggersMutable.CollectionChanged += (_, e) =>
        {
            _logLedgerSync.OnCollectionChanged(e.Action, e.OldItems, e.NewItems, ArmedLogTriggersMutable.Cast<object>().ToList());
            OnPropertyChanged(nameof(HasArmedLogTriggers));
        };

        // R4.8 Batch D：任务中心面板（流程列表/保留式编辑/运行状态三卡；宿主由 MainViewModel 惰性创建，
        // 与 R4.9 启动移交共用同一实例；构造零文件副作用——目录首次写入才创建（二轮 重要2）；
        // 页面 Unloaded 时 StopAutoRefresh 停表、Loaded 恢复）
        if (!IsRemoteMode)
        {
            _mainVm.TaskCenterHost.ObservationLogTail = _logTail;
            _mainVm.TaskCenterHost.FlowRuntime.Registers = _localRegisterService;
            _mainVm.TaskCenterHost.FlowRuntime.StartProgramAsync = StartConfiguredTaskProgramAsync;
            _mainVm.ConfigureTaskCenterRoomSwitch(_mainVm.TaskCenterHost);
            _mainVm.TaskCenterHost.FlowRuntime.ConfirmAsync = async (step, ct) =>
                (await Application.Current.Dispatcher.InvokeAsync(() => ConfirmStepWindow.ShowConfirm(step, Application.Current.MainWindow, ct, "taskCenter"))).passed;
        }
        TaskCenter = remoteTarget is null
            ? new TaskCenterPanelViewModel(_mainVm.TaskCenterHost, _mainVm.AddLog)
            : new TaskCenterPanelViewModel(_mainVm, remoteTarget);
        if (!IsRemoteMode) TaskCenter.AllowedProgramsProvider = GetAllowedTaskPrograms;
        TaskCenter.OpenSettingsAction = IsRemoteMode
            ? () => _ = ConfigureRemoteBgiPathAsync()
            : () => _mainVm.OpenSettingsCommand.Execute(null);
        if (IsRemoteMode)
            TaskCenter.FlowChoicesChangedAction = () => RefreshTaskCenterFlowChoices(
                _selectedStep?.Model.TaskCenterFlowId);

        _saveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _saveDebounce.Tick += (_, _) =>
        {
            _saveDebounce.Stop();
            SaveNow();
        };

        // 任务中心「BGI 任务状态」卡片：2s 一拍读 MainViewModel 的 10s 状态快照缓存刷新绑定。
        // 快照每轮换新实例且无 PropertyChanged 通知（LatestLocalStatus 为普通自动属性），故用定时器拉取，不新起 IPC。
        _bgiStatusRefresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _bgiStatusRefresh.Tick += (_, _) =>
        {
            if (_configTransferPaused) return;
            if (IsRemoteMode) _ = RefreshRemoteStartupStatusAsync();
            else
            {
                RefreshBgiTaskStatus();
                Registers.Apply(_localRegisterService!.GetSnapshot());
                RetryPendingAutomaticSource();
                RefreshUnifiedLocalTriggers();
            }
        };
        if (!IsRemoteMode)
        {
            _bgiStatusRefresh.Start();
            RefreshBgiTaskStatus();
        }
        else
        {
            IsRunning = remoteSnapshot?.IsRunning == true;
            StatusText = remoteSnapshot?.StatusText ?? "尚未读取执行端状态";
            RefreshRemoteTriggerRows(remoteSnapshot?.Triggers ?? []);
            foreach (var prompt in (remoteSnapshot?.Prompts ?? []).Concat(remoteSnapshot?.TaskPrompts ?? [])) RemotePrompts.Add(prompt);
            SelectedRemotePrompt = RemotePrompts.FirstOrDefault();
            ApplyRemoteNodeRunStates(remoteSnapshot?.NodeStates ?? []);
            _bgiStatusRefresh.Start();
        }

        InitializeUnifiedTriggers(remoteSnapshot);
        if (IsRemoteMode) InitializeStartupSyncState();

        // 开机自启动两个参数直接代理 MainViewModel（与设置页同一份），
        // 设置页改完后经 PropertyChanged 转发刷新本页绑定（2026-09-08 修复跨页面显示陈旧）。
        RoomSwitchChoicesProvider.Changed += () =>
        {
            foreach (var step in AllStepVms(RootChain).Where(vm => StartupStepKinds.IsRoomAction(vm.Kind)))
                step.RefreshRoomSwitchChoices();
        };
        var previousExecutorMode = _mainVm.IsExecutorMode;
        if (!IsRemoteMode) _mainVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.QuickStart))
            {
                if (_launchQuickStart != null && _launchQuickStart != _mainVm.QuickStart) CancelQuickStart();
                OnPropertyChanged(nameof(QuickStart));
                OnPropertyChanged(nameof(QuickStartSummary));
            }
            else if (e.PropertyName is nameof(MainViewModel.AutoLaunchOnBoot))
            {
                OnPropertyChanged(nameof(AutoLaunchOnBoot));
                // 启动方式下拉框的 IsEnabled 依赖开关状态，一并刷新
                OnPropertyChanged(nameof(AutoLaunchOnBootModeIndex));
            }
            else if (e.PropertyName is nameof(MainViewModel.RoomSwitchChoices))
            {
                RunOnUi(() => _ = RoomSwitchChoicesProvider.RefreshAsync());
            }
            else if (e.PropertyName is nameof(MainViewModel.AutoLaunchOnBootModeIndex))
            {
                OnPropertyChanged(nameof(AutoLaunchOnBootModeIndex));
            }
            else if (e.PropertyName is nameof(MainViewModel.IsExecutorMode))
            {
                // 设置保存也会发同名通知；只有实际切角色才中止本轮执行和挂载。
                if (previousExecutorMode != _mainVm.IsExecutorMode)
                {
                    previousExecutorMode = _mainVm.IsExecutorMode;
                    CancelQuickStart();
                    CancelStartupBgiCatalog();
                    RefreshSelectedStartupBgiCatalog();
                    _runCts?.Cancel();
                    _configuredAutoSource?.Revoke();
                    RevokeAllArmedTriggers();
                }
                OnPropertyChanged(nameof(CanShowTaskCenter));
                if (!CanShowTaskCenter && SelectedTabIndex == 1) SelectedTabIndex = 0;
            }
        };
    }

    // ================= Tab 导航（0=启动中心 1=任务中心 2=执行策略 3=三方接入） =================

    /// <summary>
    /// 任务中心基础模式已开放；高级时间轴模式继续以后置状态展示。入口由执行端能力和当前 Tab 共同控制。
    /// </summary>
    public bool IsTaskCenterUiVisible => true;
    public bool CanShowTaskCenter => IsTaskCenterUiVisible && (IsRemoteMode || _mainVm.IsExecutorMode);

    private int _taskCenterModeIndex;
    /// <summary>任务中心显示模式：0=基础模式，1=高级模式。高级模式尚未开放执行，只展示后置状态。</summary>
    public int TaskCenterModeIndex
    {
        get => _taskCenterModeIndex;
        set
        {
            var next = value is 1 ? 1 : 0;
            if (!SetProperty(ref _taskCenterModeIndex, next)) return;
            OnPropertyChanged(nameof(IsBasicTaskCenterMode));
            OnPropertyChanged(nameof(IsAdvancedTaskCenterMode));
        }
    }

    public bool IsBasicTaskCenterMode => TaskCenterModeIndex == 0;
    public bool IsAdvancedTaskCenterMode => TaskCenterModeIndex == 1;

    public RelayCommand SelectTaskCenterModeCommand => new(p =>
    {
        if (p is int index) TaskCenterModeIndex = index;
        else if (int.TryParse(p?.ToString(), out var parsed)) TaskCenterModeIndex = parsed;
    });

    private int _selectedTabIndex;
    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (!SetProperty(ref _selectedTabIndex, !CanShowTaskCenter && value == 1 ? 0 : value)) return;
            if (_selectedTabIndex == 0) RefreshSelectedStartupBgiCatalog();
            else CancelStartupBgiCatalog();
        }
    }

    public RelayCommand SelectTabCommand => new(p =>
    {
        if (p != null && int.TryParse(p.ToString(), out var idx)) SelectedTabIndex = idx;
    });

    /// <summary>返回耕地机主页（同 DodocoViewModel.BackCommand）。</summary>
    public RelayCommand BackCommand => new(async _ =>
    {
        if (IsRemoteMode && await FlushRemoteWritesAsync() is { } error)
        {
            StatusText = error;
            return;
        }
        _mainVm.CurrentPage = AppPage.Home;
    });

    /// <summary>R4.8 Batch D：任务中心面板子 VM（Tab1 三张卡的数据源）。</summary>
    public TaskCenterPanelViewModel TaskCenter { get; }

    /// <summary>
    /// BGI `startContinuousOneDragon` 的基础模式兼容入口。
    /// 只负责按计划身份解析并委托宿主启动；CLI 不复制执行器，也不绕过面板同一条运行链。
    /// </summary>
    public async Task StartContinuousPlanFromCliAsync(string? planName)
    {
        if (!_mainVm.IsExecutorMode)
        {
            const string message = "CLI 连续一条龙被拒绝：当前助手是监控端，无本地执行能力";
            TaskCenter.ShowInlineActionFeedback(message, isError: true);
            _mainVm.AddLog("[任务中心] " + message);
            return;
        }

        try
        {
            // CLI 命令优先于助手启动时可能已触发的自动流程，避免两条执行链并发竞争。
            CancelQuickStart();
            CancelStartupFlowForCli();
            TaskCenter.RefreshCommand.Execute(null);
            if (!TaskCenterPanelViewModel.TryResolveContinuousPlan(
                    TaskCenter.BasicFlows, planName, TaskCenter.SelectedWorkflowId,
                    out var item, out var detail))
            {
                TaskCenter.ShowInlineActionFeedback("CLI 连续一条龙未执行：" + detail, isError: true);
                _mainVm.AddLog("[任务中心] CLI 连续一条龙未执行：" + detail);
                return;
            }

            TaskCenter.ShowInlineActionFeedback("正在核对 BGI 连接、历史运行与执行占用…", isError: false);
            var result = await _mainVm.TaskCenterHost.StartWorkflowAsync(item!.WorkflowId).ConfigureAwait(true);
            TaskCenter.ShowInlineActionFeedback(
                TaskCenterPanelViewModel.UserFacingActionMessage(result.Message),
                isError: result.Status == HostActionStatus.Unavailable);
            _mainVm.AddLog("[任务中心] CLI 连续一条龙：" + result.Message);
            TaskCenter.RefreshCommand.Execute(null);
        }
        catch (Exception ex)
        {
            TaskCenter.ShowInlineActionFeedback("CLI 连续一条龙未执行：" + ex.Message, isError: true);
            _mainVm.AddLog("[任务中心] CLI 连续一条龙未执行：" + ex.Message);
        }
    }

    /// <summary>
    /// 为 CLI 连续一条龙让出启动执行上下文。
    /// CLI 是用户明确指定的计划入口，不能与助手初始化的自动启动流程并发。
    /// </summary>
    private void StopAllAutomation()
    {
        RunOnUi(() =>
        {
            CancelStartupBgiCatalog();
            _runCts?.Cancel();
            CancelQuickStart();
            var timers = ArmedTimersMutable.ToArray();
            _configuredAutoSource?.StopCurrentRun();
            foreach (var timer in timers) timer.SourceIntent?.StopCurrentRun();
            RevokeAllArmedTriggers();
            foreach (var timer in timers) RearmStoppedTimer(timer);
            StatusText = "当前运行已停止；自动启动设置和下一次定时计划保留";
        });
    }

    internal void PrepareForApplicationExit()
    {
        _startupClosing = true;
        CancelQuickStart();
        CancelStartupBgiCatalog();
        _bgiStatusRefresh.Stop();
        TaskCenter.StopAutoRefresh();
        _configuredAutoSource?.Revoke();
        try { _runCts?.Cancel(); }
        finally { RevokeAllArmedTriggers(); }
    }

    internal void CancelStartupFlowForCli()
    {
        if (!IsRunning) return;
        _runCts?.Cancel();
        _mainVm.AddLog("[槲寄生] CLI 连续一条龙接管启动流程，已取消并行自动启动");
    }

    // ================= 任务中心：BGI 任务状态判断（只读 LatestLocalStatus 快照，2s 定时拉取） =================

    /// <summary>状态卡片刷新器（快照每轮为新实例且无变更通知，只能拉不能订）。</summary>
    private readonly DispatcherTimer _bgiStatusRefresh;

    private bool _bgiTaskRunning;
    /// <summary>BGI 当前是否有任务在跑。判断口径用快照 TaskRunning，不用任务名非空——任务停止后任务名有残留窗口。</summary>
    public bool BgiTaskRunning
    {
        get => _bgiTaskRunning;
        private set => SetProperty(ref _bgiTaskRunning, value);
    }

    private string _bgiTaskStatusText = "暂无状态（等待 BGI 首次状态采集）";
    /// <summary>任务中心状态行文字。</summary>
    public string BgiTaskStatusText
    {
        get => _bgiTaskStatusText;
        private set => SetProperty(ref _bgiTaskStatusText, value);
    }

    private string _bgiCurrentTaskDisplay = "—";
    /// <summary>当前任务显示（配置组 · 任务名/线路，与主页 TaskDisplayText 同拼接口径）。</summary>
    public string BgiCurrentTaskDisplay
    {
        get => _bgiCurrentTaskDisplay;
        private set => SetProperty(ref _bgiCurrentTaskDisplay, value);
    }

    /// <summary>读 MainViewModel 最近一次状态快照刷新绑定属性（快照为只读缓存，不新起 IPC 轮询）。</summary>
    private void RefreshBgiTaskStatus()
    {
        var s = _mainVm.LatestLocalStatus;
        if (s == null)
        {
            BgiTaskRunning = false;
            BgiTaskStatusText = "暂无状态（等待 BGI 首次状态上报）";
            BgiCurrentTaskDisplay = "—";
            return;
        }
        BgiTaskRunning = s.TaskRunning;
        BgiTaskStatusText = s.TaskRunning ? "BGI 任务运行中" : "BGI 空闲（无任务运行）";
        BgiCurrentTaskDisplay = s.TaskRunning ? ComposeTaskDisplay(s) : "—";
    }

    /// <summary>拼接任务显示文本：配置组 · 任务名 · 线路（空段跳过；联机锄地时线路优先于任务名，
    /// 脚本任务（JS/地图追踪）则三者全上）。与 ControlRoom 玩家卡片 TaskDisplayText 同口径。</summary>
    private static string ComposeTaskDisplay(ControlStatus s)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(s.CurrentTaskGroupName)) parts.Add(s.CurrentTaskGroupName);
        if (!string.IsNullOrEmpty(s.CurrentScriptRouteName))
        {
            if (!string.IsNullOrEmpty(s.CurrentTaskName)) parts.Add(s.CurrentTaskName);
            parts.Add(s.CurrentScriptRouteName);
        }
        else
        {
            if (!string.IsNullOrEmpty(s.CurrentTaskName) && string.IsNullOrEmpty(s.CurrentRouteDisplay)) parts.Add(s.CurrentTaskName);
            if (!string.IsNullOrEmpty(s.CurrentRouteDisplay)) parts.Add(s.CurrentRouteDisplay);
        }
        return parts.Count > 0 ? string.Join(" · ", parts) : s.CurrentTaskName ?? "任务执行中";
    }

    // ================= 流程总开关与参数 =================

    /// <summary>助手启动后自动执行启动流程。</summary>
    public bool FlowEnabled
    {
        get => _config.Enabled;
        set
        {
            if (_config.Enabled == value) return;
            if (IsRemoteMode)
            {
                _config.Enabled = value;
                OnPropertyChanged();
                SaveNow();
                return;
            }
            SetAutomaticStartupEnabled(value);
        }
    }

    /// <summary>自动执行延迟秒数（文本框绑定，非法输入回退 5）。</summary>
    public string DelaySecondsText
    {
        get => _config.DelaySeconds.ToString();
        set
        {
            var v = int.TryParse(value, out var n) ? Math.Clamp(n, 0, 600) : 5;
            if (_config.DelaySeconds == v) return;
            _config.DelaySeconds = v;
            OnPropertyChanged();
            RequestSave();
        }
    }

    private bool? _remoteHideBgi;
    private Task _hideBgiSave = Task.CompletedTask;
    public bool CanEditRemoteHideBgi => _remoteHideBgi.HasValue && _remoteTarget is { Online: true }
        && !_remoteAbandoned && !_remoteRefreshPaused && !_startupSettingsReloading && _hideBgiSave.IsCompleted;
    public bool RemoteHideBgi
    {
        get => _remoteHideBgi == true;
        set
        {
            if (_remoteHideBgi == value) return;
            if (!CanEditRemoteHideBgi)
            {
                OnPropertyChanged();
                return;
            }
            _hideBgiSave = SaveRemoteHideBgiAsync(value);
            OnPropertyChanged(nameof(CanEditRemoteHideBgi));
        }
    }

    private async Task SaveRemoteHideBgiAsync(bool enabled)
    {
        try
        {
            var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget!, "startup.hideBgi.save", enabled,
                _remoteHideBgi == true ? "1" : "0");
            if (reply.Status != "ok" || reply.Revision != (enabled ? "1" : "0"))
                throw new InvalidOperationException(reply.Message);
            _remoteHideBgi = enabled;
            StatusText = reply.Message;
        }
        catch (Exception ex)
        {
            _remoteHideBgi = null;
            StatusText = "执行端隐藏 BGI 设置未确认，请重新读取。" + ex.Message;
        }
        finally
        {
            OnPropertyChanged(nameof(RemoteHideBgi));
            Application.Current?.Dispatcher.BeginInvoke(new Action(() => OnPropertyChanged(nameof(CanEditRemoteHideBgi))));
        }
    }

    private void ApplyRemoteHideBgi(bool? enabled)
    {
        _remoteHideBgi = enabled;
        OnPropertyChanged(nameof(RemoteHideBgi));
        OnPropertyChanged(nameof(CanEditRemoteHideBgi));
    }

    /// <summary>开机自启动（直接复用设置页同款参数 AssistConfig.AutoLaunchOnBoot，双向同步）。</summary>
    public bool AutoLaunchOnBoot
    {
        get => IsRemoteMode ? _remoteAutoLaunchOnBoot : _mainVm.AutoLaunchOnBoot;
        set
        {
            if (!IsRemoteMode) { _mainVm.AutoLaunchOnBoot = value; return; }
            if (_remoteAutoLaunchOnBoot == value) return;
            _remoteAutoLaunchOnBoot = value;
            OnPropertyChanged();
            QueueRemoteAutoLaunchSave();
        }
    }

    /// <summary>开机自启动方式下标（0=弹窗启动 1=静默托盘），复用 MainViewModel 同名属性。</summary>
    public int AutoLaunchOnBootModeIndex
    {
        get => IsRemoteMode ? _remoteAutoLaunchOnBootModeIndex : _mainVm.AutoLaunchOnBootModeIndex;
        set
        {
            if (!IsRemoteMode) { _mainVm.AutoLaunchOnBootModeIndex = value; return; }
            if (_remoteAutoLaunchOnBootModeIndex == value) return;
            _remoteAutoLaunchOnBootModeIndex = value;
            OnPropertyChanged();
            QueueRemoteAutoLaunchSave();
        }
    }

    /// <summary>执行时自动展开实际走到的分支（持久化在启动流程配置里）。</summary>
    public bool AutoExpandTakenBranch
    {
        get => _config.AutoExpandBranch;
        set
        {
            if (_config.AutoExpandBranch == value) return;
            _config.AutoExpandBranch = value;
            OnPropertyChanged();
            SaveNow();
        }
    }

    // ================= 节点链（树形分支） =================

    /// <summary>主流程链。</summary>
    public StepChainViewModel RootChain { get; }

    /// <summary>节点目录（条件类/动作类），各链的「添加节点」弹层共用。</summary>
    public IReadOnlyList<StartupStepKinds.KindInfo> ConditionKinds { get; } =
        StartupStepKinds.All.Where(k => k.NodeType == "condition").ToList();
    public IReadOnlyList<StartupStepKinds.KindInfo> ActionKinds { get; } =
        StartupStepKinds.All.Where(k => k.NodeType == "action").ToList();

    public FlowRoomCatalog RoomSwitchChoicesProvider { get; }

    public bool HasSteps => RootChain.Steps.Count > 0;

    // ================= 节点编号与跳转目标 =================

    private bool _renumberPending;
    private Dictionary<string, int> _stepNumbers = new();

    /// <summary>当前节点编号（Id → #N，先序遍历；只用于显示）。</summary>
    internal IReadOnlyDictionary<string, int> StepNumbers => _stepNumbers;

    /// <summary>树结构变化后合并刷新一次编号（恢复方案等整树替换只算一次）。</summary>
    internal void RequestRenumber()
    {
        if (_renumberPending) return;
        _renumberPending = true;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || RootChain is null) { _renumberPending = false; Renumber(); return; }
        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => { _renumberPending = false; Renumber(); }));
    }

    internal void Renumber()
    {
        if (RootChain is null) return;
        _stepNumbers = StartupStepNumbering.Build(_config.Steps);
        foreach (var vm in AllStepVms(RootChain)) vm.RefreshNumber();
        if (_selectedStep?.Kind == StartupStepKinds.JumpTo) RefreshJumpTargetChoices(_selectedStep);
    }

    /// <summary>跳转目标改动后：刷新所有跳转卡片摘要与流程图（流程图按结构订阅，跳转连线需要单独通知）。</summary>
    internal void JumpTargetChanged()
    {
        if (RootChain is null) return;
        foreach (var vm in AllStepVms(RootChain)) if (vm.IsJump) vm.RefreshNumber();
        JumpLinksChanged?.Invoke();
    }

    /// <summary>跳转连线变化通知（流程图窗口订阅后重画）。</summary>
    internal event Action? JumpLinksChanged;

    internal static IEnumerable<StartupStepViewModel> AllStepVms(StepChainViewModel chain)
    {
        foreach (var vm in chain.Steps)
        {
            yield return vm;
            foreach (var c in vm.ActiveChildChains)
                foreach (var d in AllStepVms(c)) yield return d;
        }
    }

    /// <summary>「跳转」节点编辑器的目标候选（全树除跳转节点自身外的所有节点，按编号排序）。</summary>
    public ObservableCollection<JumpTargetChoiceItem> JumpTargetChoices { get; } = [];

    /// <summary>增量刷新跳转目标候选：同 Id 原位改显示，当前已选目标（含已删除的）始终保留匹配项，避免下拉框失配把空值写回配置。</summary>
    internal void RefreshJumpTargetChoices(StartupStepViewModel jump)
    {
        var target = new List<JumpTargetChoiceItem>();
        foreach (var vm in AllStepVms(RootChain))
        {
            if (ReferenceEquals(vm, jump)) continue;
            var loop = StartupStepNumbering.JumpWouldLoop(_config.Steps, jump.Model.Id, vm.Model.Id);
            target.Add(new JumpTargetChoiceItem(vm.Model.Id,
                $"{vm.NumberText} {vm.DisplayName}（{vm.TypeName}）{(loop ? " · 会形成循环，不会执行" : "")}"));
        }
        var current = jump.Model.JumpTargetId;
        if (!string.IsNullOrWhiteSpace(current) && target.All(t => t.StepId != current))
            target.Add(new JumpTargetChoiceItem(current, "（目标节点已删除）"));
        // 先补缺失项（当前选中身份全程有匹配项），再按目标顺序排位，最后移除失效项
        foreach (var item in target)
        {
            var existing = JumpTargetChoices.FirstOrDefault(c => c.StepId == item.StepId);
            if (existing is null) JumpTargetChoices.Add(item);
            else if (existing.Display != item.Display) existing.Display = item.Display;
        }
        for (var i = 0; i < target.Count; i++)
        {
            var at = -1;
            for (var j = 0; j < JumpTargetChoices.Count; j++)
                if (JumpTargetChoices[j].StepId == target[i].StepId) { at = j; break; }
            if (at >= 0 && at != i) JumpTargetChoices.Move(at, i);
        }
        for (var i = JumpTargetChoices.Count - 1; i >= 0; i--)
            if (target.All(t => t.StepId != JumpTargetChoices[i].StepId)) JumpTargetChoices.RemoveAt(i);
        // 候选列表多个跳转节点共用：刷新后让当前节点的下拉重新对上已保存的目标（失配时控件只会回写被忽略的 null）
        jump.NotifyJumpTargetSync();
    }

    /// <summary>按 Id 找节点 VM（跳转摘要、流程图定位用）。</summary>
    internal StartupStepViewModel? FindStepVmById(string id)
        => string.IsNullOrEmpty(id) || RootChain is null ? null : AllStepVms(RootChain).FirstOrDefault(v => v.Model.Id == id);

    /// <summary>整棵树里查找第一个指定类型的节点（「进入任务中心执行」全树唯一约束等用）。</summary>
    internal StartupStepViewModel? FindFirstByKind(string kind) => FindFirstByKind(RootChain, kind);

    private static StartupStepViewModel? FindFirstByKind(StepChainViewModel chain, string kind)
    {
        foreach (var vm in chain.Steps)
        {
            if (vm.Kind == kind) return vm;
            var hit = FindFirstByKind(vm.TrueChain, kind)
                      ?? FindFirstByKind(vm.FalseChain, kind)
                      ?? FindFirstByKind(vm.FireChain, kind);
            if (hit != null) return hit;
        }
        return null;
    }

    private StartupStepViewModel? _selectedStep;
    /// <summary>当前展开参数编辑器的节点（再点一次收起）。</summary>
    public StartupStepViewModel? SelectedStep
    {
        get => _selectedStep;
        private set
        {
            if (_selectedStep == value) return;
            CancelStartupBgiCatalog();
            if (_selectedStep != null) _selectedStep.IsSelected = false;
            _selectedStep = value;
            if (_selectedStep != null)
            {
                if (StartupStepKinds.IsRoomAction(_selectedStep.Kind)) _ = RoomSwitchChoicesProvider.RefreshAsync();
                _selectedStep.IsSelected = true;
                // R4.9 §5：选中移交节点时刷新目标流程候选（宿主 ListFlows 的 Ready 条目，仅选择体验，执行时宿主权威校验）
                if (_selectedStep.Kind == StartupStepKinds.EnterTaskCenter)
                    RefreshTaskCenterFlowChoices(_selectedStep.Model.TaskCenterFlowId);
                if (_selectedStep.Kind == StartupStepKinds.JumpTo)
                    RefreshJumpTargetChoices(_selectedStep);
                RefreshSelectedStartupBgiCatalog();
            }
            OnPropertyChanged();
        }
    }

    public RelayCommand ToggleSelectCommand => new(p =>
    {
        if (p is not StartupStepViewModel vm) return;
        SelectedStep = SelectedStep == vm ? null : vm;
    });

    // ---- 分支一键展开/收起（递归整棵树；运行态不持久化） ----

    private bool _allBranchesExpanded;
    public string AllBranchesToggleText => _allBranchesExpanded ? "⤡ 收起全部分支" : "⤢ 展开全部分支";

    public RelayCommand ToggleAllBranchesCommand => new(_ =>
    {
        _allBranchesExpanded = !_allBranchesExpanded;
        SetBranchesExpandedRecursive(RootChain, _allBranchesExpanded);
        OnPropertyChanged(nameof(AllBranchesToggleText));
    });

    private static void SetBranchesExpandedRecursive(StepChainViewModel chain, bool expanded)
    {
        foreach (var step in chain.Steps)
        {
            step.BranchesExpanded = expanded;
            SetBranchesExpandedRecursive(step.TrueChain, expanded);
            SetBranchesExpandedRecursive(step.FalseChain, expanded);
            SetBranchesExpandedRecursive(step.FireChain, expanded);
        }
    }

    public RelayCommand RemoveStepCommand => new(p =>
    {
        if (p is not StartupStepViewModel vm) return;
        if (SelectedStep == vm || IsInSubtree(SelectedStep, vm)) SelectedStep = null;
        var chain = vm.OwnerChain;
        var idx = chain.Steps.IndexOf(vm);
        if (idx < 0) return;
        var removedIds = new HashSet<string>(StartupStepNumbering.Build([vm.Model]).Keys);
        chain.Steps.RemoveAt(idx);
        chain.ModelList.RemoveAt(idx);
        OnPropertyChanged(nameof(HasSteps));
        SaveNow();
        _mainVm.AddLog($"[槲寄生] 已删除节点「{vm.DisplayName}」（{chain.BranchName}）");
        var brokenJumps = AllStepVms(RootChain).Count(s => s.IsJump && removedIds.Contains(s.Model.JumpTargetId));
        if (brokenJumps > 0)
            _mainVm.AddLog($"[槲寄生] 有 {brokenJumps} 个跳转节点指向被删除的节点，这些跳转已失效，请重新选择目标");
    });

    public RelayCommand MoveUpCommand => new(p => MoveStep(p as StartupStepViewModel, -1));
    public RelayCommand MoveDownCommand => new(p => MoveStep(p as StartupStepViewModel, +1));

    private void MoveStep(StartupStepViewModel? vm, int delta)
    {
        if (vm == null) return;
        var chain = vm.OwnerChain;
        var idx = chain.Steps.IndexOf(vm);
        var target = idx + delta;
        if (idx < 0 || target < 0 || target >= chain.Steps.Count) return;
        // 链尾节点（结束流程 / 跳转）必须保持在链尾：它自己不能上移，其他节点也不能下移越过它
        if (StartupStepKinds.IsChainTerminal(vm.Kind) || StartupStepKinds.IsChainTerminal(chain.Steps[target].Kind))
        {
            _mainVm.AddLog("[槲寄生] 「结束流程」「跳转」必须是链的最后一个节点，不能这样移动");
            return;
        }
        chain.Steps.Move(idx, target);
        chain.ModelList.RemoveAt(idx);
        chain.ModelList.Insert(target, vm.Model);
        SaveNow();
    }

    /// <summary>
    /// 拖拽重排（支持跨链）：把 dragged 插入 targetChain 的 insertIndex 位置。
    /// 含环检测——目标链是拖拽节点自身的子链（或更深层后代链）时拒绝，
    /// 否则会把条件节点拖进自己的分支里形成环。
    /// </summary>
    public void MoveStepTo(StartupStepViewModel dragged, StepChainViewModel targetChain, int insertIndex)
    {
        for (var c = targetChain; c.ParentCondition != null; c = c.ParentCondition.OwnerChain)
        {
            if (ReferenceEquals(c.ParentCondition, dragged))
            {
                _mainVm.AddLog($"[槲寄生] 不能把「{dragged.DisplayName}」拖进它自己的分支里");
                return;
            }
        }

        if (targetChain.IsTriggerChain && StartupStepNumbering.OrdinarySteps([dragged.Model])
            .Any(s => StartupStepKinds.IsRoomAction(s.Kind)))
        {
            _mainVm.AddLog("[槲寄生] 房间动作只支持主链和普通条件分支，不能移到后台触发链");
            return;
        }

        var sourceChain = dragged.OwnerChain;
        var oldIndex = sourceChain.Steps.IndexOf(dragged);
        if (oldIndex < 0) return;

        // 先从原链移除，再按「结束流程必须在链尾」规则换算目标位置
        sourceChain.Steps.RemoveAt(oldIndex);
        sourceChain.ModelList.RemoveAt(oldIndex);

        if (StartupStepKinds.IsChainTerminal(dragged.Kind))
        {
            // 链尾节点只能落在目标链尾部；目标链已有链尾节点时拒绝（一条链只能有一个终点）
            if (targetChain.HasTerminal)
            {
                sourceChain.Steps.Insert(oldIndex, dragged);
                sourceChain.ModelList.Insert(oldIndex, dragged.Model);
                _mainVm.AddLog($"[槲寄生] 「{targetChain.BranchName}」已以「{targetChain.Steps.First(s => StartupStepKinds.IsChainTerminal(s.Kind)).TypeName}」收尾，不能再放入「{dragged.TypeName}」");
                return;
            }
            insertIndex = targetChain.Steps.Count;
        }
        else
        {
            // 同链内移动且原位置在插入点之前：删除后插入点前移一位
            if (ReferenceEquals(sourceChain, targetChain) && oldIndex < insertIndex) insertIndex--;
            insertIndex = Math.Clamp(insertIndex, 0, targetChain.Steps.Count);
            // 目标链已有链尾节点：普通节点不能插到它后面（它后面的节点永远不会执行）
            var endIdx = -1;
            for (var i = 0; i < targetChain.Steps.Count; i++)
            {
                if (StartupStepKinds.IsChainTerminal(targetChain.Steps[i].Kind)) { endIdx = i; break; }
            }
            if (endIdx >= 0 && insertIndex > endIdx)
            {
                insertIndex = endIdx;
                _mainVm.AddLog($"[槲寄生] 「{targetChain.BranchName}」以「{targetChain.Steps[endIdx].TypeName}」收尾，节点已自动放到它前面");
            }
        }

        targetChain.Steps.Insert(insertIndex, dragged);
        targetChain.ModelList.Insert(insertIndex, dragged.Model);
        dragged.OwnerChain = targetChain;
        foreach (var child in dragged.ActiveChildChains) child.RefreshRoomActionAvailability();
        OnPropertyChanged(nameof(HasSteps));
        SaveNow();
        _mainVm.AddLog($"[槲寄生] 节点「{dragged.DisplayName}」已移动到「{targetChain.BranchName}」第 {insertIndex + 1} 位");
    }

    /// <summary>判断 maybeChild 是否在 ancestor 的子树内（删除节点时联动收起编辑器用）。</summary>
    private static bool IsInSubtree(StartupStepViewModel? maybeChild, StartupStepViewModel ancestor)
    {
        if (maybeChild == null) return false;
        for (var c = maybeChild.OwnerChain; c.ParentCondition != null; c = c.ParentCondition.OwnerChain)
        {
            if (ReferenceEquals(c.ParentCondition, ancestor)) return true;
        }
        return false;
    }

    // ================= 执行 =================

    private bool _isRunning;
    private StartupSourceIntent? _configuredAutoSource;
    private bool _startupClosing;
    private string? _currentExplicitSourceId;
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                if (value && _startupBgiCatalogRequest?.StartsBgi == true) CancelStartupBgiCatalog();
                SelectedStep?.NotifyBgiCatalogAvailability();
                OnPropertyChanged(nameof(IsNotRunning));
            }
        }
    }

    public bool IsNotRunning => !IsRunning
        && (!IsRemoteMode || (!_remoteStartupStale && !_remoteStartupPending && !HasStartupSyncIssue));

    private string _statusText = "尚未执行过";
    /// <summary>最近一次执行的状态描述（页头状态行）。</summary>
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public RelayCommand RunNowCommand => new(_ =>
    {
        if (IsRemoteMode) _ = RunRemoteStartupAsync();
        else _ = RunFlowAsync(0, "手动");
    });
    public RelayCommand CancelRunCommand => new(_ =>
    {
        if (IsRemoteMode) _ = CancelRemoteStartupAsync();
        else _runCts?.Cancel();
    });

    internal async Task<HostActionResult> RunForRemoteAsync()
    {
        if (IsRunning) return HostActionResult.Unavailable("启动流程已在运行");
        return await RunFlowAsync(0, "手动");
    }

    /// <summary>执行启动流程（delaySeconds&gt;0 时先延时，可被取消）。重入守卫：执行中直接忽略。</summary>
    private async Task<HostActionResult> RunFlowAsync(int delaySeconds, string reason)
    {
        if (!_mainVm.TryEnterConfigTransferOperation("startup.run", out var transferOperation))
            return HostActionResult.Unavailable("设置迁移或恢复尚未完成，启动流程未执行");
        using var configTransferOperation = transferOperation;
        if (IsRunning) return HostActionResult.Unavailable("启动流程已在运行");
        IsRunning = true;
        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;
        try
        {
            var source = PrepareStartupSource(reason == "手动");
            // 来源确认独立于节点路径；时间条件不成立也不能让用户的开启意图丢失。
            if (source is not null)
            {
                try { await source.GetOrCheckAsync(RefreshStartupSourceAsync, false, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { throw new OperationCanceledException("自动启动来源不可确认，未执行流程", ex, ct); }
            }
            if (delaySeconds > 0)
            {
                StatusText = $"{reason}触发：{delaySeconds} 秒后开始执行…";
                _mainVm.AddLog($"[槲寄生] {reason}触发启动流程，{delaySeconds} 秒后开始执行");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct);
            }

            StatusText = $"正在执行（{reason}触发）…";
            ResetRunStates();
            await _runner.RunAsync(_config.Steps.ToList(), ct,
                reason == "手动" ? null : new StartupTriggerInfo("startup", "main", source.IntentId) { SourceIntent = source }, source);
            StatusText = $"上次执行完成（{DateTime.Now:HH:mm:ss}，{reason}触发）";
            return HostActionResult.Effective(StatusText);
        }
        catch (StartupRoomSwitchException ex)
        {
            StatusText = "启动流程已停止后继：" + ex.Message;
            _mainVm.AddLog("[槲寄生] " + StatusText);
            return HostActionResult.Unavailable(StatusText);
        }
        catch (OperationCanceledException ex)
        {
            var canceledByUser = ct.IsCancellationRequested;
            var detail = ex.InnerException?.Message ?? ex.Message;
            StatusText = _configuredAutoSource?.StoppedByUser == true
                ? "当前运行已停止；自动启动设置保留，下次启动正常执行"
                : canceledByUser ? "已取消" : $"执行中止：{detail}";
            _mainVm.AddLog(canceledByUser
                ? "[槲寄生] 启动流程已取消"
                : $"[槲寄生] 启动流程执行中止：{detail}");
            return HostActionResult.Unavailable(StatusText);
        }
        catch (Exception ex)
        {
            StatusText = $"执行异常：{ex.Message}";
            _mainVm.AddLog($"[槲寄生] 启动流程执行异常：{ex.Message}");
            return HostActionResult.Unavailable(StatusText);
        }
        finally
        {
            IsRunning = false;
        }
    }

    internal static StartupSourceIntent ResolveAutomaticStartupSource(
        StartupSourceIntent? configured, WorkflowStopAuthorityRecord? saved, bool isExecutorMode,
        StartupAutomaticAuthorization? authorization = null)
        => configured is { Revoked: false } && configured.LocalOnly == !isExecutorMode ? configured
            : StartupSourceIntent.Startup(localOnly: !isExecutorMode);

    /// <summary>MainViewModel.InitializeAsync 完成后由 MainWindow 回调：按配置决定是否自动执行启动流程。</summary>
    internal void OnAppInitialized()
    {
        TaskCenter.RefreshCommand.Execute(null);
        if (!App.LaunchIntent.AllowsAutomaticStartup || _explicitPlanLaunch) return;
        if (_launchQuickStart is not null)
        {
            StartQuickPlanOnce();
            return;
        }
        if (!_config.Enabled) return;
        if (_config.Steps.Count == 0)
        {
            _mainVm.AddLog("[槲寄生] 启动流程已启用但没有节点，自动执行跳过");
            return;
        }
        _ = RunFlowAsync(Math.Max(0, _config.DelaySeconds), "自动");
    }

    // ================= 执行路径可视化（节点运行态） =================

    private bool _hasAnyRunState;
    /// <summary>当前有任何节点带运行态标记（控制「清除路径显示」按钮显隐）。</summary>
    public bool HasAnyRunState
    {
        get => _hasAnyRunState;
        private set => SetProperty(ref _hasAnyRunState, value);
    }

    /// <summary>手动清除本次执行留下的路径显示（节点状态徽标、分支灰显全部复位）。</summary>
    public RelayCommand ClearRunStateDisplayCommand => new(_ =>
    {
        if (IsRemoteMode) { _ = ClearRemoteRunStatesAsync(); return; }
        ResetRunStates();
        _mainVm.AddLog("[槲寄生] 已清除执行路径显示");
    });

    private async Task ClearRemoteRunStatesAsync()
    {
        if (_remoteTarget is null) return;
        var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget, "startup.runStates.clear");
        if (reply.Status == "ok") ApplyRemoteNodeRunStates([]);
        StatusText = reply.Message;
    }

    // ================= 流程图弹窗（只读） =================

    /// <summary>已打开的流程图窗口（重复点击时提到前台，不开第二个）。</summary>
    private FlowChartWindow? _flowChartWindow;

    /// <summary>流程图请求在编辑器中定位节点时触发（页面代码后置订阅，负责滚动到卡片）。</summary>
    internal event Action<StartupStepViewModel>? StepRevealRequested;

    public RelayCommand ShowFlowChartCommand => new(_ =>
    {
        if (RootChain.Steps.Count == 0)
        {
            _mainVm.AddLog("[槲寄生] 启动流程还没有节点，先在下方添加节点再看流程图");
            return;
        }
        if (_flowChartWindow is { IsLoaded: true })
        {
            _flowChartWindow.Activate();
            return;
        }
        _flowChartWindow = FlowChartWindow.Show(RootChain, RevealStepInEditor,
            DisplayedTimers, DisplayedWatchdogs, DisplayedLogTriggers, Application.Current.MainWindow);
        if (_remoteTarget is { } target) _flowChartWindow.Title += " · " + target.Label;
        _flowChartWindow.Closed += (_, _) => _flowChartWindow = null;
    });

    /// <summary>流程图节点点击回调：切回启动中心 Tab、展开沿途分支、选中该节点，并通知页面滚动定位。</summary>
    internal void RevealStepInEditor(StartupStepViewModel vm)
    {
        SelectedTabIndex = 0;
        // 展开从根到该节点沿途所有条件节点的分支区域，确保目标卡片在树上可见
        for (var c = vm.OwnerChain; c.ParentCondition != null; c = c.ParentCondition.OwnerChain)
            c.ParentCondition.BranchesExpanded = true;
        SelectedStep = vm;
        StepRevealRequested?.Invoke(vm);

        // 把助手主窗口提到前台。必须延时到本次鼠标事件路由完之后：点击发生在流程图窗口上，
        // 若在事件处理途中激活主窗口，鼠标弹起路由完系统会把焦点还给流程图，刚置顶又被压回去。
        // 流程图与主窗口是相互独立的窗口（刻意不设 Owner，否则子窗口永远压在主窗口上面）。
        Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            var win = Application.Current.MainWindow;
            if (win == null) return;
            if (!win.IsVisible) win.Show();
            if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
            win.Activate();
        }));
    }

    /// <summary>
    /// Runner 的节点状态回报入口（可能在线程池线程上）：定位对应节点 VM 并更新运行态。
    /// 条件节点出结果时联动：走过的分支自动展开（可在总控关掉）、没走的分支灰显。
    /// </summary>
    private void OnNodeStateReported(StartupStep step, NodeRunState state, string? note)
    {
        RunOnUi(() =>
        {
            var vm = FindStepVm(RootChain, step);
            if (vm == null) return; // 节点在 VM 树里找不到（理论上不该发生），只丢可视化不影响执行
            vm.RunState = state;
            vm.RunStateNote = note ?? "";
            HasAnyRunState = true;
            if (state == NodeRunState.CondTrue || state == NodeRunState.CondFalse)
            {
                var tookTrue = state == NodeRunState.CondTrue;
                vm.TrueChain.BranchDimmed = !tookTrue;
                vm.FalseChain.BranchDimmed = tookTrue;
                if (AutoExpandTakenBranch) vm.BranchesExpanded = true;
            }
        });
    }

    /// <summary>按模型引用在 VM 树里递归定位节点（树很小，直接走查）。</summary>
    private static StartupStepViewModel? FindStepVm(StepChainViewModel chain, StartupStep model)
    {
        foreach (var vm in chain.Steps)
        {
            if (ReferenceEquals(vm.Model, model)) return vm;
            var hit = FindStepVm(vm.TrueChain, model)
                      ?? FindStepVm(vm.FalseChain, model)
                      ?? FindStepVm(vm.FireChain, model);
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>每次执行前重置整棵树的运行态（节点状态 + 分支灰显），让本次路径从零画起。</summary>
    private void ResetRunStates()
    {
        ResetRunStatesRecursive(RootChain);
        HasAnyRunState = false;
    }

    internal RemoteNodeRunState[] CaptureNodeRunStates()
    {
        var states = new List<RemoteNodeRunState>();
        void Visit(StepChainViewModel chain)
        {
            foreach (var step in chain.Steps)
            {
                if (step.RunState != NodeRunState.None)
                    states.Add(new RemoteNodeRunState(step.Model.Id, step.RunState, step.RunStateNote));
                Visit(step.TrueChain);
                Visit(step.FalseChain);
                Visit(step.FireChain);
            }
        }
        Visit(RootChain);
        return states.ToArray();
    }

    private void ApplyRemoteNodeRunStates(IReadOnlyList<RemoteNodeRunState> states)
    {
        if (!IsRemoteMode) return;
        var byId = states.Where(state => !string.IsNullOrWhiteSpace(state.StepId))
            .GroupBy(state => state.StepId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        void Visit(StepChainViewModel chain)
        {
            foreach (var step in chain.Steps)
            {
                byId.TryGetValue(step.Model.Id, out var state);
                step.RunState = state?.State ?? NodeRunState.None;
                step.RunStateNote = state?.Note ?? "";
                Visit(step.TrueChain);
                Visit(step.FalseChain);
                Visit(step.FireChain);
                var condition = step.RunState is NodeRunState.CondTrue or NodeRunState.CondFalse;
                step.TrueChain.BranchDimmed = condition && step.RunState == NodeRunState.CondFalse;
                step.FalseChain.BranchDimmed = condition && step.RunState == NodeRunState.CondTrue;
                step.FireChain.BranchDimmed = false;
                if (condition && AutoExpandTakenBranch) step.BranchesExpanded = true;
            }
        }
        RootChain.BranchDimmed = false;
        Visit(RootChain);
        HasAnyRunState = byId.Values.Any(state => state.State != NodeRunState.None);
    }

    private static void ResetRunStatesRecursive(StepChainViewModel chain)
    {
        chain.BranchDimmed = false;
        foreach (var step in chain.Steps)
        {
            step.RunState = NodeRunState.None;
            step.RunStateNote = "";
            ResetRunStatesRecursive(step.TrueChain);
            ResetRunStatesRecursive(step.FalseChain);
            ResetRunStatesRecursive(step.FireChain);
        }
    }

    /// <summary>按模型在编辑器树中定位节点（武装中的定时器/电子狗/日志触发器行的「定位」按钮用）：
    /// 找到则跳转展开；找不到（实例挂载自其他方案/旧配置，模型引用已不在当前流程树）弹窗说明并记日志，不静默。</summary>
    internal void LocateStep(StartupStep step)
    {
        var vm = FindStepVm(RootChain, step);
        if (vm != null)
        {
            RevealStepInEditor(vm);
            return;
        }
        // 运行实例的节点模型不在当前流程树里：挂载自切换方案前的旧流程、或流程配置被修改/恢复过。
        // 这不是异常（实例仍可正常触发/取消），但必须告诉用户为什么没跳转，不能静默无事发生
        var title = StartupFlowRunner.DisplayName(step, 0);
        _mainVm.AddLog($"[槲寄生] 定位失败：实例「{title}」的节点不在当前启动流程中（可能挂载自其他方案或修改前的旧配置）");
        MessageBox.Show(
            Application.Current.MainWindow,
            $"运行实例「{title}」不在当前启动流程中，无法定位。\n\n它可能挂载自切换到其他方案前的流程、或流程配置被修改/恢复之前的版本；实例本身仍在正常运行。\n可在列表中用「✕ 取消」撤下它，或从当前流程重新执行以挂载新实例。",
            "无法定位", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// 「进入任务中心执行」节点的移交实现（R4.9 §6）：能力预检（VM 层提前提示）→ 宿主权威受理
    /// （RegisterHandoffAsync：台账 → 快照辅助判定（三轮 B1 起在宿主内，VM 不预拒）→ 预检 → 受理落盘）→ 回执映射。
    /// 监控端绕过 VM 的直接调用由宿主服务边界再次拦截（§6.2 双保险）。
    /// </summary>
    private async Task<StartupHandoffResult> EnterTaskCenterAsync(StartupHandoffRequest request, CancellationToken ct)
    {
        // 进入任务中心后把模式选择交给用户；默认基础模式，不把启动中心节点静默绑定到高级编排。
        SelectedTabIndex = 1;
        TaskCenterModeIndex = 0;
        // 流程图是独立窗口；仅切 Tab 不会把它从前台移走，导致用户误以为任务中心没有打开。
        // 进入节点后先隐藏流程图，再把主窗口置前；即使后续受理被 Unknown 拒绝，用户仍能在任务中心处理。
        _flowChartWindow?.Hide();
        Application.Current.MainWindow?.Activate();
        if (!_mainVm.IsExecutorMode)
            return StartupHandoffResult.Rejected(HandoffReasonCodes.NoCapability,
                "当前为监控端（无本地 BGI 执行能力），不能受理任务中心移交");
        // 三轮 B1：快照辅助判定不在 VM 层预拒（会遮蔽台账 AlreadyAccepted）——由宿主在台账查询之后权威执行
        try
        {
            var reg = await _mainVm.TaskCenterHost.RegisterHandoffAsync(request, ct);
            if (reg.Outcome == HandoffOutcome.Rejected)
                TaskCenter.ShowInlineActionFeedback("启动中心移交未受理：" + reg.Reason, isError: true);
            return new StartupHandoffResult(reg.Outcome, reg.RunId, reg.Reason, reg.ReasonCode,
                reg.Outcome == HandoffOutcome.Rejected && reg.ReasonCode is not HandoffReasonCodes.ConfigMissing);
        }
        catch (OperationCanceledException)
        {
            throw; // 取消语义原样上传（启动链 CTS 仅覆盖受理点之前）
        }
        catch (Exception ex)
        {
            _mainVm.AddLog($"[槲寄生] 任务中心移交受理异常：{ex.Message}");
            return StartupHandoffResult.Rejected(HandoffReasonCodes.HandoffError,
                $"移交受理异常：{ex.Message}（受理事实未决，终止本次启动链）");
        }
    }

    // 快照辅助判定（§6.1）已移入宿主 TaskCenterHost.SnapshotPrecheck（三轮 B1：台账优先，VM 不预拒）。

    /// <summary>计划出现键的日程日材料（R4.9 §2 + 三轮 重要6：固定文化，不受系统日历/区域影响；
    /// 定时触发取计划触发时刻的日期，电子狗/日志取事件发生时刻的日期——同日重复触发按同一计划出现去重，保守口径）。</summary>
    internal static string OccurrenceDate(DateTime at) => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>「进入任务中心执行」节点编辑器的目标流程候选（宿主 ListFlows 的 Ready 条目；选中移交节点时刷新）。</summary>
    public ObservableCollection<TaskCenterFlowChoiceItem> TaskCenterFlowChoices { get; } = [];

    /// <summary>刷新目标流程候选（R4.9 §5：仅选择体验，执行时宿主权威校验）。
    /// 三轮 阻断2：增量更新（不清空重建）——先补缺失项（含保留项）再移除失效项，当前选中身份全程有匹配项，
    /// 杜绝 ComboBox TwoWay 绑定在刷新瞬间失配把 null 回写配置；目标缺失/隔离保留原 ID 显示「不可用」，不自动改选。</summary>
    internal void RefreshTaskCenterFlowChoices(string? currentFlowId)
    {
        List<TaskCenterFlowChoiceItem> target;
        try
        {
            var entries = IsRemoteMode
                ? TaskCenter.Flows.Select(flow => (flow.WorkflowId, flow.Name, !flow.IsQuarantined)).ToList()
                : _mainVm.TaskCenterHost.ListFlows()
                    .Select(e => (e.WorkflowId, e.Name, e.Status == WorkflowFileStatus.Ready)).ToList();
            target = BuildFlowChoiceList(entries, currentFlowId);
        }
        catch (Exception ex)
        {
            _mainVm.AddLog($"[槲寄生] 任务中心流程候选刷新失败：{ex.Message}（保留既有候选与配置不变）");
            return;
        }
        // 增量应用：先补缺失项（选中身份不失配）；同 ID 原位更新 Display（对象身份保留，四轮 重要2）；再移除失效项
        foreach (var item in target)
        {
            var existing = TaskCenterFlowChoices.FirstOrDefault(c => c.WorkflowId == item.WorkflowId);
            if (existing is null)
                TaskCenterFlowChoices.Add(item);
            else if (existing.Display != item.Display)
                existing.Display = item.Display;
        }
        for (var i = TaskCenterFlowChoices.Count - 1; i >= 0; i--)
        {
            if (!target.Any(c => c.WorkflowId == TaskCenterFlowChoices[i].WorkflowId))
                TaskCenterFlowChoices.RemoveAt(i);
        }
    }

    /// <summary>构建目标流程候选列表（internal static 便于夹具直测）：Ready 条目按目录序；
    /// 当前配置目标缺失/隔离时末尾追加保留原 ID 的「不可用」项（不自动改选）；空目标不追加。</summary>
    internal static List<TaskCenterFlowChoiceItem> BuildFlowChoiceList(
        IReadOnlyList<(string WorkflowId, string Name, bool Ready)> entries, string? currentFlowId)
    {
        var list = entries.Where(e => e.Item3)
            .Select(e => new TaskCenterFlowChoiceItem(e.WorkflowId, e.Name)).ToList();
        if (!string.IsNullOrWhiteSpace(currentFlowId)
            && !list.Any(c => c.WorkflowId == currentFlowId))
            list.Add(new TaskCenterFlowChoiceItem(currentFlowId, $"⚠ {currentFlowId}（不可用：目标缺失或已隔离）"));
        return list;
    }

    /// <summary>
    /// 「人工确认」节点的弹窗实现（Runner 注入的委托）。回 UI 线程弹模态窗，
    /// 返回 (走向, 判断依据)。弹窗期间流程挂起等待；用户取消整个流程需先关掉弹窗。
    /// </summary>
    private async Task<(bool passed, string desc)> ConfirmHandlerAsync(StartupStep step, CancellationToken ct)
    {
        var result = await Application.Current.Dispatcher.InvokeAsync(
            () => ConfirmStepWindow.ShowConfirm(step, Application.Current.MainWindow, ct));
        ct.ThrowIfCancellationRequested();
        return result;
    }

    // ================= 定时触发器（武装中的定时器列表） =================

    /// <summary>当前定时中的触发器（运行态，不持久化；助手重启后需流程重跑才会重新挂载）。</summary>
    internal ObservableCollection<ArmedTimerViewModel> ArmedTimersMutable { get; } = [];

    /// <summary>**只读视图**（XAML/外部消费者）；变更只允许经宿主生命周期入口（挂载/取消/`RevokeAllArmedTriggers`）。</summary>
    public ReadOnlyObservableCollection<ArmedTimerViewModel> ArmedTimers { get; }

    /// <summary>台账条目中登记的撤销入口文本（实际撤销在各列表的「取消」按钮）。</summary>
    internal const string RevokeEntryText = "流程视图「已挂载触发器」列表的「取消」按钮（或 RevokeAllArmedTriggers / 流程整体撤下）";

    /// <summary>
    /// **R5.5 统一后台触发器台账**（机制五a：所有权／挂载时刻／意图／撤销入口；可查可撤）。
    /// **语义＝挂载投影**：台账本身不撤销（撤销走宿主取消入口），集合移除后条目随之消失。
    /// **进程级**：与 `TriggerScope.ProcessEphemeral` 一致——进程退出后台账为空且无残留挂载。
    /// </summary>
    public BackgroundTriggerLedger TriggerLedger { get; } = new();

    private readonly ArmedTriggerLedgerSync _timerLedgerSync;
    private readonly ArmedTriggerLedgerSync _watchdogLedgerSync;
    private readonly ArmedTriggerLedgerSync _logLedgerSync;

    /// <summary>
    /// **程序化撤销入口（会诊整改：真撤销，不是只清台账）**：逐个走既有取消入口（各自 `Cancel*` ⇒ 取消 CTS/退订日志
    /// ⇒ 集合移除 ⇒ 台账条目随之消失）。可在任意线程调用（内部经 `RunOnUi` 归到 UI 线程）。
    /// </summary>
    public void RevokeAllArmedTriggers()
    {
        // 会诊整改：**快照与取消同处 UI 串行边界**（并发挂载/自动收场下不漏项、不跨线程读集合）；
        // 单项取消异常**隔离**并如实报告（失败项记日志；日志本身异常不在隔离范围内，未另行保证）。
        RunOnUi(() =>
        {
            var failures = 0;
            foreach (var timer in ArmedTimersMutable.ToList())
            {
                try { CancelTimer(timer); }
                catch (Exception ex) { failures++; _mainVm.AddLog($"[槲寄生] 撤销定时触发器「{timer.Title}」失败：{ex.Message}"); }
            }
            foreach (var dog in ArmedWatchdogsMutable.ToList())
            {
                try { CancelWatchdog(dog); }
                catch (Exception ex) { failures++; _mainVm.AddLog($"[槲寄生] 撤销电子狗「{dog.Title}」失败：{ex.Message}"); }
            }
            foreach (var trig in ArmedLogTriggersMutable.ToList())
            {
                try { CancelLogTrigger(trig); }
                catch (Exception ex) { failures++; _mainVm.AddLog($"[槲寄生] 撤销日志触发器「{trig.Title}」失败：{ex.Message}"); }
            }
            _mainVm.AddLog(failures == 0
                ? "[槲寄生] 已撤销全部后台触发器（台账随集合同步清空）"
                : $"[槲寄生] 后台触发器撤销完成，其中 {failures} 项失败（详见上方日志；台账仅反映实际撤下的项）");
        });
    }

    /// <summary>
    /// 所有权引用：启动中心临时触发器**没有运行台账身份**（`StartupFlowConfig` 无 runId），
    /// 故如实登记为「启动链（进程级）＋节点身份」——**不得**写成 task-center 触发出身身份（那是另一类所有者）。
    /// </summary>
    internal static string OwnerRefOf(StartupStep? step)
        => "startup-chain(process)/step:" + (step?.Id ?? "unknown");

    /// <summary>意图（人类可读：盯什么／成立时执行什么／是否循环——与挂载日志同口径）。</summary>
    private static string IntentOfArmed(string kind, StartupStep step) => kind switch
    {
        "timer" => $"到点({step.TriggerTime})执行「到点执行」链（{step.FireSteps.Count} 节点{(step.RepeatDaily ? "，每天重复" : "")}）",
        "watchdog" => step.FireSteps.Count == 0
            ? $"盯「{WatchdogIntentDesc(step)}」，仅显示状态，不执行触发动作"
            : $"盯「{WatchdogIntentDesc(step)}」成立时执行「触发执行」链（{step.FireSteps.Count} 节点，{(step.WatchRepeat ? "触发后继续循环" : "触发后停止")}）",
        "log" => $"本机 BGI 新日志出现「{step.LogKeyword}」时执行「触发执行」链（{step.FireSteps.Count} 节点，{(step.WatchRepeat ? "循环触发" : "触发一次后停止")}）",
        _ => "未知触发器",
    };

    private static string WatchdogIntentDesc(StartupStep step) => step.WatchKind switch
    {
        StartupStepKinds.BgiRunning => $"BGI 进程{(step.ExpectRunning ? "在跑" : "不在")}",
        StartupStepKinds.GameRunning => $"游戏进程{(step.ExpectRunning ? "在跑" : "不在")}",
        StartupStepKinds.ProcessRunning => $"进程 {step.ProcessName} {(step.ExpectRunning ? "存在" : "不存在")}",
        StartupStepKinds.BgiTaskRunning => step.ExpectRunning ? "BGI 有任务在跑" : "BGI 空闲",
        StartupStepKinds.BgiTaskName => $"当前任务名{(step.ExpectRunning ? "包含" : "不包含")}「{step.TaskName}」",
        _ => step.WatchKind,
    };
    public bool HasArmedTimers => IsRemoteMode ? RemoteTimerRows.Count > 0 : ArmedTimersMutable.Count > 0;

    /// <summary>定时触发器节点执行到此：校验参数后挂载定时器（Runner 注入的委托）。</summary>
    private void ArmTimer(StartupStep step, StartupSourceIntent? source)
    {
        if (!TimeOnly.TryParse(step.TriggerTime, out var t))
        {
            _mainVm.AddLog($"[槲寄生] 定时触发器时间格式无效（{step.TriggerTime}），未挂载");
            return;
        }
        var fireAt = NextOccurrence(t);
        var timer = new ArmedTimerViewModel(step, fireAt, this, source);
        RunOnUi(() => ArmedTimersMutable.Add(timer));
        _mainVm.AddLog($"[槲寄生] 定时触发器「{StartupFlowRunner.DisplayName(step, 0)}」已挂载：{fireAt:MM-dd HH:mm} 触发「到点执行」链（{step.FireSteps.Count} 个节点{(step.RepeatDaily ? "，每天重复" : "" )}）");
        _ = RunTimerAsync(timer);
    }

    /// <summary>某触发器节点当前是否有挂载实例（跳转防重复挂载用；在 UI 线程读集合）。</summary>
    private bool IsTriggerArmed(string stepId)
    {
        var armed = false;
        RunOnUi(() => armed = ArmedTimersMutable.Any(t => t.Step.Id == stepId)
            || ArmedWatchdogsMutable.Any(d => d.Step.Id == stepId)
            || ArmedLogTriggersMutable.Any(l => l.Step.Id == stepId));
        return armed;
    }

    /// <summary>今天的该时刻未到则今天，否则明天。</summary>
    private static DateTime NextOccurrence(TimeOnly t)
    {
        var now = DateTime.Now;
        var at = now.Date + t.ToTimeSpan();
        return at > now ? at : at.AddDays(1);
    }

    private async Task CaptureConfiguredSourceAsync(StartupSourceIntent source)
    {
        if (_configTransferPaused) return;
        if (Interlocked.Exchange(ref _automaticCaptureBusy, 1) != 0) return;
        try { await source.GetOrCheckAsync(RefreshStartupSourceAsync, false, CancellationToken.None); }
        catch (Exception ex) { _mainVm.AddLog("[槲寄生] 自动启动来源尚未确认：" + ex.Message); }
        finally { Volatile.Write(ref _automaticCaptureBusy, 0); }
    }

    private async Task<WorkflowStopAuthorityRecord?> RefreshStartupSourceAsync(StartupSourceIntent source, bool required, CancellationToken ct)
    {
        var authority = await StartupSourceRecovery.RefreshAsync(source,
            token => _mainVm.TaskCenterHost.RefreshStartupStopAuthorityAsync(source, required, token), ct,
            message => RunOnUi(() =>
            {
                StatusText = message;
                _mainVm.AddLog("[槲寄生] " + message);
            }));
        // 模式切换或明确全停后，旧的在途查询也不能回写来源基线。
        if (source.Revoked) throw new OperationCanceledException("来源已撤销，忽略在途授权结果", ct);
        if (_config.Enabled && authority is not null && source.IntentId == _currentExplicitSourceId
            && _config.AutomaticStopAuthority != authority)
        {
            var old = _config.AutomaticStopAuthority;
            try { _config.AutomaticStopAuthority = authority; _store.SaveConfirmed(_config); }
            catch { _config.AutomaticStopAuthority = old; _automaticSaveFailed = true; throw; }
        }
        return authority;
    }

    private async Task CheckSourceAsync(StartupSourceIntent? source, CancellationToken ct)
    {
        if (source is null) throw new OperationCanceledException("挂载来源缺失；需要明确重新挂载", ct);
        try { await source.GetOrCheckAsync(RefreshStartupSourceAsync, false, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { throw new OperationCanceledException("来源已撤销或不可确认，停止旧触发器", ex, ct); }
    }

    private async Task DelayWithSourceAsync(TimeSpan delay, StartupSourceIntent? source, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + (delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
        do
        {
            await CheckSourceAsync(source, ct);
            var remaining = until - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            await Task.Delay(remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2), ct);
        } while (true);
        await CheckSourceAsync(source, ct);
    }

    private async Task<ArmedLogTriggerViewModel.HitRecord> ReadLogHitWithSourceAsync(ArmedLogTriggerViewModel trig)
    {
        var pending = trig.Hits.ReadAsync(trig.Cts.Token).AsTask();
        while (true)
        {
            await CheckSourceAsync(trig.SourceIntent, trig.Cts.Token);
            if (await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(2), trig.Cts.Token)) == pending)
                return await pending;
            trig.Cts.Token.ThrowIfCancellationRequested();
        }
    }

    private async Task RunTimerAsync(ArmedTimerViewModel timer)
    {
        // 先让主链完成「已挂载」回报；独立循环随后核来源，失败时再覆盖为真实失败态。
        await Task.Yield();
        try
        {
            await DelayWithSourceAsync(timer.NextFireAt - DateTime.Now, timer.SourceIntent, timer.Cts.Token);

            // 执行期间仍在集合中，关闭/取消/全停必须能取消它，不能丢失在途触发器。
            var step = timer.Step;
            _mainVm.AddLog($"[槲寄生] 定时触发器「{StartupFlowRunner.DisplayName(step, 0)}」到点（{DateTime.Now:HH:mm}），开始执行「到点执行」链");
            OnNodeStateReported(step, NodeRunState.Running, null);
            await _runner.RunAsync(step.FireSteps.ToList(), timer.Cts.Token, new StartupTriggerInfo(StartupStepKinds.TimerTrigger, step.Id, OccurrenceDate(timer.NextFireAt)) { SourceIntent = timer.SourceIntent }); // 三轮 重要6：计划触发日（跨零点阻塞不漂）
            OnNodeStateReported(step, NodeRunState.Success, $"已于 {DateTime.Now:HH:mm} 触发");
            RunOnUi(() => ArmedTimersMutable.Remove(timer));

            // 每天重复：本轮跑完后重新挂载到明天的同一时刻（取消语义不走到这里）
            if (step.RepeatDaily && TimeOnly.TryParse(step.TriggerTime, out var t))
            {
                var fireAt = NextOccurrence(t);
                _mainVm.AddLog($"[槲寄生] 定时触发器「{timer.Title}」已按「每天重复」重新挂载：{fireAt:MM-dd HH:mm}");
                RearmStoppedTimer(timer);
            }
        }
        catch (OperationCanceledException ex)
        {
            var canceledByUser = timer.Cts.IsCancellationRequested;
            var reason = ex.InnerException?.Message ?? ex.Message;
            OnNodeStateReported(timer.Step, canceledByUser ? NodeRunState.Skipped : NodeRunState.Failed,
                canceledByUser ? "已取消" : reason);
            _mainVm.AddLog(canceledByUser
                ? $"[槲寄生] 定时触发器「{timer.Title}」已取消"
                : $"[槲寄生] 定时触发器「{timer.Title}」来源校验未通过，已撤下：{reason}");
            CancelTimer(timer);
            if (!canceledByUser && timer.SourceIntent?.StoppedByUser == true)
                RearmStoppedTimer(timer);
        }
        catch (Exception ex)
        {
            OnNodeStateReported(timer.Step, NodeRunState.Failed, ex.Message);
            _mainVm.AddLog($"[槲寄生] 定时触发器「{timer.Title}」执行异常：{ex.Message}");
            CancelTimer(timer);
        }
    }

    /// <summary>取消一个定时中的触发器（页面「取消」按钮）。</summary>
    internal void CancelTimer(ArmedTimerViewModel timer)
    {
        // 会诊整改：**先取消**（集合通知订阅方抛错不得跳过取消），再移除并在 finally 按集合**重建投影**
        // （通知异常导致同步漏更新时，投影仍与集合一致）。
        timer.Cts.Cancel();
        RunOnUi(() =>
        {
            try { ArmedTimersMutable.Remove(timer); }
            catch (Exception ex) { _mainVm.AddLog($"[槲寄生] 移除定时触发器「{timer.Title}」时集合通知出错：{ex.Message}"); }
            finally { _timerLedgerSync.ResetTo(ArmedTimersMutable.Cast<object>().ToList()); }
        });
    }

    // ================= 电子狗（盯梢中的循环检测列表） =================

    /// <summary>当前盯梢中的电子狗（运行态，不持久化；助手重启后需流程重跑才会重新挂载）。</summary>
    internal ObservableCollection<ArmedWatchdogViewModel> ArmedWatchdogsMutable { get; } = [];

    /// <summary>**只读视图**（见 ArmedTimersMutable 同口径）。</summary>
    public ReadOnlyObservableCollection<ArmedWatchdogViewModel> ArmedWatchdogs { get; }

    public bool HasArmedWatchdogs => IsRemoteMode ? RemoteWatchdogRows.Count > 0 : ArmedWatchdogsMutable.Count > 0;

    /// <summary>电子狗节点执行到此：校验参数后挂载循环检测（Runner 注入的委托）。</summary>
    private void ArmWatchdog(StartupStep step, StartupSourceIntent? source)
    {
        var interval = Math.Max(1, step.WatchIntervalSeconds);
        var dog = new ArmedWatchdogViewModel(step, interval, this, source?.ForWatchdog(step));
        RunOnUi(() => ArmedWatchdogsMutable.Add(dog));
        var action = dog.StatusOnly
            ? "仅显示状态，不执行触发动作（新增动作需撤下重挂）"
            : $"成立时执行「触发执行」链（{step.FireSteps.Count} 个节点，{(step.WatchRepeat ? "触发后继续循环" : "触发后停止")}）";
        _mainVm.AddLog($"[槲寄生] 电子狗「{StartupFlowRunner.DisplayName(step, 0)}」已挂载：每 {interval} 秒盯「{WatchKindDesc(step)}」，{action}，防抖复核 {Math.Clamp(step.WatchConfirmSeconds, 1, 60)}s×{Math.Clamp(step.WatchConfirmTimes, 1, 10)}");
        _ = RunWatchdogAsync(dog);
    }

    /// <summary>被盯条件的人类可读描述（挂载日志、卡片摘要与列表状态行共用口径）。</summary>
    internal static string WatchKindDesc(StartupStep step) => step.WatchKind switch
    {
        StartupStepKinds.BgiRunning => $"BGI 进程{(step.ExpectRunning ? "在跑" : "不在")}",
        StartupStepKinds.GameRunning => $"游戏进程{(step.ExpectRunning ? "在跑" : "不在")}",
        StartupStepKinds.ProcessRunning => $"进程 {step.ProcessName} {(step.ExpectRunning ? "存在" : "不存在")}",
        StartupStepKinds.BgiTaskRunning => step.ExpectRunning ? "BGI 有任务在跑" : "BGI 空闲",
        StartupStepKinds.BgiTaskName => $"当前任务名{(step.ExpectRunning ? "包含" : "不包含")}「{step.TaskName}」",
        _ => step.WatchKind,
    };

    /// <summary>把电子狗节点的扁平参数拼成一个临时条件节点，复用 Runner 的条件求值（与流程内条件节点同一判断口径）。</summary>
    private static StartupStep BuildWatchCondition(StartupStep step) => new()
    {
        Kind = step.WatchKind,
        ExpectRunning = step.ExpectRunning,
        ProcessName = step.ProcessName,
        TaskName = step.TaskName,
        StatusSource = step.StatusSource,
        StatusTargetOrder = step.StatusTargetOrder,
        StatusTargetUser = step.StatusTargetUser,
        TimeStart = step.TimeStart,
        TimeEnd = step.TimeEnd,
        Weekdays = [.. step.Weekdays],
    };

    /// <summary>
    /// 电子狗循环：每 interval 秒求值一次被盯条件，确认成立的边沿（不成立→成立）触发执行 FireSteps。
    /// 防抖（节点可配，WatchConfirmSeconds×WatchConfirmTimes，默认 1s×1）：发现与已确认状态不同的读数时，
    /// 按配置间隔复核 N 轮，全部一致为新状态才认定翻转（两个方向都防抖）；任一轮回到原状态或快照缺失
    /// 都放弃本次翻转、保持原状态——确认窗口不随检测间隔放大，
    /// 防 BGI 任务切换间隙的中间态造成假触发/假复位。
    /// 容错：快照缺失（BGI 未连接/未上报）的轮次按「未知」处理——不翻转、保持原状态，
    /// 避免断连-重连被误判成一次边沿；触发链执行异常只记日志，狗继续盯。
    /// 基线按「不成立」起算：挂载时条件已成立，复核确认后触发一次（发现即触发）。
    /// </summary>
    private async Task RunWatchdogAsync(ArmedWatchdogViewModel dog)
    {
        await Task.Yield();
        var step = dog.Step;
        var confirmSeconds = Math.Clamp(step.WatchConfirmSeconds, 1, 60);
        var confirmTimes = Math.Clamp(step.WatchConfirmTimes, 1, 10);
        var confirmed = false; // 已确认状态
        try
        {
            while (!dog.Cts.Token.IsCancellationRequested)
            {
                await DelayWithSourceAsync(TimeSpan.FromSeconds(dog.IntervalSeconds), dog.SourceIntent, dog.Cts.Token);

                var (reading, desc) = await ReadWatchdogAsync(step, dog.Cts.Token, dog.SourceIntent);
                if (reading == null)
                {
                    dog.NoteLastCheck($"{desc}，本轮不计");
                    continue;
                }
                if (reading == confirmed)
                {
                    dog.NoteLastCheck($"{desc}（状态未变）");
                    continue;
                }

                // 出现新状态：按节点配置复核 N 轮（不等下一轮间隔），全部一致才认定翻转
                dog.NoteLastCheck($"{desc}（新状态，{confirmSeconds}s×{confirmTimes} 复核）");
                var flipApproved = true;
                var flipDesc = desc;
                for (var i = 1; i <= confirmTimes; i++)
                {
                    await DelayWithSourceAsync(TimeSpan.FromSeconds(confirmSeconds), dog.SourceIntent, dog.Cts.Token);
                    var (recheck, recheckDesc) = await ReadWatchdogAsync(step, dog.Cts.Token, dog.SourceIntent);
                    flipDesc = recheckDesc;
                    if (recheck == null)
                    {
                        dog.NoteLastCheck($"{recheckDesc}，复核第 {i}/{confirmTimes} 轮无效，保持原状态");
                        flipApproved = false;
                        break;
                    }
                    if (recheck == confirmed)
                    {
                        dog.NoteLastCheck($"中间态抖动未确认（{desc} → 复核第 {i}/{confirmTimes} 轮：{recheckDesc}），保持原状态");
                        flipApproved = false;
                        break;
                    }
                }
                if (!flipApproved) continue;

                var rising = reading.Value && !confirmed; // 翻转方向：false→true 才是触发边沿
                confirmed = reading.Value;
                if (!rising)
                {
                    dog.NoteLastCheck($"{flipDesc}（复核一致，已确认翻转为不成立）");
                    continue;
                }

                if (dog.StatusOnly)
                {
                    dog.NoteLastCheck($"{flipDesc}（复核一致，条件成立；仅显示状态）");
                    _mainVm.AddLog($"[槲寄生] 电子狗「{dog.Title}」盯到了：{flipDesc}（仅监控，无触发动作）");
                    continue;
                }

                dog.NoteLastCheck($"{flipDesc}（复核一致，触发）");
                _mainVm.AddLog($"[槲寄生] 电子狗「{dog.Title}」盯到了：{flipDesc}，开始执行「触发执行」链");
                OnNodeStateReported(step, NodeRunState.Running, $"电子狗触发：{flipDesc}");
                try
                {
                    await _runner.RunAsync(step.FireSteps.ToList(), dog.Cts.Token, new StartupTriggerInfo(StartupStepKinds.Watchdog, step.Id, OccurrenceDate(DateTime.Now)) { SourceIntent = dog.SourceIntent }); // 事件确认时点日程日
                    OnNodeStateReported(step, NodeRunState.Success, $"电子狗于 {DateTime.Now:HH:mm:ss} 触发");
                }
                catch (OperationCanceledException)
                {
                    throw; // 取消语义原样上传（用户撤下狗时中断触发链）
                }
                catch (Exception ex)
                {
                    // 容错：触发链异常只记日志，狗继续盯（RunAsync 内部已逐节点容错，这里是兜底）
                    _mainVm.AddLog($"[槲寄生] 电子狗「{dog.Title}」的「触发执行」链执行异常：{ex.Message}（继续盯梢）");
                }

                if (!step.WatchRepeat)
                {
                    _mainVm.AddLog($"[槲寄生] 电子狗「{dog.Title}」设置为触发后停止，已自动撤下");
                    RunOnUi(() => ArmedWatchdogsMutable.Remove(dog));
                    return;
                }
            }
        }
        catch (OperationCanceledException ex)
        {
            var canceledByUser = dog.Cts.IsCancellationRequested
                || dog.SourceIntent?.StoppedByUser == true || dog.SourceIntent?.StoppedWithPlan == true;
            var reason = ex.InnerException?.Message ?? ex.Message;
            OnNodeStateReported(dog.Step, canceledByUser ? NodeRunState.Skipped : NodeRunState.Failed,
                canceledByUser ? "已取消" : reason);
            _mainVm.AddLog(canceledByUser
                ? $"[槲寄生] 电子狗「{dog.Title}」已取消"
                : $"[槲寄生] 电子狗「{dog.Title}」来源校验未通过，已撤下：{reason}");
            CancelWatchdog(dog);
        }
        catch (Exception ex)
        {
            // 循环本身出意外（理论上只剩此处兜底）：留痕并撤下，避免无声残留
            OnNodeStateReported(dog.Step, NodeRunState.Failed, ex.Message);
            _mainVm.AddLog($"[槲寄生] 电子狗「{dog.Title}」检测循环异常：{ex.Message}，已撤下");
            CancelWatchdog(dog);
        }
    }

    /// <summary>读取一轮被盯条件：reading=null 表示「未知」（依赖 BGI 快照的条件在快照缺失时）。
    /// 未知≠不成立——这是断连-重连不被误判成边沿的关键。</summary>
    private async Task<(bool? reading, string desc)> ReadWatchdogAsync(StartupStep step, CancellationToken ct,
        StartupSourceIntent? source = null)
    {
        ct.ThrowIfCancellationRequested();
        if (source?.AllowsCompletedBgiExit == true)
            return ReadAuxiliaryIdleWatchdog(source, _mainVm.LatestLocalStatus,
                _mainVm.TaskCenterHost.CanObserveCompletedBgiExit(source));
        var cond = BuildWatchCondition(step);
        if (step.StatusSource == StartupStatusSource.CurrentSession && _mainVm.LatestLocalStatus == null
            && cond.Kind is StartupStepKinds.BgiTaskRunning or StartupStepKinds.BgiTaskName)
            return (null, "BGI 状态快照缺失（未连接/未上报）");
        return await _runner.ReadConditionAsync(cond, ct);
    }

    internal static (bool? reading, string desc) ReadAuxiliaryIdleWatchdog(StartupSourceIntent source,
        ControlStatus? status, bool completedBgiExit)
    {
        if (source.Revoked) return (null, "电子狗来源已停止");
        if (completedBgiExit) return (true, "BGI 已按原计划完成并退出，当前无 BGI 进程，期望 空闲");
        if (status is null || !status.HasFreshTaskStatus(DateTimeOffset.UtcNow)
            || status.TaskStatusBgiEpoch != source.Authority?.Epoch)
            return (null, "BGI 任务状态未知或已过期，等待有效快照");
        return (!status.TaskRunning, status.TaskRunning ? "BGI 有任务在执行，期望 空闲" : "BGI 空闲，期望 空闲");
    }

    /// <summary>取消一个盯梢中的电子狗（页面「取消」按钮）。</summary>
    internal void CancelWatchdog(ArmedWatchdogViewModel dog)
    {
        dog.Cts.Cancel(); // 先取消（同 CancelTimer 口径：通知异常不跳过取消）
        RunOnUi(() =>
        {
            try { ArmedWatchdogsMutable.Remove(dog); }
            catch (Exception ex) { _mainVm.AddLog($"[槲寄生] 移除电子狗「{dog.Title}」时集合通知出错：{ex.Message}"); }
            finally { _watchdogLedgerSync.ResetTo(ArmedWatchdogsMutable.Cast<object>().ToList()); }
        });
    }

    // ================= 日志触发器（监听中的日志触发器列表） =================

    /// <summary>当前监听中的日志触发器（运行态，不持久化；助手重启后需流程重跑才会重新挂载）。</summary>
    internal ObservableCollection<ArmedLogTriggerViewModel> ArmedLogTriggersMutable { get; } = [];

    /// <summary>**只读视图**（见 ArmedTimersMutable 同口径）。</summary>
    public ReadOnlyObservableCollection<ArmedLogTriggerViewModel> ArmedLogTriggers { get; }

    public bool HasArmedLogTriggers => IsRemoteMode ? RemoteLogRows.Count > 0 : ArmedLogTriggersMutable.Count > 0;

    /// <summary>日志触发器节点执行到此：挂载日志监听（Runner 注入的委托）。
    /// 关键字与「触发后是否循环」在挂载时快照：挂载后再改节点参数不影响已挂载实例（撤下重挂生效），
    /// 也避免编辑器（UI 线程）与 tail 后台线程并发读写模型字段。</summary>
    private void ArmLogTrigger(StartupStep step, StartupSourceIntent? source)
    {
        if (_logTail == null)
        {
            _mainVm.AddLog($"[槲寄生] 日志触发器「{StartupFlowRunner.DisplayName(step, 0)}」的日志源不可用，未挂载");
            return;
        }
        // 纵深防御：空关键字会匹配每一行日志（Contains("") 恒真）形成触发风暴，Runner 已拦，这里再拦一道
        if (string.IsNullOrWhiteSpace(step.LogKeyword))
        {
            _mainVm.AddLog($"[槲寄生] 日志触发器「{StartupFlowRunner.DisplayName(step, 0)}」未填写日志关键字，未挂载");
            return;
        }
        var trig = new ArmedLogTriggerViewModel(step, this, source);
        // 先订阅再入列再启动循环：订阅在 tail 线程生效即刻可能来事件，
        // 但循环任务未起前事件只会在命中通道里攒着（容量 1，超出合并为最后一次），不会丢触发也不会并发执行
        _logTail.EntryReceived += trig.OnLogEntry;
        RunOnUi(() => ArmedLogTriggersMutable.Add(trig));
        _mainVm.AddLog($"[槲寄生] 日志触发器「{trig.Title}」已挂载：盯本机 BGI 新日志出现「{trig.Keyword}」，命中执行「触发执行」链（{step.FireSteps.Count} 个节点，{(trig.RepeatAfterFire ? "循环触发" : "触发一次后停止")}）；只盯挂载后的新日志");
        _ = RunLogTriggerAsync(trig);
    }

    /// <summary>
    /// 日志触发器循环（独立任务，一个触发器一个）：等命中信号 → 执行触发链 → 再回去等。
    /// 并发设计要点：
    /// - tail 后台线程的 OnLogEntry 只做「命中记录 TryWrite 入容量 1 通道」，O(1) 不阻塞日志管线；
    /// - 命中通道容量 1（DropOldest）：触发链执行期间的再次命中自动合并为最后一次（链跑完后立即再触发一轮），
    ///   关键字刷屏不会堆出无界积压，也保证「执行完触发动作后再循环」——同一触发器永远不会并发跑两条链；
    /// - 触发链异常只记日志，触发器继续盯（与电子狗同口径）；
    /// - 取消/自动撤下：先退订再 Cancel，退订后仍在飞的 OnLogEntry 因 CTS 已取消直接返回；
    ///   误写入一条命中记录也无害——通道未 Complete 不等于仍有消费者，循环已退出或下次 ReadAsync 立刻被 Cancel 打断。
    /// </summary>
    private async Task RunLogTriggerAsync(ArmedLogTriggerViewModel trig)
    {
        await Task.Yield();
        var step = trig.Step;
        var autoRemoved = false;
        try
        {
            while (true)
            {
                var hit = await ReadLogHitWithSourceAsync(trig); // 五轮 重1：记录与通知同通道，消费到的必为真实事件
                _mainVm.AddLog($"[槲寄生] 日志触发器「{trig.Title}」命中关键字「{trig.Keyword}」：{hit.Line}，开始执行「触发执行」链");
                OnNodeStateReported(step, NodeRunState.Running, $"日志触发：{hit.Line}");
                trig.NoteStatus($"已于 {DateTime.Now:HH:mm:ss} 触发，正在执行触发链…");
                try
                {
                    await _runner.RunAsync(step.FireSteps.ToList(), trig.Cts.Token, new StartupTriggerInfo(StartupStepKinds.LogTrigger, step.Id, OccurrenceDate(hit.OccurredAt)) { SourceIntent = trig.SourceIntent }); // 四轮 重要1：事件发生日（跨日排队不漂）
                    OnNodeStateReported(step, NodeRunState.Success, $"日志触发器于 {DateTime.Now:HH:mm:ss} 触发");
                }
                catch (OperationCanceledException)
                {
                    throw; // 取消语义原样上传（用户撤下时中断触发链）
                }
                catch (Exception ex)
                {
                    // 容错：触发链异常只记日志，触发器继续盯（RunAsync 内部已逐节点容错，这里是兜底）
                    _mainVm.AddLog($"[槲寄生] 日志触发器「{trig.Title}」的「触发执行」链执行异常：{ex.Message}（继续监听）");
                }

                if (!trig.RepeatAfterFire)
                {
                    _mainVm.AddLog($"[槲寄生] 日志触发器「{trig.Title}」设置为触发后停止，已自动撤下");
                    autoRemoved = true;
                    RunOnUi(() => ArmedLogTriggersMutable.Remove(trig));
                    return;
                }
                trig.NoteStatus($"上次触发 {DateTime.Now:HH:mm:ss}，继续监听中…");
            }
        }
        catch (OperationCanceledException ex)
        {
            var canceledByUser = trig.Cts.IsCancellationRequested
                || trig.SourceIntent?.StoppedByUser == true || trig.SourceIntent?.StoppedWithPlan == true;
            var reason = ex.InnerException?.Message ?? ex.Message;
            OnNodeStateReported(trig.Step, canceledByUser ? NodeRunState.Skipped : NodeRunState.Failed,
                canceledByUser ? "已取消" : reason);
            _mainVm.AddLog(canceledByUser
                ? $"[槲寄生] 日志触发器「{trig.Title}」已取消"
                : $"[槲寄生] 日志触发器「{trig.Title}」来源校验未通过，已撤下：{reason}");
        }
        catch (Exception ex)
        {
            // 循环本身出意外（理论上只剩此处兜底）：留痕并撤下，避免无声残留
            OnNodeStateReported(trig.Step, NodeRunState.Failed, ex.Message);
            _mainVm.AddLog($"[槲寄生] 日志触发器「{trig.Title}」监听循环异常：{ex.Message}，已撤下");
            RunOnUi(() => ArmedLogTriggersMutable.Remove(trig));
        }
        finally
        {
            // 统一退订出口（取消/异常/自动撤下都经过）；退订是幂等的
            if (_logTail != null) _logTail.EntryReceived -= trig.OnLogEntry;
            // 异常撤下时若列表里还有（非自动撤下路径已移除），兜底移除
            if (!autoRemoved) CancelLogTrigger(trig);
        }
    }

    /// <summary>取消一个监听中的日志触发器（页面「取消」按钮）：先退订再 Cancel，循环任务自行退出并清理。</summary>
    internal void CancelLogTrigger(ArmedLogTriggerViewModel trig)
    {
        if (_logTail != null) _logTail.EntryReceived -= trig.OnLogEntry; // 先退订
        trig.Cts.Cancel();                                              // 再取消（在飞触发链被取消，通知异常不跳过）
        RunOnUi(() =>
        {
            try { ArmedLogTriggersMutable.Remove(trig); }
            catch (Exception ex) { _mainVm.AddLog($"[槲寄生] 移除日志触发器「{trig.Title}」时集合通知出错：{ex.Message}"); }
            finally { _logLedgerSync.ResetTo(ArmedLogTriggersMutable.Cast<object>().ToList()); }
        });
    }

    /// <summary>弹窗只读展示一条子链的流程内容（定时器/电子狗行的「流程」按钮）。</summary>
    internal void ViewFlow(IReadOnlyList<StartupStep> steps, string title)
    {
        RunOnUi(() => FlowPreviewWindow.Show(IsRemoteMode ? title + " · " + _remoteTarget!.Label : title,
            steps, Application.Current.MainWindow));
    }

    /// <summary>ObservableCollection 的增删必须回 UI 线程（定时器回调可能在线程池线程上）。</summary>
    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.Invoke(action);
    }

    // ================= 方案管理（命名保存 / 恢复 / 导出导入整份启动设置） =================

    /// <summary>恢复前自动备份的固定方案名（每次恢复前覆盖刷新，防手滑）。</summary>
    private const string AutoBackupSchemeName = "恢复前自动备份";

    /// <summary>已保存的方案列表（按保存时间倒序展示）。</summary>
    public ObservableCollection<SchemeItemViewModel> Schemes { get; } = [];

    private string _schemeNameText = "";
    /// <summary>「保存方案」的名称输入。</summary>
    public string SchemeNameText
    {
        get => _schemeNameText;
        set => SetProperty(ref _schemeNameText, value);
    }

    private SchemeItemViewModel? _selectedScheme;
    /// <summary>方案下拉框当前选中的方案。</summary>
    public SchemeItemViewModel? SelectedScheme
    {
        get => _selectedScheme;
        set
        {
            if (SetProperty(ref _selectedScheme, value))
                OnPropertyChanged(nameof(HasSelectedScheme));
        }
    }

    public bool HasSelectedScheme => SelectedScheme != null;

    public RelayCommand SaveSchemeCommand => new(_ =>
    {
        var name = SchemeNameText.Trim();
        if (string.IsNullOrEmpty(name))
        {
            _mainVm.AddLog("[槲寄生] 请先给方案起个名字再保存");
            return;
        }
        var existing = Schemes.FirstOrDefault(s => s.Scheme.Name == name);
        if (existing != null)
        {
            // 同名覆盖更新
            existing.Scheme.SavedAt = DateTime.Now;
            existing.Scheme.Config = StartupFlowSchemeStore.Clone(_config);
            existing.RefreshDisplay();
            _mainVm.AddLog(IsRemoteMode
                ? $"[槲寄生] 已修改方案「{name}」，正在保存到执行端"
                : $"[槲寄生] 已覆盖更新方案「{name}」（{existing.Scheme.Config.Steps.Count} 个主流程节点）");
        }
        else
        {
            var scheme = new StartupFlowScheme
            {
                Name = name,
                SavedAt = DateTime.Now,
                Config = StartupFlowSchemeStore.Clone(_config),
            };
            Schemes.Insert(0, new SchemeItemViewModel(scheme));
            _mainVm.AddLog(IsRemoteMode
                ? $"[槲寄生] 已新增方案「{name}」，正在保存到执行端"
                : $"[槲寄生] 已保存方案「{name}」（{scheme.Config.Steps.Count} 个主流程节点）");
        }
        PersistSchemes();
        SchemeNameText = "";
    });

    public RelayCommand RestoreSchemeCommand => new(_ =>
    {
        var item = SelectedScheme;
        if (item == null) return;
        if (IsRunning)
        {
            _mainVm.AddLog("[槲寄生] 流程正在执行中，请先取消或等执行完再恢复方案");
            return;
        }

        // 恢复前自动备份当前配置（覆盖同名，始终只留最新一份）
        var backup = Schemes.FirstOrDefault(s => s.Scheme.Name == AutoBackupSchemeName);
        if (backup != null)
        {
            backup.Scheme.SavedAt = DateTime.Now;
            backup.Scheme.Config = StartupFlowSchemeStore.Clone(_config);
            backup.RefreshDisplay();
        }
        else
        {
            backup = new SchemeItemViewModel(new StartupFlowScheme
            {
                Name = AutoBackupSchemeName,
                SavedAt = DateTime.Now,
                Config = StartupFlowSchemeStore.Clone(_config),
            });
            Schemes.Add(backup);
        }

        ApplyConfig(StartupFlowSchemeStore.Clone(item.Scheme.Config));
        PersistSchemes();
        _mainVm.AddLog(IsRemoteMode
            ? $"[槲寄生] 已切换方案「{item.Scheme.Name}」，当前配置与恢复前备份正在保存到执行端"
            : $"[槲寄生] 已恢复方案「{item.Scheme.Name}」（保存于 {item.Scheme.SavedAt:MM-dd HH:mm}）；恢复前的配置已自动备份为「{AutoBackupSchemeName}」");
    });

    public RelayCommand DeleteSchemeCommand => new(_ =>
    {
        var item = SelectedScheme;
        if (item == null) return;
        Schemes.Remove(item);
        SelectedScheme = null;
        PersistSchemes();
        _mainVm.AddLog(IsRemoteMode
            ? $"[槲寄生] 已移除方案「{item.Scheme.Name}」，正在保存到执行端"
            : $"[槲寄生] 已删除方案「{item.Scheme.Name}」");
    });

    public RelayCommand ExportSchemeCommand => new(_ =>
    {
        var item = SelectedScheme;
        if (item == null) return; // 按钮已按 HasSelectedScheme 禁用，双保险
        try
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出启动中心方案",
                FileName = $"{item.Scheme.Name}.json",
                Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            };
            if (dlg.ShowDialog() != true) return;
            if (IsRemoteMode)
            {
                var dataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AssistantDataDirectory.Root));
                var destination = Path.GetFullPath(dlg.FileName);
                if (destination.StartsWith(dataRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("远程方案导出不能覆盖监控端本机数据目录");
            }
            StartupFlowSchemeStore.ExportScheme(item.Scheme, dlg.FileName);
            _mainVm.AddLog($"[槲寄生] 已导出方案「{item.Scheme.Name}」→ {dlg.FileName}");
        }
        catch (Exception ex)
        {
            _mainVm.AddLog($"[槲寄生] 方案导出失败: {ex.Message}");
        }
    });

    public RelayCommand ImportSchemeCommand => new(_ =>
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "导入启动中心方案",
                Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            };
            if (dlg.ShowDialog() != true) return;
            var imported = StartupFlowSchemeStore.ImportSchemes(dlg.FileName);
            if (imported.Count == 0)
            {
                _mainVm.AddLog($"[槲寄生] 导入失败：文件里没有可用的方案（{dlg.FileName}）");
                return;
            }
            // 只入方案库、不改动当前配置；要启用请走「恢复」（自带恢复前自动备份）。
            // 倒序逐个插到列表顶部，整批方案排在最前且保持文件内先后顺序。
            var existingNames = Schemes.Select(s => s.Scheme.Name).ToList();
            for (var i = imported.Count - 1; i >= 0; i--)
            {
                var scheme = imported[i];
                scheme.Name = StartupFlowSchemeStore.MakeImportedNameUnique(scheme.Name, existingNames, DateTime.Now);
                existingNames.Add(scheme.Name); // 同一文件里的重名方案也要互相错开
                Schemes.Insert(0, new SchemeItemViewModel(scheme));
            }
            PersistSchemes();
            _mainVm.AddLog(IsRemoteMode
                ? $"[槲寄生] 已读取 {imported.Count} 份方案，正在保存到执行端方案库"
                : $"[槲寄生] 已导入 {imported.Count} 份方案（只入方案库；要启用请选中后点「恢复」）");
        }
        catch (Exception ex)
        {
            _mainVm.AddLog($"[槲寄生] 方案导入失败（文件损坏或不是启动中心方案文件）: {ex.Message}");
        }
    });

    private void PersistSchemes()
    {
        if (_configTransferPaused) return;
        if (IsRemoteMode)
        {
            // 固定本次排队保存的内容，后续同名覆盖不能修改在途快照。
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<List<StartupFlowScheme>>(
                System.Text.Json.JsonSerializer.Serialize(Schemes.Select(s => s.Scheme).ToArray()))!;
            _remoteSchemeSaveTail = SaveRemoteSchemesAfterAsync(_remoteSchemeSaveTail, snapshot);
            return;
        }
        _schemeStore.SaveAll(Schemes.Select(s => s.Scheme).ToList());
    }

    /// <summary>
    /// 用一份配置原位替换当前配置（清空再填充 _config.Steps，不换引用——
    /// RootChain.ModelList 持有的正是这个列表），并重建 VM 树、立即落盘。
    /// </summary>
    private void ApplyConfig(StartupFlowConfig config, bool save = true)
    {
        var wasEnabled = _config.Enabled;
        SelectedStep = null;
        _config.Enabled = config.Enabled;
        _config.DelaySeconds = config.DelaySeconds;
        _config.AutoExpandBranch = config.AutoExpandBranch;
        _config.Steps.Clear();
        _config.Steps.AddRange(config.Steps);

        RootChain.Steps.Clear();
        foreach (var model in _config.Steps)
            RootChain.Steps.Add(new StartupStepViewModel(model, this, RootChain));

        OnPropertyChanged(nameof(FlowEnabled));
        OnPropertyChanged(nameof(DelaySecondsText));
        OnPropertyChanged(nameof(AutoExpandTakenBranch));
        OnPropertyChanged(nameof(HasSteps));
        if (save)
        {
            if (!IsRemoteMode && wasEnabled != _config.Enabled)
            {
                var enabled = _config.Enabled;
                _config.Enabled = wasEnabled;
                SetAutomaticStartupEnabled(enabled);
            }
            else SaveNow();
        }
    }

    internal (StartupFlowConfig Config, string? Revision) ReadRemoteStartupConfig()
    {
        if (_saveDebounce.IsEnabled)
            throw new InvalidOperationException("执行端启动中心仍有待保存编辑，请稍后刷新");
        var snapshot = _store.LoadChecked();
        snapshot.Config.AutomaticStopAuthority = null;
        snapshot.Config.AutomaticAuthorization = null;
        return snapshot;
    }

    internal string SaveRemoteStartupConfig(StartupFlowConfig config, string? expectedRevision)
    {
        if (IsRunning || _saveDebounce.IsEnabled)
            throw new StartupEditBusyException("执行端启动流程正在运行或仍有待保存编辑，请稍后重试");
        // 来源停止权威属于执行端，不接受远端快照中的旧票据。
        config.AutomaticStopAuthority = _config.AutomaticStopAuthority;
        config.AutomaticAuthorization = _config.AutomaticAuthorization;
        var enabledChanged = config.Enabled != _config.Enabled;
        StartupSourceIntent? explicitSource = null;
        if (enabledChanged)
        {
            explicitSource = config.Enabled
                ? (_mainVm.IsExecutorMode ? StartupSourceIntent.Explicit() : StartupSourceIntent.LocalOnlyExplicit()) : null;
            config.AutomaticAuthorization = explicitSource is { LocalOnly: false }
                ? StartupAutomaticAuthorization.FromExplicit(explicitSource) : null;
            config.AutomaticStopAuthority = null;
        }
        var revision = _store.SaveChecked(config, expectedRevision);
        _config.AutomaticAuthorization = config.AutomaticAuthorization;
        _config.AutomaticStopAuthority = config.AutomaticStopAuthority;
        ApplyConfig(config, save: false);
        if (enabledChanged)
        {
            UseConfiguredStartupSource(explicitSource);
            if (explicitSource is not null) _ = CaptureConfiguredSourceAsync(explicitSource);
        }
        return revision;
    }

    internal (List<StartupFlowScheme> Schemes, string? Revision) ReadRemoteSchemes()
        => _schemeStore.LoadChecked();

    internal string SaveRemoteSchemes(IReadOnlyList<StartupFlowScheme> schemes, string? expectedRevision)
    {
        var revision = _schemeStore.SaveAllChecked(schemes, expectedRevision);
        ReplaceSchemes(schemes);
        return revision;
    }

    private bool _configTransferPaused;
    internal void SetConfigTransferActive(bool active)
    {
        _configTransferPaused = active;
        if (active)
        {
            _saveDebounce.Stop();
            CancelStartupBgiCatalog();
        }
        else RefreshSelectedStartupBgiCatalog();
        TaskCenter.SetConfigTransferActive(active);
    }

    internal void EnsureConfigTransferIdle()
    {
        if (IsRemoteMode) return;
        if (IsRunning || ArmedTimersMutable.Count != 0 || ArmedWatchdogsMutable.Count != 0
            || ArmedLogTriggersMutable.Count != 0 || Volatile.Read(ref _automaticCaptureBusy) != 0)
            throw new InvalidOperationException("启动中心正在执行、挂载触发器或确认自动执行许可，暂不能导入设置");
        TaskCenter.EnsureConfigTransferIdle();
    }

    internal Dictionary<string, byte[]> ExportConfigTransferSnapshots() => new()
    {
        ["startup-flow.json"] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(_config),
        ["startup-flow-schemes.json"] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Schemes.Select(s => s.Scheme).ToList()),
    };

    internal void FlushConfigTransferEdits()
    {
        if (IsRemoteMode) return;
        if (_saveDebounce.IsEnabled) SaveNow();
        if (_automaticSaveFailed) throw new InvalidOperationException("启动中心设置尚未保存成功");
        TaskCenter.FlushConfigTransferEdits();
    }

    internal void ReloadConfigTransferSettings()
    {
        if (IsRemoteMode) return;
        EnsureConfigTransferIdle();
        _saveDebounce.Stop();
        var config = _store.LoadChecked().Config;
        var schemes = _schemeStore.LoadChecked().Schemes;
        _config.AutomaticAuthorization = config.AutomaticAuthorization;
        _config.AutomaticStopAuthority = config.AutomaticStopAuthority;
        UseConfiguredStartupSource(null);
        _automaticSaveFailed = false;
        ApplyConfig(config, save: false);
        ResetRunStates();
        ReplaceSchemes(schemes);
        TaskCenter.ReloadConfigTransferSettings();
        RefreshTaskCenterFlowChoices(null);
        OnPropertyChanged(nameof(AutoLaunchOnBoot));
        OnPropertyChanged(nameof(AutoLaunchOnBootModeIndex));
    }

    // ================= 保存 =================

    /// <summary>防抖保存（节点参数逐键编辑时走这里）。</summary>
    internal void RequestSave()
    {
        if (_configTransferPaused) return;
        if (IsRemoteMode && _remoteSaveFailed) return;
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    internal void SaveNow()
    {
        _saveDebounce.Stop();
        if (_configTransferPaused) return;
        if (IsRemoteMode) QueueRemoteConfigSave();
        else
        {
            try { _store.SaveConfirmed(_config); _automaticSaveFailed = false; }
            catch (Exception ex)
            {
                _automaticSaveFailed = true;
                StatusText = "启动流程保存失败：" + ex.Message;
                _mainVm.AddLog("[槲寄生] " + StatusText);
            }
        }
    }

    private void QueueRemoteConfigSave()
    {
        if (_remoteTarget is null || _remoteAbandoned) return;
        var config = StartupFlowSchemeStore.Clone(_config);
        if (!SupportsStartupBgiLaunchModes && RemoteCenterProtocol.ContainsBgiLaunchModes(config.Steps))
        {
            StatusText = UnsupportedStartupBgiLaunchModesMessage;
            MarkStartupSyncIssue("启动流程", StatusText);
            return;
        }
        if (!CanUseRegisters && ContainsRegisterNodes(config.Steps))
        {
            StatusText = "当前执行端不支持寄存器节点，未保存或执行；请使用支持寄存器的助手版本。";
            MarkStartupSyncIssue("启动流程", StatusText);
            return;
        }
        _remoteSaveTail = SaveRemoteConfigAfterAsync(_remoteSaveTail, config);
    }

    private async Task SaveRemoteConfigAfterAsync(Task previous, StartupFlowConfig config)
    {
        try
        {
            await previous;
            if (_remoteAbandoned || _remoteSaveFailed || _remoteTarget is null) return;
            if (!SupportsStartupBgiLaunchModes && RemoteCenterProtocol.ContainsBgiLaunchModes(config.Steps))
            {
                MarkStartupSyncIssue("启动流程", UnsupportedStartupBgiLaunchModesMessage);
                return;
            }
            var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget,
                "startup.save", config, _remoteRevision, flowEditVersion: 1);
            if (reply.Status != "ok" || string.IsNullOrEmpty(reply.Revision))
            {
                _remoteSaveFailed = true;
                StatusText = reply.Status == "unknown" ? "远程保存结果未知：" + reply.Message
                    : "远程保存失败：" + reply.Message;
                MarkStartupSyncIssue("启动流程", StatusText);
                return;
            }
            _remoteRevision = reply.Revision;
            _startupSavedState = StartupState(config);
            StatusText = "已保存到执行端「" + _remoteTarget.PlayerName + "」";
        }
        catch (Exception ex)
        {
            _remoteSaveFailed = true;
            StatusText = "远程保存结果未知：" + ex.Message;
            MarkStartupSyncIssue("启动流程", StatusText);
        }
    }

    private void SyncRemoteStartupPending()
    {
        if (_remoteTarget is null) return;
        // 共享回执也可能已被任务中心确认，内存标记不能永久滞留。
        _remoteStartupPending = _mainVm.PendingCenterOperation(_remoteTarget)?.Operation == "startup.run";
        OnPropertyChanged(nameof(IsNotRunning));
    }

    private async Task RunRemoteStartupAsync()
    {
        if (_remoteTarget is null) return;
        if (!SupportsStartupBgiLaunchModes && RemoteCenterProtocol.ContainsBgiLaunchModes(_config.Steps))
        {
            StatusText = UnsupportedStartupBgiLaunchModesMessage;
            return;
        }
        if (!CanUseRegisters && ContainsRegisterNodes(_config.Steps))
        {
            StatusText = "当前执行端不支持寄存器节点，未发送运行请求。";
            return;
        }
        try
        {
            await OnRemoteUiAsync(SyncRemoteStartupPending);
            if (_saveDebounce.IsEnabled) SaveNow();
            if (_remoteStartupStale || _remoteStartupPending || HasStartupSyncIssue
                || _mainVm.PendingCenterOperation(_remoteTarget) is not null)
            {
                await OnRemoteUiAsync(() => StatusText = StartupSyncMessage ?? "执行端运行状态未确认，已取消新的启动请求");
                return;
            }
            await Task.WhenAll(_remoteSaveTail, _remoteSchemeSaveTail, _remoteAutoLaunchSaveTail);
            if (_remoteSaveFailed || _remoteSchemeSaveFailed || _remoteAutoLaunchSaveFailed || HasStartupSyncIssue
                || !await TaskCenter.FlushRemoteAsync())
            {
                await OnRemoteUiAsync(() => StatusText = "执行端仍有未确认的保存结果，已取消启动");
                return;
            }
            if (!SupportsStartupBgiLaunchModes && RemoteCenterProtocol.ContainsBgiLaunchModes(_config.Steps))
            {
                await OnRemoteUiAsync(() => StatusText = UnsupportedStartupBgiLaunchModesMessage);
                return;
            }
            var requestId = Guid.NewGuid().ToString("N");
            _mainVm.RememberCenterOperation(_remoteTarget, requestId, "startup.run");
            await OnRemoteUiAsync(() =>
            {
                _remoteStartupPending = true;
                OnPropertyChanged(nameof(IsNotRunning));
            });
            var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget,
                "startup.run", requestId: requestId);
            if (reply.Status is "ok" or "rejected"
                && (string.IsNullOrEmpty(reply.OperationId) || reply.OperationId == requestId))
            {
                _mainVm.ClearCenterOperation(_remoteTarget, requestId);
                await OnRemoteUiAsync(() =>
                {
                    SyncRemoteStartupPending();
                });
            }
            if (reply.Status == "accepted" && reply.OperationId != requestId)
            {
                await OnRemoteUiAsync(() => StatusText =
                    "执行端启动受理身份不匹配；原请求仍在台账中，禁止重发");
                return;
            }
            await OnRemoteUiAsync(() => StatusText = reply.Message);
            if (reply.Status == "accepted")
            {
                await OnRemoteUiAsync(() => IsRunning = true);
                await RefreshRemoteStartupStatusAsync();
            }
        }
        catch (Exception ex)
        {
            await OnRemoteUiAsync(() => StatusText = "启动请求结果未确认：" + ex.Message);
        }
    }

    private async Task CancelRemoteStartupAsync()
    {
        if (_remoteTarget is null) return;
        var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget, "startup.cancel");
        StatusText = reply.Message;
    }

    private void QueueRemoteAutoLaunchSave()
    {
        if (_remoteTarget is null || _remoteAbandoned) return;
        var enabled = _remoteAutoLaunchOnBoot;
        var mode = _remoteAutoLaunchOnBootModeIndex;
        _remoteAutoLaunchSaveTail = SaveRemoteAutoLaunchAfterAsync(_remoteAutoLaunchSaveTail, enabled, mode);
    }

    private async Task SaveRemoteAutoLaunchAfterAsync(Task previous, bool enabled, int mode)
    {
        try
        {
            await previous;
            if (_remoteTarget is null || _remoteAbandoned || _remoteAutoLaunchSaveFailed) return;
            var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget, "startup.autoLaunch.save",
                new { enabled, modeIndex = mode }, _remoteAutoLaunchRevision);
            if (reply.Status != "ok" || string.IsNullOrWhiteSpace(reply.Revision))
            {
                _remoteAutoLaunchSaveFailed = true;
                StatusText = "远程开机自启动设置结果未确认：" + reply.Message;
                MarkStartupSyncIssue("开机启动", StatusText);
            }
            else
            {
                _remoteAutoLaunchRevision = reply.Revision;
                _autoLaunchSavedState = (enabled, mode);
            }
        }
        catch (Exception ex)
        {
            _remoteAutoLaunchSaveFailed = true;
            StatusText = "远程开机自启动设置结果未确认：" + ex.Message;
            MarkStartupSyncIssue("开机启动", StatusText);
        }
    }

    private async Task SaveRemoteSchemesAfterAsync(Task previous, IReadOnlyList<StartupFlowScheme> schemes)
    {
        try
        {
            if (_remoteTarget is null) return;
            await previous;
            if (_remoteAbandoned || _remoteSchemeSaveFailed) return;
            if (!SupportsStartupBgiLaunchModes && schemes.Any(s => RemoteCenterProtocol.ContainsBgiLaunchModes(s.Config.Steps)))
            {
                MarkStartupSyncIssue("方案库", UnsupportedStartupBgiLaunchModesMessage);
                return;
            }
            var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget,
                "startup.schemes.save", schemes, _remoteSchemesRevision, flowEditVersion: 1);
            if (reply.Status != "ok" || string.IsNullOrEmpty(reply.Revision))
            {
                _remoteSchemeSaveFailed = true;
                StatusText = "远程方案保存结果未确认：" + reply.Message;
                MarkStartupSyncIssue("方案库", StatusText);
            }
            else
            {
                _remoteSchemesRevision = reply.Revision;
                _schemesSavedState = System.Text.Json.JsonSerializer.Serialize(schemes);
                StatusText = "方案库已保存到执行端";
            }
        }
        catch (Exception ex)
        {
            _remoteSchemeSaveFailed = true;
            StatusText = "远程方案保存结果未确认：" + ex.Message;
            MarkStartupSyncIssue("方案库", StatusText);
        }
    }

    private async Task RefreshRemoteStartupStatusCoreAsync()
    {
        if (_remoteTarget is null) return;
        var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget, "startup.status");
        if (_remoteAbandoned || _remoteRefreshPaused) return;
        if (reply.Status != "ok" || string.IsNullOrEmpty(reply.PayloadJson))
        {
            await OnRemoteUiAsync(() =>
            {
                _remoteStartupStale = true;
                OnPropertyChanged(nameof(IsNotRunning));
                StatusText = "执行端状态未确认：" + reply.Message;
                Registers.Apply(new RegisterBankSnapshot { Error = StatusText });
                RenderUnifiedTriggerRows();
            });
            return;
        }
        try
        {
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<RemoteStartupStatusSnapshot>(
                reply.PayloadJson, new System.Text.Json.JsonSerializerOptions
                { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("执行端状态为空");
            await OnRemoteUiAsync(() =>
            {
                _remoteStartupStale = false;
                SyncRemoteStartupPending();
                IsRunning = snapshot.IsRunning;
                StatusText = snapshot.StatusText;
                _remoteSupportsRegisters = snapshot.Registers is not null;
                Registers.Apply(snapshot.Registers);
                RefreshRemoteTriggerRows(snapshot.Triggers);
                ApplyUnifiedTriggerSnapshot(snapshot.UnifiedTriggers, snapshot.Triggers);
                var selectedPromptId = SelectedRemotePrompt?.RuntimeId;
                RemotePrompts.Clear();
                foreach (var prompt in snapshot.Prompts.Concat(snapshot.TaskPrompts)) RemotePrompts.Add(prompt);
                SelectedRemotePrompt = RemotePrompts.FirstOrDefault(p => p.RuntimeId == selectedPromptId)
                    ?? RemotePrompts.FirstOrDefault();
                if (snapshot.NodeStates is not null) ApplyRemoteNodeRunStates(snapshot.NodeStates);
                OnPropertyChanged(nameof(IsNotRunning));
            });
            if (_mainVm.PendingCenterOperation(_remoteTarget) is { Operation: "startup.run" } pending)
            {
                await OnRemoteUiAsync(() =>
                {
                    _remoteStartupPending = true;
                    OnPropertyChanged(nameof(IsNotRunning));
                });
                var state = await _mainVm.RequestRemoteCenterAsync(_remoteTarget,
                    "operation.get", pending.Id);
                if (state.OperationId == pending.Id && state.Status is "ok" or "rejected")
                {
                    _mainVm.ClearCenterOperation(_remoteTarget, pending.Id);
                    await OnRemoteUiAsync(() =>
                    {
                        SyncRemoteStartupPending();
                        StatusText = state.Message;
                        OnPropertyChanged(nameof(IsNotRunning));
                    });
                }
                else await OnRemoteUiAsync(() =>
                    StatusText = "执行端启动请求仍未确认；不会自动重发。" + state.Message);
            }
        }
        catch (Exception ex)
        {
            await OnRemoteUiAsync(() =>
            {
                _remoteStartupStale = true;
                OnPropertyChanged(nameof(IsNotRunning));
                StatusText = "执行端状态格式无法确认：" + ex.Message;
                Registers.Apply(new RegisterBankSnapshot { Error = StatusText });
                RenderUnifiedTriggerRows();
            });
        }
    }

    private static Task OnRemoteUiAsync(Action update)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            update();
            return Task.CompletedTask;
        }
        return dispatcher.InvokeAsync(update).Task;
    }

    private void RefreshRemoteTriggerRows(IReadOnlyList<RemoteTriggerInfo> triggers)
    {
        if (!IsRemoteMode) return;
        SyncRemoteTriggerRows(RemoteTimerRows, triggers.Where(item => item.Kind == "timer"));
        SyncRemoteTriggerRows(RemoteWatchdogRows, triggers.Where(item => item.Kind == "watchdog"));
        SyncRemoteTriggerRows(RemoteLogRows, triggers.Where(item => item.Kind == "log"));
        OnPropertyChanged(nameof(HasArmedTimers));
        OnPropertyChanged(nameof(HasArmedWatchdogs));
        OnPropertyChanged(nameof(HasArmedLogTriggers));
    }

    private void SyncRemoteTriggerRows(ObservableCollection<RemoteTriggerRowViewModel> rows,
        IEnumerable<RemoteTriggerInfo> source)
    {
        var latest = source.DistinctBy(item => item.RuntimeId).ToArray();
        for (var index = 0; index < latest.Length; index++)
        {
            var item = latest[index];
            var oldIndex = -1;
            for (var candidate = index; candidate < rows.Count; candidate++)
                if (rows[candidate].RuntimeId == item.RuntimeId) { oldIndex = candidate; break; }
            if (oldIndex > index) rows.Move(oldIndex, index);
            else if (oldIndex < 0) rows.Insert(index, new RemoteTriggerRowViewModel(item, this));
            rows[index].Update(item);
        }
        while (rows.Count > latest.Length) rows.RemoveAt(rows.Count - 1);
    }

    internal async Task CancelRemoteTriggerAsync(string runtimeId)
    {
        if (_remoteTarget is null) return;
        var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget,
            "startup.trigger.cancel", runtimeId);
        await RefreshRemoteStartupStatusAsync();
        StatusText = reply.Message;
    }

    internal void LocateRemoteStep(string? stepId)
    {
        StartupStepViewModel? Find(StepChainViewModel chain)
        {
            foreach (var step in chain.Steps)
            {
                if (step.Model.Id == stepId) return step;
                var child = Find(step.TrueChain) ?? Find(step.FalseChain) ?? Find(step.FireChain);
                if (child is not null) return child;
            }
            return null;
        }
        if (stepId is not null && Find(RootChain) is { } found)
            RevealStepInEditor(found);
        else
            MessageBox.Show(Application.Current.MainWindow,
                "这个已挂载触发器属于执行端此前的方案或旧修订，当前流程树中找不到节点；触发器仍在执行端运行。",
                "无法定位", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    internal void StopRemoteRefresh()
    {
        if (IsRemoteMode) _flowChartWindow?.Close();
        _remoteRefreshPaused = true;
        CancelStartupBgiCatalog();
        _bgiStatusRefresh.Stop();
        TaskCenter.StopAutoRefresh();
    }

    private async Task ConfigureRemoteBgiPathAsync()
    {
        if (_remoteTarget is null) return;
        var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget, "task.bgiPath.get");
        if (reply.Status != "ok" || string.IsNullOrWhiteSpace(reply.Revision)
            || string.IsNullOrWhiteSpace(reply.PayloadJson))
        {
            TaskCenter.ShowInlineActionFeedback("执行端 BGI 路径读取失败：" + reply.Message, true);
            return;
        }
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(reply.PayloadJson);
            var current = json.RootElement.GetProperty("path").GetString() ?? "";
            var owner = Application.Current.MainWindow;
            if (owner is null) throw new InvalidOperationException("监控端窗口尚未就绪");
            var selected = RemoteProgramPickerWindow.ShowPicker(_mainVm, _remoteTarget, owner, current);
            if (selected is null) return;
            var saved = await _mainVm.RequestRemoteCenterAsync(_remoteTarget,
                "task.bgiPath.save", selected, reply.Revision);
            TaskCenter.ShowInlineActionFeedback(saved.Message, saved.Status != "ok");
        }
        catch (Exception ex)
        {
            TaskCenter.ShowInlineActionFeedback("执行端 BGI 路径设置失败：" + ex.Message, true);
        }
    }
    internal void ResumeRemoteRefresh()
    {
        if (!IsRemoteMode || _remoteAbandoned) return;
        _remoteRefreshPaused = false;
        _bgiStatusRefresh.Start();
        TaskCenter.StartAutoRefresh();
        RefreshSelectedStartupBgiCatalog();
    }

    internal async Task<string?> FlushRemoteWritesAsync()
    {
        if (!IsRemoteMode) return null;
        CancelStartupBgiCatalog(); // 返回/切换执行端时先撤销目录读取，再等待配置保存。
        if (_saveDebounce.IsEnabled) SaveNow();
        try { await Task.WhenAll(_remoteSaveTail, _remoteSchemeSaveTail, _remoteAutoLaunchSaveTail, _quickStartSave, _hideBgiSave); }
        catch (Exception ex) { return "远程保存结果未知：" + ex.Message; }
        if (_remoteSaveFailed || _remoteSchemeSaveFailed || _remoteAutoLaunchSaveFailed || HasStartupSyncIssue)
            return StartupSyncMessage ?? StatusText;
        if (!await TaskCenter.FlushRemoteAsync())
            return "任务中心仍有未保存草稿或执行端状态未确认，请先处理后再切换";
        return null;
    }

    internal async Task AbandonRemoteDraftAsync()
    {
        _remoteAbandoned = true;
        CancelStartupBgiCatalog();
        _saveDebounce.Stop();
        await TaskCenter.AbandonRemoteAsync();
        try { await Task.WhenAll(_remoteSaveTail, _remoteSchemeSaveTail, _remoteAutoLaunchSaveTail, _quickStartSave, _hideBgiSave); }
        catch { /* 已授权放弃草稿，未知在飞结果由随后执行端快照确认。 */ }
        StopRemoteRefresh();
    }

    private async Task AnswerRemotePromptAsync(bool yes)
    {
        if (_remoteTarget is null || SelectedRemotePrompt is not { } prompt) return;
        var reply = await _mainVm.RequestRemoteCenterAsync(_remoteTarget,
            prompt.Source == "taskCenter" ? "task.prompt.answer" : "startup.prompt.answer", new { runtimeId = prompt.RuntimeId, yes });
        StatusText = reply.Message;
        await RefreshRemoteStartupStatusAsync();
    }

    internal void Log(string message) => _mainVm.AddLog(message);
}

/// <summary>
/// 一条节点链（主流程或某个条件节点的是/否分支）的视图模型。
/// 持有模型列表与 VM 集合的双写同步；「＋ 添加节点」弹层状态与命令挂在链上，
/// 使主链与任意分支子链共用同一套交互。
/// </summary>
public sealed class StepChainViewModel : ViewModelBase
{
    private readonly MistletoeViewModel _owner;

    public StepChainViewModel(List<StartupStep> modelList, MistletoeViewModel owner,
        StartupStepViewModel? parentCondition, string branchName)
    {
        ModelList = modelList;
        _owner = owner;
        ParentCondition = parentCondition;
        BranchName = branchName;
        Steps = new ObservableCollection<StartupStepViewModel>(
            modelList.Select(s => new StartupStepViewModel(s, owner, this)));
        // 增删移动后联动刷新：空链提示（HasSteps）、结束流程链尾约束（HasEndFlow/HasNoEndFlow）
        Steps.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasSteps));
            OnPropertyChanged(nameof(HasEndFlow));
            OnPropertyChanged(nameof(HasNoEndFlow));
            owner.RequestRenumber();
        };
    }

    /// <summary>对应的模型列表（与 Steps 一一同步）。</summary>
    public List<StartupStep> ModelList { get; }

    /// <summary>宿主 VM（流程图订阅跳转连线变化用）。</summary>
    internal MistletoeViewModel Owner => _owner;

    public ObservableCollection<StartupStepViewModel> Steps { get; }

    /// <summary>所属条件节点（null = 主流程链）。环检测沿此链向上走。</summary>
    public StartupStepViewModel? ParentCondition { get; }

    /// <summary>链显示名（"主流程" / "「条件名」的是分支" 等，用于日志）。</summary>
    public string BranchName { get; }

    public bool HasSteps => Steps.Count > 0;

    /// <summary>链中已有链尾节点（结束流程 / 跳转：之后不能再加任何节点，也不能拖节点到它后面）。
    /// 名称沿用旧绑定，含义已扩到全部链尾节点。</summary>
    public bool HasEndFlow => HasTerminal;

    /// <summary>链中已有链尾节点（结束流程 / 跳转）。</summary>
    public bool HasTerminal => Steps.Any(s => StartupStepKinds.IsChainTerminal(s.Kind));

    /// <summary>「＋ 添加节点」按钮可用性绑定用（HasEndFlow 的反相，WPF 无内置反转转换器）。</summary>
    public bool HasNoEndFlow => !HasEndFlow;

    // ---- 执行路径可视化：未走到的分支整链灰显（运行态不持久化） ----

    private bool _branchDimmed;
    /// <summary>本链所属的条件判断走了另一条分支 → 整链灰显（一眼看出"这条路没走"）。</summary>
    public bool BranchDimmed
    {
        get => _branchDimmed;
        set => SetProperty(ref _branchDimmed, value);
    }

    // ---- 「＋ 添加节点」弹层（每条链各一份状态；目录转发宿主的，主链/分支链写法统一） ----

    public IReadOnlyList<StartupStepKinds.KindInfo> ConditionKinds => _owner.ConditionKinds;
    internal bool IsTriggerChain => ParentCondition is { } parent
        && (ReferenceEquals(this, parent.FireChain) || parent.OwnerChain.IsTriggerChain);

    private bool AllowsRoomSwitch => !IsTriggerChain;
    public IReadOnlyList<StartupStepKinds.KindInfo> ActionKinds => AllowsRoomSwitch ? _owner.ActionKinds
        : _owner.ActionKinds.Where(k => !StartupStepKinds.IsRoomAction(k.Key)).ToArray();

    internal void RefreshRoomActionAvailability()
    {
        OnPropertyChanged(nameof(ActionKinds));
        foreach (var step in Steps)
            foreach (var child in step.ActiveChildChains) child.RefreshRoomActionAvailability();
    }

    private bool _isAddPopupOpen;
    public bool IsAddPopupOpen
    {
        get => _isAddPopupOpen;
        set => SetProperty(ref _isAddPopupOpen, value);
    }

    public RelayCommand OpenAddPopupCommand => new(_ => IsAddPopupOpen = true);

    public RelayCommand AddStepCommand => new(p =>
    {
        if (p is not string kind || StartupStepKinds.IsRoomAction(kind) && !AllowsRoomSwitch) return;
        IsAddPopupOpen = false;
        // 链尾节点（结束流程 / 跳转）：链里已有它时不能再添加任何节点（新节点永远追加在尾，必然落在它后面成为死节点）
        if (HasTerminal)
        {
            var terminal = Steps.First(s => StartupStepKinds.IsChainTerminal(s.Kind));
            _owner.Log($"[槲寄生] 「{BranchName}」已以「{terminal.TypeName}」收尾，它是这条链的终点，之后不能再添加节点");
            return;
        }
        // 「进入任务中心执行」全树只能有一个：多个交接点会把任务序列的推进权搞冲突
        if (kind == StartupStepKinds.EnterTaskCenter && _owner.FindOtherTaskCenterHandoff() is { } existing)
        {
            _owner.Log($"[槲寄生] 启动流程中只能有一个任务中心移交节点（已有：「{existing.DisplayName}」），多个交接会冲突；如需调整位置，请删除后重新添加");
            return;
        }
        if (!_owner.CanUseRegisters && kind is (StartupStepKinds.SetRegister or StartupStepKinds.JudgeRegister))
        {
            _owner.ReportUnsupportedRegisters();
            _owner.Log("[槲寄生] 当前执行端不支持寄存器节点，未添加；请使用支持寄存器的助手版本。");
            return;
        }
        var model = StartupStepKinds.Create(kind);
        if (kind == StartupStepKinds.StartBgi && !_owner.SupportsStartupBgiLaunchModes)
            model.BgiLaunchMode = StartupBgiLaunchModes.Arguments;
        var vm = new StartupStepViewModel(model, _owner, this);
        ModelList.Add(model);
        Steps.Add(vm);
        _owner.ToggleSelectCommand.Execute(vm); // 新节点直接展开编辑器，引导填参数
        _owner.SaveNow();
        _owner.Log($"[槲寄生] 已在「{BranchName}」添加节点「{vm.DisplayName}」");
    });
}

/// <summary>
/// 启动流程节点的视图模型：包装 <see cref="StartupStep"/> 模型，
/// 所有属性写穿到模型并通知宿主防抖保存；Summary 为卡片上的参数摘要行。
/// 条件节点带 TrueChain/FalseChain 两条子链（递归树形结构）。
/// </summary>
/// <summary>「进入任务中心执行」节点目标流程下拉的候选项（WorkflowId=稳定身份；Display=展示名；目标缺失/隔离时 Display 带不可用标记但保留原身份）。</summary>
/// <summary>「进入任务中心执行」节点目标流程下拉的候选项（WorkflowId=稳定身份不可变；Display 可通知更新——
/// 四轮 重要2：同 ID 原位刷新显示（改名/可用性变化立即反映），对象身份保留使 ComboBox 选中不失配、配置不回写）。</summary>
public sealed class TaskCenterFlowChoiceItem : ViewModelBase
{
    public TaskCenterFlowChoiceItem(string workflowId, string display)
    {
        WorkflowId = workflowId;
        _display = display;
    }

    /// <summary>流程稳定身份（不可变）。</summary>
    public string WorkflowId { get; }

    private string _display;
    /// <summary>展示名（可用性变化/改名时原位更新并通知，闭合态与展开态一致）。</summary>
    public string Display
    {
        get => _display;
        set => SetProperty(ref _display, value);
    }

    /// <summary>ComboBox 闭合态（SelectionBoxItem 无模板时走 ToString）与展开态一致显示（三轮 重要8，同 SchemeItemViewModel 模式）。</summary>
    public override string ToString() => Display;
}

/// <summary>「跳转」节点目标下拉的候选项（StepId=目标节点稳定身份；Display=「#N 名称（类型）」，编号变化时原位更新）。</summary>
public sealed class JumpTargetChoiceItem : ViewModelBase
{
    public JumpTargetChoiceItem(string stepId, string display)
    {
        StepId = stepId;
        _display = display;
    }

    public string StepId { get; }

    private string _display;
    public string Display
    {
        get => _display;
        set => SetProperty(ref _display, value);
    }

    public override string ToString() => Display;
}

public sealed partial class StartupStepViewModel : ViewModelBase
{
    private readonly MistletoeViewModel _owner;

    public StartupStepViewModel(StartupStep model, MistletoeViewModel owner, StepChainViewModel ownerChain)
    {
        Model = model;
        _owner = owner;
        OwnerChain = ownerChain;
        TrueChain = new StepChainViewModel(model.TrueSteps, owner, this, $"「{DisplayName}」的是分支");
        FalseChain = new StepChainViewModel(model.FalseSteps, owner, this, $"「{DisplayName}」的否分支");
        FireChain = new StepChainViewModel(model.FireSteps, owner, this, $"「{DisplayName}」的到点执行链");
        InitializeRegisterRows(owner.Registers);
    }

    public StartupStep Model { get; }

    /// <summary>所属链（拖拽跨链移动时更新）。</summary>
    public StepChainViewModel OwnerChain { get; internal set; }

    /// <summary>条件成立（是）子链。</summary>
    public StepChainViewModel TrueChain { get; }

    /// <summary>条件不成立（否）子链。</summary>
    public StepChainViewModel FalseChain { get; }

    /// <summary>定时触发器的「到点执行」子链（仅 timerTrigger 使用；环检测与跨链拖拽与分支链同机制）。</summary>
    public StepChainViewModel FireChain { get; }

    public string Kind => Model.Kind;
    public bool IsJump => Model.Kind == StartupStepKinds.JumpTo;

    /// <summary>实际生效的子链（与执行器、编号同口径）。</summary>
    internal IEnumerable<StepChainViewModel> ActiveChildChains
    {
        get
        {
            if (IsCondition) { yield return TrueChain; yield return FalseChain; }
            else if (IsTimerTrigger || IsWatchdog || IsLogTrigger) yield return FireChain;
        }
    }

    /// <summary>节点编号文字「#N」（先序遍历；只用于显示，增删节点后重排）。</summary>
    public string NumberText => _owner.StepNumbers.TryGetValue(Model.Id, out var n) ? $"#{n}" : "#?";

    internal void NotifyJumpTargetSync() => OnPropertyChanged(nameof(JumpTargetId));

    internal void RefreshNumber()
    {
        OnPropertyChanged(nameof(NumberText));
        OnPropertyChanged(nameof(IsAfterTerminal));
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>跳转目标（jumpTo 用；存目标节点 Id）。</summary>
    public string JumpTargetId
    {
        get => Model.JumpTargetId;
        set
        {
            if (value is null) return; // 下拉候选刷新瞬间失配产生的 null 不写配置
            if (Model.JumpTargetId == value) return;
            Model.JumpTargetId = value;
            Changed();
            _owner.JumpTargetChanged();
        }
    }

    public bool IsCondition => Model.NodeType == "condition";
    public bool IsTimerTrigger => Model.Kind == StartupStepKinds.TimerTrigger;
    public bool IsWatchdog => Model.Kind == StartupStepKinds.Watchdog;
    public bool IsLogTrigger => Model.Kind == StartupStepKinds.LogTrigger;

    /// <summary>触发子链编辑区的标题（定时触发器/电子狗/日志触发器共用 FireChain 编辑器，标题各表）。</summary>
    public string FireChainHeader => IsTimerTrigger
        ? "⏰ 到点执行（时间在节点参数里设置）"
        : IsWatchdog
            ? "🐕 触发执行（被盯条件在节点参数里设置；条件由不成立变成立时执行此链）"
            : IsLogTrigger
                ? "📜 触发执行（日志关键字在节点参数里设置；本机 BGI 新日志命中关键字时执行此链）"
                : "";
    public string Icon => StartupStepKinds.Find(Model.Kind)?.Icon ?? "▶";
    public string TypeName => StartupStepKinds.Find(Model.Kind)?.DisplayName ?? Model.Kind;

    private bool _isSelected;
    /// <summary>是否展开参数编辑器（由宿主的 SelectedStep 单向驱动）。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    // ---- 分支区折叠（仅条件节点有意义；运行态不持久化，默认折叠） ----

    private bool _branchesExpanded;
    /// <summary>是/否分支区域是否展开（默认折叠，保持主流程一眼看到底）。</summary>
    public bool BranchesExpanded
    {
        get => _branchesExpanded;
        set
        {
            if (SetProperty(ref _branchesExpanded, value))
            {
                OnPropertyChanged(nameof(BranchAreaVisible));
                OnPropertyChanged(nameof(BranchToggleText));
            }
        }
    }

    /// <summary>分支区域可见性绑定用（条件节点 + 已展开才显示）。</summary>
    public bool BranchAreaVisible => IsCondition && BranchesExpanded;

    public string BranchToggleText => BranchesExpanded ? "▾ 分支" : "▸ 分支";

    public RelayCommand ToggleBranchesCommand => new(_ => BranchesExpanded = !BranchesExpanded);

    // ---- 执行路径可视化：节点运行态（运行态不持久化，每次执行前由宿主重置） ----

    private NodeRunState _runState = NodeRunState.None;
    /// <summary>本次执行中该节点的运行态（驱动卡片边框色与状态徽标）。</summary>
    public NodeRunState RunState
    {
        get => _runState;
        set
        {
            if (SetProperty(ref _runState, value))
            {
                OnPropertyChanged(nameof(HasRunState));
                OnPropertyChanged(nameof(RunStateBadgeText));
            }
        }
    }

    private string _runStateNote = "";
    /// <summary>运行态附注（条件节点的判断依据，如「当前 10:32，区间 08:00~12:00」）。</summary>
    public string RunStateNote
    {
        get => _runStateNote;
        set
        {
            if (SetProperty(ref _runStateNote, value))
                OnPropertyChanged(nameof(HasRunStateNote));
        }
    }

    public bool HasRunState => RunState != NodeRunState.None;

    public bool HasRunStateNote => !string.IsNullOrWhiteSpace(RunStateNote);

    /// <summary>卡片上的状态徽标文字。</summary>
    public string RunStateBadgeText => RunState switch
    {
        NodeRunState.Running => "执行中…",
        NodeRunState.Success => "✓ 完成",
        NodeRunState.Failed => "✗ 失败",
        NodeRunState.Skipped => "已跳过",
        NodeRunState.CondTrue => "→ 是",
        NodeRunState.CondFalse => "→ 否",
        _ => "",
    };

    // ---- 通用字段 ----

    public string DisplayName => string.IsNullOrWhiteSpace(Model.Name) ? TypeName : Model.Name;

    public string Name
    {
        get => Model.Name;
        set { Model.Name = value; Changed(nameof(DisplayName)); }
    }

    public bool Enabled
    {
        get => Model.Enabled;
        set { Model.Enabled = value; Changed(); }
    }

    // ---- 条件参数 ----

    public string TimeStart
    {
        get => Model.TimeStart;
        set { Model.TimeStart = value; Changed(); }
    }

    public string TimeEnd
    {
        get => Model.TimeEnd;
        set { Model.TimeEnd = value; Changed(); }
    }

    public string ProcessName
    {
        get => Model.ProcessName;
        set { Model.ProcessName = value; Changed(); }
    }

    /// <summary>期望运行状态下标：0=正在运行 1=未运行。</summary>
    public int ExpectRunningIndex
    {
        get => Model.ExpectRunning ? 0 : 1;
        set { Model.ExpectRunning = value == 0; Changed(); }
    }

    /// <summary>星期勾选（index 0=周一 … 6=周日）。</summary>
    public bool GetWeekday(int index)
    {
        var day = index + 1;
        return Model.Weekdays.Contains(day);
    }

    public void SetWeekday(int index, bool on)
    {
        var day = index + 1;
        if (on && !Model.Weekdays.Contains(day)) Model.Weekdays.Add(day);
        if (!on) Model.Weekdays.Remove(day);
        Changed();
    }

    // 星期绑定属性（WPF 不能绑方法，W1=周一 … W7=周日）
    public bool W1 { get => GetWeekday(0); set => SetWeekday(0, value); }
    public bool W2 { get => GetWeekday(1); set => SetWeekday(1, value); }
    public bool W3 { get => GetWeekday(2); set => SetWeekday(2, value); }
    public bool W4 { get => GetWeekday(3); set => SetWeekday(3, value); }
    public bool W5 { get => GetWeekday(4); set => SetWeekday(4, value); }
    public bool W6 { get => GetWeekday(5); set => SetWeekday(5, value); }
    public bool W7 { get => GetWeekday(6); set => SetWeekday(6, value); }

    // ---- 动作参数 ----

    public string Path
    {
        get => Model.Path;
        set { Model.Path = value; Changed(); }
    }

    public string Arguments
    {
        get => Model.Arguments;
        set { Model.Arguments = value; Changed(); }
    }

    public string WindowsUserName
    {
        get => Model.WindowsUserName;
        set { Model.WindowsUserName = value; Changed(); }
    }

    private FlowRoomCatalog RoomCatalog => _owner.RoomSwitchChoicesProvider;
    public bool CanSelectRoom => !RoomCatalog.Loading && (RoomCatalog.Choices.Count > 0 || Kind == StartupStepKinds.NotifyOnline);
    public string RoomHint => RoomCatalog.Hint(Model);
    public string? RoomProfileId
    {
        get => RoomCatalog.SelectedId(Model);
        set
        {
            // 重新加载选项时 WPF 会短暂清空选择，不得改写原设置。
            if (value is null || value == RoomProfileId || !StartupStepKinds.IsRoomAction(Kind)) return;
            Model.RoomProfileId = value.Length == 0 ? null : value;
            Model.TargetRoomName = null;
            OnPropertyChanged(nameof(RoomHint));
            Changed(nameof(RoomProfileId));
        }
    }

    public IReadOnlyList<RoomSwitchChoice> RoomSwitchChoices => StartupStepKinds.IsRoomAction(Kind) ? RoomCatalog.Options(Model) : [];

    internal void RefreshRoomSwitchChoices()
    {
        OnPropertyChanged(nameof(CanSelectRoom));
        OnPropertyChanged(nameof(RoomSwitchChoices));
        OnPropertyChanged(nameof(RoomProfileId));
        OnPropertyChanged(nameof(RoomHint));
        OnPropertyChanged(nameof(Summary));
    }

    public string WaitSecondsText
    {
        get => Model.WaitSeconds.ToString();
        set
        {
            Model.WaitSeconds = int.TryParse(value, out var n) ? Math.Clamp(n, 0, 3600) : 10;
            Changed();
        }
    }

    /// <summary>触发时间 HH:mm（timerTrigger 用）。</summary>
    public string TriggerTime
    {
        get => Model.TriggerTime;
        set { Model.TriggerTime = value; Changed(); }
    }

    /// <summary>每天重复触发（timerTrigger 用）。</summary>
    public bool RepeatDaily
    {
        get => Model.RepeatDaily;
        set { Model.RepeatDaily = value; Changed(); }
    }

    /// <summary>仅普通启动 / 自定义参数使用手动重启值；任务类型的强制语义显示为只读，不覆盖原手动值。</summary>
    public bool KillBeforeStart
    {
        get => Kind == StartupStepKinds.StartBgi ? BgiLaunchMode switch
        {
            "group" or "onedragon" => true,
            "workflow" => false,
            _ => Model.KillBeforeStart
        } : Model.KillBeforeStart;
        set
        {
            if (!CanEditBgiRestart || Model.KillBeforeStart == value) return;
            Model.KillBeforeStart = value;
            Changed();
        }
    }

    /// <summary>弹窗提示内容（manualConfirm 用）。</summary>
    public string ConfirmMessage
    {
        get => Model.ConfirmMessage;
        set { Model.ConfirmMessage = value; Changed(); }
    }

    /// <summary>超时秒数文本（manualConfirm 用；0=不限时）。</summary>
    public string ConfirmTimeoutSecondsText
    {
        get => Model.ConfirmTimeoutSeconds.ToString();
        set
        {
            Model.ConfirmTimeoutSeconds = int.TryParse(value, out var n) ? Math.Clamp(n, 0, 86400) : 60;
            Changed();
        }
    }

    /// <summary>超时走向下标（manualConfirm 用）：0=超时走「是」，1=超时走「否」。</summary>
    public int TimeoutGoTrueIndex
    {
        get => Model.ConfirmTimeoutGoTrue ? 0 : 1;
        set { Model.ConfirmTimeoutGoTrue = value == 0; Changed(); }
    }

    /// <summary>任务名文本：bgiTaskName 条件的匹配文本；[旧版遗留] startGroup/startOneClick 节点的任务名（目录已移除，旧配置仍可编辑执行）。</summary>
    public string TaskName
    {
        get => Model.TaskName;
        set
        {
            if (value is null || Model.TaskName == value || Kind == StartupStepKinds.StartBgi) return;
            Model.TaskName = value;
            Changed();
        }
    }

    /// <summary>日志关键字（logTrigger 用）。已挂载的触发器用挂载时快照，改它只影响之后的新挂载。</summary>
    public string LogKeyword
    {
        get => Model.LogKeyword;
        set { Model.LogKeyword = value; Changed(); }
    }

    /// <summary>目标任务中心流程稳定身份（enterTaskCenter 用；空=未配置，运行时 Rejected(ConfigMissing) 链继续——旧配置兼容）。</summary>
    public string TaskCenterFlowId
    {
        get => Model.TaskCenterFlowId;
        set
        {
            if (Kind != StartupStepKinds.EnterTaskCenter || value is null) return; // 旧移交下拉只编辑本类型；新版 startBgi 独立绑定稳定 ID。
            if (Model.TaskCenterFlowId == value) return;
            Model.TaskCenterFlowId = value;
            Changed();
        }
    }

    /// <summary>移交语义下标（enterTaskCenter 编辑器下拉框用）：0=立即执行 / 1=恢复既有运行 / 2=挂载触发器。
    /// 底层存字符串（StartupHandoffModes.All）；显式未知持久化值运行时响亮拒绝，编辑器返回 -1 无选中
    /// （显示空白而非误导性「立即执行」，三轮 S3；setter 负值守卫不回写，用户选定才落值）。</summary>
    public int TaskCenterHandoffModeIndex
    {
        get => Array.IndexOf(StartupHandoffModes.All, Model.TaskCenterHandoffMode);
        set
        {
            if (value < 0 || value >= StartupHandoffModes.All.Length) return;
            if (Model.TaskCenterHandoffMode == StartupHandoffModes.All[value]) return;
            Model.TaskCenterHandoffMode = StartupHandoffModes.All[value];
            Changed();
        }
    }

    public bool ContinueAfterTaskCenterHandoff
    {
        get => Model.ContinueAfterTaskCenterHandoff;
        set
        {
            if (Model.ContinueAfterTaskCenterHandoff == value) return;
            Model.ContinueAfterTaskCenterHandoff = value;
            Changed();
        }
    }

    /// <summary>状态来源下拉框：本会话、按实际 BGI 启动顺序、按 Windows 用户名。</summary>
    public int StatusSourceIndex
    {
        get
        {
            var i = Array.IndexOf(StartupStatusSource.All, Model.StatusSource);
            return i >= 0 ? i : 0;
        }
        set
        {
            if (value < 0 || value >= StartupStatusSource.All.Length) return;
            Model.StatusSource = StartupStatusSource.All[value];
            Changed(nameof(StatusSourceIndex));
            Changed(nameof(StatusSourceSummary));
        }
    }

    public string StatusTargetOrderText
    {
        get => Math.Max(1, Model.StatusTargetOrder).ToString();
        set
        {
            Model.StatusTargetOrder = int.TryParse(value, out var n) ? Math.Max(1, n) : 1;
            Changed();
        }
    }

    public string StatusTargetUser
    {
        get => Model.StatusTargetUser;
        set { Model.StatusTargetUser = value ?? ""; Changed(); Changed(nameof(StatusSourceSummary)); }
    }

    public bool HasStatusSource => (Model.Kind == StartupStepKinds.Watchdog ? Model.WatchKind : Model.Kind)
        is StartupStepKinds.BgiRunning or StartupStepKinds.GameRunning or StartupStepKinds.BgiTaskRunning or StartupStepKinds.BgiTaskName;
    public bool IsOrderSource => Model.StatusSource == StartupStatusSource.StartupOrder;
    public bool IsUserSource => Model.StatusSource == StartupStatusSource.UserName;

    public string StatusSourceSummary => Model.StatusSource switch
    {
        StartupStatusSource.StartupOrder => $"首次按 BGI 实际启动时间给会话编号，选择第 {Math.Max(1, Model.StatusTargetOrder)} 个（包含本会话）。助手运行期间序号不前移；同会话 BGI 重启可重连。重启助手重新编号，请先按固定顺序启动全部 BGI；登录顺序不等于 BGI 启动顺序。",
        StartupStatusSource.UserName => string.IsNullOrWhiteSpace(Model.StatusTargetUser)
            ? "按 Windows 用户名匹配（支持 DOMAIN\\user）；同名多会话无法唯一识别时按未知处理，不执行条件。"
            : $"按 Windows 用户名「{Model.StatusTargetUser}」匹配；同名多会话无法唯一识别时按未知处理，不执行条件。",
        _ => "本会话（默认）：只读取当前助手所在 Windows 会话的状态。"
    };


    // ---- 电子狗参数（watchdog 用；被盯条件为进程类/任务状态时复用 ProcessName/ExpectRunningIndex/TaskName） ----

    /// <summary>被盯条件类型键（watchdog 用；XAML 子参数区的 MultiDataTrigger 直接绑它）。</summary>
    public string WatchKind
    {
        get => Model.WatchKind;
        set { Model.WatchKind = value; Changed(); }
    }

    /// <summary>被盯条件下标（watchdog 编辑器下拉框用），顺序同 <see cref="StartupStepKinds.WatchableKinds"/>。</summary>
    public int WatchKindIndex
    {
        get
        {
            var i = Array.IndexOf(StartupStepKinds.WatchableKinds, Model.WatchKind);
            return i >= 0 ? i : 0;
        }
        set
        {
            if (value < 0 || value >= StartupStepKinds.WatchableKinds.Length) return;
            Model.WatchKind = StartupStepKinds.WatchableKinds[value];
            Changed(nameof(WatchKind)); // 联动刷新子参数区的显隐
        }
    }

    /// <summary>检测间隔秒数文本（watchdog 用；最低 1 秒，非法输入回退 30）。</summary>
    public string WatchIntervalSecondsText
    {
        get => Model.WatchIntervalSeconds.ToString();
        set
        {
            Model.WatchIntervalSeconds = int.TryParse(value, out var n) ? Math.Clamp(n, 1, 86400) : 30;
            Changed();
        }
    }

    /// <summary>触发后行为下标（watchdog/logTrigger 编辑器下拉框用）：0=继续循环（默认，每次边沿/命中都触发），1=停止（触发一次后自动撤下）。
/// 底层存 <see cref="StartupStep.WatchRepeat"/>，不新增持久化字段，旧配置无损。</summary>
    public int WatchAfterFireIndex
    {
        get => Model.WatchRepeat ? 0 : 1;
        set
        {
            if (value < 0 || value > 1) return;
            Model.WatchRepeat = value == 0;
            Changed();
        }
    }

    /// <summary>防抖复核间隔秒数文本（watchdog 用；1~60，非法输入回退 1）。</summary>
    public string WatchConfirmSecondsText
    {
        get => Model.WatchConfirmSeconds.ToString();
        set
        {
            Model.WatchConfirmSeconds = int.TryParse(value, out var n) ? Math.Clamp(n, 1, 60) : 1;
            Changed();
        }
    }

    /// <summary>防抖复核次数文本（watchdog 用；1~10，非法输入回退 1）。</summary>
    public string WatchConfirmTimesText
    {
        get => Model.WatchConfirmTimes.ToString();
        set
        {
            Model.WatchConfirmTimes = int.TryParse(value, out var n) ? Math.Clamp(n, 1, 10) : 1;
            Changed();
        }
    }

    // ---- 卡片摘要行 ----

    public string Summary => (IsAfterTerminal ? "【位于链尾节点之后，不会执行，请移走或删除】" : "")
        + (IsJump ? JumpSummary(Model, _owner.StepNumbers, _owner.FindStepVmById(Model.JumpTargetId)?.DisplayName)
            : StartupStepKinds.IsRoomAction(Kind)
                ? FlowRoomAction.From(Model).Describe(RoomCatalog.Resolve(Model.RoomProfileId, Model.TargetRoomName)?.Display)
                : Kind == StartupStepKinds.StartBgi
                    ? BuildBgiLaunchSummary(Model, BgiLaunchMode == "workflow" && SelectedBgiLaunchTarget is { Available: true } choice ? choice.Name : null)
                    : BuildSummary(Model));

    /// <summary>旧配置里位于「跳转 / 结束流程」之后的节点（执行时不会走到；编辑器不再允许新放到这里）。</summary>
    public bool IsAfterTerminal
    {
        get
        {
            var steps = OwnerChain.Steps;
            var idx = steps.IndexOf(this);
            for (var i = 0; i < idx; i++)
                if (StartupStepKinds.IsChainTerminal(steps[i].Kind)) return true;
            return false;
        }
    }

    /// <summary>跳转节点摘要：「跳到 #N 名称，执行完回到这里继续」；目标未选/已删除时如实提示。</summary>
    internal static string JumpSummary(StartupStep model, IReadOnlyDictionary<string, int>? numbers, string? targetName)
    {
        if (string.IsNullOrWhiteSpace(model.JumpTargetId)) return "（未选择跳转目标）";
        if (numbers is null || !numbers.TryGetValue(model.JumpTargetId, out var n) || targetName is null)
            return "（跳转目标已删除，请重新选择）";
        return $"接到 #{n} {targetName}，本分支到此结束";
    }

    /// <summary>卡片摘要行文本（抽成静态方法：流程预览弹窗 FlowPreviewWindow 复用同一口径，避免两处拼接逻辑漂移）。</summary>
    internal static string BuildSummary(StartupStep model) => model.Kind switch
    {
        StartupStepKinds.SetRegister => RegisterSummary(model.RegisterWrite?.Values, "，", false),
        StartupStepKinds.JudgeRegister => RegisterSummary(model.RegisterCondition?.Values,
            model.RegisterCondition?.Match == "any" ? " 或 " : " 且 ", true),
        StartupStepKinds.TimeRange => $"{model.TimeStart} ~ {model.TimeEnd}",
        StartupStepKinds.Weekday => model.Weekdays.Count == 7
            ? "每天"
            : model.Weekdays.Count == 0
                ? "（未勾选任何星期）"
                : "周" + string.Join("、", model.Weekdays.Order().Select(d => "一二三四五六日"[d - 1])),
        StartupStepKinds.BgiRunning => model.ExpectRunning ? "BGI 正在运行 → 是" : "BGI 未运行 → 是",
        StartupStepKinds.GameRunning => model.ExpectRunning ? "游戏正在运行 → 是" : "游戏未运行 → 是",
        StartupStepKinds.ProcessRunning => $"{model.ProcessName} {(model.ExpectRunning ? "存在" : "不存在")} → 是",
        StartupStepKinds.BgiTaskRunning => model.ExpectRunning ? "BGI 有任务在跑 → 是" : "BGI 空闲 → 是",
        StartupStepKinds.BgiTaskName => string.IsNullOrWhiteSpace(model.TaskName) ? "（未填写任务名）" : $"当前任务名{(model.ExpectRunning ? "包含" : "不包含")}「{model.TaskName}」→ 是",
        StartupStepKinds.ManualConfirm =>
            $"{(string.IsNullOrWhiteSpace(model.ConfirmMessage) ? "（未填提示内容）" : model.ConfirmMessage)}" +
            $"{(model.ConfirmTimeoutSeconds > 0 ? $"；{model.ConfirmTimeoutSeconds} 秒超时走「{(model.ConfirmTimeoutGoTrue ? "是" : "否")}」" : "；不限时")}",
        StartupStepKinds.StartBgi => BuildBgiLaunchSummary(model),
        StartupStepKinds.StopBgi => "强制结束本会话 BGI 进程",
        StartupStepKinds.StartGame or StartupStepKinds.StartProgram =>
            (string.IsNullOrWhiteSpace(model.Path) ? "（未填写程序路径）" : model.Path)
            + (model.Kind == StartupStepKinds.StartProgram && !string.IsNullOrWhiteSpace(model.WindowsUserName)
                ? $"（Windows 用户：{model.WindowsUserName.Trim()}）" : ""),
        StartupStepKinds.RunCmd => string.IsNullOrWhiteSpace(model.Arguments) ? "（未填写命令）" : model.Arguments,
        StartupStepKinds.KillProgram => string.IsNullOrWhiteSpace(model.ProcessName) ? "（未填写进程名）" : $"结束进程 {model.ProcessName}",
        StartupStepKinds.Wait => $"等待 {model.WaitSeconds} 秒",
        StartupStepKinds.SwitchAssistantRoom or StartupStepKinds.NotifyOnline => FlowRoomAction.From(model).Describe(),
        StartupStepKinds.TimerTrigger =>
            $"{model.TriggerTime} 触发「到点执行」链（{model.FireSteps.Count} 个节点{(model.RepeatDaily ? "，每天重复" : "")}）",
        StartupStepKinds.Watchdog => model.FireSteps.Count == 0
            ? $"每 {Math.Max(1, model.WatchIntervalSeconds)}s 盯「{MistletoeViewModel.WatchKindDesc(model)}」，仅显示状态（无触发动作，持续盯梢）"
            : $"每 {Math.Max(1, model.WatchIntervalSeconds)}s 盯「{MistletoeViewModel.WatchKindDesc(model)}」，成立执行 {model.FireSteps.Count} 个节点（{(model.WatchRepeat ? "触发后继续循环" : "触发后停止")}，复核 {Math.Clamp(model.WatchConfirmSeconds, 1, 60)}s×{Math.Clamp(model.WatchConfirmTimes, 1, 10)}）",
        StartupStepKinds.LogTrigger => string.IsNullOrWhiteSpace(model.LogKeyword)
            ? "（未填写日志关键字）"
            : $"日志出现「{model.LogKeyword}」时执行 {model.FireSteps.Count} 个节点（{(model.WatchRepeat ? "循环触发" : "触发后停止")}）",
        StartupStepKinds.EnterTaskCenter => string.IsNullOrWhiteSpace(model.TaskCenterFlowId)
            ? StartupHandoffModes.IsKnown(model.TaskCenterHandoffMode)
                ? "移交任务中心（未配置目标流程）"
                : $"移交任务中心（未配置目标流程；未知语义「{model.TaskCenterHandoffMode}」——运行时按未知语义优先响亮拒绝）"
            : $"移交任务中心：{model.TaskCenterFlowId}（{model.TaskCenterHandoffMode switch { StartupHandoffModes.Start => "立即执行", StartupHandoffModes.Resume => "恢复既有运行", StartupHandoffModes.ArmTrigger => "挂载触发器", _ => $"未知语义「{model.TaskCenterHandoffMode}」（运行时将响亮拒绝）" }}）",
        StartupStepKinds.EndFlow => "立即终止整条启动流程",
        StartupStepKinds.JumpTo => string.IsNullOrWhiteSpace(model.JumpTargetId) ? "（未选择跳转目标）" : "接到指定节点，本分支到此结束",
        StartupStepKinds.StartGroup => string.IsNullOrWhiteSpace(model.TaskName) ? "（旧版节点 · 未填写配置组名）" : $"（旧版节点）配置组「{model.TaskName}」",
        StartupStepKinds.StartOneClick => string.IsNullOrWhiteSpace(model.TaskName) ? "（旧版节点 · 未填写一条龙名）" : $"（旧版节点）一条龙「{model.TaskName}」",
        _ => "",
    };

    private void Changed(string? extraProperty = null)
    {
        if (extraProperty != null) OnPropertyChanged(extraProperty);
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasStatusSource));
        OnPropertyChanged(nameof(IsOrderSource));
        OnPropertyChanged(nameof(IsUserSource));
        OnPropertyChanged(nameof(StatusSourceSummary));
        _owner.RequestSave();
    }
}

/// <summary>
/// 一个已保存方案的列表项视图模型：包一层为了下拉框展示行（名称+保存时间）。
/// 重写 ToString 是因为鎏金下拉框的选中框直接显示 SelectionBoxItem 的文本。
/// </summary>
public sealed class SchemeItemViewModel : ViewModelBase
{
    public SchemeItemViewModel(StartupFlowScheme scheme)
    {
        Scheme = scheme;
    }

    /// <summary>对应的方案模型。</summary>
    public StartupFlowScheme Scheme { get; }

    private string _displayLine = "";
    /// <summary>下拉行文本：方案名（MM-dd HH:mm）。</summary>
    public string DisplayLine
    {
        get => string.IsNullOrEmpty(_displayLine) ? BuildDisplayLine() : _displayLine;
        private set => SetProperty(ref _displayLine, value);
    }

    /// <summary>覆盖更新方案后刷新展示行。</summary>
    public void RefreshDisplay() => DisplayLine = BuildDisplayLine();

    private string BuildDisplayLine() => $"{Scheme.Name}（{Scheme.SavedAt:MM-dd HH:mm}）";

    public override string ToString() => DisplayLine;
}

/// <summary>
/// 一个已挂载（定时中）的定时触发器的视图模型：页面「定时中的触发器」卡片的行项。
/// 运行态对象，不持久化——助手重启后定时器全部消失，需启动流程重跑才会重新挂载（在冒险日志有说明）。
/// </summary>
public sealed class ArmedTimerViewModel : ViewModelBase
{
    public string RuntimeId { get; } = Guid.NewGuid().ToString("N");
    private readonly MistletoeViewModel _owner;

    public ArmedTimerViewModel(StartupStep step, DateTime nextFireAt, MistletoeViewModel owner, StartupSourceIntent? source = null)
    {
        Step = step;
        SourceIntent = source;
        _owner = owner;
        NextFireAt = nextFireAt;
    }

    /// <summary>对应的定时触发器节点模型（到点时执行其 FireSteps）。</summary>
    public StartupStep Step { get; }
    public StartupSourceIntent? SourceIntent { get; }

    /// <summary>取消令牌（取消按钮 / 流程无关，独立取消这个定时器）。</summary>
    public CancellationTokenSource Cts { get; private set; } = new();

    private DateTime _nextFireAt;
    public DateTime NextFireAt
    {
        get => _nextFireAt;
        private set
        {
            if (SetProperty(ref _nextFireAt, value))
                OnPropertyChanged(nameof(StatusLine));
        }
    }

    /// <summary>节点显示名（日志与列表用）。</summary>
    public string Title => StartupFlowRunner.DisplayName(Step, 0);

    /// <summary>状态行：⏰ 节点名 — MM-dd HH:mm 触发（每天重复）。</summary>
    public string StatusLine =>
        $"{Title} — {NextFireAt:MM-dd HH:mm} 触发「到点执行」链（{Step.FireSteps.Count} 个节点{(Step.RepeatDaily ? "，每天重复" : "")}）";

    public RelayCommand ViewFlowCommand => new(_ => _owner.ViewFlow(Step.FireSteps, $"定时触发器「{Title}」的到点执行流程"));

    /// <summary>在启动中心编辑器树中定位到挂载这个定时器的节点。</summary>
    public RelayCommand LocateCommand => new(_ => _owner.LocateStep(Step));

    public RelayCommand CancelCommand => new(_ => _owner.CancelTimer(this));

    /// <summary>每天重复时复用同一行项重新挂载（换发新 CTS，更新下次触发时间）。</summary>
    public void Reset(DateTime nextFireAt)
    {
        Cts.Dispose();
        Cts = new CancellationTokenSource();
        NextFireAt = nextFireAt;
    }
}

/// <summary>
/// 一个盯梢中的电子狗的视图模型：页面「盯梢中的电子狗」卡片的行项。
/// 运行态对象，不持久化——与定时触发器同口径（助手重启后需流程重跑才会重新挂载）。
/// </summary>
public sealed class ArmedWatchdogViewModel : ViewModelBase
{
    public string RuntimeId { get; } = Guid.NewGuid().ToString("N");
    private readonly MistletoeViewModel _owner;

    public ArmedWatchdogViewModel(StartupStep step, int intervalSeconds, MistletoeViewModel owner, StartupSourceIntent? source = null)
    {
        Step = step;
        SourceIntent = source;
        IntervalSeconds = intervalSeconds;
        StatusOnly = step.FireSteps.Count == 0;
        _owner = owner;
    }

    /// <summary>对应的电子狗节点模型（被盯条件参数与「触发执行」链都在上面）。</summary>
    public StartupStep Step { get; }
    public StartupSourceIntent? SourceIntent { get; }
    /// <summary>空链挂载时冻结为纯监控；编辑器后来新增动作不改变正在运行的实例。</summary>
    public bool StatusOnly { get; }

    /// <summary>检测间隔秒数（挂载时已按下限 5 秒收紧）。</summary>
    public int IntervalSeconds { get; }

    /// <summary>取消令牌（取消按钮 / 「触发后停止」时自动撤下，独立取消这只狗）。</summary>
    public CancellationTokenSource Cts { get; } = new();

    /// <summary>节点显示名（日志与列表用）。</summary>
    public string Title => StartupFlowRunner.DisplayName(Step, 0);

    /// <summary>状态行：节点名 — 每 Ns 盯「条件」，成立执行 X 节点（触发后继续循环/停止）。</summary>
    public string StatusLine => StatusOnly
        ? $"{Title} — 每 {IntervalSeconds}s 盯「{MistletoeViewModel.WatchKindDesc(Step)}」，仅显示状态（新增动作需撤下重挂）"
        : $"{Title} — 每 {IntervalSeconds}s 盯「{MistletoeViewModel.WatchKindDesc(Step)}」，成立执行 {Step.FireSteps.Count} 个节点（{(Step.WatchRepeat ? "触发后继续循环" : "触发后停止")}）";

    private string _lastCheckNote = "等待第一轮检测…";
    /// <summary>最近一轮检测的判断依据（每轮刷新，盯梢过程可见）。</summary>
    public string LastCheckNote
    {
        get => _lastCheckNote;
        private set => SetProperty(ref _lastCheckNote, value);
    }

    /// <summary>检测循环（线程池线程）回报最近一轮依据：回 UI 线程写绑定属性。</summary>
    public void NoteLastCheck(string desc)
    {
        var text = $"最近检测 {DateTime.Now:HH:mm:ss}：{desc}";
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) LastCheckNote = text;
        else dispatcher.Invoke(() => LastCheckNote = text);
    }

    public RelayCommand ViewFlowCommand => new(_ => _owner.ViewFlow(Step.FireSteps, $"电子狗「{Title}」的触发执行流程"));

    /// <summary>在启动中心编辑器树中定位到挂载这只电子狗的节点。</summary>
    public RelayCommand LocateCommand => new(_ => _owner.LocateStep(Step));

    public RelayCommand CancelCommand => new(_ => _owner.CancelWatchdog(this));
}

/// <summary>
/// 一个监听中的日志触发器的视图模型：页面「监听中的日志触发器」卡片的行项。
/// 运行态对象，不持久化——与定时触发器/电子狗同口径（助手重启后需流程重跑才会重新挂载）。
///
/// 线程模型：OnLogEntry 跑在 BgiLogTailService 的后台线程（同步派发，必须 O(1) 不阻塞）；
/// 命中经容量 1 通道（DropOldest，天然把触发链执行期间的重复命中合并为最后一次事件）交给
/// MistletoeViewModel.RunLogTriggerAsync 的独立循环任务串行执行触发链——同一触发器绝不并发跑两条链。
/// 关键字/循环标志在挂载时快照为不可变属性，UI 线程改节点参数不影响已挂载实例（无跨线程读写模型）。
/// </summary>
public sealed class ArmedLogTriggerViewModel : ViewModelBase
{
    public string RuntimeId { get; } = Guid.NewGuid().ToString("N");
    private readonly MistletoeViewModel _owner;
    /// <summary>命中通道（容量 1，满时挤掉旧记录 = 链执行期间的重复命中合并为最后一次事件）：
    /// tail 线程 TryWrite、触发循环 ReadAsync。四轮 重1（五轮复核）：记录与通知同一通道传输——
    /// 不存在「有信号无记录」的兜底消费，每条被消费的身份都有真实事件对应（IntentKey 取事件发生日，跨日排队不漂）。</summary>
    private readonly Channel<HitRecord> _hits = Channel.CreateBounded<HitRecord>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });

    /// <summary>命中记录（不可变）：摘要 + 事件发生时刻。</summary>
    public sealed record HitRecord(string Line, DateTime OccurredAt);

    public ArmedLogTriggerViewModel(StartupStep step, MistletoeViewModel owner, StartupSourceIntent? source = null)
    {
        Step = step;
        SourceIntent = source;
        _owner = owner;
        // 挂载时快照：编辑器后续改动不影响本实例（撤下重挂生效），且免跨线程读模型
        Keyword = step.LogKeyword.Trim();
        RepeatAfterFire = step.WatchRepeat;
    }

    /// <summary>对应的日志触发器节点模型（命中时执行其 FireSteps）。</summary>
    public StartupStep Step { get; }
    public StartupSourceIntent? SourceIntent { get; }

    /// <summary>挂载时快照的关键字（tail 线程匹配用，不可变）。</summary>
    public string Keyword { get; }

    /// <summary>挂载时快照的触发后行为：true=循环触发（默认）；false=触发一次后自动撤下。</summary>
    public bool RepeatAfterFire { get; }

    /// <summary>命中读取端（触发循环 ReadAsync 消费；容量 1 + DropOldest = 链执行期间的命中合并为最后一次事件）。</summary>
    public ChannelReader<HitRecord> Hits => _hits.Reader;

    /// <summary>取消令牌（取消按钮 / 「触发后停止」时自动撤下，独立取消这个触发器）。</summary>
    public CancellationTokenSource Cts { get; } = new();

    /// <summary>节点显示名（日志与列表用）。</summary>
    public string Title => StartupFlowRunner.DisplayName(Step, 0);

    /// <summary>状态行：节点名 — 日志出现「关键字」时执行 X 个节点（循环触发/触发后停止）。</summary>
    public string StatusLine =>
        $"{Title} — 日志出现「{Keyword}」时执行 {Step.FireSteps.Count} 个节点（{(RepeatAfterFire ? "循环触发" : "触发后停止")}）";

    private string _statusNote = "监听中…（只盯挂载后的新日志）";
    /// <summary>最近状态（触发时间等，监听过程可见）。</summary>
    public string StatusNote
    {
        get => _statusNote;
        private set => SetProperty(ref _statusNote, value);
    }

    /// <summary>触发循环（线程池线程）回报状态：回 UI 线程写绑定属性。</summary>
    public void NoteStatus(string text)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) StatusNote = text;
        else dispatcher.Invoke(() => StatusNote = text);
    }

    /// <summary>
    /// tail 后台线程入口（BgiLogTailService.EntryReceived 订阅）：匹配本机 BGI 新日志。
    /// 必须 O(1)：匹配只做包含判断，命中只把记录 TryWrite 入通道；绝不在这里跑触发链。
    /// 取消后（含退订竞态窗口内仍在飞的调用）直接返回。
    /// </summary>
    public void OnLogEntry(LogEntry entry)
    {
        if (Cts.IsCancellationRequested) return;
        if (!Matches(entry)) return;
        // 容量 1 + DropOldest：已有一条待消费命中时挤掉旧记录——合并语义=取最后一次事件（摘要与事件时刻同源一致）
        _hits.Writer.TryWrite(new HitRecord(Summarize(entry), entry.Time));
    }

    /// <summary>匹配判定：关键字（不区分大小写）出现在正文/来源/异常段任一位置即命中（与关键词监控同一文本口径）。</summary>
    private bool Matches(LogEntry entry)
    {
        if (entry.Message.Contains(Keyword, StringComparison.OrdinalIgnoreCase)) return true;
        if (entry.Source.Contains(Keyword, StringComparison.OrdinalIgnoreCase)) return true;
        return entry.Exception?.Contains(Keyword, StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>命中行摘要（日志与状态行用）：时间 + 正文首行，截断 120 字符防超长正文刷屏。</summary>
    private static string Summarize(LogEntry entry)
    {
        var first = entry.Message.Split('\n')[0].TrimEnd();
        if (first.Length > 120) first = first[..120] + "…";
        return $"[{entry.Time:HH:mm:ss}] {first}";
    }



    public RelayCommand ViewFlowCommand => new(_ => _owner.ViewFlow(Step.FireSteps, $"日志触发器「{Title}」的触发执行流程"));

    /// <summary>在启动中心编辑器树中定位到挂载这个触发器的节点。</summary>
    public RelayCommand LocateCommand => new(_ => _owner.LocateStep(Step));

    public RelayCommand CancelCommand => new(_ => _owner.CancelLogTrigger(this));
}
