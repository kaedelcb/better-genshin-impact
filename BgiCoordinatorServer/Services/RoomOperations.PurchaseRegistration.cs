using BgiCoordinatorServer.Models;
using Mistletoe.Shared;
using MainPhase = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseMainPhase;
using Wholesale = BgiCoordinatorServer.Services.ArtifactsGroupPurchaseWholesale;

namespace BgiCoordinatorServer.Services;

public sealed partial class RoomOperations
{
    private static bool IsPurchaseRegistered(ArtifactsGroupPurchaseSnapshot state, string uid) =>
        state.Mains.Any(m => m.Uid == uid && m.Participating && (m.Registered && m.Phase != MainPhase.Settled
            || m.RetryAfterRelease?.OnlineAfterCancel != null || m.ResumeAfterRelease))
        || state.Holders.Any(h => h.Uid == uid && h.Registered && !h.Withdrawn);

    private bool HasPurchaseReceipt(string group, ControlRoomPlayer player, int generation, DateTime now) =>
        player.OnlineEventGeneration == generation && RoomManager.HasLiveOnlineIntent(player, now)
        && _roomManager.HasOnlineReceipt(group, player.ConnectionId, generation);

    // 下限只在发生冲突时返回。离线重置后重连产生的较小新边沿可以有效，旧重置值本身仍不可重用。
    private int PurchaseGenerationConflict(string group, PurchaseRoomRuntime room, ControlRoomPlayer player,
        PurchaseSyncRequest request, bool alreadyRegistered, bool hasReceipt)
    {
        var generation = request.OnlineGeneration;
        if (!request.OnlineReady || generation <= 0 || alreadyRegistered) return 0;
        var uid = player.PlayerUid;
        var previous = SamePurchaseSource(room, player) ? room.Generations.GetValueOrDefault(uid) : 0;
        var used = Math.Max(previous, room.Recovery.HighestUsed.GetValueOrDefault(PurchaseSource(player)));
        var floor = Math.Max(used, player.OnlineEventGeneration);
        var reset = room.ResetOnline.GetValueOrDefault(uid);
        if (reset != null)
        {
            if (player.ClientInstanceId == (reset.PurchaseClientInstanceId ?? reset.ClientInstanceId))
                floor = Math.Max(floor, reset.PurchaseGeneration);
            if (player.ClientInstanceId == reset.ClientInstanceId) floor = Math.Max(floor, reset.ControlGeneration);
            if (!IsAfterPurchaseReset(reset, player, generation)) return floor;
        }
        if (generation < player.OnlineEventGeneration || !hasReceipt
            && _roomManager.HasOnlineReceipt(group, player.ConnectionId, generation)) return floor;
        if (reset is { AwaitingOnline: true }) return 0;
        // 同一份仍有效的正式报名在新连接上先补原回执。原小号待命可以跨批沿用。
        // 已消费/过期的当前连接回执已在上面判为冲突，才需要更换登记号。
        var state = room.State.Snapshot();
        if (generation == previous && (IsPurchaseRegistered(state, uid) || state.Holders.Any(h => h.Uid == uid && (!h.Withdrawn || state.Ended)))
            && !room.Recovery.WithdrawnHolders.Contains(uid) && !HasCurrentPurchaseStop(room, uid)) return 0;
        return generation <= used ? floor : 0;
    }

    private bool CanCarryPurchaseHolder(string group, PurchaseRoomRuntime room, string uid,
        List<ControlRoomPlayer> players, DateTime now)
    {
        if (PotMemberBusy(uid) || _controlRoomAuth.IsBlocked(uid) || HasPurchaseInstruction(room, uid, "CompletionAction")
            || HasCurrentPurchaseStop(room, uid) || room.Recovery.WithdrawnHolders.Contains(uid)
            || room.ResetOnline.GetValueOrDefault(uid)?.AwaitingOnline == true) return false;
        var online = players.Where(p => p.PlayerUid == uid && p.Online).Take(2).ToArray();
        return online.Length == 1 && SamePurchaseSource(room, online[0])
            && HasPurchaseReceipt(group, online[0], room.Generations.GetValueOrDefault(uid), now);
    }

    private PurchaseSyncReply SyncPurchaseExecutor(string group, ControlRoomPlayer player, List<ControlRoomPlayer> players,
        PurchaseSyncRequest request, string[] uids, PurchaseRoomSettings settings, string roomType, PurchaseRoomRuntime room)
    {
        var uid = player.PlayerUid;
        var source = PurchaseSource(player);
        var generation = request.OnlineGeneration;
        var now = _roomManager.ControlUtcNow;
        var snapshot = room.State.Snapshot();
        var unique = players.Count(p => p.Online && p.PlayerUid == uid) == 1;
        var mine = PurchaseOwnerMatches(room, snapshot, player);
        var pinned = room.Recovery.Owners.GetValueOrDefault(uid);
        var modern = request.RecoveryVersion >= 1;
        bool CanRecoverReset(PurchaseInstruction instruction) => unique
            && (instruction.ConfirmedResetInstanceId == null && instruction.ConfirmedResetMachineId == null
                || instruction.ConfirmedResetInstanceId == player.ClientInstanceId && instruction.ConfirmedResetMachineId == player.MachineId);
        var downgrade = !modern && (room.Recovery.VersionedExecutors.Contains(source)
            || snapshot.Holders.Count > 3 && snapshot.ActiveRounds.Count > 1 && HasPurchaseWork(snapshot, uid)
                && pinned?.ConnectionId != player.ConnectionId);
        if (!mine || !unique && (pinned == null || !HasPurchaseWork(snapshot, uid)) || downgrade)
        {
            var reason = downgrade ? "当前助手无法核对派工身份，请使用支持本轮的版本"
                : !mine ? "正在等待原执行端核对作业" : "当前账号有多个执行端，等待确认唯一执行端";
            var cleanup = mine && unique ? room.Instructions.GetValueOrDefault(uid)?
                .Where(i => i.Kind is "StopPurchase" or "EndRound" || i.Kind == "ResetLocal" && CanRecoverReset(i)).ToArray() : null;
            return new(true, settings, null, cleanup ?? [], [], true, roomType, new(false, BlockedReason: reason), false, 1);
        }
        if (modern)
        {
            room.Recovery.VersionedExecutors.Add(source);
            if (!request.RegistrationProbe) room.State.EnableAcceptedWorkRecovery();
        }
        var acknowledged = request.Acknowledged ?? [];
        var pending = room.Instructions.GetValueOrDefault(uid);
        var stop = pending?.Find(i => i.Kind == "StopPurchase");
        var manual = pending?.Find(i => i.Kind == "ManualOnline");
        // 收到指令前已在本机停止；只有当前受权执行端能撤销自己未消费的这一份待办。
        if (modern && !request.RegistrationProbe && manual != null && unique
            && request.Events?.Any(e => e.Kind == "declineManual" && e.StartInstructionId == manual.Id) == true)
        {
            pending!.Remove(manual);
            room.Recovery.ManualReceipts.Remove(uid);
            if (snapshot.Mains.Any(m => m.Uid == uid && m is { Manual: true, Phase: MainPhase.Waiting }))
                ApplyPurchaseActions(group, room, room.State.StopMember(uid, now), players);
            snapshot = room.State.Snapshot();
            manual = null;
        }
        var previousGeneration = SamePurchaseSource(room, player) ? room.Generations.GetValueOrDefault(uid) : 0;
        var reset = room.ResetOnline.GetValueOrDefault(uid);
        var awaitingReset = reset is { AwaitingOnline: true };
        var hasReceipt = HasPurchaseReceipt(group, player, generation, now);
        // 结批后新待命只写当前登记和撤回记录。历史成员的 Withdrawn 属于旧批，不能否决新回执。
        var endedHolder = snapshot.Ended && snapshot.Holders.Any(h => h.Uid == uid);
        var canContinueRegistration = !awaitingReset && !HasCurrentPurchaseStop(room, uid)
            && !room.Recovery.WithdrawnHolders.Contains(uid) && (endedHolder || IsPurchaseRegistered(snapshot, uid))
            && !room.State.IsEndingCancelledRound(uid);
        var recordedRegistration = previousGeneration == generation && generation > 0 && canContinueRegistration;
        // 换号后控制房回执可能先于正式团购登记。用户明确撤回当前控制房号，应撤销
        // 同一执行端仍未更新的原正式报名，而不是把旧的准入留在队列中。
        var replacedGenerations = modern ? request.ReplacedRegistrationGenerations?.Where(n => n > 0 && n < generation).ToHashSet() : null;
        var withdrawRenewingRegistration = !request.OnlineReady && previousGeneration > 0 && generation > previousGeneration
            && canContinueRegistration && (replacedGenerations?.Contains(previousGeneration) == true
                || request.RenewedConfirmedRegistration && replacedGenerations?.Any(n => n <= previousGeneration) == true
                || player.OnlineEventGeneration == generation && _roomManager.HasOnlineReceipt(group, player.ConnectionId, generation));
        // 已确认报名的续号可核对同源服务端未收到的登记号；首次新请求的历史下限不代表旧授权。
        var renewalStopped = replacedGenerations is { Count: > 0 } && stop != null
            && (stop.OnlineGeneration == null || replacedGenerations.Contains(stop.OnlineGeneration.Value)
                || request.RenewedConfirmedRegistration && replacedGenerations.Any(n => n <= stop.OnlineGeneration.Value));
        // 原正式报名保持有效；尚无当前控制房回执时，不把可恢复的待命解释为撤回。
        // 活动作业仍按原派工核对，避免因回执丢失重新登记一份作业。
        var registered = recordedRegistration && (hasReceipt || !endedHolder && (!modern || HasPurchaseWork(snapshot, uid)));
        // 人工批没有选择这个人不是编号冲突。旧信号即使跨批重传也不能成为一次新开团。
        var excluded = manual == null && !registered && generation > 0 && !room.State.AwaitingRegistrationAfterReset(uid)
            && (room.Recovery.ExcludedGeneration.GetValueOrDefault(source) == generation
                || !snapshot.Ended && snapshot.Mains.Any(m => m.Uid == uid && !m.Participating));
        var conflict = excluded ? 0 : PurchaseGenerationConflict(group, room, player, request, registered, hasReceipt);
        var canTakeCompletion = !room.Recovery.Completions.TryGetValue(uid, out var owner) || owner.Matches(player);
        if (manual != null && request.OnlineReady && generation > 0 && acknowledged.Contains(manual.Id))
            room.Recovery.ManualReceipts[uid] = new(manual.Id, source, generation);
        var durableAck = manual != null && room.Recovery.ManualReceipts.GetValueOrDefault(uid)
            == new PurchaseManualReceipt(manual.Id, source, generation);
        var liveAck = manual != null && hasReceipt && request.LiveManualOnlineAcknowledged?.Contains(manual.Id) == true;
        if (!request.RegistrationProbe)
        {
            // 收到人工指令不等于报名成功。原指令只在正式登记后删除，内存确认可先推进执行。
            if (pending?.Any(i => i.Kind == "WaitingTask" && acknowledged.Contains(i.Id)) == true)
                room.State.ConfirmWaitingTask(uid);
            pending?.RemoveAll(i => i.Kind != "ManualOnline" && acknowledged.Contains(i.Id)
                && !IsPurchaseReleaseInstruction(i) && (i.Kind != "ResetLocal" || CanRecoverReset(i))
                && (i.Kind != "CompletionAction" || canTakeCompletion || !modern && unique && room.State.IsTerminal));
        }
        string? blocked = null;
        if (request.OnlineReady && !registered)
        {
            if (generation <= 0) blocked = "等待有效上线编号";
            else if (pending?.FirstOrDefault(i => i.Kind == "ResetLocal") is { } pendingReset)
                blocked = CanRecoverReset(pendingReset) ? "等待执行端确认重置" : "原执行端尚未确认重置；换机请重新确认重置";
            else if (room.State.IsEndingCancelledRound(uid) || awaitingReset && room.State.ResetReleasePending(uid))
                blocked = "等待原轮作业退出或占位释放";
            else if (renewalStopped) blocked = "原上线续号已被人工停止，等待新的明确上线";
            else if (endedHolder && room.Recovery.WithdrawnHolders.Contains(uid) && generation <= previousGeneration
                || request.AutomaticHolderOnline && (awaitingReset || stop != null || room.Recovery.WithdrawnHolders.Contains(uid)
                    || !endedHolder && snapshot.Holders.Any(h => h.Uid == uid && h.Withdrawn))) blocked = "已人工下线，等待新的明确上线";
            else if (conflict > 0) blocked = "上线编号与本执行端的历史登记冲突，等待重新登记";
            else if (manual != null && !durableAck && !liveAck) blocked = "等待执行端确认本次人工安排";
            else if (request.RegistrationProbe) blocked = "等待正式报名";
            else if (!hasReceipt && (modern || awaitingReset || room.State.AwaitingRegistrationAfterReset(uid)
                || room.State.RequiresFreshOnlineAfterCancel(uid) || stop is { OnlineGeneration: null }
                || stop?.OnlineGeneration == generation)) blocked = "等待当前执行端的控制房上线回执";
            else if (PotMemberBusy(uid)) blocked = "等待罐子任务结束";
            else if (HasPurchaseInstruction(room, uid, "CompletionAction")) blocked = "等待确认上一轮收尾";
            else if (excluded)
            {
                if (!request.RegistrationProbe)
                    room.Recovery.ExcludedGeneration[source] = generation;
                blocked = "本次人工安排未选择该主号";
            }
        }
        if (!request.RegistrationProbe)
        {
            var online = request.OnlineReady && blocked == null;
            var newerOnline = player.OnlineEventGeneration > generation
                && RoomManager.HasLiveOnlineIntent(player, now);
            if (request.AutomaticHolderOnline && hasReceipt && unique
                && (stop != null || !awaitingReset && blocked == "已人工下线，等待新的明确上线"))
                _roomManager.DisarmOnlineEvents(group, [uid]);
            if (stop != null && online && hasReceipt) pending!.Remove(stop);
            // 结批后主号的 registered 已经变为 false，但同一代次的上线意图仍可能保留在房间服务端。
            // 只清除当前连接确实持有的同代次意图，避免旧的迟到同步撤销新的上线。
            if (room.State.IsTerminal && !request.OnlineReady && unique && manual == null && !newerOnline)
            {
                if (hasReceipt) _roomManager.DisarmOnlineEvents(group, [uid]);
                if (endedHolder && (recordedRegistration || withdrawRenewingRegistration))
                {
                    // 收尾回执和重传会以旧代次同步离线。它只消费该次报名，不能把正常结批写成禁止自动待命的人工撤回。
                    // 明确停止会清除 CompletionGenerations；换号撤回及未结清的收尾仍按原撤回处理。
                    var completed = recordedRegistration && canTakeCompletion
                        && room.Recovery.CompletionGenerations.GetValueOrDefault(uid) == generation
                        && !HasPurchaseInstruction(room, uid, "CompletionAction");
                    if (!completed) room.Recovery.WithdrawnHolders.Add(uid);
                    registered = false;
                }
            }
            if (room.State.IsTerminal && online && !registered && TryPurchaseRoles(uids, settings, out var mains, out var holders)
                && mains.Contains(uid, StringComparer.Ordinal))
            {
                room = NewPurchaseRuntime(group, uids, mains, holders, settings, room, preserveBatchCompleted: false);
                foreach (var holder in holders.Where(h => CanCarryPurchaseHolder(group, room, h, players, now)))
                    ApplyPurchaseActions(group, room, room.State.Register(holder, Wholesale.Unknown, now), players);
            }
            else if (room.State.IsTerminal && online && snapshot.Holders.Any(h => h.Uid == uid) && hasReceipt)
            {
                // 结批后小号可以单独恢复待命，不改变已结清批次的历史角色和结果。
                room.RecordGeneration(player, generation);
                room.Recovery.WithdrawnHolders.Remove(uid);
                if (reset != null) room.ResetOnline[uid] = reset with { AwaitingOnline = false };
                registered = true;
            }
            if (!room.State.IsTerminal)
            {
                if (modern && generation > 0 && !newerOnline)
                    room.State.SetHolderRegistrationPending(uid, generation, source, request.OnlineReady && blocked is
                        ("上线编号与本执行端的历史登记冲突，等待重新登记" or "等待当前执行端的控制房上线回执"
                            or "等待罐子任务结束" or "等待确认上一轮收尾"));
                if (recordedRegistration || registered || online || generation == 0 && request.DeferForManualWork)
                    room.State.SetManualDeferral(uid, request.DeferForManualWork);
                var withdrawPendingRegistration = !request.OnlineReady && generation > 0 && snapshot.Holders.Any(h => h.Uid == uid
                    && (h.PendingRegistrationGeneration == generation || replacedGenerations?.Contains(h.PendingRegistrationGeneration) == true)
                    && h.PendingRegistrationSource == source);
                if (!request.OnlineReady && (recordedRegistration || withdrawRenewingRegistration || withdrawPendingRegistration)
                    && manual == null && !newerOnline
                    && !snapshot.Mains.Any(m => m.Uid == uid && m.RetryAfterRelease != null))
                {
                    if (unique) _roomManager.DisarmOnlineEvents(group, [uid]);
                    if (snapshot.Holders.Any(h => h.Uid == uid)) room.Recovery.WithdrawnHolders.Add(uid);
                    ApplyPurchaseActions(group, room, room.State.StopMember(uid, now), players);
                    registered = false;
                }
                // 本次同步附带的启动事实先于同次等待超时。派工身份须与终态使用同一判定。
                foreach (var evt in request.Events ?? [])
                    if ((evt.Kind == "groupStarted" || evt is { Kind: "report", Report.Phase: PurchasePhase.HostReady })
                        && MatchesMainDispatch(room, uid, evt, modern)) room.State.ConfirmHostStarted(evt.RoundId, uid);
                ApplyPurchaseActions(group, room, room.State.SetAvailability(AvailablePurchaseUids(room, players), now), players);
                var waits = PurchaseWaits(settings);
                if (room.State.Snapshot().Waits != waits)
                    ApplyPurchaseActions(group, room, room.State.UpdateWaitSettings(waits, now), players);
                var wholesale = request.BulkRoute switch { "A" => Wholesale.A, "B" => Wholesale.B, _ => Wholesale.Unknown };
                var checkWholesale = registered && wholesale != Wholesale.Unknown && snapshot.Mains.Any(m => m.Uid == uid
                    && m is { Manual: false, Phase: MainPhase.Waiting, Wholesale: Wholesale.Unknown });
                if (online && !room.State.IsTerminal && (!registered || checkWholesale))
                {
                    var before = room.State.Snapshot();
                    var main = before.Mains.FirstOrDefault(m => m.Uid == uid);
                    if (main == null || main.Phase == MainPhase.Waiting || room.State.RequiresFreshOnlineAfterCancel(uid))
                    {
                        var actions = room.State.Register(uid, wholesale, now, explicitUserRequest: true);
                        var current = room.State.Snapshot();
                        registered = current.Mains.Any(m => m.Uid == uid && m.Participating
                            && (m.Registered && m.Outcome != ArtifactsGroupPurchaseOutcome.Cancelled
                                || m.RetryAfterRelease?.OnlineAfterCancel != null))
                            || current.Holders.Any(h => h.Uid == uid && h.Registered && !h.Withdrawn);
                        if (registered)
                        {
                            room.RecordGeneration(player, generation);
                            room.Recovery.CompletionGenerations[uid] = 0;
                            if (modern) BindPurchaseExecutor(room, uid, players);
                            room.Recovery.WithdrawnHolders.Remove(uid);
                            if (awaitingReset) room.ResetOnline[uid] = reset! with { AwaitingOnline = false };
                        }
                        ApplyPurchaseActions(group, room, actions, players);
                    }
                    if (!registered) blocked = "正在核对原轮及当前报名资格";
                }
                foreach (var evt in request.Events ?? [])
                {
                    // 助手在原作业退出后补查单人世界，已没有原生入世计数。只允许与本派工的退出证明成对补交。
                    var exitProof = evt is { Kind: "report", Report: { Phase: PurchasePhase.Released, Visit: 0 }, StartInstructionId.Length: > 0 }
                        && request.Events!.Any(e => e.Kind == "groupCancelled" && e.RoundId == evt.RoundId
                            && e.StartInstructionId == evt.StartInstructionId);
                    ApplyPurchaseEvent(group, room, uid, evt, now, players, modern, exitProof);
                }
                ApplyPurchaseActions(group, room, room.State.Tick(now), players);
            }
            if (registered && request.OnlineReady && durableAck && (!modern || hasReceipt))
            {
                pending?.Remove(manual!);
                room.Recovery.ManualReceipts.Remove(uid);
            }
        }
        var persisted = PersistPurchaseRoom(group, room);
        var instructions = room.Instructions.GetValueOrDefault(uid)?.Where(i => (i.Kind != "ResetLocal" || CanRecoverReset(i))
            && (i.Kind != "WaitingTask" || !request.DeferForManualWork)
            && (i.Kind != "CompletionAction" || canTakeCompletion)
            && (!request.RegistrationProbe || i.Kind is "ManualOnline" or "ResetLocal" or "StopPurchase" or "EndRound")).ToArray() ?? [];
        // 小号全部释放后，原轮不再参与活动轮次投影。只为仍在独立收尾的主号重新确认释放事实，
        // 让重启后的 BGI 能继续读取原轮，同时保留其他轮次的站位观测时间。
        var finishingRoundId = room.State.Snapshot().Mains.FirstOrDefault(m => m.Uid == uid && m.Participating
            && m.Phase == MainPhase.Finishing)?.RoundId;
        return new(true, settings, PurchaseView(room, players), instructions,
            room.Rounds.Values.Select(view => view with
            {
                Snapshot = view.Snapshot with
                {
                    ServerTimeUtc = view.RoundId == finishingRoundId && !view.Snapshot.CollectionTimedOut
                        && view.Snapshot.Members is { Count: 3 } holders && holders.All(h => h.Released)
                        ? now : view.Snapshot.ServerTimeUtc,
                    CompletedRoutes = room.CompletedRoutes.GetValueOrDefault(view.RoundId + ":" + uid),
                    UnconfirmedRoutes = room.RunningRoutes.GetValueOrDefault(view.RoundId + ":" + uid)
                }
            }).ToArray(), true, roomType, new(registered, conflict, blocked), persisted, 1, _roomManager.ControlUtcNow);
    }
}
