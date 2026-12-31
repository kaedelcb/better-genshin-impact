using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class BasicTaskCenterView
{
    private sealed record ResourceTaskRow(string TaskId, string Name, bool Enabled, bool IsStart);

    private readonly ObservableCollection<ResourceTaskRow> _resourceTaskRows = [];

    private TaskCenterPanelViewModel? _resourceTaskHost;
    private WorkflowEditVm? _resourceTaskEditing;
    private NodeEditVm? _resourceTaskNode;
    private WorkflowResourceEditor.ResourceTaskLayout? _resourceTaskLayout;
    private bool _resourceTaskNeedsPlanSync;
    private string? _resourceTaskWorkflowId;
    private string? _resourceTaskNodeId;
    private string? _resourceTaskConfig;
    private string? _resourceTaskKind;
    private ResourceTaskRow? _resourceTaskContextRow;
    private ResourceTaskRow? _resourceTaskDragRow;
    private Point _resourceTaskDragStart;
    private bool _resourceTasksBusy;
    private bool _resourceObservationInFlight;

    private void ObserveResourceTasks()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(ObserveResourceTasks));
            return;
        }
        _ = ObserveResourceTasksAsync();
    }

    private async Task ObserveResourceTasksAsync()
    {
        if (_resourceObservationInFlight || _resourceTasksBusy || !ResourceTasksPopup.IsOpen
            || _resourceTaskLayout is not { } previous || _resourceTaskDragRow is not null
            || Mouse.LeftButton == MouseButtonState.Pressed || ResourceTaskList.ContextMenu?.IsOpen == true
            || !TryRebindResourceTaskNode(out var host, out var node)) return;
        _resourceObservationInFlight = true;
        try
        {
            // 背景读取不禁用原控件；用户保存、重读或切换以后，旧回包不得再替换列表。
            var latest = await host.ReadResourceTaskLayoutAsync(node);
            await Dispatcher.InvokeAsync(() =>
            {
                if (_resourceTasksBusy || !ResourceTasksPopup.IsOpen || !ReferenceEquals(_resourceTaskLayout, previous)
                    || !TryRebindResourceTaskNode(out var currentHost, out var currentNode)
                    || !ReferenceEquals(host, currentHost) || currentNode.NodeId != node.NodeId
                    || currentNode.Model.Ref?.Config != node.Model.Ref?.Config
                    || Mouse.LeftButton == MouseButtonState.Pressed || ResourceTaskList.ContextMenu?.IsOpen == true
                    || latest.Revision == previous.Revision) return;
                _resourceTaskLayout = latest;
                ReconcileResourceTaskRows(latest);
                var stale = _resourceTaskNeedsPlanSync || currentNode.Model.Ref?.Revision != latest.Revision;
                ResourceTaskSyncButton.IsEnabled = stale;
                ResourceTasksFeedback.Foreground = Brushes.LightGray;
                ResourceTasksFeedback.Text = stale ? "BGI 配置已自动更新；可同步当前计划引用。" : "已自动更新另一端保存的内部任务。";
            });
        }
        catch (Exception ex)
        {
            if (!Dispatcher.HasShutdownStarted) await Dispatcher.InvokeAsync(() =>
            {
                if (ResourceTasksPopup.IsOpen && ReferenceEquals(_resourceTaskLayout, previous) && !_resourceTasksBusy)
                {
                    ResourceTasksFeedback.Foreground = Brushes.Orange;
                    ResourceTasksFeedback.Text = "内部任务暂未同步，保留上次显示：" + ex.Message;
                }
            });
        }
        finally { _resourceObservationInFlight = false; }
    }

    private void ModifySelectedResourceClick(object sender, RoutedEventArgs e)
    {
        if (Host is not { } host || (sender as FrameworkElement)?.Tag is not NodeEditVm node) return;
        if (node.IsComposition) { if (node.Model.Flow is not null) OpenFlowEditor(node); else EditLanes(node); return; }
        if (node.Model.Kind == Mistletoe.Shared.IndependentTaskCatalog.NodeKind || host.IsRemoteCenter) OpenResourceTasksClick(sender, e);
        else host.OpenResourceEditorCommand.Execute(node);
    }

    private async void OpenResourceTasksClick(object sender, RoutedEventArgs e)
    {
        if (_resourceTasksBusy) return;
        if (Host is not { Editing: { } editing } host
            || (sender as FrameworkElement)?.Tag is not NodeEditVm node
            || !editing.Nodes.Contains(node)) return;
        AddTaskPopup.IsOpen = false;
        NodeSettingsPopup.IsOpen = false;
        PlanSettingsPopup.IsOpen = false;
        editing.SelectedNode = node;
        if (node.Model.Kind == Mistletoe.Shared.IndependentTaskCatalog.NodeKind)
        {
            host.ShowInlineActionFeedback("请在执行端 BGI 的「独立任务」页设置此任务。", isError: false);
            return;
        }
        _resourceTaskHost = host;
        _resourceTaskEditing = editing;
        _resourceTaskNode = node;
        _resourceTaskWorkflowId = editing.Draft.WorkflowId;
        _resourceTaskNodeId = node.NodeId;
        _resourceTaskConfig = node.Model.Ref?.Config;
        _resourceTaskKind = node.Model.Kind;
        _resourceTaskLayout = null;
        _resourceTaskNeedsPlanSync = false;
        _resourceTaskRows.Clear();
        ResourceTasksTitle.Text = node.Model.Kind == "resource.singleTask"
            ? $"{node.DisplayName} · 所属配置任务" : $"{node.DisplayName} · 内部任务";
        ResourceTasksPopup.IsOpen = true;
        await ReloadResourceTasksAsync();
    }

    private void CloseResourceTasksClick(object sender, RoutedEventArgs e)
    {
        if (_resourceTasksBusy) return;
        ResourceTasksPopup.IsOpen = false;
        _resourceTaskHost = null;
        _resourceTaskEditing = null;
        _resourceTaskNode = null;
        _resourceTaskLayout = null;
        _resourceTaskNeedsPlanSync = false;
        _resourceTaskWorkflowId = null;
        _resourceTaskNodeId = null;
        _resourceTaskConfig = null;
        _resourceTaskKind = null;
        _resourceTaskRows.Clear();
        ResourceTaskSyncButton.IsEnabled = false;
    }

    private bool TryRebindResourceTaskNode(out TaskCenterPanelViewModel host, out NodeEditVm node)
    {
        host = _resourceTaskHost!;
        node = null!;
        if (host is null || !ReferenceEquals(Host, host)
            || host.Editing is not { } editing || editing.Draft.WorkflowId != _resourceTaskWorkflowId)
            return false;
        var current = editing.Nodes.FirstOrDefault(item => item.NodeId == _resourceTaskNodeId);
        if (current is null || current.Model.Kind != _resourceTaskKind
            || current.Model.Ref?.Config != _resourceTaskConfig) return false;
        _resourceTaskEditing = editing;
        _resourceTaskNode = current;
        node = current;
        return true;
    }

    private async void RefreshResourceTasksClick(object sender, RoutedEventArgs e)
        => await ReloadResourceTasksAsync(connectIfUnavailable: true);

    private async void SyncResourceTaskReferenceClick(object sender, RoutedEventArgs e)
    {
        if (_resourceTasksBusy || !TryRebindResourceTaskNode(out var host, out var node)) return;
        _resourceTasksBusy = true;
        ResourceTaskList.IsHitTestVisible = false;
        ResourceTaskSyncButton.IsEnabled = false;
        ResourceTasksFeedback.Foreground = Brushes.LightGray;
        ResourceTasksFeedback.Text = "正在核对 BGI 并保存计划引用…";
        var synced = false;
        try
        {
            var latest = await host.ReadResourceTaskLayoutAsync(node);
            if (!TryRebindResourceTaskNode(out _, out node))
                throw new InvalidOperationException("计划已切换，请重新打开设置");
            var savedNode = await host.SaveResourceRevisionAfterLayoutAsync(node, latest.Revision);
            if (savedNode is null) throw new InvalidOperationException("计划引用未保存，请查看计划状态");
            _resourceTaskNode = savedNode;
            _resourceTaskEditing = host.Editing;
            _resourceTaskLayout = latest;
            _resourceTaskNeedsPlanSync = false;
            ResourceTasksFeedback.Foreground = Brushes.LightGreen;
            ResourceTasksFeedback.Text = "已同步当前计划引用。";
            synced = true;
        }
        catch (Exception ex)
        {
            ResourceTasksFeedback.Foreground = Brushes.Orange;
            ResourceTasksFeedback.Text = "同步失败：" + ex.Message;
        }
        finally { _resourceTasksBusy = false; }
        if (synced) await ReloadResourceTasksAsync();
        else
        {
            ResourceTaskList.IsHitTestVisible = _resourceTaskLayout is not null;
            ResourceTaskSyncButton.IsEnabled = _resourceTaskLayout is not null;
        }
    }

    private async Task ReloadResourceTasksAsync(bool connectIfUnavailable = false)
    {
        if (_resourceTasksBusy || !TryRebindResourceTaskNode(out var host, out var node)) return;
        _resourceTasksBusy = true;
        ResourceTasksRefreshButton.IsEnabled = false;
        ResourceTaskList.IsHitTestVisible = false;
        ResourceTaskSyncButton.IsEnabled = false;
        ResourceTasksFeedback.Foreground = Brushes.LightGray;
        ResourceTasksFeedback.Text = "正在读取 BGI 配置…";
        try
        {
            WorkflowResourceEditor.ResourceTaskLayout layout;
            try { layout = await host.ReadResourceTaskLayoutAsync(node); }
            catch (Exception ex) when (connectIfUnavailable && ex is not OperationCanceledException)
            {
                // 已连接时直接读回（包括保存回执未知时的核对）；只有显式重读失败才启动/重连。
                if (!ResourceTasksPopup.IsOpen || !TryRebindResourceTaskNode(out var currentHost, out node)
                    || !ReferenceEquals(host, currentHost)) return;
                ResourceTasksFeedback.Text = host.IsRemoteCenter
                    ? "正在启动或连接执行端 BGI，连接后将读取内部任务…"
                    : "正在启动或连接 BGI，连接后将读取内部任务…";
                await host.ConnectBgiForResourceTasksAsync();
                if (!ResourceTasksPopup.IsOpen || !TryRebindResourceTaskNode(out currentHost, out node)
                    || !ReferenceEquals(host, currentHost)) return;
                layout = await host.ReadResourceTaskLayoutAsync(node);
            }
            if (!ResourceTasksPopup.IsOpen || !TryRebindResourceTaskNode(out _, out _)) return;
            _resourceTaskLayout = layout;
            ReconcileResourceTaskRows(layout);
            var referenceStale = _resourceTaskNeedsPlanSync || _resourceTaskNode?.Model.Ref?.Revision != layout.Revision;
            ResourceTasksFeedback.Text = referenceStale
                ? "BGI 配置已变化；可同步当前计划引用。"
                : layout.Tasks.Count == 0 ? "此配置没有内部任务。" : $"已读取 {layout.Tasks.Count} 个内部任务";
            ResourceTaskSyncButton.IsEnabled = referenceStale;
            ResourceTaskList.IsHitTestVisible = true;
        }
        catch (Exception ex)
        {
            _resourceTaskLayout = null;
            ResourceTaskSyncButton.IsEnabled = false;
            ResourceTasksFeedback.Foreground = Brushes.Orange;
            ResourceTasksFeedback.Text = _resourceTaskRows.Count == 0
                ? ex.Message : ex.Message + "；列表保留上次显示，请重新读取。";
        }
        finally
        {
            _resourceTasksBusy = false;
            ResourceTasksRefreshButton.IsEnabled = true;
        }
    }

    private void ReconcileResourceTaskRows(WorkflowResourceEditor.ResourceTaskLayout layout)
    {
        var latest = layout.Tasks.Select(task =>
            new ResourceTaskRow(task.TaskId, task.Name, task.Enabled, task.TaskId == layout.StartTaskId)).ToArray();
        for (var index = 0; index < latest.Length; index++)
        {
            var row = latest[index];
            var existing = -1;
            for (var candidate = index; candidate < _resourceTaskRows.Count; candidate++)
                if (_resourceTaskRows[candidate].TaskId == row.TaskId) { existing = candidate; break; }
            if (existing > index) _resourceTaskRows.Move(existing, index);
            else if (existing < 0) _resourceTaskRows.Insert(index, row);
            if (_resourceTaskRows[index] != row) _resourceTaskRows[index] = row;
        }
        while (_resourceTaskRows.Count > latest.Length) _resourceTaskRows.RemoveAt(_resourceTaskRows.Count - 1);
    }

    private async Task ApplyResourceTasksAsync(IReadOnlyList<WorkflowResourceEditor.ResourceTask> tasks,
        string? startTaskId, string action)
    {
        var current = _resourceTaskLayout;
        if (_resourceTasksBusy || current is null) return;
        if (!TryRebindResourceTaskNode(out var host, out var node))
        {
            ResourceTasksFeedback.Foreground = Brushes.Orange;
            ResourceTasksFeedback.Text = "计划已切换，请关闭后重新打开设置。";
            ResourceTaskList.IsHitTestVisible = false;
            return;
        }
        _resourceTasksBusy = true;
        ResourceTaskList.IsHitTestVisible = false;
        ResourceTaskSyncButton.IsEnabled = false;
        ResourceTasksFeedback.Foreground = Brushes.LightGray;
        ResourceTasksFeedback.Text = "正在保存到 BGI 配置…";
        try
        {
            var revision = await host.ApplyResourceTaskLayoutAsync(node, current, tasks, startTaskId);
            if (!TryRebindResourceTaskNode(out _, out node))
            {
                _resourceTaskLayout = null;
                ResourceTasksFeedback.Foreground = Brushes.Orange;
                ResourceTasksFeedback.Text = "BGI 配置已保存，但计划在保存期间切换；请重新打开计划并更新资源引用。";
                return;
            }
            var savedNode = await host.SaveResourceRevisionAfterLayoutAsync(node, revision);
            if (savedNode is null)
            {
                _resourceTaskLayout = null;
                _resourceTaskNeedsPlanSync = true;
                ResourceTasksFeedback.Foreground = Brushes.Orange;
                ResourceTasksFeedback.Text = "BGI 配置已保存，但计划引用未保存；请处理上方错误后重新读取引用。";
                return;
            }
            _resourceTaskNode = savedNode;
            _resourceTaskEditing = host.Editing;
            _resourceTaskLayout = null;
            _resourceTaskNeedsPlanSync = false;
            ResourceTasksFeedback.Foreground = Brushes.LightGreen;
            ResourceTasksFeedback.Text = $"{action}已保存到 BGI 配置和当前计划。";
        }
        catch (Exception ex)
        {
            ResourceTasksFeedback.Foreground = Brushes.Orange;
            ResourceTasksFeedback.Text = action + (ex is RemoteResourceSaveUnconfirmedException
                ? "保存结果未确认：" : "未保存：") + ex.Message;
            _resourceTaskLayout = null;
        }
        finally { _resourceTasksBusy = false; }
        // Re-read actual BGI state after a confirmed write, including its new revision and order.
        if (_resourceTaskLayout is null && ResourceTasksFeedback.Foreground == Brushes.LightGreen)
            await ReloadResourceTasksAsync();
    }

    private async void ResourceTaskEnabledClick(object sender, RoutedEventArgs e)
    {
        if ((sender as CheckBox)?.Tag is not ResourceTaskRow row || _resourceTaskLayout is not { } layout) return;
        var enabled = ((CheckBox)sender).IsChecked == true;
        var tasks = layout.Tasks.Select(task => task.TaskId == row.TaskId ? task with { Enabled = enabled } : task).ToArray();
        var start = !enabled && layout.StartTaskId == row.TaskId ? null : layout.StartTaskId;
        await ApplyResourceTasksAsync(tasks, start, "启用状态");
    }

    private void ResourceTaskContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var item = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is not ResourceTaskRow row || _resourceTasksBusy)
        {
            e.Handled = true;
            return;
        }
        _resourceTaskContextRow = row;
        ResourceTaskList.SelectedItem = row;
        if (ResourceTaskList.ContextMenu is { } menu)
        {
            if (menu.Items[0] is MenuItem set) set.IsEnabled = row.Enabled && !row.IsStart;
            if (menu.Items[1] is MenuItem clear) clear.IsEnabled = _resourceTaskLayout?.StartTaskId != null;
        }
    }

    private async void SetResourceTaskStartClick(object sender, RoutedEventArgs e)
    {
        if (_resourceTaskLayout is not { } layout || _resourceTaskContextRow is not { Enabled: true } row) return;
        await ApplyResourceTasksAsync(layout.Tasks, row.TaskId, "执行起点");
    }

    private async void ClearResourceTaskStartClick(object sender, RoutedEventArgs e)
    {
        if (_resourceTaskLayout is not { } layout) return;
        await ApplyResourceTasksAsync(layout.Tasks, null, "执行起点");
    }

    private void ResourceTaskRowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        _resourceTaskDragRow = _resourceTasksBusy ? null
            : FindVisualParent<ListBoxItem>((e.OriginalSource ?? e.Source) as DependencyObject)?.DataContext as ResourceTaskRow;
        _resourceTaskDragStart = e.GetPosition(null);
    }

    private void ResourceTaskRowMouseMove(object sender, MouseEventArgs e)
    {
        if (_resourceTasksBusy || e.LeftButton != MouseButtonState.Pressed || _resourceTaskDragRow is not { } row) return;
        var current = e.GetPosition(null);
        if (Math.Abs(current.X - _resourceTaskDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - _resourceTaskDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _resourceTaskDragRow = null;
        DragDrop.DoDragDrop(ResourceTaskList, new DataObject(typeof(ResourceTaskRow), row), DragDropEffects.Move);
    }

    private void ResourceTaskRowMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) _resourceTaskDragRow = null;
    }

    private void ResourceTaskDragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_resourceTasksBusy && e.Data.GetDataPresent(typeof(ResourceTaskRow))
            ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private async void ResourceTaskDrop(object sender, DragEventArgs e)
    {
        if (_resourceTaskLayout is not { } layout || _resourceTasksBusy
            || e.Data.GetData(typeof(ResourceTaskRow)) is not ResourceTaskRow source
            || FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is not ResourceTaskRow target
            || source.TaskId == target.TaskId) return;
        var tasks = layout.Tasks.ToList();
        var oldIndex = tasks.FindIndex(task => task.TaskId == source.TaskId);
        var targetIndex = tasks.FindIndex(task => task.TaskId == target.TaskId);
        if (oldIndex < 0 || targetIndex < 0) return;
        var moved = tasks[oldIndex];
        tasks.RemoveAt(oldIndex);
        tasks.Insert(targetIndex, moved);
        e.Handled = true;
        await ApplyResourceTasksAsync(tasks, layout.StartTaskId, "内部任务顺序");
    }
}
