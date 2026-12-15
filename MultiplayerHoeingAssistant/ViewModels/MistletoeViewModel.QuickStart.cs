using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public sealed partial class MistletoeViewModel
{
    private DateTimeOffset _openedAt;
    private bool _explicitPlanLaunch;
    private QuickStartSettings? _launchQuickStart;
    private CancellationTokenSource? _quickStartWait;
    private bool _quickStartConsumed;

    private QuickStartSettings? _remoteQuickStart;
    private bool _remoteQuickStartPending;
    private Task _quickStartSave = Task.CompletedTask;
    internal bool HasPendingQuickStart => IsRemoteMode ? _remoteQuickStartPending : _quickStartWait is { IsCancellationRequested: false };
    public bool CanEditQuickStart => !IsRemoteMode || _remoteQuickStart != null && _quickStartSave.IsCompleted;
    public QuickStartSettings QuickStart => IsRemoteMode ? _remoteQuickStart ?? new() : _mainVm.QuickStart;
    public string QuickStartSummary => IsRemoteMode && _remoteQuickStart == null ? "需更新执行端" : !QuickStart.Enabled ? "" : QuickStart.Scheduled
        ? (QuickStart.RepeatDaily ? "每天 " : "") + QuickStart.TriggerTime
        : QuickStart.LimitWindow ? WorkflowTimeWindowPolicy.Display(QuickStart.Window) : "立即";

    // 在首帧前决定页面。后续初始化完成、托盘唤醒、用户切换页面均不再次导航。
    internal void PrepareFirstPage(AssistConfig config, DateTimeOffset openedAt, bool explicitPlan)
    {
        _openedAt = openedAt;
        _explicitPlanLaunch = explicitPlan;
        _launchQuickStart = !config.ObserverMode && config.QuickStart is { Enabled: true } settings ? settings : null;
        var page = _launchQuickStart != null ? AssistantFirstPage.TaskCenter : config.FirstPage;
        if (page == AssistantFirstPage.TaskCenter && !config.ObserverMode)
        {
            SelectedTabIndex = 1;
            _mainVm.CurrentPage = AppPage.Mistletoe;
        }
        else if (page == AssistantFirstPage.StartupCenter)
        {
            SelectedTabIndex = 0;
            _mainVm.CurrentPage = AppPage.Mistletoe;
        }
    }

    private void ApplyRemoteQuickStart(QuickStartSettings? settings, bool pending)
    {
        _remoteQuickStartPending = pending;
        if (_remoteQuickStart == settings) return;
        _remoteQuickStart = settings;
        _quickStartStatus = "";
        OnPropertyChanged(nameof(QuickStart));
        OnPropertyChanged(nameof(QuickStartSummary));
        OnPropertyChanged(nameof(QuickStartHint));
        OnPropertyChanged(nameof(CanEditQuickStart));
    }

    internal async Task<string?> SaveQuickStartAsync(QuickStartSettings expected, QuickStartSettings settings)
    {
        if (expected != QuickStart) return "快速启动设置已变化，请重新打开后再修改。";
        if (_remoteTarget is null)
            return _mainVm.IsExecutorMode && _mainVm.SaveStartupPreferences(_mainVm.FirstPage, settings)
                ? null : "快速启动保存失败，请稍后重试。";
        if (!CanEditQuickStart || _remoteAbandoned || _remoteRefreshPaused || _startupSettingsReloading)
            return "执行端快速启动暂不可编辑，请重新读取后再试。";
        try
        {
            var save = _mainVm.RequestRemoteCenterAsync(_remoteTarget, "startup.quickStart.save", settings,
                RemoteCenterProtocol.QuickStartRevision(expected));
            _quickStartSave = save;
            OnPropertyChanged(nameof(CanEditQuickStart));
            var reply = await save;
            if (reply.Status != "ok") return string.IsNullOrEmpty(reply.Message) ? "执行端保存结果未确认，请重新读取。" : reply.Message;
            if (reply.Revision != RemoteCenterProtocol.QuickStartRevision(settings))
                return "执行端快速启动设置未确认，请重新读取。";
            ApplyRemoteQuickStart(settings, expected == settings && _remoteQuickStartPending);
            return null;
        }
        catch (Exception ex) { return "执行端保存结果未确认：" + ex.Message; }
        finally { OnPropertyChanged(nameof(CanEditQuickStart)); }
    }

    private string _quickStartStatus = "";
    public string QuickStartHint => IsRemoteMode && _remoteQuickStart == null ? "请更新执行端助手后重新连接，以设置快速启动。"
        : string.IsNullOrEmpty(_quickStartStatus)
        ? "打开助手后直接进入任务中心，跳过启动中心。点击设置计划表和执行时间。" : _quickStartStatus;

    private void CancelQuickStart()
    {
        _quickStartConsumed = true;
        if (_quickStartWait is not { IsCancellationRequested: false } wait) return;
        wait.Cancel();
        QuickStartFeedback("已取消本次快速启动等待。");
    }

    internal void QuickStartFeedback(string text, bool error = false)
    {
        _quickStartStatus = text;
        OnPropertyChanged(nameof(QuickStartHint));
        if (error) TaskCenter.ShowInlineActionFeedback("快速启动 · " + text, true);
        _mainVm.AddLog("[快速启动] " + text);
    }

    private void StartQuickPlanOnce()
    {
        if (_quickStartConsumed || _startupClosing || IsRemoteMode || !_mainVm.IsExecutorMode
            || _launchQuickStart is not { } settings || settings != QuickStart) return;
        _quickStartConsumed = true;
        if (settings.Validate() is { } error) { QuickStartFeedback(error, true); return; }
        var plan = TaskCenter.BasicFlows.FirstOrDefault(item => item.WorkflowId == settings.WorkflowId && item.CanStart);
        if (plan is null) { QuickStartFeedback("原计划表不存在或不可用，请重新选择。", true); return; }
        TaskCenter.SelectFlowCommand.Execute(plan);
        if (settings.FirstDue(_openedAt) is not { } due)
        {
            QuickStartFeedback($"打开助手时不在 {QuickStartSummary} 内，本次不执行。");
            return;
        }
        _quickStartWait = new CancellationTokenSource();
        _ = RunQuickPlanAsync(settings, due, _quickStartWait);
    }

    private async Task RunQuickPlanAsync(QuickStartSettings settings, DateTime due, CancellationTokenSource wait)
    {
        var ct = wait.Token;
        try
        {
            while (true)
            {
                if (settings.Scheduled && due > DateTime.Now)
                {
                    var name = TaskCenter.BasicFlows.FirstOrDefault(item => item.WorkflowId == settings.WorkflowId)?.Name;
                    QuickStartFeedback($"等待 {due:MM-dd HH:mm} 执行「{name}」，关闭快速启动可取消等待。");
                    // 使用本地日历时间，休眠或调钟后重新核对，避免按固定 24 小时累加。
                    while ((due - DateTime.Now) is { TotalMilliseconds: > 0 } remaining)
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, remaining.TotalSeconds)), ct);
                }
                ct.ThrowIfCancellationRequested();
                if (!_mainVm.IsExecutorMode || _startupClosing || settings != QuickStart) return;
                try { await SubmitQuickPlanAsync(settings, due, ct); }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    QuickStartFeedback(ex.Message, true);
                }
                if (settings.NextDue(due, DateTime.Now) is not { } next) return;
                due = next;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _quickStartWait = null;
            wait.Dispose();
        }
    }

    private async Task SubmitQuickPlanAsync(QuickStartSettings settings, DateTime due, CancellationToken ct)
    {
        TaskCenter.RefreshCommand.Execute(null);
        var plan = TaskCenter.BasicFlows.FirstOrDefault(item => item.WorkflowId == settings.WorkflowId && item.CanStart);
        if (plan is null) { QuickStartFeedback("计划表已删除或不可用，请重新选择。", true); return; }
        if (!_mainVm.CanQuickStart || IsRunning || TaskCenter.ActiveRuns.Any(run => run.BlocksNewStart))
        {
            QuickStartFeedback("助手正在切换配置、等待确认或已有任务运行，本次未启动。", true);
            return;
        }
        if (TaskCenter.Editing is { HasUnsavedChanges: true } draft && draft.Draft.WorkflowId == plan.WorkflowId)
        {
            QuickStartFeedback("计划表还有未保存的修改，本次未启动。", true);
            return;
        }

        QuickStartFeedback($"正在核对「{plan.Name}」的执行条件…");
        var source = StartupSourceIntent.Startup();
        // 直接向任务中心登记，沿用自动来源的停止校验和受理去重，不运行启动中心的节点。
        var key = settings.Scheduled ? $"quick:{plan.WorkflowId}:{due:yyyyMMddHHmm}" : "quick:" + source.IntentId;
        var waiting = false;
        while (true)
        {
            var authority = await source.GetOrCheckAsync(RefreshStartupSourceAsync, true, ct);
            ct.ThrowIfCancellationRequested();
            if (settings != QuickStart || _startupClosing) return;
            if (!_mainVm.CanQuickStart || IsRunning)
            {
                QuickStartFeedback("当前正在切换房间、配置或执行其他流程，本次未启动。", true);
                return;
            }
            var result = await _mainVm.TaskCenterHost.RegisterHandoffAsync(new StartupHandoffRequest
            {
                StopAuthority = authority, ExecutionId = source.IntentId, IntentKey = key,
                IsQuickStart = true, StepId = "quickStart", WorkflowId = plan.WorkflowId, IntentNote = "快速启动 · " + plan.Name
            }, ct);
            if (result.Outcome != HandoffOutcome.Rejected || result.ReasonCode is not
                (HandoffReasonCodes.NotReady or HandoffReasonCodes.StatusUncertain))
            {
                TaskCenter.RefreshCommand.Execute(null);
                var status = result.Outcome switch
                {
                    HandoffOutcome.Accepted => "已受理",
                    HandoffOutcome.AlreadyAccepted => "已受理过，不重复启动",
                    _ => "未受理"
                };
                QuickStartFeedback($"「{plan.Name}」{status}。{result.Reason}", result.Outcome == HandoffOutcome.Rejected);
                return;
            }
            if (!waiting) QuickStartFeedback("等待恢复后重试。" + result.Reason);
            waiting = true;
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }
}
