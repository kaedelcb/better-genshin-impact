using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.Core.Simulator;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Assets;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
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
    private sealed class TravelRecord
    {
        public DateTime ReadyAt;
        public DateTime ProbeAfter; // 切人/技能动作防抖，与 OCR 调度间隔独立。
        public DateTime CdObservedAt;
        public DateTime NextCdProbeAt;
        public DateTime CdWaitSince;
        public DateTime BackgroundProbeAfter; // 无法确认时限制切回后台探测，仍允许当前出战继续复核。
        public bool LiveCdChecked;
        public bool ReadyObserved;
        public bool TrialAttempted; // 一次已发出的启动动作；确认失败后先读 CD，而不是每帧试放。
        public readonly VaresaHurryState Varesa = new();
        public readonly TeapotMavuikaRideState Mavuika = new();
        public bool MavuikaSkillPressed;
        public bool Active;
        public DateTime LastActiveSeen;
        public int MissingFrames;
        public bool SprintStarted;
        public long? LastAnastasyaSprintTick;
        public DateTime LastCast;
    }

    private sealed class TeapotRelayState(string primary, string secondary)
    {
        public readonly string Primary = primary;
        public readonly string Secondary = secondary;
        public readonly Dictionary<string, TravelRecord> Records = new();
        public readonly AvatarActiveCheckContext ActiveCheck = new();
        public readonly TeapotStallJump Stall = new();
        public readonly TeapotCooldownProbe CdProbe = new();
        public readonly TeapotMavuikaBoardAccess BoardAccess = new();
        public string? LastActive;
        public bool ContinueAtNextPoint;
        public DateTime SwitchAfter;
        public TravelRecord Record(string name)
        {
            if (!Records.TryGetValue(name, out var record)) Records[name] = record = new();
            return record;
        }
    }

    private TeapotRelayState? _teapotRelay;
    private TeapotHurryOnState? _relayActionPoint;

    private void InitializeTeapotRelay()
    {
        _teapotRelay?.CdProbe.Invalidate();
        _groundSpace.Reset();
        _teapotSoloStall.Reset();
        _teapotSoloMavuikaRide.Reset();
        _teapotRelay = null;
        if (PartyConfig.UseNewHurrySystem || string.IsNullOrEmpty(PartyConfig.TeapotHurryOnAvatar)) return;
        var secondary = PartyConfig.TeapotRelayAvatar;
        var hasSecondary = TeapotRelayDecisions.Supported(secondary) && secondary != PartyConfig.TeapotHurryOnAvatar;
        // 自动选择需要保留全部在队候选，明确指定的旧单角色仍走原入口。
        var pool = TeapotRelayDecisions.ResolvePool(PartyConfig.TeapotHurryOnAvatar, secondary,
            _combatScenes?.GetAvatars().Select(a => a.Name) ?? Enumerable.Empty<string>());
        if (!hasSecondary && _hurryOnAvatar != TeapotRelayDecisions.Anastasya &&
            (PartyConfig.TeapotHurryOnAvatar != "自动" || pool.Length <= 1)) return;
        _teapotRelay = new(PartyConfig.TeapotHurryOnAvatar, hasSecondary ? secondary : PathingPartyConfig.NoTeapotRelay);
        var candidates = ResolveRelayCandidates(_teapotRelay);
        _hurryOnAvatar = TeapotRelayDecisions.Resolve(_teapotRelay.Primary, _teapotRelay.Secondary, candidates).FirstOrDefault() ?? "";
        Logger.LogInformation("自动赶路：接力候选 {Names}", candidates.Length == 0 ? "无可用角色，普通移动" : string.Join(" / ", candidates));
    }

    private void InvalidateTeapotTravel()
    {
        _groundSpace.Reset();
        _teapotSoloStall.Reset();
        _teapotSoloMavuikaRide.Reset();
        if (_teapotRelay is not { } relay) return;
        // 战斗/简易策略可能重新施放 E 或换人。不能让战前就绪缓存覆盖战后的 Avatar CD 记录。
        relay.CdProbe.Invalidate();
        relay.BoardAccess.Observe(TeapotMavuikaIcon.Unknown, DateTime.UtcNow);
        relay.Records.Clear();
        relay.LastActive = null;
        relay.ContinueAtNextPoint = false;
        relay.SwitchAfter = DateTime.MinValue;
        relay.Stall.Reset();
    }

    private string[] ResolveRelayCandidates(TeapotRelayState relay) => TeapotRelayDecisions.ResolvePool(
        relay.Primary, relay.Secondary, _combatScenes?.GetAvatars().Select(a => a.Name) ?? Enumerable.Empty<string>());

    private bool RelayTurnTooSharp(Waypoint waypoint, Waypoint? next, string? avatar)
    {
        var previous = PreviousMovementWaypoint();
        if (ContinuousTeapot && ContinuousTravelDecisions.PlainPath(waypoint) && ContinuousTravelDecisions.PlainPath(next))
            return ContinuousTravelDecisions.TurnTooSharp(ContinuousTravelDecisions.TurnAngle(previous, waypoint, next!), avatar);
        return TeapotRelayDecisions.SharpTurn(previous, waypoint, next, avatar);
    }

    private AnastasyaHurryIcon.State ReadAnastasyaIcon(ImageRegion frame)
    {
        var scale = TaskContext.Instance().SystemInfo.AssetScale;
        int size = Math.Max(1, (int)Math.Round(AnastasyaHurryIcon.CropSize1080 * scale));
        int x = frame.Width - (int)Math.Round(AnastasyaHurryIcon.RightMargin1080 * scale) - size;
        int y = frame.Height - (int)Math.Round(AnastasyaHurryIcon.BottomMargin1080 * scale) - size;
        if (x < 0 || y < 0 || x + size > frame.Width || y + size > frame.Height) return AnastasyaHurryIcon.State.Unknown;
        using var crop = frame.DeriveCrop(x, y, size, size);
        using var gray = new Mat();
        using var normalized = new Mat();
        Cv2.CvtColor(crop.SrcMat, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Resize(gray, normalized, new Size(AnastasyaHurryIcon.Size, AnastasyaHurryIcon.Size), interpolation: InterpolationFlags.Area);
        Span<byte> pixels = stackalloc byte[AnastasyaHurryIcon.Size * AnastasyaHurryIcon.Size];
        for (int row = 0; row < AnastasyaHurryIcon.Size; row++)
        for (int col = 0; col < AnastasyaHurryIcon.Size; col++)
            pixels[row * AnastasyaHurryIcon.Size + col] = normalized.At<byte>(row, col);
        return AnastasyaHurryIcon.Classify(pixels);
    }

    private bool ObserveRelayMavuika(TeapotRelayState relay, Avatar avatar, ImageRegion frame, TravelRecord record,
        TeapotMavuikaIcon icon, long frameTick, double distance)
    {
        bool wasActive = record.Mavuika.Active;
        bool wasMissing = record.Mavuika.Missing;
        var currentFrame = ContinuousTravelDecisions.FreshArrivalFrame(frameTick, Environment.TickCount64);
        if (currentFrame)
        {
            record.Mavuika.Observe(icon, frameTick);
            relay.BoardAccess.Observe(icon, DateTime.UtcNow);
        }
        if (currentFrame && icon == TeapotMavuikaIcon.Riding)
        {
            if (wasMissing) Logger.LogInformation("自动赶路：玛薇卡 恢复摩托状态识别，剩余距离 {Distance:F1}", distance);
            else if (!record.Active) Logger.LogInformation("自动赶路：玛薇卡 确认摩托赶路，剩余距离 {Distance:F1}", distance);
            relay.CdProbe.Invalidate();
            return IsRelayTravelActive(avatar, frame, record, true);
        }
        bool endedCd = false;
        if (record.Mavuika.Active)
        {
            if (!wasMissing && record.Mavuika.Missing)
                Logger.LogDebug("自动赶路：玛薇卡 暂时失识，保持赶路，剩余距离 {Distance:F1}", distance);
            // 只认当前独立画面的 CD 白色连通块，不在玛薇卡赶路中提交数字 OCR。
            if (currentFrame) endedCd = record.Mavuika.ConfirmCooldown(icon == TeapotMavuikaIcon.Cooldown, frameTick);
            if (record.Mavuika.Active)
            {
                record.Active = true;
                return true;
            }
        }
        if (wasActive || record.Active)
            Logger.LogInformation("自动赶路：玛薇卡 确认离开摩托（{Reason}），剩余距离 {Distance:F1}",
                endedCd ? "持续 CD 白色连通块" : "稳定可开启/上车图标", distance);
        return IsRelayTravelActive(avatar, frame, record, false);
    }

    private bool IsRelayTravelActive(Avatar avatar, ImageRegion frame, TravelRecord record, bool? confirmed = null)
    {
        var anastasyaIcon = avatar.Name == TeapotRelayDecisions.Anastasya && confirmed != true
            ? ReadAnastasyaIcon(frame) : AnastasyaHurryIcon.State.Unknown;
        var now = DateTime.UtcNow;
        bool observed = confirmed ?? (avatar.Name == TeapotRelayDecisions.Anastasya
            ? anastasyaIcon == AnastasyaHurryIcon.State.TravelIcon
            : avatar.Name == "瓦雷莎" ? record.Varesa.Observe(ReadTeapotVaresaCharges(frame), VaresaBarVisible(frame), Environment.TickCount64)
            : IsTeapotTravelActiveByFrame(avatar, frame));
        if (observed)
        {
            if (!record.Active)
            {
                // 包括确认稍晚的成功试放；失败试放不能提前写满 CD。
                if ((record.TrialAttempted && (avatar.Name != "玛薇卡" || record.MavuikaSkillPressed) ||
                     avatar.Name == "瓦雷莎" && record.Varesa.DashConfirmed) && record.LastCast > avatar.LastSkillTime)
                    avatar.LastSkillTime = record.LastCast;
                record.TrialAttempted = false;
                record.ReadyAt = DateTime.MinValue;
                ResetLiveCd(record);
            }
            record.MissingFrames = 0;
            record.LastActiveSeen = now;
            record.Active = true;
            record.ReadyObserved = false;
            return true;
        }
        // 半透明图标、UI 刷新延迟和夜魂条抖动不能一帧就宣告赶路结束。
        if (avatar.Name != "玛薇卡" && record.Active && (++record.MissingFrames < 3 ||
            avatar.Name == TeapotRelayDecisions.Anastasya && anastasyaIcon == AnastasyaHurryIcon.State.Unknown &&
            now - record.LastActiveSeen < TimeSpan.FromSeconds(2))) return true;
        if (record.Active)
        {
            record.Active = false;
            record.SprintStarted = false;
            record.LastAnastasyaSprintTick = null;
            record.ReadyObserved = false;
            record.TrialAttempted = false;
            if (avatar.Name == "瓦雷莎") record.Varesa.Reset();
            ResetLiveCd(record);
            record.ProbeAfter = DateTime.MinValue;
            Logger.LogInformation("自动赶路：{Name} 赶路状态结束", avatar.Name);
        }
        return false;
    }

    private static void ResetVaresaTravel(TravelRecord record)
    {
        record.Varesa.Reset();
        record.Active = false;
        record.MissingFrames = 0;
        record.SprintStarted = false;
        record.TrialAttempted = false;
    }

    private static void ResetLiveCd(TravelRecord record)
    {
        record.LiveCdChecked = false;
        record.NextCdProbeAt = DateTime.MinValue;
        record.CdWaitSince = DateTime.MinValue;
    }

    // 仅裁剪 41×18 (1080p) 的实际 CD 区域，并复制出独立 Mat，后台不访问主循环截图或角色对象。
    private static Mat CopyRelayCdCrop(ImageRegion frame)
    {
        using var crop = frame.DeriveCrop(AutoFightAssets.Get(frame).ECooldownRect);
        return crop.SrcMat.Clone();
    }

    private static double? RecognizeRelayCd(Mat crop, double maximum)
    {
        using var white = OpenCvCommonHelper.InRangeHsv(crop, new Scalar(0, 0, 235), new Scalar(0, 25, 255));
        return TeapotRelayDecisions.ParseCooldown(OcrFactory.Paddle.OcrWithoutDetector(white), maximum);
    }

    private static void StartRelayCdProbe(TeapotRelayState relay, Avatar avatar, ImageRegion frame, DateTime now)
    {
        var maxCd = Math.Max(avatar.CombatAvatar.SkillCd, avatar.CombatAvatar.SkillHoldCd);
        relay.CdProbe.TryStart(avatar, now, () => CopyRelayCdCrop(frame), crop => RecognizeRelayCd(crop, maxCd));
    }

    private TravelAvailability ReadRelayAvailability(TeapotRelayState relay, Avatar avatar, ImageRegion frame, TravelRecord record, DateTime now,
        VaresaCharges? varesaCharges = null, TeapotMavuikaIcon mavuikaIcon = TeapotMavuikaIcon.Unknown)
    {
        if (record.Active) return TravelAvailability.Active;
        if (avatar.Name == "玛薇卡")
        {
            // 图标 + CD 白块足以决定当前是否可启动。短暂过渡普通移动复核，超时才允许其他角色接力。
            if (TeapotMavuikaRideState.CanStart(mavuikaIcon))
            {
                record.CdWaitSince = DateTime.MinValue;
                if (now < record.ProbeAfter) return TravelAvailability.Unknown;
                record.TrialAttempted = false;
                record.ReadyObserved = true;
                record.ReadyAt = DateTime.MinValue;
                record.BackgroundProbeAfter = DateTime.MinValue;
                return mavuikaIcon == TeapotMavuikaIcon.Boardable ? TravelAvailability.Reboard : TravelAvailability.Ready;
            }
            if (record.CdWaitSince == default) record.CdWaitSince = now;
            if (now - record.CdWaitSince < TimeSpan.FromSeconds(2)) return TravelAvailability.CheckingCooldown;
            record.TrialAttempted = false;
            record.ReadyObserved = false;
            record.BackgroundProbeAfter = now.AddSeconds(2);
            return mavuikaIcon == TeapotMavuikaIcon.Cooldown ? TravelAvailability.Cooling : TravelAvailability.Unavailable;
        }
        if (avatar.LastSkillTime > record.CdObservedAt && record.LiveCdChecked)
        {
            ResetLiveCd(record);
            relay.CdProbe.Invalidate();
        }
        // 瓦雷莎余下的充能优先于 CD 数字。复用当前帧，不再截图或 OCR。
        if (avatar.Name == "瓦雷莎") varesaCharges ??= ReadTeapotVaresaCharges(frame);
        bool specialReady = avatar.Name == "瓦雷莎" && varesaCharges is { BothKnown: true, ReadyCount: > 0 };
        if (avatar.Name == "瓦雷莎" && specialReady && record.TrialAttempted && record.Varesa.CanRetry(varesaCharges!.Value))
        {
            // 本次 E 未消耗任何已确认亮点，失败确认后允许短防抖重试，不因数值CD而挡住真实可用充能。
            if (now < record.ProbeAfter) return TravelAvailability.Unknown;
            record.TrialAttempted = false;
            record.Varesa.Reset();
        }
        if (avatar.Name != "瓦雷莎" && specialReady && !record.TrialAttempted && now < record.ProbeAfter)
            return TravelAvailability.Unknown; // 一次失败后的短防抖仍让其他明确可用角色有机会接力。
        if (specialReady && !record.TrialAttempted)
        {
            relay.CdProbe.Invalidate();
            record.ReadyObserved = true;
            record.LiveCdChecked = true;
            record.CdObservedAt = now;
            record.ReadyAt = DateTime.MinValue;
            record.BackgroundProbeAfter = DateTime.MinValue;
            return avatar.Name == "瓦雷莎" || now >= record.ProbeAfter ? TravelAvailability.Ready : TravelAvailability.CheckingCooldown;
        }

        // 取已经完成的结果即可，绝不 await。试放成功时已作废旧 OCR；失败时施放前的正 CD 仍可作参考，
        // 但施放前的空/异常读数不能证明试放失败原因，必须补采松键后的新图。
        bool normalIcon = avatar.Name != TeapotRelayDecisions.Anastasya ||
            ReadAnastasyaIcon(frame) == AnastasyaHurryIcon.State.ReadyIcon;
        // 两点需各自确认，才能比较施放前后消耗。双灰/漏检时不因 CD 未识别盲放，下一帧亮点立即优先。
        bool noVaresaCharge = avatar.Name == "瓦雷莎" && varesaCharges is not { BothKnown: true, ReadyCount: > 0 };
        if (relay.CdProbe.TryTake(avatar, out var observation))
        {
            record.CdWaitSince = DateTime.MinValue;
            var latest = ESkillCdTracker.GetLatestObservation(avatar.Name);
            if (observation.CapturedAt < avatar.LastSkillTime || observation.CapturedAt < record.CdObservedAt ||
                latest.HasValue && observation.CapturedAt < latest.Value.ObservedAt)
            {
                ResetLiveCd(record);
            }
            else
            {
                if (observation.Error != null)
                    Logger.LogDebug(observation.Error, "自动赶路：{Name} CD 识别失败，普通移动后复核", avatar.Name);
                bool beforeAttempt = record.TrialAttempted && observation.CapturedAt <= record.LastCast;
                if (TeapotRelayDecisions.ShouldReprobeAfterTrial(beforeAttempt, observation.Seconds, observation.CapturedAt, now))
                {
                    // 失败后旧帧 CD 已到期或无数字/异常，不据此重复试放；立即提交松 E 后的新帧。
                    ResetLiveCd(record);
                }
                else if (specialReady && record.TrialAttempted)
                {
                    // 特殊技能仍可用但本次未确认成功，允许其他就绪角色接力；否则稍后重试。
                    // 单个 CD 数字不能覆盖上车图标/剩余充能。
                    record.TrialAttempted = false;
                    if (avatar.Name == "瓦雷莎") record.Varesa.Reset();
                    record.ReadyObserved = true;
                    record.LiveCdChecked = false;
                    record.CdObservedAt = now;
                    record.ReadyAt = DateTime.MinValue;
                    record.BackgroundProbeAfter = now.AddSeconds(2);
                    record.ProbeAfter = now.AddMilliseconds(500);
                    return TravelAvailability.Unknown;
                }
                else if (observation.Seconds is double cd && cd > 0 && observation.Error == null)
                {
                    record.LiveCdChecked = true;
                    record.ReadyObserved = false;
                    record.CdObservedAt = observation.CapturedAt;
                    record.ReadyAt = observation.CapturedAt.AddSeconds(cd);
                    record.BackgroundProbeAfter = DateTime.MinValue;
                    avatar.RecordObservedRelayCooldown(cd, observation.CapturedAt);
                    record.TrialAttempted = false; // 到期时可再试一次，不必先等另一轮 OCR。
                    if (avatar.Name == "瓦雷莎") record.Varesa.Reset();
                    record.ProbeAfter = DateTime.MinValue;
                    record.NextCdProbeAt = DateTime.MinValue;
                    if (record.ReadyAt > now) return TeapotRelayDecisions.ActiveCooldown(record.ReadyAt, now);
                }
                else if (!record.TrialAttempted && normalIcon && !noVaresaCharge)
                {
                    // 初次出战图标延迟出现：无数字/异常不是一次失败试放，不能因此加 500ms 防抖。
                    ResetLiveCd(record);
                }
                else
                {
                    // 失败后仍没有可信 CD，限制重复尝试；不把无数字写成零 CD 或已成功施放。
                    record.LiveCdChecked = false;
                    record.ReadyObserved = false;
                    record.TrialAttempted = false;
                    if (avatar.Name == "瓦雷莎") record.Varesa.Reset();
                    record.NextCdProbeAt = now.AddMilliseconds(500);
                    record.BackgroundProbeAfter = now.AddSeconds(2);
                    if (record.ProbeAfter < record.NextCdProbeAt) record.ProbeAfter = record.NextCdProbeAt;
                    return TravelAvailability.Unknown;
                }
            }
        }

        var knownUntil = TeapotRelayDecisions.ForegroundCooldownUntil(record.LiveCdChecked, record.ReadyAt,
            record.CdObservedAt, avatar.LastSkillTime);
        if (knownUntil > now) return TeapotRelayDecisions.ActiveCooldown(knownUntil, now);
        // 未知或预计已到期，不阻塞首次安全试放。OCR 在确定启动的同一帧另行提交。
        if (!noVaresaCharge && TeapotRelayDecisions.CanTrialStartup(avatar.Name, normalIcon, record.TrialAttempted, knownUntil, record.ProbeAfter, now))
            return TravelAvailability.TrySkill;

        if (now < record.NextCdProbeAt) return TravelAvailability.CheckingCooldown;
        // 动作防抖只限制下一次按 E，不能推迟失败后的截图/读 CD。
        if (record.CdWaitSince == default) record.CdWaitSince = now;
        StartRelayCdProbe(relay, avatar, frame, now);
        // 失败后或图标未知依赖读数，但 OCR 长时间忙碌不能锁死接力。其它后台候选甚至未知也可有限探测。
        if (now - record.CdWaitSince >= TimeSpan.FromSeconds(2))
        {
            record.BackgroundProbeAfter = now.AddSeconds(2);
            return TravelAvailability.Unavailable;
        }
        return TravelAvailability.CheckingCooldown;
    }

    private static TravelAvailability BackgroundAvailability(TeapotRelayState relay, Avatar avatar, TravelRecord record, DateTime now)
    {
        if (now < record.ProbeAfter || now < record.BackgroundProbeAfter) return TravelAvailability.Unavailable;
        // 战斗后最新角色记录的优先级高于旧赶路就绪缓存。瓦雷莎单次 CD 不代表两个充能都耗尽。
        bool multiCharge = avatar.Name == "瓦雷莎";
        bool useBattleCd = !multiCharge && (record.CdObservedAt == default || avatar.LastSkillTime > record.CdObservedAt);
        var trusted = useBattleCd ? avatar.GetSkillCdSecondsV2() : null;
        var fallback = useBattleCd && trusted == null ? avatar.GetSkillCdSeconds() : 0;
        var tracked = multiCharge ? null : ESkillCdTracker.GetLatestObservation(avatar.Name);
        var skill = TeapotRelayDecisions.BackgroundCooldown(multiCharge, now, record.ReadyAt, record.ReadyObserved,
            record.CdObservedAt, avatar.LastSkillTime, trusted, fallback, tracked?.ObservedAt ?? default, tracked?.ReadyAt ?? default);
        return avatar.Name == "玛薇卡" ? relay.BoardAccess.Background(skill, now, avatar.LastSkillTime) : skill;
    }

    internal static GIActions SwitchMemberAction(int index) => index switch
    {
        1 => GIActions.SwitchMember1, 2 => GIActions.SwitchMember2,
        3 => GIActions.SwitchMember3, 4 => GIActions.SwitchMember4,
        5 => GIActions.SwitchMember5, _ => throw new InvalidOperationException("无效的队伍角色索引")
    };

    // 普通地面切换只发一次角色键。主循环继续定位和转向，下一张独立画面确认身份后才允许技能输入。
    private void BeginGroundSwitch(Avatar target, TeapotRelayState relay, TeapotHurryOnState point, long frameTick)
    {
        ct.ThrowIfCancellationRequested();
        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
        InputHub.Foreground.SimulateAction(GIActions.ElementalSkill, KeyType.KeyUp);
        target.CombatScenes.UpdateTrySwitchTarget(target.Index);
        InputHub.Foreground.SimulateAction(SwitchMemberAction(target.Index));
        point.PendingGroundSwitch = target;
        point.SwitchFrameTick = frameTick;
        point.SuppressOrdinarySprint();
        relay.SwitchAfter = DateTime.UtcNow.AddSeconds(1);
    }

    private async Task<bool> SwitchRelayAvatarAsync(Avatar target, TeapotRelayState relay, TeapotHurryOnState point)
    {
        await point.StopRelayActionAsync(ct);
        InputHub.ReleaseAll();
        var previous = relay.LastActive;
        int previousEatCount = PathingConditionConfig.AutoEatCount;
        var switched = target.TrySwitch(3, needLog: false);
        await Delay(100, ct);
        relay.SwitchAfter = DateTime.UtcNow.AddSeconds(1);
        using var frame = CaptureToRectArea();
        bool targetConfirmed = Bv.IsInMainUi(frame) && target.CombatScenes.GetActiveAvatarIndex(frame, relay.ActiveCheck) == target.Index;
        if (!switched || !targetConfirmed)
            targetConfirmed = await RecoverFailedTravelReviveAsync(target, previousEatCount, targetConfirmed, frame);
        if (!targetConfirmed)
        {
            relay.Record(target.Name).ProbeAfter = point.ContinuousGroundMovement
                ? point.GroundSwitchRetryAfter(target.Name, DateTime.UtcNow) : DateTime.UtcNow.AddSeconds(3);
            Logger.LogInformation("自动赶路：接力切换 {Name} 未确认，普通移动后再试", target.Name);
            return false;
        }
        if (previous != null && previous != target.Name)
        {
            var previousRecord = relay.Record(previous);
            previousRecord.Active = false;
            previousRecord.Mavuika.Reset();
            previousRecord.SprintStarted = false;
            previousRecord.LastAnastasyaSprintTick = null;
            if (previous == "瓦雷莎") previousRecord.Varesa.Reset();
            ResetLiveCd(previousRecord);
        }
        var targetRecord = relay.Record(target.Name);
        targetRecord.Mavuika.Reset();
        if (target.Name == "玛薇卡") targetRecord.Active = false;
        ResetLiveCd(targetRecord);
        targetRecord.TrialAttempted = false;
        if (target.Name == "瓦雷莎") ResetVaresaTravel(targetRecord);
        targetRecord.ProbeAfter = DateTime.MinValue;
        relay.LastActive = target.Name;
        point.ResetRelayMotion();
        relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
        Logger.LogInformation("自动赶路：接力 {From} → {To}", previous ?? "普通移动", target.Name);
        return true;
    }

    private async Task<bool> StartRelaySkillAsync(Avatar avatar, TravelRecord record, CancellationToken token,
        VaresaCharges? varesaBefore = null, Func<bool>? canPress = null)
    {
        token.ThrowIfCancellationRequested();
        if (canPress != null && !canPress()) return false;
        record.ReadyObserved = false;
        ResetLiveCd(record);
        record.TrialAttempted = true;
        record.LastCast = DateTime.UtcNow;
        record.ProbeAfter = record.LastCast.AddMilliseconds(500);
        if (avatar.Name == "瓦雷莎")
        {
            var before = varesaBefore ?? default;
            record.Varesa.BeginAttempt(before, Environment.TickCount64);
            Logger.LogInformation("自动赶路：瓦雷莎 启动长 E，当前可用充能 {Count}，两点均确认 {Known}", before.ReadyCount, before.BothKnown);
        }
        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
        if (avatar.Name is "瓦雷莎" or TeapotRelayDecisions.Anastasya)
            await SimulateHoldActionAsync(GIActions.ElementalSkill, avatar.Name == "瓦雷莎" ? 300 : 600, token);
        else
            InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
        await Delay(400, token);
        // 技能启动后观察新画面，允许动画/UI 延迟；失败不记满 CD。
        for (int attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var frame = CaptureToRectArea();
            if (IsPossessed(frame)) return false;
            if (!Bv.IsInMainUi(frame) || !avatar.IsActive(frame))
            {
                await Delay(200, token);
                continue; // 动画遮挡时允许复核，但不重新按技能。
            }
            VaresaCharges? observedCharges = avatar.Name == "瓦雷莎" ? ReadTeapotVaresaCharges(frame) : null;
            bool? observedTravel = observedCharges.HasValue ? record.Varesa.Observe(observedCharges.Value, VaresaBarVisible(frame), Environment.TickCount64) : null;
            if (IsRelayTravelActive(avatar, frame, record, observedTravel))
            {
                avatar.LastSkillTime = record.LastCast;
                record.ReadyAt = DateTime.MinValue; // 等实际结束后读取 CD，不把持续时间当冷却。
                if (observedCharges.HasValue)
                    Logger.LogInformation("自动赶路：瓦雷莎 充能消耗已确认，剩余可用充能 {Count}，两点均确认 {Known}", observedCharges.Value.ReadyCount, observedCharges.Value.BothKnown);
                Logger.LogInformation("自动赶路：{Name} 技能赶路已确认", avatar.Name);
                return true;
            }
            await Delay(200, token);
        }
        record.ProbeAfter = DateTime.UtcNow.AddMilliseconds(500);
        Logger.LogInformation("自动赶路：{Name} 技能状态未确认，检查并行 CD 读数或补读", avatar.Name);
        return false;
    }

    private async Task StartAnastasyaSprintAsync(Avatar avatar, TravelRecord record, TeapotTravelDistance distance, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (record.SprintStarted) return;
        // 主路线独占 W 和转向；此动作只操作冲刺，不在接近/恢复期间重新按 W。
        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
        for (int i = 0; i < 3; i++)
        {
            // 已激活技能的启动序列可跨兼容节点；等待新路点采样，不用旧距离补按，也不重启前面已完成的脉冲。
            long deadline = Environment.TickCount64 + 500;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (distance.TryReadIceSprint(Environment.TickCount64, out var reason))
                {
                    using var frame = CaptureToRectArea();
                    if (IsPossessed(frame)) return;
                    if (!Bv.IsInMainUi(frame) || !avatar.IsActive(frame))
                    {
                        await Delay(100, token);
                        return;
                    }
                    if (distance.TryReadIceSprint(Environment.TickCount64, out reason)) break;
                }
                if (reason == "已进入制动区") return;
                if (Environment.TickCount64 >= deadline)
                {
                    Logger.LogDebug("[赶路距离] {Avatar} 启动冲刺第 {Press} 次等待新定位超时，{Reason}", avatar.Name, i + 1, reason);
                    return;
                }
                await Task.Delay(50, token);
            }
            token.ThrowIfCancellationRequested();
            if (i < 2)
                InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
            else
            {
                // 最后一次需要持续冲刺约 0.8 秒；取消或异常时由长按助手保证松键。
                await SimulateHoldActionAsync(GIActions.SprintMouse, TeapotRelayDecisions.AnastasyaStartupSprintHoldMs, token);
                record.LastAnastasyaSprintTick = Environment.TickCount64;
            }
            await Delay(150, token);
        }
        record.SprintStarted = true; // 三次实际发出后才记录；暂时遮挡则下帧可继续补发。
    }

    private async Task RunAnastasyaStartupAsync(Avatar avatar, TravelRecord record, bool activateSkill,
        TeapotTravelDistance distance, CancellationToken token)
    {
        if (!activateSkill || await StartRelaySkillAsync(avatar, record, token))
            await StartAnastasyaSprintAsync(avatar, record, distance, token);
    }

    // true：已切人/按技能，主循环下一帧重新定位；false：照常继续导航与移动。
    private async Task<bool> ExecuteTeapotRelayAsync(TeapotRelayState relay, TeapotHurryOnState point,
        WaypointForTrack waypoint, Waypoint? next, double? nextDistance, double distance, Point2f position,
        ImageRegion frame, int num, bool yellowBlood, string originalMove, bool freshPosition, long frameTick)
    {
        ct.ThrowIfCancellationRequested();
        freshPosition &= point.TravelDistance.TryRead(Environment.TickCount64, -1, out _, out _);
        if (_combatScenes == null || yellowBlood || !Bv.IsInMainUi(frame) || position == default || distance > 500)
        {
            await point.StopRelayActionAsync(ct);
            relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
            point.HurryOnLogo = point.SprintMouseLogo = true;
            return false;
        }
        var candidates = ResolveRelayCandidates(relay);
        var activeIndex = _combatScenes.GetActiveAvatarIndex(frame, relay.ActiveCheck);
        if (point.PendingGroundSwitch is { } pendingTarget)
        {
            if (!freshPosition || !ContinuousForwardFrameSafe(frame))
            {
                point.PendingGroundSwitch = null;
                relay.Record(pendingTarget.Name).ProbeAfter = DateTime.UtcNow.AddSeconds(3);
                StopUntrustedMovement();
                return true;
            }
            // 单帧出战位漏检不等于失败；沿用原切换窗口，期间只走路，不按技能。
            if (TeapotRelayDecisions.WaitForGroundSwitch(point.SwitchFrameTick, frameTick, Environment.TickCount64,
                    activeIndex == pendingTarget.Index)) return false;
            point.PendingGroundSwitch = null;
            if (frameTick <= point.SwitchFrameTick || activeIndex != pendingTarget.Index)
            {
                relay.Record(pendingTarget.Name).ProbeAfter = point.GroundSwitchRetryAfter(pendingTarget.Name, DateTime.UtcNow);
                point.RestoreOrdinarySprint();
                Logger.LogInformation("自动赶路：接力切换 {Name} 未确认，普通移动后再试", pendingTarget.Name);
                return false;
            }
            if (pendingTarget.Name == "玛薇卡") relay.BoardAccess.ConsumeForSwitch(pendingTarget.LastSkillTime);
            if (pendingTarget.Name == TeapotRelayDecisions.Anastasya)
                Logger.LogDebug("自动赶路：冰神切换已确认，剩余 {Distance:F1}，配置启动距离 {Minimum}，图标 {Icon}",
                    distance, PartyConfig.GetTeapotDistance(pendingTarget.Name), ReadAnastasyaIcon(frame));
            Logger.LogInformation("自动赶路：接力 {From} → {To}", relay.LastActive ?? "普通移动", pendingTarget.Name);
        }
        if (activeIndex < 1 || activeIndex > _combatScenes.AvatarCount)
        {
            await point.StopRelayActionAsync(ct);
            // 跳跃窗口内出战位短暂漏检不清除四秒计时，但没有确认身份时绝不发送退出技能。
            var sample = freshPosition ? position : default;
            relay.Stall.Observe(sample.X, sample.Y, TimeSpan.FromMilliseconds(Environment.TickCount64), false,
                allowJumpGrace: TeapotRelayDecisions.GroundTravel(originalMove) &&
                    InputHub.Foreground.IsKeyDown(GIActions.MoveForward.ToActionKey().ToVK()));
            return false;
        }
        var current = _combatScenes.SelectAvatar(activeIndex);
        var active = candidates.Contains(current.Name) ? current : null;
        var now = DateTime.UtcNow;
        var motion = Bv.GetMotionStatus(frame);
        bool eligible = !CannotUseHurryConfirm(frame) && !SwimmingConfirm(frame);
        bool canSwitch = motion == MotionStatus.Normal && eligible;
        var turnTooSharp = RelayTurnTooSharp(waypoint, next, current.Name);
        bool groundMove = TeapotRelayDecisions.GroundTravel(originalMove) || point.CarryWalk;
        // 选人、切人、首按共用配置距离。切人和技能复核不额外抬高门槛。
        int StartupDistance(string name) => PartyConfig.GetTeapotDistance(name);
        bool Approaches(string name, bool starting = false) => groundMove
            ? point.NeedsGroundExit(GroundPlan(point, waypoint, next, nextDistance, name), name, distance, starting)
            : !point.Bridges(next, name) && TeapotRelayDecisions.ApproachingNonGround(
                PartyConfig.TravelMode, waypoint, next, nextDistance, distance, name, StartupDistance(name),
                RelayTurnTooSharp(waypoint, next, name), _MwkFly, starting);
        // 普通移动可以直接到点。只有已启动的技能需要收尾，不能因为候选都太近而切回行走位。
        point.RelayApproaching |= !groundMove && freshPosition && candidates.Length > 0 && candidates.All(name => Approaches(name, starting: true));
        if (relay.LastActive != current.Name)
        {
            bool pending = !point.SoloAction.IsCompleted;
            await point.StopRelayActionAsync(ct);
            point.ResetRelayMotion();
            relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
            if (relay.LastActive != null)
            {
                var old = relay.Record(relay.LastActive);
                if (relay.LastActive == "玛薇卡" && old.Mavuika.Active && !old.Mavuika.Missing)
                    relay.BoardAccess.RememberRide(old.LastActiveSeen);
                old.Active = old.SprintStarted = old.ReadyObserved = false;
                old.Mavuika.Reset();
                old.LastAnastasyaSprintTick = null;
                if (relay.LastActive == "瓦雷莎") old.Varesa.Reset();
                ResetLiveCd(old);
            }
            var currentRecord = relay.Record(current.Name);
            currentRecord.Mavuika.Reset();
            if (current.Name == "玛薇卡") currentRecord.Active = false;
            ResetLiveCd(currentRecord);
            currentRecord.TrialAttempted = false;
            if (current.Name == "瓦雷莎") ResetVaresaTravel(currentRecord);
            currentRecord.ProbeAfter = DateTime.MinValue; // 当前帧已确认出战，不再受此前切人失败的冷却限制。
            relay.LastActive = current.Name;
            if (pending) { await Delay(100, ct); return true; }
        }
        if (active == null && candidates.Length == 0) return false;

        // 在后台技能动作检查之前采样，避免玛薇卡/冰神连续异步动作使四秒窗口收不到坐标。
        bool groundRoute = groundMove && eligible;
        bool groundTravel = groundRoute && canSwitch;
        VaresaCharges? varesaCharges = null;
        bool varesaBar = false;
        bool? confirmedTravel = null;
        var mavuikaIcon = active?.Name == "玛薇卡" && point.SoloAction.IsCompleted
            ? await ReadMavuikaTravelIconAsync(active, frame,
                relay.Record(active.Name).Mavuika.AwaitingBoardConfirmation(Environment.TickCount64), ct)
            : TeapotMavuikaIcon.Unknown;
        if (active?.Name == "玛薇卡" && point.SoloAction.IsCompletedSuccessfully && !point.MavuikaActivationObserved)
        {
            var ride = relay.Record(active.Name).Mavuika;
            mavuikaIcon = freshPosition ? ride.FilterTravelIcon(mavuikaIcon, frameTick) : TeapotMavuikaIcon.Unknown;
            if (freshPosition && ride.PendingArrow && mavuikaIcon == TeapotMavuikaIcon.Unknown)
            {
                // 未按 E 的单帧箭头不能授权跳飞，也不能交给普通跳跃/滑翔抢按空格。
                point.HoldMavuikaSpace(frameTick);
                Logger.LogDebug("自动赶路：玛薇卡未按 E，等待下车箭头连续确认，剩余距离 {Distance:F1}", distance);
                // 继续脱困采样和低血检查；未决箭头只保留有界复核资格，不授权上车。
            }
        }
        if (active != null && groundRoute && point.SoloAction.IsCompleted && !point.RelayStartupActionOwned)
        {
            if (active.Name == "瓦雷莎")
            {
                // 刚切出来即使已有夜魂条也不算疾冲；当前两点可直接用于本帧调度和实际试放基线。
                varesaCharges = ReadTeapotVaresaCharges(frame);
                varesaBar = VaresaBarVisible(frame);
                confirmedTravel = relay.Record(active.Name).Varesa.Observe(varesaCharges.Value, varesaBar, Environment.TickCount64);
            }
            else confirmedTravel = active.Name == "玛薇卡" ? mavuikaIcon == TeapotMavuikaIcon.Riding : IsTeapotTravelActiveByFrame(active, frame);
        }
        if (await HandleTeapotStallAsync(relay.Stall, point, waypoint, originalMove, position, distance,
                freshPosition, groundTravel, groundRoute, active, frame, frameTick, confirmedTravel))
        {
            // 保留原有的接力试放间隔，实际技能记录由停车确认成功后统一清理。
            if (point.StallExit != null && active != null) relay.Record(active.Name).ProbeAfter = now.AddSeconds(2);
            return false;
        }

        // 四个接力角色的受控动作未结束时允许定位、视角调整，但禁止切换或启动第二个动作。
        if (!point.SoloAction.IsCompleted)
        {
            // 新技能本身可能改变运动图标（如希诺宁滑轮），不能把这种已确认的赶路态当成失常而中断确认。
            // 单次位置短暂回退也不抢松 E；实际失去定位/打开地图已有主流程提前收回动作的保护。
            // 路线飞行不是地面停车：余程不足 40 时也不能抢断计时并在空中按 E。真实到点由主循环收尾。
            bool approaching = !point.MavuikaRouteFlightBusy &&
                (point.RelayApproaching || freshPosition && active != null && Approaches(active.Name, point.StartingTravel));
            if (!approaching && eligible && point.IceSkillStarting && active?.Name == TeapotRelayDecisions.Anastasya &&
                motion == MotionStatus.Normal) return false;
            if (!approaching && eligible && (!point.RelayStartupActionOwned ||
                groundRoute && (canSwitch || active != null && (active.Name == "瓦雷莎"
                    ? VaresaBarVisible(frame) // 只允许短暂确认过程继续；夜魂条本身仍不能晋升 Active。
                    : IsTeapotTravelActiveByFrame(active, frame))))) return false;
            await point.StopRelayActionAsync(ct, flightStopReason: approaching ? "接近节点" : null);
            await Delay(100, ct);
            return true;
        }
        if (point.RelayStartupActionOwned)
        {
            // 动作已完成：成功则施放前 OCR 作废；失败则保留同一出战位并行读数。
            // 重新取帧后再决定接力，当前 frame 可能仍是 E/右键松开前画面。
            bool success = active != null && relay.Record(active.Name).Active;
            await point.StopRelayActionAsync(ct, discardCooldownProbe: success || active == null);
            return true;
        }
        await point.SoloAction; // 子任务异常必须由路线主流程处理。
        var mavuikaStartup = point.MavuikaStartupResult;
        point.MavuikaStartupResult = null;
        if (active?.Name == "玛薇卡" && mavuikaStartup is { } result)
        {
            var record = relay.Record(active.Name);
            record.TrialAttempted = result.Presses > 0;
            record.MavuikaSkillPressed = result.SkillPressSent;
            if (record.TrialAttempted)
            {
                record.LastCast = point.MavuikaFirstPressAt;
                record.ProbeAfter = record.LastCast.AddSeconds(1);
            }
            if (result.Outcome != MavuikaBoardOutcome.Confirmed)
            {
                record.ProbeAfter = now.AddMilliseconds(result.Presses > 0 ? 1000 : 500);
                record.BackgroundProbeAfter = now.AddSeconds(2);
                record.CdWaitSince = now;
            }
        }
        if (point.MavuikaActivationObserved)
        {
            point.MavuikaActivationObserved = false;
            if (active?.Name == "玛薇卡")
            {
                var record = relay.Record(active.Name);
                record.Mavuika.Observe(TeapotMavuikaIcon.Riding, point.MavuikaActivationTick);
                record.LastActiveSeen = DateTime.UtcNow;
                relay.CdProbe.Invalidate();
                if (record.TrialAttempted)
                {
                    // 已有战技的上车 E 不重记战技施放时间；只有本轮真正发过第一段战技 E 才更新。
                    if (record.MavuikaSkillPressed && record.LastCast > active.LastSkillTime)
                        active.LastSkillTime = record.LastCast;
                    record.TrialAttempted = false;
                    record.ReadyAt = DateTime.MinValue;
                    ResetLiveCd(record);
                }
            }
        }
        if (!eligible)
        {
            relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
            point.HurryOnLogo = point.SprintMouseLogo = true;
            return false;
        }

        bool travelActive = active != null && (active.Name == "玛薇卡"
            ? ObserveRelayMavuika(relay, active, frame, relay.Record(active.Name), mavuikaIcon, frameTick, distance)
            : IsRelayTravelActive(active, frame, relay.Record(active.Name), groundRoute ? confirmedTravel : null));
        if (travelActive && active?.Name != "玛薇卡") relay.CdProbe.Invalidate(); // 玛薇卡失识期间允许实际 CD 复核。
        // 摩托飞行交回滑翔后不再重启上车或按 E；到点仍执行原路线的落地动作。
        if (originalMove == MoveModeEnum.Fly.Code && point.MavuikaRouteHandled) return false;
        // 慢走期间只观察自然结束和脱困，停车由主寻路按下一段的距离、转角和动作决定。
        if (point.CarryWalk && !travelActive) return false;
        bool incompatibleActive = !point.CarryWalk && travelActive && active != null && !TeapotRelayDecisions.CanTravel(active.Name, originalMove, _MwkFly);

        // 刚确认的地面技能由下一帧停车入口接管，不能在接力调度里另外按 E 并等待 200ms。
        if (groundMove && freshPosition && travelActive && active != null && Approaches(active.Name) &&
            TeapotTravelStopState.CanReviewDuringNavigation(waypoint, originalMove, active.Name)) return false;
        point.RelayApproaching |= freshPosition && travelActive && active != null && Approaches(active.Name);
        if (point.RelayApproaching || incompatibleActive)
        {
            await point.StopRelayActionAsync(ct);
            point.HurryOnLogo = false; // 接近状态继续禁止再次开启特殊赶路技能。
            if (!travelActive || active == null)
            {
                // 已退出技能，普通移动重新按路线模式冲刺；战斗点大于5的原规则不再被接近锁存覆盖。
                if (TeapotRelayDecisions.CanRestoreApproachSprint(PartyConfig.TravelMode, waypoint, originalMove, canSwitch, travelActive))
                    point.RestoreOrdinarySprint();
                else point.SuppressOrdinarySprint();
                // 回归行走位仅在确认无需技能且可切换时尝试一次，不抢接力和生存恢复。
                bool ordinaryGroundContinuation = ContinuousTeapot && ContinuousTravelDecisions.PlainPath(waypoint) &&
                    ContinuousTravelDecisions.PlainPath(next) && !turnTooSharp;
                if (point.RelayApproaching && !ordinaryGroundContinuation && canSwitch && !point.RelayApproachSwitchAttempted &&
                    int.TryParse(PartyConfig.MainAvatarIndex, out int walkIndex) && walkIndex >= 1 && walkIndex <= _combatScenes.AvatarCount && walkIndex != activeIndex)
                {
                    point.RelayApproachSwitchAttempted = true;
                    await SwitchRelayAvatarAsync(_combatScenes.SelectAvatar(walkIndex), relay, point);
                    return true;
                }
                if (!point.SprintMouseLogo) InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                return false;
            }
            point.SuppressOrdinarySprint();
            InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
            var activeRecord = relay.Record(active.Name);
            // 冰神不能爬墙：已知攀爬动作前退出；普通接近仅减速，不因距离强制在水面切人。
            if (active.Name == "瓦雷莎" && activeRecord.Varesa.DashConfirmed)
            {
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                ResetVaresaTravel(activeRecord);
                if (ContinuousTeapot)
                {
                    point.StallPauseUntil = Environment.TickCount64 + 300;
                    point.StallSuppressSprint = true;
                    return false; // 必要刹车期间仍进行定位与旋转，不在寻路帧等待 300ms。
                }
                await Delay(300, ct);
                return true;
            }
            if (!point.UseGroundAirGuard && active.Name == "玛薇卡" && motion == MotionStatus.Fly && originalMove != MoveModeEnum.Fly.Code && now >= activeRecord.ProbeAfter)
            {
                activeRecord.ProbeAfter = now.AddSeconds(1);
                Logger.LogInformation("自动赶路：玛薇卡 接近或路段不兼容，剩余距离 {Distance:F1}，尝试落地", distance);
                InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                await Delay(300, ct);
                return true;
            }
            if ((active.Name == "玛薇卡" && mavuikaIcon == TeapotMavuikaIcon.Riding &&
                    !activeRecord.Mavuika.DismountSettling(frameTick) &&
                    ContinuousTravelDecisions.FreshArrivalFrame(frameTick, Environment.TickCount64) ||
                active.Name == "希诺宁" || active.Name == TeapotRelayDecisions.Anastasya &&
                (incompatibleActive || next?.MoveMode == MoveModeEnum.Climb.Code) && ReadAnastasyaIcon(frame) == AnastasyaHurryIcon.State.TravelIcon)
                && canSwitch && now >= activeRecord.ProbeAfter)
            {
                activeRecord.ProbeAfter = now.AddSeconds(1);
                Logger.LogInformation("自动赶路：{Name} {Reason}，剩余距离 {Distance:F1}，主动按 E 退出赶路",
                    active.Name, incompatibleActive ? "路段不兼容" : turnTooSharp ? "急转弯" : "接近节点", distance);
                if (active.Name == "玛薇卡")
                {
                    activeRecord.Mavuika.MarkDismount(Environment.TickCount64);
                    await PressMavuikaExitAsync(ct, Delay);
                }
                else InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                await Delay(200, ct);
                return true;
            }
            return false;
        }

        point.HurryOnLogo = true;
        if (travelActive && (active?.Name is "瓦雷莎" or TeapotRelayDecisions.Anastasya))
            point.SuppressOrdinarySprint();
        else if (!travelActive && !point.SprintMouseLogo)
            point.RestoreOrdinarySprint();
        else
        {
            point.SprintMouseLogo = true;
            if (travelActive) point.OrdinarySprintAfterTravel = false;
        }
        if (!point.SprintMouseLogo) InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
        // 小道具到期时，已完成的动作让出一帧给正常道具入口，避免连续后台启动使其一直饥饿。
        if (groundRoute && PathingGadgetDue) return false;
        if (travelActive && active != null && (point.CarryWalk || TeapotRelayDecisions.CanTravel(active.Name, originalMove, _MwkFly)))
        {
            if (active.Name == TeapotRelayDecisions.Anastasya)
            {
                if (!relay.Stall.CanResumeTravel(active.Name, TimeSpan.FromMilliseconds(Environment.TickCount64))) return false;
                var r = relay.Record(active.Name);
                if (!r.SprintStarted)
                {
                    if (groundTravel && freshPosition)
                        point.TryStartRelayStartupAction(token => RunAnastasyaStartupAsync(active, r, false, point.TravelDistance, token), ct);
                    return false; // 启动冲刺的 800ms 长按期间仍继续定位、转向。
                }
                // 仅在确认为冰神长 E 赶路状态、能正常前进时周期点按；靠近、切人及脱困分支均在前面让位。
                var tick = Environment.TickCount64;
                if (groundTravel && freshPosition && TeapotRelayDecisions.IsAnastasyaSprintDue(
                        r.LastAnastasyaSprintTick, tick, PartyConfig.AnastasyaSprintIntervalSeconds) &&
                    ReadAnastasyaIcon(frame) == AnastasyaHurryIcon.State.TravelIcon &&
                    point.TravelDistance.TryRead(Environment.TickCount64,
                        GroundPlan(point, waypoint, next, nextDistance, active.Name).LocalExitDistance, out _, out _))
                {
                    InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                    r.LastAnastasyaSprintTick = Environment.TickCount64;
                    await Delay(100, ct);
                    return true;
                }
            }
            if (active.Name == "玛薇卡" && freshPosition && (mavuikaIcon == TeapotMavuikaIcon.Riding ||
                    point.MwktiaoIn || originalMove == MoveModeEnum.Fly.Code && _MwkFly) && !point.CarryWalk)
            {
                point.HurryOnLogo = true;
                // 计划飞行仍由原飞行像素/起落逻辑收尾，暂时失识也不会补按上车 E。
                await ExecuteTeapotHurryOnAsync(waypoint, next, nextDistance, distance, active, frame, num,
                    false, false, true, "", point, mavuikaRideProtected: true, observedMavuika: mavuikaIcon,
                    mavuikaRideState: relay.Record(active.Name).Mavuika);
            }
            else if (active.Name == "瓦雷莎") relay.Record(active.Name).SprintStarted = true;
            return false;
        }
        if (!canSwitch || !freshPosition) return false;
        if (active?.Name == "玛薇卡" && relay.Record(active.Name) is { } pendingMavuika &&
            (pendingMavuika.Mavuika.AwaitingBoardConfirmation(Environment.TickCount64) ||
             TeapotRelayDecisions.AwaitingMavuikaStart(pendingMavuika.TrialAttempted, pendingMavuika.LastCast, now)))
            return false; // 保留启动确认时间，即使已跑过启动距离；普通移动不等待 OCR。
        // 后台上车线索只决定是否切回复核，不改变启动距离。
        var mavuika = candidates.Contains("玛薇卡") ? _combatScenes.SelectAvatar("玛薇卡") : null;
        double Remaining(string name) => groundMove ? GroundPlan(point, waypoint, next, nextDistance, name).Remaining(distance) : distance;
        bool StartDistanceValid(string name)
        {
            var plan = GroundPlan(point, waypoint, next, nextDistance, name);
            return groundMove && plan.Span.HasValue
                ? point.TravelDistance.TryStart(Environment.TickCount64, plan, name, out _)
                : point.TravelDistance.TryRead(Environment.TickCount64, StartupDistance(name), out _, out _);
        }
        var startupTime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        bool CanStart(string name) => relay.Stall.CanResumeTravel(name, startupTime) &&
            TeapotRelayDecisions.CanTravel(name, originalMove, _MwkFly) &&
            !Approaches(name, starting: true) && (name != "玛薇卡" || mavuika != null) &&
            (!groundMove || !GroundPlan(point, waypoint, next, nextDistance, name).StartConflictsWithExit(distance)) &&
            (!groundMove || point.RouteFor(name) == null || StartDistanceValid(name));
        var possible = TeapotRelayDecisions.StartupCandidates(relay.Primary, relay.Secondary,
            candidates, distance, StartupDistance, CanStart, groundMove && point.GroundRoute.HasValue ? Remaining : null);
        TravelAvailability Availability(string name)
        {
            var avatar = _combatScenes.SelectAvatar(name);
            if (avatar == null) return TravelAvailability.Unavailable;
            var record = relay.Record(name);
            return avatar.Index == activeIndex ? ReadRelayAvailability(relay, avatar, frame, record, now, varesaCharges, mavuikaIcon)
                : BackgroundAvailability(relay, avatar, record, now);
        }
        // 单帧只探测一次，避免 Choose 的多次筛选重复 OCR。
        var statuses = possible.ToDictionary(name => name, Availability);
        var chosen = TeapotRelayDecisions.Choose(current.Name, possible, name => statuses[name],
            preferMavuikaCheck: relay.Primary == "玛薇卡");
        if (chosen == null)
        {
            if (!point.RelayDecisionLogged && candidates.Length > 0 && groundMove && point.GroundRoute.HasValue && possible.Length == 0)
            {
                var role = candidates[0];
                var plan = GroundPlan(point, waypoint, next, nextDistance, role);
                if (plan.Span is { } span && point.TravelDistance.TryRead(Environment.TickCount64, -1, out var sample, out _))
                {
                    point.RelayDecisionLogged = true;
                    Logger.LogDebug("连续赶路：{Role} 本点不启动，当前余程 {Distance:F1}，累计 {Total:F1}，启动需超过 {Minimum:F1}，边界 {Reason}",
                        role, distance, plan.Remaining(distance), plan.StartMinimum(role, sample!.ClosingSpeed), span.End);
                }
            }
            if (!point.RelayDecisionLogged && candidates.Length > 0 && distance > candidates.Min(StartupDistance))
            {
                point.RelayDecisionLogged = true;
                Logger.LogDebug("自动赶路：本点暂用普通移动，余程 {Distance:F1}，移动 {Move}，动作 {Action}，候选 {Status}",
                    distance, originalMove, waypoint.Action, string.Join(" / ", candidates.Select(name =>
                        $"{name}:{(statuses.TryGetValue(name, out var status) ? status.ToString() : "路段或距离不符")}")));
            }
            return false;
        }
        var target = _combatScenes.SelectAvatar(chosen);
        if (target == null) return false;
        bool continuousStart = groundMove && point.RouteFor(chosen).HasValue;
        if (continuousStart ? !StartDistanceValid(chosen) :
            !TryTravelDistance(point, chosen, "接力启动/切人", distance, StartupDistance(chosen), out _)) return false;
        void LogStart(string action)
        {
            if (continuousStart && point.RouteFor(chosen) is { } route)
                Logger.LogDebug("连续赶路：{Role} {Action}，本点余程 {Distance:F1}，前方 {Points} 点，累计 {Total:F1}，边界 {Reason}",
                    chosen, action, distance, route.Points, Remaining(chosen), route.End);
        }
        if (target.Index != activeIndex)
        {
            if (now < relay.SwitchAfter) return false;
            LogStart("切换");
            if (relay.Primary == "玛薇卡" && chosen != relay.Primary && candidates.Contains(relay.Primary))
            {
                var minimum = StartupDistance(relay.Primary);
                string reason = !CanStart(relay.Primary) ? "路段不符或已接近停车区" :
                    Remaining(relay.Primary) <= minimum ? "距离不足" : statuses.TryGetValue(relay.Primary, out var status) ? status.ToString() : "未入选";
                Logger.LogDebug("[赶路距离] 改选 {Role}，玛薇卡 {Reason}，剩余 {Distance:F1}，配置启动距离 {Minimum:F1}，战技剩余估算 {Cd:F2} 秒，{Icon}",
                    chosen, reason, distance, minimum, mavuika?.GetSkillCdSeconds(),
                    current.Name == "玛薇卡" ? mavuikaIcon.ToString() : "后台未见图标");
            }
            if (chosen == "玛薇卡")
            {
                if (statuses[chosen] is TravelAvailability.Reboard or TravelAvailability.CheckBoard)
                    Logger.LogDebug("自动赶路：玛薇卡 {Reason}，切回后复核上车图标，剩余距离 {Distance:F1}，战技剩余估算 {Cd:F2} 秒",
                        statuses[chosen] == TravelAvailability.Reboard ? "近期可上车" : "待核实能否上车", distance, target.GetSkillCdSeconds());
            }
            if (groundMove && !turnTooSharp && point.ContinuousGroundMovement && ForwardKeyDown() && ContinuousForwardFrameSafe(frame))
            {
                BeginGroundSwitch(target, relay, point, frameTick);
                return false;
            }
            if (await SwitchRelayAvatarAsync(target, relay, point) && chosen == "玛薇卡")
                relay.BoardAccess.ConsumeForSwitch(target.LastSkillTime);
            return true;
        }
        var targetRecord = relay.Record(chosen);
        var startup = statuses[chosen];
        if (startup is not (TravelAvailability.Ready or TravelAvailability.TrySkill or TravelAvailability.Reboard)) return false;

        // 同一帧先复制 CD 小图并提交后台 OCR，再直接启动技能。推断可用/试放时做并行识别；明确有充能或上车图标无需 OCR。
        ResetLiveCd(targetRecord);
        targetRecord.ReadyObserved = false;
        if (startup == TravelAvailability.TrySkill)
            StartRelayCdProbe(relay, target, frame, now); // 同一出战位已有未完成的读屏时直接复用，不等待也不排队。
        else
            relay.CdProbe.Invalidate();
        if (!StartDistanceValid(chosen)) return false;
        LogStart("启动");
        bool CanPress() => !point.TravelStopRequested && !point.MovementEnded && StartDistanceValid(chosen);
        if (chosen == "玛薇卡")
        {
            relay.BoardAccess.Observe(TeapotMavuikaIcon.Unknown, now);
            // 调度不是已按 E。后台动作和实际按键保护负责互斥；起手复核失败时下帧即可重新读图。
            targetRecord.MavuikaSkillPressed = false;
            point.HurryOnLogo = true;
            await ExecuteTeapotHurryOnAsync(waypoint, next, nextDistance, distance, target, frame, num,
                false, false, true, "", point, frameTick, observedMavuika: mavuikaIcon, mavuikaRideState: targetRecord.Mavuika);
            return false;
        }
        if (chosen == TeapotRelayDecisions.Anastasya)
        {
            if (point.TryStartRelayStartupAction(ActivateIceAsync, ct))
                Logger.LogDebug("自动赶路：冰神启动长 E，余程 {Distance:F1}，状态 {Status}", distance, startup);

            async Task ActivateIceAsync(CancellationToken token)
            {
                point.IceStartup = StartRelaySkillAsync(target, targetRecord, token, canPress: continuousStart ? CanPress : null);
                if (!await point.IceStartup) return;
                await StartAnastasyaSprintAsync(target, targetRecord, point.TravelDistance, token);
            }
        }
        else
            point.TryStartRelayStartupAction(token => StartRelaySkillAsync(target, targetRecord, token, varesaCharges,
                continuousStart ? CanPress : null), ct);
        return false; // 长 E、短 E、确认和启动冲刺期间均继续主寻路，不能 await 整段动作。
    }
}
