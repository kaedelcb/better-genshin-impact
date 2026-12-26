namespace Mistletoe.Shared;

// 设备协议只引用本机动作 ID；程序、参数、脚本和 Windows 凭据不通过服务器。
public sealed record HostLaunchActionInfo(string Id, string Name, string? CloseKind = null, string? Uid = null);
public sealed record HostLaunchPairRequest(string Code, string Name);
public sealed record HostLaunchPairReply(string DeviceId, string Token, string? RoomCode = null);
public sealed record HostLaunchPolicy(string Group, int IntervalSeconds, bool Bypass = false);
public sealed record HostLaunchJob(string RequestId, string ActionId, HostLaunchPolicy? Pacing = null,
    string Operation = "start", string? Uid = null, string? RoomCode = null, string? LeaseId = null,
    string? ReplacesConnectedLease = null);
// Deferred 表示领取后因暂停而没有执行，不占用一次启动尝试。
public sealed record HostLaunchReceipt(string RequestId, bool Started, bool Retryable = false, bool Deferred = false,
    string? Result = null);
public sealed record HostLaunchPoll(IReadOnlyList<HostLaunchActionInfo> Actions, HostLaunchReceipt? Receipt, bool CanStart,
    IReadOnlyList<string>? CoolingGroups = null, bool SupportsManagement = false,
    bool? ShareLogs = null, IReadOnlyList<HostLogFile>? LogFiles = null);
public sealed record HostLaunchNext(HostLaunchJob? Job, string? RoomCode = null, HostLogRequest? LogRequest = null);

// 取件独立于启动作业。旧启动器不会声明共享能力，也不会把日志请求误当作启动任务。
public sealed record HostLogFile(string Day, long Size);
public sealed record HostLogDevice(string Id, string Name, bool Online, bool? Shared, HostLogFile[] Files, bool Backup);
public sealed record HostLogList(string Day, HostLogDevice[] Devices);
public sealed record HostLogRequest(string Id, string Day, bool Backup);
public sealed record HostLogBlock(string Id, int Offset, string Data, bool Last, bool Failed = false);
public static class HostLogLimits
{
    public const int Block = 96 * 1024;
    public const int Raw = 16 * 1024 * 1024;
    public const int Compressed = 4 * 1024 * 1024;
    public const int Days = 7;
    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8));
    public static bool ValidDay(string day, DateOnly today) => DateOnly.TryParseExact(day, "yyyy-MM-dd",
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)
        && date <= today && date > today.AddDays(-Days);
}

public sealed record HolderLaunchBinding(string Uid, string DeviceId, string ActionId);
// Days 自周一至周日从低到高，空成员列表代表本房所有非托管正式成员。Count=0 表示全员。
public sealed record HolderRule(string When, string Operation, IReadOnlyList<string>? Members = null,
    int Count = 1, string? Time = null, int Days = 127, int Minutes = 0, string? TaskType = null,
    string? TaskName = null, IReadOnlyList<string>? Targets = null);
public sealed record HolderLaunchSettings(bool Automatic, IReadOnlyList<HolderLaunchBinding> Bindings,
    IReadOnlyList<string>? HolderUids = null, bool AutoReady = true, int IntervalSeconds = 60,
    string StopMode = "offline", bool WaitForIdle = true, IReadOnlyList<HolderRule>? Rules = null,
    IReadOnlyList<int>? DisabledRules = null, bool? AutoStop = null)
{
    public IReadOnlyList<HolderRule>? EffectiveRules() => Rules?.Where((r, index) =>
        DisabledRules?.Contains(index) != true && (r.Operation != "stop" || AutoStop != false)).ToArray();
}
public sealed record HolderLaunchDevice(string Id, string Name, bool Online, IReadOnlyList<HostLaunchActionInfo> Actions,
    bool Paused = false, bool SupportsManagement = false);
public sealed record HolderLaunchRow(string Uid, string Status, DateTimeOffset? EarliestStart = null,
    string? RequestId = null, string? Detail = null, bool Ready = false);
// Id 是本次用户意图，和设备一次派发的 RequestId 分开。LeaseId 只关联本次启动过的本机环境。
public sealed record HolderInstruction(string Id, string Operation, string Uid, string RoomCode, string Mode,
    bool Automatic, bool WaitForIdle, bool AutoReady, string? LeaseId = null, HolderLaunchBinding? Binding = null);
public sealed record HolderLaunchRoomRequest(string RoomCode, string Operation = "read", HolderLaunchSettings? Settings = null,
    string? Uid = null, IReadOnlyList<string>? Uids = null, string? RequestId = null, string? Result = null, bool Managed = false,
    HolderTaskEvent? TaskEvent = null);
public sealed record HolderTaskEvent(string Type, string Name, string RunId, string Phase);
public sealed record HolderLaunchRoomReply(HolderLaunchSettings? Settings = null, IReadOnlyList<HolderLaunchDevice>? Devices = null,
    IReadOnlyList<HolderLaunchRow>? Rows = null, string? PairCode = null, string? Message = null, bool Accepted = true,
    bool IsHoeing = false, HolderInstruction? Instruction = null, bool SupportsManagement = false,
    IReadOnlyList<HolderRule>? TaskRules = null, bool IsPot = false, bool IsChuanSan = false);
