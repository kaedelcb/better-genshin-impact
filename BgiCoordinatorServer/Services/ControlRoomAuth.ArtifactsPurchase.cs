using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class ControlRoomAuth
{
    internal (string[] Uids, PurchaseRoomSettings? Settings, bool ExplicitlyDisabled) GetPurchaseRoom(string code)
    {
        lock (_gate)
        {
            var rooms = Load();
            return rooms.TryGetValue(code, out var registration) && !registration.Deleted
                ? (registration.AllowedUids.ToArray(), registration.PurchaseEnabled == false ? null : registration.PurchaseSettings,
                    registration.PurchaseEnabled == false)
                : ([], null, false);
        }
    }

    internal PurchaseSavedRoom? ReadPurchaseState(string code)
    {
        if (_path == null || !IsRoomCode(code)) return null;
        var file = Path.Combine(Path.GetDirectoryName(_path)!, $"{code}.purchase.json");
        if (!File.Exists(file)) return null;
        return System.Text.Json.JsonSerializer.Deserialize<PurchaseSavedRoom>(File.ReadAllText(file), JsonOptions);
    }

    internal void SavePurchaseState(string code, PurchaseSavedRoom state)
    {
        if (_path == null || !IsRoomCode(code)) return;
        SaveFile(Path.Combine(Path.GetDirectoryName(_path)!, $"{code}.purchase.json"), state);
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
            // 兼容旧登记：没有 PurchaseEnabled 字段时，已有设置即表示团购用途。
            var next = settings ?? registration.PurchaseSettings ?? (binding ? new PurchaseRoomSettings([]) : null);
            var wasEnabled = registration.PurchaseEnabled ?? (registration.PurchaseSettings != null);
            if (settings is not null || wasEnabled != binding)
                SaveRegistration(rooms, code, registration with { PurchaseSettings = next, PurchaseEnabled = binding });
            return binding ? next : null;
        }
    }
}
