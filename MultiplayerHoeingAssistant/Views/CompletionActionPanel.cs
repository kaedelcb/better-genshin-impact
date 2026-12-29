using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Markup;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

/// <summary>绑定弹窗的完成动作编辑器；目录属于被编辑的执行端，迟到响应不得改变新目标。</summary>
internal sealed class CompletionActionPanel
{
    private readonly Func<string, string, string, Task<CompletionTargetCatalog?>> _loadCatalog;
    private readonly Func<string, string, string, CancellationToken, Task<CompletionTargetCatalog?>>? _refreshCatalog;
    private CancellationTokenSource? _refreshCancellation;
    private IReadOnlyList<string> _groups;
    private IReadOnlyList<string> _oneClicks;
    private readonly bool _supported;
    private readonly bool _waitingTaskOnly;
    private const string RoomCatalogUnavailable = "未取得该成员执行端的房间档案。请确认助手已更新并在线，重新打开绑定，或在执行端本机设置。";
    private readonly bool _canEditRoomSwitch;
    private readonly TaskConflictPolicySettings _initialSettings;
    private (string Type, string Key) _targetIdentity;
    private readonly StackPanel _layer2Panel = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly StackPanel _roomSwitchPanel = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly StackPanel _specifiedPanel = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _roomSelectionStatus;
    private readonly TextBlock _catalogStatus;
    private CompletionTargetCatalog? _catalog;
    private string _workflowId;
    private string _workflowName;
    private string _nodeId;
    private string _nodeName;
    private string _revision;
    private bool _updating;
    private bool _loading;
    private bool _confirmRevisionOnLoad;
    private long _request;

    internal StackPanel Root { get; } = new() { Margin = new Thickness(0, 10, 0, 0) };
    internal TextBlock DescriptionBlock { get; }
    internal ComboBox PolicyCombo { get; }
    internal ComboBox ActionCombo { get; }
    internal ComboBox RoomTargetCombo { get; }
    internal ComboBox AfterSwitchCombo { get; }
    internal ComboBox TypeCombo { get; }
    internal ComboBox NameCombo { get; }
    internal ComboBox StartModeCombo { get; }
    internal ComboBox NodeCombo { get; }
    internal TextBox PriorityBox { get; }
    internal Button RefreshButton { get; }
    internal Task CatalogLoadTask { get; private set; } = Task.CompletedTask;

    private sealed record WorkflowChoice(string Id, string Label)
    {
        public override string ToString() => Label;
    }
    private sealed record NodeChoice(CompletionTargetNode Node, int Index)
    {
        public string Label => $"{Index + 1}. {Node.Name}";
        public override string ToString() => Label;
    }

    private sealed record RoomChoice(RoomSwitchCompletion Completion, bool Available)
    {
        public string Label => (Available ? "" : "已失效：")
            + (string.IsNullOrWhiteSpace(Completion.TargetName) ? "未确认名称" : Completion.TargetName)
            + " · " + (string.IsNullOrWhiteSpace(Completion.TargetRoomCode) ? "未选择房间" : Completion.TargetRoomCode)
            + (string.IsNullOrWhiteSpace(Completion.TargetServerUrl) ? "" : " · " + Completion.TargetServerUrl);
        public override string ToString() => Label;
    }

    internal CompletionActionPanel(TaskConflictPolicySettings settings, IReadOnlyList<string> groups,
        IReadOnlyList<string> oneClicks, string description,
        Func<string, string, string, Task<CompletionTargetCatalog?>> loadCatalog, bool supported = true,
        Func<ComboBox>? createCombo = null,
        Func<string, string, string, CancellationToken, Task<CompletionTargetCatalog?>>? refreshCatalog = null,
        IReadOnlyList<RoomSwitchCompletion>? roomSwitchChoices = null, bool waitingTaskOnly = false)
    {
        _groups = groups;
        _waitingTaskOnly = waitingTaskOnly;
        _oneClicks = oneClicks;
        _loadCatalog = loadCatalog;
        _refreshCatalog = refreshCatalog;
        _supported = supported;
        // null 表示没有拿到该执行端的权威目录；不同于已读取但没有其他房间的空列表。
        _canEditRoomSwitch = roomSwitchChoices != null;
        _initialSettings = CopySettings(settings);
        _workflowId = settings.SpecifiedWorkflowId;
        _workflowName = settings.SpecifiedTaskName;
        _nodeId = settings.SpecifiedStartTaskId;
        _nodeName = settings.SpecifiedStartTaskName;
        _revision = settings.SpecifiedConfigRevision;
        _updating = true;
        var gold = new SolidColorBrush(Color.FromRgb(0xE8, 0xC9, 0x6D));
        var dim = new SolidColorBrush(Color.FromRgb(0xB8, 0xB1, 0xD4));
        var inner = new StackPanel { IsEnabled = supported };
        Root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x47, 0xD4, 0xAF, 0x37)),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x26, 0x23, 0x4E)),
            Padding = new Thickness(10, 8, 10, 10), Child = inner
        });
        inner.Children.Add(Text(waitingTaskOnly ? "等待期间任务" : "完成后动作", gold, 12));
        DescriptionBlock = Text(description, dim);
        inner.Children.Add(DescriptionBlock);
        PolicyCombo = Combo();
        PolicyCombo.ItemsSource = waitingTaskOnly ? new[] { "不执行额外任务", "执行指定任务" } : new[] { "恢复任务", "执行动作" };
        inner.Children.Add(PolicyCombo);
        ActionCombo = Combo();
        ActionCombo.ItemsSource = new[] { "停止", "执行指定任务", "切换助手房间" };
        if (waitingTaskOnly) ActionCombo.Visibility = Visibility.Collapsed;
        _layer2Panel.Children.Add(ActionCombo);
        _roomSwitchPanel.Children.Add(Text("目标助手房间", gold, 12));
        RoomTargetCombo = Combo();
        RoomTargetCombo.ClipToBounds = true;
        // 列表项换行而非无限扩展 Popup；收起时下方文字仍提供完整房间身份。
        var roomLabel = new FrameworkElementFactory(typeof(TextBlock));
        roomLabel.SetBinding(TextBlock.TextProperty, new Binding(nameof(RoomChoice.Label)));
        roomLabel.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        roomLabel.SetBinding(FrameworkElement.MaxWidthProperty, new Binding(nameof(FrameworkElement.ActualWidth)) { Source = RoomTargetCombo });
        RoomTargetCombo.ItemTemplate = new DataTemplate(typeof(RoomChoice)) { VisualTree = roomLabel };
        AutomationProperties.SetName(RoomTargetCombo, "目标助手房间");
        var choices = (roomSwitchChoices ?? []).Where(c => c.IsValid)
            .Select(c => new RoomChoice(c, true)).ToList();
        RoomChoice? selectedRoom = null;
        if (settings.RoomSwitch is { } savedRoom)
        {
            selectedRoom = choices.FirstOrDefault(c => SameRoomSwitchIdentity(c.Completion, savedRoom));
            if (selectedRoom == null)
            {
                // 保留已保存的失效关系供查看/修复，不能因房间改址或移除而自动换用同 ID 新去向。
                selectedRoom = new RoomChoice(savedRoom, !_canEditRoomSwitch && savedRoom.IsValid);
                choices.Insert(0, selectedRoom);
            }
        }
        RoomTargetCombo.ItemsSource = choices;
        RoomTargetCombo.SelectedItem = selectedRoom;
        RoomTargetCombo.IsEnabled = _canEditRoomSwitch;
        ToolTipService.SetShowOnDisabled(RoomTargetCombo, true);
        _roomSwitchPanel.Children.Add(RoomTargetCombo);
        _roomSelectionStatus = Text("", dim, 11);
        _roomSwitchPanel.Children.Add(_roomSelectionStatus);
        _roomSwitchPanel.Children.Add(Text("切换成功后执行动作", gold, 12));
        AfterSwitchCombo = Combo();
        AutomationProperties.SetName(AfterSwitchCombo, "切换成功后执行动作");
        AfterSwitchCombo.ItemsSource = new[] { "待命", "执行指定任务", "直接上线" };
        AfterSwitchCombo.SelectedIndex = settings.RoomSwitch switch
        {
            { DirectOnline: true, RunAfterSwitch: true } => -1,
            { DirectOnline: true } => 2,
            { RunAfterSwitch: true } => 1,
            _ => 0
        };
        AfterSwitchCombo.IsEnabled = _canEditRoomSwitch;
        _roomSwitchPanel.Children.Add(AfterSwitchCombo);
        _layer2Panel.Children.Add(_roomSwitchPanel);
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        TypeCombo = Combo();
        TypeCombo.Width = 96;
        TypeCombo.Margin = new Thickness(0, 0, 8, 0);
        TypeCombo.ItemsSource = new[] { "配置组", "一条龙", "计划表" };
        row.Children.Add(TypeCombo);
        NameCombo = Combo();
        Grid.SetColumn(NameCombo, 1);
        row.Children.Add(NameCombo);
        _specifiedPanel.Children.Add(row);
        _specifiedPanel.Children.Add(Text("选择执行目标后，可从头执行或从其中一个已启用的任务开始。", dim));
        StartModeCombo = Combo();
        StartModeCombo.Margin = new Thickness(0, 8, 0, 0);
        StartModeCombo.ItemsSource = new[] { "从头开始执行", "从某个任务开始执行" };
        _specifiedPanel.Children.Add(StartModeCombo);
        NodeCombo = Combo();
        NodeCombo.DisplayMemberPath = nameof(NodeChoice.Label);
        NodeCombo.Margin = new Thickness(0, 6, 0, 0);
        AutomationProperties.SetName(PolicyCombo, waitingTaskOnly ? "等待期间任务" : "完成后动作");
        AutomationProperties.SetName(ActionCombo, "执行动作");
        AutomationProperties.SetName(TypeCombo, "任务类型");
        AutomationProperties.SetName(NameCombo, "执行目标");
        AutomationProperties.SetName(StartModeCombo, "开始方式");
        AutomationProperties.SetName(NodeCombo, "起始任务");
        NodeCombo.SetBinding(FrameworkElement.ToolTipProperty, new Binding("SelectedItem.Label") { Source = NodeCombo });
        _specifiedPanel.Children.Add(NodeCombo);
        RefreshButton = new Button
        {
            Content = "刷新任务目录", Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Left, Height = 32, FontSize = 12, FontWeight = FontWeights.Medium,
            Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x27, 0x4E)), Foreground = gold,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, 0xD4, 0xAF, 0x37)), BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand, FocusVisualStyle = null,
            ToolTip = "重新读取所选目标的任务目录；配置组或一条龙的 BGI 未运行时会自动启动。",
            Template = (ControlTemplate)XamlReader.Parse("""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                 xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
                    <Border x:Name="Chrome" Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}"
                            CornerRadius="7" Padding="{TemplateBinding Padding}" SnapsToDevicePixels="True">
                        <ContentPresenter ContentSource="Content" RecognizesAccessKey="True"
                                          HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Chrome" Property="Background" Value="#35305F"/>
                        </Trigger>
                        <Trigger Property="IsKeyboardFocused" Value="True">
                            <Setter TargetName="Chrome" Property="BorderBrush" Value="#F2E3B6"/>
                            <Setter TargetName="Chrome" Property="Background" Value="#35305F"/>
                        </Trigger>
                        <Trigger Property="IsPressed" Value="True">
                            <Setter TargetName="Chrome" Property="Background" Value="#40365F"/>
                        </Trigger>
                        <Trigger Property="IsEnabled" Value="False">
                            <Setter TargetName="Chrome" Property="Opacity" Value="0.45"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
                """)
        };
        _specifiedPanel.Children.Add(RefreshButton);
        _catalogStatus = Text("", dim);
        _specifiedPanel.Children.Add(_catalogStatus);
        _specifiedPanel.Children.Add(Text("任务优先级（32 位整数，越大越优先）", gold, 11));
        PriorityBox = new TextBox
        {
            Text = settings.SpecifiedTaskPriority.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Padding = new Thickness(6, 3, 6, 3),
            Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x1D, 0x3A)), Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x56, 0x50, 0x78))
        };
        PriorityBox.SetResourceReference(FrameworkElement.StyleProperty, "BasicInput");
        AutomationProperties.SetName(PriorityBox, "任务优先级");
        _specifiedPanel.Children.Add(PriorityBox);
        _layer2Panel.Children.Add(_specifiedPanel);
        inner.Children.Add(_layer2Panel);
        PolicyCombo.SelectedIndex = waitingTaskOnly ? settings.Policy == TaskConflictPolicy.RunSpecified ? 1 : 0
            : settings.RoomSwitch != null || settings.Policy != TaskConflictPolicy.Resume ? 1 : 0;
        ActionCombo.SelectedIndex = waitingTaskOnly ? 1 : settings.RoomSwitch != null ? 2 : settings.Policy == TaskConflictPolicy.RunSpecified ? 1 : 0;
        TypeCombo.SelectedIndex = settings.SpecifiedTaskType switch { "onedragon" => 1, "workflow" => 2, _ => 0 };
        SetNames(settings.SpecifiedTaskName);
        StartModeCombo.SelectedIndex = settings.SpecifiedStartMode switch { "beginning" => 0, "node" => 1, _ => -1 };
        UpdateVisibility();
        _targetIdentity = TargetIdentity;
        _updating = false;
        PolicyCombo.SelectionChanged += (_, _) => OnCompletionActionChanged();
        ActionCombo.SelectionChanged += (_, _) => OnCompletionActionChanged();
        RoomTargetCombo.SelectionChanged += (_, _) => OnCompletionActionChanged();
        AfterSwitchCombo.SelectionChanged += (_, _) => OnCompletionActionChanged();
        TypeCombo.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            _updating = true;
            _workflowId = _workflowName = "";
            SetNames("");
            NameCombo.SelectedIndex = NameCombo.Items.Count > 0 ? 0 : -1;
            _updating = false;
            TargetChanged();
        };
        NameCombo.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            // SelectionChanged 与 editable Text 的更新顺序受模板影响；先同步本次选中的名称。
            if (NameCombo.IsEditable && NameCombo.SelectedItem is string selected)
            {
                _updating = true;
                NameCombo.Text = selected;
                _updating = false;
            }
            TargetChanged();
        };
        NameCombo.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) =>
        {
            if (!_updating && NameCombo.IsEditable) TargetChanged();
        }));
        StartModeCombo.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            _nodeId = _nodeName = "";
            _updating = true;
            NodeCombo.SelectedIndex = -1;
            _updating = false;
            _revision = _catalog?.Target?.Revision ?? "";
            _confirmRevisionOnLoad = _loading;
            UpdateVisibility();
            ShowCatalogStatus();
        };
        StartModeCombo.DropDownClosed += (_, _) => ConfirmCurrentStart();
        NodeCombo.DropDownClosed += (_, _) => ConfirmCurrentStart();
        NodeCombo.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            var node = (NodeCombo.SelectedItem as NodeChoice)?.Node;
            _nodeId = node?.TaskId ?? "";
            _nodeName = node?.Name ?? "";
            _revision = _catalog?.Target?.Revision ?? "";
            ShowCatalogStatus();
        };
        RefreshButton.Click += (_, _) =>
        {
            if (_loading || !CanEditSpecifiedTask) return;
            // 保留已有确认和节点；同版本刷新无需重选，版本改变仍需用户确认。
            CatalogLoadTask = RefreshCatalogAsync(
                confirmNewTarget: StartModeCombo.SelectedIndex == 0 && string.IsNullOrEmpty(_revision),
                explicitRefresh: true);
        };
        Root.Unloaded += (_, _) =>
        {
            ++_request;
            CancelCurrentRefresh();
            _loading = false;
            RefreshButton.IsEnabled = _supported;
        };
        if (!supported)
            Root.Children.Add(Text("对方尚未支持执行起点设置，请更新执行端并重新打开绑定。", gold, 11));
        else CatalogLoadTask = RefreshCatalogAsync();

        ComboBox Combo() => createCombo?.Invoke() ?? new ComboBox
        {
            Background = new SolidColorBrush(Color.FromRgb(0x26, 0x23, 0x4E)), Foreground = Brushes.White,
            FontSize = 12, Padding = new Thickness(6, 3, 6, 3), VerticalAlignment = VerticalAlignment.Center
        };
    }

    private string Type => TypeCombo.SelectedIndex switch { 1 => "onedragon", 2 => "workflow", _ => "group" };
    private string Name => Type == "workflow" ? (NameCombo.SelectedItem as WorkflowChoice)?.Label ?? _workflowName : NameCombo.Text.Trim();
    private string WorkflowId => Type == "workflow" ? (NameCombo.SelectedItem as WorkflowChoice)?.Id ?? _workflowId : "";
    private (string Type, string Key) TargetIdentity => (Type, Type == "workflow" ? WorkflowId : Name);
    private TaskConflictPolicy Policy => _waitingTaskOnly ? PolicyCombo.SelectedIndex == 1 ? TaskConflictPolicy.RunSpecified : TaskConflictPolicy.Stop
        : PolicyCombo.SelectedIndex != 1 ? TaskConflictPolicy.Resume
        : ActionCombo.SelectedIndex == 1 ? TaskConflictPolicy.RunSpecified : TaskConflictPolicy.Stop;
    private bool IsRoomSwitch => !_waitingTaskOnly && PolicyCombo.SelectedIndex == 1 && ActionCombo.SelectedIndex == 2;
    private bool HasSpecifiedTask => Policy == TaskConflictPolicy.RunSpecified || IsRoomSwitch && AfterSwitchCombo.SelectedIndex == 1;
    private bool CanEditSpecifiedTask => _supported && HasSpecifiedTask && (!IsRoomSwitch || _canEditRoomSwitch);

    private static bool SameRoomSwitchIdentity(RoomSwitchCompletion first, RoomSwitchCompletion second) =>
        first.SourceProfileId == second.SourceProfileId && first.SourceRoomCode == second.SourceRoomCode
        && RoomServerAddress.Same(first.SourceServerUrl, second.SourceServerUrl)
        && first.TargetProfileId == second.TargetProfileId && first.TargetRoomCode == second.TargetRoomCode
        && RoomServerAddress.Same(first.TargetServerUrl, second.TargetServerUrl);

    private void OnCompletionActionChanged()
    {
        if (_updating) return;
        UpdateVisibility();
        ShowCatalogStatus();
    }

    private void SetNames(string selected)
    {
        NameCombo.ItemsSource = null;
        NameCombo.DisplayMemberPath = "";
        NameCombo.IsEditable = Type != "workflow";
        if (Type == "workflow")
        {
            NameCombo.DisplayMemberPath = nameof(WorkflowChoice.Label);
            var workflows = (_catalog?.Workflows ?? []).Select(w => new WorkflowChoice(w.WorkflowId, w.Name)).ToList();
            if (_workflowId.Length != 0 && workflows.All(w => w.Id != _workflowId))
                workflows.Add(new(_workflowId, selected));
            NameCombo.ItemsSource = workflows;
            NameCombo.SelectedItem = workflows.FirstOrDefault(w => w.Id == _workflowId);
        }
        else
        {
            NameCombo.ItemsSource = Type == "onedragon" ? _oneClicks : _groups;
            NameCombo.Text = selected;
        }
    }

    private void TargetChanged()
    {
        if (Type == "workflow" && NameCombo.SelectedItem is WorkflowChoice workflow)
            (_workflowId, _workflowName) = (workflow.Id, workflow.Label);
        var identity = TargetIdentity;
        // 模板回填文本、同目标 SelectedItem/Text 同步和计划表标签刷新都不是换目标。
        if (identity == _targetIdentity) return;
        _targetIdentity = identity;
        _nodeId = _nodeName = _revision = "";
        _confirmRevisionOnLoad = false;
        _catalog = _catalog is null ? null : _catalog with { Target = null };
        _updating = true;
        NodeCombo.ItemsSource = null;
        StartModeCombo.SelectedIndex = 0;
        _updating = false;
        UpdateVisibility();
        CatalogLoadTask = RefreshCatalogAsync(confirmNewTarget: true, debounce: true);
    }

    private void CancelCurrentRefresh()
    {
        var cancellation = Interlocked.Exchange(ref _refreshCancellation, null);
        if (cancellation == null) return;
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal async Task RefreshCatalogAsync(bool confirmNewTarget = false, bool debounce = false,
        bool explicitRefresh = false)
    {
        var request = ++_request;
        CancelCurrentRefresh();
        var (type, name, id) = (Type, Name, WorkflowId);
        var identity = TargetIdentity;
        using var cancellation = explicitRefresh && _refreshCatalog != null ? new CancellationTokenSource() : null;
        _refreshCancellation = cancellation;
        var token = cancellation?.Token ?? CancellationToken.None;
        _loading = true;
        RefreshButton.IsEnabled = false;
        _catalogStatus.Text = explicitRefresh && type is ("group" or "onedragon")
            ? "正在刷新目录，必要时启动执行端 BGI 并等待连接…" : "正在读取执行端任务目录…";
        CompletionTargetCatalog? catalog;
        try
        {
            if (debounce) await Task.Delay(250, token);
            if (request != _request) return;
            catalog = explicitRefresh && _refreshCatalog != null
                ? await _refreshCatalog(type, name, id, token)
                : await _loadCatalog(type, name, id);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (request == _request)
            {
                _loading = false;
                RefreshButton.IsEnabled = _supported;
                _catalogStatus.Text = "目录刷新已取消。";
            }
            return;
        }
        catch (Exception ex) { catalog = new([], null, "读取目录失败：" + ex.Message); }
        finally
        {
            if (ReferenceEquals(_refreshCancellation, cancellation)) _refreshCancellation = null;
        }
        if (request != _request || identity != TargetIdentity) return;
        _loading = false;
        RefreshButton.IsEnabled = _supported;
        _catalog = catalog ?? new([], null, "未取得执行端任务目录，请重新读取。");
        if (_catalog.Target is { } target
            && (target.Type, target.Type == "workflow" ? target.WorkflowId : target.Name.Trim()) != identity)
            _catalog = _catalog with { Target = null, Error = "目录目标不匹配，请重新读取。" };
        _updating = true;
        if (_catalog.ConfigGroups != null)
            _groups = _catalog.ConfigGroups.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToArray();
        if (_catalog.OneClickConfigs != null)
            _oneClicks = _catalog.OneClickConfigs.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToArray();
        if (type == "workflow" || type == "group" && _catalog.ConfigGroups != null
            || type == "onedragon" && _catalog.OneClickConfigs != null)
            SetNames(name); // 刷新候选但不自动选择第一个目标；原目标与节点保持不变。
        var choices = (_catalog.Target?.Nodes ?? []).Select((n, i) => new NodeChoice(n, i)).Where(n => n.Node.Enabled).ToArray();
        NodeCombo.ItemsSource = choices;
        NodeCombo.SelectedItem = choices.FirstOrDefault(n => n.Node.TaskId == _nodeId);
        if ((confirmNewTarget || _confirmRevisionOnLoad) && StartModeCombo.SelectedIndex == 0)
            _revision = _catalog.Target?.Revision ?? "";
        _confirmRevisionOnLoad = false;
        _updating = false;
        ShowCatalogStatus();
    }

    /// <summary>未编辑或不可编辑时无完成动作写入；普通绑定不依赖起点目录可用性。</summary>
    internal bool TryGetChanges(out TaskConflictPolicySettings? settings, out string? error)
    {
        settings = null;
        error = null;
        if (!_supported) return true;
        if (IsRoomSwitch && !_canEditRoomSwitch)
        {
            if (_initialSettings.RoomSwitch != null) return true; // 可以只改名单而不覆盖原去向。
            error = RoomCatalogUnavailable;
            return false;
        }
        var candidate = ReadSettings(out var priorityValid);
        var before = CompletionPolicyFields.Parameters(_initialSettings);
        if (candidate.HasSpecifiedTask)
            before["specifiedName"] = _initialSettings.SpecifiedTaskName.Trim();
        if (candidate.RoomSwitch is { } selected && _initialSettings.RoomSwitch is { } saved
            && SameRoomSwitchIdentity(selected, saved))
        {
            // 房间改名、地址等价规范化不等于编辑去向。
            before["roomSwitchTargetName"] = selected.TargetName;
            before["roomSwitchSourceServerUrl"] = selected.SourceServerUrl;
            before["roomSwitchTargetServerUrl"] = selected.TargetServerUrl;
        }
        var changed = (CanEditSpecifiedTask && !priorityValid)
            || CompletionPolicyFields.Parameters(candidate).Any(pair =>
                // 同一个稳定计划身份的显示名变化不表示用户编辑了完成动作。
                !(pair.Key == "specifiedName" && candidate.SpecifiedTaskType == "workflow"
                    && _initialSettings.SpecifiedTaskType == "workflow")
                && !Equals(before[pair.Key], pair.Value));
        if (!changed) return true;
        if (!TryGetSettings(out var edited, out error)) return false;
        settings = edited;
        return true;
    }

    internal bool TryGetSettings(out TaskConflictPolicySettings settings, out string? error)
    {
        settings = ReadSettings(out var priorityValid);
        if (!_supported)
            error = "执行端尚未支持执行起点设置，请升级后重新读取。";
        else if (IsRoomSwitch && !_canEditRoomSwitch)
            error = RoomCatalogUnavailable;
        else if (IsRoomSwitch && (RoomTargetCombo.SelectedItem is not RoomChoice { Available: true }
            || settings.RoomSwitch?.IsValid != true))
            error = "请选择有效的其他助手房间；原去向失效时请重新确认。";
        else if (IsRoomSwitch && AfterSwitchCombo.SelectedIndex is not (0 or 1 or 2))
            error = "请选择切换成功后的动作。";
        else if (!HasSpecifiedTask)
            error = null;
        else if (!priorityValid)
            error = "指定任务优先级必须是 32 位整数。";
        else if (StartModeCombo.SelectedIndex < 0)
            error = "旧配置沿用原入口；保存指定任务前请选择从头或从某个任务开始。";
        else if (_loading)
            error = "任务目录正在读取，请稍后保存。";
        else
            error = CompletionTargetCatalogService.Validate(IsRoomSwitch ? settings.PostSwitchTask() : settings,
                _catalog ?? new([], null, "请先读取任务目录。"));
        return error is null;
    }

    private TaskConflictPolicySettings ReadSettings(out bool priorityValid)
    {
        priorityValid = int.TryParse(PriorityBox.Text.Trim(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var priority);
        if (IsRoomSwitch && !_canEditRoomSwitch)
            return CopySettings(_initialSettings);
        var room = IsRoomSwitch
            ? ((RoomTargetCombo.SelectedItem as RoomChoice)?.Completion ?? new RoomSwitchCompletion())
                with { RunAfterSwitch = AfterSwitchCombo.SelectedIndex == 1, DirectOnline = AfterSwitchCombo.SelectedIndex == 2 }
            : null;
        if (!HasSpecifiedTask)
        {
            // 原有恢复/停止的隐藏起点字段继续沿用保存值；切房待命不携带指定任务。
            // 已保存的待命关系即使有旧隐藏字段，未改动时也不发写入。
            var preserve = room == null && _initialSettings.RoomSwitch == null
                || room != null && _initialSettings.RoomSwitch is { RunAfterSwitch: false } saved
                    && room.DirectOnline == saved.DirectOnline && SameRoomSwitchIdentity(room, saved);
            var settings = preserve ? CopySettings(_initialSettings) : new TaskConflictPolicySettings();
            settings.Policy = Policy;
            settings.RoomSwitch = room;
            return settings;
        }
        return new()
        {
            Policy = Policy, RoomSwitch = room, SpecifiedTaskType = Type, SpecifiedTaskName = Name,
            SpecifiedTaskPriority = priority,
            SpecifiedStartMode = StartModeCombo.SelectedIndex switch { 0 => "beginning", 1 => "node", _ => "default" },
            SpecifiedStartTaskId = _nodeId, SpecifiedStartTaskName = _nodeName,
            SpecifiedConfigRevision = _revision, SpecifiedWorkflowId = WorkflowId
        };
    }

    private static TaskConflictPolicySettings CopySettings(TaskConflictPolicySettings settings) => new()
    {
        Policy = settings.Policy, RoomSwitch = settings.RoomSwitch, SpecifiedTaskType = settings.SpecifiedTaskType,
        SpecifiedTaskName = settings.SpecifiedTaskName, SpecifiedTaskPriority = settings.SpecifiedTaskPriority,
        SpecifiedStartMode = settings.SpecifiedStartMode, SpecifiedStartTaskId = settings.SpecifiedStartTaskId,
        SpecifiedStartTaskName = settings.SpecifiedStartTaskName, SpecifiedConfigRevision = settings.SpecifiedConfigRevision,
        SpecifiedWorkflowId = settings.SpecifiedWorkflowId
    };

    private void ConfirmCurrentStart()
    {
        if (_updating || _loading || _catalog?.Target == null) return;
        if (StartModeCombo.SelectedIndex == 0)
        {
            _nodeId = _nodeName = "";
            _revision = _catalog.Target.Revision;
        }
        else if (StartModeCombo.SelectedIndex == 1 && NodeCombo.SelectedItem is NodeChoice selected)
        {
            _nodeId = selected.Node.TaskId;
            _nodeName = selected.Node.Name;
            _revision = _catalog.Target.Revision;
        }
        ShowCatalogStatus();
    }

    private void ShowCatalogStatus()
    {
        NameCombo.ToolTip = Name;
        if (IsRoomSwitch && !_canEditRoomSwitch)
        {
            _catalogStatus.Text = $"已保存指定任务：{_initialSettings.SpecifiedTaskName}；后续动作仅在执行端本机编辑。";
            return;
        }
        TryGetSettings(out _, out var error);
        _catalogStatus.Text = error ?? (_catalog?.Target is { } target
            ? $"已读取 {target.Nodes.Count(n => n.Enabled)} 个已启用任务。" : _catalog?.Error ?? "");
    }

    private void UpdateVisibility()
    {
        if (!CanEditSpecifiedTask && _refreshCancellation != null)
        {
            ++_request;
            CancelCurrentRefresh();
            _loading = false;
            RefreshButton.IsEnabled = _supported;
        }
        _layer2Panel.Visibility = PolicyCombo.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        _roomSwitchPanel.Visibility = IsRoomSwitch ? Visibility.Visible : Visibility.Collapsed;
        // 远程只展示已保存的切房后继摘要；用户选择其他普通动作时仍可编辑原有指定任务控件。
        _specifiedPanel.Visibility = HasSpecifiedTask && (!IsRoomSwitch || _canEditRoomSwitch)
            ? Visibility.Visible : Visibility.Collapsed;
        _specifiedPanel.IsEnabled = !IsRoomSwitch || _canEditRoomSwitch;
        NodeCombo.Visibility = StartModeCombo.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        UpdateRoomSelectionStatus();
    }

    private void UpdateRoomSelectionStatus()
    {
        var selected = RoomTargetCombo.SelectedItem as RoomChoice;
        var detail = selected?.Label ?? "";
        var hint = !_canEditRoomSwitch ? RoomCatalogUnavailable
            : selected is { Available: false } ? "原去向已失效，请重新选择有效房间。"
            : selected == null ? (RoomTargetCombo.Items.Count == 0 ? "暂无其他有效房间，请先在房间管理中添加目标。" : "请选择目标房间。")
            : AfterSwitchCombo.SelectedIndex == 2 ? "确认进入目标助手房间后，将直接上线该房间。"
            : "确认进入目标助手房间后，再执行所选动作。";
        if (!_canEditRoomSwitch && _initialSettings.RoomSwitch is { } remote)
        {
            var after = remote.DirectOnline ? "直接上线" : !remote.RunAfterSwitch ? "待命"
                : "执行 " + (_initialSettings.SpecifiedTaskType switch { "group" => "配置组", "onedragon" => "一条龙", "workflow" => "计划表", _ => "指定任务" })
                    + "「" + _initialSettings.SpecifiedTaskName + "」；"
                    + (_initialSettings.SpecifiedStartMode switch
                    {
                        "beginning" => "从头开始", "node" => "起点：" + _initialSettings.SpecifiedStartTaskName, _ => "起点待确认"
                    }) + $"；优先级 {_initialSettings.SpecifiedTaskPriority}";
            if (remote.RunAfterSwitch && (_initialSettings.SpecifiedStartMode is not ("beginning" or "node")
                || CompletionTargetCatalogService.ValidateShape(_initialSettings.PostSwitchTask()) != null))
                after += "（后继任务待重新确认）";
            detail += "\n已保存切换后动作：" + after;
        }
        // 收起的下拉框长度受限时，仍能读取完整名称、房间号和服务器地址。
        _roomSelectionStatus.Text = string.IsNullOrEmpty(detail) ? hint : detail + "\n" + hint;
        RoomTargetCombo.ToolTip = _roomSelectionStatus.Text;
    }

    private static TextBlock Text(string text, Brush brush, double size = 12) => new()
    {
        Text = text, FontSize = size, Foreground = brush, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 3, 0, 6)
    };
}
