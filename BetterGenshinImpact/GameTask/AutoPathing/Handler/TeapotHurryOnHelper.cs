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
        public bool MavuikaActivationObserved; // 后台完成后交给主调度，实际确认上车，不把施放前读数当成新CD。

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
        public bool SoloMavuika;
        public bool SkipSoloHurry;
        public bool RefreshFrame;
        // 接力时仍复用玛薇卡原有动作，但子任务必须在切人/路点退出前结束。
        public bool RelayManaged;
        // 旧单角色地面赶路仍走原动作分支，只纳入脱困时可收回的输入所有权。
        public bool StallManaged;
        public VaresaHurryState LegacyVaresa = new(); // 旧单角色的实际施放证据，可交给紧邻的持续疾冲路段。
        public int LegacyVaresaMissingFrames;
        public DateTime LegacyVaresaSwitchAfter;
        public bool KeepForwardOnDispose;
        public bool KeepStartupOnDispose;
        public bool ContinuousGroundMovement;
        public bool MovementEnded { get; private set; }
        public CancellationToken MovementToken;
        // 只有不捕获路点的接力或旧单角色瓦雷莎启动动作可跨点迁移；玛薇卡跳飞等旧动作不能迁移。
        public bool LegacyVaresaStartupOwned => RelayStartupActionOwned && !RelayManaged && StallManaged;
        public bool CanTransferStartup => (RelayManaged || LegacyVaresaStartupOwned) && RelayStartupActionOwned && MovementAction.IsCompletedSuccessfully &&
            !SoloAction.IsFaulted && !SoloAction.IsCanceled && !_stopRequested;

        public void TransferStartupTo(TeapotHurryOnState next)
        {
            bool sameOwnerKind = RelayManaged ? next.RelayManaged : LegacyVaresaStartupOwned && next.StallManaged && !next.RelayManaged;
            if (!RelayStartupActionOwned || !sameOwnerKind || next._relayStop != null)
                throw new InvalidOperationException("连续赶路启动动作所有权不匹配");
            next._relayStop = _relayStop;
            next.SoloAction = SoloAction;
            next.RelayStartupActionOwned = true;
            next.SuppressOrdinarySprint();
            _relayStop = null;
            SoloAction = Task.CompletedTask;
            RelayStartupActionOwned = KeepStartupOnDispose = KeepForwardOnDispose = false;
        }
        public Task MovementAction = Task.CompletedTask;
        public bool HurryInputBusy => !SoloAction.IsCompleted || !MovementAction.IsCompleted;
        public bool StallCancelling;
        public bool StallSuppressSprint;
        public bool StallBlockedLastFrame;
        public long StallPauseUntil;
        public bool StallMovementPaused => Environment.TickCount64 < StallPauseUntil;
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
            HurryOnIn = IsFlyingMwk = IsFlyingIn = Aa = MwktiaoIn = false;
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

        public async Task StopRelayActionAsync(CancellationToken parent, bool discardCooldownProbe = true)
        {
            if (!RelayManaged && !StallManaged) return;
            // 自然结束的失败试放可保留同一出战位的施放前读数；切人/退出/取消始终废弃。
            if (discardCooldownProbe || !SoloAction.IsCompletedSuccessfully || HurryInputBusy) RelayCdProbe?.Invalidate();
            if (_relayStop == null) return;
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
                _stopRequested = false;
                RelayStartupActionOwned = false;
                MavuikaActivationObserved = false;
                if (RelayWaypoint != null && RelayOriginalMove != null) RelayWaypoint.MoveMode = RelayOriginalMove;
            }
        }

        public async ValueTask DisposeAsync()
        {
            MovementEnded = true;
            bool keep = KeepForwardOnDispose && !MovementToken.IsCancellationRequested;
            // 可迁移的启动动作独立于当前路点，下一点接手同一 Task/CTS，不取消长 E 或末次 800ms 冲刺。
            if (keep && KeepStartupOnDispose && RelayStartupActionOwned)
            {
                if (RelayWaypoint != null && RelayOriginalMove != null) RelayWaypoint.MoveMode = RelayOriginalMove;
                return;
            }
            bool transfer = false;
            try
            {
                if (RelayManaged || StallManaged)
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
            finally { if (!transfer && (RelayManaged || StallManaged || ContinuousGroundMovement || KeepForwardOnDispose)) InputHub.ReleaseAll(); }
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
        public bool Aa = false;
        public bool Relifed = false;
        public bool Mwktiao = true;
        public bool MwktiaoIn = false;
        public bool IsFlyingIn = false;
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

    /// <summary>
    /// 执行茶包版赶路一帧逻辑。返回 true 表示 MoveTo 主循环应 break（原 else 块内的"赶路靠近超时-2"）。
    /// position / additionalTimeInMs 按值传入：块内 fire-and-forget 后台任务对它们（及 distance）的写为死写，
    /// 方法返回后即丢弃，与选项1约定一致，对赶路行为无影响。
    /// </summary>
    private async Task<bool> ExecuteTeapotHurryOnAsync(
        WaypointForTrack waypoint,
        Waypoint? nextWaypoint,
        double? nextDistance,
        double distance,
        Point2f position,
        int additionalTimeInMs,
        Avatar avatar,
        ImageRegion screen2,
        int num,
        bool isPoint,
        bool yellowBlood,
        bool skipOldHurry,
        bool? hurryOnBool,
        string nextAvatarIndexStop,
        TeapotHurryOnState st, long? frameTick = null)
    {
                var soloMavuika = st.SoloMavuika;
                var ownedAction = soloMavuika || st.RelayManaged || st.StallManaged;
                var ct = st.RelayManaged || st.StallManaged ? st.RelayToken(this.ct) : this.ct;
                if (ownedAction)
                {
                    if (st.SkipSoloHurry || !st.SoloAction.IsCompleted) return false;
                    await st.SoloAction; // 传播本路点动作的取消/异常，不启动第二个输入者
                }

                Task<bool> ReadMavuikaSkillAsync(int probes) => soloMavuika || st.RelayManaged
                    ? AutoFightSkill.ReadActiveAvatarSkillAsync(Logger, avatar, false, probes, ct)
                    : AutoFightSkill.AvatarSkillAsync(Logger, avatar, false, probes, ct);

                // 以下为旧赶路系统逻辑（仅在 UseNewHurrySystem=false 时执行）
                // 普通地面路段与接力共用连续技能条件；其他飞行/攀爬等动作仍走原接近判断。
                bool continuousGroundPair = ContinuousTeapot && TeapotRelayDecisions.GroundTravel(waypoint.MoveMode) &&
                    nextWaypoint != null && ContinuousTravelDecisions.GroundMove(nextWaypoint.MoveMode);
                bool continuousApproach = continuousGroundPair
                    ? !TeapotRelayDecisions.CanContinue(PartyConfig.TravelMode, waypoint, nextWaypoint, nextDistance) || RelayTurnTooSharp(waypoint, nextWaypoint, avatar.Name)
                    : nextDistance < 25 || nextWaypoint?.Type == WaypointType.Target.Code || waypoint.Type == WaypointType.Target.Code ||
                      nextWaypoint?.Action == MoveModeEnum.Fly.Code || waypoint?.Action == ActionEnum.CombatScript.Code;
                if (!st.RelayManaged && !st.HurryOnLogo && st.TrackingLogo &&
                    (PartyConfig.TravelMode == "精准靠近" && distance < (!string.IsNullOrEmpty(nextWaypoint?.Action) ? 30 : avatar.Name == "瓦雷莎" ? 30 : 25)
                     || PartyConfig.TravelMode == "连续赶路" && distance < 40 && continuousApproach))
                {
                    st.TrackingLogo = false;
                    if (avatar.IsActive(screen2))
                    {
                        if (avatar.Name == "玛薇卡")
                        {
                            if (IsMavuikaOnMotorcycleByTemplate(screen2))
                            {
                                st.HurryOnIn = true;
                                if (Bv.GetMotionStatus(screen2) != MotionStatus.Fly || !(screen2.SrcMat.At<Vec3b>(1028, 1584).Item0 == 255 && screen2.SrcMat.At<Vec3b>(1028, 1584).Item1 == 255 && screen2.SrcMat.At<Vec3b>(1028, 1584).Item2 == 255)
                                    || nextWaypoint?.Action != MoveModeEnum.Fly.Code || waypoint?.Action != MoveModeEnum.Fly.Code)
                                {
                                    Logger.LogInformation("自动赶路：{t} 节点接近...-i {t2} {t3} {t4}", PartyConfig.TravelMode, nextAvatarIndexStop, waypoint?.MoveMode, "onMoto");
                                    
                                    using var screen3 = CaptureToRectArea(); 
                                    var isFlying = Bv.GetMotionStatus(screen3) == MotionStatus.Fly;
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
                                            var switchedAvatar = await SwitchAvatar2(nextAvatarIndexStop);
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
                                        if (st.StallManaged) { st.SoloAction = approachAction; st.HurryOnIn = false; return false; }
                                    }
                                }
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
                    if ((nextDistance < 25 || distance < 20) && waypoint?.MoveMode != MoveModeEnum.Climb.Code)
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
                if (waypoint?.MoveMode == MoveModeEnum.Fly.Code && PartyConfig.TravelMode == "连续赶路"
                    || waypoint?.Action == ActionEnum.StopFlying.Code || waypoint?.MoveMode == MoveModeEnum.Dash.Code)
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
                        var isOnMoto = IsMavuikaOnMotorcycleByTemplate(screen2);
                        
                        if ((isOnMoto && !st.IsFlyingMwk) || st.MwktiaoIn)
                        {
                        
                
                            
                            if (screen2.SrcMat.At<Vec3b>(1028, 1584).Item0 == 255 && screen2.SrcMat.At<Vec3b>(1028, 1584).Item1 == 255 && screen2.SrcMat.At<Vec3b>(1028, 1584).Item2 == 255 || isOnMoto)
                            {
                                st.MavikaFlyCount++;
                                
                                if (st.MavikaFlyCount > (st.MwktiaoIn?15:4) && avatar.IsActive(screen2))
                                {
                                    if (nextWaypoint?.MoveMode != MoveModeEnum.Fly.Code &&
                                        Bv.GetMotionStatus(screen2) == MotionStatus.Fly && _lastWaypoint?.MoveMode != MoveModeEnum.Fly.Code && waypoint?.ActionParams is null)
                                    {
                                        Logger.LogWarning("测试:st.MavikaFlyCount1 {t}",st.MavikaFlyCount);
                                        InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                                    }

                                    if (st.MwktiaoIn && isOnMoto)
                                    {
                                        Logger.LogWarning("测试:st.MavikaFlyCount2 {t}",st.MavikaFlyCount);
                                        InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                                    }
                                    st.MavikaFlyCount = 0;
                                    st.MwktiaoIn = false;
                                    Logger.LogInformation("自动赶路：靠近节点切换 {t}...-h {t2}",nextAvatarIndexStop,waypoint?.MoveMode);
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
                                    if (avatar.IsActive(region3))
                                    {
                                        InputHub.Foreground.SimulateAction(GIActions.Jump);
                                        await Delay(100, ct);
                                        using var region4 = CaptureToRectArea();
                                        var isFlying = Bv.GetMotionStatus(region4) == MotionStatus.Fly;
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
                if (!skipOldHurry && st.HurryOnLogo&& !yellowBlood && !string.IsNullOrEmpty(_hurryOnAvatar) &&
                    distance > PartyConfig.GetTeapotDistance(avatar.Name) && (hurryOnBool ?? false))
                {
                    //判断是否在飞行状态
                    var notflying = Bv.GetMotionStatus(screen2) != MotionStatus.Fly;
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
                        if (avatar.Name == "瓦雷莎" && st.StallManaged)
                        {
                            if (!avatar.IsActive(screen2))
                            {
                                if (DateTime.UtcNow < st.LegacyVaresaSwitchAfter)
                                {
                                    st.RestoreOrdinarySprint();
                                    return false;
                                }
                                var switched = await SwitchAvatar(avatar.Index.ToString());
                                st.LegacyVaresaSwitchAfter = switched == null ? DateTime.UtcNow.AddSeconds(2) : DateTime.MinValue;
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

                    if (_mwkFlyJumpDistance > 0 && distance < _mwkFlyJumpDistance && (avatar.Name != "瓦雷莎" || !st.StallManaged))
                        st.HurryOnLogo = false;
              
                    if(num % 5 == 1)Logger.LogInformation("自动赶路：{t} 赶路...{t2}",avatar.Name,Math.Round(distance));

                    if (avatar.Name == "玛薇卡") //连续点按E类型
                    {
                        var isOnMoto = IsMavuikaOnMotorcycleByTemplate(screen2);

                        if (!isOnMoto || st.MwktiaoIn || isOnMoto)
                        {
                            var action = Task.Run(async () =>
                            {
                              try
                              {
                                ct.ThrowIfCancellationRequested();
                                if (!isOnMoto)
                                {
                                    if ((DateTime.UtcNow - st.LastElementalSkillTime).TotalMilliseconds > 600  && notflying)
                                    {
                                        InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                                        await Delay(200, ct);
                                        InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                                        await Delay(300, ct);
                                        InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                                        await Delay(100, ct);
                                    }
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
                                if (ownedAction && (!Bv.IsInMainUi(region3) || !avatar.IsActive(region3))) return;
                                bool motoAfterAction = IsMavuikaOnMotorcycleByTemplate(region3);
                                if (st.RelayManaged && motoAfterAction) st.MavuikaActivationObserved = true;
                                if (waypoint?.MoveMode == MoveModeEnum.Fly.Code && _MwkFly)
                                {
                                    var pos33 = region3.SrcMat.At<Vec3b>(1028, 1584);
                                    st.IsFlyingMwk = (pos33.Item0 == 255 && pos33.Item1 == 255 && pos33.Item2 == 255);
                                    
                                    if (!st.Aa && st.IsFlyingMwk)
                                    {
                                        if (int.TryParse(waypoint.ActionParams, out int actionParams))//&& isFlyingMwk
                                        {
                                            var param = actionParams switch
                                            {
                                                > 10000 => 0.07,
                                                > 8000 => 0.08,
                                                > 7000 => 0.10,
                                                > 6000 => 0.11,
                                                > 5000 => 0.12,
                                                > 4000 => 0.13,
                                                > 3000 => 0.14,
                                                > 2000 => 0.15,
                                                > 1000 => 0.18,
                                                > 500 => 0.2,
                                                _ => 0.2,
                                            };
                                            waypoint.ActionParams = (actionParams + actionParams*param).ToString();
                                        }
                                        else
                                        {
                                            waypoint.ActionParams = "1000";
                                        }
                                        InputHub.Foreground.SimulateAction(GIActions.Jump);
                                        st.Aa = true;
                                    }
                                }
                                else
                                {
                                    st.IsFlyingMwk = false;
                                }

                                if (!motoAfterAction || st.IsFlyingMwk)
                                {
                                    st.ContinueHurryOn++;

                                    var cd = !await ReadMavuikaSkillAsync(1);
                                    ct.ThrowIfCancellationRequested();
                                     if (st.ContinueHurryOn > 0 && cd && (waypoint.MoveMode != MoveModeEnum.Fly.Code && !st.IsFlyingMwk))//?????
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

                                    if (distance > 10)
                                    {
                                        if (waypoint.MoveMode == MoveModeEnum.Dash.Code)
                                        {
                                            InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                                        }
                                        else if (waypoint.MoveMode == MoveModeEnum.Run.Code)
                                        {
                                            st.RunCount++;
                                            if (st.RunCount < 5)
                                            {
                                                InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                                            }
                                        }
                                        else if(waypoint.MoveMode == MoveModeEnum.Fly.Code && st.IsFlyingMwk)
                                        {
                                            var flyTime = distance switch
                                            {
                                                > 220 => 5900,
                                                > 200 => 5000,
                                                > 180 => 4500,
                                                > 160 => 4000,
                                                > 140 => 3500,
                                                > 115 => 2400,
                                                > 100 => 2100,
                                                > 80 => 900,
                                                > 70 => 500,
                                                > 60 => 270,
                                                > 55 => 80,
                                                > 50 => 10,
                                                // > 40 => 10, 
                                                _ => 0 
                                            };

                                            Logger.LogInformation("自动赶路：{t} 飞行 {t2} ms 距离 {t3}","玛薇卡", flyTime,Math.Round(distance));
                                            st.IsFlyingIn = true;
                                            if (flyTime > 0)
                                            {
                                                waypoint.MoveMode = MoveModeEnum.Dash.Code;
                                                using var flyDetectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                                var detectToken = flyDetectCts.Token;
                                                // 后台检测循环：宽限期后每隔 DetectInterval 截图判定，若脱离飞行则取消主等待提前收尾
                                                var detectTask = Task.Run(async () =>
                                                {
                                                    try
                                                    {
                                                        // 宽限期内不检测，避免刚起飞未进入稳定飞行就被误判打断
                                                        await Task.Delay(TakeoffGracePeriod, detectToken);
                                                        while (!detectToken.IsCancellationRequested)
                                                        {
                                                            try
                                                            {
                                                                await Task.Delay(DetectInterval, detectToken);
                                                                using var ra = CaptureToRectArea();
                                                                // 获取两个点的颜色值
                                                                var pos33 = ra.SrcMat.At<Vec3b>(1028, 1584);
                                                                var isMwk = (pos33.Item0 == 255 && pos33.Item1 == 255 && pos33.Item2 == 255);
                                                                if (!isMwk)
                                                                {
                                                                    // Logger.LogWarning("111");
                                                                    flyDetectCts.Cancel();
                                                                    break;
                                                                }
                                                            }
                                                            catch (OperationCanceledException)
                                                            {
                                                                // 主等待结束或外部取消触发的检测间隔等待被取消，正常退出检测循环
                                                                break;
                                                            }
                                                            catch (Exception ex)
                                                            {
                                                                // 截图/识别异常：降级为不提前结束、走满 flyTime，不传播中断赶路
                                                                Logger.LogWarning(ex, "自动赶路：玛薇卡飞行脱离检测截图/识别异常，降级为走满 flyTime");
                                                            }
                                                        }
                                                    }
                                                    catch (OperationCanceledException)
                                                    {
                                                        // 宽限期等待期间主等待已结束或外部取消，正常退出检测任务（此时不应打断，走满 flyTime 逻辑由主等待负责）
                                                    }
                                                }, detectToken);
                                                try
                                                {
                                                    await Delay(flyTime, detectToken);
                                                }
                                                catch (Exception ex) when (ex is (OperationCanceledException or NormalEndException) && !ct.IsCancellationRequested)
                                                {
                                                    // 内部检测提前结束等待，非外部取消，正常继续收尾
                                                    _ = ex;
                                                }
                                                finally
                                                {
                                                    flyDetectCts.Cancel();
                                                    await detectTask;
                                                }
                                            }

                                            InputHub.Foreground.SimulateAction(GIActions.Jump);
                                            waypoint.MoveMode = MoveModeEnum.Fly.Code;
                                            st.HurryOnLogo = false;
                                        }
                                    }
                                }
                                else if (!st.RelayManaged)
                                {
                                    avatar.LastSkillTime = DateTime.UtcNow;
                                }

                                if (!st.IsFlyingIn&&MwkFlyJumpDecisions.ShouldTriggerMwkFlyJump(_mwkFlyJumpDistance, distance, Bv.GetMotionStatus(region3) == MotionStatus.Fly))
                                {
                                    // 检查距离上次执行的时间间隔，至少1.5秒
                                    var timeSinceLastJump = (DateTime.UtcNow - _lastMwkFlyJumpTime).TotalSeconds;
                                    if (timeSinceLastJump > 1.5 && waypoint?.MoveMode != MoveModeEnum.Fly.Code)
                                    {
                                        Logger.LogDebug("自动赶路：玛薇卡跳飞冷却中，距离上次执行 {time:F1}秒", timeSinceLastJump);
                                        _lastMwkFlyJumpTime = DateTime.UtcNow;
                                        st.HurryOnLogo = true;
                                        st.Mwktiao = false;
                                        st.MwktiaoIn = true;
                                        Logger.LogInformation("自动赶路：玛薇卡跳飞，距离 {d}", Math.Round(distance));
                                        InputHub.Foreground.SimulateAction(GIActions.Jump);
                                        await Delay(150, ct);
                                        InputHub.Foreground.SimulateAction(GIActions.Jump);
                                        await Delay(100, ct);
                                        InputHub.Foreground.SimulateAction(GIActions.Jump);
                                        await Delay(10, ct);
                                        InputHub.Foreground.SimulateAction(GIActions.Jump);
                                        await Delay(150, ct);
                                        st.Mwktiao = true;
                                        st.MavikaFlyCount = 0;
                                    
                                    if (st.RelayManaged || st.StallManaged)
                                    {
                                        // 受控后台动作不调用主路线的重定位/开地图入口（这些入口会等待本动作结束）。
                                        // 使用主循环已经取得的同地图有效坐标；没有可靠位置时交还主循环处理。
                                        position = (DateTime.UtcNow - _prePositionUpdateTime).TotalSeconds <= 5 &&
                                            _prePositionMapKey == $"{waypoint.MapName}|{waypoint.MapMatchMethod}" ? prePosition : default;
                                        if (position == default) return;
                                    }
                                    else
                                    {
                                        using var screen2334 = CaptureToRectArea();
                                        (position, additionalTimeInMs) = await GetPositionAndTime(screen2334, waypoint,isPoint);
                                        if (position is { X: 0, Y: 0 })
                                        {
                                            if ((DateTime.UtcNow - _prePositionUpdateTime).TotalSeconds <= 5)
                                            {
                                                position = prePosition;
                                            }
                                            else
                                            {
                                                Logger.LogWarning("prePosition 已过时，触发全局匹配2");
                                                Navigation.Reset();
                                                prePosition = default;
                                                _prePositionMapKey = string.Empty;
                                            }
                                        }
                                    }
                                
                                        distance = Navigation.GetDistance(waypoint, position);
                                        if (distance > _mwkFlyJumpDistance)
                                        {
                                            Logger.LogWarning("自动赶路：玛薇卡跳飞结束，距离 {d}", Math.Round(distance));
                                            st.HurryOnLogo = true;
                                        }
                                        else
                                        {
                                            st.HurryOnLogo = false;
                                        }
                                    }
                                }
                              }
                              catch (Exception ex) when (!ownedAction && TryStashBackgroundRetry(ex))
                              {
                                  // 只有未被等待的旧任务需要暂存；受控任务由路点直接传播异常。
                              }
                            },ct);
                            if (ownedAction) st.SoloAction = action;
                        }
                        else
                        {
                            if (IsMavuikaOnMotorcycleByTemplate(screen2) && (Bv.GetMotionStatus(screen2) == MotionStatus.Fly))
                            {
                                Logger.LogInformation("自动赶路：飞行下落...");
                                InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                            }
                                
                            st.HurryOnIn = false;
                            if (_mwkFlyJumpDistance > 0 && distance < _mwkFlyJumpDistance)
                            {
                                st.HurryOnLogo = false;
                            }
                            else
                            {
                                st.HurryOnLogo = true;
                            }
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
                        await Delay(400, ct);
                        if (!await AutoFightSkill.AvatarSkillAsync(Logger, avatar, false, 2, ct))
                        {
                            InputHub.Foreground.SimulateAction(GIActions.ElementalSkill, KeyType.KeyPress);
                            await Delay(300, ct);
                            InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyDown);
                            avatar.LastSkillTime = DateTime.UtcNow;
                        }
                        else
                        {
                            st.HurryOnLogo = true;
                        }
                    }
                }

                return false;
    }
}
