using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.OneDragon;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Mistletoe.Shared;

namespace BetterGenshinImpact.GameTask.AutoHoeing;

/// <summary>只认本轮游戏窗口。作业退出后只能读新画面，不能凭旧回执再按 F2。</summary>
internal sealed class PotWorldProbe(GameRuntime runtime)
{
    internal readonly record struct Hud(bool Multiplayer, bool Host, int Count, long? FrameId);
    private volatile bool _left;
    private bool _accountChanged;
    internal PotProcessEpoch? ProcessEpoch { get; } = CaptureEpoch(runtime.Window);

    private static PotProcessEpoch? CaptureEpoch(IGameWindow window)
    {
        if (window is not Win32GameWindow win32) return null;
        try
        {
            using var process = Process.GetProcessById(win32.ProcessId);
            return new(process.Id, process.StartTime.ToUniversalTime().Ticks);
        }
        catch { return null; }
    }

    internal static bool? ProcessExited(PotProcessEpoch epoch)
    {
        if (epoch is not { ProcessId: > 0, StartTicksUtc: > 0 }) return null;
        try
        {
            using var process = Process.GetProcessById(epoch.ProcessId);
            return process.HasExited || process.StartTime.ToUniversalTime().Ticks != epoch.StartTicksUtc;
        }
        catch (ArgumentException) { return true; }
        catch { return null; }
    }

    // 没有绑定截图器、找不到游戏窗口并不表示退队。仅本机 Win32 游戏进程完整枚举成功时才可确认退出。
    internal static bool? NoGameProcess(bool desktop, bool liveBoundWindow, Func<bool> anyGameProcess)
    {
        if (liveBoundWindow) return false;
        if (!desktop) return null;
        try { return !anyGameProcess(); }
        catch { return null; }
    }

    internal static bool? ObserveGameExited()
    {
        try
        {
            var desktop = App.GetService<GameRuntimeService>()?.Kind == GameRuntimeKind.Win32Window;
            return NoGameProcess(desktop, TaskContext.Instance().Runtime?.Window.IsAlive == true, () =>
            {
                using var self = Process.GetCurrentProcess();
                var names = new[] { "YuanShen", "GenshinImpact", "Genshin Impact Cloud Game", "Genshin Impact Cloud" }
                    .Concat(SystemControl.GetGenshinGameProcessNameList()).Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var name in names)
                {
                    var processes = Process.GetProcessesByName(name);
                    try
                    {
                        if (processes.Any(p => p.SessionId == self.SessionId && !p.HasExited)) return true;
                    }
                    finally { foreach (var process in processes) process.Dispose(); }
                }
                return false;
            });
        }
        catch { return null; }
    }

    internal async Task RequireUidAsync(string uid, CancellationToken ct)
    {
        var owner = ExecutionScope.Current!;
        void VerifyWindow()
        {
            owner.ThrowIfStopped();
            if (!Current) throw new OperationCanceledException("本轮游戏窗口已失效", ct);
        }
        VerifyWindow();
        var verified = await new OneDragonAccountCapability().VerifyAccountUidStrictAsync(uid, ct, VerifyWindow);
        _accountChanged = verified.Status == OneDragonAccountCapability.UidVerifyStatus.Mismatch;
        ExpectedUidGate.RequireGroupUidMatch(verified);
        VerifyWindow();
    }

    internal bool Current => ReferenceEquals(runtime, TaskContext.Instance().Runtime) && !runtime.StopRequested && runtime.Window.IsAlive;

    internal static bool Matches(Hud? first, Hud? second, bool host, int count) =>
        first is { } a && second is { } b && (a.FrameId == null || a.FrameId != b.FrameId)
        && (count == 1 ? !a.Multiplayer && !b.Multiplayer
            : a.Multiplayer && b.Multiplayer && a.Host == host && b.Host == host && a.Count == count && b.Count == count);

    private Hud? ReadHud()
    {
        if (!Current || !runtime.Capture.IsCapturing || runtime.Window.IsMinimized) return null;
        // CaptureToRectArea 的失败恢复可能操作窗口。交换阶段直接读绑定截图器，不产生输入。
        using var frame = runtime.Capture.Capture();
        if (frame == null || frame.Frame.Empty() || !Current) return null;
        using var content = new CaptureContent(frame.Frame, 0, 0);
        if (!Bv.IsInMainUi(content.CaptureRectArea)) return null;
        var status = PartyAvatarSideIndexHelper.DetectedMultiGameStatus(content.CaptureRectArea,
            logger: NullLogger.Instance, applyAuthoritativeCrossValidation: false);
        return new(status.IsInMultiGame, status.IsHost, status.PlayerCount, frame.FrameIdentity);
    }

    internal async Task<bool> ConfirmAsync(bool host, int count, CancellationToken ct)
    {
        var (first, second) = await ReadPairAsync(ct).ConfigureAwait(false);
        return Matches(first, second, host, count);
    }

    internal async Task<bool?> ObserveSoloAsync(CancellationToken ct)
    {
        var (first, second) = await ReadPairAsync(ct).ConfigureAwait(false);
        if (Matches(first, second, true, 1)) return true;
        return first is { Multiplayer: true } a && second is { Multiplayer: true } b
            && (a.FrameId == null || a.FrameId != b.FrameId) ? false : null;
    }

    internal async Task<bool> ObserveHostAloneAsync(CancellationToken ct)
    {
        var (first, second) = await ReadPairAsync(ct).ConfigureAwait(false);
        return first is { Multiplayer: true, Host: true, Count: 1 } a
            && second is { Multiplayer: true, Host: true, Count: 1 } b
            && (a.FrameId == null || a.FrameId != b.FrameId);
    }

    private async Task<(Hud? First, Hud? Second)> ReadPairAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var first = ReadHud();
            if (!first.HasValue) return default;
            await Task.Delay(600, ct).ConfigureAwait(false);
            var second = ReadHud();
            return Current ? (first, second) : default;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            Common.TaskControl.Logger.LogDebug(ex, "[罐子] 暂未确认原游戏窗口的队伍状态");
            return default;
        }
    }

    internal async Task<bool> ReleasedAsync(CancellationToken ct)
    {
        if (_left) return true;
        // 解绑截图器并不等于进程退出；已重用的 PID 也不能继续当作原游戏。
        if (ProcessEpoch is { } epoch && ProcessExited(epoch) == true) return true;
        if (!Current && TaskContext.Instance().Runtime is { } rebound
            && ProcessEpoch is { } original && CaptureEpoch(rebound.Window) == original)
            return await new PotWorldProbe(rebound).ObserveSoloAsync(ct).ConfigureAwait(false) == true;
        return await ConfirmAsync(true, 1, ct).ConfigureAwait(false);
    }

    internal async Task LeaveAsync(CancellationToken owner)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(owner);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            if (!Current || _accountChanged) return;
            using var input = Core.Input.InputHub.BeginOperation(budget.Token);
            var party = new AutoPartyTask { RequireVerifiedApplicant = true };
            _left = await party.LeaveWorldAsync(budget.Token) && await ConfirmAsync(true, 1, budget.Token);
        }
        catch (Exception ex)
        {
            Common.TaskControl.Logger.LogWarning(ex, "[罐子] 退队尚未确认，等待原游戏窗口的单人画面或进程退出");
        }
    }
}
