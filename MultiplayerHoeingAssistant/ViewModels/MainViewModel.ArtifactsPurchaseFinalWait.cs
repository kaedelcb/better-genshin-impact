using System.Windows;
using Mistletoe.Shared;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private bool _endingPurchaseFinalWait;
    private string? _endedPurchaseWaitId;
    private PurchaseFinalWait? _unconfirmedPurchaseWait;

    private PurchaseFinalWait? CurrentPurchaseFinalWait => IsArtifactsPurchaseRoom && _purchaseView is
        { Ended: false, CurrentRoundId: null, CurrentHostUid: null, FinalWait: { MainUids.Count: > 0 } wait } view
        && wait.BatchId == view.BatchId && wait.WaitUntilUtc == view.WaitUntilUtc ? wait : null;

    public bool HasPurchaseFinalWait => CurrentPurchaseFinalWait != null;
    public bool CanEndPurchaseFinalWait => !_endingPurchaseFinalWait
        && CurrentPurchaseFinalWait is { ConfirmationId: { Length: > 0 } id } wait && id != _endedPurchaseWaitId
        && !ReferenceEquals(wait, _unconfirmedPurchaseWait);
    public string PurchaseFinalWaitText => CurrentPurchaseFinalWait is { } wait ? DescribePurchaseFinalWait(wait) : "";
    public RelayCommand EndPurchaseFinalWaitCommand => new(_ => ObserveOnlineTask(EndPurchaseFinalWaitAsync(), "结束本批离线等待"));

    private string DescribePurchaseFinalWait(PurchaseFinalWait wait)
    {
        var mains = wait.MainUids.Select(uid =>
        {
            var name = Members.FirstOrDefault(m => m.PlayerUid == uid)?.PlayerName;
            return string.IsNullOrWhiteSpace(name) || name == uid ? uid : $"{name}（{uid}）";
        });
        return $"等待 {string.Join("、", mains)}，截止 {wait.WaitUntilUtc.ToLocalTime():MM-dd HH:mm:ss}（本地时间）";
    }

    internal bool IsCurrentPurchaseFinalWait(PurchaseFinalWait confirmed) =>
        CurrentPurchaseFinalWait is { ConfirmationId.Length: > 0 } current && current.ConfirmationId == confirmed.ConfirmationId
        && current.BatchId == confirmed.BatchId && current.WaitUntilUtc == confirmed.WaitUntilUtc
        && current.MainUids.SequenceEqual(confirmed.MainUids, StringComparer.Ordinal);

    private async Task EndPurchaseFinalWaitAsync()
    {
        if (!CanOperateDisplayedRoom || !CanEndPurchaseFinalWait || CurrentPurchaseFinalWait is not { } wait) return;
        if (_signalRClient is not { } client || !PurchaseRoomConnectionCurrent(client))
        { AddLog("[狗粮团购] 请先连接当前团购房间"); return; }
        if (!TryEnterConfigTransferOperation("end_purchase_final_wait", out var operation))
        { AddLog(ConfigTransferBlockedMessage); return; }
        using var configOperation = operation;
        var context = CurrentControlContext();
        var epoch = client.DesktopControlEpoch;
        var cancellation = Volatile.Read(ref _purchaseOnlineCancellationVersion);
        var room = RoomCode;
        var label = $"[狗粮团购] 房间 {room} 批次 {wait.BatchId} ";
        _endingPurchaseFinalWait = true;
        try
        {
            var answer = MessageBox.Show($"房间 {room}，{DescribePurchaseFinalWait(wait)}。\n\n"
                + "确定结束本批对以上离线主号的等待吗？这些主号将记为本批未执行，已完成的结果保留，小号按原设置收尾。",
                "结束本批离线等待", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            if (!CanOperateDisplayedRoom || !PurchaseRoomConnectionCurrent(client) || context != CurrentControlContext()
                || epoch != client.DesktopControlEpoch || cancellation != Volatile.Read(ref _purchaseOnlineCancellationVersion)
                || RoomSwitchHasPendingRequest || Volatile.Read(ref _ordinaryStopInProgress) != 0 || !IsCurrentPurchaseFinalWait(wait))
            { AddLog(label + "房间或等待状态已变化，未发送原确认指令"); return; }

            OnPropertyChanged(nameof(CanEndPurchaseFinalWait));
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            _unconfirmedPurchaseWait = wait;
            var reply = await client.RequestManualArtifactsPurchaseAsync(new(room, [], EndFinalWait: wait), budget.Token);
            if (reply != null) _unconfirmedPurchaseWait = null;
            if (reply?.Accepted == true) _endedPurchaseWaitId = wait.ConfirmationId;
            AddLog(label + (reply == null ? "结束等待结果未确认，请查看房间状态"
                : reply.Accepted ? reply.Reason ?? "服务端已确认结束本批离线等待" : "未结束等待：" + reply.Reason));
        }
        catch (Exception ex) { AddLog(label + "结束等待结果未确认：" + ex.Message); }
        finally
        {
            // 回执未知时先等下一份服务器视图，再允许人工重新确认。没有自动重发。
            if (ReferenceEquals(_unconfirmedPurchaseWait, wait) && IsCurrentPurchaseFinalWait(wait))
                _unconfirmedPurchaseWait = CurrentPurchaseFinalWait;
            _endingPurchaseFinalWait = false;
            OnPropertyChanged(nameof(CanEndPurchaseFinalWait));
        }
    }
}
