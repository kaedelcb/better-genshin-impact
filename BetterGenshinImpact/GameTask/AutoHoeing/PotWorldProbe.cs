using System;
using System.Diagnostics;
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

namespace BetterGenshinImpact.GameTask.AutoHoeing;

/// <summary>只认本轮游戏窗口。作业退出后只能读新画面，不能凭旧回执再按 F2。</summary>
internal sealed class PotWorldProbe(GameRuntime runtime)
{
    internal readonly record struct Hud(bool Multiplayer, bool Host, int Count, long? FrameId);
    private volatile bool _left;
    private bool _accountChanged;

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
        if (runtime.Window is Win32GameWindow window && !window.IsAlive)
        {
            // 解绑截图器并不等于进程退出。只有原进程已消失才不再等待 HUD。
            try
            {
                using var process = Process.GetProcessById(window.ProcessId);
                if (process.HasExited) return true;
            }
            catch (ArgumentException) { return true; }
            catch (Exception ex) { Common.TaskControl.Logger.LogDebug(ex, "[罐子] 尚无法确认原游戏进程退出"); }
        }
        if (!Current && runtime.Window is Win32GameWindow original && TaskContext.Instance().Runtime is { } rebound
            && rebound.Window is Win32GameWindow current && original.ProcessId == current.ProcessId)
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
