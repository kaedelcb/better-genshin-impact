using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private async Task<RemoteCenterReply> ExecuteWebRoomExecutionAsync(string requestId, RemoteCenterRequest request,
        Func<bool> stillAuthorized)
    {
        if (request.ExpectedMachineId != Services.HostMachineIdentity.Current || !stillAuthorized()
            || _config is not { ActiveRoomProfile: { } profile } config)
            return RemoteCenterReply.Rejected("原执行端或房间已经变化，请重新读取");
        var roomType = IsChuanSanRoom ? ControlRoomType.ChuanSan : IsPotRoom ? ControlRoomType.Pot
            : IsArtifactsPurchaseRoom ? ControlRoomType.Purchase : ControlRoomType.Hoeing;
        if (request.Operation == "room.execution.web.get" && request.PayloadJson == null)
            return RemoteCenterReply.Ok(new { RoomCode = profile.RoomCode, RoomType = roomType, Uid = config.PlayerUid });

        var change = request.Operation == "room.execution.web.save" ? Decode<RoomExecutionChange>(request.PayloadJson) : null;
        var query = change?.Target ?? JsonSerializer.Deserialize<RoomExecutionQuery>(request.PayloadJson ?? "{}",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true, NumberHandling = JsonNumberHandling.AllowReadingFromString })
            ?? throw new InvalidOperationException("缺少原房间设置查询");
        if (query.RoomCode != profile.RoomCode || query.Uid != config.PlayerUid || query.RoomType != roomType)
            return RemoteCenterReply.Rejected("房间类型或成员已变化，请重新读取");
        if (change != null && (!Guid.TryParseExact(change.OperationId, "N", out _) || !requestId.EndsWith(change.OperationId, StringComparison.Ordinal)))
            return RemoteCenterReply.Rejected("网页请求与配置写入使用的操作编号不一致");
        bool Current() => stillAuthorized() && ReferenceEquals(profile, _config?.ActiveRoomProfile);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(change == null ? 18 : 55));
        var result = await TransferRoomExecutionAsync(profile, query, change, budget.Token, Current);
        if (result.Status == "unknown") return RemoteCenterReply.Unknown(requestId, result.Message);
        if (result.Status != "ok" || result.Snapshot is not { } snapshot)
            return RemoteCenterReply.Rejected(result.Message);
        var fields = roomType == ControlRoomType.Purchase ? RoomExecutionFields.Purchase : RoomExecutionFields.All;
        return RemoteCenterReply.Ok(new
        {
            Snapshot = snapshot with { Epoch = null },
            // A .NET timestamp does not fit in a browser Number. Round-trip it as decimal text for original BGI receipt recovery.
            ReceiptEpoch = snapshot.Epoch is { } epoch ? new { epoch.ProcessId, StartTicksUtc = epoch.StartTicksUtc.ToString(CultureInfo.InvariantCulture) } : null,
            Fields = fields.Select(f => new { f.Key, f.Label, f.Hint, f.Page, f.Card, f.Global, f.Group }).ToArray()
        }, message: result.Message);
    }
}
