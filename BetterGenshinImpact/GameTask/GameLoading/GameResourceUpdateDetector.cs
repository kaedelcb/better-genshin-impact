using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.I18n;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.GameLoading;

internal enum GameResourceUpdateState
{
    Unknown,
    Updating,
    NotUpdating
}

internal readonly record struct GameResourceUpdateObservation(
    GameResourceUpdateState State,
    decimal? ProgressPercent = null,
    decimal? DownloadedBytes = null,
    decimal? TotalBytes = null,
    long? FrameIdentity = null);

/// <summary>只观察游戏画面，不操作下载或登录界面。</summary>
internal static class GameResourceUpdateDetector
{
    private static readonly Regex PercentPattern = new(@"(?<![0-9.,])([0-9]{1,3}(?:[.,][0-9]+)?)\s*%", RegexOptions.CultureInvariant);
    private static readonly Regex TransferPattern = new(
        @"(?<![0-9.,])(?<downloaded>[0-9]{1,9}(?:[.,][0-9]+)?)\s*(?<fromUnit>[KMGT]?(?:B|O))\s*/\s*(?<total>[0-9]{1,9}(?:[.,][0-9]+)?)\s*(?<toUnit>[KMGT]?(?:B|O))(?![a-z])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// 下载状态优先于其他界面信号。没有下载特征也没有肯定的非更新界面证据时返回 Unknown，
    /// 不把一次 OCR 漏识别当作下载完成。调用方可补充自己掌握的明确非更新界面证据。
    /// </summary>
    internal static GameResourceUpdateObservation Observe(ImageRegion frame, Func<bool>? confirmNonUpdate = null, bool recognizeNonUpdate = true)
    {
        var unknown = new GameResourceUpdateObservation(GameResourceUpdateState.Unknown, FrameIdentity: frame.CaptureFrameIdentity);
        if (frame.SrcMat.Empty()) return unknown;

        GameResourceUpdateObservation observation;
        try
        {
            observation = ObserveDownloadRegion(frame.SrcMat);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TaskControl.Logger.LogDebug(ex, "游戏资源更新局部 OCR 暂不可用");
            return unknown;
        }

        if (observation.State == GameResourceUpdateState.Unknown
            && (confirmNonUpdate?.Invoke() == true || (recognizeNonUpdate && IsKnownNonUpdateScreen(frame))))
        {
            observation = new(GameResourceUpdateState.NotUpdating);
        }

        return observation with { FrameIdentity = frame.CaptureFrameIdentity };
    }

    /// <summary>直接观察完整截图的下载区域，不需要界面模板或捕获上下文；OCR 调用失败会报告原异常。</summary>
    internal static GameResourceUpdateObservation ObserveDownloadRegion(Mat frame, string? language = null)
    {
        if (frame.Empty()) return default;
        // 进度只取底部中央，排除远程控制软件右侧的丢包百分比及左侧日志。
        var left = frame.Cols / 4;
        var top = frame.Rows * 4 / 5;
        using var roi = new Mat(frame, new Rect(left, top, frame.Cols - 2 * left, frame.Rows - top));
        var texts = GameTextService.Instance;
        language ??= GameTextService.CurrentLanguage;
        var downloading = texts.Get(GameTextKeys.GameLoading.DownloadingResources, language);
        var abort = texts.Get(GameTextKeys.GameLoading.AbortDownload, language);
        var observation = ParseText(OcrFactory.Paddle.Ocr(roi), downloading, abort);
        if (observation.State == GameResourceUpdateState.Updating) return observation;

        // 中止下载仅辅助确认状态，其区域内的数字不是下载进度。
        using var right = new Mat(frame, new Rect(frame.Cols * 3 / 4, top, frame.Cols - frame.Cols * 3 / 4, frame.Rows - top));
        var rightText = RemoveWhitespace(OcrFactory.Paddle.Ocr(right) ?? "");
        return !string.IsNullOrEmpty(abort) && rightText.Contains(RemoveWhitespace(abort), StringComparison.OrdinalIgnoreCase)
            ? new(GameResourceUpdateState.Updating) : default;
    }

    /// <summary>从局部 OCR 文本提取更新证据和可读进度，不依赖 OCR 模型即可测试。</summary>
    internal static GameResourceUpdateObservation ParseText(string? text, string downloadingText, string abortDownloadText)
    {
        if (string.IsNullOrWhiteSpace(text)) return default;
        text = text.Normalize(NormalizationForm.FormKC);
        var compactText = RemoveWhitespace(text);
        var downloading = RemoveWhitespace(downloadingText.Normalize(NormalizationForm.FormKC));
        var abort = RemoveWhitespace(abortDownloadText.Normalize(NormalizationForm.FormKC));
        var hasUpdateLabel = (downloading.Length > 0 && compactText.Contains(downloading, StringComparison.OrdinalIgnoreCase))
                             || (abort.Length > 0 && compactText.Contains(abort, StringComparison.OrdinalIgnoreCase));
        var transfer = TransferPattern.Match(text);
        if (!hasUpdateLabel && !transfer.Success) return default; // 单独出现百分比没有更新语义。

        decimal? percent = null;
        foreach (Match match in PercentPattern.Matches(text))
        {
            if (TryParseDecimal(match.Groups[1].Value, out var value) && value is >= 0 and <= 100)
            {
                percent = value;
                break;
            }
        }

        decimal? downloaded = null;
        decimal? total = null;
        if (transfer.Success
            && TryParseDecimal(transfer.Groups["downloaded"].Value, out var from)
            && TryParseDecimal(transfer.Groups["total"].Value, out var to))
        {
            from *= UnitBytes(transfer.Groups["fromUnit"].Value);
            to *= UnitBytes(transfer.Groups["toUnit"].Value);
            if (to > 0 && from <= to)
            {
                downloaded = from;
                total = to;
            }
        }

        // 单独出现百分比无更新语义。两处标签恰好均漏读时，才用相符的下载量/总量和百分比共同佐证。
        var hasTransferProgress = percent is { } p && downloaded is { } d && total is { } t
                                  && Math.Abs(p - d / t * 100) <= 1;
        return hasUpdateLabel || hasTransferProgress
            ? new(GameResourceUpdateState.Updating, percent, downloaded, total)
            : default;
    }

    private static bool IsKnownNonUpdateScreen(ImageRegion frame)
    {
        // 派蒙图标是已进游戏的证据，但并不代替调用方自己的主界面就绪（例如死亡、弹窗）判断。
        using var paimon = frame.Find(ElementRecognition.Get("PaimonMenu", frame));
        if (paimon.IsExist()) return true;
        using var chooseEnter = frame.Find(RecognitionAssets.Get("GameLoading", "ChooseEnterGame", frame));
        if (chooseEnter.IsExist()) return true;
        using var enter = frame.Find(RecognitionAssets.Get("GameLoading", "EnterGame", frame));
        if (enter.IsExist()) return true;
        using var primogem = frame.Find(ElementRecognition.Get("Primogem", frame));
        return primogem.IsExist() || Bv.IsInBlessingOfTheWelkinMoon(frame);
    }

    private static string RemoveWhitespace(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    private static bool TryParseDecimal(string text, out decimal value)
        => decimal.TryParse(text.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);

    private static decimal UnitBytes(string unit) => char.ToUpperInvariant(unit[0]) switch
    {
        'K' => 1024m,
        'M' => 1024m * 1024,
        'G' => 1024m * 1024 * 1024,
        'T' => 1024m * 1024 * 1024 * 1024,
        _ => 1m
    };
}
