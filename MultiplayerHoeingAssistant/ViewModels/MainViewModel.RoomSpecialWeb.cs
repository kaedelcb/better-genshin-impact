using System.Security.Cryptography;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private const long WebSpecialConfirmationMs = 90_000;
    private const string WebSpecialChanged = "原房间、执行端或待办已变化，请刷新后重新确认；本次未发送";
    private sealed record WebSpecialAction(string Action, string RoomCode, string[]? SelectedUids = null,
        long? ExpiresAtMs = null, bool RunWaitingTask = false, bool RunCompletionAction = false);
    private sealed record WebSpecialMember(string Uid, string Name, string Role, string Status, bool Online);
    private sealed record WebSpecialTarget(string Uid, string InstanceId, string MachineId, string ConnectionId);
    private sealed class WebSpecialRejectedException(string message) : Exception(message) { }

    private string WebSpecialRoomType() => IsChuanSanRoom ? ControlRoomType.ChuanSan : IsPotRoom ? ControlRoomType.Pot
        : IsArtifactsPurchaseRoom || _config?.ActiveRoomProfile?.RoomType == ControlRoomType.Purchase ? ControlRoomType.Purchase
        : ControlRoomType.Hoeing;

    private PotObservedView? CurrentWebPot(string connection) => _potObserved is { } pot
        && pot.Connection == connection && pot.Identity == PotIdentity ? pot : null;

    private ChuanSanObservedView? CurrentWebChuanSan(string connection) => _chuanSanObserved is { } state
        && state.Connection == connection && state.Identity == ChuanSanIdentity ? state : null;

    private string WebSpecialName(string uid) => Members.FirstOrDefault(m => m.PlayerUid == uid)?.PlayerName is { Length: > 0 } name ? name : uid;
    private bool WebSpecialOnline(string uid) => Members.Any(m => m.PlayerUid == uid && m.Online);

    private static string WebPurchaseMemberState(PurchaseRoomView? view, string uid)
    {
        var member = view?.Members.FirstOrDefault(m => m.Uid == uid);
        if (member == null) return "待同步";
        if (member.Participating == false && view?.BatchId != null) return "本次未参与";
        if (member.State == "Waiting" && member.Registered == true) return member.Role == "main" ? "已登记排队" : "等待服务";
        if (member.State == "Waiting" && member.Registered == false) return "等待登记";
        return ArtifactsPurchaseBinding.StateText(member.State);
    }

    private RemoteCenterReply ReadWebSpecialRoom(string code, string roomType, string connection, bool canOperate)
    {
        if (roomType == ControlRoomType.Purchase)
        {
            var view = _purchaseView;
            var live = IsArtifactsPurchaseRoom && !IsPurchaseViewHistorical && view != null;
            var mains = CurrentPurchaseMainUids();
            var wait = CurrentPurchaseFinalWait;
            return RemoteCenterReply.Ok(new
            {
                roomCode = code, roomType, live, batchId = view?.BatchId,
                summary = ArtifactsPurchaseSummary,
                counts = ArtifactsPurchaseBinding.DescribeCounts(view),
                members = Members.Select(m => new WebSpecialMember(m.PlayerUid, WebSpecialName(m.PlayerUid),
                    ArtifactsPurchaseBinding.RoleText(ArtifactsPurchaseBinding.DescribeMember(m.PlayerUid, CurrentPurchaseSettings, view).Role),
                    WebPurchaseMemberState(view, m.PlayerUid), m.Online)).ToArray(),
                mainUids = mains,
                // null 不意味着队列为空；旧服务端只可显示未排序的候场名单。
                queue = view is { Ended: false } ? view.PendingQueue : [],
                waiting = view is { Ended: false } ? view.Members.Where(m => m.Role == "main" && m.Participating != false
                    && m.State is "Waiting" or "Deferred").Select(m => m.Uid).ToArray() : [],
                finalWait = wait == null ? null : new { batchId = wait.BatchId, waitUntilUtc = wait.WaitUntilUtc, mainUids = wait.MainUids },
                canRun = live && canOperate && !_sendingQuickPurchase && !_endingPurchaseFinalWait && mains.Length > 0,
                canEndWait = live && canOperate && !_sendingQuickPurchase && CanEndPurchaseFinalWait
            });
        }
        if (roomType == ControlRoomType.Pot)
        {
            var pot = CurrentWebPot(connection);
            var configured = pot?.Settings is { } configuredSettings && (configuredSettings.MainWorlds || configuredSettings.HolderWorlds)
                && configuredSettings.Limit is >= 1 and <= 6 && pot.View != null
                && pot.View.Members.Any(m => !m.Holder);
            var mains = configured ? pot!.View!.Members.Where(m => !m.Holder).Select(m => m.Uid).ToArray() : [];
            return RemoteCenterReply.Ok(new
            {
                roomCode = code, roomType, live = pot?.View != null, batchId = pot?.View?.BatchId,
                summary = !configured ? "等待罐子房间设置和状态同步" : pot!.View!.Active ? "本批罐子任务进行中，采集进度见成员" :
                    pot.View.BatchId == null ? "等待主号上线或一键罐子" : "当前无活跃罐子批次，可查看本次采集结果",
                members = pot?.View?.Members.Select(m => new WebSpecialMember(m.Uid, WebSpecialName(m.Uid), m.Holder ? "小号" : "主号",
                    m.Holder ? "仅提供世界，不跟跑 · " + m.WorldState :
                        $"本次完成 {m.Completed}/{pot.Settings?.Limit ?? 6} · 今日参与 {m.UsedToday}/6 · 自己的世界{m.WorldState}",
                    WebSpecialOnline(m.Uid))).ToArray() ?? [],
                mainUids = mains, canRun = canOperate && mains.Length > 0,
                canOnline = canOperate && mains.Contains(_config?.PlayerUid, StringComparer.Ordinal) && _signalRClient?.SupportsCoordinatedStart == true,
                selfUid = _config?.PlayerUid
            });
        }
        if (roomType == ControlRoomType.ChuanSan)
        {
            var state = CurrentWebChuanSan(connection);
            return RemoteCenterReply.Ok(new { roomCode = code, roomType, live = state != null, batchId = state?.BatchId,
                summary = WebChuanSanSummary(state), canRun = canOperate && state is { Active: false, Revision.Length: > 0 }
                    && _chuanSanStart == null });
        }
        return RemoteCenterReply.Ok(new { roomCode = code, roomType });
    }

    private static string WebChuanSanSummary(ChuanSanObservedView? state)
    {
        if (state == null) return "等待当前连接同步传三状态";
        if (state.BatchId == null) return "等待一键传三";
        // 原生详细摘要可以带底层报错，只投影公开进度和已知阶段，不返回账号或异常原文。
        var parts = state.Summary.Split(" · ", 2, StringSplitOptions.None);
        var progress = parts[0].StartsWith("小号世界 ", StringComparison.Ordinal)
            && parts[0][5..].All(c => char.IsAsciiDigit(c) || c == '/') ? parts[0] + " · " : "";
        var phase = parts.ElementAtOrDefault(1) ?? "";
        if (phase is "已完成" or "正在准备账号" or "锄地中" or "等待全员入队" or "人工停止" or "主号人工停止"
            or "主号未完成账号核对" or "请核对游戏昵称，不能缺失或重名" or "各端传奇线路清单不一致" or "所有经验停止条件已满足")
            return progress + phase;
        return progress + (state.Active ? "本批进行中，详细等待原因请在执行端查看" : "本批已结束，详细结果请在执行端查看");
    }

    private static WebSpecialTarget RequireWebSpecialTarget(IReadOnlyList<ControlRoomPlayer> players, string uid)
    {
        var matching = players.Where(p => p.Online && p.PlayerUid == uid).Take(2).ToArray();
        if (matching.Length != 1 || matching[0] is not { ClientInstanceId.Length: > 0, MachineId.Length: > 0, ConnectionId.Length: > 0 } p)
            throw new WebSpecialRejectedException($"成员 {uid} 不在线或执行端不唯一，未发送");
        return new(uid, p.ClientInstanceId, p.MachineId, p.ConnectionId);
    }

    private async Task<RemoteCenterReply> ExecuteWebRoomSpecialAsync(string requestId, RemoteCenterRequest request, Func<bool> stillAuthorized)
    {
        if (request.Operation is not ("room.special.get" or "room.special.run")) return RemoteCenterReply.Rejected("不支持的特殊房间操作");
        if (!stillAuthorized() || !IsExecutorMode || _config is not { } config || _signalRClient is not { } client
            || request.ExpectedMachineId != HostMachineIdentity.Current || request.TargetInstanceId != config.ClientInstanceId
            || GetAssistantRoomIdentity() is not { } connection)
            return RemoteCenterReply.Rejected("本机不是当前房间中已确认的本人执行端");

        var code = RoomCode;
        var roomType = WebSpecialRoomType();
        var context = CurrentControlContext();
        var profileId = config.ActiveRoomProfileId;
        var stop = Volatile.Read(ref _potStopVersion);
        var purchaseStop = Volatile.Read(ref _purchaseOnlineCancellationVersion);
        var reset = Volatile.Read(ref _localResetVersion);
        bool Ready() => stillAuthorized() && IsExecutorMode && !IsStandaloneMode && ReferenceEquals(config, _config)
            && ReferenceEquals(client, _signalRClient) && client.ControlContext == context && CurrentControlContext() == context
            && config.ActiveRoomProfileId == profileId && code == RoomCode && roomType == WebSpecialRoomType()
            && connection == GetAssistantRoomIdentity() && connection == _roomMemberEpoch && client.DesktopControlUid == config.PlayerUid;
        bool CanAct() => Ready() && CanEditConfiguration && !RoomSwitchHasPendingRequest && _localResetGate.CurrentCount != 0
            && Volatile.Read(ref _ordinaryStopInProgress) == 0 && stop == Volatile.Read(ref _potStopVersion)
            && purchaseStop == Volatile.Read(ref _purchaseOnlineCancellationVersion) && reset == Volatile.Read(ref _localResetVersion);
        if (!Ready()) return RemoteCenterReply.Rejected("当前房间成员尚未同步，请刷新");
        var apply = request.Operation == "room.special.run";
        if (!apply && request.PayloadJson is null) return ReadWebSpecialRoom(code, roomType, connection, CanAct());
        if (!CanAct()) return RemoteCenterReply.Rejected(WebSpecialChanged);

        var sendStarted = false;
        try
        {
            var draft = Decode<WebSpecialAction>(request.PayloadJson);
            var selected = draft.SelectedUids ?? [];
            if (draft.RoomCode != code || selected.Length > 64 || selected.Any(uid => string.IsNullOrWhiteSpace(uid) || uid.Length > 64)
                || selected.Distinct(StringComparer.Ordinal).Count() != selected.Length
                || draft.Action != "purchase.start" && (draft.RunWaitingTask || draft.RunCompletionAction))
                return RemoteCenterReply.Rejected("房间、所选主号或本次选项无效");
            var actionRoom = draft.Action switch
            {
                "purchase.start" or "purchase.endWait" => ControlRoomType.Purchase,
                "pot.start" or "pot.online" => ControlRoomType.Pot,
                "chuansan.start" => ControlRoomType.ChuanSan,
                _ => null
            };
            if (roomType != actionRoom || (draft.Action is "purchase.start" or "pot.start" ? selected.Length == 0 : selected.Length != 0))
                return RemoteCenterReply.Rejected("当前房间不支持该操作，或没有有效的主号选择");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (apply && (string.IsNullOrEmpty(request.ExpectedRevision) || draft.ExpiresAtMs is not long expiry
                || expiry <= now || expiry > now + WebSpecialConfirmationMs)) return RemoteCenterReply.Rejected(WebSpecialChanged);
            var expiresAtMs = apply ? draft.ExpiresAtMs!.Value : now + WebSpecialConfirmationMs;
            bool StillConfirmed() => CanAct() && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < expiresAtMs;
            async Task<RemoteCenterReply> ConfirmOrRunAsync(object stamp, object detail, Func<Task<RemoteCenterReply>> send)
            {
                if (!StillConfirmed()) return RemoteCenterReply.Rejected(WebSpecialChanged);
                // opaque, process-local, scoped to this connection and to precisely the state shown in the confirm dialog.
                var revision = Convert.ToHexString(HMACSHA256.HashData(RoomProfilesRevisionKey, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    domain = "room.special.v1", draft.Action, code, context, connection, config.ClientInstanceId,
                    profileId, stop, purchaseStop, reset, expiresAtMs, stamp
                })));
                if (!apply) return RemoteCenterReply.Ok(new { roomCode = code, roomType, action = draft.Action, expiresAtMs, detail }, revision);
                return request.ExpectedRevision == revision ? await send() : RemoteCenterReply.Rejected(WebSpecialChanged);
            }

            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var snapshot = await client.ReadConfirmedRoomSnapshotAsync(config.PlayerUid, request.TargetInstanceId, budget.Token);
            if (!StillConfirmed() || snapshot?.Players is not { } players)
                return RemoteCenterReply.Rejected("当前房间的唯一执行端及成员未能确认，请刷新后再操作");
            if (RequireWebSpecialTarget(players, config.PlayerUid).MachineId != request.ExpectedMachineId)
                return RemoteCenterReply.Rejected(WebSpecialChanged);
            string Name(string uid) => players.FirstOrDefault(p => p.PlayerUid == uid && p.Online)?.PlayerName is { Length: > 0 } name
                ? name : WebSpecialName(uid);

            switch (draft.Action)
            {
                case "purchase.start":
                {
                    if (!IsArtifactsPurchaseRoom || IsPurchaseViewHistorical || _sendingQuickPurchase || _endingPurchaseFinalWait)
                        return RemoteCenterReply.Rejected("团购状态待同步或已有确认正在处理");
                    var probe = await client.SyncArtifactsPurchaseAsync(new(code, false, false, 0,
                        RecoveryVersion: 1, RegistrationProbe: true), budget.Token);
                    if (!StillConfirmed() || probe is not { IsPurchaseRoom: true, RecoveryVersion: >= 1, Settings: { } settings, View: { } view })
                        return RemoteCenterReply.Rejected("服务端未确认当前团购待办，请同步或更新后再操作");
                    var mains = ArtifactsPurchaseBinding.MainUids(config.TeamUids, EffectivePurchaseSettings(settings, view));
                    if (selected.Except(mains, StringComparer.Ordinal).Any()) return RemoteCenterReply.Rejected("所选成员不再是当前主号");
                    var targets = selected.Select(uid => RequireWebSpecialTarget(players, uid)).ToArray();
                    var models = targets.Select(t => Members.FirstOrDefault(m => m.PlayerUid == t.Uid && m.Online
                        && m.ClientInstanceId == t.InstanceId && m.MachineId == t.MachineId)).ToArray();
                    if (models.Any(m => m == null)) return RemoteCenterReply.Rejected(WebSpecialChanged);
                    bool TargetsCurrent() => models.All(m => m != null && CanStartCardTask(m)) && targets.All(t =>
                        SamePurchaseTarget(new MemberBindingTarget(t.Uid, t.InstanceId, t.MachineId, code)));
                    if (!TargetsCurrent()) return RemoteCenterReply.Rejected(WebSpecialChanged);
                    var leaders = await Task.WhenAll(models.Select(m => m!).Select(m => LoadPurchaseConfirmationMemberAsync(m,
                        PurchaseConfirmationMember(m), PurchaseTarget(m), budget.Token)));
                    if (!StillConfirmed() || !TargetsCurrent() || _sendingQuickPurchase || _endingPurchaseFinalWait || IsPurchaseViewHistorical)
                        return RemoteCenterReply.Rejected(WebSpecialChanged);
                    var opened = CaptureManualPurchaseRequest(code, selected, view, supportsAttempts: true) with
                    {
                        OperationId = requestId, RunWaitingTask = draft.RunWaitingTask, RunCompletionAction = draft.RunCompletionAction
                    };
                    var detail = leaders.Select(m => new { uid = m.Uid, name = Name(m.Uid), binding = m.Bindings,
                        bulkRoute = m.PurchaseBulkRoute, waitingTask = m.PurchaseWaitingTask,
                        completion = m.PurchaseCompletionDescription ?? ArtifactsPurchaseBinding.CompletionDescription(m.CompletionAction),
                        action = ArtifactsPurchaseBinding.ManualActionText(view.Members.FirstOrDefault(v => v.Uid == m.Uid)) }).ToArray();
                    return await ConfirmOrRunAsync(new { targets, view.BatchId, settings, opened.ExpectedAttempts,
                        policies = detail.Select(m => new { m.uid, m.binding, m.waitingTask, m.completion, m.action }).ToArray() },
                        new { members = detail }, async () =>
                        {
                            lock (_pendingPurchaseResets)
                                if (selected.Any(_pendingPurchaseResets.ContainsKey)) return RemoteCenterReply.Rejected(WebSpecialChanged);
                            _sendingQuickPurchase = true;
                            try
                            {
                                bool Current() => StillConfirmed() && !IsPurchaseViewHistorical && TargetsCurrent();
                                if (!Current()) return RemoteCenterReply.Rejected(WebSpecialChanged);
                                sendStarted = true;
                                var reply = await SendConfirmedManualPurchaseAsync(client, opened, Current,
                                    targets.Select(t => new ConfirmedRoomExecutor(t.Uid, t.InstanceId, t.MachineId, t.ConnectionId)).ToArray());
                                if (reply == null) return RemoteCenterReply.Unknown(requestId, "团购原请求结果未确认；请核对当前批次，不会自动新建请求");
                                var results = selected.Select(uid => new { uid, name = Name(uid), status = PurchaseReceiptText(reply, uid) }).ToArray();
                                var result = reply.Accepted ? RemoteCenterReply.Ok(message: reply.Reason ?? "服务端已处理安排，执行进度见成员状态")
                                    : RemoteCenterReply.Rejected(reply.Reason ?? "团购未获受理");
                                result.PayloadJson = JsonSerializer.Serialize(new { results });
                                return result;
                            }
                            finally
                            {
                                _sendingQuickPurchase = false;
                                System.Windows.Input.CommandManager.InvalidateRequerySuggested();
                            }
                        });
                }
                case "purchase.endWait":
                {
                    if (_sendingQuickPurchase || !CanEndPurchaseFinalWait || CurrentPurchaseFinalWait is not { } wait
                        || players.Any(p => p.Online && wait.MainUids.Contains(p.PlayerUid)))
                        return RemoteCenterReply.Rejected("当前没有可结束的原离线等待，或名单内主号已在线");
                    return await ConfirmOrRunAsync(wait, new { batchId = wait.BatchId, waitUntilUtc = wait.WaitUntilUtc,
                        members = wait.MainUids.Select(uid => new { uid, name = Name(uid) }).ToArray() }, async () =>
                        {
                            if (!CanEndPurchaseFinalWait || !IsCurrentPurchaseFinalWait(wait)) return RemoteCenterReply.Rejected(WebSpecialChanged);
                            _endingPurchaseFinalWait = true;
                            try
                            {
                                sendStarted = true;
                                var reply = await RequestEndPurchaseFinalWaitAsync(client, wait, code, requestId, Ready);
                                return reply == null ? RemoteCenterReply.Unknown(requestId, "结束等待结果未确认，请核对原批次；不会重发")
                                    : reply.Accepted ? RemoteCenterReply.Ok(message: reply.Reason ?? "服务端已结束原批次离线等待")
                                    : RemoteCenterReply.Rejected(reply.Reason ?? "服务端未结束原等待");
                            }
                            finally { FinishEndPurchaseFinalWait(wait); }
                        });
                }
                case "pot.start":
                case "pot.online":
                {
                    if (!client.SupportsPot || CurrentWebPot(connection) is not { Settings: { } settings, View: { } pot }
                        || !settings.MainWorlds && !settings.HolderWorlds || settings.Limit is < 1 or > 6)
                        return RemoteCenterReply.Rejected("当前连接尚未确认罐子设置与任务状态");
                    var online = draft.Action == "pot.online";
                    var uids = online ? new[] { config.PlayerUid } : selected;
                    if (uids.Any(uid => settings.HolderUids.Contains(uid) || !pot.Members.Any(m => m.Uid == uid && !m.Holder))
                        || online && !client.SupportsCoordinatedStart) return RemoteCenterReply.Rejected("请确认主号身份及罐子上线能力");
                    var targets = uids.Select(uid => RequireWebSpecialTarget(players, uid)).ToArray();
                    var localOnline = online ? _intentLifecycle.ArmedOnlineGeneration : null;
                    bool SamePot() => CurrentWebPot(connection) is { Settings: { } current, View: { } currentView }
                        && currentView.IntentVersion == pot.IntentVersion && JsonSerializer.Serialize(settings) == JsonSerializer.Serialize(current);
                    return await ConfirmOrRunAsync(new { targets, settings, pot.BatchId, pot.IntentVersion, localOnline },
                        new { limit = settings.Limit, settings.MainWorlds, settings.HolderWorlds,
                            members = uids.Select(uid => new { uid, name = Name(uid) }).ToArray() }, async () =>
                        {
                            if (!StillConfirmed() || !SamePot()) return RemoteCenterReply.Rejected(WebSpecialChanged);
                            sendStarted = true;
                            if (online)
                            {
                                var generation = 0;
                                await MarkOnlineAsync("command", () => StillConfirmed() && SamePot()
                                    && _intentLifecycle.ArmedOnlineGeneration == localOnline, gen => generation = gen);
                                return generation == 0 ? RemoteCenterReply.Rejected("未生成新上线意图，请核对当前任务及状态")
                                    : _intentLifecycle.IsReportConfirmed(generation)
                                        ? RemoteCenterReply.Ok(message: "服务端已确认罐子上线登记；实际组队以房间状态为准")
                                        : RemoteCenterReply.Ok(message: "执行端已登记本次上线请求；服务端状态待核对，沿原上线流程接续");
                            }
                            // 网页确认不得在已有更新操作后改签；按原确认的意图版本由服务器原子裁决。
                            var requestPot = new PotSyncRequest(code, "manualConfirmed", requestId, selected.ToList(), ExpectedIntentVersion: pot.IntentVersion,
                                ConfirmedExecutors: targets.Select(t => new ConfirmedRoomExecutor(t.Uid, t.InstanceId, t.MachineId, t.ConnectionId)).ToArray());
                            var (reply, _) = await SendManualPotAsync(client, requestPot, StillConfirmed);
                            return reply == null ? RemoteCenterReply.Unknown(requestId, "罐子原请求结果未确认，请查看当前房间状态")
                                : reply.Accepted ? RemoteCenterReply.Ok(message: "罐子请求已受理，等待实际组队")
                                : RemoteCenterReply.Rejected(reply.Reason ?? "原罐子请求未获受理");
                        });
                }
                case "chuansan.start":
                {
                    if (!client.SupportsChuanSan || _chuanSanStart != null || CurrentWebChuanSan(connection) is not
                        { Active: false, Revision.Length: > 0 } state || config.ActiveRoomProfile is not { } profile || profile.RoomCode != code)
                        return RemoteCenterReply.Rejected("当前传三状态待同步、原任务尚未退出或已有请求正在处理");
                    var info = await ReadChuanSanStartSettingsAsync(config, profile, budget.Token);
                    if (!StillConfirmed() || info.RoomCode != code || info.ChuanSanRevision != state.Revision || info.ChuanSanSettings is not { } settings)
                        return RemoteCenterReply.Rejected(WebSpecialChanged);
                    var targets = settings.MainUids.Select(uid => RequireWebSpecialTarget(players, uid)).ToArray();
                    return await ConfirmOrRunAsync(new { targets, settings, state.BatchId, state.Revision }, new
                        {
                            partySize = settings.PartySize, settings.HoldersPerGroup, settings.HolderWorlds, settings.MainWorlds,
                            settings.HoldersFollow, members = settings.MainUids.Select(uid => new { uid, name = Name(uid) }).ToArray()
                        }, async () =>
                        {
                            if (!await _chuanSanGate.WaitAsync(0)) return RemoteCenterReply.Rejected("传三正在同步状态，请稍后重新确认");
                            try
                            {
                                if (!StillConfirmed() || _chuanSanStart != null || CurrentWebChuanSan(connection) is not
                                    { Active: false } current || current.BatchId != state.BatchId || current.Revision != state.Revision)
                                    return RemoteCenterReply.Rejected(WebSpecialChanged);
                                var start = CreateChuanSanStart(code, requestId, state.BatchId, state.Revision) with
                                {
                                    Operation = ChuanSanRequest.ConfirmedStartOperation,
                                    ConfirmedExecutors = targets.Select(t => new ConfirmedRoomExecutor(t.Uid, t.InstanceId, t.MachineId, t.ConnectionId)).ToArray()
                                };
                                using var sendBudget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                                sendStarted = true;
                                var reply = await client.SyncChuanSanAsync(start, sendBudget.Token);
                                if (reply == null) return RemoteCenterReply.Unknown(requestId, "传三原请求结果未确认，请查看批次状态；不会重发");
                                if (!reply.Accepted) return RemoteCenterReply.Rejected(reply.Reason ?? "原传三请求未获受理");
                                if (Ready()) PublishChuanSanState(state.Identity, connection, reply);
                                return RemoteCenterReply.Ok(message: "传三请求已受理，等待主号和小号就绪");
                            }
                            finally { _chuanSanGate.Release(); }
                        });
                }
                default: return RemoteCenterReply.Rejected("不支持的特殊房间操作");
            }
        }
        catch (WebSpecialRejectedException ex) { return RemoteCenterReply.Rejected(ex.Message); }
        catch (Exception ex)
        {
            // 原生网络、账号核对错误可能带本机路径或凭据。网页只返回已知阶段，详细日志留在执行端。
            AddLog("[网页特殊房间] " + ex.Message);
            return sendStarted ? RemoteCenterReply.Unknown(requestId, "原房间请求结果未确认，请核对原回执及实际房间状态")
                : RemoteCenterReply.Rejected("未能确认原房间及操作状态，本次未发送，请刷新后再试");
        }
    }
}
