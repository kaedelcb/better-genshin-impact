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
    public bool ShowPurchaseDebugIndicator { get; private set; }
    public RelayCommand QuickPurchaseCommand => new(uid => _ = ExecuteQuickPurchaseAsync(uid as string));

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
        var rolesChanged = false;
        foreach (var member in Members)
        {
            var (role, status) = purchase ? ArtifactsPurchaseBinding.DescribeMember(member.PlayerUid, settings, view) : ("", "");
            rolesChanged |= member.ArtifactsPurchaseRole != role;
            member.IsArtifactsPurchaseMember = purchase;
            member.ArtifactsPurchaseRole = role;
            member.ArtifactsPurchaseStatus = status;
        }
        // 团购同步可能只变更角色，不会触发 Members.CollectionChanged。
        if (rolesChanged && !rebuildingList && (_config?.RoomProfiles is not { Count: > 0 } || IsViewingActiveRoom))
            ReconcileDisplayedMembers(ActiveRoomCards());
        var shortcuts = CurrentPurchaseMainUids().Select(uid =>
        {
            var member = Members.FirstOrDefault(m => m.PlayerUid == uid);
            var name = member?.PlayerName;
            return new PurchaseMainShortcut(uid, string.IsNullOrWhiteSpace(name) ? uid : name, member?.Online == true);
        }).ToArray();
        if (_purchaseMainShortcuts.SequenceEqual(shortcuts)) return;
        _purchaseMainShortcuts = shortcuts;
        OnPropertyChanged(nameof(PurchaseMainShortcuts));
    }

    internal List<MemberViewModel> GetManualPurchaseTargets(string? mainUid = null)
        => CurrentPurchaseMainUids().Where(uid => mainUid == null || uid == mainUid)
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
        QuickHoeingConfirmationWindow dialog, CancellationToken ct)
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
                var target = new MemberBindingTarget(member.PlayerUid, member.ClientInstanceId, member.MachineId, RoomCode);
                var read = await GetTaskPolicySync().PullMemberAsync(member.PlayerUid, target, cancellationToken: ct, readPurchaseBulkRoute: true);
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            summary = summary with { PurchaseWaitingTask = "尚未取得" };
            AddLog($"[狗粮团购] {member.PlayerName} 的团购确认信息暂不可读：{ex.Message}");
        }
        if (!ct.IsCancellationRequested) dialog.UpdatePurchaseMember(summary);
    }

    private async Task ExecuteQuickPurchaseAsync(string? mainUid)
    {
        if (!CanOperateDisplayedRoom || !IsArtifactsPurchaseRoom) return;
        if (!TryEnterConfigTransferOperation("quick_purchase", out var transferOperation))
        { AddLog(ConfigTransferBlockedMessage); return; }
        using var configTransferOperation = transferOperation;
        if (_signalRClient is not { } client || !PurchaseRoomConnectionCurrent(client))
        { AddLog("[狗粮团购] 请先连接当前团购房间"); return; }
        if (CurrentPurchaseSettings?.HolderUids.Count is not >= 3)
        { AddLog("[狗粮团购] 请在管理房间中勾选至少三个占位小号，保留至少一个主号"); return; }
        var targets = GetManualPurchaseTargets(mainUid);
        if (targets.Count == 0)
        { AddLog(mainUid == null ? "[狗粮团购] 请勾选要执行的在线主号" : "[狗粮团购] 此主号当前不在线或不在当前主号名单"); return; }

        var context = CurrentControlContext();
        var summaries = targets.Select(PurchaseConfirmationMember).ToArray();
        var dialog = new QuickHoeingConfirmationWindow(summaries, supportsCompletionChoice: true, isPurchase: true)
        { Owner = Application.Current.MainWindow };
        // 先打开原风格确认窗口；只读信息异步填充，未知或超时不拦截人工安排。
        using var cancellation = new CancellationTokenSource();
        dialog.Loaded += (_, _) => ObserveOnlineTask(Task.WhenAll(targets.Zip(summaries,
            (member, summary) => ReadPurchaseConfirmationMemberAsync(member, summary, dialog, cancellation.Token))), "读取人工团购确认信息");
        dialog.ShowDialog();
        cancellation.Cancel();
        if (!dialog.Confirmed) { AddLog("已取消人工团购下发"); return; }
        if (context != CurrentControlContext() || !PurchaseRoomConnectionCurrent(client) || !IsArtifactsPurchaseRoom)
        { AddLog("[狗粮团购] 当前房间已变化，未发送原确认窗口的指令"); return; }

        var request = new PurchaseManualRequest(RoomCode, summaries.Select(m => m.Uid).ToArray(), dialog.UseWaitingTasks, dialog.UseCompletionActions);
        SupersedeRemotePurchaseResets(request.MainUids);
        try
        {
            var reply = await client.RequestManualArtifactsPurchaseAsync(request);
            AddLog(reply?.Accepted == true ? "[狗粮团购] " + (reply.Reason ?? "人工团购请求已受理，等待实际派工")
                : reply == null ? "[狗粮团购] 人工请求受理尚未确认，请查看本房间轮候状态"
                : "[狗粮团购] 人工请求未受理：" + reply.Reason);
        }
        catch (Exception ex) { AddLog("[狗粮团购] 人工请求受理未确认：" + ex.Message); }
    }
}
