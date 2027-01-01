namespace BgiCoordinatorServer.Gateway;

/// <summary>控制房间命令与业务回执；未 opt-in 的旧入房继续使用 JoinRejected/成员列表事件。</summary>
public sealed partial class GatewayDispatcher
{
    private bool CanWriteChuanSan(GatewayEnvelope env, GatewayHandlerContext ctx) =>
        GetString(env, "roomType") != Mistletoe.Shared.ControlRoomType.ChuanSan
        || _tracker.TryGet(ctx.ConnectionId, out var hello) && hello?.ClientKind == "assistant"
            && hello.Capabilities?.Contains(Mistletoe.Shared.ChuanSanRoomSettings.Capability) == true;

    private async Task<object?> SaveMemberRoomTypeAsync(GatewayEnvelope env, GatewayHandlerContext ctx, bool requireExpectedType)
    {
        string? expectedRoomType = null;
        if (requireExpectedType && (env.Payload?["expectedRoomType"] is not System.Text.Json.Nodes.JsonValue value
            || !value.TryGetValue<string>(out expectedRoomType) || !Mistletoe.Shared.ControlRoomType.IsValid(expectedRoomType)))
            return new Services.ControlRoomManagementResult(false, "缺少有效的原房间类型，请重新读取房间后再保存。");
        if (!CanWriteChuanSan(env, ctx)) return new Services.ControlRoomManagementResult(false, "当前助手不支持传三设置。");
        var code = GetString(env, "roomCode");
        var result = _ops.SaveMemberRoomType(code, GetString(env, "playerUid"), GetString(env, "password"), GetString(env, "roomType"),
            Get<Mistletoe.Shared.ChuanSanRoomSettings>(env, "chuanSanSettings"), Get<string>(env, "expectedChuanSanRevision"), expectedRoomType);
        if (result.Success) await _ops.NotifyExecutionChangedAsync(code, null);
        return result;
    }

    partial void RegisterControlRoom()
    {
        _commands[GatewayProtocol.Names.ControlCreateRoom] = (env, ctx) => Task.FromResult<object?>(
            !CanWriteChuanSan(env, ctx) ? new Models.ControlRoomCreateResult(false, Reason: "当前助手不支持传三设置。") :
            _ops.CreateControlRoom(ctx, GetString(env, "password"), GetString(env, "playerUid"),
                GetStringList(env, "allowedUids") ?? [], GetString(env, "ownerPublicKey"), Get<Dictionary<string, string>>(env, "gameNicknames"),
                Get<string>(env, "roomType"), Get<Mistletoe.Shared.ChuanSanRoomSettings>(env, "chuanSanSettings")));

        _queries[GatewayProtocol.Names.ControlRoomOwnerChallenge] = (env, ctx) => Task.FromResult<object?>(
            _ops.GetRoomOwnerChallenge(ctx, GetString(env, "action"), GetString(env, "playerUid"), GetString(env, "roomCode")));
        _queries[GatewayProtocol.Names.ControlRoomOwnerList] = (env, ctx) => Task.FromResult<object?>(
            _ops.ListOwnedControlRooms(ctx, GetString(env, "playerUid"), GetString(env, "ownerPublicKey"),
                GetString(env, "challenge"), GetString(env, "signature")));
        _commands[GatewayProtocol.Names.ControlRoomOwnerDelete] = (env, ctx) => Task.FromResult<object?>(
            _ops.DeleteOwnedControlRoom(ctx, GetString(env, "playerUid"), GetString(env, "roomCode"),
                GetString(env, "ownerPublicKey"), GetString(env, "challenge"), GetString(env, "signature")));

        _queries[GatewayProtocol.Names.ControlRoomMemberGet] = (env, _) => Task.FromResult<object?>(
            _ops.GetMemberControlRoom(GetString(env, "roomCode"), GetString(env, "playerUid"), GetString(env, "password")));
        _commands[GatewayProtocol.Names.ControlRoomMemberPurchase] = async (env, _) =>
        {
            var code = GetString(env, "roomCode");
            var result = _ops.SaveMemberPurchaseSettings(code, GetString(env, "playerUid"), GetString(env, "password"),
                Get<Mistletoe.Shared.PurchaseRoomSettings>(env, "settings"), Get<Mistletoe.Shared.PurchaseRoomSettings>(env, "expectedSettings"));
            if (result.Success) await _ops.NotifyExecutionChangedAsync(code, null);
            return result;
        };
        _commands[GatewayProtocol.Names.ControlRoomMemberHolderLaunch] = (env, _) => Task.FromResult<object?>(
            _ops.ManageMemberHolderLaunch(GetString(env, "playerUid"), GetString(env, "password"),
                Get<Mistletoe.Shared.HolderLaunchRoomRequest>(env, "request")));
        _commands[GatewayProtocol.Names.ControlRoomMemberNicknames] = (env, _) => Task.FromResult<object?>(
            _ops.SaveMemberGameNicknames(GetString(env, "roomCode"), GetString(env, "playerUid"), GetString(env, "password"),
                Get<Dictionary<string, string>>(env, "gameNicknames")));
        _commands[GatewayProtocol.Names.ControlRoomMemberType] = (env, ctx) => SaveMemberRoomTypeAsync(env, ctx, requireExpectedType: false);
        // Do not put this precondition on the legacy wire route: an older server would ignore it.
        _commands["control.roomMemberTypeChecked"] = (env, ctx) => SaveMemberRoomTypeAsync(env, ctx, requireExpectedType: true);
        _commands[GatewayProtocol.Names.ControlRoomMemberDelete] = (env, _) => Task.FromResult<object?>(
            _ops.DeleteMemberControlRoom(GetString(env, "roomCode"), GetString(env, "playerUid"), GetString(env, "password")));

        _commands[GatewayProtocol.Names.ControlJoinRoom] = async (env, ctx) =>
        {
            var result = await _ops.JoinControlRoomAsync(ctx,
                GetString(env, "roomCode", env.RoomCode ?? ""),
                GetString(env, "password"),
                GetString(env, "playerUid"),
                GetString(env, "playerName"),
                GetStringList(env, "allowedUids"),
                GetBool(env, "isRemote"),
                GetString(env, "clientInstanceId"),
                GetString(env, "machineId"),
                GetBool(env, "requireReady"));
            if (env.Payload?.ContainsKey("requireReady") == true) return result;
            return new { ack = true };
        };

        _commands[GatewayProtocol.Names.ControlReadyRoom] = async (env, ctx) =>
            await _ops.ReadyControlRoomAsync(ctx, Get<Models.ControlStatus>(env, "status"));
        _commands[GatewayProtocol.Names.ControlLeaveRoom] = async (env, ctx) =>
            await _ops.LeaveControlRoomAsync(ctx, GetString(env, "roomCode", env.RoomCode ?? ""),
                withdrawOnlineIntent: GetBool(env, "withdrawOnlineIntent"), bgiPrioritySwitch: GetBool(env, "bgiPrioritySwitch"),
                purchaseCompletionGeneration: GetInt(env, "purchaseCompletionGeneration"));
        _commands[GatewayProtocol.Names.ControlRoomSnapshot] = _queries[GatewayProtocol.Names.ControlRoomSnapshot]
            = async (env, ctx) => await _ops.GetControlRoomSnapshotAsync(ctx, GetString(env, "roomCode", env.RoomCode ?? ""));
        _commands[GatewayProtocol.Names.ControlRoomAccess] = _queries[GatewayProtocol.Names.ControlRoomAccess]
            = (env, _) => Task.FromResult<object?>(_ops.GetControlRoomAccess(GetString(env, "roomCode", env.RoomCode ?? ""),
                GetString(env, "password"), GetString(env, "playerUid")));

        _commands[Models.MemberAvatarCatalog.SetOperation] = async (env, ctx) =>
        {
            if (!_tracker.TryGet(ctx.ConnectionId, out var hello) || hello?.ClientKind != "assistant")
                return new Models.ControlRoomResult(false, "请通过 PC 助手更换头像");
            if (env.Payload?["id"] is not System.Text.Json.Nodes.JsonValue idNode || !idNode.TryGetValue<string>(out var id) || id is null)
                return new Models.ControlRoomResult(false, "未指定头像，未执行修改");
            return await _ops.SetMemberAvatarAsync(ctx, GetString(env, "roomCode", env.RoomCode ?? ""),
                GetString(env, "targetUid"), id, Get<byte[]>(env, "pixels"), Get<string>(env, "ring"));
        };

        _commands[GatewayProtocol.Names.ControlSendCommand] = async (env, ctx) =>
        {
            var command = Get<Models.RemoteCommand>(env, "command");
            if (command == null)
            {
                return new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest, message = "payload.command 缺失或格式错误" } };
            }
            await _ops.SendRemoteCommandAsync(ctx, command);
            return new { ack = true };
        };

        _commands[GatewayProtocol.Names.ControlReportStatus] = async (env, ctx) =>
        {
            var status = Get<Models.ControlStatus>(env, "status");
            if (status == null)
            {
                return new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest, message = "payload.status 缺失或格式错误" } };
            }
            await _ops.ReportControlStatusAsync(ctx, status);
            return new { ack = true };
        };

        _commands[GatewayProtocol.Names.ControlReportCommandResult] = async (env, ctx) =>
        {
            var result = Get<Models.RemoteCommandResult>(env, "result");
            if (result == null)
            {
                return new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest, message = "payload.result 缺失或格式错误" } };
            }
            // delivered 回传给上报方仅作观测；0（发起方离线）不算错误——回执是尽力而为通道
            var delivered = await _ops.ReportCommandResultAsync(ctx, result);
            return new { ack = true, delivered };
        };

        _commands[GatewayProtocol.Names.ControlBatchBegin] = async (env, ctx) =>
        {
            DateTimeOffset? expiry = null;
            if (env.Payload?["expiresAtUtc"] is { } node)
                expiry = node.GetValue<DateTimeOffset>();
            try
            {
                return await _ops.BeginManualCoordinatedBatchAsync(ctx, GetString(env, "requestId"),
                    GetStringList(env, "targetUids") ?? [], expiry, GetBool(env, "useCompletionActions"),
                    GetString(env, "quickCommandKey"),
                    Get<Dictionary<string, Services.CoordinatedCompletionAction>>(env, "confirmedCompletionActions"));
            }
            catch (InvalidOperationException ex) when (ex.Message is "hoeing_room_type_pot" or "participant_pot_active")
            {
                return new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest, message = ex.Message == "hoeing_room_type_pot"
                    ? "当前为罐子房间，请使用上线罐子或一键罐子。" : "所选成员仍有罐子任务正在执行或收尾。" } };
            }
            catch (InvalidOperationException ex) when (ex.Message == "hoeing_room_type_chuansan")
            {
                return new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest, message = "传三房间不能启动普通锄地。" } };
            }
            catch (InvalidOperationException ex) when (ex.Message == "hoeing_room_type_purchase")
            {
                return new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest, message = "当前为团购房间，请使用团购上线或快捷指令。" } };
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("hoeing_completion_action_changed:", StringComparison.Ordinal)
                || ex.Message.StartsWith("hoeing_completion_action_invalid:", StringComparison.Ordinal))
            {
                // 这是明确的准入拒绝，不是连接异常；客户端不可用原开始请求等待并自动重试。
                return new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest,
                    message = "成员完成后动作配置不完整、已变化或未经确认，请重新打开确认窗口：" + ex.Message } };
            }
            catch (System.Text.Json.JsonException)
            {
                return new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest, message = "完成动作确认格式错误，请重新确认。" } };
            }
        };

        _commands[GatewayProtocol.Names.ControlBatchCancelBegin] = async (env, ctx) =>
        {
            try
            {
                return await _ops.CancelCoordinatedBeginAsync(ctx, GetString(env, "requestId"),
                    GetString(env, "batchId"), GetInt(env, "generation"));
            }
            catch (InvalidOperationException ex)
            {
                return new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest, message = ex.Message } };
            }
        };

        _commands[GatewayProtocol.Names.ControlBatchCurrent] = (env, ctx) => Task.FromResult<object?>(
            _ops.CurrentCoordinatedBatch(ctx, GetString(env, "batchId")));

        _commands[GatewayProtocol.Names.ControlBatchUpdate] = async (env, ctx) =>
        {
            try
            {
                return await _ops.UpdateCoordinatedBatchAsync(ctx, GetInt(env, "generation"), GetString(env, "token") ?? "",
                    GetString(env, "batchId") ?? "", GetString(env, "layout") ?? "",
                    GetInt(env, "index"), GetInt(env, "attempt"), GetString(env, "result") ?? "",
                    GetString(env, "stage"), GetString(env, "reason"), GetBool(env, "restartEligible"),
                    GetString(env, "restartProof"), GetString(env, "restartEvidence"));
            }
            catch (InvalidOperationException ex) when (ex.Message == "batch_restart_waiting")
            {
                return new { error = new { code = ex.Message, message = "等待原队伍确认锄地中断" } };
            }
        };

        _commands["control.memberSwitch.request"] = async (env, ctx) =>
            await _ops.RequestMemberCardSwitchAsync(ctx, Get<Services.RoomOperations.MemberCardSwitchRequest>(env, "request"));
        _commands["control.memberReset.options"] = (env, ctx) => Task.FromResult<object?>(
            _ops.ReadMemberCardResetOptions(ctx, Get<Services.RoomOperations.MemberCardResetAddress>(env, "target")));
        _commands["control.memberReset.apply"] = async (env, ctx) =>
            await _ops.ApplyMemberCardResetAsync(ctx, Get<Services.RoomOperations.MemberCardResetRequest>(env, "request"));

        _commands[GatewayProtocol.Names.ControlBatchReset] = async (env, ctx) =>
        {
            try
            {
                var expectedGeneration = env.Payload != null
                    && env.Payload.TryGetPropertyValue("expectedGeneration", out var generationNode)
                    && generationNode != null
                    ? generationNode.GetValue<int?>()
                    : null;
                return await _ops.ResetCoordinatedBatchAsync(ctx,
                    GetString(env, "resetId") ?? "",
                    GetStringList(env, "targetUids") ?? [],
                    expectedGeneration,
                    GetString(env, "expectedBatchId"), GetBool(env, "onlineAfterReset"));
            }
            catch (InvalidOperationException ex)
            {
                return new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest, message = ex.Message } };
            }
        };

        _commands[GatewayProtocol.Names.ControlBatchResetCleaned] = async (env, ctx) =>
            await _ops.ConfirmCoordinatedResetCleanedAsync(ctx, GetString(env, "resetId"), GetString(env, "batchId"));

        _commands[GatewayProtocol.Names.ControlConfirmAllReady] = async (env, ctx) =>
        {
            await _ops.ConfirmAllReadyAsync(ctx, GetInt(env, "generation"));
            return new { ack = true };
        };

        _queries[GatewayProtocol.Names.ControlOnlineReceipt] = (env, ctx) => Task.FromResult<object?>(new
        {
            accepted = _ops.HasOnlineReceipt(ctx, GetString(env, "roomCode"), GetInt(env, "generation")),
            recoverableState = _ops.ReadRecoverableOnlineState(ctx, GetString(env, "roomCode"), GetInt(env, "generation")),
            recoveryEpoch = _ops.RecoverableOnlineEpoch
        });

        _commands[GatewayProtocol.Names.ControlReportOnlineEvent] = async (env, ctx) =>
        {
            if (env.Payload?.ContainsKey("expectedConnectionId") == true && GetString(env, "expectedConnectionId") != ctx.ConnectionId)
                return new Models.ControlRoomResult(false, "原上线连接已变化");
            return await _ops.ReportOnlineEventAsync(ctx, GetInt(env, "generation"),
                GetBool(env, "isOnlineReady"), GetString(env, "roomCode", env.RoomCode ?? ""), GetBool(env, "recoverableIntent"),
                GetLong(env, "intentAgeMilliseconds", -1));
        };

        _commands["control.holderLaunch"] = (env, ctx) => Task.FromResult<object?>(
            Get<Mistletoe.Shared.HolderLaunchRoomRequest>(env, "request") is { } launch
                ? _ops.ManageHolderLaunch(ctx, launch) : new Mistletoe.Shared.HolderLaunchRoomReply(Accepted: false));

        _commands["control.chuansan.pool"] = (env, ctx) => Task.FromResult<object?>(
            _tracker.TryGet(ctx.ConnectionId, out var hello) && hello?.ClientKind == "assistant"
                && hello.Capabilities?.Contains(Mistletoe.Shared.ChuanSanPlan.Capability) == true
                ? _ops.ManageChuanSanPool(Get<Mistletoe.Shared.ChuanSanPoolRequest>(env, "request"))
                : new Mistletoe.Shared.ChuanSanPoolReply(false, "当前助手不支持传三账号池"));
        _commands["control.chuansan.sync"] = (env, ctx) => Task.FromResult<object?>(
            _ops.SyncChuanSan(ctx, Get<Mistletoe.Shared.ChuanSanRequest>(env, "request")));
        _commands["control.pot.settings"] = async (env, _) =>
        {
            var request = Get<Mistletoe.Shared.PotSettingsRequest>(env, "request");
            var result = _ops.ManagePotSettings(request);
            if (result.Accepted && request?.Settings != null) await _ops.NotifyExecutionChangedAsync(request.RoomCode, null);
            return result;
        };
        _commands["control.pot.sync"] = (env, ctx) => Task.FromResult<object?>(
            _ops.SyncPot(ctx, Get<Mistletoe.Shared.PotSyncRequest>(env, "request")));

        _commands["control.artifactsPurchase.sync"] = (env, ctx) => Task.FromResult<object?>(
            Get<Mistletoe.Shared.PurchaseSyncRequest>(env, "request") is { } request
                ? _ops.SyncArtifactsPurchase(ctx, request) : new Mistletoe.Shared.PurchaseSyncReply(false, null, null, [], []));
        _commands["control.artifactsPurchase.manual"] = (env, ctx) => Task.FromResult<object?>(
            Get<Mistletoe.Shared.PurchaseManualRequest>(env, "request") is { } manual
                ? _ops.RequestManualArtifactsPurchase(ctx, manual) : new Mistletoe.Shared.PurchaseManualReply(false, "缺少团购手工请求"));

        _commands["control.artifactsPurchase.manualConfirmed"] = (env, ctx) => Task.FromResult<object?>(
            Get<Mistletoe.Shared.PurchaseManualRequest>(env, "request") is { EndFinalWait: null } manual
            && Get<Mistletoe.Shared.ConfirmedRoomExecutor[]>(env, "targets") is { Length: > 0 and <= 64 } targets
                ? _ops.RequestManualArtifactsPurchase(ctx, manual, targets) : new Mistletoe.Shared.PurchaseManualReply(false, "缺少团购主号原执行端确认"));

        _commands[GatewayProtocol.Names.ControlClearOnlineHistory] = async (env, ctx) =>
        {
            var cleared = await _ops.ClearOnlineHistoryAsync(ctx, GetString(env, "targetUid"));
            // 失败不再假 ack：调用方不在任何控制房间（或执行异常）时返回错误，
            // 避免客户端在清除未生效时仍提示"已清除"
            return cleared
                ? new { ack = true }
                : new { error = new { code = GatewayProtocol.ErrorCodes.BadRequest, message = "调用方不在控制房间中，清除未执行" } };
        };
    }
}
