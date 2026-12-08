using System;
using System.IO;
using System.Text.Json;

namespace MultiplayerHoeingAssistant.Services;

/// <summary>
/// BGI 设置里「联机服务器设置」→「NexusBGI助手房间服务器」。填写后助手所有房间连接（本机房间、切房、
/// 观战、日志房间、房间管理）都改用此地址；助手自己的配置文件不改写，清空即恢复各房间原来的地址。
/// 从 BGI 的 User\config.json 的 onlineServerConfig.assistantRoomServerUrl 读取；读不到（无 BGI、路径未配置、
/// 文件被占用或格式不对）一律视为未统一，照常使用助手自己的地址。
/// </summary>
internal static class UnifiedRoomServer
{
    /// <summary>BGI 程序路径来源（主界面加载配置后设置）；未设置时不统一。</summary>
    internal static Func<string?>? BgiPathProvider { get; set; }

    /// <summary>测试接缝：直接给定 BGI User 目录。</summary>
    internal static Func<string?>? UserRootOverrideForTest { get; set; }

    /// <summary>当前统一的房间服务器地址；未统一返回 null。</summary>
    internal static string? Current()
    {
        try
        {
            var root = UserRootOverrideForTest?.Invoke()
                ?? ViewModels.MainViewModel.TryResolveBgiUserConfigRoot(BgiPathProvider?.Invoke());
            return string.IsNullOrWhiteSpace(root) ? null : ReadFrom(Path.Combine(root, "config.json"));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>连接时实际使用的地址：统一地址优先，否则用房间原来的地址。</summary>
    internal static string Apply(string configured) => Current() ?? configured;

    /// <summary>从 BGI config.json 读取统一地址；仅接受 http/https 绝对地址。</summary>
    internal static string? ReadFrom(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return null;
            using var stream = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("onlineServerConfig", out var section) || section.ValueKind != JsonValueKind.Object
                || !section.TryGetProperty("assistantRoomServerUrl", out var value) || value.ValueKind != JsonValueKind.String)
                return null;
            var text = value.GetString()?.Trim() ?? "";
            return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host)
                ? text
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>设置窗口里地址框下方的说明。</summary>
    internal static string Hint(string? unified)
        => string.IsNullOrWhiteSpace(unified)
            ? "提示：可在 BGI 设置 →「联机服务器设置」→「NexusBGI助手房间服务器」统一填写，所有房间无需再逐个填。"
            : "已由 BGI 设置 →「联机服务器设置」统一为 " + unified + "，所有房间都连接此地址，此处地址暂不生效；清空那里即恢复。";
}
