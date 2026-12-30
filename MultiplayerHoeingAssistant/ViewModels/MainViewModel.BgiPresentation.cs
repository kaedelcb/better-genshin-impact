using System.Text.Json;
using System.Windows;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private readonly SemaphoreSlim _presentationGate = new(1, 1);
    private BgiEpoch? _visibleBgi;
    private string? _lastPresentationNotice;
    private volatile bool _releasePending;
    internal bool BgiTemporarilyVisible => _visibleBgi is { } epoch
        && CoordinatedBatchLoop.SameEpoch(epoch, _externalClient?.ServerEpoch);

    public bool HideBgi
    {
        get => _config?.HideBgi == true;
        set => SetHideBgi(value);
    }

    private bool SetHideBgi(bool enabled)
    {
        if (_config is null || !IsExecutorMode || !CanEditConfiguration || _disposing) return false;
        if (_config.HideBgi == enabled) return true;
        _config.HideBgi = enabled;
        if (_configManager?.TrySave(_config) != true)
        {
            _config.HideBgi = !enabled;
            OnPropertyChanged(nameof(HideBgi));
            ReportPresentationNotice("隐藏 BGI 设置保存失败，请稍后重试。");
            return false;
        }
        _releasePending = !enabled;
        OnPropertyChanged(nameof(HideBgi));
        _ = ApplyBgiPresentationAsync(enabled ? "hide" : "release", explicitRequest: true);
        return true;
    }

    private void SyncBgiPresentation()
    {
        if (IsExecutorMode && (HideBgi || _releasePending))
            _ = ApplyBgiPresentationAsync(HideBgi ? "sync" : "release", explicitRequest: false);
    }

    internal Task ToggleBgiPresentationAsync() => ApplyBgiPresentationAsync(
        BgiTemporarilyVisible ? "hide" : "show", explicitRequest: true);

    private async Task ApplyBgiPresentationAsync(string action, bool explicitRequest)
    {
        await _presentationGate.WaitAsync();
        try
        {
            if (_disposing || !IsExecutorMode || (action == "release" ? !_releasePending : !HideBgi)) return;
            if (explicitRequest && _externalClient?.State != BgiExternalLinkState.Ready)
            {
                if (string.IsNullOrWhiteSpace(_config?.BgiPath))
                    throw new InvalidOperationException("请先配置 BGI 路径。");
                if (!BgiProcessMonitor.TryGetCurrentSessionBgiProcessesStrict(out var processes, out var error))
                    throw new InvalidOperationException(error);
                foreach (var process in processes) process.Dispose();
                if (processes.Length == 0)
                {
                    if (action == "show") ReportPresentationNotice("BGI 尚未运行，启动任务后可从这里显示。");
                    if (action == "release") _releasePending = false;
                    return;
                }
                await TryProbeExternalChannelAsync(DateTime.UtcNow.AddSeconds(5), true, CancellationToken.None);
            }
            if (_disposing || !IsExecutorMode || (action == "release" ? !_releasePending : !HideBgi)) return;
            var (client, failure) = InspectTaskCenterClientBinding();
            if (client?.ServerEpoch is not { } epoch)
                throw new InvalidOperationException(failure ?? "BGI 尚未连通，连接后将重新同步显示设置。");
            if (!client.HasCapability("assistant.presentation.v1"))
                throw new InvalidOperationException("当前 BGI 版本不支持隐藏，请更新 BGI。");
            var reply = await client.SendCommandAsync("ext.assistant.presentation", new
            {
                action,
                bgiEpoch = new { processId = epoch.ProcessId, startTicksUtc = epoch.StartTicksUtc }
            }, TimeSpan.FromSeconds(5));
            if (!reply.Success) throw new InvalidOperationException(reply.ErrorMessage ?? "BGI 未确认显示操作。");
            if (!ReferenceEquals(client, _externalClient) || !CoordinatedBatchLoop.SameEpoch(epoch, client.ServerEpoch)) return;
            using var doc = JsonDocument.Parse(reply.Data!);
            if (doc.RootElement.GetProperty("managed").GetBoolean() != (action != "release"))
                throw new InvalidOperationException("BGI 仍由其他助手管理。");
            if (action == "release") _releasePending = false;
            UpdatePresentation(epoch, doc.RootElement);
        }
        catch (Exception ex)
        {
            if (!_disposing) ReportPresentationNotice("BGI 显示状态未确认。" + ex.Message);
        }
        finally { _presentationGate.Release(); }
    }

    private void ObserveBgiPresentation(BgiExternalEvent evt)
    {
        if (IsExecutorMode && HideBgi && evt.Epoch is { } epoch
            && CoordinatedBatchLoop.SameEpoch(epoch, _externalClient?.ServerEpoch))
            UpdatePresentation(epoch, evt.Payload);
    }

    private void UpdatePresentation(BgiEpoch epoch, JsonElement data)
    {
        _visibleBgi = data.GetProperty("hidden").GetBoolean() ? null : epoch;
        var notice = data.TryGetProperty("notice", out var value) ? value.GetString() : null;
        if (notice == _lastPresentationNotice) return;
        _lastPresentationNotice = notice;
        if (!string.IsNullOrWhiteSpace(notice)) ReportPresentationNotice(notice);
    }

    private void ReportPresentationNotice(string message)
    {
        AddLog("[隐藏 BGI] " + message);
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposing && Application.Current is App app)
                app.ShowTrayBalloon("BGI 提示", message.Length > 180 ? message[..180] + "…" : message);
        }));
    }
}
