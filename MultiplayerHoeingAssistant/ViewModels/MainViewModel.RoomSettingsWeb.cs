using System.Security.Cryptography;
using System.Text.Json;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private sealed record WebRoomSettingsTarget(string Server, string RoomCode, string Password, string Uid, bool BypassProxy)
    {
        public Task<OwnedAssistantRoom> ReadAsync() => AssistantRoomOwnership.ReadMemberRoomAsync(
            Server, Uid, RoomCode, Password, BypassProxy, CancellationToken.None);
    }

    private sealed record WebRoomSettingsEdit(string? Revision, string? RoomType, WebPotSettings? PotSettings,
        WebChuanSanSettings? ChuanSanSettings, WebPurchaseSettings? PurchaseSettings, Dictionary<string, string>? GameNicknames = null);

    private sealed record WebPotSettings(List<string>? HolderUids, bool? MainWorlds, bool? HolderWorlds, int? Limit)
    {
        public PotRoomSettings ToSettings(IReadOnlyCollection<string> members)
        {
            if (HolderUids is null || MainWorlds is not { } main || HolderWorlds is not { } holder || Limit is not { } limit)
                throw new RoomProfileEditRejectedException("缺少罐子角色、世界来源或数量上限");
            var settings = new PotRoomSettings(HolderUids, main, holder, limit);
            if (PotRoomEditor.Validate(settings, members) is { } issue) throw new RoomProfileEditRejectedException(issue);
            return settings;
        }
    }

    private sealed record WebChuanSanSettings(string[]? MainUids, int? HoldersPerGroup, int? HolderWorlds,
        bool? MainWorlds, bool? HoldersFollow, bool? PrepareNext, bool? StopOnAllExp)
    {
        public ChuanSanRoomSettings ToSettings(IReadOnlyCollection<string> members)
        {
            if (MainUids is null || HoldersPerGroup is not { } count || HolderWorlds is not { } worlds
                || MainWorlds is not { } main || HoldersFollow is not { } follow || PrepareNext is not { } prepare
                || StopOnAllExp is not { } stop)
                throw new RoomProfileEditRejectedException("缺少传三角色、分组、世界数或运行选项");
            var settings = new ChuanSanRoomSettings(MainUids, count, worlds, main, follow, prepare, stop);
            if (settings.Validate(members) is { } issue) throw new RoomProfileEditRejectedException(issue);
            return settings;
        }
    }

    private sealed record WebPurchaseSettings(List<string>? HolderUids, int? MainOnlineWaitSeconds, int? FinalOnlineWaitSeconds,
        int? HolderPreparationWaitSeconds, int? GatheringRecoveryWaitSeconds, bool? ShortRouteMode)
    {
        public PurchaseRoomSettings ToSettings(IReadOnlyCollection<string> members, PurchaseRoomSettings before)
        {
            if (HolderUids is not { Count: >= 3 } || HolderUids.Count >= members.Count
                || HolderUids.Distinct(StringComparer.Ordinal).Count() != HolderUids.Count || HolderUids.Except(members).Any())
                throw new RoomProfileEditRejectedException("请从本房登记成员中选择至少三个不同的占位小号，并保留主号");
            if (MainOnlineWaitSeconds is not (>= 0) || FinalOnlineWaitSeconds is not (>= 0)
                || HolderPreparationWaitSeconds is not (>= 0) || GatheringRecoveryWaitSeconds is not (>= 0))
                throw new RoomProfileEditRejectedException("四项等待时间均须为非负整数秒");
            if (ShortRouteMode != null && before.ShortRouteMode == null)
                throw new RoomProfileEditRejectedException("当前服务器未确认支持短线调试");
            return new(HolderUids, MainOnlineWaitSeconds.Value, FinalOnlineWaitSeconds.Value,
                HolderPreparationWaitSeconds.Value, GatheringRecoveryWaitSeconds.Value, ShortRouteMode ?? before.ShortRouteMode);
        }
    }

    private static WebRoomSettingsTarget? GetWebRoomSettingsTarget(AssistConfig config, AssistantRoomProfile profile)
    {
        var active = config.ActiveRoomProfileId == profile.Id;
        var server = UnifiedRoomServer.Apply(active ? config.ServerUrl : config.GetRoomServerUrl(profile));
        var password = active ? config.ControlRoomPassword : profile.Password;
        return !config.StandaloneMode && RoomServerAddress.TryNormalize(server, out var address)
            && RoomBookTransfer.IsValidRoomCode(profile.RoomCode) && !string.IsNullOrWhiteSpace(password)
            ? new(address, profile.RoomCode, password, config.PlayerUid, config.BypassSystemProxy) : null;
    }

    private (WebRoomSettingsTarget Target, Action Verify) CaptureWebRoomSettingsTarget(AssistConfig config,
        AssistantRoomProfile profile, WebRoomRequestContext owner)
    {
        var target = GetWebRoomSettingsTarget(config, profile)
            ?? throw new RoomProfileEditRejectedException("请先保存执行端的联网房间及有效房间凭据");
        var control = CurrentControlContext();
        void Verify()
        {
            if (!owner.StillAuthorized() || !IsExecutorMode || _disposing || !ReferenceEquals(config, _config)
                || CurrentControlContext() != control || RoomSwitchHasPendingRequest || RoomSwitchBlocksRoomOperations
                || !WebRoomProfileIdsValid(config) || !config.RoomProfiles.Contains(profile)
                || GetWebRoomSettingsTarget(config, profile) != target)
                throw new RoomProfileEditRejectedException("原授权、执行端或房间档案已变化，请重新读取");
        }
        Verify();
        return (target, Verify);
    }

    private static string[] RequireWebRoomMembers(OwnedAssistantRoom room, WebRoomSettingsTarget target)
    {
        var roster = room.Members?.Select(m => m.Uid).ToArray();
        if (room.RoomCode != target.RoomCode || !room.ViaMembership || roster is not { Length: >= 1 and <= 64 }
            || roster.Distinct(StringComparer.Ordinal).Count() != roster.Length
            || !AssistantRoomDraft.HasValidMemberUids([.. roster], target.Uid))
            throw new RoomProfileEditRejectedException("未确认本人是当前房间的登记成员，请核对房号和登记名单");
        return roster;
    }

    private static string? EffectiveWebRoomType(OwnedAssistantRoom room) =>
        room.RoomType == ControlRoomType.Auto && room.PurchaseSettings != null ? ControlRoomType.Purchase : room.RoomType;

    // Bind the snapshot to its original browser grant, saved profile and registered roster. No
    // plain credentials, account-pool entries or launcher data are ever returned to the page.
    private static string WebRoomSettingsRevision(WebRoomRequestContext owner, AssistantRoomProfile profile,
        WebRoomSettingsTarget target, OwnedAssistantRoom room, string[] roster)
        => Convert.ToHexString(HMACSHA256.HashData(RoomProfilesRevisionKey, JsonSerializer.SerializeToUtf8Bytes(new
        {
            Scope = owner.Prefixes.Profiles, ProfileId = profile.Id, Target = target, Roster = roster,
            room.RoomType, room.PotSettings, room.PurchaseSettings, room.ChuanSanRevision, room.GameNicknames
        })));

    private static object ProjectWebRoomSettings(AssistConfig config, AssistantRoomProfile profile,
        OwnedAssistantRoom room, bool canEdit) => new
    {
        profileId = profile.Id, room.RoomCode, roomType = room.RoomType, effectiveRoomType = EffectiveWebRoomType(room),
        members = room.Members!.Select(m => new { uid = m.Uid,
            name = room.GameNicknames?.GetValueOrDefault(m.Uid) is { Length: > 0 } name ? name : m.Name }).ToArray(),
        canEdit, gameNicknames = room.GameNicknames, canEditPurchaseWaitingTask = canEdit && profile.IsPurchaseRoom && EffectiveWebRoomType(room) == ControlRoomType.Purchase
            && room.PurchaseSettings?.HolderUids?.Contains(config.PlayerUid, StringComparer.Ordinal) == false,
        potSettings = room.PotSettings, purchaseSettings = room.PurchaseSettings, chuanSanSettings = room.ChuanSanSettings
    };

    private static async Task<OwnedAssistantRoom> ReadWebMemberRoomAsync(WebRoomSettingsTarget target, Action verify)
    {
        verify();
        OwnedAssistantRoom room;
        try { room = await target.ReadAsync(); }
        catch (Exception)
        {
            // Gateway diagnostics can contain network addresses or credentials; never forward them.
            throw new RoomProfileEditRejectedException("未能读取服务器房型及共享设置，请核对执行端房间登记、密码和协调服务器版本");
        }
        verify();
        RequireWebRoomMembers(room, target);
        return room;
    }

    private async Task<RemoteCenterReply> ReadWebRoomSettingsAsync(AssistConfig config, AssistantRoomProfile profile, WebRoomRequestContext owner)
    {
        var (target, verify) = CaptureWebRoomSettingsTarget(config, profile, owner);
        var room = await ReadWebMemberRoomAsync(target, verify);
        return RemoteCenterReply.Ok(ProjectWebRoomSettings(config, profile, room, CanEditWebRoomProfiles(config)),
            WebRoomSettingsRevision(owner, profile, target, room, RequireWebRoomMembers(room, target)));
    }

    private async Task<RemoteCenterReply> SaveWebRoomSettingsAsync(AssistConfig config, AssistantRoomProfile profile,
        WebRoomRequestContext owner, string? profileRevision, WebRoomSettingsEdit edit)
    {
        if (!_roomProfileEditGate.Wait(0)) return RemoteCenterReply.Rejected("另一个房间设置正在保存，请重新读取");
        try
        {
            var (target, verify) = CaptureWebRoomSettingsTarget(config, profile, owner);
            void VerifyBeforeWrite()
            {
                verify();
                VerifyAssistantRoomProfileEditable(config, profileRevision);
            }
            var original = await ReadWebMemberRoomAsync(target, VerifyBeforeWrite);
            var members = RequireWebRoomMembers(original, target);
            if (WebRoomSettingsRevision(owner, profile, target, original, members) != edit.Revision
                || EffectiveWebRoomType(original) != edit.RoomType)
                return RemoteCenterReply.Rejected("服务器房型、登记成员或共享设置已变化，请重新读取");

            if (edit.GameNicknames is { } nicknames)
            {
                if (edit is not { PotSettings: null, ChuanSanSettings: null, PurchaseSettings: null }
                    || edit.RoomType is not (ControlRoomType.Purchase or ControlRoomType.Pot or ControlRoomType.ChuanSan)
                    || original.GameNicknames is null || nicknames.Count == 0 || nicknames.Count > members.Length
                    || nicknames.Any(n => !members.Contains(n.Key, StringComparer.Ordinal) || n.Value is not { Length: <= 128 }
                        || n.Value.Any(char.IsControl)))
                    return RemoteCenterReply.Rejected("请只修改当前房间已登记成员的游戏昵称");
                if (nicknames.All(n => (original.GameNicknames.GetValueOrDefault(n.Key) ?? "") == n.Value.Trim()))
                    return RemoteCenterReply.Ok(ProjectWebRoomSettings(config, profile, original, canEdit: true), edit.Revision, "游戏昵称未改变");
                var sendingNicknames = false;
                try
                {
                    await AssistantRoomOwnership.SaveGameNicknamesAsync(target.Server, target.Uid, target.RoomCode, target.Password,
                        target.BypassProxy, nicknames, () => { VerifyBeforeWrite(); sendingNicknames = true; });
                    var confirmed = await ReadWebMemberRoomAsync(target, verify);
                    var roster = RequireWebRoomMembers(confirmed, target);
                    if (confirmed.RoomType == original.RoomType && roster.SequenceEqual(members, StringComparer.Ordinal)
                        && confirmed.GameNicknames is { } saved && nicknames.All(n => (saved.GetValueOrDefault(n.Key) ?? "") == n.Value.Trim()))
                        return RemoteCenterReply.Ok(ProjectWebRoomSettings(config, profile, confirmed, canEdit: true),
                            WebRoomSettingsRevision(owner, profile, target, confirmed, roster), "服务器已确认游戏昵称白名单");
                }
                catch (RoomProfileEditRejectedException) when (!sendingNicknames) { throw; }
                catch (Exception) { /* Transport or readback failures cannot prove the write was not received. */ }
                return new RemoteCenterReply { Status = "unknown", Message = "未能确认白名单写入结果，请重新读取；不会自动重发" };
            }

            PotRoomSettings? pot = null;
            ChuanSanRoomSettings? chuan = null;
            PurchaseRoomSettings? purchase = null;
            if (edit is { RoomType: ControlRoomType.Pot, PotSettings: { } potEdit, PurchaseSettings: null, ChuanSanSettings: null }
                && original.PotSettings != null) pot = potEdit.ToSettings(members);
            else if (edit is { RoomType: ControlRoomType.ChuanSan, ChuanSanSettings: { } chuanEdit, PotSettings: null, PurchaseSettings: null }
                && original.ChuanSanSettings != null && original.ChuanSanRevision != null) chuan = chuanEdit.ToSettings(members);
            else if (edit is { RoomType: ControlRoomType.Purchase, PurchaseSettings: { } purchaseEdit, PotSettings: null, ChuanSanSettings: null }
                && original.PurchaseSettings is { } beforePurchase) purchase = purchaseEdit.ToSettings(members, beforePurchase);
            else return RemoteCenterReply.Rejected("请求中的共享设置与服务器确认的房型不符");

            if (pot != null && SameWebPotSettings(original.PotSettings, pot)
                || chuan != null && SameWebChuanSanSettings(original.ChuanSanSettings, chuan)
                || purchase != null && SameWebPurchaseSettings(original.PurchaseSettings, purchase))
                return RemoteCenterReply.Ok(ProjectWebRoomSettings(config, profile, original, canEdit: true), edit.Revision,
                    "已核对服务器设置；本次没有改动");

            try
            {
                if (pot != null)
                    await AssistantRoomOwnership.SavePotSettingsAsync(target.Server, target.Uid, target.RoomCode, target.Password,
                        target.BypassProxy, pot, VerifyBeforeWrite, original.PotSettings);
                else if (chuan != null)
                    await AssistantRoomOwnership.SaveRoomTypeAsync(target.Server, target.Uid, target.RoomCode, target.Password,
                        target.BypassProxy, ControlRoomType.ChuanSan, chuan, VerifyBeforeWrite, original.ChuanSanRevision,
                        expectedRoomType: ControlRoomType.ChuanSan);
                else
                    await AssistantRoomOwnership.SaveMemberPurchaseAsync(target.Server, target.Uid, target.RoomCode, target.Password,
                        target.BypassProxy, purchase!, VerifyBeforeWrite, original.PurchaseSettings);
            }
            catch (RoomProfileEditRejectedException) { throw; }
            catch (InvalidOperationException)
            {
                return RemoteCenterReply.Rejected("服务器未允许保存：请核对任务状态、共享设置修订和协调服务器版本，再重新读取");
            }

            // No successful result without independent readback of the same room, roster, type,
            // flags and selected roles. Errors from this point mean the write may have happened.
            try
            {
                var confirmed = await ReadWebMemberRoomAsync(target, verify);
                var confirmedMembers = RequireWebRoomMembers(confirmed, target);
                if (confirmed.RoomType == original.RoomType && confirmedMembers.SequenceEqual(members, StringComparer.Ordinal)
                    && (pot == null || SameWebPotSettings(confirmed.PotSettings, pot))
                    && (chuan == null || SameWebChuanSanSettings(confirmed.ChuanSanSettings, chuan))
                    && (purchase == null || SameWebPurchaseSettings(confirmed.PurchaseSettings, purchase)))
                    return RemoteCenterReply.Ok(ProjectWebRoomSettings(config, profile, confirmed, canEdit: true),
                        WebRoomSettingsRevision(owner, profile, target, confirmed, confirmedMembers), "执行端已读回并确认共享设置");
            }
            catch (Exception) { /* The command was already sent. */ }
            return new RemoteCenterReply { Status = "unknown", Message = "共享设置已提交，未能读回确认，请重新读取；不会自动重发" };
        }
        finally { _roomProfileEditGate.Release(); }
    }

    private async Task<RemoteCenterReply> SaveWebRoomProfileAsync(AssistConfig config, RemoteCenterRequest request,
        WebRoomRequestContext owner)
    {
        var revision = request.ExpectedRevision;
        RequireWebRoomProfileRevision(config, revision);
        if (!CanEditWebRoomProfiles(config)) return RemoteCenterReply.Rejected("房间或本机设置暂不可编辑，请重新读取");
        var create = request.Operation == "room.profiles.create";
        if (create && IsStandaloneMode) return RemoteCenterReply.Rejected("请在联网模式建房");
        var edit = Decode<WebRoomDraft>(request.PayloadJson);
        var profile = string.IsNullOrEmpty(edit.ProfileId) ? null : ResolveWebRoomProfile(config, edit.ProfileId);
        if (edit.PurchaseSettings != null)
            return RemoteCenterReply.Rejected("团购共享设置须从服务器重新读取后单独保存，请刷新网页");
        if (edit.SharedSettings is { } shared)
        {
            if (create || profile is null || edit.Name != null || edit.Note != null || edit.ServerUrl != null || edit.RoomCode != null
                || edit.Password != null || edit.MemberUids != null || edit.ExpectedPlayers != 0 || edit.RoomType != null
                || edit.SettingsRevision != null || edit.PotSettings != null || edit.ChuanSanSettings != null || edit.PurchaseWaitingTask != null)
                return RemoteCenterReply.Rejected("只能单独修改所选已保存房间的共享设置");
            return await SaveWebRoomSettingsAsync(config, profile, owner, revision, shared);
        }

        if (edit.Name is null || edit.ServerUrl is null || edit.RoomCode is null || edit.MemberUids is null)
            return RemoteCenterReply.Rejected("缺少房间档案必填字段");
        if (edit.Note is { Length: > 256 } && edit.Note != profile?.Note)
            return RemoteCenterReply.Rejected("房间备注最多 256 个字符");
        if (edit.RoomType != null && (!ControlRoomType.IsValid(edit.RoomType) || IsStandaloneMode))
            return RemoteCenterReply.Rejected("联网模式才能设置有效的共享房间类型");
        if (edit.ChuanSanSettings != null && edit.RoomType != ControlRoomType.ChuanSan
            || edit.PotSettings != null && (!create || edit.RoomType != ControlRoomType.Pot))
            return RemoteCenterReply.Rejected("本次档案修改所含设置与房间类型不符");

        var members = NormalizeWebRoomUids(edit.MemberUids);
        var password = !string.IsNullOrEmpty(edit.Password) || profile is null ? edit.Password :
            profile.Id == config.ActiveRoomProfileId ? config.ControlRoomPassword : profile.Password;
        var draft = new AssistantRoomDraft(edit.Name, edit.Note ?? "", edit.ServerUrl, edit.RoomCode, password ?? "", members,
            edit.ExpectedPlayers, PurchaseWaitingTask: edit.PurchaseWaitingTask, RoomType: edit.RoomType);
        var validated = ValidateAssistantRoomDraft(config, profile, draft, create);
        Action? verifyTarget = null;
        WebRoomSettingsTarget? originalTarget = null;
        OwnedAssistantRoom? before = null;
        string[]? registered = null;
        if (!create && (edit.RoomType != null || edit.PurchaseWaitingTask != null && !IsStandaloneMode))
        {
            if (profile is null || string.IsNullOrEmpty(edit.SettingsRevision))
                return RemoteCenterReply.Rejected("请先保存档案并读取该房间的共享设置，再修改房型或等待任务");
            var (target, verify) = CaptureWebRoomSettingsTarget(config, profile, owner);
            var originalMembers = validated.Active ? config.TeamUids : profile.TeamUids;
            var originalServer = validated.Active ? config.ServerUrl : config.GetRoomServerUrl(profile);
            if (target.RoomCode != validated.Code || !RoomServerAddress.Same(originalServer, validated.Server)
                || !RoomServerAddress.Same(target.Server, UnifiedRoomServer.Apply(validated.Server))
                || target.Password != draft.Password || !originalMembers.SequenceEqual(members, StringComparer.Ordinal))
                return RemoteCenterReply.Rejected("连接信息或成员名单已编辑，请先单独保存档案，再修改共享设置");
            originalTarget = target;
            verifyTarget = verify;
            before = await ReadWebMemberRoomAsync(target, verify);
            registered = RequireWebRoomMembers(before, target);
            if (WebRoomSettingsRevision(owner, profile, target, before, registered) != edit.SettingsRevision)
                return RemoteCenterReply.Rejected("原房型、成员或共享设置已变化，请重新读取");
            RequireWebRoomProfileRevision(config, revision);
            if (edit.RoomType == before.RoomType) draft = draft with { RoomType = null };
        }
        if (edit.ChuanSanSettings != null && draft.RoomType != ControlRoomType.ChuanSan)
            return RemoteCenterReply.Rejected("已有传三房间的共享设置请单独保存");
        if (draft.RoomType == ControlRoomType.ChuanSan)
        {
            if (edit.ChuanSanSettings is null) return RemoteCenterReply.Rejected("请选择传三主号并填写分组设置");
            draft = draft with { ChuanSanSettings = edit.ChuanSanSettings.ToSettings(registered ?? [.. members]) };
        }
        if (edit.PotSettings != null) draft = draft with { PotSettings = edit.PotSettings.ToSettings(members) };
        if (before is not null) draft = draft with { ChuanSanRevision = before.ChuanSanRevision };

        if (edit.PurchaseWaitingTask is { } waiting)
        {
            if (create || profile?.IsPurchaseRoom != true || draft.RoomType != null || profile.RoomCode != validated.Code
                || !RoomServerAddress.Same(config.GetRoomServerUrl(profile), validated.Server))
                return RemoteCenterReply.Rejected("等待任务只能设置到所选团购房间");
            var isMain = before == null ? MayEditPurchaseWaitingTask(config, profile) : EffectiveWebRoomType(before) == ControlRoomType.Purchase
                && before.PurchaseSettings?.HolderUids?.Contains(config.PlayerUid, StringComparer.Ordinal) == false;
            if (!isMain) return RemoteCenterReply.Rejected("只有当前团购主号可以设置等待任务");
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            if (await ValidatePurchaseWaitingTaskAsync(waiting, budget.Token) is { } error)
                return RemoteCenterReply.Rejected("等待期间任务：" + error);
            if (originalTarget != null && verifyTarget != null)
            {
                var verified = await ReadWebMemberRoomAsync(originalTarget, verifyTarget);
                if (WebRoomSettingsRevision(owner, profile, originalTarget, verified, RequireWebRoomMembers(verified, originalTarget)) != edit.SettingsRevision)
                    return RemoteCenterReply.Rejected("等待期间任务未保存：团购角色或设置刚刚变化，请重新读取");
            }
            RequireWebRoomProfileRevision(config, revision);
        }
        bool StillAuthorized()
        {
            if (!owner.StillAuthorized()) return false;
            verifyTarget?.Invoke();
            return true;
        }
        AssistantRoomProfile saved;
        string? notice;
        try
        {
            (saved, notice) = await SaveAssistantRoomProfileAsync(config, profile, draft, create, revision, StillAuthorized,
                expectedRoomType: before?.RoomType);
        }
        catch (RoomProfileTypeSaveIncompleteException ex)
        { return new RemoteCenterReply { Status = "unknown", Message = ex.Message }; }

        const string unconfirmedType = "档案已保存，服务器房型或设置未读回确认；请重新读取，不会自动重发";
        try
        {
            if (draft.RoomType != null && (!create || notice is null && draft.RoomType != ControlRoomType.Auto))
            {
                var (target, verify) = CaptureWebRoomSettingsTarget(config, saved, owner);
                var confirmed = await ReadWebMemberRoomAsync(target, verify);
                if (confirmed.RoomType != draft.RoomType
                    || draft.ChuanSanSettings != null && !SameWebChuanSanSettings(confirmed.ChuanSanSettings, draft.ChuanSanSettings)
                    || draft.PotSettings != null && !SameWebPotSettings(confirmed.PotSettings, draft.PotSettings))
                    return new RemoteCenterReply { Status = "unknown", Message = unconfirmedType };
            }
            return RemoteCenterReply.Ok(ProjectWebRoomProfile(config, saved), RoomProfilesWebRevision(config), "房间档案已保存。" + notice);
        }
        catch (Exception) when (draft.RoomType != null)
        { return new RemoteCenterReply { Status = "unknown", Message = unconfirmedType }; }
    }

    private static bool SameWebPotSettings(PotRoomSettings? actual, PotRoomSettings expected) => actual?.HolderUids is { } holders
        && holders.ToHashSet(StringComparer.Ordinal).SetEquals(expected.HolderUids) && actual == (expected with { HolderUids = holders });

    private static bool SameWebChuanSanSettings(ChuanSanRoomSettings? actual, ChuanSanRoomSettings expected) => actual?.MainUids is { } mains
        && mains.SequenceEqual(expected.MainUids, StringComparer.Ordinal) && actual == (expected with { MainUids = mains });

    private static bool SameWebPurchaseSettings(PurchaseRoomSettings? actual, PurchaseRoomSettings expected) => actual?.HolderUids is { } holders
        && holders.ToHashSet(StringComparer.Ordinal).SetEquals(expected.HolderUids) && actual == (expected with { HolderUids = holders });
}
