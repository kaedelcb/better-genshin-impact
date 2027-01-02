using MultiplayerHoeingAssistant.Helpers;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private AppPage _teamReturnPage = AppPage.Home;

    public string TeamSquareUrl => _config?.TeamSquareUrl ?? TeamSquareSite.DefaultPublicUrl;

    public bool TrySaveTeamSquareUrl(string? value, out string normalized, out string error)
    {
        if (!TeamSquareSite.TryNormalizePublicUrl(value, out normalized, out error)) return false;
        if (_config is null)
        {
            error = "设置尚未加载，请稍后重试。";
            return false;
        }
        _config.TeamSquareUrl = normalized;
        _configManager?.Save(_config);
        OnPropertyChanged(nameof(TeamSquareUrl));
        return true;
    }

    /// <summary>打开公共组队广场，不依赖活动房间、远程目标或成员状态。</summary>
    public RelayCommand ShowTeamSquareCommand => new(_ =>
    {
        if (CurrentPage == AppPage.TeamSquare) return;
        _teamReturnPage = CurrentPage;
        CurrentPage = AppPage.TeamSquare;
    });

    public RelayCommand ReturnFromTeamSquareCommand => new(_ =>
    {
        if (CurrentPage == AppPage.TeamSquare) CurrentPage = _teamReturnPage;
    });
}
