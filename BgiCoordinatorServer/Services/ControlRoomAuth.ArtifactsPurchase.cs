using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class ControlRoomAuth
{
    private static bool AutoPurchaseEnabled(Registration registration) => registration.PurchaseEnabled
        ?? (registration.RoomType == null && registration.PurchaseSettings != null);

    internal (string[] Uids, PurchaseRoomSettings? Settings, bool ExplicitlyDisabled, string RoomType) GetPurchaseRoom(string code)
    {
        lock (_gate)
        {
            if (!Load().TryGetValue(code, out var registration) || registration.Deleted)
                return ([], null, false, ControlRoomType.Auto);
            var type = registration.RoomType ?? ControlRoomType.Auto;
            var enabled = type == ControlRoomType.Purchase || type == ControlRoomType.Auto && AutoPurchaseEnabled(registration);
            return (registration.AllowedUids.ToArray(), enabled ? registration.PurchaseSettings ?? new PurchaseRoomSettings([]) : null,
                type is ControlRoomType.Hoeing or ControlRoomType.Pot || type == ControlRoomType.Auto && registration.PurchaseEnabled == false, type);
        }
    }

    internal ControlRoomManagementResult SetRoomType(string code, string? roomType, Func<bool> isRunning, string? memberUid = null)
    {
        if (!ControlRoomType.IsValid(roomType)) return new(false, "房间类型无效");
        lock (_gate)
        {
            var rooms = Load();
            if (!rooms.TryGetValue(code, out var room) || room.Deleted
                || memberUid != null && !IsRegisteredMember(room, memberUid))
                return new(false, "未确认房间登记或成员身份");
            if ((room.RoomType ?? ControlRoomType.Auto) == roomType) return new(true);
            if (isRunning()) return new(false, "房间仍有上线意图或未结束的任务，请先结束本轮再修改类型");
            // 改回自动时重新识别，不将手动选择或上次识别当作新的证据；保留角色及等待时间。
            SaveRegistration(rooms, code, room with { RoomType = roomType, PurchaseEnabled = null });
            return new(true);
        }
    }

    private string? PurchaseStatePath(string code)
    {
        if (_path == null || !IsRoomCode(code)) return null;
        lock (_gate)
        {
            // A rebuilt room keeps the old reports, but never resumes the deleted room's last batch.
            var suffix = Load().GetValueOrDefault(code) is { Rebuilt: true } room ? "." + room.Salt : "";
            return Path.Combine(Path.GetDirectoryName(_path)!, $"{code}{suffix}.purchase.json");
        }
    }

    internal PurchaseSavedRoom? ReadPurchaseState(string code)
    {
        var file = PurchaseStatePath(code);
        if (!File.Exists(file)) return null;
        return System.Text.Json.JsonSerializer.Deserialize<PurchaseSavedRoom>(File.ReadAllText(file!), JsonOptions);
    }

    internal void SavePurchaseState(string code, PurchaseSavedRoom state)
    {
        if (PurchaseStatePath(code) is { } file) SaveFile(file, state);
    }

    private string PurchaseHistoryRoot => Path.Combine(Path.GetDirectoryName(_path!)!, "purchase-history");

    internal void SavePurchaseHistory(PurchaseHistoryEntry entry,
        IReadOnlyList<ArtifactsGroupPurchaseMainSnapshot>? previousMains = null)
    {
        if (_path == null || !IsRoomCode(entry.RoomCode) || !Guid.TryParseExact(entry.View.BatchId, "N", out _)) return;
        var file = Path.Combine(PurchaseHistoryRoot,
            $"{RoomLogArchive.GetDate(entry.EndedAtUtc):yyyy-MM-dd}-{entry.RoomCode}-{entry.View.BatchId}.json");
        if (!File.Exists(file))
            SaveFile(file, new { entry.RoomCode, entry.View, entry.EndedAtUtc, PreviousMains = previousMains ?? [] });
    }

    internal IReadOnlyList<PurchaseHistoryEntry> ReadPurchaseHistory(DateOnly date)
    {
        if (_path == null || !Directory.Exists(PurchaseHistoryRoot)) return [];
        var entries = new List<PurchaseHistoryEntry>();
        foreach (var path in Directory.EnumerateFiles(PurchaseHistoryRoot, $"{date:yyyy-MM-dd}-*.json"))
        {
            var entry = System.Text.Json.JsonSerializer.Deserialize<PurchaseHistoryEntry>(File.ReadAllText(path), JsonOptions);
            if (entry != null) entries.Add(entry);
        }
        return entries.OrderByDescending(e => e.EndedAtUtc).ToArray();
    }

    internal IReadOnlyList<DateOnly> ReadPurchaseHistoryDates()
    {
        if (_path == null || !Directory.Exists(PurchaseHistoryRoot)) return [];
        var dates = new HashSet<DateOnly>();
        foreach (var file in Directory.EnumerateFiles(PurchaseHistoryRoot, "*.json"))
        {
            var name = Path.GetFileName(file);
            if (name.Length > 10 && DateOnly.TryParseExact(name[..10], "yyyy-MM-dd", out var date)) dates.Add(date);
        }
        return dates.OrderDescending().ToArray();
    }

    internal PurchaseRoomSettings? UpdatePurchaseRoom(string code, bool binding, PurchaseRoomSettings? settings)
    {
        lock (_gate)
        {
            var rooms = Load();
            if (!rooms.TryGetValue(code, out var registration) || registration.Deleted) return null;
            if (registration.RoomType is ControlRoomType.Hoeing or ControlRoomType.Pot) return null;
            // 旧助手没有此字段，编辑等待时间时不应清掉房间已保存的调试模式。
            if (settings is { ShortRouteMode: null } && registration.PurchaseSettings?.ShortRouteMode is bool mode)
                settings = settings with { ShortRouteMode = mode };
            if (registration.RoomType == ControlRoomType.Purchase)
            {
                if (settings != null) SaveRegistration(rooms, code, registration with { PurchaseSettings = settings });
                return settings ?? registration.PurchaseSettings ?? new PurchaseRoomSettings([]);
            }
            // 自动模式保持原识别及设置记忆；只有旧登记在缺少标记时按旧设置推断。
            var next = settings ?? registration.PurchaseSettings ?? (binding ? new PurchaseRoomSettings([]) : null);
            if (settings is not null || AutoPurchaseEnabled(registration) != binding)
                SaveRegistration(rooms, code, registration with { PurchaseSettings = next, PurchaseEnabled = binding });
            return binding ? next : null;
        }
    }
}
