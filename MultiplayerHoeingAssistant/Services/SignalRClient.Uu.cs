using MultiplayerHoeingAssistant.Services.Gateway;

namespace MultiplayerHoeingAssistant.Services;

public partial class SignalRClient
{
    // 只有主房间的执行端接收启动请求，旁观和临时连接默认禁用。
    internal Func<bool>? CanReceiveUuLaunch { get; set; }
    internal Func<UuRemoteClient> CreateUuClient { get; set; } = UuRemoteClient.Installed;
    internal Func<Func<bool>, CancellationToken, Task<string>> RestoreUuConsole { get; set; } = UuConsoleService.RestoreAsync;
    private int _uuLaunching;

    private void ReceiveUuRequest(GatewayEnvelope env)
    {
        var id = env.GetString("requestId");
        var uid = env.GetString("requesterUid");
        var context = DesktopControlContext;
        if (!Guid.TryParseExact(id, "N", out _) || uid.Length == 0 || uid == _playerUid
            || env.GetString("targetUid") != _playerUid || env.GetString("instance") != _clientInstanceId
            || !DateTimeOffset.TryParse(env.GetString("expiresAtUtc"), out var deadline)) return;
        bool Current() => IsControlRoomReady && DesktopControlContext == context && DateTimeOffset.UtcNow < deadline
            && CanReceiveUuLaunch?.Invoke() == true;
        if (!Current()) return;
        var console = env.Name == "uu.console.requested";
        var store = new UuShortcutStore(_serverUrl, _roomCode, _playerUid);
        _ = Task.Run(async () =>
        {
            var result = "error";
            var reason = "unavailable";
            try
            {
                bool Allowed() => Current() && (console ? store.AllowsConsoleRequests : store.Find(uid)?.AllowLaunch == true);
                if (!Allowed()) (result, reason) = ("denied", "not_allowed");
                else if (Interlocked.Exchange(ref _uuLaunching, 1) != 0) reason = "busy";
                else
                {
                    try
                    {
                        if (console)
                        {
                            reason = await RestoreUuConsole(Allowed, _connectionLifetime.Token);
                            if (reason is "restored" or "already_console") result = "ok";
                        }
                        else
                        {
                            await CreateUuClient().EnsureReadyAsync(false, Allowed, _connectionLifetime.Token);
                            (result, reason) = ("ok", "ready");
                        }
                    }
                    finally { Interlocked.Exchange(ref _uuLaunching, 0); }
                }
            }
            catch (OperationCanceledException) { reason = "expired"; }
            catch (Exception) { reason = "unavailable"; }
            try
            {
                if (!Current()) return;
                OnLog?.Invoke($"[UU] 成员 {uid} 请求{(console ? "切回主用户" : "启动本机 UU")}：{reason}（{id}）");
                await ReportDodocoAsync(id, result, result == "ok" ? "" : reason, "", new { outcome = reason });
            }
            catch (Exception) { /* 旧回执不能转交给新连接。 */ }
        });
    }

    // 只发送目标助手身份；协助号和验证码永远不进入网关。
    internal Task<string> RequestUuLaunchAsync(string targetUid, string instance, string machine, CancellationToken ct)
        => RequestUuAsync("uu.launch", targetUid, instance, machine, ct);

    internal Task<string> RequestUuConsoleAsync(string targetUid, string instance, string machine, CancellationToken ct)
        => RequestUuAsync("uu.console", targetUid, instance, machine, ct);

    private async Task<string> RequestUuAsync(string operation, string targetUid, string instance, string machine, CancellationToken ct)
    {
        if (_gateway is not { IsConnected: true } gateway || !IsControlRoomReady) return "offline";
        var requestId = Guid.NewGuid().ToString("N");
        var roomCode = _roomCode;
        var context = DesktopControlContext;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Receive(GatewayEnvelope env)
        {
            if (env.Name == "dodoco.result" && env.RoomCode == roomCode && env.GetString("requestId") == requestId
                && context == DesktopControlContext && ReferenceEquals(gateway, _gateway))
            {
                var ok = env.GetString("status") == "ok";
                var outcome = ok ? env.Payload?["data"]?["outcome"]?.ToString() : env.GetString("errorCode");
                if (operation == "uu.launch" && ok) outcome = "ready";
                if (!ok && outcome is "ready" or "already_console" or "restored") outcome = null;
                reply.TrySetResult(outcome ?? "unconfirmed");
            }
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _connectionLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(operation == "uu.console" ? 28 : 21));
        gateway.EnvelopeReceived += Receive;
        try
        {
            var ack = await gateway.InvokeCommandAsync("dodoco.request", new
            {
                roomCode, targetUid, requestId, operation, args = new { instance, machine }
            }, ct: timeout.Token);
            if (ack.Payload?["accepted"]?.GetValue<bool>() != true) return "unconfirmed";
            return await reply.Task.WaitAsync(timeout.Token);
        }
        catch (GatewayErrorException ex) { return ex.Code; }
        catch (Exception) when (!ct.IsCancellationRequested) { return "unconfirmed"; }
        finally { gateway.EnvelopeReceived -= Receive; }
    }
}
