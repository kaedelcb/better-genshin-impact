using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MultiplayerHoeingAssistant.ViewModels;
using MultiplayerHoeingAssistant.Models;

namespace MultiplayerHoeingAssistant.Views;

/// <summary>
/// 槲寄生 · 调度器页面代码后置。
/// 只承担两件事（MVVM 不便纯 XAML 表达的部分）：
/// 1. 节点卡片的拖拽重排（DragDrop）——支持同链换位与跨链移动（主链 ↔ 条件的是/否子链），
///    落点在卡片上按上下半区换算插入位次，落点在链空白区（分支列/主链面板）追加到链尾；
///    环检测（条件节点拖进自己的子链）在 ViewModel 的 MoveStepTo 里拒绝。
/// 2. 「浏览…」文件选择框与卡片点击展开/收起编辑器。
/// 3. 节点拖拽到列表上下边缘时让 ScrollViewer 自动滚动（原生 DragDrop 不会触发滚动）。
/// 拖拽只发生在节点手柄（⠿）上，卡片其余区域点击 = 展开/收起参数编辑器。
/// </summary>
public partial class MistletoePage : UserControl
{
    private MistletoeViewModel? Vm => DataContext as MistletoeViewModel;

    private void HeaderSizeChanged(object sender, SizeChangedEventArgs e)
        => QuickStartEntry.Summary.Visibility = e.NewSize.Width >= 800 ? Visibility.Visible : Visibility.Collapsed;

    private Point _dragStartPoint;
    private StartupStepViewModel? _dragCandidate;

    public MistletoePage()
    {
        InitializeComponent();
        CompositionUiTheme.Apply(this);
        DataContextChanged += OnDataContextChanged;
        // R4.8 Batch D：页面常驻可视树（仅 Visibility 切换），Unloaded 只在窗口拆除时触发——此时停任务中心刷新表
        Unloaded += (_, _) =>
        {
            Vm?.SetStartupBgiEditorVisible(false);
            if (Vm?.IsRemoteMode != true) Vm?.TaskCenter.StopAutoRefresh();
        };
        // 离开页面也撤销目录读取许可；重回页面只做被动读取，不恢复之前的启动请求。
        IsVisibleChanged += (_, _) => Vm?.SetStartupBgiEditorVisible(IsLoaded && IsVisible);
        Loaded += (_, _) =>
        {
            if (Vm?.IsRemoteMode != true) Vm?.TaskCenter.StartAutoRefresh();
            Vm?.SetStartupBgiEditorVisible(IsVisible);
        };
    }

    // ================= 流程图节点跳转定位 =================

    private MistletoeViewModel? _revealSubscribed;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MistletoeViewModel oldVm)
        {
            oldVm.SetStartupBgiEditorVisible(false);
            if (!oldVm.IsRemoteMode) oldVm.TaskCenter.StopAutoRefresh();
        }
        if (_revealSubscribed != null) _revealSubscribed.StepRevealRequested -= OnStepRevealRequested;
        _revealSubscribed = Vm;
        if (_revealSubscribed != null) _revealSubscribed.StepRevealRequested += OnStepRevealRequested;
        Vm?.SetStartupBgiEditorVisible(IsLoaded && IsVisible);
        if (Vm is { IsRemoteMode: false } localVm && IsLoaded)
            localVm.TaskCenter.StartAutoRefresh();
        if (RemoteCenterSwitchButton != null)
            RemoteCenterSwitchButton.Content = Vm?.IsRemoteMode == true ? "返回监控端" : "连接执行端";
        if (Vm?.RemoteTarget is { } remoteTarget)
            RemoteCenterTargetChoice.SelectedItem = (Window.GetWindow(this) as MainWindow)?.ViewModel
                .RemoteCenterTargets.FirstOrDefault(target =>
                    target.PlayerUid == remoteTarget.PlayerUid
                    && target.ClientInstanceId == remoteTarget.ClientInstanceId);
    }

    private async void ScanLocalCenterClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow window) return;
        try
        {
            var previous = RemoteCenterTargetChoice.SelectedItem as RemoteCenterTarget;
            var targets = await window.ViewModel.FindLocalCenterExecutorsAsync();
            if (targets.Count == 0)
            {
                MessageBox.Show(window, "未发现可认证的同机执行端。请检查执行端和控制房间密码。", "连接执行端");
                return;
            }
            foreach (var stale in window.ViewModel.RemoteCenterTargets.Where(target => target.ForceLocal
                && !targets.Any(found => found.PlayerUid == target.PlayerUid
                    && found.ClientInstanceId == target.ClientInstanceId)).ToArray())
                window.ViewModel.RemoteCenterTargets.Remove(stale);
            foreach (var target in targets)
            {
                var existing = window.ViewModel.RemoteCenterTargets.FirstOrDefault(item =>
                    item.PlayerUid == target.PlayerUid && item.ClientInstanceId == target.ClientInstanceId);
                if (existing is null) window.ViewModel.RemoteCenterTargets.Add(target);
                else
                {
                    existing.ForceLocal = true;
                    existing.Online = true;
                    existing.MachineId = target.MachineId;
                }
            }
            var chosen = previous is not null && targets.Any(item =>
                item.PlayerUid == previous.PlayerUid && item.ClientInstanceId == previous.ClientInstanceId)
                ? previous : targets[0];
            RemoteCenterTargetChoice.SelectedItem = window.ViewModel.RemoteCenterTargets.First(item =>
                item.PlayerUid == chosen.PlayerUid
                && item.ClientInstanceId == chosen.ClientInstanceId);
            if (targets.Count > 1)
                MessageBox.Show(window, $"发现 {targets.Count} 个同机执行端，请在目标列表选择要操作的实例。", "连接执行端");
        }
        catch (Exception ex)
        {
            MessageBox.Show(window, "扫描同机执行端失败：" + ex.Message, "连接执行端");
        }
    }

    private async void SwitchRemoteCenterClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow window) return;
        if (Vm?.IsRemoteMode == true)
        {
            var error = await window.ShowLocalMistletoeAsync();
            if (error != null) MessageBox.Show(window, error, "返回本机");
            return;
        }
        if (RemoteCenterTargetChoice.SelectedItem is not RemoteCenterTarget target)
        {
            MessageBox.Show(window, "请先选择执行端；同电脑不同用户可点「扫描同机」。", "连接执行端");
            return;
        }
        RemoteCenterSwitchButton.IsEnabled = false;
        try
        {
            var error = await window.ShowRemoteMistletoeAsync(target);
            if (error != null) MessageBox.Show(window, error, "连接执行端");
        }
        finally { RemoteCenterSwitchButton.IsEnabled = true; }
    }

    private async void ReloadRemoteCenterClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow window || Vm?.RemoteTarget is null) return;
        if (MessageBox.Show(window, "重新读取将放弃当前未保存的远程编辑草稿。已被执行端受理的操作不会撤销。继续吗？",
                "重新读取执行端", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var error = await window.ReloadRemoteMistletoeAsync();
        if (error != null) MessageBox.Show(window, error, "重新读取执行端");
    }

    private void OnStepRevealRequested(StartupStepViewModel vm)
    {
        // 分支区域刚展开、目标卡片可能刚从不折叠变为可见，等布局完成后再找容器滚动
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            FindElementByDataContext(this, vm)?.BringIntoView();
        }));
    }

    /// <summary>在可视树里按 DataContext 广度优先找元素（编辑器节点树未虚拟化，容器均已生成）。</summary>
    private static FrameworkElement? FindElementByDataContext(DependencyObject root, object dataContext)
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is FrameworkElement fe && ReferenceEquals(fe.DataContext, dataContext)) return fe;
            var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(cur);
            for (var i = 0; i < count; i++) queue.Enqueue(System.Windows.Media.VisualTreeHelper.GetChild(cur, i));
        }
        return null;
    }

    // ================= 拖拽重排 =================

    private void DragHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragCandidate = (sender as FrameworkElement)?.DataContext as StartupStepViewModel;
        _dragStartPoint = e.GetPosition(null);
        // 标记预览事件已处理，抑制配对的冒泡 MouseLeftButtonDown 到达节点卡（否则会误触发展开/收起）
        e.Handled = true;
    }

    private void DragHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidate == null || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStartPoint.X) < 6 && Math.Abs(pos.Y - _dragStartPoint.Y) < 6) return;

        var dragged = _dragCandidate;
        _dragCandidate = null;
        if (sender is FrameworkElement handle)
        {
            // DoDragDrop 是阻塞式模态循环（内部仍在泵消息，DispatcherTimer 照常走），
            // 拖拽期间开启边缘自动滚动，结束（落下/取消）后关闭
            StartDragAutoScroll();
            try
            {
                DragDrop.DoDragDrop(handle, new DataObject(typeof(StartupStepViewModel), dragged), DragDropEffects.Move);
            }
            finally
            {
                StopDragAutoScroll();
            }
        }
    }

    private void NodeCard_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(StartupStepViewModel)))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    /// <summary>落在节点卡上：插入到目标卡片前/后（按落点上下半区）。</summary>
    private void NodeCard_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(StartupStepViewModel))) return;
        if (e.Data.GetData(typeof(StartupStepViewModel)) is not StartupStepViewModel dragged) return;
        if ((sender as FrameworkElement)?.DataContext is not StartupStepViewModel target) return;
        if (Vm == null) return;

        var card = (FrameworkElement)sender;
        if (ReferenceEquals(dragged, target))
        {
            e.Handled = true;
            return;
        }

        var dropPos = e.GetPosition(card);
        var insertAfter = dropPos.Y > card.ActualHeight / 2;

        var targetChain = target.OwnerChain;
        var targetIndex = targetChain.Steps.IndexOf(target);
        if (targetIndex < 0) return;
        if (insertAfter) targetIndex++;

        // 同链前移的位次换算在 MoveStepTo 内统一处理
        Vm.MoveStepTo(dragged, targetChain, targetIndex);
        e.Handled = true;
    }

    /// <summary>链空白区（分支列 / 主链面板）悬停：接受本页节点。</summary>
    private void Chain_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(StartupStepViewModel)))
        {
            e.Effects = DragDropEffects.Move;
            // 不设 Handled：让落点更深处的节点卡优先处理
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    /// <summary>落在链空白区：追加到该链末尾（sender 的 DataContext 是 StepChainViewModel）。</summary>
    private void Chain_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(StartupStepViewModel))) return;
        if (e.Data.GetData(typeof(StartupStepViewModel)) is not StartupStepViewModel dragged) return;
        if ((sender as FrameworkElement)?.DataContext is not StepChainViewModel chain) return;
        if (Vm == null) return;

        // 拖拽项已在该链末尾时无操作
        if (ReferenceEquals(dragged.OwnerChain, chain) && chain.Steps.Count > 0
            && ReferenceEquals(chain.Steps[^1], dragged))
        {
            e.Handled = true;
            return;
        }

        Vm.MoveStepTo(dragged, chain, chain.Steps.Count);
        e.Handled = true;
    }

    // ================= 拖拽时自动滚动 =================

    /// <summary>
    /// WPF 原生 DragDrop 期间滚轮/边缘悬停都不会让 ScrollViewer 滚动。
    /// 在 DoDragDrop 阻塞期间挂一个定时器：用 Win32 GetCursorPos 拿真实光标位置
    /// （WPF 的 Mouse.GetPosition 在 OLE 拖拽期间返回陈旧坐标，不能用），
    /// 光标靠近 FlowScroller 上下边缘就按距离比例持续向该方向滚动；DoDragDrop 返回即停。
    /// </summary>
    private System.Windows.Threading.DispatcherTimer? _dragScrollTimer;
    private ScrollViewer? _dragScrollTarget;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Win32Point lpPoint);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Win32Point { public int X; public int Y; }

    private void StartDragAutoScroll(ScrollViewer? target = null)
    {
        _dragScrollTarget = target ?? FlowScroller;
        _dragScrollTimer ??= CreateDragScrollTimer();
        _dragScrollTimer.Start();
    }

    private void StopDragAutoScroll()
    {
        _dragScrollTimer?.Stop();
        _dragScrollTarget = null;
    }

    private System.Windows.Threading.DispatcherTimer CreateDragScrollTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            if (!GetCursorPos(out var pt)) return;
            var scroller = _dragScrollTarget;
            if (scroller is null || !scroller.IsVisible) return;
            var p = scroller.PointFromScreen(new Point(pt.X, pt.Y));

            // 光标横向偏离滚动条太远（拖出窗口了）就不滚
            if (p.X < -40 || p.X > scroller.ActualWidth + 40) return;

            const double edge = 48;   // 上下边缘触发区高度
            const double maxStep = 8; // 每拍最大滚动像素（越贴近边缘滚得越快）
            double velocity = 0;
            if (p.Y < edge)
                velocity = -maxStep * Math.Min(edge - p.Y, edge) / edge;
            else if (p.Y > scroller.ViewportHeight - edge && p.Y < scroller.ViewportHeight + 40)
                velocity = maxStep * Math.Min(p.Y - (scroller.ViewportHeight - edge), edge) / edge;
            if (velocity != 0)
                scroller.ScrollToVerticalOffset(scroller.VerticalOffset + velocity);
        };
        return timer;
    }

    // ================= 卡片点击展开/收起编辑器 =================

    private void NodeCard_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not StartupStepViewModel vm) return;
        Vm?.ToggleSelectCommand.Execute(vm);
        e.Handled = true;
    }

    // ================= 程序路径浏览 =================

    private void BrowsePath_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not StartupStepViewModel vm) return;
        if (Vm?.RemoteTarget is { } remote && Window.GetWindow(this) is MainWindow window)
        {
            var selected = RemoteProgramPickerWindow.ShowPicker(window.ViewModel, remote, window, vm.Path);
            if (selected is not null) vm.Path = selected;
            return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "可执行程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            Title = "选择要启动的程序",
        };
        if (dlg.ShowDialog() == true)
        {
            vm.Path = dlg.FileName;
        }
    }
}
