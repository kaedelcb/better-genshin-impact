using System.Windows;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.Views;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private bool _endingPurchaseFinalWait;
    private string? _endedPurchaseWaitId;
    private PurchaseFinalWait? _unconfirmedPurchaseWait;

    private PurchaseFinalWait? CurrentPurchaseFinalWait => IsArtifactsPurchaseRoom && !IsPurchaseViewHistorical && _purchaseView is
        { Ended: false, CurrentRoundId: null, CurrentHostUid: null, FinalWait: { MainUids.Count: > 0 } wait } view
        && view.ActiveRounds is not { Count: > 0 } && wait.BatchId == view.BatchId && wait.WaitUntilUtc == view.WaitUntilUtc
        && wait.MainUids.Distinct(StringComparer.Ordinal).Count() == wait.MainUids.Count
        && wait.MainUids.All(uid => view.Members.Any(m => m.Uid == uid && m.Role == "main" && m.Participating != false
            && m.State is "Waiting" or "Deferred")) ? wait : null;

    private bool PurchaseWaitStillOffline(PurchaseFinalWait wait) => !Members.Any(m => m.Online && wait.MainUids.Contains(m.PlayerUid));

    public bool HasPurchaseFinalWait => CurrentPurchaseFinalWait != null;
    public bool CanEndPurchaseFinalWait => !_endingPurchaseFinalWait
        && CurrentPurchaseFinalWait is { ConfirmationId: { Length: > 0 } id } wait && id != _endedPurchaseWaitId
        && PurchaseWaitStillOffline(wait) && !ReferenceEquals(wait, _unconfirmedPurchaseWait);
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
        && current.MainUids.SequenceEqual(confirmed.MainUids, StringComparer.Ordinal) && PurchaseWaitStillOffline(current);

    private async Task EndPurchaseFinalWaitAsync()
    {
        var wait = CurrentPurchaseFinalWait;
        if (!CanOperateDisplayedRoom || !CanEndPurchaseFinalWait || wait == null) return;
        if (_signalRClient is not { } client || !PurchaseRoomConnectionCurrent(client))
        { AddLog("[狗粮团购] 请先连接当前团购房间"); return; }
        if (!TryEnterConfigTransferOperation("end_purchase_final_wait", out var operation))
        { AddLog(ConfigTransferBlockedMessage); return; }
        using var configOperation = operation;
        var scope = CapturePurchaseScope(client);
        var room = RoomCode;
        var label = $"[狗粮团购] 房间 {room} 批次 {wait.BatchId} ";
        _endingPurchaseFinalWait = true;
        try
        {
            var answer = MemberDialogTheme.ShowYesNo(Application.Current.MainWindow,
                $"房间 {room}，{DescribePurchaseFinalWait(wait)}。\n\n"
                + "确定结束本批对以上离线主号的等待吗？这些主号将记为本批未执行，已完成的结果保留，小号按原设置收尾。",
                "结束本批离线等待", defaultYes: false, width: 460);
            if (answer != MessageBoxResult.Yes) return;
            if (!PurchaseScopeCurrent(client, scope) || !IsCurrentPurchaseFinalWait(wait))
            { AddLog(label + "房间或等待状态已变化，未发送原确认指令"); return; }

            var reply = await RequestEndPurchaseFinalWaitAsync(client, wait, room, Guid.NewGuid().ToString("N"),
                () => PurchaseScopeCurrent(client, scope));
            if (!PurchaseScopeCurrent(client, scope)) { AddLog(label + "原连接已变化，请以最新房间状态为准"); return; }
            AddLog(label + (reply == null ? "结束等待结果未确认，请查看房间状态"
                : reply.Accepted ? reply.Reason ?? "服务端已确认结束本批离线等待" : "未结束等待：" + reply.Reason));
        }
        catch (Exception ex) { AddLog(label + "结束等待结果未确认：" + ex.Message); }
        finally { FinishEndPurchaseFinalWait(wait); }
    }

    private async Task<PurchaseManualReply?> RequestEndPurchaseFinalWaitAsync(SignalRClient client,
        PurchaseFinalWait wait, string room, string operationId, Func<bool> stillCurrent)
    {
        OnPropertyChanged(nameof(CanEndPurchaseFinalWait));
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _unconfirmedPurchaseWait = wait;
        var reply = await client.RequestManualArtifactsPurchaseAsync(new(room, [], EndFinalWait: wait,
            OperationId: operationId), budget.Token);
        if (stillCurrent() && reply != null)
        {
            _unconfirmedPurchaseWait = null;
            if (reply.Accepted) _endedPurchaseWaitId = wait.ConfirmationId;
        }
        return reply;
    }

    private void FinishEndPurchaseFinalWait(PurchaseFinalWait wait)
    {
        // 回执未知时先等下一份服务器视图，再允许人工重新确认。没有自动重发。
        if (ReferenceEquals(_unconfirmedPurchaseWait, wait) && IsCurrentPurchaseFinalWait(wait))
            _unconfirmedPurchaseWait = CurrentPurchaseFinalWait;
        _endingPurchaseFinalWait = false;
        OnPropertyChanged(nameof(CanEndPurchaseFinalWait));
    }
}
