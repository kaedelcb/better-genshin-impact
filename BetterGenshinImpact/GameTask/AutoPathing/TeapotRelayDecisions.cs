using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal enum TravelAvailability { Unknown, Ready, Active, Cooling, Unavailable }

internal static class TeapotRelayDecisions
{
    internal const string Anastasya = "安娜丝塔夏";
    internal const int AnastasyaStartupSprintHoldMs = 800;
    internal const double DefaultAnastasyaSprintIntervalSeconds = 2;
    internal static double NormalizeAnastasyaSprintInterval(double seconds) =>
        !double.IsFinite(seconds) || seconds <= 0 ? 0 : Math.Max(0.2, seconds);

    // 间隔从最后一次实际发送的冲刺（启动长按松开）开始，不补发错过的周期。
    internal static bool IsAnastasyaSprintDue(long? lastSprintTick, long nowTick, double intervalSeconds) =>
        intervalSeconds > 0 && double.IsFinite(intervalSeconds) &&
        lastSprintTick is { } last && nowTick >= last && (nowTick - last) / 1000d >= intervalSeconds;

    internal static bool Supported(string? name) => name is "玛薇卡" or "瓦雷莎" or "希诺宁" or Anastasya;

    internal static string[] Resolve(string primary, string? secondary, IEnumerable<string> team)
    {
        if (string.IsNullOrEmpty(primary)) return [];
        var present = team.Where(Supported).Distinct().ToArray();
        var second = Supported(secondary) && present.Contains(secondary) ? secondary : null;
        var first = primary == "自动" ? present.LastOrDefault(name => name != second) :
            present.Contains(primary) ? primary : null;
        return new[] { first, second }.OfType<string>().Distinct().ToArray();
    }

    // 已在场且有技能时不切人。未知只允许在没有已知可用项时有限探测。
    internal static string? Choose(string? active, IReadOnlyList<string> candidates, Func<string, TravelAvailability> availability)
    {
        if (active != null && candidates.Contains(active) && availability(active) is TravelAvailability.Active or TravelAvailability.Ready)
            return active;
        return candidates.FirstOrDefault(name => availability(name) is TravelAvailability.Ready or TravelAvailability.Active)
            ?? (active != null && candidates.Contains(active) && availability(active) == TravelAvailability.Unknown ? active : null)
            ?? candidates.FirstOrDefault(name => availability(name) == TravelAvailability.Unknown);
    }

    internal static bool GroundTravel(string? move) => move == MoveModeEnum.Run.Code || move == MoveModeEnum.Dash.Code;

    internal static bool CanTravel(string name, string? move, bool mavuikaFly) => GroundTravel(move) ||
        name == "玛薇卡" && (move == MoveModeEnum.Climb.Code || move == MoveModeEnum.Jump.Code || mavuikaFly && move == MoveModeEnum.Fly.Code);

    // 连续赶路只跨无动作的普通途经点；目标、转向、特殊动作及短下一段都要让位。
    internal static bool CanContinue(string mode, Waypoint current, Waypoint? next, double? nextDistance) =>
        mode == "连续赶路" && current.Type == WaypointType.Path.Code && string.IsNullOrEmpty(current.Action) &&
        GroundTravel(current.MoveMode) && next is not null && next.Type == WaypointType.Path.Code &&
        string.IsNullOrEmpty(next.Action) && GroundTravel(next.MoveMode) && nextDistance >= 25;

    internal static bool Approaching(string mode, Waypoint current, Waypoint? next, double? nextDistance, double distance, double minimum, bool turnTooSharp) =>
        distance <= Math.Min(Math.Max(6, minimum), mode == "连续赶路" ? 40 : 30) &&
        (!CanContinue(mode, current, next, nextDistance) || turnTooSharp);

    internal static bool SharpTurn(Waypoint? previous, Waypoint current, Waypoint? next, string? avatar)
    {
        if (previous == null || next == null) return false;
        // 比较前进方向而非从当前点指向前后两个点的内角：直线为 0°，掉头才是 180°。
        double ax = current.X - previous.X, ay = current.Y - previous.Y;
        double bx = next.X - current.X, by = next.Y - current.Y;
        double length = Math.Sqrt((ax * ax + ay * ay) * (bx * bx + by * by));
        if (length < 0.001) return false;
        double angle = Math.Acos(Math.Clamp((ax * bx + ay * by) / length, -1, 1)) * 180 / Math.PI;
        return angle >= (avatar == "玛薇卡" ? 60 : avatar == "瓦雷莎" ? 90 : 120);
    }
}

internal enum TeapotStallAction { None, Jump, ExitAnastasya }

/// <summary>连续有效坐标移动不足 1：2 秒跳跃，冰神仍卡住到 4 秒则退出长 E，跳跃不重置这 4 秒。</summary>
internal sealed class TeapotStallJump
{
    private (double X, double Y)? _anchor;
    private TimeSpan _since;
    private TimeSpan _lastSample;
    private bool _jumped;
    private bool _anastasya;

    internal TeapotStallAction Observe(double x, double y, TimeSpan now, bool eligible, bool anastasya = false)
    {
        if (!eligible || !double.IsFinite(x) || !double.IsFinite(y) || (x == 0 && y == 0))
        {
            _anchor = null;
            return TeapotStallAction.None;
        }
        if (_anchor is not { } anchor || (x - anchor.X) * (x - anchor.X) + (y - anchor.Y) * (y - anchor.Y) >= 1 || now < _since ||
            now - _lastSample > TimeSpan.FromSeconds(2) || anastasya != _anastasya)
        {
            _anchor = (x, y);
            _since = _lastSample = now;
            _jumped = false;
            _anastasya = anastasya;
            return TeapotStallAction.None;
        }
        _lastSample = now;
        if (anastasya && now - _since >= TimeSpan.FromSeconds(4))
            return TeapotStallAction.ExitAnastasya; // 调用方确认当前图标并执行退出后重置。
        if (!_jumped && now - _since >= TimeSpan.FromSeconds(2))
        {
            if (anastasya) _jumped = true;
            else _since = now;
            return TeapotStallAction.Jump;
        }
        return TeapotStallAction.None;
    }
}
