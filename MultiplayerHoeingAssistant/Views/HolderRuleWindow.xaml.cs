using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Helpers;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

internal partial class HolderRuleWindow : Window
{
    private const int MaxRules = 48;
    private readonly ObservableCollection<RuleDraft> _drafts = [];
    private readonly IReadOnlyDictionary<string, string> _members, _holders;
    private readonly HolderRule _defaultStart;
    private readonly bool _implicitStart;
    internal IReadOnlyList<HolderRule>? Result { get; private set; }
    internal IReadOnlyList<int> Disabled { get; private set; } = [];

    internal HolderRuleWindow(Window owner, bool hoeing, IReadOnlyList<HolderRule>? rules, IReadOnlyList<int> disabled,
        IReadOnlyDictionary<string, string> members, IReadOnlyDictionary<string, string> holders, bool addStop)
    {
        InitializeComponent();
        Owner = owner;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        foreach (var key in new object[] { typeof(TextBox), "RoomInputSurface", "RoomSurface", "RoomInk", "RoomEdge",
                     "RoomWarning", "RoomPaneHeading", "RoomSectionHeading", "RoomHelperText", "RoomCard", "RoomFormLabel",
                     "RoomLaunchCheck", "RoomFocusVisual", "RoomBookActions", "RoomAction", "RoomMainAction", "GoldComboBox" })
            if (owner.TryFindResource(key) is { } resource) Resources[key] = resource;
        if (DpiAwarenessController.GetLogicalWorkAreaRect(this, owner) is { } area)
        {
            MinWidth = Math.Min(MinWidth, area.Width);
            MinHeight = Math.Min(MinHeight, area.Height);
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
        }

        _members = members;
        _holders = holders;
        _defaultStart = new(hoeing ? "ready" : "joined", "start");
        _implicitStart = rules == null;
        foreach (var rule in rules ?? [_defaultStart])
            _drafts.Add(new(rule, members, holders) { Enabled = !disabled.Contains(_drafts.Count) });
        if (addStop && _drafts.Count < MaxRules) _drafts.Add(new(new("batch", "stop"), members, holders));
        RuleList.ItemsSource = _drafts;
        UpdateList();
        Loaded += (_, _) => FocusField(addStop ? _drafts.Count - 1 : 0, "WhenBox");
    }

    internal static bool SameRules(IReadOnlyList<HolderRule>? a, IReadOnlyList<HolderRule>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var left = a[i];
            var right = b[i];
            if ((left with { Members = right.Members, Targets = right.Targets }) != right
                || !(left.Members ?? []).SequenceEqual(right.Members ?? [])
                || !(left.Targets ?? []).SequenceEqual(right.Targets ?? [])) return false;
        }
        return true;
    }

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void UpdateList()
    {
        for (var i = 0; i < _drafts.Count; i++) _drafts[i].Heading = $"规则 {i + 1}";
        EmptyHint.Visibility = _drafts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddRuleButton.IsEnabled = _drafts.Count < MaxRules;
        RuleError.Visibility = AddRuleButton.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        RuleError.Text = $"最多可添加 {MaxRules} 条规则。";
    }

    private void FocusField(int index, string name)
    {
        RuleList.UpdateLayout();
        if (index >= 0 && RuleList.ItemContainerGenerator.ContainerFromIndex(index) is ContentPresenter row
            && row.ContentTemplate.FindName(name, row) is FrameworkElement input)
        {
            input.BringIntoView();
            if (!input.Focus()) input.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
        else AddRuleButton.Focus();
    }

    private void AddRuleClick(object sender, RoutedEventArgs e)
    {
        if (_drafts.Count >= MaxRules) return;
        _drafts.Add(new(_defaultStart, _members, _holders));
        UpdateList();
        FocusField(_drafts.Count - 1, "WhenBox");
    }

    private void RemoveRuleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RuleDraft draft }) return;
        var index = _drafts.IndexOf(draft);
        _drafts.Remove(draft);
        UpdateList();
        FocusField(Math.Min(index, _drafts.Count - 1), "WhenBox");
    }

    private void ApplyClick(object sender, RoutedEventArgs e)
    {
        var rules = new List<HolderRule>(_drafts.Count);
        foreach (var draft in _drafts)
        {
            if (draft.TryBuild(out var rule) is { } error)
            {
                RuleError.Text = $"{draft.Heading} · {error.Message}";
                RuleError.Visibility = Visibility.Visible;
                FocusField(rules.Count, error.Field);
                return;
            }
            rules.Add(rule);
        }
        // An explicitly empty list must never re-enable the default trigger.
        Disabled = Enumerable.Range(0, _drafts.Count).Where(i => !_drafts[i].Enabled).ToArray();
        Result = _implicitStart && Disabled.Count == 0 && SameRules(rules, [_defaultStart]) ? null : rules;
        DialogResult = true;
    }

    private sealed class Choice(string id, string label, bool selected, Action? changed = null)
    {
        public string Id { get; } = id;
        public string Label { get; } = label;
        public bool Selected
        {
            get => selected;
            set { selected = value; changed?.Invoke(); }
        }
    }

    private sealed class Selection : ViewModelBase
    {
        private readonly string _heading;
        private readonly string _all;
        private readonly IReadOnlyDictionary<string, string> _available;
        public Choice[] Choices { get; }
        public string[] Checked => Choices.Where(c => c.Selected).Select(c => c.Id).ToArray();
        public bool Invalid => Choices.Any(c => c.Selected && !_available.ContainsKey(c.Id));
        public string Summary => $"{_heading} · " + (Checked.Length == 0 ? _all : $"已选 {Checked.Length} 人");
        public string Hint => $"不勾选时使用{_all}。";

        public Selection(string heading, string all, IReadOnlyDictionary<string, string> available, IReadOnlyList<string>? selected)
        {
            _heading = heading;
            _all = all;
            _available = available;
            var ids = (selected ?? []).ToHashSet(StringComparer.Ordinal);
            // Keep obsolete selections visible so an edit cannot silently widen their scope to everyone.
            Choices = available.Keys.Union(ids).Select(id =>
            {
                var label = !available.TryGetValue(id, out var name) ? $"{id}（已不在可选名单）"
                    : string.IsNullOrWhiteSpace(name) || id == name ? id : $"{name}（{id}）";
                return new Choice(id, label, ids.Contains(id), () => OnPropertyChanged(nameof(Summary)));
            }).ToArray();
        }
    }

    private sealed class RuleDraft : ViewModelBase
    {
        private string _heading = "", _when;
        public string Heading { get => _heading; set => SetProperty(ref _heading, value); }
        public string When
        {
            get => _when;
            set
            {
                if (!SetProperty(ref _when, value)) return;
                OnPropertyChanged(nameof(CountVisibility));
                OnPropertyChanged(nameof(TimeVisibility));
                OnPropertyChanged(nameof(MinutesVisibility));
                OnPropertyChanged(nameof(MinutesLabel));
                OnPropertyChanged(nameof(TaskVisibility));
                OnPropertyChanged(nameof(MembersVisibility));
            }
        }
        public bool Enabled { get; set; } = true;
        public string Operation { get; set; }
        public string Count { get; set; }
        public string Minutes { get; set; }
        public string Time { get; set; }
        public string TaskType { get; set; }
        public string TaskName { get; set; }
        public Choice[] Days { get; }
        public Selection Members { get; }
        public Selection Targets { get; }
        public Visibility CountVisibility => When is "joined" or "ready" ? Visibility.Visible : Visibility.Collapsed;
        public Visibility TimeVisibility => When == "time" ? Visibility.Visible : Visibility.Collapsed;
        public Visibility MinutesVisibility => When is "batch" or "absent" or "uptime" ? Visibility.Visible : Visibility.Collapsed;
        public string MinutesLabel => When == "uptime" ? "运行时长（分钟）" : "触发后延迟（分钟）";
        public Visibility TaskVisibility => When is "taskStart" or "taskSuccess" or "taskEnd" ? Visibility.Visible : Visibility.Collapsed;
        public Visibility MembersVisibility => When is "batch" or "absent" || CountVisibility == Visibility.Visible
            ? Visibility.Visible : TaskVisibility;

        public RuleDraft(HolderRule rule, IReadOnlyDictionary<string, string> members, IReadOnlyDictionary<string, string> holders)
        {
            _when = rule.When;
            Operation = rule.Operation;
            Count = rule.Count.ToString();
            Minutes = rule.Minutes.ToString();
            Time = rule.Time ?? "08:00";
            TaskType = rule.TaskType ?? "group";
            TaskName = rule.TaskName ?? "";
            Days = "一二三四五六日".Select((day, i) => new Choice(i.ToString(), "周" + day, (rule.Days & (1 << i)) != 0)).ToArray();
            Members = new("触发成员", "全部主号", members, rule.Members);
            Targets = new("目标小号", "全部已选小号", holders, rule.Targets);
        }

        public (string Field, string Message)? TryBuild(out HolderRule rule)
        {
            rule = new(When, Operation);
            var count = 1;
            var minutes = 0;
            var days = 127;
            var timed = TimeVisibility == Visibility.Visible;
            var task = TaskVisibility == Visibility.Visible;
            var members = MembersVisibility == Visibility.Visible ? Members.Checked : [];
            var targets = Targets.Checked;
            if (MembersVisibility == Visibility.Visible && Members.Invalid) return ("MemberSelection", "请移除已不在名单中的触发成员。");
            if (Targets.Invalid) return ("TargetSelection", "请移除已不在名单中的目标小号。");
            if (CountVisibility == Visibility.Visible && (!int.TryParse(Count, out count) || count is < 0 or > 64
                || members.Length > 0 && count > members.Length)) return ("CountBox", "人数请填 0 到 64 的整数，且不能超过指定成员数。");
            if (MinutesVisibility == Visibility.Visible && (!int.TryParse(Minutes, out minutes) || minutes is < 0 or > 525600))
                return ("MinutesBox", "分钟数请填 0 到 525600 的整数。");
            if (timed)
            {
                if (!TimeOnly.TryParseExact(Time.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    return ("TimeBox", "时间请使用 24 小时制，例如 08:30。");
                days = Days.Select((day, i) => day.Selected ? 1 << i : 0).Sum();
                if (days == 0) return ("Weekdays", "请至少勾选一天。");
            }
            rule = new(When, Operation, members.Length == 0 ? null : members, count, timed ? Time.Trim() : null,
                days, minutes, task ? TaskType : null, task && !string.IsNullOrWhiteSpace(TaskName) ? TaskName.Trim() : null,
                targets.Length == 0 ? null : targets);
            return null;
        }
    }
}
