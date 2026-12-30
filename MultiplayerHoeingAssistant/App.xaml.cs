using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Hardcodet.Wpf.TaskbarNotification;
using MultiplayerHoeingAssistant.Helpers;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Views;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant;

public partial class App : Application
{
    /// <summary>
    /// 单例互斥体，按会话隔离：不同 Windows 用户会话的助手互不干扰。
    /// 不加 SessionId 过滤时，多用户下会话 B 的助手会阻止会话 A 的助手启动。
    /// </summary>
    private static readonly Lazy<Mutex> _instanceMutex = new(() => new Mutex(true,
        $"NexusBGI_InstanceMutex_{AssistantInstanceScope.CurrentSuffix}"));
    /// <summary>跨进程弹窗通知事件：第二个实例启动时触发，第一个实例收到后弹窗到前台。</summary>
    private static readonly Lazy<EventWaitHandle> _showWindowEvent = new(() => new EventWaitHandle(false, EventResetMode.AutoReset,
        $"NexusBGI_ShowWindowEvent_{AssistantInstanceScope.CurrentSuffix}"));
    private TaskbarIcon? _trayIcon;
    private bool _startMinimized;
    private MainWindow? _mainWindow;
    private MainViewModel? _mainViewModel;
    private AssistConfigManager? _configManager;
    private AssistConfig? _appConfig;
    private Timer? _bgiWatchTimer;
    private Timer? _memoryLogTimer;
    private EventWaitHandle? _continuousCliEvent;
    private CancellationTokenSource? _continuousCliCts;
    private readonly TaskCompletionSource<bool> _initializationReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _startContinuousPlanFromArguments;
    private string? _continuousPlanFromArguments;
    internal static StartupLaunchIntent LaunchIntent { get; private set; }
    private Mutex? _hostLauncherMutex;
    private bool _hostLauncherMode;

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (string.Equals(System.IO.Path.GetFileName(Environment.ProcessPath), HostLaunchAgent.Executable, StringComparison.OrdinalIgnoreCase))
        {
            _hostLauncherMode = true;
            // An independent device instance; never initializes an assistant account or takes its mutex.
            var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
            _hostLauncherMutex = new Mutex(initiallyOwned: true, $@"Global\NexusBGI_HostLauncher_{sid}", out var first);
            if (!first)
            {
                MessageBox.Show("小号启动器已在此 Windows 用户下运行。", "小号启动器");
                Shutdown();
                return;
            }
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            DpiAwarenessController.EnsureDpiAware();
            MainWindow = new HostLauncherWindow();
            MainWindow.Show();
            return;
        }

        // 跨用户启动短进程只处理一次性启动请求，不触碰该用户的助手单例、配置或自动启动流程。
        if (WindowsUserProgramLauncher.IsHelperInvocation(e.Args))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await WindowsUserProgramLauncher.RunHelperAsync(e.Args));
            return;
        }

        // 配置提权进程只处理当前账户的登录任务，不进入单例、配置或业务初始化。
        if (WindowsAutoStartupRegistration.TryHandleConfigurationArguments(e.Args, out var configurationExitCode))
        {
            Shutdown(configurationExitCode);
            return;
        }

        var openedAt = DateTimeOffset.Now;
        LaunchIntent = StartupLaunchIntent.FromArguments(e.Args);
        // 单例检测：第二个实例时触发事件让第一个实例弹窗，然后退出
        var ownsInstance = false;
        try { ownsInstance = _instanceMutex.Value.WaitOne(TimeSpan.Zero, true); }
        catch (AbandonedMutexException) { ownsInstance = true; } // The crashed owner is gone; this thread owns the mutex.
        if (!ownsInstance)
        {
            try
            {
                _showWindowEvent.Value.Set();
            }
            catch
            {
                // 事件通知失败不影响进程退出
            }
            Shutdown();
            return;
        }

        // 在任何执行存储初始化之前固定本实例的运行目录。启动器和转发参数的短进程不参与。
        AssistantDataDirectory.BindDesktopExecution();

        // 启动后台线程监听跨进程弹窗事件（第二个实例触发时，把本窗口弹窗到前台）
        StartShowWindowEventListener();

        // UI 挂起看门狗：界面卡死 10 秒自动写 hang_*.dmp 到 exe 目录 log/（排查"卡死但日志无异常"）
        HangWatchdog.Start();
        _memoryLogTimer = new Timer(_ => MemoryLog.Sample(), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));

        // 检测命令行参数
        _startMinimized = e.Args.Contains("--minimized");
        _startContinuousPlanFromArguments = TryReadContinuousPlanArgument(e.Args, out _continuousPlanFromArguments);

        // 进程级 per-monitor DPI 感知
        DpiAwarenessController.EnsureDpiAware();

        // 加载配置，决定启动行为
        _configManager = new AssistConfigManager();
        _appConfig = _configManager.Load();

        // ② 开机自启动：如果开启，注册开机自启动（已注册则跳过）
        // 注意：开机自启动注册时根据 AutoLaunchOnBootMinimized 决定是否带 --minimized 参数，
        // _startMinimized 始终由命令行参数 --minimized 决定（开机自启动时自动带此参数），
        // 这里不再重复覆盖 _startMinimized，避免手动启动时被误设为静默。
        AutoStartupRegistrationResult? autoStartupResult = null;
        if (_appConfig.AutoLaunchOnBoot && !e.Args.Contains("--no-auto-launch"))
            autoStartupResult = RegisterAutoStartup(_appConfig.AutoLaunchOnBootMinimized);
        else if (ConfigTransferService.RecoveredInterruptedImport)
            autoStartupResult = UnregisterAutoStartup(allowElevation: false);

        // 创建托盘图标
        CreateTrayIcon();

        _mainViewModel = new MainViewModel();
        var viewModel = _mainViewModel;
        // Only prime presentation. InitializeAsync still owns the real configuration and connection lifecycle.
        viewModel.PrimeStartupRoomView(_appConfig);
        if (HoeingPagePerfLog.IsRequested(e.Args)) viewModel.EnableHoeingPagePerfLog();
        _mainWindow = new MainWindow(viewModel);
        _mainWindow.Mistletoe.PrepareFirstPage(_appConfig, openedAt, _startContinuousPlanFromArguments);

        StartContinuousCliListener();

        // 奥黛塔桌宠托盘子菜单（模式选择：显示/穿透/面板；穿透模式下唯一解锁入口）
        AddPetTrayMenu();

        if (_startMinimized)
        {
            // 静默启动：隐藏窗口到系统托盘（不显示在任务栏，仅托盘图标可见）
            _mainWindow.ShowInTaskbar = false;
            CancelWindowShow();
            _mainWindow.Hide();
        }
        else
        {
            // 弹窗启动：正常显示
            ShowMainWindowSafely();
        }

        if (autoStartupResult is { Success: false })
        {
            RuntimeLog.WriteLine("[登录自启动] " + autoStartupResult.Message);
            MessageBox.Show(autoStartupResult.Message, "登录自启动未完成",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // 窗口关闭时最小化到托盘而不是退出
        _mainWindow.Closing += (_, args) =>
        {
            args.Cancel = true;
            CancelWindowShow();
            _mainWindow.Hide();
            _mainWindow.ShowInTaskbar = false;
        };

        // ① 随 BGI 启动：若 BGI 已在运行则只启动监控（窗口状态已由 --minimized 参数决定，不需覆盖）；
        // 若 BGI 不在运行，则启动监控等待 BGI 出现后再按配置显示/隐藏。
        // 注意：启动时绝不调用 ShowOrMinimizeWindow，因为窗口已经按 --minimized 参数决定好了显示状态。
        if (_appConfig.AutoLaunchWithBgi)
        {
            if (!IsBgiRunning())
            {
                // BGI 未运行 → 启动监控等待
                StartBgiWatchTimer();
            }
            // BGI 已在运行：窗口状态已由 --minimized 参数决定，不做任何覆盖
        }

        try
        {
            await viewModel.InitializeAsync();
            if (e.Args.Contains("--restore-hidden-bgi") && viewModel.IsExecutorMode && viewModel.HideBgi)
                viewModel.StartCoordinatedBgi();
            _initializationReady.TrySetResult(true);
            if (_startContinuousPlanFromArguments)
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                    _ = _mainWindow?.Mistletoe.StartContinuousPlanFromCliAsync(_continuousPlanFromArguments)));
            }
        }
        catch (Exception ex)
        {
            _initializationReady.TrySetResult(false);
            RuntimeLog.WriteException("启动初始化", ex, false, "初始化失败，助手退出；未恢复");
            Shutdown(1);
        }
    }

    private void StartContinuousCliListener()
    {
        try
        {
            _continuousCliEvent = ContinuousCliCommandRelay.OpenSignal();
            _continuousCliCts = new CancellationTokenSource();
            var signal = _continuousCliEvent;
            var cancellation = _continuousCliCts.Token;
            _ = Task.Run(() =>
            {
                while (!cancellation.IsCancellationRequested)
                {
                    try
                    {
                        // 事件是低延迟唤醒；即使跨权限/会话导致事件信号丢失，
                        // 仍必须轮询命令文件，避免 BGI 已写入启动意图而助手永远不处理。
                        signal.WaitOne(1000);
                        if (!ContinuousCliCommandRelay.TryConsume(out var command) || command is null) continue;
                        _ = HandleContinuousCliCommandAsync(command);
                    }
                    catch (ObjectDisposedException) { break; }
                    catch { /* CLI relay failure is reported by the next explicit attempt */ }
                }
            }, CancellationToken.None);

            // BGI may publish before the assistant has finished constructing its window.
            if (ContinuousCliCommandRelay.TryConsume(out var pending) && pending is not null)
                _ = HandleContinuousCliCommandAsync(pending);
        }
        catch (Exception ex)
        {
            AddRelayLog("连续计划命令桥初始化失败：" + ex.Message);
        }
    }

    private static bool TryReadContinuousPlanArgument(string[] args, out string? planName)
    {
        planName = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], ContinuousCliCommandRelay.CommandArgument, StringComparison.OrdinalIgnoreCase))
                continue;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                planName = args[i + 1];
            return true;
        }
        return false;
    }

    private async Task HandleContinuousCliCommandAsync(ContinuousCliCommand command)
    {
        // 新启动的助手会先打开 relay，再加载配置和任务中心；命令必须等初始化完成，
        // 否则会用空的 BasicFlows 把一个有效的计划名误判为“找不到计划”。
        if (!await _initializationReady.Task.ConfigureAwait(false)) return;
        await Dispatcher.InvokeAsync(() =>
        {
            _ = _mainWindow?.Mistletoe.StartContinuousPlanFromCliAsync(command.PlanName);
        });
    }

    private static void AddRelayLog(string message)
    {
        try { System.Diagnostics.Debug.WriteLine("[槲寄生] " + message); }
        catch { }
    }

    /// <summary>为当前 Windows 账户登记最高可用权限的登录启动任务。</summary>
    internal static AutoStartupRegistrationResult RegisterAutoStartup(bool minimized = true, bool allowElevation = true)
        => WindowsAutoStartupRegistration.Apply(true, minimized, allowElevation);

    /// <summary>移除当前 Windows 账户的登录任务和本助手历史 Run 登记。</summary>
    internal static AutoStartupRegistrationResult UnregisterAutoStartup(bool allowElevation = true)
        => WindowsAutoStartupRegistration.Apply(false, false, allowElevation);

    /// <summary>
    /// 检测 BGI 进程是否正在运行（仅统计当前 Windows 会话，避免多用户下误判别会话的 BGI）。
    /// </summary>
    private static bool IsBgiRunning()
    {
        return Services.BgiProcessMonitor.GetCurrentSessionBgiProcesses().Length > 0;
    }

    /// <summary>
    /// 按"随 BGI 启动"的启动方式把助手显示到前台或静默托盘。
    /// AutoLaunchWithBgiMinimized=true → 静默缩小到托盘；false → 弹窗启动。
    /// </summary>
    private void ShowOrMinimizeWindow()
    {
        if (_mainWindow == null) return;
        var Minimized = _appConfig?.AutoLaunchWithBgiMinimized == true;
        ProbeLog($"ShowOrMinimizeWindow enter minimized={Minimized} mainWinVisible={_mainWindow.IsVisible}");
        if (Minimized)
        {
            // 静默启动：隐藏窗口到系统托盘
            _mainWindow.ShowInTaskbar = false;
            CancelWindowShow();
            _mainWindow.Hide();
            ProbeLog($"ShowOrMinimizeWindow -> 已执行 Hide（窗口藏到托盘）。IsVisible={_mainWindow.IsVisible}");
        }
        else
        {
            // 弹窗启动：显示窗口
            ShowMainWindowSafely();
            ProbeLog("ShowOrMinimizeWindow -> 已提交显示请求；失败/恢复结果见异常日志");
        }
    }

    /// <summary>
    /// 启动 BGI 进程监控定时器。当 BGI 启动时，自动启动助手（如果尚未启动到前台）。
    /// 幂等：已有监控则直接返回（避免叠加多个 Timer）。
    /// </summary>
    internal void StartBgiWatchTimer()
    {
        if (_bgiWatchTimer != null) return;
        _bgiWatchTimer = new Timer(_ =>
        {
            if (IsBgiRunning())
            {
                // BGI 已启动：把助手按配置方式启动（弹窗/静默托盘）
                Application.Current.Dispatcher.Invoke(() =>
                {
                    // 本机团购可能刚拉起 BGI，不能让延迟到达的自动弹窗挡住游戏。手动唤起仍走 ShowWindow。
                    if (_mainWindow != null && !_mainWindow.IsVisible && !_mainWindow.ViewModel.HasActivePurchaseRound)
                    {
                        ShowOrMinimizeWindow();
                    }
                });

                // 停止监控
                StopBgiWatchTimer();
            }
        }, null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    /// <summary>停止 BGI 监控定时器。</summary>
    internal void StopBgiWatchTimer()
    {
        _bgiWatchTimer?.Dispose();
        _bgiWatchTimer = null;
    }

    /// <summary>
    /// 随 BGI 启动开关的即时生效入口（设置页勾选时调用）。
    /// true：若 BGI 已在运行则立即按配置启动助手；否则启动监控等待 BGI 出现。
    /// false：停止监控。
    /// </summary>
    internal void SetAutoLaunchWithBgi(bool enabled)
    {
        ProbeLog($"SetAutoLaunchWithBgi enabled={enabled} bgiRunning={IsBgiRunning()} minimized={_appConfig?.AutoLaunchWithBgiMinimized}");
        if (enabled)
        {
            if (IsBgiRunning())
            {
                // BGI 已在运行 → 立即按配置处理助手
                Application.Current.Dispatcher.Invoke(ShowOrMinimizeWindow);
            }
            else
            {
                // BGI 未运行 → 启动监控等待
                StartBgiWatchTimer();
            }
        }
        else
        {
            StopBgiWatchTimer();
        }
    }

    /// <summary>
    /// 诊断探针日志：写入助手 exe 目录下 log/assistant_runtime.<date>.s<session>.log。
    /// 用于确认"随 BGI 启动"点击开关时窗口是否被 Hide/Show，定位闪退观感。
    /// 写入失败不影响主流程。
    /// </summary>
    private static void ProbeLog(string message)
    {
        try
        {
            var logDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "log");
            System.IO.Directory.CreateDirectory(logDir);
            var logPath = System.IO.Path.Combine(logDir, $"assistant_runtime.{DateTime.Now:yyyy-MM-dd}.s{System.Diagnostics.Process.GetCurrentProcess().SessionId}.log");
            System.IO.File.AppendAllText(logPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [AUTOLAUNCH_PROBE] {message}\n");
        }
        catch
        {
            // 文件写入失败不影响主流程
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_hostLauncherMode)
        {
            _hostLauncherMutex?.Dispose();
            base.OnExit(e);
            return;
        }
        CancelWindowShow();
        // A deliberate application exit must not be mistaken for a crash by the surviving BGI.
        try { _mainViewModel?.PreserveCoordinatedIntentOnAssistantExit(); }
        catch (Exception ex) { RuntimeLog.WriteLine("[联机恢复] 退出意图记录失败：" + ex.Message); }
        // 清理定时器
        _memoryLogTimer?.Dispose();
        StopBgiWatchTimer();

        try { _continuousCliCts?.Cancel(); } catch { }
        _continuousCliCts = null;
        try { _continuousCliEvent?.Dispose(); } catch { }
        _continuousCliEvent = null;

        // 释放托盘图标（未 Dispose 时系统托盘会保留图标资源，可能导致进程无法完全退出）
        _trayIcon?.Dispose();
        _trayIcon = null;

        // 奥黛塔桌宠清理（停轮询定时器/退订阅/关窗口），先于 ViewModel 销毁
        try { _mainWindow?.Pet?.Shutdown(); }
        catch { /* 退出路径不影响关进程 */ }

        // 正常退出只撤下进程内来源；先于宿主关闭，避免晚到查询误撤销持久自动许可。
        try { _mainWindow?.Mistletoe.PrepareForApplicationExit(); }
        catch (Exception ex) { RuntimeLog.WriteLine("[槲寄生] 退出清理失败：" + ex.Message); }

        // 释放 ViewModel 后台资源（SignalR 连接 / 业务定时器 / 进程监控），避免进程残留
        _mainViewModel?.Shutdown();
        _mainViewModel = null;

        // 设置入口已即时登记或移除；退出时不能使用启动时的旧配置反向删除登记。

        base.OnExit(e);
    }

    private void CreateTrayIcon()
    {
        _trayIcon = new TaskbarIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location),
            ToolTipText = "Nexus BGI 联机助手",
            Visibility = Visibility.Visible
        };

        // 双击显示窗口
        _trayIcon.TrayMouseDoubleClick += (_, _) => ShowWindow();

        // 右键菜单
        _trayIcon.ContextMenu = new System.Windows.Controls.ContextMenu();
        var showItem = new System.Windows.Controls.MenuItem { Header = "显示窗口" };
        showItem.Click += (_, _) => ShowWindow();
        _trayIcon.ContextMenu.Items.Add(showItem);
        var bgiItem = new System.Windows.Controls.MenuItem { Header = "显示 BGI" };
        _trayIcon.ContextMenu.Opened += (_, _) =>
        {
            var vm = _mainViewModel;
            bgiItem.Visibility = vm is { IsExecutorMode: true, HideBgi: true } ? Visibility.Visible : Visibility.Collapsed;
            bgiItem.Header = vm?.BgiTemporarilyVisible == true ? "隐藏 BGI" : "显示 BGI";
        };
        bgiItem.Click += async (_, _) =>
        {
            if (_mainViewModel is { IsExecutorMode: true, HideBgi: true } vm)
                await vm.ToggleBgiPresentationAsync();
        };
        _trayIcon.ContextMenu.Items.Add(bgiItem);
        var exitItem = new System.Windows.Controls.MenuItem { Header = "退出" };
        exitItem.Click += (_, _) =>
        {
            _trayIcon.Dispose();
            Shutdown();
        };
        _trayIcon.ContextMenu.Items.Add(exitItem);
    }

    private void ShowWindow()
    {
        if (_mainWindow != null)
        {
            ShowMainWindowSafely();
        }
    }

    /// <summary>
    /// 托盘「奥黛塔」子菜单：显示/隐藏、鼠标穿透（进入时气泡提示恢复方式）、任务状态面板。
    /// 穿透模式下桌宠连双击都不响应，本菜单是唯一解锁入口；SubmenuOpened 时同步勾选态。
    /// </summary>
    private void AddPetTrayMenu()
    {
        if (_trayIcon?.ContextMenu == null || _mainWindow?.Pet == null) return;
        var petMenu = new System.Windows.Controls.MenuItem { Header = "奥黛塔" };

        var togglePet = new System.Windows.Controls.MenuItem { Header = "显示奥黛塔", IsCheckable = true };
        togglePet.Click += (_, _) => _mainWindow.Pet.Enabled = togglePet.IsChecked;

        var clickThrough = new System.Windows.Controls.MenuItem { Header = "鼠标穿透（从本菜单恢复）", IsCheckable = true };
        clickThrough.Click += (_, _) =>
        {
            _mainWindow.Pet.ClickThrough = clickThrough.IsChecked;
            if (clickThrough.IsChecked)
            {
                ShowTrayBalloon("奥黛塔 · 鼠标穿透",
                    "奥黛塔与任务状态面板已完全穿透（点击会穿过它们）。回到本菜单取消勾选即可恢复交互。");
            }
        };

        var panel = new System.Windows.Controls.MenuItem { Header = "任务状态面板", IsCheckable = true };
        panel.Click += (_, _) => _mainWindow.Pet.PanelEnabled = panel.IsChecked;

        petMenu.Items.Add(togglePet);
        petMenu.Items.Add(clickThrough);
        petMenu.Items.Add(panel);
        // 打开子菜单时同步勾选态（桌宠可能在设置页/面板 ✕ 被改过）
        petMenu.SubmenuOpened += (_, _) =>
        {
            togglePet.IsChecked = _mainWindow.Pet.Enabled;
            clickThrough.IsChecked = _mainWindow.Pet.ClickThrough;
            panel.IsChecked = _mainWindow.Pet.PanelEnabled;
        };

        _trayIcon.ContextMenu.Items.Insert(0, petMenu);
    }

    /// <summary>托盘气泡通知（嘟嘟可异常告警用）。托盘图标不可用时静默忽略。</summary>
    internal void ShowTrayBalloon(string title, string message)
    {
        try
        {
            _trayIcon?.ShowBalloonTip(title, message, BalloonIcon.Warning);
        }
        catch
        {
            // 气泡显示失败不影响主流程
        }
    }

    /// <summary>
    /// 启动后台线程监听跨进程弹窗事件。
    /// 当用户再次点击"打开助手"时，第二个进程触发 EventWaitHandle，
    /// 本进程收到信号后将窗口弹窗到前台。
    /// </summary>
    private void StartShowWindowEventListener()
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    _showWindowEvent.Value.WaitOne();
                    Application.Current.Dispatcher.Invoke(ShowWindow);
                }
            }
            catch (ThreadAbortException)
            {
                // 应用退出时线程被中止，正常
            }
            catch (Exception ex)
            {
                RuntimeLog.WriteException("窗口唤起监听", ex, false, "监听线程已停止；未恢复");
            }
        })
        {
            IsBackground = true,
            Name = "ShowWindowEventListener"
        };
        thread.Start();
    }
}
