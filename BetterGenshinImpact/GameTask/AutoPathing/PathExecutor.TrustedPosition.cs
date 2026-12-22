using System;
using System.Diagnostics;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoHoeing.Multiplayer;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

public partial class PathExecutor
{
    private sealed class TrustedPositionRecoveryException : RetryException
    {
        public TrustedPositionRecoveryException() : base("小地图可信定位恢复失败，按路线异常处理") { }
    }

    private TrustedMiniMapPosition? _routePositionScope;
    internal Func<string?>? ResolvePositionRendezvousSyncId { get; set; }
    internal string? PositionRendezvousSyncId { get; private set; }
    // 战斗回点会另建 executor，不能用实例上的 MultiplayerCoordinator 判定该场景。
    internal TrustedMiniMapPosition? ReturnPositionScope { get; set; }

    private static async Task<bool> WaitForPathSyncAsync(MultiplayerCoordinator coordinator, string syncId, long progress, System.Threading.CancellationToken ct)
    {
        while (true)
        {
            try { return await coordinator.WaitForAllPlayers(syncId, ct, progress); }
            catch (PositionRendezvousRedirectException)
            {
                await HandleCollectiveSkipAsync(coordinator, false, progress, _ => Task.CompletedTask, ct);
            }
        }
    }

    private TrustedMiniMapPosition? GetRoutePositionScope(WaypointForTrack waypoint)
    {
        // 显式配置的大地图定位等特殊路径继续使用原有策略。
        if (MultiplayerCoordinator == null) return null;
        if (waypoint.Misidentification.HandlingMode != "previousDetectedPoint")
        {
            _routePositionScope = null;
            return null;
        }
        if (_routePositionScope?.Matches(waypoint) == true) return _routePositionScope;
        var key = $"{waypoint.MapName}|{waypoint.MapMatchMethod}";
        bool hasPrevious = _prePositionMapKey == key && TrustedMiniMapPosition.IsValid(prePosition);
        var last = _lastWaypoint;
        bool sameMap = last != null && last.MapName == waypoint.MapName && last.MapMatchMethod == waypoint.MapMatchMethod;
        var seed = hasPrevious ? prePosition
            : sameMap ? new Point2f((float)last!.X, (float)last.Y)
            : new Point2f((float)waypoint.X, (float)waypoint.Y);
        // 非传送线路首点没有真实位置参考，允许两张独立帧确认后建立初始锚点。
        return _routePositionScope = new TrustedMiniMapPosition(waypoint, seed, allowDistantInitial: !hasPrevious && !sameMap);
    }

    private void StopUntrustedMovement()
    {
        ReleaseContinuousForwardHandoff();
        if (_relayActionPoint is { MovementEnded: false } point)
        {
            point.TravelDistance.Invalidate();
            if ((point.ContinuousGroundMovement || point.LegacyVaresaStartupOwned) && (point.HurryInputBusy || point.RelayStartupActionOwned))
            {
                point.RequestHurryStop();
                point.StallCancelling = point.StallSuppressSprint = true;
            }
            ForgetVaresaDashAfterStop(point, _teapotRelay);
        }
        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
    }

    // 路线恢复与正常走路在同一主线程消费复苏/跳段，后台回点不参与消费。
    private async Task CheckMovementInterruptionAsync(bool isPoint)
    {
        await DrainContinuousForwardCleanupAsync();
        ct.ThrowIfCancellationRequested();
        if (!isPoint) return;
        if (_fightRevivalPoint != null && _multiplayerRevivalDetected != 0)
        {
            ReleaseContinuousForwardHandoff();
            await DrainContinuousForwardCleanupAsync();
            if (_relayActionPoint != null) await _relayActionPoint.StopRelayActionAsync(ct);
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            await RecoverFightRevivalAsync();
        }
        if (_fightRevivalPoint == null && TryConsumeRevivalSignal())
        {
            ReleaseContinuousForwardHandoff();
            await DrainContinuousForwardCleanupAsync();
            if (_relayActionPoint != null) await _relayActionPoint.StopRelayActionAsync(ct);
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            Logger.LogWarning("[联机] 走路中检测到复苏信号，跳过本段，前往七天神像回血");
            await TpStatueOfTheSeven(requireLoadingScreen: true, forceStatue: true);
            throw new RetryException("联机：走路中复苏，神像回血后跳到下一段汇合");
        }
        var skip = HandleCollectiveSkipAsync(MultiplayerCoordinator, CooperativeContext?.IsReplay == true,
            ComputeProgress(CurWaypoints.Item1, CurWaypoint.Item1), async request =>
            {
                ReleaseContinuousForwardHandoff();
                await DrainContinuousForwardCleanupAsync();
                if (_relayActionPoint != null) await _relayActionPoint.StopRelayActionAsync(ct);
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                Logger.LogWarning("[联机] 走路中收到集体跳段请求，skipId={SkipId}, target={Target}，前往七天神像回血",
                    request.SkipId, request.TargetProgress);
                await TpStatueOfTheSeven(requireLoadingScreen: true);
            }, ct);
        // 已到目标的跳段回执也可能真实等待服务端，不能带着跨点 W 等响应。
        if (!skip.IsCompletedSuccessfully) ReleaseContinuousForwardHandoff();
        await DrainContinuousForwardCleanupAsync();
        await skip;
    }

    internal static async Task<Point2f> RetryTrustedMovementAsync(bool isPoint, Func<long> elapsedMilliseconds,
        Func<Task<Point2f>> tryRead, bool isPostFightReturn = false)
    {
        int budgetMs = isPoint ? 20000 : 10000;
        for (int attempt = 0; elapsedMilliseconds() < budgetMs && (isPoint || isPostFightReturn || attempt < 3); attempt++)
        {
            var position = await tryRead();
            if (position != default) return position;
        }
        return default;
    }

    // 传送后纯转向、输出日志都不会移动人物。脚本点可借用一次，执行脚本或其他动作前即失效。
    internal static Point2f TakeTeleportOrientationOrigin(ref Point2f origin, Waypoint point)
    {
        if (origin == default) return default;
        bool orientation = point.Type == WaypointType.Orientation.Code;
        if (orientation && (string.IsNullOrEmpty(point.Action) || point.Action == ActionEnum.LogOutput.Code))
            return origin;

        var current = origin;
        origin = default;
        return orientation && point.Action == ActionEnum.CombatScript.Code ? current : default;
    }

    private async Task<(Point2f point, int additionalTimeInMs)> ReadTrustedMovementAsync(
        TrustedMiniMapPosition scope, ImageRegion frame, WaypointForTrack waypoint, bool isPoint,
        Action<Point2f>? observePickupPosition, Point2f teleportOrigin = default, Action<bool>? observeMatch = null)
    {
        var elapsed = Stopwatch.StartNew();
        await CheckMovementInterruptionAsync(isPoint);
        // 首帧局部异常先停步；全局补救必须使用停步后新截图，不能采纳移动中拍下的旧画面。
        var position = scope.Read(frame, StopUntrustedMovement, allowGlobal: false, token: ct);
        await CheckMovementInterruptionAsync(isPoint);
        if (position != default)
        {
            observeMatch?.Invoke(true);
            Observe(position);
            return (position, 0);
        }
        observeMatch?.Invoke(false);

        // 只给原地转向计算角度，不进入 Observe，也不把传送坐标当成小地图实测结果。
        if (TrustedMiniMapPosition.IsValid(teleportOrigin) && teleportOrigin == prePosition
            && _prePositionMapKey == $"{waypoint.MapName}|{waypoint.MapMatchMethod}"
            && !GetPositionAndTimeSuspendFlag && Bv.IsInMainUi(frame))
        {
            Logger.LogDebug("[联机][小地图] 传送后原地转向未定位，使用本次传送点 ({X:F1},{Y:F1}) 计算朝向",
                teleportOrigin.X, teleportOrigin.Y);
            return (teleportOrigin, 0);
        }

        // 保留可信锚点；不将旧坐标当作当前位置，不在循环内自动重新按 W。
        ReleaseContinuousForwardHandoff();
        await DrainContinuousForwardCleanupAsync();
        // 接力角色可能正在异步长 E/右键，停步重定位前收回动作所有权。
        if (_relayActionPoint is { } hurryPoint && hurryPoint.ControlsHurryInput)
            await hurryPoint.StopRelayActionAsync(ct);
        observePickupPosition?.Invoke(default);
        Logger.LogDebug("[联机][小地图] 定位不可用，停止移动，在参考点 ({X:F1},{Y:F1}) 附近恢复",
            scope.Anchor.X, scope.Anchor.Y);
        if (isPoint && !Bv.IsInMainUi(frame)) await ResolveAnomalies(frame);
        // 正常路线和战后回点按时间窗口恢复，战斗中回点仍沿用原三次/10秒预算。
        var recovery = isPoint || scope.IsPostFightReturn ? Stopwatch.StartNew() : elapsed;
        if (scope.IsPostFightReturn)
            Logger.LogDebug("[联机][小地图] 战后回点首帧失识：{Reason}", scope.LastFailureReason);
        position = await RetryTrustedMovementAsync(isPoint, () => recovery.ElapsedMilliseconds, async () =>
        {
            await CheckMovementInterruptionAsync(isPoint);
            await Delay(100, ct);
            using var fresh = CaptureToRectArea();
            EndJudgment(fresh);
            var candidate = scope.Read(fresh, StopUntrustedMovement, token: ct);
            await CheckMovementInterruptionAsync(isPoint);
            if (scope.IsPostFightReturn && candidate == default)
                Logger.LogDebug("[联机][小地图] 战后回点重试：{Reason}", scope.LastFailureReason);
            return candidate;
        }, scope.IsPostFightReturn);
        if (position != default)
        {
            Observe(position);
            Logger.LogInformation("[联机][小地图] 重新定位成功 ({X:F1},{Y:F1})，耗时 {Ms}ms", position.X, position.Y, elapsed.ElapsedMilliseconds);
            return (position, (int)elapsed.ElapsedMilliseconds);
        }

        StopUntrustedMovement();
        if (scope.IsPostFightReturn)
        {
            scope.RecoveryExhausted = true;
            Logger.LogWarning("[联机][小地图] 战后回点恢复预算耗尽，停止剩余回点移动：{Reason}", scope.LastFailureReason);
        }
        Logger.LogWarning("[联机][小地图] 定位恢复失败，结束本轮移动（路线={IsPoint}）", isPoint);
        if (isPoint)
        {
            if ((pathExecutorSuspend.CheckAndResetSuspendPoint() || GetPositionAndTimeSuspendFlag) && HasNoPendingMovementRevival())
            {
                GetPositionAndTimeSuspendFlag = false;
                throw new RetryNoCountException("可能暂停导致路径过远，重试一次此路线！");
            }
            if (await TryRecoverPathEnvironmentAsync(ct))
                throw new RetryNoCountException("环境恢复后重试当前路线段，不消耗重试次数");
            // HandledException 会被路线层视为正常结束，不能用于定位失败。
            throw new TrustedPositionRecoveryException();
        }
        return (default, (int)elapsed.ElapsedMilliseconds);

        void Observe(Point2f accepted)
        {
            var distance = Navigation.GetDistance(waypoint, accepted);
            observePickupPosition?.Invoke(distance <= 500 ? accepted : default);
            if (isPoint && distance <= 500)
            {
                prePosition = accepted;
                _prePositionUpdateTime = DateTime.UtcNow;
                _prePositionMapKey = $"{waypoint.MapName}|{waypoint.MapMatchMethod}";
            }
        }
    }
}
