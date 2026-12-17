using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Mistletoe.Shared;

namespace BgiCoordinatorServer.Services;

/// <summary>独立于控制房密码的管理员监控入口。</summary>
public sealed class AdminMonitorAccess
{
    public const string RevisionClaim = "admin-monitor-revision";
    private readonly byte[]? _passwordDigest;

    public AdminMonitorAccess(string? password)
    {
        if (!string.IsNullOrWhiteSpace(password) && password.Length >= 16)
            _passwordDigest = SHA256.HashData(Encoding.UTF8.GetBytes(password));
    }

    public bool Enabled => _passwordDigest is not null;

    /// <summary>服务重启时使旧管理员会话失效。</summary>
    public string Revision { get; } = Guid.NewGuid().ToString("N");

    public bool Verify(string? password)
    {
        if (_passwordDigest is null || string.IsNullOrEmpty(password) || password.Length > 1024)
            return false;
        var suppliedDigest = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        return CryptographicOperations.FixedTimeEquals(_passwordDigest, suppliedDigest);
    }
}

public static partial class AdminMonitorRoutes
{
    private sealed record LoginRequest(string? Password);
    private sealed record RoomNoteRequest(string? Note);
    internal sealed record AdminPurchaseHistoryBatch(PurchaseRoomView View, DateTime? EndedAtUtc,
        IReadOnlyList<PurchasePastAttempt>? PreviousMains = null)
    {
        public RoomMonitorPurchaseSummary? Summary => RoomMonitorPurchaseSummary.Create(View, PreviousMains);
    }

    private static bool IsNotesStorageError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException;

    public static void MapAdminMonitor(this WebApplication app, int playerTimeoutSeconds)
    {
        var access = app.Services.GetRequiredService<AdminMonitorAccess>();
        var pageDirectory = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");

        app.MapGet("/admin", () => Results.Redirect("/admin/hoeing"));

        app.MapGet("/admin/login", (HttpContext context) =>
        {
            NoStore(context);
            if (!access.Enabled) return Results.Problem("管理员监控密码未配置或不足 16 位", statusCode: 503);
            return Results.File(Path.Combine(pageDirectory, "admin-login.html"), "text/html; charset=utf-8");
        }).AllowAnonymous();

        app.MapPost("/api/admin/login", async (LoginRequest request, HttpContext context) =>
        {
            NoStore(context);
            if (!access.Enabled) return Results.StatusCode(503);
            if (!access.Verify(request.Password)) return Results.Unauthorized();

            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "local-admin"),
                 new Claim(AdminMonitorAccess.RevisionClaim, access.Revision),
                 new Claim(RoutePackageAccess.SessionClaim, Guid.NewGuid().ToString("N"))],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(identity),
                new AuthenticationProperties
                {
                    IsPersistent = false,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8)
                });
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting("admin-login");

        app.MapPost("/api/admin/logout", async (HttpContext context) =>
        {
            NoStore(context);
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        }).RequireAuthorization();

        app.MapGet("/admin/hoeing", (HttpContext context) =>
        {
            NoStore(context);
            return Results.File(Path.Combine(pageDirectory, "admin-monitor.html"), "text/html; charset=utf-8");
        }).RequireAuthorization();

        app.MapGet("/api/admin/rooms", (HttpContext context, RoomManager manager, RoomHoeingHistory history,
            AdminControlRoomNotes store, RoomOperations rooms, ControlRoomAuth auth) =>
        {
            NoStore(context);
            IReadOnlyDictionary<string, string>? notes = null;
            try { notes = store.Read(); }
            catch (Exception exception) when (IsNotesStorageError(exception))
            { app.Logger.LogWarning(exception, "无法读取助手房间备注"); }

            var now = DateTime.UtcNow;
            var timeout = TimeSpan.FromSeconds(playerTimeoutSeconds);
            RoomMonitorSnapshot snapshot;
            try
            {
                var readiness = new Dictionary<(string Code, string Uid), string>();
                var views = rooms.GetPurchaseRoomViews(readiness);
                snapshot = RoomMonitorSnapshot.Create(manager, now, timeout, history, notes, auth, views, readiness, rooms.GetPotRoomViews());
            }
            catch (Exception exception) when (IsNotesStorageError(exception))
            {
                // 团购台账/登记不可读时仍保留原监控入口，不把未知用途视为已确认的锄地用途。
                app.Logger.LogWarning(exception, "无法读取团购房间展示数据");
                snapshot = RoomMonitorSnapshot.Create(manager, now, timeout, history, notes);
                snapshot = snapshot with { PurchaseDataUnavailable = true,
                    ControlRooms = snapshot.ControlRooms.Select(room => room with { Purpose = "unknown" }).ToList() };
            }
            return Results.Json(snapshot with { ControlRoomNotesUnavailable = notes is null });
        }).RequireAuthorization();

        app.MapPut("/api/admin/control-rooms/{code}/note", (string code, RoomNoteRequest request, HttpContext context,
            RoomManager manager, RoomHoeingHistory history, AdminControlRoomNotes store, RoomOperations rooms) =>
        {
            NoStore(context);
            if (!AdminControlRoomNotes.IsRoomCode(code))
                return Results.Problem("助手房间号无效。", statusCode: 400);
            var note = request.Note?.Trim();
            if (!AdminControlRoomNotes.IsValidNote(note))
                return Results.Problem("请输入最多 120 字的单行备注。", statusCode: 400);
            var knownRoom = manager.GetControlRoomPlayers("CTRL_" + code).Count > 0 ||
                history.GetTodayRoomCodes(DateTime.UtcNow).Contains(code, StringComparer.Ordinal);
            try
            {
                knownRoom = knownRoom || rooms.IsPotRoom("CTRL_" + code) || rooms.IsPurchaseRoom("CTRL_" + code) || rooms.GetPurchaseRoomViews().ContainsKey(code);
                return store.TrySet(code, note!, knownRoom)
                    ? Results.Json(new { note })
                    : Results.Problem("找不到此助手房间，请刷新房间列表。", statusCode: 404);
            }
            catch (Exception exception) when (IsNotesStorageError(exception))
            {
                app.Logger.LogWarning(exception, "无法保存助手房间备注");
                return Results.Problem("服务器无法保存备注，请稍后重试。", statusCode: 503);
            }
        }).RequireAuthorization().WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4096));

        app.MapGet("/api/admin/hoeing/summary", (string? start, string? end, HttpContext context,
            RoomHoeingHistory history, RoomLogArchive archive, AdminControlRoomNotes store) =>
        {
            NoStore(context);
            var now = DateTime.UtcNow;
            var first = RoomLogArchive.GetDate(now);
            var last = first;
            if ((start is not null && !DateOnly.TryParseExact(start, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out first))
                || (end is not null && !DateOnly.TryParseExact(end, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out last)))
                return Results.Problem("请选择有效的北京时间日期。", statusCode: 400);
            if (end is null) last = first;
            if (!RoomHoeingSummary.IsValidRange(first, last, now))
                return Results.Problem("请选择不超过 366 天的有效日期范围，结束日期不能晚于今天。", statusCode: 400);
            var (rooms, historyWarnings) = history.ReadSummarySource(now);
            var warnings = historyWarnings.ToList();
            IReadOnlyDictionary<string, string>? notes = null;
            try { notes = store.Read(); }
            catch (Exception exception) when (IsNotesStorageError(exception))
            { warnings.Add("助手房间备注暂不可读取，统计仍按房间号展示。"); }
            RoomLogHistorySnapshot? links = null;
            try { links = archive.ReadSummaryLogHistory(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { warnings.Add("历史世界房间关联暂不可读取，批次时长仍按锄地记录统计。"); }
            return Results.Json(RoomHoeingSummary.Create(first, last, now, rooms, notes, links, warnings));
        }).RequireAuthorization();

        app.MapGet("/api/admin/logs/cards", (string? date, HttpContext context,
            RoomLogArchive archive, RoomHoeingHistory history, ControlRoomAuth auth, RoomOperations rooms) =>
        {
            NoStore(context);
            var now = DateTime.UtcNow;
            var today = RoomLogArchive.GetDate(now);
            var day = today;
            if (date is not null && !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out day))
                return Results.Problem("请选择有效日期（北京时间）。", statusCode: 400);
            try
            {
                var cards = archive.GetCards(day, now, history);
                var warnings = cards.Warnings.ToList();
                var dates = cards.Dates.ToHashSet(StringComparer.Ordinal);
                var purchases = new List<(string Code, AdminPurchaseHistoryBatch Batch)>();
                try
                {
                    purchases.AddRange(auth.ReadPurchaseHistory(day).Select(entry =>
                        (entry.RoomCode, new AdminPurchaseHistoryBatch(entry.View, entry.EndedAtUtc, entry.PreviousMains))));
                    if (day == today)
                    {
                        foreach (var (code, view) in rooms.GetPurchaseRoomViews())
                        {
                            if (string.IsNullOrEmpty(view.BatchId) || view.Ended && (view.BatchEndedAtUtc is not DateTime end || RoomLogArchive.GetDate(end) != day)) continue;
                            if (!purchases.Any(entry => entry.Code == code && entry.Batch.View.BatchId == view.BatchId))
                                purchases.Add((code, new AdminPurchaseHistoryBatch(view, view.Ended ? view.BatchEndedAtUtc : null)));
                        }
                    }
                    foreach (var purchaseDate in auth.ReadPurchaseHistoryDates()) dates.Add(purchaseDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                }
                catch (Exception exception) when (IsNotesStorageError(exception))
                {
                    app.Logger.LogWarning(exception, "无法读取团购历史展示数据");
                    warnings.Add("团购历史暂不可读取，锄地与房间日志仍可查询。");
                }
                var purchaseRooms = purchases.GroupBy(entry => entry.Code, StringComparer.Ordinal)
                    .OrderBy(group => group.Key, StringComparer.Ordinal)
                    .Select(group => new { Code = group.Key, Batches = group.Select(entry => entry.Batch)
                        .OrderByDescending(batch => batch.EndedAtUtc ?? DateTime.MaxValue).ToArray() }).ToArray();
                var purchaseCodes = purchaseRooms.Select(room => room.Code).ToHashSet(StringComparer.Ordinal);
                // 团购按结清日保存，今日另显示当前未结清批次；不伪造世界日志或锄地批次。
                return Results.Json(new { cards.Date, Dates = dates.OrderDescending(StringComparer.Ordinal).ToArray(), cards.Rooms, PurchaseRooms = purchaseRooms,
                    UnlinkedRooms = cards.UnlinkedRooms.Where(code => !purchaseCodes.Contains(code)).ToArray(), Warnings = warnings });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { return Results.Problem("房间历史索引读取失败，可输入房间号直接下载。", statusCode: 503); }
        }).RequireAuthorization();

        app.MapGet("/api/admin/rooms/{code}/logs", (string code, HttpContext context, RoomLogStore logs) =>
        {
            NoStore(context);
            var normalizedCode = RoomLogStore.NormalizeCode(code);
            if (normalizedCode is null) return Results.BadRequest();
            return Results.Json(new { code = normalizedCode, entries = logs.Read(normalizedCode) });
        }).RequireAuthorization();

        app.MapGet("/api/admin/logs/rooms", (HttpContext context, RoomLogArchive archive) =>
        {
            NoStore(context);
            try
            {
                var rooms = archive.GetAvailableRooms(RoomLogArchive.GetDate(DateTime.UtcNow), includeLegacy: false);
                return Results.Json(new { rooms = rooms.Select(room => new
                {
                    room.Code,
                    room.Kind,
                    Dates = room.Dates.Select(date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    room.Warnings
                }) });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Results.Problem("日志存储不可用，无法读取历史房间。请检查服务器日志目录。", statusCode: 503);
            }
        }).RequireAuthorization();

        app.MapGet("/api/admin/rooms/{code}/logs/dates", (string code, HttpContext context, RoomLogArchive archive) =>
        {
            NoStore(context);
            var normalizedCode = RoomLogStore.NormalizeCode(code);
            if (normalizedCode is null) return Results.Problem("房间码无效。", statusCode: 400);
            try
            {
                var dates = archive.GetAvailableDates(normalizedCode, RoomLogArchive.GetDate(DateTime.UtcNow), includeLegacy: false);
                return Results.Json(new { dates = dates.Select(date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Results.Problem("日志存储不可用，无法读取可选日期。请检查服务器日志目录。", statusCode: 503);
            }
        }).RequireAuthorization();

        app.MapGet("/api/admin/rooms/{code}/logs/download", async (string code, string? start, string? end,
            string? batch, string? session, bool? direct, HttpContext context, RoomLogArchive archive) =>
        {
            NoStore(context);
            var normalizedCode = RoomLogStore.NormalizeCode(code);
            if (normalizedCode is null) return Results.Problem("房间码无效。", statusCode: 400);
            if (!RoomLogRange.TryParse(start, end, out var range, out var error))
                return Results.Problem(error, statusCode: 400);
            try
            {
                if (batch?.Length > 128 || session?.Length > 256
                    || batch is not null && session is not null
                    || direct == true && (batch is not null || session is not null)
                    || batch is not null && string.IsNullOrWhiteSpace(batch)
                    || session is not null && string.IsNullOrWhiteSpace(session))
                    return Results.Problem("日志范围标识无效，请重新从卡片选择。", statusCode: 400);
                var selection = batch is not null || session is not null || direct == true
                    ? new RoomLogSelection(batch, session, direct == true) : null;
                var download = await archive.OpenRangeAsync(normalizedCode, range!, context.RequestAborted, selection);
                if (download is null)
                    return Results.Problem("所选时间段暂无已保存的房间日志；旧版未保存的日志无法补回。", statusCode: 404);
                var metadata = download.Metadata;
                context.Response.Headers["X-Room-Log-Count"] = metadata.Count.ToString(CultureInfo.InvariantCulture);
                context.Response.Headers["X-Room-Log-Sources"] = string.Join(",", metadata.Sources.Take(20));
                context.Response.Headers["X-Room-Log-Source-Count"] = metadata.Sources.Length.ToString(CultureInfo.InvariantCulture);
                context.Response.Headers["X-Room-Log-First-Utc"] = metadata.FirstTimestampUtc?.ToString("O", CultureInfo.InvariantCulture);
                context.Response.Headers["X-Room-Log-Last-Utc"] = metadata.LastTimestampUtc?.ToString("O", CultureInfo.InvariantCulture);
                // 完整说明保留在TXT中，响应头只放有界摘要，避免多年历史触发代理响应头上限。
                var warningSummary = metadata.Warnings.Take(1)
                    .Select(warning => warning.Length <= 120 ? warning : warning[..120] + "…").ToList();
                if (metadata.Warnings.Length > 1)
                    warningSummary.Add($"另有 {metadata.Warnings.Length - 1} 项保存说明，详见 TXT 文件开头。");
                context.Response.Headers["X-Room-Log-Warnings"] = Uri.EscapeDataString(
                    System.Text.Json.JsonSerializer.Serialize(warningSummary));
                return Results.Stream(async output =>
                {
                    await using (download)
                        await download.CopyToAsync(output, context.RequestAborted);
                }, "text/plain; charset=utf-8", download.FileName);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Results.Problem("所选日期的日志存储不可用或曾保存失败，无法完整下载。请检查服务器日志目录。", statusCode: 503);
            }
        }).RequireAuthorization();

        app.MapGet("/api/admin/rooms/{code}/logs/today", (string code, HttpContext context, RoomLogArchive archive) =>
        {
            NoStore(context);
            var normalizedCode = RoomLogStore.NormalizeCode(code);
            if (normalizedCode is null) return Results.BadRequest();
            try
            {
                var download = archive.OpenDay(normalizedCode, RoomLogArchive.GetDate(DateTime.UtcNow));
                if (download is null)
                    return Results.Problem("今天暂无已保存的房间日志；旧版未保存的日志无法补回。", statusCode: 404);
                return Results.Stream(async output =>
                {
                    await using (download)
                        await download.CopyToAsync(output, context.RequestAborted);
                }, "text/plain; charset=utf-8", download.FileName);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Results.Problem("日志存储不可用或今天曾保存失败，无法完整下载。请检查服务器日志目录。", statusCode: 503);
            }
        }).RequireAuthorization();
    }

    private static void NoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.XFrameOptions = "DENY";
        context.Response.Headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self'; form-action 'self'; base-uri 'none'";
    }
}
