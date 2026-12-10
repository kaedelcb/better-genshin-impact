using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

public sealed partial class ControlRoomAuth
{
    internal (string[] Uids, PurchaseRoomSettings? Settings) GetPurchaseRoom(string code)
    {
        lock (_gate)
        {
            var rooms = Load();
            return rooms.TryGetValue(code, out var registration) && !registration.Deleted
                ? (registration.AllowedUids.ToArray(), registration.PurchaseSettings)
                : ([], null);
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

    internal void SavePurchaseHistory(PurchaseHistoryEntry entry)
    {
        if (_path == null || !IsRoomCode(entry.RoomCode) || !Guid.TryParseExact(entry.View.BatchId, "N", out _)) return;
        var file = Path.Combine(PurchaseHistoryRoot,
            $"{RoomLogArchive.GetDate(entry.EndedAtUtc):yyyy-MM-dd}-{entry.RoomCode}-{entry.View.BatchId}.json");
        if (!File.Exists(file)) SaveFile(file, entry);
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
            var next = binding ? settings ?? registration.PurchaseSettings ?? new PurchaseRoomSettings([]) : null;
            if (settings is null && next == registration.PurchaseSettings) return next;
            SaveRegistration(rooms, code, registration with { PurchaseSettings = next });
            return next;
        }
    }
}
