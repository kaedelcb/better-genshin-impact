using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    internal bool CanQuickStart => IsExecutorMode && !_disposing && CanEditConfiguration
        && !RoomSwitchHasPendingRequest && !RoomSwitchBlocksRoomOperations;
    public QuickStartSettings QuickStart => RoomViewConfig?.QuickStart ?? new();
    public AssistantFirstPage FirstPage
    {
        get => RoomViewConfig?.FirstPage ?? AssistantFirstPage.Home;
        set
        {
            if (value == FirstPage || !Enum.IsDefined(value)) return;
            if (!SaveStartupPreferences(value, QuickStart))
                System.Windows.MessageBox.Show("启动第一页面保存失败，请稍后重试。", "助手设置");
        }
    }

    public string FirstPageSummary
    {
        get
        {
            var name = FirstPage switch
            {
                AssistantFirstPage.StartupCenter => "启动中心",
                AssistantFirstPage.TaskCenter => "任务中心",
                _ => "耕地机"
            };
            if (IsObserverMode && FirstPage == AssistantFirstPage.TaskCenter) return "任务中心（监控端暂用耕地机）";
            return IsExecutorMode && QuickStart.Enabled && FirstPage != AssistantFirstPage.TaskCenter
                ? name + "（快速启动优先进入任务中心）" : name;
        }
    }

    private void NotifyStartupPreferences()
    {
        OnPropertyChanged(nameof(QuickStart));
        OnPropertyChanged(nameof(FirstPage));
        OnPropertyChanged(nameof(FirstPageSummary));
    }

    internal bool SaveStartupPreferences(AssistantFirstPage page, QuickStartSettings quickStart)
    {
        if (!CanEditConfiguration || _config is not { } config || _configManager is null) return false;
        var previous = (config.FirstPage, config.QuickStart);
        (config.FirstPage, config.QuickStart) = (page, quickStart);
        var saved = _configManager.TrySave(config);
        if (!saved) (config.FirstPage, config.QuickStart) = previous;
        NotifyStartupPreferences();
        return saved;
    }
}
