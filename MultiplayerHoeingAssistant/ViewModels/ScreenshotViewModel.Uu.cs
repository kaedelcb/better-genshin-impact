using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

internal sealed record UuMember(string Uid, string Name, string Display);
internal sealed record UuRoom(string Server, string Room, string Owner, bool Observer, Models.AssistConfig Config)
{
    private UuShortcutStore? _store;
    internal UuShortcutStore Store => _store ??= new(Server, Room, Owner, Config.RoomProfiles
        .Where(p => p != null && !string.IsNullOrWhiteSpace(p.RoomCode) && RoomServerAddress.Same(Server, Config.GetRoomServerUrl(p)))
        .DistinctBy(p => p.RoomCode).ToDictionary(p => p.RoomCode, p => string.IsNullOrWhiteSpace(p.Name) ? p.RoomCode : p.Name));
}

public sealed partial class ScreenshotViewModel
{
    private CancellationTokenSource? _uuPending;
    private string _uuStatus = "";
    public string UuStatus { get => _uuStatus; internal set => SetProperty(ref _uuStatus, value); }
    public bool UuAvailable => _uuPending == null;
    public string UuActionText => UuAvailable ? "UU 快捷方式" : "取消等待";
    public string UuActionHint => UuAvailable ? "管理队友控制号、验证码和本机 UU 启动授权"
        : "停止后续操作，不会关闭已启动的 UU。已发起的连接请在 UU 中结束。";
    internal void CancelUuWait() => _uuPending?.Cancel();
    private void NotifyUuAction()
    {
        OnPropertyChanged(nameof(UuAvailable));
        OnPropertyChanged(nameof(UuActionText));
        OnPropertyChanged(nameof(UuActionHint));
    }
    public bool IsUuPeerSelected => SelectedMonitor?.Key is { } key && key != OverviewKey && key != LocalKey;
    internal Func<UuRemoteClient> LocalUu { get; set; } = UuRemoteClient.Installed;

    internal UuRoom? UuContext => !_disposed && !_mainVm.IsStandaloneMode && _mainVm.Config is { } config
        && RoomServerAddress.TryNormalize(config.ServerUrl, out var server) && !string.IsNullOrWhiteSpace(_mainVm.RoomCode)
        && !string.IsNullOrWhiteSpace(config.PlayerUid)
            ? new(server, _mainVm.RoomCode, config.PlayerUid, _mainVm.IsObserverMode, config) : null;

    private IEnumerable<MemberViewModel> UuPeers => _mainVm.Members.Where(m => m.IsActiveRoomMember && !m.IsReadOnlyView
        && !m.IsSelf && !string.IsNullOrWhiteSpace(m.PlayerUid) && m.PlayerUid != _mainVm.Config?.PlayerUid);

    internal List<UuMember> UuMembers(UuShortcutStore store)
    {
        var peers = UuPeers.ToList();
        var saved = store.Read(peers.Select(m => m.PlayerUid));
        return peers.Select(m => new UuMember(m.PlayerUid, m.PlayerName, $"{m.PlayerName} · {m.DisplayUid}"))
            .Concat(saved.Select(x => new UuMember(x.Uid, x.Name, $"{x.Name} · 已保存（不在列表）")))
            .DistinctBy(m => m.Uid).Select(m => saved.Any(s => s.Uid == m.Uid && s.Bound)
                ? m with { Display = m.Display + " · 已绑定" } : m).ToList();
    }

    internal async Task RestoreUuConsoleAsync(string uid)
    {
        if (!UuAvailable) return;
        var member = UuPeers.FirstOrDefault(m => m.PlayerUid == uid);
        if (member is not { Online: true, ClientInstanceId.Length: > 0, MachineId.Length: > 0 }
            || UuContext is not { } room
            || _mainVm.SignalR is not { IsControlRoomReady: true } client || client.CurrentRoomCode != room.Room
            || client.DesktopControlUid != room.Owner || !RoomServerAddress.Same(client.CurrentServerUrl, room.Server))
        {
            UuStatus = "无法切回：请核对目标助手是否在当前房间在线。";
            return;
        }
        using var pending = _uuPending = new CancellationTokenSource();
        NotifyUuAction();
        var prefix = $"UU · {member.PlayerName}：";
        var instance = member.ClientInstanceId;
        var machine = member.MachineId;
        try
        {
            UuStatus = prefix + "正在切回主用户，等待目标电脑核对会话…";
            var result = await client.RequestUuConsoleAsync(uid, instance, machine, pending.Token);
            pending.Token.ThrowIfCancellationRequested();
            if (!IsCurrent(room) || !ReferenceEquals(_mainVm.SignalR, client)
                || !UuPeers.Any(m => m.PlayerUid == uid && m.ClientInstanceId == instance && m.MachineId == machine))
                result = "target_changed";
            UuStatus = prefix + (result switch
            {
                "already_console" => "UU 已在主用户会话，无需切换。",
                "restored" => "已核实 UU 回到主用户会话，可以重新连接。",
                "not_allowed" => "对方拒绝了切回请求。",
                "no_console" => "对方没有已登录的物理控制台用户。",
                "access_denied" => "目标助手没有管理本机 UU 服务的权限。",
                "service_error" => "UU 服务未正常启动，请在目标电脑检查 UU 服务。",
                "wrong_session" => "UU 仍在其他会话，未切回主用户。",
                "busy" => "目标电脑正在处理 UU 操作，请稍后重试。",
                "target_changed" or "target_offline" or "offline" => "目标电脑已变化或离线，请重新选择。",
                "invalid_args" or "unsupported_operation" => "请更新协调服务器和目标助手后重试。",
                _ => "未能确认切换结果，请检查对方的 UU 和助手版本。"
            });
        }
        catch (OperationCanceledException) { UuStatus = prefix + "已停止等待，目标端操作可能已开始。"; }
        catch (Exception) { UuStatus = prefix + "未收到目标电脑的确认。"; }
        finally { _uuPending = null; NotifyUuAction(); }
    }

    internal async Task ConnectUuAsync(UuRoom room, UuShortcut shortcut)
    {
        if (!UuAvailable || !shortcut.Bound || !IsCurrent(room)) return;
        using var pending = _uuPending = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        NotifyUuAction();
        var ct = pending.Token;
        var prefix = $"UU · {shortcut.Name}：";
        var note = "";
        try
        {
            UuStatus = prefix + "正在准备本机 UU…";
            var local = LocalUu();
            await local.EnsureReadyAsync(true, () => IsCurrent(room), ct);
            var member = UuPeers.FirstOrDefault(m => m.PlayerUid == shortcut.Uid);
            var state = "offline";
            if (member is { Online: true, ClientInstanceId.Length: > 0, MachineId.Length: > 0 }
                && _mainVm.SignalR is { IsControlRoomReady: true } client && client.CurrentRoomCode == room.Room
                && client.DesktopControlUid == room.Owner && RoomServerAddress.Same(client.CurrentServerUrl, room.Server))
            {
                UuStatus = prefix + "正在等待对方助手检查并启动 UU…";
                state = await client.RequestUuLaunchAsync(member.PlayerUid, member.ClientInstanceId, member.MachineId, ct);
            }
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(room) || room.Store.Find(shortcut.Uid) != shortcut || state == "target_changed")
            {
                UuStatus = prefix + "目标或设置已变化，请重新选择。";
                return;
            }
            // 对方未授权的是“代开程序”，并非原有的 UU 协助。对方自己开着 UU 时仍能使用本机快捷方式。
            note = state switch
            {
                "ready" => "",
                "not_allowed" or "denied" => "对方未授权代开 UU，仅尝试直连。",
                "offline" or "target_offline" => "对方助手不在线或信息不全，仅尝试直连。",
                "invalid_args" or "unsupported_operation" => "服务器未支持代开，仅尝试直连。",
                _ => "未确认对方 UU 就绪，仅尝试直连。"
            };
            UuStatus = prefix + note + "正在发起协助…";
            UuStatus = prefix + note + await local.ConnectAsync(shortcut, ct);
        }
        catch (OperationCanceledException) { UuStatus = prefix + "已停止等待，请在 UU 中核对连接。"; }
        catch (InvalidOperationException ex) { UuStatus = prefix + note + ex.Message; }
        catch (Exception) { UuStatus = prefix + note + "无法确认连接，请检查 UU 安装、登录和网络状态。"; }
        finally
        {
            _uuPending = null;
            NotifyUuAction();
        }
    }

    internal bool IsCurrent(UuRoom room) => UuContext is { } now && now.Room == room.Room && now.Server == room.Server
        && now.Owner == room.Owner && now.Observer == room.Observer;
}
