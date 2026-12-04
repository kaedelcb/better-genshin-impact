using System.Diagnostics;
using System.IO;
using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public sealed partial class MistletoeViewModel
{
    private const string StartupBgiCatalogConnect = "startup.bgiCatalog.connect";
    private bool _startupBgiEditorVisible = true;
    private bool _remoteSupportsStartupBgiLaunchModes;
    private StartupBgiCatalogRequest? _startupBgiCatalogRequest;

    internal bool SupportsStartupBgiLaunchModes => !IsRemoteMode || _remoteSupportsStartupBgiLaunchModes;
    internal const string UnsupportedStartupBgiLaunchModesMessage = "执行端尚不支持新的 BGI 启动方式；请更新并重新读取。旧自定义参数仍可编辑。";

    private void UpdateStartupBgiLaunchModeSupport(RemoteStartupSnapshot snapshot)
    {
        if (!IsRemoteMode || _remoteSupportsStartupBgiLaunchModes == snapshot.StartupBgiLaunchModesV1) return;
        _remoteSupportsStartupBgiLaunchModes = snapshot.StartupBgiLaunchModesV1;
        if (!SupportsStartupBgiLaunchModes) CancelStartupBgiCatalog();
        foreach (var step in AllStepVms(RootChain).Where(s => s.Kind == StartupStepKinds.StartBgi))
            step.NotifyBgiLaunchModeSupport();
        RefreshSelectedStartupBgiCatalog();
    }

    private sealed class StartupBgiCatalogRequest(StartupStepViewModel step, CancellationTokenSource cancellation, bool startsBgi)
    {
        public StartupStepViewModel Step { get; } = step;
        public string Mode { get; } = step.BgiLaunchMode;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public bool StartsBgi { get; } = startsBgi;
        public string? OperationId { get; set; }
    }

    internal StartupStepViewModel? FindOtherTaskCenterHandoff(StartupStepViewModel? except = null)
        => AllStepVms(RootChain).FirstOrDefault(s => !ReferenceEquals(s, except) && s.Model.IsTaskCenterHandoff);

    internal bool CanReadStartupBgiCatalog(StartupStepViewModel step)
        => _startupBgiEditorVisible && SelectedTabIndex == 0 && !IsLocalObserverView && SupportsStartupBgiLaunchModes
            && !_startupClosing && !_configTransferPaused && !_remoteAbandoned && !_remoteRefreshPaused
            && ReferenceEquals(SelectedStep, step) && step.HasBgiLaunchTarget;

    internal void SetStartupBgiEditorVisible(bool visible)
    {
        if (_startupBgiEditorVisible == visible) return;
        _startupBgiEditorVisible = visible;
        if (visible) RefreshSelectedStartupBgiCatalog();
        else CancelStartupBgiCatalog();
    }

    private void RefreshSelectedStartupBgiCatalog()
    {
        if (SelectedStep is { HasBgiLaunchTarget: true } step)
            _ = RefreshStartupBgiCatalogAsync(step, startIfNeeded: false);
    }

    internal void StartupBgiLaunchModeChanged(StartupStepViewModel step)
    {
        if (!ReferenceEquals(SelectedStep, step)) return;
        CancelStartupBgiCatalog();
        RefreshSelectedStartupBgiCatalog();
    }

    internal void CancelStartupBgiCatalog()
    {
        if (_startupBgiCatalogRequest is not { } request) return;
        _startupBgiCatalogRequest = null;
        request.Cancellation.Cancel();
        var message = request.OperationId is null
            ? "已取消目录读取；原任务选择保留。"
            : "已取消等待，正在请求执行端取消目录刷新；不会关闭已启动的 BGI。";
        request.Step.ApplyBgiLaunchCatalog(null, message);
        request.Step.SetBgiCatalogBusy(false);
        if (request.OperationId is { } id) _ = CancelRemoteStartupBgiCatalogAsync(id);
    }

    internal async Task RefreshStartupBgiCatalogAsync(StartupStepViewModel step, bool startIfNeeded)
    {
        if (!ReferenceEquals(SelectedStep, step) || !step.HasBgiLaunchTarget || _startupBgiCatalogRequest is not null) return;
        if (!CanReadStartupBgiCatalog(step))
        {
            step.ApplyBgiLaunchCatalog(null, !SupportsStartupBgiLaunchModes ? UnsupportedStartupBgiLaunchModesMessage
                : IsLocalObserverView ? "当前是监控端，请连接实际执行端读取任务目录。"
                : "当前编辑器已离开或暂停，未读取任务目录。");
            return;
        }

        // 只有组/一条龙的按钮授予普通启动权限。展开节点、切换方式、计划表刷新都只读目录。
        var explicitStart = startIfNeeded && StartupBgiLaunchModes.RequiresRestart(step.BgiLaunchMode);
        if (explicitStart && IsRunning)
        {
            step.ApplyBgiLaunchCatalog(null, "启动流程正在执行；请等本轮结束后再连接 BGI 刷新目录。");
            return;
        }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(explicitStart ? 195 : 25));
        var request = new StartupBgiCatalogRequest(step, cancellation, explicitStart);
        _startupBgiCatalogRequest = request;
        step.SetBgiCatalogBusy(true);
        step.ApplyBgiLaunchCatalog(null, explicitStart
            ? "正在连接 BGI 并刷新目录（未运行时仅普通启动，不执行任务）…"
            : "正在读取任务目录…");
        bool StillCurrent() => ReferenceEquals(_startupBgiCatalogRequest, request)
            && CanReadStartupBgiCatalog(step) && step.BgiLaunchMode == request.Mode
            && (!request.StartsBgi || !IsRunning);
        try
        {
            var catalog = _remoteTarget is null
                ? await _mainVm.LoadStartupBgiCatalogAsync(explicitStart, cancellation.Token,
                    stillAuthorized: () => StillCurrent() && !cancellation.IsCancellationRequested)
                : await ReadRemoteStartupBgiCatalogAsync(request, explicitStart);
            cancellation.Token.ThrowIfCancellationRequested();
            if (StillCurrent()) step.ApplyBgiLaunchCatalog(catalog);
        }
        catch (OperationCanceledException)
        {
            if (StillCurrent())
            {
                if (request.OperationId is { } id) _ = CancelRemoteStartupBgiCatalogAsync(id);
                step.ApplyBgiLaunchCatalog(null, "目录读取已取消或超时，原选择保留；未确认的远程操作不会自动重发。");
            }
        }
        catch (Exception ex)
        {
            if (StillCurrent())
            {
                if (request.OperationId is { } id) _ = CancelRemoteStartupBgiCatalogAsync(id);
                step.ApplyBgiLaunchCatalog(null, "任务目录未确认：" + ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_startupBgiCatalogRequest, request))
            {
                _startupBgiCatalogRequest = null;
                step.SetBgiCatalogBusy(false);
            }
        }
    }

    private async Task<CompletionTargetCatalog> ReadRemoteStartupBgiCatalogAsync(StartupBgiCatalogRequest request, bool explicitStart)
    {
        var target = _remoteTarget!;
        var ct = request.Cancellation.Token;
        if (!explicitStart)
            return ReadBgiCatalogReply(await _mainVm.RequestRemoteCenterAsync(target, "startup.bgiCatalog.get", cancellationToken: ct));

        RemoteCenterReply reply;
        string id;
        var elapsed = Stopwatch.StartNew();
        var pending = _mainVm.PendingCenterOperation(target);
        if (pending is not null)
        {
            if (pending.Operation != StartupBgiCatalogConnect)
                throw new InvalidOperationException("执行端尚有其他未确认操作，请先在任务中心核对，未发送启动 BGI 的请求。");
            // 同一执行端有未确认的旧刷新时，只核对原回执，不另发一次启动。
            id = pending.Id;
            request.OperationId = id;
            request.Step.ApplyBgiLaunchCatalog(null, "正在核对上次目录刷新，本次不会重新发送启动请求…");
            reply = await _mainVm.RequestRemoteCenterAsync(target, "operation.get", id, cancellationToken: ct);
        }
        else
        {
            id = MainViewModel.StartupBgiCatalogReceiptPrefix + Guid.NewGuid().ToString("N");
            _mainVm.RememberCenterOperation(target, id, StartupBgiCatalogConnect);
            request.OperationId = id;
            reply = await _mainVm.RequestRemoteCenterAsync(target, StartupBgiCatalogConnect, requestId: id, cancellationToken: ct);
            if (reply.Status == "rejected" && string.IsNullOrEmpty(reply.OperationId))
            {
                // 受理前的明确拒绝（如旧端未支持该入口）没有操作回执，不能当作已受理。
                _mainVm.ClearCenterOperation(target, id);
                request.OperationId = null;
                return ReadBgiCatalogReply(reply);
            }
            // 发送超时不等于未启动，继续按原身份核对。
            if (reply.Status == "unknown" && reply.OperationId == id)
                reply = await _mainVm.RequestRemoteCenterAsync(target, "operation.get", id, cancellationToken: ct);
        }

        while (reply.OperationId == id && reply.Status == "accepted" && elapsed.Elapsed < TimeSpan.FromSeconds(180))
        {
            await Task.Delay(1000, ct);
            reply = await _mainVm.RequestRemoteCenterAsync(target, "operation.get", id, cancellationToken: ct);
        }
        if (reply.OperationId != id || reply.Status is not ("ok" or "rejected"))
            throw new InvalidOperationException("目录刷新请求仍未确认，保留原操作台账，不会自动重发。" + reply.Message);

        _mainVm.ClearCenterOperation(target, id);
        request.OperationId = null;
        var catalog = ReadBgiCatalogReply(reply);
        // 成功的旧回执只能确认旧操作，不能冒充当前目录；再次读取不会启动 BGI。
        return pending is null ? catalog
            : ReadBgiCatalogReply(await _mainVm.RequestRemoteCenterAsync(target, "startup.bgiCatalog.get", cancellationToken: ct));
    }

    private static CompletionTargetCatalog ReadBgiCatalogReply(RemoteCenterReply reply)
    {
        if (reply.Status != "ok" || string.IsNullOrWhiteSpace(reply.PayloadJson))
            throw new InvalidDataException(string.IsNullOrWhiteSpace(reply.Message) ? "执行端未返回任务目录。" : reply.Message);
        return JsonSerializer.Deserialize<CompletionTargetCatalog>(reply.PayloadJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("执行端任务目录为空。");
    }

    private async Task CancelRemoteStartupBgiCatalogAsync(string id)
    {
        if (_remoteTarget is not { } target) return;
        try
        {
            var reply = await _mainVm.RequestRemoteCenterAsync(target, "startup.bgiCatalog.cancel", id);
            if (reply.Status != "ok") Log("[槲寄生] 取消执行端目录刷新未确认：" + reply.Message);
            else if (_mainVm.PendingCenterOperation(target)?.Id == id)
            {
                // 取消送达不是原 connect 的终态；仅在匹配原回执时清除台账。
                var state = await _mainVm.RequestRemoteCenterAsync(target, "operation.get", id);
                if (state.OperationId == id && state.Status is "ok" or "rejected") _mainVm.ClearCenterOperation(target, id);
            }
        }
        catch (Exception ex) { Log("[槲寄生] 取消执行端目录刷新未确认：" + ex.Message); }
    }
}

/// <summary>名称目录与流程目录共用的选择项；流程的 Identity 是稳定 WorkflowId，并非展示名。</summary>
public sealed class StartupBgiLaunchTargetChoice(string mode, string identity, string name, string display, bool available)
{
    internal string Mode { get; } = mode;
    internal string Identity { get; } = identity;
    internal string Name { get; } = name;
    public string Display { get; } = display;
    public bool Available { get; } = available;
    public override string ToString() => Display;
}

public sealed partial class StartupStepViewModel
{
    private string _bgiLaunchModeIssue = "";
    public bool CanEditBgiLaunchMode => _owner.SupportsStartupBgiLaunchModes;
    public string BgiLaunchModeIssue => CanEditBgiLaunchMode ? _bgiLaunchModeIssue : MistletoeViewModel.UnsupportedStartupBgiLaunchModesMessage;
    internal void NotifyBgiLaunchModeSupport()
    {
        OnPropertyChanged(nameof(CanEditBgiLaunchMode));
        OnPropertyChanged(nameof(BgiLaunchModeIssue));
        NotifyBgiCatalogAvailability();
    }
    public string BgiLaunchMode
    {
        get => Model.BgiLaunchMode;
        set
        {
            if (Kind != StartupStepKinds.StartBgi || !CanEditBgiLaunchMode || !StartupBgiLaunchModes.IsKnown(value)) return;
            if (value == StartupBgiLaunchModes.Workflow && Model.BgiLaunchMode != value && _owner.FindOtherTaskCenterHandoff(this) is { } existing)
            {
                _bgiLaunchModeIssue = $"启动流程已有任务中心移交节点「{existing.DisplayName}」，不能新增另一个移交。";
                OnPropertyChanged(nameof(BgiLaunchModeIssue));
                OnPropertyChanged(nameof(BgiLaunchMode));
                return;
            }
            _bgiLaunchModeIssue = "";
            OnPropertyChanged(nameof(BgiLaunchModeIssue));
            if (Model.BgiLaunchMode == value) return;
            // 不修改旧手填参数和手动重启勾选。与网页一致，切入另一命名任务模式必须重新明确选择。
            // 普通目录刷新、关闭编辑器和重新打开同一模式均不清除选择。
            if (StartupBgiLaunchModes.RequiresRestart(value) || value == StartupBgiLaunchModes.Workflow)
            {
                Model.TaskName = "";
                Model.TaskCenterFlowId = "";
                OnPropertyChanged(nameof(TaskName));
                OnPropertyChanged(nameof(TaskCenterFlowId));
            }
            Model.BgiLaunchMode = value;
            _owner.StartupBgiLaunchModeChanged(this);
            OnPropertyChanged(nameof(HasBgiLaunchArguments));
            OnPropertyChanged(nameof(HasBgiLaunchTarget));
            OnPropertyChanged(nameof(BgiLaunchTargetLabel));
            OnPropertyChanged(nameof(BgiCatalogRefreshLabel));
            OnPropertyChanged(nameof(CanEditBgiRestart));
            OnPropertyChanged(nameof(KillBeforeStart));
            OnPropertyChanged(nameof(BgiRestartHint));
            Changed(nameof(BgiLaunchMode));
        }
    }

    public bool HasBgiLaunchArguments => Kind == StartupStepKinds.StartBgi && BgiLaunchMode == "arguments";
    public bool HasBgiLaunchTarget => Kind == StartupStepKinds.StartBgi && BgiLaunchMode is ("group" or "onedragon" or "workflow");
    public bool CanEditBgiRestart => Kind == StartupStepKinds.StartBgi && BgiLaunchMode is ("normal" or "arguments");
    public string BgiLaunchTargetLabel => BgiLaunchMode switch
    {
        "group" => "配置组",
        "onedragon" => "一条龙",
        "workflow" => "计划表",
        _ => "目标任务"
    };
    public string BgiCatalogRefreshLabel => BgiLaunchMode == "workflow" ? "刷新计划表" : "启动 BGI / 刷新目录";
    public string BgiRestartHint => BgiLaunchMode switch
    {
        "group" or "onedragon" => "必须先关闭本会话 BGI，再带指定任务启动（自动勾选）。",
        "workflow" => "无需强制重启 BGI；由任务中心从头执行计划表，受理后结束本次启动流程。",
        "normal" => "已运行时不重启；勾选后先关闭本会话 BGI，再普通启动。",
        "arguments" => "已运行的 BGI 不会因新参数自动重启；勾选后先关闭本会话 BGI 再带参数启动。",
        _ => "未知启动方式，请重新选择。"
    };

    private IReadOnlyList<StartupBgiLaunchTargetChoice> _bgiLaunchTargets = [];
    public IReadOnlyList<StartupBgiLaunchTargetChoice> BgiLaunchTargets => _bgiLaunchTargets;
    private bool _applyingBgiLaunchTargets;
    private string BgiLaunchTargetIdentity => BgiLaunchMode == "workflow" ? Model.TaskCenterFlowId : Model.TaskName;
    public StartupBgiLaunchTargetChoice? SelectedBgiLaunchTarget
    {
        get => HasBgiLaunchTarget ? BgiLaunchTargets.FirstOrDefault(c => c.Mode == BgiLaunchMode && c.Identity == BgiLaunchTargetIdentity) : null;
        set
        {
            // ItemsSource 刷新造成的 null、旧项和不可用占位项都不是用户选择；绝不回写。
            if (_applyingBgiLaunchTargets || IsBgiCatalogBusy || !HasBgiLaunchTarget || value is null) return;
            if (!value.Available || value.Mode != BgiLaunchMode || !BgiLaunchTargets.Contains(value))
            {
                OnPropertyChanged(nameof(SelectedBgiLaunchTarget));
                return;
            }
            if (BgiLaunchMode == "workflow")
            {
                if (Model.TaskCenterFlowId == value.Identity && Model.TaskName == value.Name) return;
                Model.TaskCenterFlowId = value.Identity;
                OnPropertyChanged(nameof(TaskCenterFlowId));
            }
            else if (Model.TaskName == value.Identity) return;
            Model.TaskName = value.Name;
            OnPropertyChanged(nameof(TaskName));
            Changed(nameof(SelectedBgiLaunchTarget));
            OnPropertyChanged(nameof(BgiCatalogStatus));
        }
    }

    private bool _bgiCatalogBusy;
    private string _bgiCatalogStatus = "";
    public bool IsBgiCatalogBusy => _bgiCatalogBusy;
    public bool CanChooseBgiLaunchTarget => !_bgiCatalogBusy && BgiLaunchTargets.Any(c => c.Available);
    public bool CanRefreshBgiLaunchCatalog => !_bgiCatalogBusy && _owner.CanReadStartupBgiCatalog(this)
        && (!StartupBgiLaunchModes.RequiresRestart(BgiLaunchMode) || !_owner.IsRunning);
    public string BgiCatalogStatus
    {
        get
        {
            if (!HasBgiLaunchTarget) return "";
            if (string.IsNullOrWhiteSpace(BgiLaunchTargetIdentity)) return _bgiCatalogStatus + $" 尚未选择{BgiLaunchTargetLabel}。";
            if (SelectedBgiLaunchTarget?.Available != true) return _bgiCatalogStatus + " 原选择已保留，当前不可用或尚未确认。";
            return _bgiCatalogStatus;
        }
    }

    public RelayCommand RefreshBgiLaunchCatalogCommand => new(_ => _ = _owner.RefreshStartupBgiCatalogAsync(this, startIfNeeded: true));
    public RelayCommand CancelBgiLaunchCatalogCommand => new(_ =>
    {
        if (ReferenceEquals(_owner.SelectedStep, this)) _owner.CancelStartupBgiCatalog();
    });

    internal void SetBgiCatalogBusy(bool busy)
    {
        _bgiCatalogBusy = busy;
        OnPropertyChanged(nameof(IsBgiCatalogBusy));
        NotifyBgiCatalogAvailability();
    }

    internal void NotifyBgiCatalogAvailability()
    {
        OnPropertyChanged(nameof(CanChooseBgiLaunchTarget));
        OnPropertyChanged(nameof(CanRefreshBgiLaunchCatalog));
    }

    internal void ApplyBgiLaunchCatalog(CompletionTargetCatalog? catalog, string? status = null)
    {
        List<StartupBgiLaunchTargetChoice> choices = [];
        if (catalog is not null && BgiLaunchMode == "workflow")
        {
            // 工作流来自任务中心的本地计划存储，不要求 BGI 连接成功。
            var workflows = (catalog.Workflows ?? []).Where(w => !string.IsNullOrWhiteSpace(w.WorkflowId) && !string.IsNullOrWhiteSpace(w.Name))
                .GroupBy(w => w.WorkflowId, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
            foreach (var workflow in workflows)
            {
                var display = workflows.Count(w => w.Name == workflow.Name) > 1
                    ? $"{workflow.Name} · {workflow.WorkflowId}" : workflow.Name;
                choices.Add(new(BgiLaunchMode, workflow.WorkflowId, workflow.Name, display, true));
            }
            status ??= choices.Count > 0
                ? $"已读取 {choices.Count} 张可用计划表，无需启动 BGI 即可选择。"
                : "未取得可用计划表，请在任务中心核对并刷新。";
        }
        else if (catalog is not null && BgiLaunchMode is ("group" or "onedragon"))
        {
            if (catalog.ConfigGroups is not null && catalog.OneClickConfigs is not null && string.IsNullOrWhiteSpace(catalog.Error))
            {
                var names = BgiLaunchMode == "group" ? catalog.ConfigGroups : catalog.OneClickConfigs;
                foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal))
                    choices.Add(new(BgiLaunchMode, name, name, name, true));
                status ??= choices.Count == 0 ? $"当前 BGI 没有可选{BgiLaunchTargetLabel}。" : $"已读取 {choices.Count} 项实时{BgiLaunchTargetLabel}。";
            }
            else status ??= (catalog.Error ?? "未收到完整 BGI 实时目录。") + " 可点击「启动 BGI / 刷新目录」重试。";
        }

        if (HasBgiLaunchTarget && !string.IsNullOrWhiteSpace(BgiLaunchTargetIdentity)
            && choices.All(c => c.Identity != BgiLaunchTargetIdentity))
        {
            var name = string.IsNullOrWhiteSpace(Model.TaskName) ? BgiLaunchTargetIdentity : Model.TaskName;
            choices.Add(new(BgiLaunchMode, BgiLaunchTargetIdentity, name, $"{name}（不可用／待确认）", false));
        }
        _bgiCatalogStatus = status ?? "尚未读取任务目录。";
        _applyingBgiLaunchTargets = true;
        try
        {
            _bgiLaunchTargets = choices;
            OnPropertyChanged(nameof(BgiLaunchTargets));
            OnPropertyChanged(nameof(SelectedBgiLaunchTarget));
        }
        finally { _applyingBgiLaunchTargets = false; }
        OnPropertyChanged(nameof(BgiCatalogStatus));
        OnPropertyChanged(nameof(Summary));
        NotifyBgiCatalogAvailability();
    }

    private static string BuildBgiLaunchSummary(StartupStep model, string? liveWorkflowName = null) => model.BgiLaunchMode switch
    {
        "normal" => "普通启动 BGI" + (model.KillBeforeStart ? "，先关闭再启动" : ""),
        "arguments" => (string.IsNullOrWhiteSpace(model.Arguments) ? "自定义参数启动 BGI（无参数）" : $"自定义参数启动 BGI（{model.Arguments}）")
            + (model.KillBeforeStart ? "，先关闭再启动" : ""),
        "group" => string.IsNullOrWhiteSpace(model.TaskName) ? "配置组（未选择）" : $"启动配置组「{model.TaskName}」，先关闭再启动",
        "onedragon" => string.IsNullOrWhiteSpace(model.TaskName) ? "一条龙（未选择）" : $"启动一条龙「{model.TaskName}」，先关闭再启动",
        "workflow" => string.IsNullOrWhiteSpace(model.TaskCenterFlowId) ? "计划表（未选择）"
            : $"任务中心计划表「{liveWorkflowName ?? (string.IsNullOrWhiteSpace(model.TaskName) ? model.TaskCenterFlowId : model.TaskName)}」从头执行",
        _ => $"未知 BGI 启动方式「{model.BgiLaunchMode}」，请重新选择"
    };
}
