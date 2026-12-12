using System.Text.Json;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private sealed record BgiHolderOptions(string Room, string Operation, string[] Uids, int WaitSeconds);
    private static readonly JsonSerializerOptions HolderMailboxJson = new(JsonSerializerDefaults.Web);

    private async Task RunBgiHolderMailboxAsync(BgiExternalClient client, Func<bool> current, CancellationToken ct)
    {
        // IPC 仅做短请求。领取确认丢失可重读，结果丢失可重发，同一个 ID 只调用一次业务方法。
        async Task<JsonElement> ExchangeAsync(object? payload)
        {
            // 每次交换独立计时。BGI 静默 10 秒会撤下请求，助手需在那之前中止对应等待。
            using var contact = CancellationTokenSource.CreateLinkedTokenSource(ct);
            contact.CancelAfter(TimeSpan.FromSeconds(8));
            while (current())
            {
                contact.Token.ThrowIfCancellationRequested();
                try
                {
                    var reply = await client.SendCommandAsync("ext.holderAction.exchange", payload,
                        TimeSpan.FromSeconds(2), contact.Token).ConfigureAwait(false);
                    contact.Token.ThrowIfCancellationRequested();
                    if (!current()) break;
                    if (!reply.Success) throw new InvalidOperationException(reply.ErrorMessage ?? "BGI 未确认小号管理请求");
                    return JsonSerializer.Deserialize<JsonElement>(reply.Data ?? "{}");
                }
                catch (TimeoutException)
                {
                    await Task.Delay(300, contact.Token).ConfigureAwait(false);
                }
            }
            throw new OperationCanceledException("原 BGI 会话已结束", ct);
        }

        async Task HandleAsync(string id, BgiHolderOptions options)
        {
            async Task<bool> IsPendingAsync() => (await ExchangeAsync(new { id }).ConfigureAwait(false))
                .GetProperty("current").GetBoolean();

            if (!await IsPendingAsync().ConfigureAwait(false) || !current()) return;
            ct.ThrowIfCancellationRequested();
            using var action = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var execution = RequestManagedHoldersAsync(options.Room, options.Operation, options.Uids,
                options.WaitSeconds, action.Token);
            (bool Success, string Message) result;
            try
            {
                while (!execution.IsCompleted)
                {
                    if (await Task.WhenAny(execution, Task.Delay(350, ct)).ConfigureAwait(false) == execution) break;
                    if (!await IsPendingAsync().ConfigureAwait(false))
                    {
                        AddLog("[小号管理] 原 BGI 请求已停止或失效，结束等待。");
                        return;
                    }
                }
                try { result = await execution.ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    result = (false, "小号操作未确认。" + ex.GetBaseException().Message);
                }
            }
            finally
            {
                if (!execution.IsCompleted)
                {
                    ObserveOnlineTask(execution, "结束小号管理等待");
                    await action.CancelAsync().ConfigureAwait(false);
                }
            }

            var receipt = await ExchangeAsync(new { id, success = result.Success, message = result.Message }).ConfigureAwait(false);
            if (!receipt.GetProperty("confirmed").GetBoolean())
                AddLog($"[小号管理] 原 BGI 请求已失效，回执未送达。{result.Message}");
        }

        var interrupted = false;
        while (current() && !ct.IsCancellationRequested)
        {
            try
            {
                var reply = await ExchangeAsync(null).ConfigureAwait(false);
                if (reply.TryGetProperty("id", out var id))
                {
                    var options = reply.GetProperty("options").Deserialize<BgiHolderOptions>(HolderMailboxJson);
                    if (options is not { Room: not null, Operation: not null, Uids: not null })
                        throw new JsonException("缺少小号管理参数");
                    await HandleAsync(id.GetString()!, options).ConfigureAwait(false);
                }
                interrupted = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || !current()) { return; }
            catch (Exception ex)
            {
                if (!interrupted) AddLog($"[小号管理] 本机通信中断。{ex.GetBaseException().Message}");
                interrupted = true;
            }
            await Task.Delay(interrupted ? 1500 : 500, ct).ConfigureAwait(false);
        }
    }
}
