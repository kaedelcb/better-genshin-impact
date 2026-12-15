namespace BgiCoordinatorServer.Services;

public static partial class AdminMonitorRoutes
{
    private sealed record OwnerBindingRequest(string? CreatorUid, string? PublicKey);
    private sealed record LogBackupRequest(bool Enabled);
    private sealed record RoomTypeRequest(string? RoomType);

    public static void MapAdminRoomManagement(this WebApplication app)
    {
        var pageDirectory = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");
        app.MapGet("/admin/room-management", (HttpContext context) =>
        {
            NoStore(context);
            return Results.File(Path.Combine(pageDirectory, "admin-room-management.html"), "text/html; charset=utf-8");
        }).RequireAuthorization();

        var api = app.MapGroup("/api/admin/room-management").RequireAuthorization();
        api.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            NoStore(context);
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                var csrf = context.RequestServices.GetRequiredService<RoutePackageAccess>();
                if (!context.Request.Headers.TryGetValue("X-CSRF-Token", out var header) || header.Count != 1
                    || !csrf.VerifyCsrf(context.User, header[0]))
                    return Results.Problem("操作验证失败，请刷新页面后重试。", statusCode: 403);
            }
            try { return await next(invocation); }
            catch (Exception ex) when (IsNotesStorageError(ex))
            {
                app.Logger.LogError(ex, "无法读取或保存助手房间管理数据");
                return Results.Problem("服务器无法读取或保存房间管理数据，请稍后重试。", statusCode: 503);
            }
        });

        api.MapGet("/csrf", (HttpContext context, RoutePackageAccess access) =>
            Results.Json(new { token = access.IssueCsrf(context.User) }));

        api.MapGet("/rooms", (string? q, int? page, int? pageSize, string? status, string? owner, string? sort, string? purpose,
            RoomOperations rooms, AdminControlRoomNotes noteStore) =>
        {
            var query = q?.Trim() ?? "";
            if (query.Length > 128 || pageSize is not (null or 10 or 20 or 40)
                || status is not (null or "idle" or "busy") || owner is not (null or "bound" or "unbound" or "unknown")
                || sort is not (null or "code" or "idle" or "busy" or "members")
                || purpose is not (null or "hoeing" or "purchase" or "pot"))
                return Results.Problem("搜索内容或筛选条件无效。", statusCode: 400);
            IReadOnlyDictionary<string, string>? notes = null;
            try { notes = noteStore.Read(); }
            catch (Exception ex) when (IsNotesStorageError(ex))
            { app.Logger.LogWarning(ex, "房间管理无法读取备注"); }
            return Results.Json(rooms.SearchRegisteredControlRooms(query, page ?? 1, pageSize ?? 20, status, owner, sort, notes, purpose));
        });

        api.MapPut("/rooms/{code}/owner", (string code, OwnerBindingRequest request, ControlRoomAuth auth) =>
        {
            if (!ControlRoomAuth.IsRoomCode(code)) return Results.Problem("房间号无效。", statusCode: 400);
            var result = auth.BindOwner(code, request.CreatorUid?.Trim() ?? "", request.PublicKey?.Trim() ?? "");
            if (!result.Success) return Results.Problem(result.Reason, statusCode: 409);
            app.Logger.LogInformation("管理员绑定助手房间 {RoomCode} 的房主管理编号，创建者 {CreatorUid}", code, request.CreatorUid);
            return Results.NoContent();
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(2048));

        api.MapPut("/rooms/{code}/log-backup", (string code, LogBackupRequest request, ControlRoomAuth auth) =>
        {
            if (!ControlRoomAuth.IsRoomCode(code)) return Results.BadRequest();
            var result = auth.SetLogBackup(code, request.Enabled);
            return result.Success ? Results.NoContent() : Results.Problem(result.Reason, statusCode: 409);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024));

        api.MapPut("/rooms/{code}/type", (string code, RoomTypeRequest request, RoomOperations rooms) =>
        {
            if (!ControlRoomAuth.IsRoomCode(code) || !Mistletoe.Shared.ControlRoomType.IsValid(request.RoomType))
                return Results.Problem("房间号或类型无效。", statusCode: 400);
            var result = rooms.ChangeRegisteredRoomType(code, request.RoomType!);
            return result.Success ? Results.NoContent() : Results.Problem(result.Reason, statusCode: 409);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024));

        api.MapDelete("/rooms/{code}", (string code, RoomOperations rooms) =>
        {
            if (!ControlRoomAuth.IsRoomCode(code)) return Results.Problem("房间号无效。", statusCode: 400);
            var result = rooms.DeleteRegisteredControlRoom(code);
            if (!result.Success) return Results.Problem(result.Reason, statusCode: 409);
            app.Logger.LogInformation("管理员删除助手房间登记 {RoomCode}", code);
            return Results.NoContent();
        });

        api.MapGet("/blocked-uids", (ControlRoomAuth auth) => Results.Json(new { uids = auth.ReadBlockedUids() }));
        api.MapPut("/blocked-uids/{uid}", (string uid, RoomOperations rooms) => UpdateBlockedUid(uid, true, rooms));
        api.MapDelete("/blocked-uids/{uid}", (string uid, RoomOperations rooms) => UpdateBlockedUid(uid, false, rooms));

        IResult UpdateBlockedUid(string uid, bool blocked, RoomOperations rooms)
        {
            if (!ControlRoomAuth.IsMemberUid(uid)) return Results.Problem("UID 无效。", statusCode: 400);
            rooms.SetControlRoomUidBlocked(uid, blocked);
            app.Logger.LogInformation("管理员更新助手房间 UID 黑名单 {PlayerUid}：{Blocked}", uid, blocked);
            return Results.NoContent();
        }
    }
}
