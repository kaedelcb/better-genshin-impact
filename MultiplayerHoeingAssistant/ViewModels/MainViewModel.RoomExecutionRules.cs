using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    internal async Task<OwnedAssistantRoom> SaveChuanSanExecutionAsync(AssistantRoomProfile profile, ChuanSanRoomSettings settings, string revision)
    {
        using var effect = TryEnterAssistantRoomEffect();
        if (effect == null || _config is not { } config || !IsExecutorMode || !CanEditConfiguration) throw new InvalidOperationException("传三设置暂不可保存");
        var code = profile.RoomCode;
        var password = profile.Password;
        var server = UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile));
        var context = CurrentControlContext();
        void Verify()
        {
            if (!ReferenceEquals(config, _config) || context != CurrentControlContext() || !CanEditConfiguration
                || !MatchesSavedPurchaseRoom(config, profile, server, code, password)) throw new InvalidOperationException("传三房间已变化");
        }
        Verify();
        await AssistantRoomOwnership.SaveRoomTypeAsync(server, config.PlayerUid, code, password, config.BypassSystemProxy,
            ControlRoomType.ChuanSan, settings, Verify, revision);
        Verify();
        return await ReadSharedRoomExecutionAsync(profile, CancellationToken.None);
    }

    internal async Task<OwnedAssistantRoom> SaveSharedRoomExecutionAsync(AssistantRoomProfile profile, OwnedAssistantRoom original,
        PotRoomSettings? pot, PurchaseRoomSettings? purchase)
    {
        using var effect = TryEnterAssistantRoomEffect();
        if (effect == null || _config is not { } config || !CanEditConfiguration) throw new InvalidOperationException("房间暂不可保存");
        var code = profile.RoomCode;
        var server = UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile));
        var password = profile.Password;
        var context = CurrentControlContext();
        void VerifyTarget()
        {
            if (!ReferenceEquals(config, _config) || CurrentControlContext() != context || !CanEditConfiguration
                || original.RoomCode != code || !MatchesSavedPurchaseRoom(config, profile, server, code, password))
                throw new InvalidOperationException("目标房间已变化，请重新读取");
        }
        VerifyTarget();
        if (pot != null && purchase == null && original.PotSettings != null && original.RoomType == ControlRoomType.Pot)
            await AssistantRoomOwnership.SavePotSettingsAsync(server, config.PlayerUid, code, password, config.BypassSystemProxy, pot, VerifyTarget, original.PotSettings);
        else if (purchase != null && pot == null && original.PurchaseSettings != null && original.RoomType is ControlRoomType.Purchase or ControlRoomType.Auto)
            await AssistantRoomOwnership.SaveMemberPurchaseAsync(server, config.PlayerUid, code, password, config.BypassSystemProxy, purchase, VerifyTarget, original.PurchaseSettings);
        else throw new InvalidOperationException("房间类型或共享设置已变化");
        VerifyTarget();
        var read = await AssistantRoomOwnership.ReadMemberRoomAsync(server, config.PlayerUid, code, password, config.BypassSystemProxy, CancellationToken.None);
        VerifyTarget();
        if (pot != null && (read.PotSettings is not { } p || !p.HolderUids.ToHashSet().SetEquals(pot.HolderUids) || p != (pot with { HolderUids = p.HolderUids }))
            || purchase != null && (read.PurchaseSettings is not { } b || !b.HolderUids.ToHashSet().SetEquals(purchase.HolderUids) || b != (purchase with { HolderUids = b.HolderUids })))
            throw new InvalidOperationException("保存结果与提交值不符，请重新核对");
        return read;
    }

    internal async Task<OwnedAssistantRoom> ReadSharedRoomExecutionAsync(AssistantRoomProfile profile, CancellationToken ct)
    {
        using var effect = TryEnterAssistantRoomEffect();
        if (effect == null || _config is not { } config) throw new InvalidOperationException("此房间暂不可读取");
        var code = profile.RoomCode;
        var server = UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile));
        var password = profile.Password;
        var context = CurrentControlContext();
        var room = await AssistantRoomOwnership.ReadMemberRoomAsync(server, config.PlayerUid, code, password, config.BypassSystemProxy, ct);
        if (CurrentControlContext() != context || !MatchesSavedPurchaseRoom(config, profile, server, code, password))
            throw new InvalidOperationException("房间已改变，请重新读取");
        return room;
    }

    internal async Task<RoomExecutionRules?> ReadRoomRulesAsync(AssistantRoomProfile profile, CancellationToken ct)
    {
        using var effect = TryEnterAssistantRoomEffect();
        if (effect == null || _config is not { } config) throw new InvalidOperationException("此房间暂不可读取");
        var code = profile.RoomCode;
        var server = UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile));
        var password = profile.Password;
        var context = CurrentControlContext();
        var result = await AssistantRoomOwnership.ReadExecutionRulesAsync(server, config.PlayerUid, code, password, config.BypassSystemProxy, ct);
        if (CurrentControlContext() != context || !MatchesSavedPurchaseRoom(config, profile, server, code, password))
            throw new InvalidOperationException("房间已改变，请重新读取");
        return result;
    }

    internal async Task<RoomExecutionRuleReply> SaveRoomRulesAsync(AssistantRoomProfile profile, RoomExecutionRuleEdit edit)
    {
        using var effect = TryEnterAssistantRoomEffect();
        if (effect == null || _config is not { } config) return new(false, "房间暂不可保存");
        var code = profile.RoomCode;
        var server = UnifiedRoomServer.Apply(config.GetRoomServerUrl(profile));
        var password = profile.Password;
        var context = CurrentControlContext();
        void VerifyTarget()
        {
            if (CurrentControlContext() != context || !ReferenceEquals(_config, config) || !CanEditConfiguration
                || !MatchesSavedPurchaseRoom(config, profile, server, code, password))
                throw new InvalidOperationException("目标房间已变化，请重新读取");
        }
        VerifyTarget();
        return await AssistantRoomOwnership.SaveExecutionRulesAsync(server, config.PlayerUid, code, config.BypassSystemProxy, edit, VerifyTarget);
    }
}
