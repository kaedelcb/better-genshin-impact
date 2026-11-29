using System.IO;
using System.Text.Json;

namespace MultiplayerHoeingAssistant.Services;

internal sealed record AssistantUiScalePreference(bool Enabled = false, int Percent = 100)
{
    internal static IReadOnlyList<int> Choices { get; } = Array.AsReadOnly(new[] { 75, 100, 110, 125, 150, 175, 200, 225, 250 });
}

/// <summary>本机外观偏好独立于房间配置及其导入/远程编辑。</summary>
internal sealed class AssistantUiScaleStore(string directory)
{
    private readonly string _path = Path.Combine(directory, "assistant-ui-scale.json");

    internal AssistantUiScalePreference Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<AssistantUiScalePreference>(File.ReadAllText(_path));
            return settings is not null && AssistantUiScalePreference.Choices.Contains(settings.Percent)
                ? settings : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal void Save(AssistantUiScalePreference preference)
    {
        Directory.CreateDirectory(directory);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(preference));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
