using System;

namespace BetterGenshinImpact.GameTask.AutoPathing;

internal enum VaresaChargeDot { Unknown, Ready, Depleted }

internal readonly record struct VaresaCharges(VaresaChargeDot First, VaresaChargeDot Second)
{
    internal int ReadyCount => (First == VaresaChargeDot.Ready ? 1 : 0) + (Second == VaresaChargeDot.Ready ? 1 : 0);
    internal bool BothKnown => First != VaresaChargeDot.Unknown && Second != VaresaChargeDot.Unknown;
    internal bool AllDepleted => First == VaresaChargeDot.Depleted && Second == VaresaChargeDot.Depleted;

    internal bool ConsumedSince(VaresaCharges before) =>
        (before.First == VaresaChargeDot.Ready && First == VaresaChargeDot.Depleted) ||
        (before.Second == VaresaChargeDot.Ready && Second == VaresaChargeDot.Depleted);
}

/// <summary>瓦雷莎 E 上两个独立菱形点。1920×1080 高清样本中心约 (1691,953)/(1706,953)。</summary>
internal static class TeapotVaresaVision
{
    internal const int DotSize = 13;
    internal const int FirstRightMargin = 229;
    internal const int SecondRightMargin = 214;
    internal const int BottomMargin = 127;

    // 实测用户无夜魂条高清图仍有 191 个粉色像素，但只有 24 行连续命中；正常疾冲条有 44～100 行。
    // 只看总数会把护盾、背景和人物颜色误当夜魂条。沿原 ROI 统计连续行，不需要额外图像处理。
    internal static bool HasNightsoulShape(ReadOnlySpan<int> rowPixels, double scale)
    {
        int minPixels = Math.Max(1, (int)Math.Round(2 * scale));
        int minRun = Math.Max(8, (int)Math.Round(30 * scale));
        int minTotal = Math.Max(10, (int)Math.Round(100 * scale * scale));
        int run = 0, longest = 0, total = 0;
        foreach (int pixels in rowPixels)
        {
            total += pixels;
            run = pixels >= minPixels ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return total >= minTotal && longest >= minRun;
    }

    // RGB samples in a single 13×13 patch. Compare the diamond interior with its surround; do not count
    // a gray/blue background as an exhausted/available dot. No OCR; the result may be Unknown.
    internal static VaresaChargeDot ClassifyDot(ReadOnlySpan<byte> rgb)
    {
        if (rgb.Length != DotSize * DotSize * 3) return VaresaChargeDot.Unknown;
        int cyan = 0, gray = 0, rimCyan = 0, insideN = 0, rimN = 0;
        double insideLuma = 0, rimLuma = 0;
        int center = DotSize / 2;
        for (int y = 0; y < DotSize; y++)
        for (int x = 0; x < DotSize; x++)
        {
            int distance = Math.Abs(x - center) + Math.Abs(y - center);
            int index = (y * DotSize + x) * 3;
            int r = rgb[index], g = rgb[index + 1], b = rgb[index + 2];
            bool isCyan = r <= 45 && g >= 175 && b >= 210 && g - r >= 100 && b >= g - 12;
            double luma = (r + g + b) / 3d;
            if (distance <= 4)
            {
                insideN++;
                insideLuma += luma;
                if (isCyan) cyan++;
                if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 48 && luma is >= 98 and <= 205)
                    gray++;
            }
            else if (distance is >= 6 and <= 9)
            {
                rimN++;
                rimLuma += luma;
                if (isCyan) rimCyan++;
            }
        }
        if (cyan >= insideN * 0.48 && rimCyan <= rimN * 0.25) return VaresaChargeDot.Ready;
        if (gray >= insideN * 0.60 && Math.Abs(insideLuma / insideN - rimLuma / rimN) >= 10)
            return VaresaChargeDot.Depleted;
        return VaresaChargeDot.Unknown;
    }
}

/// <summary>
/// 同一次已确认疾冲内的实际位移复核。夜魂条消失并不是自然退出的唯一情况；先建立连续高速参考，
/// 再确认同向且仍有实际位移的持续降速。转弯、跳跃、失识和卡住不作为技能结束证据。
/// </summary>
internal sealed class VaresaDashMotion
{
    private bool _hasAnchor;
    private double _x, _y;
    private long _tick;
    private double _previousSpeed, _previousDistance, _directionX, _directionY;
    private int _slowWindows;
    private double _slowReferenceSpeed;
    internal double ReferenceSpeed { get; private set; }
    internal double CurrentSpeed { get; private set; }
    internal double ComparisonSpeed => Math.Max(ReferenceSpeed, _slowReferenceSpeed);
    internal bool HasSlowEvidence => _slowReferenceSpeed > 0;

    internal bool Observe(double x, double y, long tick, bool reliable)
    {
        if (!reliable || !double.IsFinite(x) || !double.IsFinite(y) || x <= 0 || y <= 0)
        {
            BreakWindow();
            return false;
        }
        if (!_hasAnchor)
        {
            SetAnchor(x, y, tick);
            return false;
        }
        long elapsed = tick - _tick;
        if (elapsed < 300) return false; // 重复帧及正常 100ms 小地图间隔均不额外累计。
        double dx = x - _x, dy = y - _y;
        double distance = Math.Sqrt(dx * dx + dy * dy);
        SetAnchor(x, y, tick);
        if (elapsed > 800 || distance < 1 || distance > 32)
        {
            BreakWindow(); // 非连续定位、真实卡住或坐标跳变，交由原脱困流程。
            return false;
        }
        double directionX = dx / distance, directionY = dy / distance;
        double speed = distance * 1000 / elapsed;
        bool straight = _previousSpeed > 0 && directionX * _directionX + directionY * _directionY >= 0.707;
        double fastReference = Math.Max(ReferenceSpeed, _slowReferenceSpeed);
        CurrentSpeed = speed;
        if (!straight)
        {
            _slowWindows = 0;
            if (_previousSpeed > 0) ReferenceSpeed = 0; // 大转向后重新建立同向高速参考。
        }
        else if (fastReference > 0 && speed <= fastReference * 0.60)
        {
            // 已落到相近的稳定普通速度才需要主动确认退出；持续急减速更可能是靠障碍物或地形变化。
            _slowReferenceSpeed = fastReference;
            _slowWindows = _slowWindows > 0 && speed >= _previousSpeed * 0.70 && speed <= _previousSpeed * 1.40
                ? _slowWindows + 1 : 1;
        }
        else
        {
            _slowWindows = 0;
            // 失识或转弯不恢复10单位半径；必须重新看到两个稳定高速窗口。
            if (_slowReferenceSpeed > 0 && speed >= _slowReferenceSpeed * 0.80 && _previousSpeed >= _slowReferenceSpeed * 0.80)
                _slowReferenceSpeed = 0;
            if (_previousDistance >= 3 && distance >= 3)
                ReferenceSpeed = Math.Max(ReferenceSpeed, Math.Min(_previousSpeed, speed));
        }
        _previousSpeed = speed;
        _previousDistance = distance;
        _directionX = directionX;
        _directionY = directionY;
        return _slowWindows >= 2;
    }

    private void SetAnchor(double x, double y, long tick)
    {
        _hasAnchor = true;
        _x = x; _y = y; _tick = tick;
    }

    private void BreakWindow()
    {
        _hasAnchor = false;
        _previousSpeed = _previousDistance = _directionX = _directionY = 0;
        ReferenceSpeed = 0;
        _slowWindows = 0;
    }

    internal void Reset()
    {
        BreakWindow();
        _slowReferenceSpeed = CurrentSpeed = ReferenceSpeed = 0;
    }
}

/// <summary>
/// 夜魂条可能在切人/战斗后已出现；只有本次赶路长 E 的可确认消耗才能建立疾冲状态。
/// 首帧漏检可延后复核，未知不等同于零充能。状态的写入由同一动作的所有权保护。
/// </summary>
internal sealed class VaresaHurryState
{
    private bool _attempted;
    private VaresaCharges _before;
    private long _attemptedAt;
    private long _confirmedAt;
    private readonly VaresaDashMotion _motion = new();
    internal bool DashConfirmed { get; private set; }
    internal bool HasAttemptOrConfirmed => _attempted || DashConfirmed;
    internal double ReferenceSpeed => _motion.ComparisonSpeed;
    internal double CurrentSpeed => _motion.CurrentSpeed;
    // 提前到达不借用启动宽限或已观察到的持续降速，避免夜魂条残留时仍使用10单位。
    internal bool ConfirmedForFrame(bool barVisible, long frameTick) => DashConfirmed && barVisible && frameTick >= _confirmedAt && !_motion.HasSlowEvidence;
    internal bool ObserveMovement(double x, double y, long tick, bool reliable) =>
        DashConfirmed && _motion.Observe(x, y, tick, reliable && tick >= _confirmedAt);

    internal bool AwaitingStart(long tick) => _attempted && tick >= _attemptedAt && tick - _attemptedAt <= 800;

    internal void BeginAttempt(VaresaCharges before, long tick = 0)
    {
        _before = before;
        _attempted = true;
        _attemptedAt = tick;
        _confirmedAt = 0;
        DashConfirmed = false;
        _motion.Reset();
    }

    internal bool CanRetry(VaresaCharges current) => _attempted && !DashConfirmed && _before.BothKnown &&
        current.BothKnown && current.ReadyCount > 0 && !current.ConsumedSince(_before);

    internal bool Observe(VaresaCharges current, bool barVisible, long tick)
    {
        // 只承认实际长 E 后明确的亮→灰，不从 Unknown 或条的出现推断成功。
        if (_attempted && !DashConfirmed && tick >= _attemptedAt && current.ConsumedSince(_before))
        {
            _confirmedAt = tick;
            _attempted = false;
            DashConfirmed = true;
        }
        // 消耗已经确认，允许启动动画/UI 短暂未刷新（不再重复放 E）；之后须确实有夜魂条形状才维持疾冲。
        return DashConfirmed && (barVisible || tick >= _confirmedAt && tick - _confirmedAt <= 800);
    }

    internal void Reset()
    {
        _attempted = DashConfirmed = false;
        _attemptedAt = _confirmedAt = 0;
        _before = default;
        _motion.Reset();
    }
}
