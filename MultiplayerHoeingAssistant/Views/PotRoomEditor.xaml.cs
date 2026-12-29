using System.Windows;
using System.Windows.Controls;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

public partial class PotRoomEditor : UserControl
{
    public PotRoomEditor()
    {
        InitializeComponent();
        Limit.ItemsSource = Enumerable.Range(1, 6);
        Limit.SelectedItem = 6;
        MainWorlds.Click += (_, _) => RefreshCount();
        HolderWorlds.Click += (_, _) => RefreshCount();
        Limit.SelectionChanged += (_, _) => SettingsChanged?.Invoke();
    }

    internal event Action? SettingsChanged;

    private IEnumerable<CheckBox> Rows => Pool.Children.OfType<CheckBox>();
    internal PotRoomSettings Settings => new(Rows.Where(row => row.IsChecked == true).Select(row => (string)row.Tag).ToList(),
        MainWorlds.IsChecked == true, HolderWorlds.IsChecked == true, Limit.SelectedItem is int n ? n : 6);

    internal void LoadMembers(IEnumerable<OwnedAssistantRoomMember> members, PotRoomSettings? saved)
    {
        var settings = saved ?? Settings;
        MainWorlds.IsChecked = settings.MainWorlds;
        HolderWorlds.IsChecked = settings.HolderWorlds;
        Limit.SelectedItem = Math.Clamp(settings.Limit, 1, 6);
        Search.Clear();
        Pool.Children.Clear();
        foreach (var member in members)
        {
            var row = new CheckBox
            {
                Tag = member.Uid, Margin = new Thickness(0, 5, 16, 5),
                Content = string.IsNullOrWhiteSpace(member.Name) ? member.Uid : $"{member.Name} · {member.Uid}",
                IsChecked = settings.HolderUids.Contains(member.Uid, StringComparer.Ordinal)
            };
            row.SetResourceReference(StyleProperty, "RoomLaunchCheck");
            row.SetResourceReference(ContentControl.ContentTemplateProperty, "RoomWrappingText");
            row.Click += (_, _) => RefreshCount();
            Pool.Children.Add(row);
        }
        Search.Visibility = Pool.Children.Count > 8 ? Visibility.Visible : Visibility.Collapsed;
        RefreshCount();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (Pool == null) return;
        foreach (var row in Rows)
            row.Visibility = row.Content.ToString()!.Contains(Search.Text.Trim(), StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static string? Validate(PotRoomSettings settings, IReadOnlyCollection<string> members)
    {
        if (!settings.MainWorlds && !settings.HolderWorlds) return "请至少选择一种采集世界。";
        if (settings.Limit is < 1 or > 6) return "每位主号的本次上限应为 1～6 个世界。";
        if (settings.HolderUids.Distinct().Count() != settings.HolderUids.Count || settings.HolderUids.Except(members).Any())
            return "小号名单已变化，请从本房成员中重新选择。";
        if (members.Count <= settings.HolderUids.Count) return "请至少保留一个主号跟跑。";
        if (!settings.MainWorlds && settings.HolderUids.Count == 0) return "只采小号世界时，请至少勾选一个小号。";
        return null;
    }

    private void RefreshCount()
    {
        var settings = Settings;
        Count.Text = $"{Pool.Children.Count - settings.HolderUids.Count} 个主号 · {settings.HolderUids.Count} 个小号";
        Issue.Text = Validate(settings, Rows.Select(row => (string)row.Tag).ToList()) ?? "";
        SettingsChanged?.Invoke();
    }
}
