using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.AutoHoeing;

/// <summary>
/// BGI 设置里的「联机服务器设置」。三项默认留空；填写后在运行时统一覆盖各处对应地址，
/// 不改写配置组、设置页或助手配置文件里原来的地址；清空即恢复各处原来的设置。
/// 存放在 User\config.json 的 onlineServerConfig 节，NexusBGI 助手也从这里读取房间服务器地址。
/// </summary>
[Serializable]
public partial class OnlineServerConfig : ObservableObject
{
    /// <summary>NexusBGI 助手房间服务器：填写后助手所有房间连接都使用此地址。</summary>
    [ObservableProperty]
    private string _assistantRoomServerUrl = "";

    /// <summary>锄地一条龙任务服务器：填写后覆盖设置页和所有配置组的协调服务器地址。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HoeingTaskServerHint))]
    private string _hoeingTaskServerUrl = "";

    /// <summary>线路下载服务器：填写后覆盖设置页和所有配置组的线路下载地址，原样使用（可填 IP/HTTP）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RouteDownloadServerHint))]
    private string _routeDownloadServerUrl = "";

    /// <summary>各处地址框下方的说明：已统一时提示此处不生效，未统一时提示可以在哪里统一设置。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string HoeingTaskServerHint => Hint(HoeingTaskServerUrl, "锄地一条龙任务服务器");

    [System.Text.Json.Serialization.JsonIgnore]
    public string RouteDownloadServerHint => Hint(RouteDownloadServerUrl, "线路下载服务器");

    /// <summary>已统一：「已由…统一为 X，此处地址暂不生效」；未统一：告诉用户可以去哪里一次性统一。</summary>
    public static string Hint(string? unified, string itemName)
        => IsSet(unified)
            ? "已由 BGI 设置 →「联机服务器设置」→「" + itemName + "」统一为 " + unified!.Trim() + "，此处地址暂不生效；清空那里即恢复使用此处地址"
            : "提示：可在 BGI 设置 →「联机服务器设置」→「" + itemName + "」统一填写，所有配置组无需再逐个填";

    /// <summary>统一锄地任务服务器地址：填了有效地址就用它，否则用各处原来的地址。</summary>
    public static string HoeingTaskServer(OnlineServerConfig? unified, string? configured)
        => Pick(unified?.HoeingTaskServerUrl, configured);

    /// <summary>统一线路下载地址：填了有效地址就用它，否则用各处原来的线路下载地址（可能为空）。</summary>
    public static string RouteDownloadServer(OnlineServerConfig? unified, string? configured)
        => Pick(unified?.RouteDownloadServerUrl, configured);

    /// <summary>统一地址是否生效（是否像一个 http/https 地址）。</summary>
    public static bool IsSet(string? unified) => CoordinatorServerAddress.IsConfigured(unified);

    private static string Pick(string? unified, string? configured)
        => IsSet(unified) ? unified!.Trim() : configured ?? "";

    /// <summary>当前 BGI 全局的联机服务器设置；配置尚未加载（如单元测试）时返回 null，等同留空。</summary>
    public static OnlineServerConfig? Current => BetterGenshinImpact.Service.ConfigService.Config?.OnlineServerConfig;

    /// <summary>按当前全局设置统一锄地任务服务器地址，再按官方默认规则归一。</summary>
    public static string EffectiveHoeingTaskServer(string? configured)
        => CoordinatorServerAddress.Effective(HoeingTaskServer(Current, configured));

    /// <summary>按当前全局设置统一线路下载地址（结果可能为空，交给线路更新器按任务服务器推导）。</summary>
    public static string EffectiveRouteDownloadServer(string? configured)
        => RouteDownloadServer(Current, configured);
}
