using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Services.Gateway;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

[Collection("RegisterBankWpf")]
public class RoomBgiUpdateTests
{
    private static RoomBgiTarget Target(string uid, string machine = "pc") => new(uid, "instance-" + uid, machine, uid, true);
    private static JsonObject Json(object value) => JsonSerializer.SerializeToNode(value, GatewayJson.Options)!.AsObject();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Batch_SkipsOfflineMissingAndSharedDirectories_RecoversLostReceipt(bool install)
    {
        var starts = new List<string>();
        var messages = new Dictionary<string, string>();
        var ids = new Dictionary<string, string>();
        Task<RoomBgiReply> Send(RoomBgiTarget t, string op, object payload, CancellationToken ct)
        {
            var data = Json(payload);
            Task<RoomBgiReply> Ok(object value) => Task.FromResult(new RoomBgiReply("ok", "", t.Instance, Json(value)));
            if (op == "bgi.update.catalog")
            {
                if (t.Uid == "missing") return Task.FromResult(new RoomBgiReply("rejected", "没有安装包", t.Instance, null));
                var key = RoomBgiUpdate.DirectoryKey(t.Uid == "shared" ? @"C:\BGI\" : @"c:\bgi");
                return Ok(new { ticket = t.Uid, installKey = install ? key : null, downloadKey = install ? null : key });
            }
            if (op == "bgi.update.start")
            {
                starts.Add(t.Uid);
                Assert.Equal(install, data["closeBgi"]!.GetValue<bool>());
                Assert.Equal(install, data["install"]!.GetValue<bool>());
                Assert.Equal(t.Uid, data["ticket"]!.GetValue<string>());
                ids[t.Uid] = data["id"]!.GetValue<string>();
                if (t.Uid == "first") throw new TimeoutException("已送达但未收到回执");
            }
            else Assert.Equal("bgi.update.status", op);
            Assert.Equal(ids[t.Uid], data["id"]!.GetValue<string>());
            return Ok(new { id = ids[t.Uid], done = true, state = "done", message = "成功" });
        }
        var update = new RoomBgiUpdate(Send, (t, message) => messages[t.Uid] = message);
        await update.RunAsync([Target("first"), Target("shared"), Target("offline") with { Online = false },
            Target("missing"), Target("other", "pc2")], "coordinator", "package", install, true, default);
        Assert.Equal(new[] { "first", "other" }, starts);
        Assert.Contains("同一电脑", messages["shared"]);
        Assert.Contains("离线", messages["offline"]);
        Assert.Contains("没有安装包", messages["missing"]);
        Assert.Contains("已完成", messages["first"]);
        Assert.Contains("已完成", messages["other"]);
        Assert.False(update.Pending);
    }

    [Fact]
    public async Task CancelOnlyInterruptsDownloadAndNeverStartsASecondInstall()
    {
        var operations = new List<string>();
        var messages = new List<string>();
        RoomBgiUpdate update = null!;
        update = new RoomBgiUpdate((target, op, payload, ct) =>
        {
            operations.Add(op);
            var id = Json(payload)["id"]?.GetValue<string>();
            var done = op == "bgi.update.cancel";
            return Task.FromResult(new RoomBgiReply("ok", "", target.Instance, op == "bgi.update.catalog"
                ? Json(new { ticket = "abc", installKey = "key" })
                : Json(new { id, done, canCancel = !done, state = done ? "cancelled" : "downloading", message = "" })));
        }, (_, m) => { messages.Add(m); if (update.CanCancel) update.CancelDownloads(); });
        await update.RunAsync([Target("one")], "coordinator", "package", true, true, default);
        Assert.Equal(new[] { "bgi.update.catalog", "bgi.update.start", "bgi.update.cancel" }, operations);
        Assert.Contains("已取消", messages.Last());
        Assert.False(update.Pending);
    }

    [Fact]
    public async Task Executor_UsesOwnNetworkCatalog_BindsTicketsAndDownloadsToIsolatedRoot()
    {
        Assert.True(AssistantDataDirectory.IsExplicit);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var root = Path.Combine(AssistantDataDirectory.Root, Guid.NewGuid().ToString("N"));
        var config = new AssistConfig { ClientInstanceId = "i", PlayerUid = "a", BgiPackageDir = root,
            ServerUrl = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port };
        var vm = new MainViewModel();
        typeof(MainViewModel).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, config);
        var method = typeof(MainViewModel).GetMethod("ExecuteBgiUpdateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        async Task<JsonObject> Call(string op, object args, string owner = "pc:one", bool authorized = true)
        {
            var task = (Task<object>)method.Invoke(vm, ["bgi.update." + op, Json(args), config, owner, (Func<bool>)(() => authorized)])!;
            return Json(await task);
        }
        const string name = "BetterGI_v0.68.0+lcb.23.3-NexusBGI-fix9.7z";
        byte[] bytes = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 0];
        var manifest = JsonSerializer.Serialize(new { fileName = name, sizeBytes = bytes.Length });
        var info = BgiRemoteUpdateService.ParseManifestAt(manifest, new Uri(BgiRemoteUpdateService.BuildManifestUrl(config.ServerUrl)), false)!;
        async Task Serve()
        {
            foreach (var body in new[] { Encoding.UTF8.GetBytes(manifest), bytes })
            {
                using var connection = await listener.AcceptTcpClientAsync(ct);
                await using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), ct);
                await stream.WriteAsync(body, ct);
            }
        }
        Assert.Equal("denied", (await Call("catalog", new { }, authorized: false))["status"]!.GetValue<string>());
        Assert.Equal("rejected", (await Call("catalog", new { sourceId = "local" }))["status"]!.GetValue<string>());
        var serving = Serve();
        var catalog = await Call("catalog", new { sourceId = "coordinator", packageKey = RoomBgiUpdate.PackageKey(info) });
        Assert.True(catalog["status"]!.GetValue<string>() == "ok", catalog.ToString());
        var ticket = catalog["data"]!["ticket"]!.GetValue<string>();
        var id = Guid.NewGuid().ToString("N");
        var args = new { ticket, id, install = false, url = "file:///ignored", downloadRoot = "ignored" };
        Assert.True(config.AllowRoomBgiUpdates);
        config.AllowRoomBgiUpdates = false;
        Assert.Equal("denied", (await Call("catalog", new { sourceId = "coordinator" }))["status"]!.GetValue<string>());
        Assert.Equal("denied", (await Call("start", args))["status"]!.GetValue<string>());
        Assert.Equal("denied", (await Call("start", new { ticket, id, install = true }))["status"]!.GetValue<string>());
        Assert.Equal("unknown", (await Call("status", new { id }))["status"]!.GetValue<string>());
        Assert.Equal("ok", (await Call("catalog", new { sourceId = "local" }, "local"))["status"]!.GetValue<string>());
        Assert.False(Directory.Exists(root));
        config.AllowRoomBgiUpdates = true;
        Assert.Equal("rejected", (await Call("start", args, "pc:other"))["status"]!.GetValue<string>());
        Assert.Equal("ok", (await Call("start", args))["status"]!.GetValue<string>());
        Assert.Equal("ok", (await Call("start", args))["status"]!.GetValue<string>());
        await serving;
        JsonObject status;
        do { await Task.Delay(20, ct); status = await Call("status", new { id }); }
        while (status["data"]?["done"]?.GetValue<bool>() != true);
        Assert.Equal("done", status["data"]!["state"]!.GetValue<string>());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(root, name), ct));
        Assert.Equal("unknown", (await Call("status", new { id }, "pc:other"))["status"]!.GetValue<string>());
    }
}
