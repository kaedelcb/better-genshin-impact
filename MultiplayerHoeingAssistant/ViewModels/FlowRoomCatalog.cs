using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.ViewModels;

/// <summary>每个中心页面独享执行端的可选房间。仅在编辑房间时读取，三个入口共用在途请求。</summary>
public sealed class FlowRoomCatalog(Func<Task<IReadOnlyList<RoomSwitchChoice>>> read)
{
    private Task? _pending;
    public IReadOnlyList<RoomSwitchChoice> Choices { get; private set; } = [];
    public string? Notice { get; private set; }
    public bool Loading { get; private set; }
    public bool Loaded { get; private set; }
    internal event Action? Changed;

    public Task RefreshAsync()
    {
        if (_pending is not { IsCompleted: false }) _pending = ReadAsync();
        return _pending;
    }

    private async Task ReadAsync()
    {
        try
        {
            var request = read();
            if (!request.IsCompleted)
            {
                Loading = true;
                Changed?.Invoke();
            }
            var rooms = await request;
            Choices = rooms.Where(r => !string.IsNullOrWhiteSpace(r.Id) && !string.IsNullOrWhiteSpace(r.Name))
                .GroupBy(r => r.Id, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
            Notice = Choices.Count == 0 ? "执行端暂无可选房间，请先在管理房间中保存档案。" : null;
            Loaded = true;
        }
        catch (Exception ex)
        {
            Choices = [];
            Loaded = false;
            Notice = "读取执行端房间失败，请重新打开重试。" + ex.Message;
        }
        Loading = false;
        Changed?.Invoke();
    }

    // 旧版手填的名称只在唯一匹配时回显。失效 ID 不能按名称改绑另一间房。
    public RoomSwitchChoice? Resolve(string? id, string? name)
    {
        if (!string.IsNullOrWhiteSpace(id)) return Choices.FirstOrDefault(c => c.Id == id);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var matches = Choices.Where(c => string.Equals(c.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public IReadOnlyList<RoomSwitchChoice> Options(StartupStep step) => step.Kind == StartupStepKinds.NotifyOnline
        ? [new("", "当前房间"), .. Choices] : Choices;

    public string? SelectedId(StartupStep step) => FlowRoomAction.From(step).HasTarget
        ? Resolve(step.RoomProfileId, step.TargetRoomName)?.Id : step.Kind == StartupStepKinds.NotifyOnline ? "" : null;

    public string Hint(StartupStep step) => Loading ? "正在读取执行端房间…" : Notice ?? (FlowRoomAction.From(step).HasTarget && SelectedId(step) is null
        ? "已选房间不可用，请重新选择。" : step.Kind == StartupStepKinds.NotifyOnline
        ? "默认在当前房间上线，指定房间时先切换。收到登记确认后继续。" : "请选择目标房间，房间就绪后继续。");
}
