namespace Mistletoe.Shared;

// 设备协议只引用本机动作 ID；程序、参数、脚本和 Windows 凭据不通过服务器。
public sealed record HostLaunchActionInfo(string Id, string Name);
public sealed record HostLaunchPairRequest(string Code, string Name);
public sealed record HostLaunchPairReply(string DeviceId, string Token);
public sealed record HostLaunchPolicy(string Group, int IntervalSeconds, bool Bypass = false);
public sealed record HostLaunchJob(string RequestId, string ActionId, HostLaunchPolicy? Pacing = null);
// Deferred 表示领取后因暂停而没有执行，不占用一次启动尝试。
public sealed record HostLaunchReceipt(string RequestId, bool Started, bool Retryable = false, bool Deferred = false);
public sealed record HostLaunchPoll(IReadOnlyList<HostLaunchActionInfo> Actions, HostLaunchReceipt? Receipt, bool CanStart,
    IReadOnlyList<string>? CoolingGroups = null);
public sealed record HostLaunchNext(HostLaunchJob? Job);

public sealed record HolderLaunchBinding(string Uid, string DeviceId, string ActionId);
public sealed record HolderLaunchSettings(bool Automatic, IReadOnlyList<HolderLaunchBinding> Bindings);
public sealed record HolderLaunchDevice(string Id, string Name, bool Online, IReadOnlyList<HostLaunchActionInfo> Actions,
    bool Paused = false);
public sealed record HolderLaunchRow(string Uid, string Status, DateTimeOffset? EarliestStart = null);
public sealed record HolderLaunchRoomRequest(string RoomCode, string Operation = "read", HolderLaunchSettings? Settings = null, string? Uid = null);
public sealed record HolderLaunchRoomReply(HolderLaunchSettings? Settings = null, IReadOnlyList<HolderLaunchDevice>? Devices = null,
    IReadOnlyList<HolderLaunchRow>? Rows = null, string? PairCode = null, string? Message = null, bool Accepted = true);
