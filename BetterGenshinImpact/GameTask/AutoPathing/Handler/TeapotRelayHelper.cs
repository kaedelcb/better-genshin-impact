using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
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
        public DateTime ProbeAfter;
        public bool ReadyObserved;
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
        public string? LastActive;
        public bool ContinueAtNextPoint;
        public DateTime SwitchAfter;
        public Point2f? BlockSkillsAt;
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
        _teapotRelay = null;
        if (PartyConfig.UseNewHurrySystem || string.IsNullOrEmpty(PartyConfig.TeapotHurryOnAvatar)) return;
        var secondary = PartyConfig.TeapotRelayAvatar;
        var hasSecondary = TeapotRelayDecisions.Supported(secondary) && secondary != PartyConfig.TeapotHurryOnAvatar;
        // 原三个角色的单角色入口保持不变；新角色单独使用同一受控调度。
        if (!hasSecondary && _hurryOnAvatar != TeapotRelayDecisions.Anastasya) return;
        _teapotRelay = new(PartyConfig.TeapotHurryOnAvatar, hasSecondary ? secondary : PathingPartyConfig.NoTeapotRelay);
        var candidates = ResolveRelayCandidates(_teapotRelay);
        _hurryOnAvatar = candidates.FirstOrDefault() ?? "";
        Logger.LogInformation("自动赶路：接力候选 {Names}", candidates.Length == 0 ? "无可用角色，普通移动" : string.Join(" / ", candidates));
    }

    private string[] ResolveRelayCandidates(TeapotRelayState relay) => TeapotRelayDecisions.Resolve(
        relay.Primary, relay.Secondary, _combatScenes?.GetAvatars().Select(a => a.Name) ?? Enumerable.Empty<string>());

    private bool RelayTurnTooSharp(Waypoint waypoint, Waypoint? next, string? avatar)
    {
        var index = CurWaypoint.Item1;
        var points = CurWaypoints.Item2;
        return points != null && index > 0 && index < points.Count &&
               TeapotRelayDecisions.SharpTurn(points[index - 1], waypoint, next, avatar);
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

    private bool IsRelayTravelActive(Avatar avatar, ImageRegion frame, TravelRecord record)
    {
        var anastasyaIcon = avatar.Name == TeapotRelayDecisions.Anastasya ? ReadAnastasyaIcon(frame) : AnastasyaHurryIcon.State.Unknown;
        var now = DateTime.UtcNow;
        bool observed = avatar.Name switch
        {
            "玛薇卡" => IsMavuikaOnMotorcycleByTemplate(frame) || GetMavikaESkillIconState(frame) == 3,
            "瓦雷莎" => CountVaresaNightsoulPixels(frame) >= VaresaNightsoulSeenPixels,
            "希诺宁" => frame.Width > 1584 && frame.Height > 1028 &&
                      frame.SrcMat.At<Vec3b>(1028, 1584) is var pixel && pixel.Item0 >= 250 && pixel.Item1 >= 250 && pixel.Item2 >= 250,
            TeapotRelayDecisions.Anastasya => anastasyaIcon == AnastasyaHurryIcon.State.TravelIcon,
            _ => false
        };
        if (observed)
        {
            record.MissingFrames = 0;
            record.LastActiveSeen = now;
            record.Active = true;
            record.ReadyObserved = false;
            return true;
        }
        // 半透明图标、UI 刷新延迟和夜魂条抖动不能一帧就宣告赶路结束。
        if (record.Active && (++record.MissingFrames < 3 ||
            avatar.Name == TeapotRelayDecisions.Anastasya && anastasyaIcon == AnastasyaHurryIcon.State.Unknown &&
            now - record.LastActiveSeen < TimeSpan.FromSeconds(2))) return true;
        if (record.Active)
        {
            record.Active = false;
            record.SprintStarted = false;
            record.LastAnastasyaSprintTick = null;
            record.ReadyObserved = false;
            record.ProbeAfter = DateTime.MinValue;
            Logger.LogInformation("自动赶路：{Name} 赶路状态结束", avatar.Name);
        }
        return false;
    }

    private TravelAvailability ReadRelayAvailability(Avatar avatar, ImageRegion frame, TravelRecord record, DateTime now)
    {
        if (record.Active) return TravelAvailability.Active;
        if (now < record.ProbeAfter) return record.ReadyAt > now ? TravelAvailability.Cooling : TravelAvailability.Unavailable;
        if (avatar.Name == "玛薇卡" && GetMavikaESkillIconState(frame) is 1 or 2 ||
            avatar.Name == "瓦雷莎" && CountVaresaECharges() > 0)
        {
            record.ReadyObserved = true;
            record.ReadyAt = DateTime.MinValue;
            return TravelAvailability.Ready;
        }

        // 只有场上确认身份的画面才允许写入这个角色的 CD。OCR 无数字不是就绪证据。
        double cd = avatar.ReadSkillCdSecondsByOcr(frame);
        double maxCd = Math.Max(avatar.CombatAvatar.SkillCd, avatar.CombatAvatar.SkillHoldCd);
        if (cd > 0 && cd <= maxCd + 0.5)
        {
            record.ReadyAt = now.AddSeconds(cd);
            record.ReadyObserved = false;
            avatar.RefreshSkillCd();
            record.ProbeAfter = now.AddMilliseconds(500);
            return TravelAvailability.Cooling;
        }
        if (avatar.Name == TeapotRelayDecisions.Anastasya && ReadAnastasyaIcon(frame) == AnastasyaHurryIcon.State.ReadyIcon)
        {
            // CD 数字遮挡/低透明度时不使用普通态图标作为唯一依据。
            if (record.ReadyAt > now) return TravelAvailability.Cooling;
            record.ReadyObserved = true;
            return TravelAvailability.Ready;
        }
        if (record.ReadyAt > now) return TravelAvailability.Cooling;
        return TravelAvailability.Unknown;
    }

    private TravelAvailability BackgroundAvailability(Avatar avatar, TravelRecord record, DateTime now)
    {
        if (now < record.ProbeAfter) return TravelAvailability.Unavailable;
        if (record.ReadyAt > now) return TravelAvailability.Cooling;
        if (record.ReadyObserved) return TravelAvailability.Ready;
        // Avatar 的上次战斗/CD 记录只作为候选排序，实际施放前仍需确认场上状态。
        if (avatar.Name != "瓦雷莎" && (avatar.GetSkillCdSecondsV2() is > 0 ||
            record.LastCast == default && avatar.GetSkillCdSeconds() > 0))
            return TravelAvailability.Cooling;
        return record.ReadyAt != default ? TravelAvailability.Ready : TravelAvailability.Unknown;
    }

    private async Task<bool> SwitchRelayAvatarAsync(Avatar target, TeapotRelayState relay, TeapotHurryOnState point)
    {
        await point.StopRelayActionAsync(ct);
        InputHub.ReleaseAll();
        var previous = relay.LastActive;
        var switched = target.TrySwitch(3, needLog: false);
        await Delay(100, ct);
        relay.SwitchAfter = DateTime.UtcNow.AddSeconds(1);
        using var frame = CaptureToRectArea();
        if (!switched || !Bv.IsInMainUi(frame) || target.CombatScenes.GetActiveAvatarIndex(frame, relay.ActiveCheck) != target.Index)
        {
            relay.Record(target.Name).ProbeAfter = DateTime.UtcNow.AddSeconds(3);
            Logger.LogInformation("自动赶路：接力切换 {Name} 未确认，普通移动后再试", target.Name);
            return false;
        }
        if (previous != null && previous != target.Name)
        {
            var previousRecord = relay.Record(previous);
            previousRecord.Active = false;
            previousRecord.SprintStarted = false;
            previousRecord.LastAnastasyaSprintTick = null;
        }
        relay.LastActive = target.Name;
        point.ResetRelayMotion();
        relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
        Logger.LogInformation("自动赶路：接力 {From} → {To}", previous ?? "普通移动", target.Name);
        return true;
    }

    private async Task<bool> StartRelaySkillAsync(Avatar avatar, TravelRecord record, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        record.ReadyObserved = false;
        record.LastCast = DateTime.UtcNow;
        record.ProbeAfter = record.LastCast.AddSeconds(2);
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
            if (!Bv.IsInMainUi(frame) || !avatar.IsActive(frame))
            {
                await Delay(200, token);
                continue; // 动画遮挡时允许复核，但不重新按技能。
            }
            if (IsRelayTravelActive(avatar, frame, record))
            {
                avatar.LastSkillTime = record.LastCast;
                record.ReadyAt = DateTime.MinValue; // 等实际结束后读取 CD，不把持续时间当冷却。
                Logger.LogInformation("自动赶路：{Name} 技能赶路已确认", avatar.Name);
                return true;
            }
            await Delay(200, token);
        }
        record.ProbeAfter = DateTime.UtcNow.AddSeconds(3);
        Logger.LogInformation("自动赶路：{Name} 技能状态未确认，稍后复核", avatar.Name);
        return false;
    }

    private async Task StartAnastasyaSprintAsync(Avatar avatar, TravelRecord record, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (record.SprintStarted) return;
        // 主路线独占 W 和转向；此动作只操作冲刺，不在接近/恢复期间重新按 W。
        InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
        for (int i = 0; i < 3; i++)
        {
            token.ThrowIfCancellationRequested();
            using var frame = CaptureToRectArea();
            if (!Bv.IsInMainUi(frame) || !avatar.IsActive(frame))
            {
                await Delay(100, token);
                return;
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

    private async Task RunAnastasyaStartupAsync(Avatar avatar, TravelRecord record, bool activateSkill, CancellationToken token)
    {
        if (!activateSkill || await StartRelaySkillAsync(avatar, record, token))
            await StartAnastasyaSprintAsync(avatar, record, token);
    }

    // true：已切人/按技能，主循环下一帧重新定位；false：照常继续导航与移动。
    private async Task<bool> ExecuteTeapotRelayAsync(TeapotRelayState relay, TeapotHurryOnState point,
        WaypointForTrack waypoint, Waypoint? next, double? nextDistance, double distance, Point2f position,
        int additionalTime, ImageRegion frame, int num, bool yellowBlood, string originalMove, bool freshPosition)
    {
        ct.ThrowIfCancellationRequested();
        if (_combatScenes == null || yellowBlood || !Bv.IsInMainUi(frame) || position == default || distance > 500)
        {
            await point.StopRelayActionAsync(ct);
            relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
            point.HurryOnLogo = point.SprintMouseLogo = true;
            return false;
        }
        var candidates = ResolveRelayCandidates(relay);
        var activeIndex = _combatScenes.GetActiveAvatarIndex(frame, relay.ActiveCheck);
        if (activeIndex < 1 || activeIndex > _combatScenes.AvatarCount)
        {
            await point.StopRelayActionAsync(ct);
            relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
            return false;
        }
        var current = _combatScenes.SelectAvatar(activeIndex);
        var active = candidates.Contains(current.Name) ? current : null;
        var now = DateTime.UtcNow;
        var motion = Bv.GetMotionStatus(frame);
        bool eligible = !CannotUseHurryConfirm(frame) && !SwimmingConfirm(frame);
        bool canSwitch = motion == MotionStatus.Normal && eligible;
        var turnTooSharp = RelayTurnTooSharp(waypoint, next, current.Name);
        point.RelayApproaching |= TeapotRelayDecisions.Approaching(PartyConfig.TravelMode, waypoint, next, nextDistance, distance, PartyConfig.Distance, turnTooSharp);
        if (relay.LastActive != current.Name)
        {
            bool pending = !point.SoloAction.IsCompleted;
            await point.StopRelayActionAsync(ct);
            point.ResetRelayMotion();
            relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
            if (relay.LastActive != null)
            {
                var old = relay.Record(relay.LastActive);
                old.Active = old.SprintStarted = old.ReadyObserved = false;
                old.LastAnastasyaSprintTick = null;
            }
            relay.LastActive = current.Name;
            if (pending) { await Delay(100, ct); return true; }
        }
        if (active == null && candidates.Length == 0) return false;

        // 玛薇卡和冰神的受控动作未结束时允许定位、视角调整，但禁止切换或启动第二个动作。
        if (!point.SoloAction.IsCompleted)
        {
            if (!point.RelayApproaching && eligible && (!point.AnastasyaActionOwned ||
                canSwitch && freshPosition && TeapotRelayDecisions.GroundTravel(originalMove))) return false;
            await point.StopRelayActionAsync(ct);
            await Delay(100, ct);
            return true;
        }
        if (point.AnastasyaActionOwned)
        {
            // 收回动作所有权后重新取帧：当前 frame 可能仍是 E/右键松开前的截图。
            await point.StopRelayActionAsync(ct);
            return true;
        }
        await point.SoloAction; // 子任务异常必须由路线主流程处理。
        if (!eligible)
        {
            relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
            point.HurryOnLogo = point.SprintMouseLogo = true;
            return false;
        }

        bool travelActive = active != null && IsRelayTravelActive(active, frame, relay.Record(active.Name));
        bool incompatibleActive = travelActive && active != null && !TeapotRelayDecisions.CanTravel(active.Name, originalMove, _MwkFly);
        // 2 秒跳跃、4 秒退出也适用于仍在赶路状态的接近段；不使用历史回退坐标或飞行/攀爬帧。
        bool groundTravel = TeapotRelayDecisions.GroundTravel(originalMove) && canSwitch;
        var stall = relay.Stall.Observe(position.X, position.Y, TimeSpan.FromMilliseconds(Environment.TickCount64),
            freshPosition && groundTravel && distance > 6 && InputHub.Foreground.IsKeyDown(GIActions.MoveForward.ToActionKey().ToVK()),
            travelActive && active?.Name == TeapotRelayDecisions.Anastasya);
        if (stall == TeapotStallAction.Jump)
        {
            InputHub.Foreground.SimulateAction(GIActions.Jump);
            Logger.LogInformation("自动赶路：2 秒坐标变化不足 1，尝试跳跃脱困");
            await Delay(150, ct);
            return true;
        }
        if (stall == TeapotStallAction.ExitAnastasya && active != null)
        {
            // 去抖记录只说明前几帧处于赶路态；退出前必须再次确认当前中间 E 图标，避免点按反而启动普通战技。
            if (ReadAnastasyaIcon(frame) != AnastasyaHurryIcon.State.TravelIcon) return false;
            relay.Stall.Observe(0, 0, TimeSpan.Zero, false);
            InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
            InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
            relay.BlockSkillsAt = position;
            relay.Record(active.Name).ProbeAfter = now.AddSeconds(2);
            Logger.LogInformation("自动赶路：安娜丝塔夏 4 秒坐标变化不足 1，点按 E 退出赶路，普通移动脱困");
            await Delay(300, ct);
            return true;
        }

        if (point.RelayApproaching || incompatibleActive)
        {
            await point.StopRelayActionAsync(ct);
            point.HurryOnLogo = point.SprintMouseLogo = false;
            InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
            if (!travelActive || active == null)
            {
                // 回归行走位仅在确认无需技能且可切换时尝试一次，不抢接力和生存恢复。
                if (point.RelayApproaching && canSwitch && !point.RelayApproachSwitchAttempted &&
                    int.TryParse(PartyConfig.MainAvatarIndex, out int walkIndex) && walkIndex >= 1 && walkIndex <= _combatScenes.AvatarCount && walkIndex != activeIndex)
                {
                    point.RelayApproachSwitchAttempted = true;
                    await SwitchRelayAvatarAsync(_combatScenes.SelectAvatar(walkIndex), relay, point);
                    return true;
                }
                return false;
            }
            var activeRecord = relay.Record(active.Name);
            // 冰神不能爬墙：已知攀爬动作前退出；普通接近仅减速，不因距离强制在水面切人。
            if (active.Name == "瓦雷莎" && activeRecord.SprintStarted)
            {
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
                activeRecord.SprintStarted = false;
                await Delay(300, ct);
                return true;
            }
            if (active.Name == "玛薇卡" && motion == MotionStatus.Fly && originalMove != MoveModeEnum.Fly.Code && now >= activeRecord.ProbeAfter)
            {
                activeRecord.ProbeAfter = now.AddSeconds(1);
                InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                await Delay(300, ct);
                return true;
            }
            if ((active.Name is "玛薇卡" or "希诺宁" || active.Name == TeapotRelayDecisions.Anastasya &&
                (incompatibleActive || next?.MoveMode == MoveModeEnum.Climb.Code) && ReadAnastasyaIcon(frame) == AnastasyaHurryIcon.State.TravelIcon)
                && canSwitch && now >= activeRecord.ProbeAfter)
            {
                activeRecord.ProbeAfter = now.AddSeconds(1);
                InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                await Delay(200, ct);
                return true;
            }
            return false;
        }

        point.HurryOnLogo = true;
        point.SprintMouseLogo = !(travelActive && active?.Name is "瓦雷莎" or TeapotRelayDecisions.Anastasya);
        if (!point.SprintMouseLogo) InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
        if (relay.BlockSkillsAt is { } blocked)
        {
            var delta = position - blocked;
            if (delta.X * delta.X + delta.Y * delta.Y < 1) return false;
            relay.BlockSkillsAt = null;
        }
        if (distance <= PartyConfig.Distance && !travelActive) return false;
        if (travelActive && active != null && TeapotRelayDecisions.CanTravel(active.Name, originalMove, _MwkFly))
        {
            if (active.Name == TeapotRelayDecisions.Anastasya)
            {
                var r = relay.Record(active.Name);
                if (!r.SprintStarted)
                {
                    if (groundTravel && freshPosition)
                        point.TryStartAnastasyaAction(token => RunAnastasyaStartupAsync(active, r, false, token), ct);
                    return false; // 启动冲刺的 800ms 长按期间仍继续定位、转向。
                }
                // 仅在确认为冰神长 E 赶路状态、能正常前进时周期点按；靠近、切人及脱困分支均在前面让位。
                var tick = Environment.TickCount64;
                if (groundTravel && freshPosition && TeapotRelayDecisions.IsAnastasyaSprintDue(
                        r.LastAnastasyaSprintTick, tick, PartyConfig.AnastasyaSprintIntervalSeconds) &&
                    ReadAnastasyaIcon(frame) == AnastasyaHurryIcon.State.TravelIcon)
                {
                    InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                    r.LastAnastasyaSprintTick = Environment.TickCount64;
                    await Delay(100, ct);
                    return true;
                }
            }
            if (active.Name == "玛薇卡" && freshPosition && distance > PartyConfig.Distance)
            {
                point.HurryOnLogo = true;
                await ExecuteTeapotHurryOnAsync(waypoint, next, nextDistance, distance, position, additionalTime, active, frame, num,
                    true, false, false, true, "", point);
            }
            else if (active.Name == "瓦雷莎") relay.Record(active.Name).SprintStarted = true;
            return false;
        }
        if (!canSwitch || !freshPosition || distance <= PartyConfig.Distance) return false;
        // 冷却候选只在需要时检查前台图标；切到后台角色前用各自记录跳过仍在冷却者。
        var possible = candidates.Where(name => TeapotRelayDecisions.CanTravel(name, originalMove, _MwkFly)).ToArray();
        TravelAvailability Availability(string name)
        {
            var avatar = _combatScenes.SelectAvatar(name);
            if (avatar == null) return TravelAvailability.Unavailable;
            var record = relay.Record(name);
            return avatar.Index == activeIndex ? ReadRelayAvailability(avatar, frame, record, now) : BackgroundAvailability(avatar, record, now);
        }
        // 单帧只探测一次，避免 Choose 的多次筛选重复 OCR。
        var statuses = possible.ToDictionary(name => name, Availability);
        var chosen = TeapotRelayDecisions.Choose(current.Name, possible, name => statuses[name]);
        if (chosen == null) return false;
        var target = _combatScenes.SelectAvatar(chosen);
        if (target == null) return false;
        if (target.Index != activeIndex)
        {
            if (now < relay.SwitchAfter) return false;
            await SwitchRelayAvatarAsync(target, relay, point);
            return true;
        }
        var targetRecord = relay.Record(chosen);
        if (chosen == TeapotRelayDecisions.Anastasya && statuses[chosen] != TravelAvailability.Ready)
        {
            // 新角色图标识别未知时先普通移动，避免在仍有效的长 E 状态误放技能。
            targetRecord.ProbeAfter = now.AddSeconds(2);
            return false;
        }
        if (chosen == "玛薇卡")
        {
            targetRecord.ProbeAfter = now.AddSeconds(2);
            point.HurryOnLogo = true;
            await ExecuteTeapotHurryOnAsync(waypoint, next, nextDistance, distance, position, additionalTime, target, frame, num,
                true, false, false, true, "", point);
            return false;
        }
        if (chosen == TeapotRelayDecisions.Anastasya)
        {
            point.TryStartAnastasyaAction(token => RunAnastasyaStartupAsync(target, targetRecord, true, token), ct);
            return false; // 长 E 开始后直接进入本轮到达判断和转向，不 await 整段技能动作。
        }
        await StartRelaySkillAsync(target, targetRecord, ct);
        return true;
    }
}
