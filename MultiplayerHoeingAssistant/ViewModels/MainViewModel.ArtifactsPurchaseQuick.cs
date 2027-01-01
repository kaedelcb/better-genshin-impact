using System.Text.Json;
using System.Windows;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

public sealed record PurchaseMainShortcut(string Uid, string Name, bool Online);

public partial class MainViewModel
{
    private IReadOnlyList<PurchaseMainShortcut> _purchaseMainShortcuts = [];
    public IReadOnlyList<PurchaseMainShortcut> PurchaseMainShortcuts => _purchaseMainShortcuts;
    public string PurchaseQueueText { get; private set; } = "";

    private string DescribePurchaseQueue()
    {
        // 最终离线等待已有独立的有序名单和截止时间，不重复显示。
        if (!IsArtifactsPurchaseRoom || IsPurchaseViewHistorical || HasPurchaseFinalWait
            || _purchaseView is not { Ended: false, BatchId.Length: > 0 } view) return "";

        string Name(string uid)
        {
            var name = Members.FirstOrDefault(m => m.PlayerUid == uid)?.PlayerName;
            if (string.IsNullOrWhiteSpace(name)) return uid;
            return Members.Any(m => m.PlayerUid != uid && m.PlayerName == name) ? $"{name}（{uid}）" : name;
        }

        if (view.PendingQueue is { } queue)
            return queue.Count == 0 ? "" : "排队：" + string.Join(" → ", queue.Select((uid, i) => $"{i + 1}. {Name(uid)}"));

        // 旧版成员列表按房间顺序排列，不能据此推断排位。
        var waiting = view.Members.Where(m => m.Participating != false && m.Role.Equals("main", StringComparison.OrdinalIgnoreCase)
            && m.State.ToLowerInvariant() is "waiting" or "deferred").Select(m => Name(m.Uid)).ToArray();
        return waiting.Length == 0 ? "" : "等待名单：" + string.Join("、", waiting);
    }
    public bool ShowPurchaseDebugIndicator { get; private set; }
    private bool _sendingQuickPurchase;
    private PurchaseRoomView? _disconnectedPurchaseView;
    public bool IsPurchaseViewHistorical => _purchaseMonitorRestored
        || _purchaseView != null && ReferenceEquals(_purchaseView, _disconnectedPurchaseView);
    public RelayCommand QuickPurchaseCommand => new(uid => ObserveOnlineTask(ExecuteQuickPurchaseAsync(uid as string), "人工团购"),
        _ => !_sendingQuickPurchase && !IsPurchaseViewHistorical && IsConnected && CanOperateDisplayedRoom
            && _signalRClient is { } client && PurchaseRoomConnectionCurrent(client));

    // 只标记失去连接时的视图，保留执行端核对占用、退队所需的原轮事实。重连后等新的团购同步。
    internal void MarkPurchaseViewDisconnected()
    {
        if (!IsArtifactsPurchaseRoom) return;
        _disconnectedPurchaseView = _purchaseView;
        RefreshPurchaseMembers();
        OnPropertyChanged(nameof(ArtifactsPurchaseSummary));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private sealed record PurchaseCommandScope(string Context, string Epoch, string? Profile, int Cancellation, long Reset);

    private PurchaseCommandScope CapturePurchaseScope(SignalRClient client) => new(CurrentControlContext(),
        client.DesktopControlContext, _config?.ActiveRoomProfileId, Volatile.Read(ref _purchaseOnlineCancellationVersion),
        Volatile.Read(ref _localResetVersion));

    private bool PurchaseScopeCurrent(SignalRClient client, PurchaseCommandScope scope) =>
        CanOperateDisplayedRoom && IsArtifactsPurchaseRoom && !IsPurchaseViewHistorical && IsConnected
        && PurchaseRoomConnectionCurrent(client) && client.ControlContext == scope.Context && scope == CapturePurchaseScope(client)
        && _roomMemberEpoch == scope.Epoch && !RoomSwitchHasPendingRequest && Volatile.Read(ref _ordinaryStopInProgress) == 0;

    private string[] CurrentPurchaseMainUids() => IsArtifactsPurchaseRoom
        ? ArtifactsPurchaseBinding.MainUids(_config?.TeamUids, CurrentPurchaseSettings) : [];

    private List<MemberViewModel> ActiveRoomCards() => IsArtifactsPurchaseRoom
        ? Members.OrderByDescending(m => m.ArtifactsPurchaseRole == "main").ToList()
        : [.. Members];

    private void RefreshPurchaseMembers(bool rebuildingList = false)
    {
        // Members 只包含登录房间；其他房间旁观卡和同 UID 的旁观缓存不继承本房的团购标识。
        var purchase = IsArtifactsPurchaseRoom;
        var settings = CurrentPurchaseSettings;
        // 调试开关可单独变化，即使主号快捷列表未变也要更新。
        var showDebug = purchase && settings?.ShortRouteMode == true && !IsViewingReadOnlyRoom;
        if (ShowPurchaseDebugIndicator != showDebug)
        {
            ShowPurchaseDebugIndicator = showDebug;
            OnPropertyChanged(nameof(ShowPurchaseDebugIndicator));
        }
        var view = _purchaseView;
        if (purchase && _disconnectedPurchaseView != null && !ReferenceEquals(view, _disconnectedPurchaseView))
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        if (!ReferenceEquals(view, _disconnectedPurchaseView)) _disconnectedPurchaseView = null;
        var historical = IsPurchaseViewHistorical;
        OnPropertyChanged(nameof(IsPurchaseViewHistorical));
        if (!purchase || historical) _purchaseReceipts.Clear();
        var rolesChanged = false;
        foreach (var member in Members)
        {
            var (role, status) = purchase ? ArtifactsPurchaseBinding.DescribeMember(member.PlayerUid, settings, view) : ("", "");
            if (_purchaseReceipts.TryGetValue(member.PlayerUid, out var receipt))
            {
                var state = view?.Members.FirstOrDefault(m => m.Uid == member.PlayerUid);
                if (member.Online && receipt.Target == PurchaseTarget(member) && receipt.Batch == view?.BatchId && receipt.View == state)
                    status += " · 本次回执 " + receipt.Text;
                else _purchaseReceipts.Remove(member.PlayerUid);
            }
            rolesChanged |= member.ArtifactsPurchaseRole != role;
            member.IsArtifactsPurchaseMember = purchase;
            member.ArtifactsPurchaseRole = role;
            member.ArtifactsPurchaseStatus = historical && purchase ? "历史 · " + status : status;
        }
        // 团购同步可能只变更角色，不会触发 Members.CollectionChanged。
        if (rolesChanged && !rebuildingList && (_config?.RoomProfiles is not { Count: > 0 } || IsViewingActiveRoom))
            ReconcileDisplayedMembers(ActiveRoomCards());
        var shortcuts = CurrentPurchaseMainUids().Select(uid =>
        {
            var member = Members.FirstOrDefault(m => m.PlayerUid == uid);
            var name = member?.PlayerName;
            return new PurchaseMainShortcut(uid, string.IsNullOrWhiteSpace(name) ? uid : name, !historical && member?.Online == true);
        }).ToArray();
        if (view?.FinalWait != null) OnPropertyChanged(nameof(CanEndPurchaseFinalWait));
        var queueText = DescribePurchaseQueue();
        if (PurchaseQueueText != queueText)
        {
            PurchaseQueueText = queueText;
            OnPropertyChanged(nameof(PurchaseQueueText));
        }
        if (_purchaseMainShortcuts.SequenceEqual(shortcuts)) return;
        _purchaseMainShortcuts = shortcuts;
        OnPropertyChanged(nameof(PurchaseMainShortcuts));
    }

    internal List<MemberViewModel> GetManualPurchaseTargets(string? mainUid = null)
        => CurrentPurchaseMainUids().Where(uid => !IsPurchaseViewHistorical && (mainUid == null || uid == mainUid))
            .Select(uid => Members.FirstOrDefault(m => m.PlayerUid == uid && m.Online && (mainUid != null || m.IsSelected)))
            .OfType<MemberViewModel>().ToList();

    private async Task<string?> ReadTodayPurchaseBulkRouteAsync(string uid, CancellationToken ct = default)
    {
        if (GetBoundTaskCenterClient() is not { } ext) return null;
        try
        {
            var result = await ext.SendCommandAsync("ext.artifactsGroupPurchasing.bulkRoute", new { uid }, TimeSpan.FromSeconds(3), ct);
            if (result is not { Success: true, Data: { Length: > 0 } data }) return null;
            using var doc = JsonDocument.Parse(data);
            return doc.RootElement.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.String && route.GetString() is "A" or "B"
                ? route.GetString() : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            AddLog("[狗粮团购] 今日批发收尾无法读取：" + ex.Message);
            return null;
        }
    }

    private static string PurchaseWaitingDescription(TaskConflictPolicySettings? waiting) => waiting is { Policy: TaskConflictPolicy.RunSpecified }
        ? CoordinatedCompletionAction.FromSettings(waiting).Description : "无（待命）";

    private static string PurchaseWaitingDescription(string? json)
    {
        if (json == null) return "尚未上报";
        try { return PurchaseWaitingDescription(JsonSerializer.Deserialize<TaskConflictPolicySettings>(json)); }
        catch (JsonException) { return "无法读取"; }
    }

    private QuickHoeingConfirmationMember PurchaseConfirmationMember(MemberViewModel member)
    {
        var local = _config is { } config && EditsLocalMemberBinding(config, member, HostMachineIdentity.Current);
        var names = local ? _config!.OnlineHoeingGroupNames : member.OnlineHoeingGroupNames;
        var types = local ? _config!.OnlineHoeingGroupTypes : member.OnlineHoeingGroupTypes;
        var tasks = local ? LatestLocalStatus?.ConfigGroupTasksWithStatus : member.ConfigGroupTasksWithStatus;
        var resolution = ArtifactsPurchaseBinding.ResolveGroup(names, types, tasks);
        var group = resolution.Group ?? (!resolution.Known && local ? CurrentPurchaseGroup : null);
        var completion = local ? CoordinatedCompletionAction.FromSettings(SnapshotOnlineHoeingPolicy(), _config) : member.HoeingCompletionAction;
        return new(member.PlayerUid, $"{(string.IsNullOrWhiteSpace(member.PlayerName) ? member.PlayerUid : member.PlayerName)}（{member.DisplayUid}）",
            group ?? (resolution.Known || names is not { Count: > 0 } ? "未绑定" : "绑定待确认"), completion,
            PurchaseBulkRoute: "读取中…",
            PurchaseWaitingTask: local ? PurchaseWaitingDescription(_config!.ActiveRoomProfile?.ArtifactsPurchaseWaitingTask) : "读取中…");
    }

    private async Task ReadPurchaseConfirmationMemberAsync(MemberViewModel member, QuickHoeingConfirmationMember initial,
        MemberBindingTarget target, QuickHoeingConfirmationWindow dialog, CancellationToken ct)
    {
        if (!SamePurchaseTarget(target)) return;
        var summary = await LoadPurchaseConfirmationMemberAsync(member, initial, target, ct);
        if (!ct.IsCancellationRequested && !IsPurchaseViewHistorical && SamePurchaseTarget(target)) dialog.UpdatePurchaseMember(summary);
    }

    private async Task<QuickHoeingConfirmationMember> LoadPurchaseConfirmationMemberAsync(MemberViewModel member,
        QuickHoeingConfirmationMember initial, MemberBindingTarget target, CancellationToken ct)
    {
        var summary = initial with { PurchaseBulkRoute = "无法判定" };
        try
        {
            if (_config is { } config && EditsLocalMemberBinding(config, member, HostMachineIdentity.Current))
            {
                summary = summary with { PurchaseBulkRoute = ArtifactsPurchaseBinding.BulkRouteText(await ReadTodayPurchaseBulkRouteAsync(member.PlayerUid, ct)) };
            }
            else
            {
                var read = await GetTaskPolicySync().PullMemberAsync(target.Uid, target, cancellationToken: ct, readPurchaseBulkRoute: true);
                if (read == null) AddLog($"[狗粮团购] 未取得 {member.PlayerName} 的确认信息，今日批发标记无法判定");
                summary = summary with
                {
                    Bindings = read?.GetValueOrDefault("artifactsPurchaseGroup") is { } group
                        ? (group.Length > 0 ? group : "未绑定或尚未确认") : summary.Bindings,
                    PurchaseBulkRoute = ArtifactsPurchaseBinding.BulkRouteText(read?.GetValueOrDefault(TaskPolicySyncService.PurchaseBulkRouteField)),
                    PurchaseWaitingTask = PurchaseWaitingDescription(read?.GetValueOrDefault(TaskPolicySyncService.PurchaseWaitingTaskField)),
                    PurchaseCompletionDescription = read?.GetValueOrDefault(TaskPolicySyncService.PurchaseCompletionDescriptionField)
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return summary; }
        catch (Exception ex)
        {
            summary = summary with { PurchaseWaitingTask = "尚未取得" };
            AddLog($"[狗粮团购] {member.PlayerName} 的团购确认信息暂不可读：{ex.Message}");
        }
        return summary;
    }

    private readonly Dictionary<string, (MemberBindingTarget Target, string? Batch, PurchaseMemberView? View, string Text)>
        _purchaseReceipts = new(StringComparer.Ordinal);

    private MemberBindingTarget PurchaseTarget(MemberViewModel member) =>
        new(member.PlayerUid, member.ClientInstanceId, member.MachineId, RoomCode);

    private bool SamePurchaseTarget(MemberBindingTarget target)
    {
        var matches = Members.Where(m => m.PlayerUid == target.Uid && m.Online).Take(2).ToArray();
        return matches.Length == 1 && PurchaseTarget(matches[0]) == target;
    }

    internal static PurchaseManualRequest CaptureManualPurchaseRequest(string room, IEnumerable<string> targets,
        PurchaseRoomView? view, bool supportsAttempts)
    {
        // 在弹窗打开时复制服务端给出的待办身份。结清后的新操作也须明确针对看到的那次结果。
        var uids = targets.Distinct(StringComparer.Ordinal).ToArray();
        var attempts = supportsAttempts ? uids.ToDictionary(uid => uid,
            uid => view?.Members.FirstOrDefault(m => m.Role == "main" && m.Uid == uid)?.AttemptId ?? "", StringComparer.Ordinal) : null;
        return new(room, uids, OperationId: Guid.NewGuid().ToString("N"), ExpectedAttempts: attempts);
    }

    internal static async Task<PurchaseManualReply?> SendManualPurchaseAsync(PurchaseManualRequest request,
        Func<PurchaseManualRequest, CancellationToken, Task<PurchaseManualReply?>> send, Func<bool> stillCurrent)
    {
        // 仅支持按操作号查回首次裁决的服务端可在回执丢失后重投。旧端不能因重投发起补跑。
        var canRetry = request.ExpectedAttempts != null && !string.IsNullOrWhiteSpace(request.OperationId);
        while (stillCurrent())
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                var reply = await send(request, budget.Token);
                if (reply != null || !canRetry) return reply;
            }
            catch (Exception ex) when (canRetry && ex is TimeoutException or OperationCanceledException
                or System.IO.IOException or System.Net.WebSockets.WebSocketException) { }
            canRetry = false;
        }
        return null;
    }

    internal static string PurchaseReceiptText(PurchaseManualReply? reply, string uid) =>
        reply?.Results?.GetValueOrDefault(uid) is { Length: > 0 } text ? text
        : reply is { Accepted: false } ? reply.Reason ?? "未受理"
        : "受理结果待确认";

    private Task<PurchaseManualReply?> SendConfirmedManualPurchaseAsync(SignalRClient client,
        PurchaseManualRequest request, Func<bool> stillCurrent, IReadOnlyList<ConfirmedRoomExecutor>? confirmedExecutors = null)
    {
        if (!stillCurrent()) return Task.FromResult<PurchaseManualReply?>(null);
        // 已经能确认原待办变化时，不让旧弹窗撤销该成员更新的重置。服务端仍按首次裁决逐人答复。
        var latest = _purchaseView;
        SupersedeRemotePurchaseResets(request.MainUids.Where(uid => request.ExpectedAttempts == null ||
            latest?.Members.FirstOrDefault(m => m.Uid == uid)?.AttemptId == request.ExpectedAttempts[uid]));
        return SendManualPurchaseAsync(request, confirmedExecutors == null ? client.RequestManualArtifactsPurchaseAsync
            : (value, ct) => client.RequestConfirmedArtifactsPurchaseAsync(value, confirmedExecutors, ct), stillCurrent);
    }

    private async Task ExecuteQuickPurchaseAsync(string? mainUid)
    {
        if (_sendingQuickPurchase || !CanOperateDisplayedRoom || !IsArtifactsPurchaseRoom) return;
        if (!TryEnterConfigTransferOperation("quick_purchase", out var transferOperation))
        { AddLog(ConfigTransferBlockedMessage); return; }
        using var configTransferOperation = transferOperation;
        if (_signalRClient is not { } client || !PurchaseRoomConnectionCurrent(client) || IsPurchaseViewHistorical)
        { AddLog("[狗粮团购] 请先连接当前团购房间并等待状态同步"); return; }
        if (CurrentPurchaseSettings?.HolderUids.Count is not >= 3)
        { AddLog("[狗粮团购] 请在管理房间中勾选至少三个占位小号，保留至少一个主号"); return; }
        var targets = GetManualPurchaseTargets(mainUid);
        if (mainUid == null)
            foreach (var skipped in Members.Where(m => m.IsSelected && !m.Online && m.ArtifactsPurchaseRole == "main"))
                AddLog($"[狗粮团购] {skipped.PlayerName}（{skipped.PlayerUid}）不在线，本次未安排");
        if (targets.Count == 0)
        { AddLog(mainUid == null ? "[狗粮团购] 请勾选要执行的在线主号" : "[狗粮团购] 此主号当前不在线或不在当前主号名单"); return; }

        var scope = CapturePurchaseScope(client);
        var addresses = targets.Select(PurchaseTarget).ToArray();
        _sendingQuickPurchase = true;
        try
        {
            var view = _purchaseView;
            var supportsAttempts = view?.Members.Any(m => m.Role == "main" && m.AttemptId != null) == true;
            if (!supportsAttempts)
            {
                // 旧视图和没有待办的新版视图都可能缺少身份，先核实能力，不从批次号或派工号推算。
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                if (!PurchaseScopeCurrent(client, scope)) { AddLog("[狗粮团购] 请等待当前房间成员同步"); return; }
                var probe = await client.SyncArtifactsPurchaseAsync(new(RoomCode, false, false, 0,
                    RecoveryVersion: 1, RegistrationProbe: true), budget.Token);
                if (probe is not { IsPurchaseRoom: true }) { AddLog("[狗粮团购] 团购房间暂未确认，本次未发送"); return; }
                view = probe.View;
                supportsAttempts = probe.RecoveryVersion >= 1;
            }
            if (!PurchaseScopeCurrent(client, scope)) { AddLog("[狗粮团购] 原房间或操作状态已变化，本次未发送"); return; }
            var opened = CaptureManualPurchaseRequest(RoomCode, addresses.Select(t => t.Uid), view, supportsAttempts);
            var summaries = targets.Select(PurchaseConfirmationMember).ToArray();
            var rows = summaries.Select(summary =>
            {
                var action = ArtifactsPurchaseBinding.ManualActionText(view?.Members.FirstOrDefault(m => m.Uid == summary.Uid));
                return action.Length == 0 ? summary : summary with { Name = summary.Name + " · " + action };
            }).ToArray();
            var dialog = new QuickHoeingConfirmationWindow(rows, supportsCompletionChoice: true, isPurchase: true)
            { Owner = Application.Current.MainWindow };
            using var cancellation = new CancellationTokenSource();
            dialog.Loaded += (_, _) => ObserveOnlineTask(Task.WhenAll(targets.Select((member, i) =>
                ReadPurchaseConfirmationMemberAsync(member, summaries[i], addresses[i], dialog, cancellation.Token))), "读取人工团购确认信息");
            dialog.ShowDialog();
            cancellation.Cancel();
            if (!dialog.Confirmed) { AddLog("已取消人工团购下发"); return; }
            if (!PurchaseScopeCurrent(client, scope))
            { AddLog("[狗粮团购] 房间、连接或操作状态已变化，未发送原确认窗口的指令"); return; }

            var mains = CurrentPurchaseMainUids();
            var confirmed = addresses.Where(t => mains.Contains(t.Uid) && SamePurchaseTarget(t)).ToArray();
            foreach (var skipped in addresses.Except(confirmed))
                AddLog($"[狗粮团购] {skipped.Uid} 已离线、角色或执行端已变化，本次未安排");
            if (confirmed.Length == 0) return;
            var request = opened with
            {
                MainUids = confirmed.Select(t => t.Uid).ToArray(),
                ExpectedAttempts = opened.ExpectedAttempts is { } expected
                    ? confirmed.ToDictionary(t => t.Uid, t => expected[t.Uid], StringComparer.Ordinal) : null,
                RunWaitingTask = dialog.UseWaitingTasks, RunCompletionAction = dialog.UseCompletionActions
            };
            var reply = await SendConfirmedManualPurchaseAsync(client, request,
                () => PurchaseScopeCurrent(client, scope) && confirmed.All(SamePurchaseTarget));
            if (!PurchaseScopeCurrent(client, scope)) { AddLog($"[狗粮团购] 原房间 {request.RoomCode} 的回执未应用到当前视图"); return; }
            if (!string.IsNullOrWhiteSpace(reply?.Reason)) AddLog("[狗粮团购] " + reply.Reason);
            foreach (var target in confirmed)
            {
                var text = PurchaseReceiptText(reply, target.Uid);
                var name = summaries.First(m => m.Uid == target.Uid).Name;
                AddLog($"[狗粮团购] {name} · {text}");
                if (SamePurchaseTarget(target)) _purchaseReceipts[target.Uid] = (target, view?.BatchId,
                    view?.Members.FirstOrDefault(m => m.Uid == target.Uid), text);
            }
            RefreshPurchaseMembers();
        }
        catch (Exception ex) { AddLog("[狗粮团购] 人工请求未确认，正在同步当前房间状态。" + ex.Message); }
        finally
        {
            _sendingQuickPurchase = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
}
