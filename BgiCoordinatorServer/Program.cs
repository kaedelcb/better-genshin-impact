using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using NexusBGI.Legal;
using BgiCoordinatorServer.Gateway;
using BgiCoordinatorServer.Hubs;
using BgiCoordinatorServer.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.SignalR;

var builder = WebApplication.CreateBuilder(args);
// 显式配置可为容器持久化或隔离验证指定 Cookie 密钥根；未配置保持既有行为。
if (!string.IsNullOrWhiteSpace(builder.Configuration["ADMIN_MONITOR_KEY_ROOT"]))
    builder.Services.AddDataProtection().PersistKeysToFileSystem(
        new DirectoryInfo(Path.GetFullPath(builder.Configuration["ADMIN_MONITOR_KEY_ROOT"]!)));

// 读取环境变量配置
var maxRooms = int.TryParse(Environment.GetEnvironmentVariable("MAX_ROOMS"), out var mr) ? mr : 50;
var playerTimeoutSeconds = int.TryParse(
    Environment.GetEnvironmentVariable("PLAYER_TIMEOUT_SECONDS"), out var pts) ? pts : 120;

// 注册服务
var roomManager = new RoomManager(maxRooms);
builder.Services.AddSingleton(roomManager);
builder.Services.AddSingleton(new AdminMonitorAccess(builder.Configuration["ADMIN_MONITOR_PASSWORD"]));
// Register the production policy even without a configured version/first package (fail closed for hoeing only).
var routeForwarding = builder.Services.AddRoutePackageServices(builder.Configuration, builder.Environment);
var roomLogRoot = builder.Configuration["ROOM_LOG_ROOT"];
var resolvedRoomLogRoot = string.IsNullOrWhiteSpace(roomLogRoot)
    ? Path.Combine(builder.Environment.ContentRootPath, "data", "room-logs") : roomLogRoot;
var controlRoomRoot = builder.Configuration["CONTROL_ROOM_REGISTRY_ROOT"];
var controlRoomCap = int.TryParse(builder.Configuration["CONTROL_ROOM_MAX_PER_UID"], out var cap) && cap > 0
    ? cap : ControlRoomAuth.DefaultMaxRoomsPerUid;
builder.Services.AddSingleton(new ControlRoomAuth(string.IsNullOrWhiteSpace(controlRoomRoot)
    ? Path.Combine(resolvedRoomLogRoot, "control-rooms") : controlRoomRoot, controlRoomCap));
builder.Services.AddSingleton(new HostLaunchBroker(Path.Combine(string.IsNullOrWhiteSpace(controlRoomRoot)
    ? Path.Combine(resolvedRoomLogRoot, "control-rooms") : controlRoomRoot, "host-launch.json")));
var roomLogArchive = new RoomLogArchive(resolvedRoomLogRoot);
builder.Services.AddSingleton(new RoomHoeingHistory(Path.Combine(resolvedRoomLogRoot, "hoeing-history")));
builder.Services.AddSingleton(new AdminControlRoomNotes(resolvedRoomLogRoot));
builder.Services.AddSingleton(roomLogArchive);
var roomLogStore = new RoomLogStore(roomLogArchive);
builder.Services.AddSingleton(roomLogStore);
builder.Logging.AddProvider(new RoomLogProvider(roomLogStore, roomManager));
builder.Services.AddSingleton<RoomLogContext>();
builder.Services.AddSingleton<RoomLogHubFilter>();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "BgiAdminMonitor";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = false;
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api")) context.Response.StatusCode = 401;
        else context.Response.Redirect("/admin/login");
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = 403;
        return Task.CompletedTask;
    };
    options.Events.OnValidatePrincipal = context =>
    {
        var access = context.HttpContext.RequestServices.GetRequiredService<AdminMonitorAccess>();
        if (!access.Enabled ||
            context.Principal?.FindFirst(AdminMonitorAccess.RevisionClaim)?.Value != access.Revision)
            context.RejectPrincipal();
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("admin-login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
    options.AddPolicy("route-upload", context => RateLimitPartition.GetConcurrencyLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 0 }));
    options.RejectionStatusCode = 429;
});
builder.Services.AddHostedService<HeartbeatMonitor>();
// 网关（模块二 ServerGateway，与旧 CoordinatorHub 双轨并存，§4.7 兼容层）
builder.Services.AddSingleton<GatewaySessionTracker>();
builder.Services.AddSingleton<GatewayBroadcaster>();
builder.Services.AddSingleton<RoomPhaseObserver>();
builder.Services.AddSingleton<BgiCoordinatorServer.Services.IClientCapabilityLookup,
    BgiCoordinatorServer.Services.GatewayCapabilityLookup>();
builder.Services.AddSingleton<RoomOperations>();
builder.Services.AddHostedService<HolderScheduleService>();
builder.Services.AddSingleton<GatewayDispatcher>();
builder.Services.AddSignalR(options =>
{
    options.AddFilter<RoomLogHubFilter>();
    options.MaximumReceiveMessageSize = 10 * 1024 * 1024; // 10MB，支持大量路线文件上报
});

// 配置 CORS（开发阶段允许所有来源）
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

var app = builder.Build();
// 先接上房间生命周期观察，保证首个连接建房前即可保存历史关联。
_ = app.Services.GetRequiredService<RoomLogContext>();

if (routeForwarding) app.UseForwardedHeaders();
if (routeForwarding)
{
    // 管理页面只在 HTTPS 使用。浏览器按主机名而不是端口保存 Cookie：https 登录留下的 Secure Cookie
    // 不允许被 http:8080 的同名普通 Cookie 覆盖，会导致“登录成功又回到登录页”。
    // 因此域名访问 http 管理页时统一跳到 https；localhost/IP 开发访问不受影响。
    app.Use(async (context, next) =>
    {
        var page = (context.Request.Path.Value ?? "").TrimEnd('/');
        var host = context.Request.Host.Host;
        if (HttpMethods.IsGet(context.Request.Method) && !context.Request.IsHttps
            && (page.Equals("/admin", StringComparison.OrdinalIgnoreCase) || page.Equals("/admin/login", StringComparison.OrdinalIgnoreCase)
                || page.Equals("/admin/hoeing", StringComparison.OrdinalIgnoreCase) || page.Equals("/admin/routes", StringComparison.OrdinalIgnoreCase)
                || page.Equals("/admin/room-management", StringComparison.OrdinalIgnoreCase))
            && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && !System.Net.IPAddress.TryParse(host, out _))
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Redirect("https://" + host + context.Request.Path + context.Request.QueryString, permanent: false, preserveMethod: true);
            return;
        }
        await next(context);
    });
}
app.UseRoutePackageBoundary();
app.UseRouting();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// 启用静态文件服务，用于控制房间网页端
// 管理页面源文件位于 wwwroot，但只允许由下面带鉴权的 /admin 路由返回。
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value;
    if (string.Equals(path, "/admin-login.html", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "/admin-monitor.html", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "/admin-room-management.html", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "/admin-routes.html", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "/route-upload.html", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = 404;
        return;
    }
    await next(context);
});
app.UseDefaultFiles();
app.UseStaticFiles();

// dotnet run 的内容根可能仍在源码目录；许可文件由构建复制到输出目录。
var legalRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot", "legal");
if (Directory.Exists(legalRoot))
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(legalRoot),
        RequestPath = "/legal"
    });

// ===== BGI 更新包目录（可选，联机助手"网络"来源更新）=====
// 挂载 BGI_UPDATE_ROOT（默认 wwwroot/bgi-update，可用 docker 卷挂到容器内任意路径）后：
//   GET /bgi-update/{文件名}.7z   → 安装包本体（支持 Range 下载）
//   GET /bgi-update/latest.json   → 由目录扫描自动生成的最新包清单（取版本最新的合法茶包名 .7z），
//                                    助手轮询此清单决定"版本号变金 + 弹窗提醒 + 网络来源下载更新"。
// 只要把茶包版 .7z（BetterGI_v*+lcb.* 命名）丢进该目录即可，无需手写清单。
var bgiUpdateRoot = builder.Configuration["BGI_UPDATE_ROOT"];
if (string.IsNullOrWhiteSpace(bgiUpdateRoot))
{
    bgiUpdateRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot", "bgi-update");
}
if (Directory.Exists(bgiUpdateRoot))
{
    var updateDirectory = Path.GetFullPath(bgiUpdateRoot);
    app.MapMethods("/bgi-update/{fileName}", ["GET", "HEAD"], (string fileName) =>
    {
        if (!BgiUpdateCatalogDecisions.TryParse(fileName, out var package) || package is null)
            return Results.NotFound();
        var path = Path.Combine(updateDirectory, package.FileName);
        return File.Exists(path)
            ? Results.File(path, "application/x-7z-compressed", enableRangeProcessing: true)
            : Results.NotFound();
    });
    app.MapGet("/bgi-update/latest.json", () =>
    {
        try
        {
            var fileNames = Directory.EnumerateFiles(updateDirectory).Select(path => Path.GetFileName(path));
            var newest = BgiUpdateCatalogDecisions.PickNewest(fileNames);
            if (newest == null) return Results.Json(new { error = "no valid package" }, statusCode: 404);
            var file = new FileInfo(Path.Combine(updateDirectory, newest.FileName));
            if (!file.Exists) return Results.Json(new { error = "no valid package" }, statusCode: 404);
            return Results.Json(new
            {
                fileName = newest.FileName,
                sizeBytes = file.Length,
                updatedAt = file.LastWriteTimeUtc,
                url = "/bgi-update/" + Uri.EscapeDataString(newest.FileName),
            });
        }
        catch (Exception ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: 500);
        }
    });
}

// 保留 /hub 与 /gateway 两个传输入口；锄地均由 RoomOperations 核验精确新版及线路 pin。
app.MapHub<CoordinatorHub>("/hub");
app.MapHub<GatewayHub>("/gateway");
app.MapPost("/api/host-launch/pair", (Mistletoe.Shared.HostLaunchPairRequest request, HostLaunchBroker broker)
    => broker.Pair(request) is { } reply ? Results.Ok(reply) : Results.BadRequest());
app.MapPost("/api/host-launch/{id}/unpair", (string id, HttpRequest request, HostLaunchBroker broker) =>
{
    var authorization = request.Headers.Authorization.ToString();
    return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && broker.Unpair(id, authorization[7..])
        ? Results.NoContent() : Results.Unauthorized();
});
app.MapPost("/api/host-launch/{id}/poll", (string id, Mistletoe.Shared.HostLaunchPoll poll,
    HttpRequest request, HostLaunchBroker broker, RoomOperations rooms) =>
{
    var authorization = request.Headers.Authorization.ToString();
    if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return Results.Unauthorized();
    var token = authorization[7..];
    if (broker.AuthenticatedScope(id, token) is not { } scope || !rooms.RefreshHolderLaunch(scope))
        return Results.Unauthorized();
    return broker.Poll(id, token, poll) is { } reply ? Results.Ok(reply) : Results.Unauthorized();
});
app.MapAdminMonitor(playerTimeoutSeconds);
app.MapAdminRoomManagement();
app.MapRoutePackages();

// 健康检查移到 /health，避免与 UseDefaultFiles()（根路径服务 index.html）冲突
app.MapGet("/health", () => Results.Ok(new { status = "BgiCoordinatorServer running", maxRooms, playerTimeoutSeconds }));

// 公开许可信息不依赖登录，不暴露配置、凭据、日志或房间数据。
app.MapGet("/api/legal-info", () =>
{
    var directory = Path.Combine(AppContext.BaseDirectory, "wwwroot", "legal", "licenses");
    var names = Directory.Exists(directory)
        ? Directory.EnumerateFiles(directory).Select(Path.GetFileName).OfType<string>()
        : Enumerable.Empty<string>();
    return Results.Json(OpenSourceInfo.ForWeb("协调服务端", names));
});

app.Run();
