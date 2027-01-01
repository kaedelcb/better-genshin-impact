namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private AppPage _teamReturnPage = AppPage.Home;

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
