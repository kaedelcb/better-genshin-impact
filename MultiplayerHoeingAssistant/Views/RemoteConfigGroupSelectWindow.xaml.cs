using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using MultiplayerHoeingAssistant.Helpers;

namespace MultiplayerHoeingAssistant.Views;

/// <summary>
/// 远程配置组编辑的配置组选择窗口：列出目标成员的配置组供单选。
/// 契约见 Docs/远程配置组编辑-实施方案.md §5.2。
/// </summary>
public partial class RemoteConfigGroupSelectWindow : Window
{
    private const int WheelDeltaPerNotch = 120;
    private int _wheelDeltaRemainder;

    internal RemoteConfigGroupSelectWindow(IEnumerable<string> groups, string memberName)
    {
        InitializeComponent();
        // 屏幕工作区适配：尺寸压到所在屏 95% 内并居中钳位，防止高缩放/小屏下窗口被截（与 MainWindow/SettingsWindow 同款）
        DpiAwarenessController.Initialize(this);
        Title = $"远程编辑 - {memberName}";
        HintText.Text = $"请选择要远程编辑的「{memberName}」的配置组：";
        GroupList.ItemsSource = groups.ToList();
        if (GroupList.Items.Count > 0) GroupList.SelectedIndex = 0;
    }

    /// <summary>当前选中的配置组名；未选中为 null。</summary>
    public string? SelectedGroup => GroupList.SelectedItem as string;

    /// <summary>
    /// 弹出配置组选择对话框。返回选中的配置组名；取消返回 null。
    /// </summary>
    public static string? ShowSelectDialog(IEnumerable<string> groups, string memberName, Window? owner = null)
    {
        var dialog = new RemoteConfigGroupSelectWindow(groups, memberName)
        { Owner = owner ?? Application.Current?.MainWindow };
        return dialog.ShowDialog() == true ? dialog.SelectedGroup : null;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGroup != null)
            DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 保留系统标题栏的窗口操作，同时与助手其他紫金弹窗一致。
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || SystemParameters.HighContrast)
            return;
        var hwnd = new WindowInteropHelper(this).Handle;
        uint caption = 0x002F1617, text = 0x00FAF2F4;
        if (DwmSetWindowAttribute(hwnd, 35, in caption, sizeof(uint)) == 0)
            _ = DwmSetWindowAttribute(hwnd, 36, in text, sizeof(uint));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, in uint value, int size);

    private void GroupList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (GroupList.Template.FindName("GroupScroll", GroupList) is not ScrollViewer scroll)
            return;

        // 逻辑滚动单位为配置组。每个标准刻度滚一项，累积高精度滚轮的不足一格部分。
        _wheelDeltaRemainder += e.Delta;
        int lines = _wheelDeltaRemainder / WheelDeltaPerNotch;
        _wheelDeltaRemainder %= WheelDeltaPerNotch;
        while (lines > 0) { scroll.LineUp(); lines--; }
        while (lines < 0) { scroll.LineDown(); lines++; }
        e.Handled = true;
    }

    private void GroupList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // MouseDoubleClick 也可能来自模板中的箭头、轨道和拖动条；只有选中的行可确认。
        if (e.ChangedButton != MouseButton.Left ||
            e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(GroupList, source) is not ListBoxItem { IsSelected: true } ||
            SelectedGroup == null)
            return;

        e.Handled = true;
        DialogResult = true;
    }
}
