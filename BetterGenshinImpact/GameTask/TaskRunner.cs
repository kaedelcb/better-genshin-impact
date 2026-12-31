using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoArtifactsGroupPurchasing;

using BetterGenshinImpact.View;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Simulator;
using BetterGenshinImpact.Helpers;
using Wpf.Ui.Violeta.Controls;
using static BetterGenshinImpact.GameTask.Common.TaskControl;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.Notification;
using BetterGenshinImpact.Service.Notification.Model.Enum;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Service.OneDragon;
using Vanara.PInvoke;
namespace BetterGenshinImpact.GameTask;

/// <summary>
/// 用于以独立任务的方式执行任意方法
/// </summary>
public class TaskRunner
{
    private readonly ILogger<TaskRunner> _logger = App.GetLogger<TaskRunner>();

    // private readonly DispatcherTimerOperationEnum _timerOperation = DispatcherTimerOperationEnum.None;

    public TaskRunner()
    {
    }

    // public TaskRunner(DispatcherTimerOperationEnum timerOperation)
    // {
    //     _timerOperation = timerOperation;
    // }
    
    /// <summary>
    /// 加锁并独立运行任务
    /// </summary>
    /// <param name="action"></param>
    /// <param name="resetCancellationContext">任务开始时是否重建 CancellationContext。</param>
    /// <param name="clearCancellationContextOnLockFailure">获取信号量锁失败时是否清理 CancellationContext。</param>
    /// <param name="job">[A2] 作业描述符：非空时登记进 JobRegistry 并随执行推进状态；null = 不登记（旧行为）。</param>
    /// <returns>[A1.1] 显式执行结果：RejectedSlotBusy = 槽位被占本次未执行（旧行为仅 ERR 日志静默返回）。</returns>
    /// <param name="requireGame">false = 不依赖游戏的任务（如纯 Shell 配置组）：截图器未启动时不报错、不激活游戏窗口。</param>
    public async Task<TaskRunResult> RunCurrentAsync(Func<Task> action, bool resetCancellationContext = true, bool clearCancellationContextOnLockFailure = false, string? soloTaskName = null, JobDescriptor? job = null, bool requireGame = true, bool confirmColdStartForeground = false)
    {
        if (job?.ParentJobId is { } parent && ExecutionScope.Current?.Descriptor.JobId != parent)
            return TaskRunResult.RejectedSlotBusy;
        if (job == null && ExecutionScope.Current?.Descriptor.Kind == JobKind.OneDragon)
            job = new JobDescriptor(JobKind.Solo, soloTaskName ?? "一条龙前置或收尾",
                JobSource.OneDragonInternal, ParentJobId: ExecutionScope.Current.Descriptor.JobId,
                // [R5 批次 7] 隐含子作业**继承运行身份**：否则其 WorkflowRunId 为空，退出凭证无法按 run 追溯它。
                WorkflowRunId: ExecutionScope.Current.Descriptor.WorkflowRunId);
        // [A2 统一注册表] 登记点在抢锁之前：连"被拒"也是注册表里的一条事实（Rejected 终态），不再静默丢失。
        // 观察性故障不影响执行：登记/推进全部容错留痕。
        // [A2.4] job.JobId 非空 = 认领协调器入队时已建的 Queued 作业（taskHandle==jobId 别名）；
        // 认领失败（注册表登记被容错跳过等）退化新建，日志留痕。
        BgiJob? registeredJob = null;
        if (job != null)
        {
            try
            {
                if (job.JobId is { } adoptId)
                {
                    registeredJob = JobRegistry.Instance.Query(adoptId);
                    if (registeredJob == null)
                    {
                        _logger.LogWarning("[JobRegistry] 认领作业不存在（退化新建）: jobId={JobId} name={Name}", adoptId, job.Name);
                        registeredJob = JobRegistry.Instance.Submit(job.Kind, job.Name, job.Source, job.Generation, job.IdempotencyKey, job.ParentJobId, job.JobId, job.ExecutionIdentity,
                            job.RequestFingerprint, job.RequestOperation, job.RetainUntilAcknowledged).Job;
                    }
                }
                else
                {
                    var submission = JobRegistry.Instance.Submit(job.Kind, job.Name, job.Source, job.Generation, job.IdempotencyKey, job.ParentJobId, identity: job.ExecutionIdentity,
                        requestFingerprint: job.RequestFingerprint, requestOperation: job.RequestOperation,
                        retainUntilAcknowledged: job.RetainUntilAcknowledged);
                    if (submission.Adopted) return TaskRunResult.RejectedSlotBusy;
                    registeredJob = submission.Job;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[JobRegistry] 作业登记失败（不影响执行）: {Name}", job.Name);
            }
        }

        // A duplicate may refer to somebody else's running/terminal attempt. Never execute
        // it again or overwrite its outcome with this caller's admission failure.
        if (registeredJob != null && (registeredJob.IsTerminal ||
            registeredJob.State != JobState.Queued && ExecutionScope.Current?.Descriptor.JobId != registeredJob.JobId))
            return TaskRunResult.RejectedSlotBusy;
        ExecutionScope? ownedScope = null;
        try
        {
            if (ExecutionScope.Current == null)
                ownedScope = ExecutionScope.Start(job ?? new JobDescriptor(JobKind.Solo, soloTaskName ?? "未命名", JobSource.Ui));
        }
        catch (InvalidOperationException ex)
        {
            if (registeredJob != null)
                TryRegistryTerminal(registeredJob.JobId, JobState.Rejected, JobErrorCodes.TaskBusy, ex.Message, false);
            return TaskRunResult.RejectedSlotBusy;
        }
        using var rootLifetime = ownedScope;
        var scope = ExecutionScope.Current!;
        // 加锁
        var hasLock = await TaskSemaphore.WaitAsync(0);
        if (!hasLock)
        {
            _logger.LogError("任务启动失败：当前存在正在运行中的独立任务，请不要重复执行任务！");
            if (registeredJob != null)
            {
                TryRegistryTerminal(registeredJob.JobId, JobState.Rejected, JobErrorCodes.TaskBusy, "任务槽位被占用，未执行", false);
            }
            if (clearCancellationContextOnLockFailure)
            {
                CancellationContext.Instance.Clear();
            }
            return TaskRunResult.RejectedSlotBusy;
        }
        // The logical root owns admission across all of its leaf tasks.
        if (!scope.IsCurrentOwner)
        {
            TaskSemaphore.Release();
            var stopped = scope.Result == TaskRunResult.Preempted ? TaskRunResult.Preempted : TaskRunResult.Cancelled;
            if (registeredJob != null)
                TryRegistryTerminal(registeredJob.JobId, JobState.Cancelled,
                    stopped == TaskRunResult.Preempted ? JobErrorCodes.Preempted : JobErrorCodes.CancelledUser, null, true);
            return stopped;
        }
        if (registeredJob != null)
        {
            TryRegistryTransition(registeredJob.JobId, JobState.Running);
        }
        // 独立任务身份：拿锁成功后立即写入，保证 ext 观察器 200ms 边沿（task.started）与
        // task.status 查询都能读到任务名；finally 中随任务结束清空。
        // 配置组/一条龙等路径不传 soloTaskName（默认 null），行为不变。
        RunnerContext.Instance.SoloTaskName = soloTaskName;
        // [ext事件直挂] task.started 逐次必达：观察器 200ms 边沿会漏掉连续条目的快速切换，
        // 由引擎直接发布（理由详见 ExternalInterfaceEventHub.PublishTaskStarted 注释）
        BetterGenshinImpact.Service.ExternalInterface.ExternalInterfaceEventHub.Instance.PublishTaskStarted(soloTaskName);
        var faulted = false; // [A2] catch(Exception) 命中标记，供注册表终态判定
        var reportedSkipped = false; // R4.7 通道上报正常跳过标记（finally 内赋值，方法尾返回消费）
        var failuresBefore = scope.FailureCount;
        var interrupted = false;
        var wasCancelled = false;
        var purchaseGroup = requireGame ? scope.Purchase : null;
        string? purchaseError = null;
        // 热启动团购也要在换队脚本之前完成前台交接。未确认前连收尾的全局抬键都不能发给其他窗口。
        var inputPrepared = !confirmColdStartForeground;
        try
        {
            _logger.LogInformation("→ {Text}", string.IsNullOrEmpty(soloTaskName) ? "任务启动！" : soloTaskName + "，任务启动！");
            
            // 初始化
            if (requireGame || TaskContext.Instance().IsInitialized)
            {
                if (purchaseGroup != null) await purchaseGroup.WaitForInputAsync(CancellationContext.Instance.Token);
                var purchase = requireGame ? ArtifactsGroupPurchasingScope.Current : null;
                var purchaseRuntime = purchase is { Preparing: true }
                    && TaskContext.Instance().Runtime is { Kind: GameRuntimeKind.Win32Window, Window.RequiresForeground: true } game
                    && TaskContext.Instance().Config.OtherConfig.RestoreFocusOnLostEnabled ? game : null;
                if (confirmColdStartForeground || purchaseRuntime != null)
                {
                    inputPrepared = false;
                    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(scope.Token, CancellationContext.Instance.Token);
                    scope.ThrowIfStopped();
                    lifetime.Token.ThrowIfCancellationRequested();
                    PrepareTaskWindow(activateGame: false);
                    if (purchaseRuntime != null)
                        await PurchaseForeground.PrepareAsync(purchase!, purchaseRuntime, lifetime.Token, settleMs: 500);
                    else
                        await ConfirmColdStartForegroundAsync(scope, lifetime.Token);
                    lifetime.Token.ThrowIfCancellationRequested();
                    inputPrepared = true;
                    InputHub.ReleaseAll();
                    lifetime.Token.ThrowIfCancellationRequested();
                }
                else
                {
                    Init();
                }
            }
            // 团购的启动令牌已由 RunMulti 绑定执行根。交接期间的游戏退出不能被 Set 重置。
            if (resetCancellationContext && purchaseGroup == null)
            {
                CancellationContext.Instance.Set();
            }
            RunnerContext.Instance.Clear();
            // 组内前后项目、账号校验和后台伴随输入同样受团购暂停及原窗口约束。
            using var purchaseInput = purchaseGroup == null ? null : PurchaseInput.Begin(CancellationContext.Instance.Token);
            async Task RunPreparedAsync()
            {
                if (purchaseGroup != null)
                {
                    await purchaseGroup.WaitForInputAsync(CancellationContext.Instance.Token);
                    inputPrepared = true;
                }
                BeginEnvironmentRecovery(CancellationContext.Instance.Token);
                using var runningForeground = requireGame
                    ? RunningTaskForegroundRecovery.Begin(scope, TaskContext.Instance().Runtime, CancellationContext.Instance.Token)
                    : null;
                await action();
            }
            if (purchaseGroup == null) await RunPreparedAsync();
            else
            {
                inputPrepared = false;
                var token = CancellationContext.Instance.Token;
                await purchaseGroup.WaitForInputAsync(token);
                await ExpectedUidGate.RunPurchaseGroupAsync(ArtifactsGroupPurchasingScope.Current!.Context,
                    scope.ExpectedUid, token, RunPreparedAsync);
            }
        }
        catch (NormalEndException e)
        {
            Notify.Event(NotificationEvent.TaskCancel).Success("任务手动取消，或正常结束");
            _logger.LogInformation("任务中断:{Msg}", e.Message);
            if (RunnerContext.Instance.IsContinuousRunGroup)
            {
                // 连续执行时，抛出异常，终止执行
                throw;
            }
        }
        catch (PurchaseEnvironmentLostException) when (purchaseGroup != null)
        {
            purchaseGroup.ObserveWindowLoss();
            _logger.LogWarning("团购原窗口已失效，停止本组输入并保留当前派工进度");
        }
        catch (ArtifactsGroupPurchasingIncompleteException ex) when (purchaseGroup != null
            && ex.Message.StartsWith("团购前台恢复超时", StringComparison.Ordinal))
        {
            // 前台闸门位于原生团购任务调用之前，不能依赖 AutoArtifactsGroupPurchasingTask.Start
            // 的 catch 回报。直接把当前派工标成成员失败，让协调服隔离该小号并释放本轮席位。
            faulted = true;
            scope.Observe(TaskRunResult.Failed);
            purchaseError = JobErrorCodes.TaskStartFailed;
            try
            {
                if (ArtifactsGroupPurchasingScope.Current is { } round)
                    await round.Channel.ReportAsync(round.Context,
                        new ArtifactsGroupPurchasingReport(ArtifactsGroupPurchasingPhase.Failed, Reason: ex.Message),
                        CancellationToken.None);
            }
            catch (Exception reportError)
            {
                _logger.LogWarning(reportError, "团购前台恢复失败回报未确认，继续按任务失败收口");
            }
            _logger.LogWarning("团购小号前台恢复超时，已回报成员失败并隔离当前席位：{Reason}", ex.Message);
        }
        catch (Exception ex) when (purchaseGroup != null && ex is AccountMismatchException or PrerequisiteFailedException)
        {
            inputPrepared = false;
            faulted = true;
            scope.Observe(TaskRunResult.Failed);
            purchaseError = ex is PrerequisiteFailedException failure ? failure.Code : JobErrorCodes.AccountMismatch;
            _logger.LogWarning("本轮团购未通过账号校验，停止该组后续操作：{Reason}", ex.Message);
            throw;
        }
        catch (OperationCanceledException) when (purchaseGroup is { Stopped: false })
        {
            // 截图器丢失会取消叶子令牌。步骤自身取消也不能当成本机手动撤回。
            faulted = true;
            scope.Observe(TaskRunResult.Failed);
            _logger.LogWarning("团购任务中断，正在核对原窗口与停止状态");
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
            if (CoordinatedHoeingScope.Current?.RecoveredGameIsReady?.Invoke() != true || !scope.IsCurrentOwner)
                Notify.Event(NotificationEvent.TaskCancel).Success("任务被手动取消");
            _logger.LogInformation("任务中断:{Msg}", "任务被取消");
            if (RunnerContext.Instance.IsContinuousRunGroup)
            {
                // 连续执行时，抛出异常，终止执行
                throw;
            }
        }
        catch (Exception e)
        {
            faulted = true;
            scope.Observe(TaskRunResult.Failed);
            Notify.Event(NotificationEvent.TaskError).Error("任务执行异常", e);
            _logger.LogError(e.Message);
            _logger.LogDebug(e.StackTrace);
        }
        finally
        {
            // 任务是否被取消需在 CancellationContext.Clear() 之前捕获（Clear 后 IsDisposed=true 不可读）
            try
            {
                var cancellationContext = CancellationContext.Instance;
                wasCancelled = !cancellationContext.IsDisposed && cancellationContext.WasCancelled;
            }
            catch
            {
                // 读取失败按未取消处理，不影响收尾
            }

            faulted |= scope.FailureCount > failuresBefore;
            wasCancelled |= interrupted || !scope.IsCurrentOwner;
            if (purchaseGroup != null)
            {
                if (purchaseGroup.Stopped)
                {
                    wasCancelled = true;
                    faulted = false;
                }
                else if (purchaseGroup.EnvironmentLost || wasCancelled)
                {
                    wasCancelled = false;
                    faulted = true;
                    if (purchaseGroup.EnvironmentLost)
                    {
                        inputPrepared = false;
                        purchaseError = PurchaseEnvironmentLostException.Code;
                    }
                    scope.Observe(TaskRunResult.Failed);
                }
            }
            if (wasCancelled && scope.Result != TaskRunResult.Preempted) scope.Observe(TaskRunResult.Cancelled);
            try { await EndEnvironmentRecoveryAsync(); }
            catch (Exception ex)
            {
                faulted = true;
                scope.Observe(TaskRunResult.Failed);
                _logger.LogError(ex, "环境恢复监控清理失败，继续释放任务槽位");
            }
            try { End(inputPrepared); }
            catch (Exception ex)
            {
                faulted = true;
                scope.Observe(TaskRunResult.Failed);
                _logger.LogError(ex, "任务清理失败，仍释放本任务槽位");
            }
            _logger.LogInformation("→ {Text}", string.IsNullOrEmpty(soloTaskName) ? "任务结束" : soloTaskName + "，任务结束");
            MemoryLog.Sample(_logger, "任务收尾");

            // [传送标记] 任务结束 = 位置上下文结束：清空快速传送"上次成功传送地图"标记，
            // 下一次任务首传走切区（保守），避免跨任务陈旧标记误跳过（teleport-fastdrag-skip-last-successful-map spec）。
            TpTaskFastDrag.ResetLastSuccessfulTeleportMap();

            CancellationContext.Instance.Clear();
            // 独立任务身份随任务结束清空（Clear() 不动此字段，避免 :72 启动处 Clear() 误清刚写入的名字）
            RunnerContext.Instance.SoloTaskName = null;
            RunnerContext.Instance.Clear();

            // [A2 统一注册表] 终态登记先于槽位释放/事件发布（总计划 §6.3：终态登记先于终态事件）。
            // 判定依据 wasCancelled/faulted 两个事实源；NormalEndException 的"手动取消或正常结束"
            // 固有歧义不在此消解（与 task.stopped(wasCancelled) 的既有口径一致）。
            // R4.7 结果通道消费（D6：注册表适配层在子项终态提交前消费）——龙内子项显式上报的
            // 正常跳过在注册表分别表达（既不记成功执行也不记失败）；失败/取消仍走既有 faulted/wasCancelled 路径。
            var itemResultChannel = BetterGenshinImpact.GameTask.Common.OneDragonItemResultChannel.Current;
            reportedSkipped = !faulted && !wasCancelled
                && itemResultChannel?.Outcome == BetterGenshinImpact.GameTask.Common.OneDragonItemOutcome.SkippedNormal;
            if (registeredJob != null)
            {
                TryRegistryTerminal(registeredJob.JobId,
                    faulted ? JobState.Failed : wasCancelled ? JobState.Cancelled : reportedSkipped ? JobState.Skipped : JobState.Succeeded,
                    faulted ? purchaseError ?? JobErrorCodes.TaskStartFailed : wasCancelled ? (scope.Result == TaskRunResult.Preempted ? JobErrorCodes.Preempted : scope.StopReason) : reportedSkipped ? JobErrorCodes.SkippedNormal : null,
                    reportedSkipped ? itemResultChannel?.Reason : null, wasCancelled);
            }

            // 释放锁
            if (hasLock)
            {
                TaskSemaphore.Release();
                // [切片7·唯一挂载点] 槽位释放全局信号：只读 fire-and-forget，零订阅者零扇出，单机零感知。
                // 协调器/助手 settle 判定统一靠它；手动任务结束同样触发（spec §4.3 有意设计）。
                BetterGenshinImpact.Service.ExternalInterface.ExternalInterfaceEventHub.Instance.PublishTaskSlotReleased();
                // [ext事件直挂] task.stopped 逐次必达（与 task.started 同款理由，见 PublishTaskStarted 注释）
                BetterGenshinImpact.Service.ExternalInterface.ExternalInterfaceEventHub.Instance.PublishTaskStopped(wasCancelled);
            }
        }

        return faulted ? TaskRunResult.Failed : wasCancelled ? scope.Result : reportedSkipped ? TaskRunResult.Skipped : TaskRunResult.Ran;
    }

    public void FireAndForget(Func<Task> action)
    {
        Task.Run(() => RunCurrentAsync(action));
    }

    public async Task<TaskRunResult> RunThreadAsync(Func<Task> action, string? soloTaskName = null, JobDescriptor? job = null, bool requireGame = true, bool confirmColdStartForeground = false)
    {
        return await Task.Run(() => RunCurrentAsync(action, soloTaskName: soloTaskName, job: job, requireGame: requireGame,
            confirmColdStartForeground: confirmColdStartForeground));
    }

    internal static bool NeedsColdStartForegroundConfirmation(JobDescriptor descriptor, GameRuntimeKind runtimeKind,
        bool runtimeRunning, Func<bool> hasGameWindow)
        => descriptor.Kind == JobKind.Group && descriptor.Source is JobSource.V2 or JobSource.Ext
            && runtimeKind == GameRuntimeKind.Win32Window && !runtimeRunning && !hasGameWindow();

    public async Task RunSoloTaskAsync(ISoloTask soloTask, JobSource source = JobSource.Ui, JobDescriptor? job = null)
    {
        ExecutionScope? owned = null;
        try
        {
            if (ExecutionScope.Current == null)
                owned = ExecutionScope.Start(job ?? new JobDescriptor(JobKind.Solo, soloTask.Name, source));
        }
        catch (InvalidOperationException ex) { _logger.LogWarning(ex, "独立任务未获执行权: {Name}", soloTask.Name); return; }
        using var root = owned;
        ExecutionScope.Current!.SetCheckpoint(new SuspendContextCapture.Snapshot(
            "solo", null, 0, null, soloTask.Name, null, null, null,
            soloTask.Name == BetterGenshinImpact.GameTask.AutoOnline.NotifyOnlineTask.TaskName));
        // 启动等待之前先进行取消操作的初始化，便于在任务开始前终止任务.
        CancellationContext.Instance.Set();

        // 没启动的时候先启动
        bool waitForMainUi = soloTask.Name != "自动七圣召唤" && !soloTask.Name.Contains("自动音游") &&
                             !soloTask.Name.Contains("幽境危战");
        var startupResult = await ScriptService.StartGameTask(waitForMainUi);
        if (startupResult != TaskRunResult.Ran)
        {
            _logger.LogInformation("独立任务未通过启动准备: {Name}，结果: {Result}", soloTask.Name, startupResult);
            ExecutionScope.Current!.Observe(startupResult);
            CancellationContext.Instance.Clear();
            return;
        }
        
        var outcome = await Task.Run(() => RunCurrentAsync(
            async () => await soloTask.Start(CancellationContext.Instance.Cts.Token),
            resetCancellationContext: false,
            clearCancellationContextOnLockFailure: true,
            soloTaskName: soloTask.Name,
            job: job ?? new JobDescriptor(JobKind.Solo, soloTask.Name, source)));
        if (job?.RetainUntilAcknowledged == true || job?.Source == JobSource.Ext) ExecutionScope.Current!.Observe(outcome);
    }

    /// <summary>[A2] 注册表状态推进的容错留痕包装：观察性故障绝不影响任务执行（纪律 §3）。</summary>
    private void TryRegistryTransition(Guid jobId, JobState state)
    {
        try
        {
            if (state == JobState.Running)
            {
                JobRegistry.Instance.TryMarkRunning(jobId);
            }
            else
            {
                JobRegistry.Instance.TryMarkCancelling(jobId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[JobRegistry] 作业状态推进失败（不影响执行）: {JobId} → {State}", jobId, state);
        }
    }

    /// <summary>[A2] 注册表终态登记的容错留痕包装。</summary>
    private void TryRegistryTerminal(Guid jobId, JobState terminal, string? errorCode, string? errorMessage, bool wasCancelled)
    {
        try
        {
            JobRegistry.Instance.TryMarkTerminal(jobId, terminal, errorCode, errorMessage, wasCancelled);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[JobRegistry] 作业终态登记失败（不影响执行）: {JobId} → {State}", jobId, terminal);
        }
    }

    public void Init()
    {
        PrepareTaskWindow();
        Thread.Sleep(500);
        // 任务启动前释放上一任务、用户操作或实时触发器遗留的按键。
        InputHub.ReleaseAll();
    }

    private void PrepareTaskWindow(bool activateGame = true)
    {
        if (!TaskContext.Instance().IsInitialized)
        {
            UIDispatcherHelper.Invoke(() => { Toast.Warning("请先在启动页，启动截图器再使用本功能"); });
            throw new InvalidOperationException("请先在启动页，启动截图器再使用本功能");
        }

        // 进入任务模式：用户开启的实时触发器在下一帧停用，任务期间只运行任务或脚本通过 AddTrigger 启用的触发器
        TaskTriggerDispatcher.Instance().BeginTask();

        // 清空实时任务触发器并复位当前运行环境的遮罩状态
        TaskTriggerDispatcher.Instance().ClearTriggers();
        var runtime = TaskContext.Instance().Runtime;
        runtime?.MaskWindowMapState.Reset();
        runtime?.MaskWindowDrawingBoard.ClearAll();

        // 激活原神窗口；远程冷启动由下面的交接流程负责。
        if (activateGame) SystemControl.ActivateWindow();
    }

    private async Task ConfirmColdStartForegroundAsync(ExecutionScope scope, CancellationToken ct)
    {
        var runtime = TaskContext.Instance().Runtime;
        if (runtime?.Window is not { RequiresForeground: true } window)
            throw new InvalidOperationException("远程冷启动后未绑定原神窗口，未执行配置组");

        void VerifyTarget()
        {
            ct.ThrowIfCancellationRequested();
            scope.ThrowIfStopped();
            if (!ReferenceEquals(TaskContext.Instance().Runtime, runtime) || !window.IsAlive
                || !RemoteGameForeground.IsBoundWindow(window))
                throw new InvalidOperationException("远程冷启动的游戏窗口已失效，未执行配置组");
        }

        // 先等遮罩与启动界面稳定，再确认实际前台；最多重试 10 秒。
        await Task.Delay(500, ct);
        VerifyTarget();
        LogColdStartFocus(window.Handle, "确认前", 0);
        var overlayRecovery = new RemoteStartOverlayRecovery();
        var result = await UidFocusPreparation.WaitAsync(
            () => overlayRecovery.PrepareGameForeground(window, VerifyTarget, _logger),
            () => { VerifyTarget(); return window.IsForeground; }, ct);
        VerifyTarget();
        var focused = result.Focused && window.IsForeground;
        LogColdStartFocus(window.Handle, focused ? "确认成功" : "确认失败", result.ActivationAttempts);
        VerifyTarget();
        if (!focused || !window.IsForeground)
            throw new InvalidOperationException("远程冷启动后原神未获得前台焦点，未执行配置组");
    }

    private void LogColdStartFocus(nint gameHandle, string stage, int attempts)
    {
        // 仅观测目标窗口的键盘布局；不切换输入法，也不记录用户输入内容。
        var thread = User32.GetWindowThreadProcessId(gameHandle, out _);
        var layout = thread == 0 ? IntPtr.Zero : (IntPtr)User32.GetKeyboardLayout(thread);
        _logger.LogInformation("[远程冷启动焦点] {Stage} 目标窗口={Target} 前台窗口={Foreground} 前台进程={Process} 游戏键盘布局=0x{Layout:X} 激活重试={Attempts}",
            stage, gameHandle, SystemControl.GetForegroundWindowHandle(), SystemControl.GetActiveByProcess(), layout.ToInt64(), attempts);
    }

    public void End() => End(releaseInput: true);

    private void End(bool releaseInput)
    {
        // 退出任务模式，下一帧按用户配置恢复实时触发器。
        // 放在最前面：即使截图器已在任务中停止，也要保证下次启动后不再停留在任务模式
        TaskTriggerDispatcher.InstanceNullable()?.EndTask();

        if (!TaskContext.Instance().IsInitialized)
        {
            return;
        }

        if (releaseInput) InputHub.ReleaseAll();

        // 还原实时任务触发器
        TaskTriggerDispatcher.Instance().ClearTriggers();
        var runtime = TaskContext.Instance().Runtime;
        runtime?.MaskWindowMapState.Reset();
        runtime?.MaskWindowDrawingBoard.ClearAll();
        HtmlMaskWindow.CloseTaskWindows();
    }

}
