using System.Windows;

namespace MultiplayerHoeingAssistant.Views;

public partial class UuMonitorPermissionWindow : Window
{
    private readonly Func<bool> _enable;

    internal UuMonitorPermissionWindow(Window owner, string member, string room, Func<bool> enable)
    {
        InitializeComponent();
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources);
        Identity.Text = $"本机：{member}　房间：{room}";
        _enable = enable;
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        if (_enable()) DialogResult = true;
        else Error.Text = "未能开启，请检查当前房间和本机存储权限。";
    }
}
