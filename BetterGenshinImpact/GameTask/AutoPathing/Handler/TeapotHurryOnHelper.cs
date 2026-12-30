using BetterGenshinImpact.Core.Input;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.Core.Simulator;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using ActionEnum = BetterGenshinImpact.GameTask.AutoPathing.Model.Enum.ActionEnum;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 茶包版赶路逻辑（UseNewHurrySystem == false 时启用）。
/// 原内联在 PathExecutor.MoveTo 的 else 分支（约 600 行），逐字节抽离至此，行为不变。
/// 公版赶路（SkillBoostHelper.cs / TryHurryOnAsync）与本文件平行、互不影响。
/// </summary>
public partial class PathExecutor
{
    /// <summary>
    /// 茶包版赶路跨帧状态。原为 MoveTo 的局部变量，抽离后需跨帧保持 + 供 fire-and-forget 后台任务回写，
    /// 故收进本对象（由 MoveTo 每次进入时 new 一个，与公版 HurryOnState 平行独立）。
    /// </summary>
    internal sealed class TeapotHurryOnState : IAsyncDisposable
    {
        // 单机玛薇卡和受控接力保留异步转向，同一时间只允许一批动作；离开路点前收回输入所有权。
        public Task SoloAction = Task.CompletedTask;
        public bool RelayStartupActionOwned { get; private set; }
        // 地面上车和短 E 的后台任务只共享实际施放记录，不共享路点、方向或跳飞计时。
        private sealed class StartupEvidence
        {
            internal bool ActivationObserved;
            internal long ActivationTick;
            internal MavuikaBoardResult? BoardResult;
            internal DateTime FirstPressAt;
            internal int XilonenSprint;
        }
        private StartupEvidence _evidence = new();
        public bool MavuikaActivationObserved { get => _evidence.ActivationObserved; set => _evidence.ActivationObserved = value; }
        public long MavuikaActivationTick { get => _evidence.ActivationTick; set => _evidence.ActivationTick = value; }
        public MavuikaBoardResult? MavuikaStartupResult { get => _evidence.BoardResult; set => _evidence.BoardResult = value; }
        public DateTime MavuikaFirstPressAt { get => _evidence.FirstPressAt; set => _evidence.FirstPressAt = value; }
        public string? GroundStartupRole;
        // 原路线飞行的上车、起跳及飞行计时属于同一动作，不让普通滑翔抢占空格。
        public bool MavuikaRouteFlightOwned;
        public bool MavuikaRouteFlightBusy => MavuikaRouteFlightOwned && !SoloAction.IsCompleted;
        public bool MavuikaJumpOwned;
        public bool MavuikaJumpBusy => MavuikaJumpOwned && !SoloAction.IsCompleted;
        private long _jumpSettlesAt;
        public void MarkMavuikaJump(long tick) => Volatile.Write(ref _jumpSettlesAt, tick + 150);
        public bool MavuikaJumpSettling(long frameTick) => frameTick < Volatile.Read(ref _jumpSettlesAt);
        private long _holdSpaceFrame = long.MinValue;
        public void HoldMavuikaSpace(long frameTick) => _holdSpaceFrame = frameTick;
        public bool HoldingMavuikaSpace(long frameTick) => _holdSpaceFrame == frameTick &&
            ContinuousTravelDecisions.FreshArrivalFrame(frameTick, Environment.TickCount64);
        private string? _flightStopReason;

        // 按本次动作入口的距离锁定原时间档；上车后的实时测距只负责安全检查。
        public int PlanMavuikaRouteFlight(double initialDistance, bool requested, bool owned)
        {
            if (owned) MavuikaRouteFlightOwned = requested;
            return requested ? MwkFlyJumpDecisions.RouteFlightTime(initialDistance) : 0;
        }

        public string? FlightStopReason => _flightStopReason;
        public TeapotTravelStopState TravelStop { get; private set; } = new();
        public bool TravelStopRequested;
        public bool TravelStopReady;
        // 水中或技能图标失识时只允许普通导航，不视为已落地或技能已退出。
        public bool OrdinaryMoveOnly;
        public void ResumeOrdinaryMovement()
        {
            OrdinaryMoveOnly = TravelStopRequested = true;
            TravelStop.NavigationOwnsForward = false;
            PendingGroundSwitch = null;
            HurryOnLogo = false;
            SuppressOrdinarySprint();
            TravelStop.StopWalking();
            ConfirmTravelStopped();
        }
        public void EndOrdinaryMovement()
        {
            OrdinaryMoveOnly = TravelStopRequested = false;
            TravelStop = new TeapotTravelStopState();
        }
        public TeapotApproachAction ApproachAction { get; private set; }
        public bool AwaitingApproachTurn { get; private set; }
        // 异常停车后先用新定位原地转向，禁止单机循环提前补 W。
        public bool ReviewingDuringNavigation => TravelStopRequested && !TravelStopReady && TravelStop.NavigationOwnsForward;
        public bool NeedsArrivalReview => !TravelStopReady && !ReviewingDuringNavigation && !OrdinaryMoveOnly;
        public bool CanResumeForward => !StallMovementPaused && !AwaitingApproachTurn && (!TravelStopRequested || TravelStopReady || ReviewingDuringNavigation);

        private double? _approachRadius;
        public double StopDistance => _approachRadius ?? (HurryOnLogo ? 4 : 6);
        public void BeginApproachStop(TeapotApproachAction action, double radius)
        {
            bool reviewing = ReviewingDuringNavigation;
            ApproachAction = action;
            TravelStop.NavigationOwnsForward = false;
            if (reviewing) ResumeOrdinaryMovement();
            _approachRadius = radius;
            AwaitingApproachTurn = true;
            TravelStopRequested = true;
            HurryOnLogo = false;
            SuppressOrdinarySprint();
            TravelDistance.Invalidate();
            RequestHurryStop();
        }

        public void FinishApproachTurn() => AwaitingApproachTurn = false;

        public bool TryStartRelayStartupAction(Func<CancellationToken, Task> action, CancellationToken parent)
        {
            parent.ThrowIfCancellationRequested();
            if ((!RelayManaged && !StallManaged) || RelayStartupActionOwned || !SoloAction.IsCompletedSuccessfully) return false;
            RelayStartupActionOwned = true;
            SuppressOrdinarySprint();
            // 立即启动异步动作，到首次等待时将控制权还给当前寻路循环。
            SoloAction = action(RelayToken(parent));
            return true;
        }
        public TeapotTravelDistance TravelDistance { get; private set; } = new();
        public bool LegacyGroundApproaching;
        public bool LegacyApproachStopping;
        public long MavuikaApproachLandingTick;
        public ref int LegacyXilonenSprintRequest => ref _evidence.XilonenSprint;
        public bool SoloMavuika;
        public bool ManagedMavuika;
        public bool ControlsHurryInput => RelayManaged || StallManaged || ManagedMavuika;
        public bool SkipSoloHurry;
        public bool RefreshFrame;
        // 接力时仍复用玛薇卡原有动作，但子任务必须在切人/路点退出前结束。
        public bool RelayManaged;
        // 旧单角色地面赶路仍走原动作分支，只纳入脱困时可收回的输入所有权。
        public bool StallManaged;
        public VaresaHurryState LegacyVaresa = new(); // 旧单角色的实际施放证据，可交给紧邻的持续疾冲路段。
        public int LegacyVaresaMissingFrames;
        public DateTime LegacyHurrySwitchAfter;
        public Avatar? PendingGroundSwitch;
        private bool _retriedMavuikaSwitch;
        public DateTime GroundSwitchRetryAfter(string name, DateTime now)
        {
            if (name != "玛薇卡" || _retriedMavuikaSwitch) return now.AddSeconds(3);
            _retriedMavuikaSwitch = true;
            return now; // 仍受切人间隔、实时距离和候选技能状态约束。
        }
        public long SwitchFrameTick;
        public bool KeepForwardOnDispose;
        public bool KeepStartupOnDispose;
        public bool ContinuousGroundMovement;
        public ContinuousGroundRoute.Span? GroundRoute;
        public ContinuousGroundRoute.Span? MavuikaRoute;
        public ContinuousGroundRoute.Span? RouteFor(string? role) => role == "玛薇卡" ? MavuikaRoute : GroundRoute;
        public bool DirectFight => GroundRoute?.End == ContinuousGroundRoute.Boundary.Fight && GroundRoute.Value.Points == 0;
        public bool WaitAtArrival => GroundRoute?.End == ContinuousGroundRoute.Boundary.Wait && GroundRoute.Value.Points == 0;
        public bool CarryWalk; // 普通慢走只继承上一段的出战和技能状态，不发起新的赶路动作。
        public Waypoint? MavuikaBridgeTarget;
        public Waypoint? WalkBridgeTarget;
        public bool Bridges(Waypoint? next, string? role) => next != null &&
            (ReferenceEquals(next, MavuikaBridgeTarget) && role == "玛薇卡" ||
             ReferenceEquals(next, WalkBridgeTarget) && TeapotRelayDecisions.Supported(role));
        public bool MovementEnded { get; private set; }
        public CancellationToken MovementToken;
        // 只允许纯地面启动迁移；跳飞、路线起落和脱困动作始终在原路点结束。
        public bool LegacyVaresaStartupOwned => RelayStartupActionOwned && !RelayManaged && StallManaged;
        public bool CanTransferStartup => (RelayStartupActionOwned || GroundStartupRole != null) && MovementAction.IsCompletedSuccessfully &&
            !SoloAction.IsFaulted && !SoloAction.IsCanceled && !_stopRequested;

        public void TransferStartupTo(TeapotHurryOnState next)
        {
            bool sameOwnerKind = RelayManaged ? next.RelayManaged : next.StallManaged && !next.RelayManaged;
            if (!CanTransferStartup || !sameOwnerKind || next._relayStop != null)
                throw new InvalidOperationException("连续赶路启动动作所有权不匹配");
            next._relayStop = _relayStop;
            next.SoloAction = SoloAction;
            // 仅连续交接明确授权的启动动作接手测距发布对象，旧路点采样已在 Dispose 中作废。
            next.TravelDistance = TravelDistance;
            next.RelayStartupActionOwned = RelayStartupActionOwned;
            next.GroundStartupRole = GroundStartupRole;
            next._evidence = _evidence;
            next.IceStartup = IceStartup;
            IceStartup = null;
            next.SuppressOrdinarySprint();
            _relayStop = null;
            SoloAction = Task.CompletedTask;
            GroundStartupRole = null;
            RelayStartupActionOwned = KeepStartupOnDispose = KeepForwardOnDispose = false;
        }
        public Task MovementAction = Task.CompletedTask;
        public bool ExitPulsePending { get; private set; }
        public bool HurryInputBusy => !SoloAction.IsCompleted || !MovementAction.IsCompleted;

        // 仅在本路点已收回启动动作后接管下车 E。主循环继续测距和转向，取消/离点仍统一回收。
        internal bool TryStartExitPulse(Func<CancellationToken, Task> press, CancellationToken parent)
        {
            parent.ThrowIfCancellationRequested();
            if (!ControlsHurryInput || !TravelStopRequested || !(TravelStop.Walking || ReviewingDuringNavigation) || ExitPulsePending ||
                !SoloAction.IsCompletedSuccessfully || !MovementAction.IsCompletedSuccessfully) return false;
            ExitPulsePending = true;
            MovementAction = press(RelayToken(parent));
            return true;
        }
        public bool StallCancelling;
        public bool StallSuppressSprint;
        public bool StallBlockedLastFrame;
        public long StallPauseUntil;
        // 途中受阻只退出本次技能，不能占用到点停车状态，否则离开障碍后整段都无法再赶路。
        public TeapotTravelStopState? StallExit { get; private set; }
        public bool StallMovementPaused => StallExit != null || Environment.TickCount64 < StallPauseUntil;
        public bool SkillTravelActive { get; private set; }
        private long? _ordinarySince;

        // 启动、实际赶路和退出确认独占卡死检测。原地禁用再次加速不妨碍徒步脱困。
        private long _skillInputUntil;
        public void MarkSkillInput() => Volatile.Write(ref _skillInputUntil, Environment.TickCount64 + 300);
        public bool SkillStarting => RelayStartupActionOwned || GroundStartupRole != null && !SoloAction.IsCompleted ||
            Environment.TickCount64 < Volatile.Read(ref _skillInputUntil);
        // 脱困把上车等待也视为赶路。停车只认上车序列自己的确认结果，避免按键组中途被收回。
        public bool BoardingMavuika => !SoloAction.IsCompleted && !MavuikaActivationObserved &&
            MavuikaFirstPressAt != default && MavuikaStartupResult == null;
        public bool StartingTravel => !SoloAction.IsCompleted && !MavuikaActivationObserved && (!SkillTravelActive || BoardingMavuika);
        public Task<bool>? IceStartup;
        public bool IceSkillStarting => IceStartup is { IsCompleted: false };
        public bool RelayDecisionLogged;
        public bool NeedsGroundExit(TeapotTravelDistance.GroundPlan plan, string role, double remaining, bool starting)
        {
            // 上车 E 已发，启动门槛不再用来取消确认。到点制动、精细操作和主动停止仍优先。
            if (plan.Ordinary && remaining > TeapotTravelStopState.BrakeRadius &&
                (role == "玛薇卡" && BoardingMavuika || role == TeapotRelayDecisions.Anastasya && IceSkillStarting)) return false;
            return plan.NeedsExit(remaining, starting);
        }
        public bool OwnsStallDetection => SkillTravelActive || SkillStarting ||
            StallCancelling || PendingStallAction != TeapotStallAction.None || StallMovementPaused;

        public void ObserveSkillTravel(bool? active, long frameTick, bool canConfirmGround)
        {
            if (active != false || !canConfirmGround)
            {
                _ordinarySince = null;
                if (active == true) SkillTravelActive = true;
                return;
            }
            // 自然结束时同样不因一帧漏检就交回普通寻路。
            _ordinarySince ??= frameTick;
            if (frameTick - _ordinarySince.Value >= 200) SkillTravelActive = false;
        }

        public void BeginStallExit(Point2f position)
        {
            PendingStallPosition = position;
            ResetRelayMotion();
            SuppressOrdinarySprint();
            StallSuppressSprint = true;
            StallExit = new TeapotTravelStopState();
        }

        // 附身打断的是技能赶路。撤销旧动作和停车计时，保留路线本身的前进控制。
        public async Task SuspendForPossessionAsync(CancellationToken token)
        {
            TravelDistance.Invalidate();
            await StopRelayActionAsync(token);
            token.ThrowIfCancellationRequested();
            ConfirmTravelStopped();
            ResetRelayMotion();
            PendingGroundSwitch = null;
            StallPauseUntil = 0;
            StallSuppressSprint = StallBlockedLastFrame = false;
            LegacyGroundApproaching = LegacyApproachStopping = SkipSoloHurry = false;
            RelayApproaching = RelayApproachSwitchAttempted = false;
            LegacyVaresa.Reset();
            LegacyVaresaMissingFrames = 0;
            TravelStop = new TeapotTravelStopState();
            TravelStopRequested = TravelStopReady = AwaitingApproachTurn = false;
            MavuikaTakeoffSent = GroundJumpSent = OrdinaryMoveOnly = false;
            _glidePresses = 0;
            _lastGlideFrame = long.MinValue;
            ApproachAction = TeapotApproachAction.None;
            _approachRadius = null;
        }

        public void ConfirmTravelStopped()
        {
            PendingStallAction = TeapotStallAction.None;
            StallCancelling = false;
            SkillTravelActive = false;
            _ordinarySince = null;
            Volatile.Write(ref _skillInputUntil, 0);
            StallExit = null;
        }

        public TeapotStallAction PendingStallAction;
        public Point2f PendingStallPosition;
        public string? PendingStallAvatar;
        private bool _stopRequested;
        public TeapotCooldownProbe? RelayCdProbe;
        public bool RelayApproaching;
        public bool RelayApproachSwitchAttempted;
        public WaypointForTrack? RelayWaypoint;

        // 普通右键冲刺许可独立于 HurryOnLogo/RelayApproaching（后者只阻止再次启动特殊赶路）。
        public bool OrdinarySprintAfterTravel;
        public bool OrdinarySprintResumeLogged;
        public void RestoreOrdinarySprint()
        {
            if (!SprintMouseLogo || !OrdinarySprintAfterTravel) OrdinarySprintResumeLogged = false;
            SprintMouseLogo = true;
            OrdinarySprintAfterTravel = true;
        }
        public void SuppressOrdinarySprint()
        {
            SprintMouseLogo = false;
            OrdinarySprintAfterTravel = OrdinarySprintResumeLogged = false;
        }

        public void ResetRelayMotion()
        {
            HurryOnLogo = SprintMouseLogo = TrackingLogo = Mwktiao = true;
            OrdinarySprintAfterTravel = OrdinarySprintResumeLogged = false;
            HurryOnIn = IsFlyingMwk = IsFlyingIn = MwktiaoIn = MavuikaFlightNeedsFinish = false;
            MavikaFlyCount = RunCount = ContinueHurryOn = IsClimbLogo = NextistanceCount = 0;
            LastElementalSkillTime = DateTime.MinValue;
        }

        public string? RelayOriginalMove;
        private CancellationTokenSource? _relayStop;
        public CancellationToken RelayToken(CancellationToken parent) =>
            (_relayStop ??= CancellationTokenSource.CreateLinkedTokenSource(parent)).Token;

        // 脱困只请求取消，不在寻路帧中等待后台动作；完成后由下一帧收尾。
        public void RequestHurryStop()
        {
            if (_relayStop == null || !HurryInputBusy) return;
            _stopRequested = true;
            _relayStop.Cancel();
        }

        public async Task StopRelayActionAsync(CancellationToken parent, bool discardCooldownProbe = true, string? flightStopReason = null)
        {
            if (!ControlsHurryInput) return;
            // 自然结束的失败试放可保留同一出战位的施放前读数；切人/退出/取消始终废弃。
            if (discardCooldownProbe || !SoloAction.IsCompletedSuccessfully || HurryInputBusy) RelayCdProbe?.Invalidate();
            if (_relayStop == null) return;
            if (MavuikaRouteFlightBusy && !_stopRequested) _flightStopReason = flightStopReason;
            RequestHurryStop();
            var actions = Task.WhenAll(SoloAction, MovementAction);
            try { await actions; }
            catch (Exception ex) when (_stopRequested && !parent.IsCancellationRequested &&
                ex is (OperationCanceledException or NormalEndException) &&
                (actions.Exception == null || actions.Exception.Flatten().InnerExceptions.All(e => e is OperationCanceledException or NormalEndException))) { }
            finally
            {
                _relayStop.Dispose();
                _relayStop = null;
                SoloAction = MovementAction = Task.CompletedTask;
                ExitPulsePending = false;
                _stopRequested = false;
                RelayStartupActionOwned = false;
                GroundStartupRole = null;
                IceStartup = null;
                MavuikaActivationObserved = false;
                MavuikaStartupResult = null;
                MavuikaFirstPressAt = default;
                MavuikaRouteFlightOwned = MavuikaJumpOwned = false;
                _flightStopReason = null;
                Interlocked.Exchange(ref LegacyXilonenSprintRequest, 0);
                if (RelayWaypoint != null && RelayOriginalMove != null) RelayWaypoint.MoveMode = RelayOriginalMove;
            }
        }

        public async ValueTask DisposeAsync()
        {
            MovementEnded = true;
            TravelDistance.Invalidate();
            bool keep = KeepForwardOnDispose && !MovementToken.IsCancellationRequested;
            // 可迁移的启动动作独立于当前路点，下一点接手同一 Task/CTS，不取消长 E 或末次 800ms 冲刺。
            if (keep && KeepStartupOnDispose && CanTransferStartup)
            {
                if (RelayWaypoint != null && RelayOriginalMove != null) RelayWaypoint.MoveMode = RelayOriginalMove;
                return;
            }
            bool transfer = false;
            try
            {
                if (ControlsHurryInput)
                {
                    var stop = StopRelayActionAsync(CancellationToken.None, discardCooldownProbe: !keep);
                    // 旧玛薇卡跳飞/脱困等动作不能带到下一路点；若取消没有在一帧内完成，先松 W，避免盲走等待。
                    if (keep && !stop.IsCompleted && await Task.WhenAny(stop, Task.Delay(100, MovementToken)) != stop)
                    {
                        keep = false;
                        InputHub.ReleaseRouteInput(() => InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp));
                    }
                    await stop;
                }
                else await SoloAction;
                if (keep && !MovementToken.IsCancellationRequested)
                {
                    InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                    InputHub.Foreground.SimulateAction(GIActions.ElementalSkill, KeyType.KeyUp);
                    transfer = true;
                }
            }
            finally { if (!transfer && (ControlsHurryInput || ContinuousGroundMovement || KeepForwardOnDispose)) InputHub.ReleaseAll(); }
        }
        public bool HurryOnLogo = true;
        public bool HurryOnIn = false;
        public bool SprintMouseLogo = true;
        public bool TrackingLogo = true;
        public int NextistanceCount = 0;
        public int MavikaFlyCount = 0;
        public int RunCount = 0;
        public int ContinueHurryOn = 0;
        public int IsClimbLogo = 0;
        public bool IsFlyingMwk = false;
        public bool MavuikaRouteHandled; // 每个飞行路点只接管一次，避免普通滑翔后再次启动摩托。
        // 接管不等于发出双跳。起跳前测距失败时仍由普通滑翔接手。
        public bool MavuikaTakeoffSent;
        public MwkFlyJumpDecisions.LandingEvidence FlightLanding { get; } = new();
        public bool GroundJumpSent;
        // JUMP 路点贴墙后仍需攀爬跳跃，等赶路交还按键再按空格。
        public bool CanSendRouteJump(MotionStatus motion, bool fresh) => fresh && !GroundJumpSent &&
            (motion == MotionStatus.Normal || motion == MotionStatus.Climb &&
                !HurryInputBusy && !TravelStopRequested && !OwnsStallDetection);
        private int _glidePresses;
        private double _glideStartDistance;
        private long _lastGlideFrame = long.MinValue;
        // 普通滑翔保留起跳和开翼。没有新的位移或状态变化时不能每帧重复整组。
        public bool TryOrdinaryGlide(double distance, long frameTick, bool normal)
        {
            if (frameTick <= _lastGlideFrame || !double.IsFinite(distance)) return false;
            _lastGlideFrame = frameTick;
            if (!normal)
            {
                _glidePresses = 0;
                return false;
            }
            if (_glidePresses >= 2 && distance >= _glideStartDistance - 2) return false;
            if (_glidePresses >= 2) _glidePresses = 0;
            if (_glidePresses == 0) _glideStartDistance = distance;
            _glidePresses++;
            return true;
        }
        public bool BlockOrdinaryGlideJump(long frameTick) => MavuikaRouteFlightBusy ||
            MavuikaJumpSettling(frameTick) || MavuikaTakeoffSent;
        public bool Relifed = false;
        public bool Mwktiao = true;
        public bool MwktiaoIn = false;
        public bool IsFlyingIn = false;
        public bool MavuikaFlightNeedsFinish;
        public DateTime LastElementalSkillTime = DateTime.MinValue;
    }

    /// <summary>
    /// 茶包版赶路后台任务（fire-and-forget）里切人/技能检测到复苏界面时，Avatar.TpForRecover 会在后台
    /// 完成去七天神像并抛 RetryException。后台任务无人等待，该异常原先被吞掉，主寻路不知道已去过神像，
    /// 继续按原目标寻路。这里暂存该异常，由主循环在下一帧/下一路点重新抛出，走原有重跑本线路流程。
    /// </summary>
    private RetryException? _pendingBackgroundRetry;

    /// <summary>后台任务暂存 RetryException（含被 .Result 包成 AggregateException 的情况）。返回是否已暂存。</summary>
    private bool TryStashBackgroundRetry(Exception ex)
    {
        var retry = ex as RetryException
                    ?? (ex as AggregateException)?.Flatten().InnerExceptions.OfType<RetryException>().FirstOrDefault();
        if (retry == null) return false;
        if (Interlocked.CompareExchange(ref _pendingBackgroundRetry, retry, null) == null)
        {
            Logger.LogWarning("自动赶路后台任务触发重试（{Msg}），交回主流程重跑本线路", retry.Message);
        }
        return true;
    }

    /// <summary>主流程调用：若后台赶路任务已暂存 RetryException，在主线程重新抛出。</summary>
    private void ThrowIfBackgroundRetryPending()
    {
        var retry = Interlocked.Exchange(ref _pendingBackgroundRetry, null);
        if (retry != null)
        {
            throw retry;
        }
    }

    // 在真正发送赶路按键前读取主寻路最新测距，不在后台争抢定位锁。
    private bool TryTravelDistance(TeapotHurryOnState point, string avatar, string action,
        double initialDistance, double minimum, out double distance, bool logAllowed = false)
    {
        long now = Environment.TickCount64;
        bool allowed = point.TravelDistance.TryRead(now, minimum, out var sample, out var reason);
        distance = sample?.Distance ?? double.NaN;
        if (!allowed || logAllowed)
            Logger.LogDebug("[赶路距离] {Avatar} {Action} {Decision}，初始距离 {Initial:F1}，最新距离 {Current:F1}，阈值 {Minimum:F1}，帧龄 {Age}ms，{Reason}",
                avatar, action, allowed ? "允许" : "跳过", initialDistance, distance, minimum,
                sample == null ? -1 : now - sample.FrameTick, reason);
        return allowed;
    }

    private static async Task<TeapotMavuikaIcon> ReadMavuikaTravelIconAsync(Avatar avatar, ImageRegion frame,
        bool awaitingConfirmation, CancellationToken token)
    {
        var icon = ReadTeapotMavuikaIcon(frame);
        if (TeapotMavuikaRideState.NeedsSkillCooldownCheck(icon, awaitingConfirmation) &&
            await AutoFightSkill.ReadActiveAvatarSkillAsync(Logger, avatar, false, 1, token, frame))
            return TeapotMavuikaIcon.Cooldown;
        return icon;
    }

    private static MwkFlyJumpDecisions.FlightCue ReadMavuikaFlightCue(ImageRegion frame, Avatar avatar) =>
        ReadMavuikaFlightCue(frame, avatar, out _);

    private static MwkFlyJumpDecisions.FlightCue ReadMavuikaFlightCue(ImageRegion frame, Avatar avatar,
        out (bool Riding, bool SpaceKey, bool WhitePoint, Vec3b Pixel)? sample)
    {
        sample = null;
        if (frame.Width <= 1584 || frame.Height <= 1028 || !Bv.IsInMainUi(frame) || IsPossessed(frame) ||
            !avatar.IsActive(frame) || SwimmingConfirm(frame)) return MwkFlyJumpDecisions.FlightCue.Unknown;
        var motion = Bv.GetMotionStatus(frame);
        if (motion == MotionStatus.Climb) return MwkFlyJumpDecisions.FlightCue.Unknown;
        var pixel = frame.SrcMat.At<Vec3b>(1028, 1584);
        bool riding = ReadTeapotMavuikaIcon(frame) == TeapotMavuikaIcon.Riding;
        bool spaceKey = motion == MotionStatus.Fly;
        sample = (riding, spaceKey, MwkFlyJumpDecisions.IsWhitePoint(pixel.Item0, pixel.Item1, pixel.Item2), pixel);
        return MwkFlyJumpDecisions.ClassifyFlightCue(riding, spaceKey, pixel.Item0, pixel.Item1, pixel.Item2);
    }

    private static Task<long> SendMavuikaTakeoffAsync(TeapotHurryOnState point, CancellationToken token) =>
        SendMavuikaTakeoffAsync(point, token, Delay, Logger);

    internal static async Task<long> SendMavuikaTakeoffAsync(TeapotHurryOnState point, CancellationToken token,
        Func<int, CancellationToken, Task> delay, ILogger logger)
    {
        var binding = GIActions.Jump.ToActionKey();
        if (binding is KeyId.None or KeyId.Unknown) throw new InvalidOperationException("玛薇卡双跳缺少有效的跳跃键绑定");
        var key = binding.ToVK();
        var ticks = new (long? Down, long? Up)[2];
        // 仅接管双跳键。取消时由输入作用域释放已按下的键，保留主循环持有的前进键。
        using var input = InputHub.BeginOperation(token);
        var keyboard = InputHub.Foreground.Keyboard;
        try
        {
            await MwkFlyJumpDecisions.RunRouteTakeoffAsync(press =>
            {
                keyboard.KeyDown(key);
                ticks[press - 1].Down = Environment.TickCount64;
            }, press =>
            {
                if (input.EffectiveToken.IsCancellationRequested) return; // 取消回调已接管松键。
                keyboard.KeyUp(key);
                long released = Environment.TickCount64;
                ticks[press - 1].Up = released;
                point.MarkMavuikaJump(released);
            }, delay, token);
        }
        finally
        {
            for (int i = 0; i < ticks.Length; i++)
            {
                var (down, up) = ticks[i];
                if (down.HasValue)
                    logger.LogInformation("自动赶路：玛薇卡双跳第 {Press} 下，键 {Key}，按下返回 {Down} ms，松开返回 {Up} ms，持续 {Held} ms",
                        i + 1, key, down, up, up - down);
            }
        }
        return ticks[1].Down!.Value - ticks[0].Down!.Value;
    }

    private async Task RunMavuikaRouteFlightAsync(TeapotHurryOnState point, Avatar avatar, WaypointForTrack waypoint,
        int plannedMs, double initialDistance, CancellationToken token)
    {
        // 调用方已确认骑乘。仅在整组起跳前核对余程，两次空格之间不识图。
        point.MavuikaRouteHandled = true;
        var cue = MwkFlyJumpDecisions.FlightCue.Unknown;
        if (!TryTravelDistance(point, avatar.Name, "路线飞行起跳", initialDistance, 10, out var distance, true))
        {
            Logger.LogDebug("自动赶路：玛薇卡未启动路线双跳，余程不足或定位无效，交回普通滑翔");
            return;
        }

        long jumpInterval = await SendMavuikaTakeoffAsync(point, token);
        point.MavuikaTakeoffSent = true;
        long started = Environment.TickCount64;
        point.IsFlyingMwk = point.IsFlyingIn = point.MavuikaFlightNeedsFinish = true;
        string reason = "异常中断";
        try
        {
            // 双跳完成立即允许原有飞行冲刺，不要求识图通过才放行。
            waypoint.MoveMode = MoveModeEnum.Dash.Code;
            Logger.LogInformation("自动赶路：玛薇卡路线双跳已发送，间隔 {Interval} ms，计划 {Planned} ms，初始距离 {Initial:F1}，起飞测距 {Current:F1}",
                jumpInterval, plannedMs, initialDistance, distance);
            var monitor = new MwkFlyJumpDecisions.FlightMonitor(null);
            int controlMs = MwkFlyJumpDecisions.FlightControlDuration(plannedMs, TakeoffGracePeriod + DetectInterval);
            int nextCheck = 300; // 起飞复核只读新画面，不发第三跳，也不提前释放控制权。
            while (true)
            {
                int due = Math.Min(nextCheck, controlMs);
                long remaining = due - (Environment.TickCount64 - started);
                if (remaining > 0) await Delay((int)remaining, token);
                token.ThrowIfCancellationRequested();
                bool expired = Environment.TickCount64 - started >= controlMs;
                long? identity = null;
                (bool Riding, bool SpaceKey, bool WhitePoint, Vec3b Pixel)? sample = null;
                try
                {
                    using var frame = CaptureToRectArea();
                    identity = frame.CaptureFrameIdentity;
                    cue = ReadMavuikaFlightCue(frame, avatar, out sample);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or NormalEndException))
                {
                    cue = MwkFlyJumpDecisions.FlightCue.Unknown;
                    Logger.LogWarning(ex, "自动赶路：玛薇卡飞行画面不可用，不据此发送收尾跳跃");
                }
                token.ThrowIfCancellationRequested();
                if (cue is MwkFlyJumpDecisions.FlightCue.Motorcycle or MwkFlyJumpDecisions.FlightCue.Gliding)
                    point.FlightLanding.Observe(Environment.TickCount64, airborne: true, grounded: false);
                bool previouslyConfirmed = monitor.FlightConfirmed;
                var action = monitor.Observe(cue, identity, expired);
                Logger.LogDebug("自动赶路：玛薇卡飞行采样，耗时 {Elapsed}ms，画面 {Frame}，提示 {Cue}，处理 {Action}，下车箭头 {Riding}，空格图标 {SpaceKey}，白点 {WhitePoint}，BGR ({Blue},{Green},{Red})",
                    Environment.TickCount64 - started, identity, cue, action, sample?.Riding, sample?.SpaceKey, sample?.WhitePoint,
                    sample?.Pixel.Item0, sample?.Pixel.Item1, sample?.Pixel.Item2);
                if (nextCheck == 300 || !previouslyConfirmed && monitor.FlightConfirmed)
                    Logger.LogDebug("自动赶路：玛薇卡双跳后复核，耗时 {Elapsed} ms，提示 {Cue}，已确认摩托飞行 {Confirmed}",
                        Environment.TickCount64 - started, cue, monitor.FlightConfirmed);
                if (action == MwkFlyJumpDecisions.FlightAction.HandOff)
                {
                    reason = expired ? "计时结束，不补跳" : "连续三帧确认普通滑翔，交回路线";
                    break;
                }
                if (action == MwkFlyJumpDecisions.FlightAction.FinishJump)
                {
                    point.MavuikaFlightNeedsFinish = false;
                    if (!point.TravelDistance.TryRead(Environment.TickCount64, -1, out var latest, out _) ||
                        !MwkFlyJumpDecisions.CanFinishAtTimeout(latest!.Distance))
                    {
                        reason = $"计时结束，剩余距离 {latest?.Distance:F1} 或定位不可用，保留滑翔不补跳";
                        break;
                    }
                    InputHub.Foreground.SimulateAction(GIActions.Jump);
                    Logger.LogInformation("自动赶路：玛薇卡飞行计时收尾按空格，提示 {Cue}，剩余 {Distance:F1}", cue, latest.Distance);
                    point.MarkMavuikaJump(Environment.TickCount64);
                    reason = "计时结束，已发送收尾跳跃";
                    break;
                }
                nextCheck = nextCheck == 300 ? TakeoffGracePeriod + DetectInterval : (int)(Environment.TickCount64 - started) + DetectInterval;
            }
            point.MavuikaFlightNeedsFinish = false;
        }
        finally
        {
            waypoint.MoveMode = MoveModeEnum.Fly.Code;
            point.IsFlyingIn = point.IsFlyingMwk = point.HurryOnLogo = false;
            if (token.IsCancellationRequested) reason = ct.IsCancellationRequested ? "任务取消" : point.FlightStopReason ?? "动作取消";
            Logger.LogInformation("自动赶路：玛薇卡 FLY 计时结束，原因 {Reason}，计划 {PlannedMs} ms，实际耗时 {ElapsedMs} ms，初始距离 {Initial:F1}，起飞测距 {Current:F1}，最后提示 {Cue}",
                reason, plannedMs, Environment.TickCount64 - started, initialDistance, distance, cue);
        }
    }

    /// <summary>执行茶包版赶路一帧逻辑。返回 true 表示 MoveTo 主循环应 break（赶路靠近超时）。</summary>
    private async Task<bool> ExecuteTeapotHurryOnAsync(
        WaypointForTrack waypoint,
        Waypoint? nextWaypoint,
        double? nextDistance,
        double distance,
        Avatar avatar,
        ImageRegion screen2,
        int num,
        bool yellowBlood,
        bool skipOldHurry,
        bool? hurryOnBool,
        string nextAvatarIndexStop,
        TeapotHurryOnState st, long? frameTick = null, bool mavuikaRideProtected = false, TeapotMavuikaIcon? observedMavuika = null,
        TeapotMavuikaRideState? mavuikaRideState = null)
    {
                var soloMavuika = st.SoloMavuika;
                var ownedAction = st.ControlsHurryInput || soloMavuika;
                var startupDistance = PartyConfig.GetTeapotDistance(avatar.Name);

                // 以下为旧赶路系统逻辑（仅在 UseNewHurrySystem=false 时执行）
                // 普通地面路段与接力共用连续技能条件；其他飞行/攀爬等动作仍走原接近判断。
                bool continuousGroundPair = ContinuousTeapot && TeapotRelayDecisions.GroundTravel(waypoint.MoveMode) &&
                    nextWaypoint != null && ContinuousTravelDecisions.GroundMove(nextWaypoint.MoveMode);
                bool continuousApproach = continuousGroundPair
                    ? !TeapotRelayDecisions.CanContinue(PartyConfig.TravelMode, waypoint, nextWaypoint, nextDistance) || RelayTurnTooSharp(waypoint, nextWaypoint, avatar.Name)
                    : nextDistance < 25 || nextWaypoint?.Type == WaypointType.Target.Code || waypoint.Type == WaypointType.Target.Code ||
                      nextWaypoint?.Action == MoveModeEnum.Fly.Code || waypoint.Action == ActionEnum.CombatScript.Code;
                bool approachNow = TeapotTravelDistance.LegacyApproach(PartyConfig.TravelMode, distance,
                    !string.IsNullOrEmpty(nextWaypoint?.Action), avatar.Name, continuousApproach);
                bool fresh = st.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _);
                bool mavuikaOnField = avatar.Name == "玛薇卡" && avatar.IsActive(screen2);
                var mavuikaIcon = TeapotMavuikaIcon.Unknown;
                if (mavuikaOnField)
                    mavuikaIcon = observedMavuika ?? (st.SoloAction.IsCompleted
                        ? await ReadMavuikaTravelIconAsync(avatar, screen2,
                            _teapotSoloMavuikaRide.AwaitingBoardConfirmation(Environment.TickCount64), this.ct)
                        : ReadTeapotMavuikaIcon(screen2));
                if (!st.RelayManaged && avatar.Name == "玛薇卡")
                {
                    if (!mavuikaOnField)
                    {
                        // 动画/切换漏检不能撤销刚发出的上车 E 保护。
                        if (st.SoloAction.IsCompleted && !_teapotSoloMavuikaRide.AwaitingBoardConfirmation(Environment.TickCount64))
                            _teapotSoloMavuikaRide.Reset();
                    }
                    else if (st.SoloAction.IsCompletedSuccessfully)
                    {
                        if (st.MavuikaActivationObserved)
                        {
                            _teapotSoloMavuikaRide.Observe(TeapotMavuikaIcon.Riding, st.MavuikaActivationTick);
                            st.MavuikaActivationObserved = false;
                        }
                        if (frameTick is long tick && ContinuousTravelDecisions.FreshArrivalFrame(tick, Environment.TickCount64))
                        {
                            mavuikaIcon = _teapotSoloMavuikaRide.FilterTravelIcon(mavuikaIcon, tick);
                            _teapotSoloMavuikaRide.Observe(mavuikaIcon, tick);
                            _teapotSoloMavuikaRide.ConfirmCooldown(mavuikaIcon == TeapotMavuikaIcon.Cooldown, tick);
                            if (_teapotSoloMavuikaRide.PendingArrow)
                            {
                                st.HoldMavuikaSpace(tick);
                                return false;
                            }
                        }
                        else mavuikaIcon = TeapotMavuikaIcon.Unknown;
                    }
                    mavuikaRideState = _teapotSoloMavuikaRide;
                    mavuikaRideProtected |= _teapotSoloMavuikaRide.Active;
                }
                bool mavuikaRiding = mavuikaIcon == TeapotMavuikaIcon.Riding;
                if (mavuikaRideState?.AwaitingBoardConfirmation(Environment.TickCount64) == true)
                    mavuikaRideProtected = true;
                // 兼容连续路段内，维持已启动的摩托动作无需再满足启动距离。
                bool ridingNeedsBrake = st.RelayManaged
                    ? !TeapotRelayDecisions.CanContinue(PartyConfig.TravelMode, waypoint, nextWaypoint, nextDistance) || RelayTurnTooSharp(waypoint, nextWaypoint, avatar.Name)
                    : continuousApproach;
                double ridingApproachDistance = st.RelayManaged
                    ? ridingNeedsBrake ? TeapotRelayDecisions.ApproachDistance(PartyConfig.TravelMode, avatar.Name) : 0
                    : PartyConfig.TravelMode == "连续赶路" ? continuousApproach ? 40 : 0
                    : !string.IsNullOrEmpty(nextWaypoint?.Action) ? 30 : 25;
                bool groundMove = TeapotRelayDecisions.GroundTravel(waypoint.MoveMode);
                var plan = GroundPlan(st, waypoint, nextWaypoint, nextDistance, avatar.Name);
                bool routeFlightRequested = TeapotRelayDecisions.IsMavuikaRouteFlight(avatar.Name, waypoint.MoveMode, _MwkFly);
                if (groundMove) ridingApproachDistance = plan.LocalExitDistance;
                else if (st.Bridges(nextWaypoint, avatar.Name)) ridingApproachDistance = 0;
                double movementMinimum = avatar.Name == "玛薇卡"
                    ? TeapotRelayDecisions.MavuikaMovementMinimum(mavuikaRiding || mavuikaRideProtected, startupDistance, ridingApproachDistance, routeFlightRequested)
                    : startupDistance;

                // 地面玛薇卡与希诺宁的接近/退出不再排在后台动作完成之后，兼容连续路段仍延续技能。
                if (avatar.Name == "希诺宁" && ContinuousTeapot)
                    approachNow = TeapotRelayDecisions.Approaching(PartyConfig.TravelMode, waypoint, nextWaypoint, nextDistance, distance,
                        avatar.Name, startupDistance, RelayTurnTooSharp(waypoint, nextWaypoint, avatar.Name));
                if (groundMove) approachNow = st.NeedsGroundExit(plan, avatar.Name, distance, st.StartingTravel);
                else if (routeFlightRequested || st.Bridges(nextWaypoint, avatar.Name)) approachNow = false;
                if (!st.RelayManaged && st.StallManaged && (avatar.Name is "玛薇卡" or "希诺宁") && fresh && approachNow &&
                    !st.LegacyGroundApproaching && (!st.SoloAction.IsCompleted || !st.HurryOnLogo ||
                        avatar.IsActive(screen2) && IsTeapotTravelActiveByFrame(avatar, screen2)))
                {
                    st.LegacyGroundApproaching = true;
                    st.HurryOnLogo = false;
                    st.SuppressOrdinarySprint(); // 特殊移动状态先收回右键，退出后恢复原路线普通移动。
                    if (st.HurryInputBusy)
                    {
                        st.LegacyApproachStopping = true;
                        st.RequestHurryStop();
                    }
                    else InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                    Logger.LogDebug("[赶路距离] {Avatar} 进入接近区，剩余 {Distance:F1}，取消待执行赶路 {Pending}",
                        avatar.Name, distance, st.LegacyApproachStopping);
                }
                if (st.LegacyApproachStopping)
                {
                    if (st.HurryInputBusy) return false;
                    await st.StopRelayActionAsync(this.ct);
                    InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                    st.LegacyApproachStopping = false;
                    st.RefreshFrame = true; // 必须使用收尾后的画面确认是否仍在摩托上。
                    return false;
                }
                if (st.LegacyGroundApproaching)
                {
                    st.HurryOnLogo = false;
                    if (fresh && st.SoloAction.IsCompletedSuccessfully && st.MovementAction.IsCompletedSuccessfully)
                    {
                        if (avatar.IsActive(screen2) && IsTeapotTravelActiveByFrame(avatar, screen2)) st.SuppressOrdinarySprint();
                        else st.SprintMouseLogo = true;
                    }
                }
                if (ownedAction)
                {
                    if (st.SkipSoloHurry || st.HurryInputBusy) return false;
                    await st.SoloAction; // 传播本路点动作的取消/异常，不启动第二个输入者
                    await st.MovementAction;
                }
                if (waypoint.MoveMode == MoveModeEnum.Fly.Code && st.MavuikaRouteHandled) return false;
                var ct = st.ControlsHurryInput ? st.RelayToken(this.ct) : this.ct;
                Task<bool> ReadMavuikaSkillAsync(int probes) => AutoFightSkill.ReadActiveAvatarSkillAsync(Logger, avatar, false, probes, ct);

                if (!st.RelayManaged && !st.HurryOnLogo && st.TrackingLogo && fresh && approachNow)
                {
                    st.TrackingLogo = false;
                    if (avatar.IsActive(screen2))
                    {
                        if (avatar.Name == "玛薇卡")
                        {
                            if (mavuikaRiding)
                            {
                                st.HurryOnIn = true;
                                if (Bv.GetMotionStatus(screen2) != MotionStatus.Fly || !(screen2.SrcMat.At<Vec3b>(1028, 1584).Item0 == 255 && screen2.SrcMat.At<Vec3b>(1028, 1584).Item1 == 255 && screen2.SrcMat.At<Vec3b>(1028, 1584).Item2 == 255)
                                    || nextWaypoint?.Action != MoveModeEnum.Fly.Code || waypoint.Action != MoveModeEnum.Fly.Code)
                                {
                                    var isFlying = Bv.GetMotionStatus(screen2) == MotionStatus.Fly;
                                    // 仍在空中，等待真实落地后再确认切人/退出；不一次性消耗接近机会。
                                    if (isFlying && st.LegacyGroundApproaching)
                                    {
                                        st.TrackingLogo = true;
                                        // 自动跳飞已进入接近区时，按原下落攻击方式尽快落地；路线要求的飞行不抢断。
                                        long now = Environment.TickCount64;
                                        if (st.MwktiaoIn && nextWaypoint?.MoveMode != MoveModeEnum.Fly.Code &&
                                            now - st.MavuikaApproachLandingTick >= 1000)
                                        {
                                            ct.ThrowIfCancellationRequested();
                                            st.MavuikaApproachLandingTick = now;
                                            st.MavikaFlyCount = 0;
                                            InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                                            Logger.LogDebug("[赶路距离] 玛薇卡接近区自动跳飞收尾，剩余 {Distance:F1}，尝试落地", distance);
                                        }
                                    }
                                    else Logger.LogInformation("自动赶路：{t} 节点接近...-i {t2} {t3} {t4}", PartyConfig.TravelMode, nextAvatarIndexStop, waypoint.MoveMode, "onMoto");
                                    if (!isFlying && soloMavuika)
                                    {
                                        if (int.TryParse(nextAvatarIndexStop, out var index) && index >= 1 && index <= avatar.CombatScenes.AvatarCount)
                                            await EnsureSoloHurryAvatarAsync(avatar.CombatScenes.SelectAvatar(index), st, canSwitch: true);
                                        st.HurryOnIn = false;
                                        if (st.RefreshFrame) return false;
                                    }
                                    else if (!isFlying)
                                    {
                                        var approachAction = Task.Run(async () =>
                                        {
                                          try
                                          {
                                            ct.ThrowIfCancellationRequested();
                                            var switchedAvatar = await SwitchAvatar2(nextAvatarIndexStop, ct);
                                           if( switchedAvatar == null)
                                           {
                                               if (PathingConditionConfig.AutoEatCount < 3)
                                               {
                                                   PathingConditionConfig.AutoEatCount = 2;
                                               }
                                               st.Relifed = true;
                                           }
                                           else
                                           {
                                               st.Relifed = false;
                                           }
                                          }
                                          catch (Exception ex) when (TryStashBackgroundRetry(ex))
                                          {
                                              // 已暂存，由主循环重新抛出
                                          }
                                        }, ct);
                                        if (ownedAction) { st.SoloAction = approachAction; st.HurryOnIn = false; return false; }
                                    }
                                }
                            }
                        }
                        else if (avatar.Name == "希诺宁" && st.LegacyGroundApproaching)
                        {
                            if (IsTeapotTravelActiveByFrame(avatar, screen2))
                            {
                                if (Bv.GetMotionStatus(screen2) == MotionStatus.Normal)
                                    InputHub.Foreground.SimulateAction(GIActions.ElementalSkill); // 与连续/接力的滑轮退出方式一致。
                                else st.TrackingLogo = true;
                            }
                        }
                        else if (avatar.Name == "瓦雷莎")
                        {
                            if (await AutoFightSkill.AvatarSkillAsync(Logger, avatar, false, 2, ct))
                            {
                                InputHub.Foreground.SimulateAction(GIActions.MoveForward,KeyType.KeyUp);
                                await Delay(300, ct);
                            } 
                        }
                        else 
                        {
                            InputHub.Foreground.SimulateAction(GIActions.MoveForward,KeyType.KeyUp);
                        }
                    }

                    st.HurryOnIn = false;
                    if (!st.TrackingLogo && (nextDistance < 25 || distance < 20) && waypoint.MoveMode != MoveModeEnum.Climb.Code)
                    {
                        st.NextistanceCount ++;
                        if (st.NextistanceCount > 3)
                        {
                            Logger.LogWarning("赶路靠近超时-2");
                            return true;
                        }
                    }
                }
                
                //飞行模式下，判断状态并处理&&nextWaypoint?.MoveMode != MoveModeEnum.Fly.Code 
                if (waypoint.MoveMode == MoveModeEnum.Fly.Code && PartyConfig.TravelMode == "连续赶路"
                    || waypoint.Action == ActionEnum.StopFlying.Code || waypoint.MoveMode == MoveModeEnum.Dash.Code)
                {
                    if (distance > 4)
                    {
                        var isClimb = Bv.GetMotionStatus(screen2) == MotionStatus.Climb;
                        if (isClimb && !st.HurryOnLogo&& st.IsClimbLogo<2 && waypoint.MoveMode != MoveModeEnum.Climb.Code)
                        {
                            await Delay(1000, ct);
                            InputHub.Foreground.SimulateAction(GIActions.Drop);
                            await Delay(500, ct);
                            st.IsClimbLogo ++ ;
                        }
                    }
                } 

                // 自动赶路的特殊处理模式，防止异常情况
                if (!st.HurryOnLogo || st.MwktiaoIn)
                {
                    // if(mwktiaoIn) Logger.LogWarning("444444");
                    if (avatar.Name == "玛薇卡") //玛薇卡冲坡判断
                    {
                        var isOnMoto = mavuikaRiding;
                        
                        if ((isOnMoto && !st.IsFlyingMwk) || st.MwktiaoIn)
                        {
                        
                
                            
                            if (screen2.SrcMat.At<Vec3b>(1028, 1584).Item0 == 255 && screen2.SrcMat.At<Vec3b>(1028, 1584).Item1 == 255 && screen2.SrcMat.At<Vec3b>(1028, 1584).Item2 == 255 || isOnMoto)
                            {
                                st.MavikaFlyCount++;
                                
                                if (st.MavikaFlyCount > (st.MwktiaoIn?15:4) && avatar.IsActive(screen2))
                                {
                                    if (nextWaypoint?.MoveMode != MoveModeEnum.Fly.Code &&
                                        Bv.GetMotionStatus(screen2) == MotionStatus.Fly && _lastWaypoint?.MoveMode != MoveModeEnum.Fly.Code && waypoint.ActionParams is null)
                                    {
                                        Logger.LogWarning("测试:st.MavikaFlyCount1 {t}",st.MavikaFlyCount);
                                        InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                                    }

                                    else if (st.MwktiaoIn && isOnMoto && Bv.GetMotionStatus(screen2) == MotionStatus.Fly &&
                                        nextWaypoint?.MoveMode != MoveModeEnum.Fly.Code)
                                    {
                                        Logger.LogWarning("测试:st.MavikaFlyCount2 {t}",st.MavikaFlyCount);
                                        InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                                    }
                                    st.MavikaFlyCount = 0;
                                    st.MwktiaoIn = false;
                                    Logger.LogInformation("自动赶路：靠近节点切换 {t}...-h {t2}",nextAvatarIndexStop,waypoint.MoveMode);
                                } 
                            }
                        }
                    }
                    else if (avatar.Name == "瓦雷莎") //瓦雷莎冲刺判断
                    {
                        var lower = new Scalar(220, 150, 150);
                        var higher = new Scalar(230, 160, 180);
                        using var mask = OpenCvCommonHelper.Threshold(screen2.DeriveCrop(948, 410, 26, 30).SrcMat, lower,higher);
                        using var labels = new Mat();
                        using var stats = new Mat();
                        using var centroids = new Mat();

                        var numLabels = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids,
                            connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);
                        
                        if (numLabels > 3 && numLabels <40)
                        {
                            st.MavikaFlyCount++;
                            if (st.MavikaFlyCount > 2 && avatar.IsActive(screen2))
                            {
                                st.HurryOnLogo = true;
                                var landingAction = Task.Run(async () =>
                                {
                                    await Delay(1000, ct);
                                    using var region3 = CaptureToRectArea();
                                    if (!IsPossessed(region3) && avatar.IsActive(region3))
                                    {
                                        InputHub.Foreground.SimulateAction(GIActions.Jump);
                                        await Delay(100, ct);
                                        using var region4 = CaptureToRectArea();
                                        var isFlying = !IsPossessed(region4) && Bv.GetMotionStatus(region4) == MotionStatus.Fly;
                                        if (isFlying)
                                        {
                                            InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                                            Logger.LogInformation("自动赶路：{t} 下落攻击...","瓦蕾莎");  
                                        }
                                    }
                                    st.MavikaFlyCount = 0;
                                }, ct);
                                if (st.StallManaged) { st.SoloAction = landingAction; return false; }
                            }
                        }
                    }
                }
                
                //自动赶路
                bool startingGround = groundMove && plan.Span.HasValue && !mavuikaRiding && !mavuikaRideProtected;
                if (startingGround && !st.TravelDistance.TryStart(Environment.TickCount64, plan, avatar.Name, out _))
                {
                    if (!st.RelayManaged && !st.RelayDecisionLogged && st.TravelDistance.TryRead(Environment.TickCount64, -1, out var sample, out _))
                    {
                        st.RelayDecisionLogged = true;
                        Logger.LogDebug("连续赶路：{Role} 本点不启动，余程 {Distance:F1}，累计 {Total:F1}，启动需超过 {Minimum:F1}，边界 {Reason}",
                            avatar.Name, distance, plan.Remaining(distance), plan.StartMinimum(avatar.Name, sample!.ClosingSpeed), plan.Span?.End);
                    }
                    return false;
                }
                if (groundMove && !st.RelayManaged && !mavuikaRiding && !mavuikaRideProtected && plan.StartConflictsWithExit(distance)) return false;
                if (!skipOldHurry && st.HurryOnLogo && !st.LegacyGroundApproaching && !yellowBlood && !string.IsNullOrEmpty(_hurryOnAvatar) &&
                    (startingGround || distance > movementMinimum) && (hurryOnBool == true || routeFlightRequested && mavuikaRiding) &&
                    !(st.StallManaged && PathingGadgetDue) &&
                    st.TravelDistance.TryRead(Environment.TickCount64, startingGround ? -1 : movementMinimum, out _, out _))
                {
                    //判断是否在飞行状态
                    var motion = Bv.GetMotionStatus(screen2);
                    var notflying = motion != MotionStatus.Fly;
                    if (st.RelayManaged)
                    {
                        // 调度器已确认出战；不得在技能动作中再次切角色。
                        if (!Bv.IsInMainUi(screen2) || !avatar.IsActive(screen2)) return false;
                    }
                    else if (soloMavuika)
                    {
                        if (!await EnsureSoloHurryAvatarAsync(avatar, st, canSwitch: notflying) || st.RefreshFrame)
                            return false;
                    }
                    else if (notflying)
                    {
                        if (avatar.Name is "玛薇卡" or "希诺宁")
                        {
                            if (!avatar.IsActive(screen2))
                            {
                                if (DateTime.UtcNow < st.LegacyHurrySwitchAfter) return false;
                                var switched = await SwitchAvatar(avatar.Index.ToString());
                                st.LegacyHurrySwitchAfter = switched == null ? DateTime.UtcNow.AddSeconds(2) : DateTime.MinValue;
                                st.RefreshFrame = true;
                                return false; // 无论切换成功或失败均重新测距；失败防抖期间普通移动。
                            }
                        }
                        else if (avatar.Name == "瓦雷莎" && st.StallManaged)
                        {
                            if (!avatar.IsActive(screen2))
                            {
                                if (DateTime.UtcNow < st.LegacyHurrySwitchAfter)
                                {
                                    st.RestoreOrdinarySprint();
                                    return false;
                                }
                                var switched = await SwitchAvatar(avatar.Index.ToString());
                                st.LegacyHurrySwitchAfter = switched == null ? DateTime.UtcNow.AddSeconds(2) : DateTime.MinValue;
                                if (switched == null) st.RestoreOrdinarySprint();
                                st.RefreshFrame = true;
                                return false; // 真实切换或失败后均换一帧；失败防抖期间继续普通寻路。
                            }
                        }
                        else await SwitchAvatar(avatar.Index.ToString());
                    }

                    if (avatar.Name == "瓦雷莎" && !st.StallManaged)
                    {
                        waypoint.MoveMode = MoveModeEnum.Run.Code;
                        st.SprintMouseLogo = false;
                    }

                    // 玛薇卡的摩托赶路日志必须有当前帧确认；其他角色保留原日志。
                    if (num % 5 == 1 && (avatar.Name != "玛薇卡" || mavuikaRiding))
                        Logger.LogInformation("自动赶路：{t} 赶路...{t2}", avatar.Name, Math.Round(distance));

                    if (avatar.Name == "玛薇卡") //连续点按E类型
                    {
                        var isOnMoto = mavuikaRiding;
                        if (routeFlightRequested && !isOnMoto && (!notflying || mavuikaRideProtected)) return false;
                        bool jumpMove = waypoint.MoveMode == MoveModeEnum.Jump.Code;
                        if (mavuikaRideState?.DismountSettling(Environment.TickCount64) == true) return false;
                        if (mavuikaRideProtected && !isOnMoto && (groundMove || jumpMove))
                            return false; // 失识时普通移动并逐帧复核，不启动新的后台 E/跳飞动作。

                        if (avatar.IsActive(screen2))
                        {
                            double initialDistance = distance;
                            bool CanAccelerate(string action, double minimum, out double latest, bool logAllowed = false)
                            {
                                ct.ThrowIfCancellationRequested();
                                return TryTravelDistance(st, avatar.Name, action, initialDistance, minimum, out latest, logAllowed);
                            }

                            // 入口决定是否跳飞；有停车边界时，首跳前另查是否仍有完整跳飞的行程。
                            bool jumpAuthorized = !st.GroundJumpSent && !st.IsFlyingIn && waypoint.MoveMode != MoveModeEnum.Fly.Code &&
                                motion == MotionStatus.Normal &&
                                !(groundMove && st.MavuikaBridgeTarget != null) &&
                                MwkFlyJumpDecisions.ShouldTriggerMwkFlyJump(_MwkFly, _mwkFlyJumpDistance, distance, isFlying: !notflying) &&
                                (DateTime.UtcNow - _lastMwkFlyJumpTime).TotalSeconds > 1.5 &&
                                st.TravelDistance.TryRead(Environment.TickCount64,
                                    Math.Max(ridingApproachDistance, _mwkFlyJumpDistance), out _, out _);
                            // 地面已确认骑行且本轮不跳飞，主寻路正常推进；无需再启动一个700ms等待任务。
                            if (isOnMoto && notflying && TeapotRelayDecisions.GroundTravel(waypoint.MoveMode) && !jumpAuthorized) return false;

                            async Task CompleteAuthorizedJumpAsync()
                            {
                                if (!jumpAuthorized) return;
                                bool jumpStarted = false;
                                double jumpDistance = initialDistance;
                                try
                                {
                                    await MwkFlyJumpDecisions.RunJumpSequenceAsync(press =>
                                    {
                                        ct.ThrowIfCancellationRequested();
                                        long now = Environment.TickCount64;
                                        if (st.MovementEnded || st.TravelStopRequested) return false;
                                        if (!jumpStarted && groundMove && ridingApproachDistance > 0)
                                        {
                                            if (!st.TravelDistance.CanStartGroundJump(now, ridingApproachDistance, out jumpDistance, plan.DynamicJumpExit))
                                            {
                                                Logger.LogDebug("[赶路距离] 玛薇卡跳飞跳过，启动 {Start:F1}，最新 {Distance:F1}，停车余量 {Exit:F1}，定位无效或行程不足",
                                                    initialDistance, jumpDistance, ridingApproachDistance);
                                                return false;
                                            }
                                        }
                                        else if (!st.TravelDistance.CanContinueStartedJump(now, ridingApproachDistance, st.MovementEnded)) return false;
                                        if (!jumpStarted)
                                        {
                                            jumpStarted = true;
                                            st.GroundJumpSent = true;
                                            if (st.TravelDistance.TryRead(now, -1, out var current, out _)) jumpDistance = current!.Distance;
                                            _lastMwkFlyJumpTime = DateTime.UtcNow;
                                            st.HurryOnLogo = true;
                                            st.Mwktiao = false;
                                            st.MwktiaoIn = true;
                                            Logger.LogInformation("自动赶路：玛薇卡跳飞，启动决定距离 {Start:F1}，实际距离 {Distance:F1}", initialDistance, jumpDistance);
                                        }
                                        InputHub.Foreground.SimulateAction(GIActions.Jump);
                                        st.MarkMavuikaJump(Environment.TickCount64);
                                        Logger.LogDebug("自动赶路：玛薇卡地面跳飞按空格 {Press}，起跳距离 {Distance:F1}", press, jumpDistance);
                                        return true;
                                    }, ms => Delay(ms, ct));
                                }
                                finally
                                {
                                    if (jumpStarted)
                                    {
                                        st.Mwktiao = true;
                                        st.MavikaFlyCount = 0;
                                        if (st.TravelDistance.TryRead(Environment.TickCount64, -1, out var latest, out _))
                                        {
                                            st.HurryOnLogo = latest!.Distance > Math.Max(10, ridingApproachDistance);
                                            Logger.LogDebug("[赶路距离] 玛薇卡跳飞收尾，启动 {Start:F1}，最新 {Current:F1}，可继续赶路 {Continue}",
                                                jumpDistance, latest.Distance, st.HurryOnLogo);
                                        }
                                    }
                                }
                            }

                            if (isOnMoto && jumpMove && !jumpAuthorized) return false; // 交给路线原有跳跃，不启动额外技能动作。
                            int flyTime = st.PlanMavuikaRouteFlight(initialDistance, routeFlightRequested, ownedAction);
                            st.MavuikaJumpOwned = ownedAction && jumpMove &&
                                (jumpAuthorized || !isOnMoto && !mavuikaRideProtected && notflying);
                            // 起手复核可能在主循环发空格前就已返回；这一帧仍是上车前的旧图，不抢发普通跳跃。
                            if (ownedAction && (jumpMove || routeFlightRequested) && frameTick is long inputFrame &&
                                !isOnMoto && notflying && TeapotMavuikaRideState.CanStart(mavuikaIcon))
                                st.HoldMavuikaSpace(inputFrame);
                            bool carryBoard = startingGround && ownedAction && !jumpAuthorized && !routeFlightRequested;
                            st.GroundStartupRole = carryBoard ? avatar.Name : null;
                            var action = Task.Run(async () =>
                            {
                              try
                              {
                                ct.ThrowIfCancellationRequested();
                                bool boardedForFlight = false;
                                if (!mavuikaRideProtected && !isOnMoto && notflying &&
                                    (DateTime.UtcNow - st.LastElementalSkillTime).TotalMilliseconds > 600)
                                {
                                    st.MavuikaStartupResult = null;
                                    st.MavuikaFirstPressAt = default;
                                    // 开始整组动作前，确认新画面中的出战身份、摩托和CD。序列中不插入耗时识别。
                                    using var beginFrame = CaptureToRectArea();
                                    if (IsPossessed(beginFrame) || !Bv.IsInMainUi(beginFrame) || !avatar.IsActive(beginFrame) ||
                                        Bv.GetMotionStatus(beginFrame) == MotionStatus.Fly) return;
                                    var beginIcon = await ReadMavuikaTravelIconAsync(avatar, beginFrame,
                                        mavuikaRideState?.AwaitingBoardConfirmation(Environment.TickCount64) == true, ct);
                                    // 调度帧可启动，后台起手帧却出现下车箭头：交回主循环连续复核，不能直接跳过 E 去跳飞。
                                    if (!TeapotMavuikaRideState.CanStart(beginIcon)) return;
                                    // 切回只授权看图；新开战技和重新上车均按角色配置复核本帧余程。
                                    long? lastBoardFrame = beginFrame.CaptureFrameIdentity;
                                    var lastBoardIcon = beginIcon;
                                    var result = await TeapotMavuikaRideState.RunBoardSequenceAsync(beginIcon, press =>
                                    {
                                        ct.ThrowIfCancellationRequested();
                                        if ((!carryBoard && st.MovementEnded) || st.TravelStopRequested) return false;
                                        if (press == 1)
                                        {
                                            long now = Environment.TickCount64;
                                            if (mavuikaRideState?.AwaitingBoardConfirmation(now) == true) return false;
                                            if (startingGround ? !st.TravelDistance.TryStart(now, plan, avatar.Name, out _) :
                                                !st.TravelDistance.TryRead(now, startupDistance, out _, out _))
                                            {
                                                Logger.LogDebug("[赶路距离] 玛薇卡跳过上车，剩余行程不足或定位失效，确认所需距离 {Minimum:F1}", startupDistance);
                                                return false;
                                            }
                                        }
                                        // 首次输入前复核实际剩余距离，已开始的固定按键组仍按原时序执行。
                                        mavuikaRideState?.MarkBoardPressed(Environment.TickCount64);
                                        st.MarkSkillInput();
                                        InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                                        st.LastElementalSkillTime = DateTime.UtcNow;
                                        if (press == 1)
                                        {
                                            st.MavuikaFirstPressAt = st.LastElementalSkillTime;
                                            Logger.LogDebug("自动赶路：玛薇卡 {Action}，战技剩余估算 {Cd:F2} 秒，启动门槛 {Minimum:F1}",
                                                beginIcon == TeapotMavuikaIcon.Boardable ? "可重新上车" : "新开战技", avatar.GetSkillCdSeconds(), startupDistance);
                                        }
                                        Logger.LogDebug("自动赶路：玛薇卡 持续上车 E {Press}", press);
                                        return true;
                                    }, async () =>
                                    {
                                        ct.ThrowIfCancellationRequested();
                                        using var boardFrame = CaptureToRectArea();
                                        if (IsPossessed(boardFrame) || !Bv.IsInMainUi(boardFrame) || !avatar.IsActive(boardFrame) ||
                                            lastBoardFrame.HasValue && boardFrame.CaptureFrameIdentity == lastBoardFrame) return TeapotMavuikaIcon.Unknown;
                                        lastBoardFrame = boardFrame.CaptureFrameIdentity;
                                        // 组间由上车序列复核新画面，补按仍需连续两帧同一可启动图标。
                                        lastBoardIcon = await ReadMavuikaTravelIconAsync(avatar, boardFrame, false, ct);
                                        return lastBoardIcon;
                                    }, ms => Delay(ms, ct), () => Environment.TickCount64);
                                    if (result.Outcome == MavuikaBoardOutcome.Confirmed && ownedAction)
                                    {
                                        mavuikaRideState?.ConfirmBoarded();
                                        st.MavuikaActivationObserved = true;
                                        st.MavuikaActivationTick = Environment.TickCount64;
                                    }
                                    st.MavuikaStartupResult = result;
                                    if (result.Outcome == MavuikaBoardOutcome.Confirmed && result.Presses > 0)
                                        Logger.LogInformation("自动赶路：玛薇卡 上车已确认（本轮按 E {Count} 次）", result.Presses);
                                    else if (result.Outcome == MavuikaBoardOutcome.Confirmed)
                                        Logger.LogInformation("自动赶路：玛薇卡 已在摩托上，无需按 E");
                                    else Logger.LogInformation("自动赶路：玛薇卡 未确认上车（{Reason}，本轮按 E {Count} 次，最后有效图标 {Icon}，路段 {Move}）",
                                        result.Outcome == MavuikaBoardOutcome.DistanceInsufficient ? "剩余距离不足" : "等待上车超时",
                                        result.Presses, lastBoardIcon, waypoint.MoveMode);
                                    if (result.Outcome == MavuikaBoardOutcome.Confirmed && jumpAuthorized)
                                        await CompleteAuthorizedJumpAsync();
                                    // 路线飞行必须在本次上车动作内接入原飞行分支；不能先返回给普通滑翔。
                                    boardedForFlight = result.ContinueIntoRouteFlight(routeFlightRequested);
                                    if (!boardedForFlight) return;
                                }

                                if (!isOnMoto && !mavuikaRideProtected && !boardedForFlight) return;
                                if (routeFlightRequested)
                                {
                                    if (isOnMoto || boardedForFlight)
                                        await RunMavuikaRouteFlightAsync(st, avatar, waypoint, flyTime, initialDistance, ct);
                                    return;
                                }
                                if (isOnMoto && jumpAuthorized)
                                {
                                    await CompleteAuthorizedJumpAsync();
                                    return;
                                }
                                if (notflying)
                                {
                                    var isOnMoto2 = await ReadMavuikaSkillAsync(2);
                                    ct.ThrowIfCancellationRequested();
                                    if (isOnMoto2)
                                    {
                                        st.LastElementalSkillTime = DateTime.UtcNow;
                                    }
                                }
                                else
                                {
                                    await Delay(20, ct);
                                }
                                
                                await Delay(480, ct);

                                using var region3 = CaptureToRectArea();
                                if (IsPossessed(region3) || ownedAction && (!Bv.IsInMainUi(region3) || !avatar.IsActive(region3))) return;
                                bool motoAfterAction = ReadTeapotMavuikaIcon(region3) == TeapotMavuikaIcon.Riding;
                                if (ownedAction && motoAfterAction)
                                {
                                    st.MavuikaActivationObserved = true;
                                    st.MavuikaActivationTick = Environment.TickCount64;
                                }
                                double accelerationMinimum = TeapotRelayDecisions.MavuikaMovementMinimum(
                                    motoAfterAction || isOnMoto || mavuikaRideProtected, startupDistance, ridingApproachDistance);
                                if (!motoAfterAction)
                                {
                                    st.ContinueHurryOn++;

                                    var cd = !await ReadMavuikaSkillAsync(1);
                                    ct.ThrowIfCancellationRequested();
                                    if (st.ContinueHurryOn > 0 && cd && waypoint.MoveMode != MoveModeEnum.Fly.Code)
                                    {
                                        Logger.LogInformation("自动赶路：继续...");
                                        var isF = Bv.GetMotionStatus(region3) == MotionStatus.Fly;
                                        if (isF && (DateTime.UtcNow - st.LastElementalSkillTime).TotalMilliseconds > 1000 )
                                        {
                                            Logger.LogInformation("自动赶路：普攻...");
                                            st.LastElementalSkillTime = DateTime.UtcNow;
                                            InputHub.Foreground.SimulateAction(GIActions.NormalAttack);  
                                            
                                        }
                                        st.HurryOnLogo = true;
                                        st.ContinueHurryOn = 0;
                                    }
                                    
                                    var isClimb = Bv.GetMotionStatus(region3) == MotionStatus.Climb;
                                    if (isClimb)
                                    {
                                        InputHub.Foreground.SimulateAction(GIActions.Drop);
                                        await Delay(500, ct);
                                        InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                                    }

                                    if (waypoint.MoveMode == MoveModeEnum.Dash.Code)
                                    {
                                        if (CanAccelerate("技能内疾跑", Math.Max(10, accelerationMinimum), out _, true))
                                            InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                                    }
                                    else if (waypoint.MoveMode == MoveModeEnum.Run.Code)
                                    {
                                        st.RunCount++;
                                        if (st.RunCount < 5 && CanAccelerate("技能内跑步加速", Math.Max(10, accelerationMinimum), out _, true))
                                            InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                                    }
                                }
                                else if (!st.RelayManaged)
                                {
                                    avatar.LastSkillTime = DateTime.UtcNow;
                                }

                                // 非地面特殊动作仍保留原收尾；若本轮首次授权跳飞且此时实际在车上，可直接完成。
                                if (motoAfterAction && Bv.GetMotionStatus(region3) != MotionStatus.Fly)
                                    await CompleteAuthorizedJumpAsync();
                              }
                              catch (Exception ex) when (!ownedAction && TryStashBackgroundRetry(ex))
                              {
                                  // 只有未被等待的旧任务需要暂存；受控任务由路点直接传播异常。
                              }
                            },ct);
                            if (ownedAction) st.SoloAction = action;
                        }
                    }
                    else if (avatar.Name == "瓦雷莎") //长E类型
                    {
                        if (st.StallManaged)
                        {
                            // 普通移动期间直接复用本帧已确认出战的充能；CD 中不先松右键或等待 300ms。
                            if (!Bv.IsInMainUi(screen2) || !avatar.IsActive(screen2)) return false;
                            long now = Environment.TickCount64;
                            long observedAt = frameTick ?? now;
                            if (st.RelayStartupActionOwned || st.LegacyVaresa.DashConfirmed || st.LegacyVaresa.AwaitingStart(now))
                            {
                                st.SuppressOrdinarySprint(); // 单帧夜魂条/运动图标漏检不能绕过疾冲结束确认。
                                return false;
                            }
                            if (!ContinuousTravelDecisions.FreshArrivalFrame(observedAt, now)) return false;
                            var before = ReadTeapotVaresaCharges(screen2);
                            if (st.LegacyVaresa.HasAttemptOrConfirmed)
                            {
                                bool wasConfirmed = st.LegacyVaresa.DashConfirmed;
                                if (st.LegacyVaresa.Observe(before, VaresaBarVisible(screen2), observedAt))
                                {
                                    if (!wasConfirmed && st.LegacyVaresa.DashConfirmed) avatar.LastSkillTime = DateTime.UtcNow;
                                    st.SuppressOrdinarySprint();
                                    return false;
                                }
                                if (!st.LegacyVaresa.CanRetry(before))
                                {
                                    // 过期试放且仍无法证实消耗，只有普通移动；等下次实际可用充能重新试放。
                                    if (!st.LegacyVaresa.DashConfirmed) st.LegacyVaresa.Reset();
                                    st.RestoreOrdinarySprint();
                                    return false;
                                }
                            }
                            if (!before.BothKnown || before.ReadyCount == 0)
                            {
                                st.RestoreOrdinarySprint();
                                return false;
                            }
                            // 先取得可取消动作所有权，再建立实际长 E 记录。后台只负责按键和动画间隔，
                            // 充能确认交回主循环新鲜画面，避免后台截图恢复拖住取消或跨路点收尾。
                            var varesaState = st.LegacyVaresa;
                            st.TryStartRelayStartupAction(ActivateLegacyVaresaAsync, this.ct);
                            return false;

                            async Task ActivateLegacyVaresaAsync(CancellationToken token)
                            {
                                token.ThrowIfCancellationRequested();
                                if (startingGround ? !st.TravelDistance.TryStart(Environment.TickCount64, plan, avatar.Name, out _) :
                                    !TryTravelDistance(st, avatar.Name, "长 E 启动", distance, movementMinimum, out _, true)) return;
                                InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                                varesaState.BeginAttempt(before, Environment.TickCount64);
                                await SimulateHoldActionAsync(GIActions.ElementalSkill, 300, token);
                                await Delay(300, token);
                            }
                        }
                        await Delay(300, ct);
                        bool shouldCast = !await AutoFightSkill.AvatarSkillAsync(Logger, avatar, false, 2, ct);
                        if (shouldCast)
                        {
                            InputHub.Foreground.SimulateAction(GIActions.ElementalSkill, KeyType.KeyDown);
                            await Delay(300, ct);
                            InputHub.Foreground.SimulateAction(GIActions.ElementalSkill, KeyType.KeyUp);
                            await Delay(200, ct);
                            avatar.LastSkillTime = DateTime.UtcNow;

                            if (!await AutoFightSkill.AvatarSkillAsync(Logger, avatar, false, 2, ct))
                            {
                                Logger.LogInformation("自动赶路：继续...");
                                st.HurryOnLogo = true;
                                if (distance > 20)
                                {
                                    if (waypoint.MoveMode == MoveModeEnum.Dash.Code)
                                    {
                                        InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                                    }
                                    else if (waypoint.MoveMode == MoveModeEnum.Run.Code)
                                    {
                                        if (st.RunCount < 2)
                                        {
                                            InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                                        }
                                    } 
                                }
                            }
                            else
                            {
                                var higher = new Scalar(0, 221, 250);
                                using var region2 = CaptureToRectArea();
                                using var mask = OpenCvCommonHelper.Threshold(region2.DeriveCrop(1686, 949, 10, 10).SrcMat,higher);
                                using var labels = new Mat();
                                using var stats = new Mat();
                                using var centroids = new Mat();

                                var numLabels = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids,
                                    connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);
                                
                                if (numLabels > 1)
                                {
                                    Logger.LogInformation("自动赶路：继续...");
                                    st.HurryOnLogo = true;
                                    if (distance > 20)
                                    {
                                        if (waypoint.MoveMode == MoveModeEnum.Dash.Code)
                                        {
                                            InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                                        }
                                        else if (waypoint.MoveMode == MoveModeEnum.Run.Code)
                                        {
                                            if (st.RunCount <2)
                                            {
                                                InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                                            }
                                        } 
                                    }
                                }
                            }
                        }
                        else
                        {
                            st.SprintMouseLogo = true;
                            st.HurryOnLogo = true;
                        }
                    }
                    else if (avatar.Name == "希诺宁") //短E类型
                    {
                        // 保留技能确认及按键间隔，等待期间由主寻路继续更新距离。
                        st.GroundStartupRole = startingGround ? avatar.Name : null;
                        st.SoloAction = RunLegacyXilonenAsync();
                        async Task RunLegacyXilonenAsync()
                        {
                            await Delay(400, ct);
                            ct.ThrowIfCancellationRequested();
                            using var current = CaptureToRectArea();
                            if (!Bv.IsInMainUi(current) || !avatar.IsActive(current)) return;
                            if (!await AutoFightSkill.ReadActiveAvatarSkillAsync(Logger, avatar, false, 2, ct))
                            {
                                ct.ThrowIfCancellationRequested();
                                if (startingGround ? !st.TravelDistance.TryStart(Environment.TickCount64, plan, avatar.Name, out _) :
                                    !TryTravelDistance(st, avatar.Name, "短 E 启动", distance, movementMinimum, out _, true)) return;
                                st.MarkSkillInput();
                                InputHub.Foreground.SimulateAction(GIActions.ElementalSkill, KeyType.KeyPress);
                                avatar.LastSkillTime = DateTime.UtcNow;
                                await Delay(300, ct);
                                ct.ThrowIfCancellationRequested();
                                // 右键由主寻路在下一张新鲜画面统一发出，不与普通移动的右键争用。
                                if (TryTravelDistance(st, avatar.Name, "技能内冲刺请求", distance, startingGround ? 0 : startupDistance, out _))
                                    Interlocked.Exchange(ref st.LegacyXilonenSprintRequest, 1);
                            }
                            else st.HurryOnLogo = true;
                        }
                    }
                }

                return false;
    }
}
