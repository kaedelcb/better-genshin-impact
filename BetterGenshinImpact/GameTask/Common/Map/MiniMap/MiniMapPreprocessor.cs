using System;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Common.Map.MiniMap;

public class MiniMapPreprocessor : IDisposable
{
    private const int StandardMiniMapSize = 212;
    private readonly MaskCalculator _maskCalculator = new();
    private readonly CameraOrientationCalculator _coCalculator = new();
    private bool _disposed;

    public (float, float) PredictRotationWithConfidence(Mat miniMap)
    {
        bool useNew = CameraOrientationCalculator.UseNewAlgorithm;
        using var normalized = NormalizeForNewAlgorithm(miniMap, useNew);
        var (src, mask) = _maskCalculator.Process1(normalized ?? miniMap);
        using (src)
        {
            return _coCalculator.PredictRotation(src, mask, useNew);
        }
    }

    public float PredictRotation(Mat miniMap)
    {
        return PredictRotationWithConfidence(miniMap).Item1;
    }

    public (Mat, Mat) GetMiniMapAndMask(Mat miniMap)
    {
        bool useNew = CameraOrientationCalculator.UseNewAlgorithm;
        using var normalized = NormalizeForNewAlgorithm(miniMap, useNew);
        var (src, mask) = _maskCalculator.Process1(normalized ?? miniMap);
        using (src)
        {
            var (angle, confidence) = _coCalculator.PredictRotation(src, mask, useNew);
            // [小地图诊断] 朝向角度置信度过低，通常意味着小地图被技能特效/UI 遮挡或渲染未稳定，
            // 会连带拖垮后续模板匹配（匹配方向错位）。只在偏低时打，避免刷屏。
            if (AutoPathing.MiniMapPositionDiagnostics.Enabled && confidence < 0.5)
            {
                TaskControl.Logger.LogDebug(
                    "[小地图诊断] 朝向角度置信度偏低：角度={Angle:F1} 置信度={Conf:F3}（疑似小地图被遮挡/未稳定）",
                    angle, confidence);
            }
            return _maskCalculator.Process2(angle);
        }
    }

    internal static Mat? NormalizeForNewAlgorithm(Mat miniMap, bool useNew)
    {
        // 保留原版算法的中心裁剪；尺寸归一化仅用于新版。
        if (!useNew || (miniMap.Width == StandardMiniMapSize && miniMap.Height == StandardMiniMapSize))
        {
            return null;
        }

        var resized = new Mat();
        try
        {
            Cv2.Resize(miniMap, resized, new Size(StandardMiniMapSize, StandardMiniMapSize), 0, 0, InterpolationFlags.Linear);
            return resized;
        }
        catch
        {
            resized.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _coCalculator.Dispose();
        _maskCalculator.Dispose();
    }
}