using System.IO;
using System.Security.Cryptography;
using System.Text;
using Mistletoe.Shared;
using System.Text.Json;
using System.Windows;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    // 专用账号本人在本机授权。按系统用户、助手实例、目标房间及本次绑定隔离，重新配对后不沿用。
    // 仅保留授权标志，不存 Windows 凭据，不随房间簿或助手配置导出。
    private string? LocalGrantPath(HolderLaunchBinding? binding, ManagedHolderLocal.Login? login)
    {
        if (login == null || binding == null || AssistantDataDirectory.IsExplicit
            || CurrentHolderConnection() is not { } connection || binding.Uid != connection.Room.Uid) return null;
        var identity = JsonSerializer.Serialize(new { login.Sid, connection.Room, binding });
        var file = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NexusBGI", "ManagedHolder", file + ".allow");
    }

    private bool SessionAuthorized(HolderLaunchBinding binding) => File.Exists(LocalGrantPath(binding, ManagedHolderLocal.CurrentLogin()));

    private void ToggleHolderSession(Window owner, HolderLaunchBinding binding)
    {
        var login = ManagedHolderLocal.CurrentLogin();
        var path = LocalGrantPath(binding, login);
        if (path == null || login == null || !owner.IsActive || !owner.Dispatcher.CheckAccess())
        {
            MessageBox.Show(owner, "请在本机专用用户的桌面连接该小号所在房间。隔离环境已禁用此项。", "专用用户退出");
            return;
        }
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                HolderNotice("已撤销本机专用用户退出授权。");
                return;
            }
            if (MessageBox.Show(owner,
                $"仅限专用 Windows 用户。允许房间 {RoomCode} 的小号 {binding.Uid} 在选择结束多用户时正常注销本机用户 {login.Account}？\n\n"
                + "这会关闭该用户的应用，请先保存工作。授权在以后登录时仍有效，可在这里随时撤销。",
                "允许注销本机专用用户", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes
                || ManagedHolderLocal.CurrentLogin() != login || path != LocalGrantPath(binding, login)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            HolderNotice("本机已授权该小号在本房间正常退出专用用户。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { MessageBox.Show(owner, "本机授权未更新，请检查目录权限。", "专用用户退出"); }
    }

    private bool HolderLocalBusy()
    {
        lock (_batchGate)
            if (_pendingCoordinatedBegin is not null || HasLocalCoordinatedExecutionResponsibility) return true;
        lock (_roomOrchestrationExecutionGate)
            if (_pendingRoomOrchestration is not null) return true;
        if (_purchaseState is { } purchase && purchase.Identity == PurchaseIdentity()
            && (purchase.Round is not null || purchase.Completion is not null || purchase.Ticket is not null
                || purchase.SendGateClosed || purchase.WaitingLaunch is { IsCompleted: false }
                || purchase.CompletionLaunch is { IsCompleted: false })) return true;
        return _commandExecutor?.TakeoverTicketSnapshot is not null || _localResetGate.CurrentCount == 0
            || Volatile.Read(ref _ordinaryStopInProgress) != 0 || !_pendingCenterReplies.IsEmpty || _pendingCommandResults.Count != 0
            || Application.Current?.MainWindow is MainWindow { Mistletoe.IsRunning: true };
    }

    private async Task<string?> HolderBusyReasonAsync(CancellationToken ct, bool beforeConnect = false)
    {
        if (HolderLocalBusy()) return "本机仍有任务、切房或回执未结清。";
        var path = _config!.BgiPath;
        var purchaseId = beforeConnect ? PurchaseIdentity() : null;
        TaskCenterHost? host;
        lock (_taskCenterHostGate) host = _taskCenterHost;
        // 查询仅在有明确请求时执行。重启时还未开始轮询，不能漏掉上次团购留下的本机责任。
        var pending = await Task.Run(() =>
        {
            if (purchaseId is not null)
            {
                var state = ArtifactsPurchaseLocalState.Load(purchaseId);
                if (state.Round is not null || state.Ticket is not null || state.Completion is not null || state.SendGateClosed)
                    return "原房间团购仍需收尾。";
            }
            if (host is not null && (host.HasUnsettledOnlineHoeingHandoff || host.ListActiveRuns().Any(run =>
                host.IsDriving(run.WorkflowId) || run.State is not (WorkflowRunState.Interrupted or WorkflowRunState.Unknown)
                || RunStore.HasUnresolvedExternalFact(run)))) return "任务中心仍有未完成的工作。";
            return null;
        }, ct).WaitAsync(ct);
        if (pending is not null) return pending;
        if (ManagedHolderLocal.Bgi(path) is not { } bgi) return null;
        var response = await SendBgiIpcPreferredAsync("task.status", null).WaitAsync(ct);
        if (response is not { Success: true, Data: { Length: > 0 } data })
            throw new InvalidOperationException("无法核实 BGI 任务状态");
        using var document = JsonDocument.Parse(data);
        var status = ParseTaskStatusData(document.RootElement);
        if (!IsStatusEpochForProcess(status, bgi.Id, bgi.Started) || ManagedHolderLocal.Bgi(path) != bgi)
            throw new InvalidOperationException("BGI 执行身份已变化");
        if (status.BgiRunning || status.AutoHoeingRunning || status.TaskPaused || !CommandExecutor.IsAllStopConfirmed(data))
            return "BGI 任务、队列或接管尚未结清。";
        return HolderLocalBusy() ? "本机有新任务。" : null;
    }

    private bool HolderExitReady(HolderWork work) => !AssistantDataDirectory.IsExplicit && HolderWorkCurrent(work)
        && !_intentLifecycle.IsOnlineReady && !HolderLocalBusy() && work.GameClosed && work.BgiClosed
        && ManagedHolderLocal.Game() is null && ManagedHolderLocal.Bgi(work.BgiPath) is null;

    // 团购完成动作已经撤下原代次。自动收尾不能再次走人工撤回，否则会抹掉下一批重报所需的批次号。
    internal bool PurchaseAlreadySettledForHolder(bool automatic) => automatic && !_intentLifecycle.IsOnlineReady
        && _purchaseState is { Revoked: false, OnlineGeneration: 0, CompletedBatchId.Length: > 0,
            Completion: null, Round: null, Ticket: null, SendGateClosed: false } state
        && state.Identity == PurchaseIdentity();

    private async Task StopManagedHolderAsync(HolderConnection connection, HolderWork work, CancellationToken ct)
    {
        var instruction = work.Instruction;
        var mode = instruction.Mode;
        var wait = instruction.Automatic && instruction.WaitForIdle;
        var localLogoff = mode == "session" && instruction.LeaseId is null;
        var login = localLogoff ? ManagedHolderLocal.CurrentLogin() : null;
        bool Authorized() => !localLogoff || login != null && ManagedHolderLocal.CurrentLogin() == login
            && File.Exists(LocalGrantPath(instruction.Binding, login));
        void Fail(string reason)
        {
            HolderNotice(reason);
            work.Result = "failed";
        }
        async Task<bool> ConfirmAsync()
        {
            if (!await RecheckHolderAsync(connection, work, ct)) return false;
            if (!Authorized()) { Fail("专用用户未授权或已撤销正常注销，本机不继续执行下线。"); return false; }
            if (work.Cleared ? _intentLifecycle.IsOnlineReady
                : _intentLifecycle.ArmedOnlineGeneration is { } current && current != work.OriginalOnline)
            {
                work.Result = "stale";
                HolderNotice("本机已收到新的上线请求，旧下线请求不再继续。");
                return false;
            }
            if (work.Targets is { } targets && (ManagedHolderLocal.Bgi(work.BgiPath) is { } running && running != targets.Bgi
                || ManagedHolderLocal.Game() is { } gameNow && gameNow != targets.Game))
            {
                work.Result = "stale";
                HolderNotice("本机 BGI 或游戏已重新启动，旧下线请求不再继续。");
                return false;
            }
            return true;
        }
        async Task WaitAsync(string reason)
        {
            HolderNotice("等待本机下线，" + reason);
            if (instruction.Automatic && !work.BusyReported && HolderWorkCurrent(work))
                work.BusyReported = await ReportHolderAsync(connection, instruction, "busy", ct) == true;
        }
        RemoteCommand Command(string name) => new()
        {
            RoomCode = connection.Room.Code, Cmd = name, KeepBgiRunning = mode == "game", SenderUid = connection.Room.Uid, Sender = _config!.PlayerName,
            Target = [connection.Room.Uid], CommandId = "holder_" + Guid.NewGuid().ToString("N"),
            Params = name == "stop" ? new() { ["stopScope"] = "all" } : null,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(1)
        };

        if (mode is not ("offline" or "game" or "bgi" or "assistant" or "session")
            || instruction.LeaseId is not null && (mode != "session" || string.IsNullOrWhiteSpace(instruction.LeaseId)))
        { Fail("下线模式或本次启动归属无效。"); return; }
        if (mode != "offline" && AssistantDataDirectory.IsExplicit)
        { Fail("隔离环境已禁用关闭程序和注销操作。"); return; }
        if (!Authorized()) { Fail("小号本机用户尚未授权正常注销，未执行本次下线。"); return; }

        string? reason;
        try
        {
            if (mode != "offline" && work.Targets is null)
            {
                var bgi = ManagedHolderLocal.Bgi(work.BgiPath);
                if (bgi is not null && IsIpcSessionUntrusted) throw new InvalidOperationException("无法确认 BGI 所在会话");
                work.Targets = (bgi, ManagedHolderLocal.Game());
            }
            reason = wait || mode != "offline" ? await HolderBusyReasonAsync(ct) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var message = $"本机任务状态或进程归属尚未确认（{ex.GetType().Name}）。";
            if (instruction.Automatic) await WaitAsync(message); else Fail(message);
            return;
        }
        if (reason is not null && wait) { await WaitAsync(reason); return; }
        if (!work.Cleared)
        {
            if (!await ConfirmAsync() || wait && HolderLocalBusy()) return;
            work.WithdrawGeneration = _intentLifecycle.ArmedOnlineGeneration;
            if (!PurchaseAlreadySettledForHolder(instruction.Automatic))
            {
                // ClearLocalOnline 和本机全停止均同步推进一次取消代次。额外推进表示有更新的人工操作。
                work.StopVersion++;
                await ClearLocalOnline();
            }
            work.Cleared = true;
        }
        if (!await ConfirmAsync()) return;
        if (await ReadHolderSelfAsync(connection, ct) is not { } self) return;
        if (self.OnlineReady)
        {
            if (PurchaseAlreadySettledForHolder(instruction.Automatic))
            {
                // 等原团购结清同步撤掉已消费的报名，不用人工清除覆盖批次号。
                await WaitAsync("正在同步团购结清状态。");
                return;
            }
            if (work.WithdrawGeneration is not { } generation) { Fail("房间仍显示上线，未找到本机对应的登记号。"); return; }
            if (!await ConfirmAsync()) return;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            await connection.Client.WithdrawRoomChainOnlineAsync(connection.Identity, generation, budget.Token);
            if (await ReadHolderSelfAsync(connection, ct) is not { OnlineReady: false }) return;
        }
        if (mode == "offline")
        {
            if (await ConfirmAsync()) work.Result = "stopped";
            return;
        }

        if (reason is not null && !work.StopRequested)
        {
            if (!await ConfirmAsync()) return;
            work.StopRequested = true;
            work.StopVersion++;
            var stopped = await ExecuteCommandWithHoeingStopAsync(Command("stop"));
            if (stopped.Status != "success" || stopped.ResponsibilityState == ResponsibilityState.Pending)
            { Fail("本机停止未确认，未继续关闭程序。" + stopped.Message); return; }
        }
        if (await HolderBusyReasonAsync(ct) is { } busy)
        {
            if (wait || work.StopRequested) await WaitAsync(busy);
            else work.Result = "stale";
            return;
        }
        if (!await ConfirmAsync() || HolderLocalBusy()) return;
        var game = ManagedHolderLocal.Game();
        if (game is not null && work.GameClosed) { work.Result = "stale"; return; }
        if (game is not null)
        {
            if (ManagedHolderLocal.Bgi(work.BgiPath) is not null && IsIpcSessionUntrusted)
            { Fail("BGI 会话身份未确认，未关闭游戏。"); return; }
            var closed = await ExecuteCommandWithHoeingStopAsync(Command("close_game"));
            if (closed.Status != "success" || closed.ResponsibilityState == ResponsibilityState.Pending)
            { Fail("关闭游戏未确认。" + closed.Message); return; }
            // 现有关闭游戏入口的成功只代表请求已发送。等同一进程退出，不能重复关闭新进程。
            for (var i = 0; i < 40 && ManagedHolderLocal.Game() == game; i++) await Task.Delay(250, ct);
            if (ManagedHolderLocal.Game() is not null) { Fail("游戏尚未退出，未继续关闭 BGI。"); return; }
        }
        work.GameClosed = true;
        if (mode != "game")
        {
            if (await HolderBusyReasonAsync(ct) is { } active) { await WaitAsync(active); return; }
            if (!await ConfirmAsync() || HolderLocalBusy() || ManagedHolderLocal.Game() is not null) return;
            var bgi = ManagedHolderLocal.Bgi(work.BgiPath);
            if (bgi is not null && work.BgiClosed) { work.Result = "stale"; return; }
            _processMonitor?.HoldAutomaticRestartForUserStop();
            if (bgi is not null && (_processMonitor is null || !await _processMonitor.KillBgiControlledAsync("小号下线"))
                || ManagedHolderLocal.Bgi(work.BgiPath) is not null)
            { Fail("未确认本机 BGI 已退出，保留助手运行。"); return; }
            work.BgiClosed = true;
        }
        if (!await ConfirmAsync()) return;
        if (ManagedHolderLocal.Game() is not null || work.BgiClosed && ManagedHolderLocal.Bgi(work.BgiPath) is not null)
        { work.Result = "stale"; return; }
        if (!localLogoff) { work.Result = "stopped"; return; }
        if (!HolderExitReady(work) || !Authorized()) { work.Result = "stale"; return; }
        if (ManagedHolderLocal.RequestOwnLogoff(login!)) work.Result = "closeSent";
        else Fail("Windows 未接受当前用户的正常注销请求。");
    }
}
