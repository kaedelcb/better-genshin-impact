using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using Microsoft.Win32;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

public partial class HostLauncherWindow : Window
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "NexusBGI.HostLauncher";
    private readonly HostLaunchAgent _agent = new();
    private readonly CancellationTokenSource _lifetime = new();

    public HostLauncherWindow()
    {
        InitializeComponent();
        var settings = _agent.Settings;
        ServerBox.Text = settings.Server;
        NameBox.Text = settings.Name;
        RenderActions();
        LoadRunAtLogin();
        if (_agent.LoadError is { } error) EditStatus.Text = error;
        if (settings.DeviceId.Length != 0) ConnectionStatus.Text = "正在连接已配对的设备";
        _agent.StatusChanged += UpdateConnectionStatus;
        _agent.ActionResult += UpdateActionResult;
        _agent.Start();
        Closed += (_, _) =>
        {
            _agent.StatusChanged -= UpdateConnectionStatus;
            _agent.ActionResult -= UpdateActionResult;
            _lifetime.Cancel();
            _agent.Dispose();
        };
    }

    private void UpdateConnectionStatus(string text) => Dispatcher.BeginInvoke(() =>
    {
        if (ConnectionStatus.Text == text) return;
        ConnectionStatus.Text = text;
        UIElementAutomationPeer.FromElement(ConnectionStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    });

    private void UpdateActionResult(string text) => Dispatcher.BeginInvoke(() => LastAction.Text = text);

    private void RenderActions(string? id = null)
    {
        ActionList.ItemsSource = _agent.Settings.Actions;
        ActionList.SelectedItem = _agent.Settings.Actions.FirstOrDefault(a => a.Id == id);
        if (ActionList.SelectedItem is null) SetEditor(null);
    }

    private void SetEditor(LocalHostAction? action)
    {
        ActionName.Text = action?.Name ?? "";
        ActionPath.Text = action?.Path ?? "";
        ActionArgs.Text = action?.Arguments ?? "";
        ActionType.SelectedIndex = action?.Batch == true ? 1 : 0;
        TypeChanged(null, null);
        RemoveButton.IsEnabled = action is not null;
    }

    private void ActionChanged(object sender, SelectionChangedEventArgs e) => SetEditor(ActionList.SelectedItem as LocalHostAction);
    private void TypeChanged(object? sender, SelectionChangedEventArgs? e)
    {
        if (ArgumentsPanel is not null) ArgumentsPanel.Visibility = ActionType.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void NewClick(object sender, RoutedEventArgs e)
    {
        ActionList.SelectedItem = null;
        SetEditor(null);
        ActionName.Focus();
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        var filter = ActionType.SelectedIndex == 1 ? "批处理脚本 (*.bat)|*.bat" : "可执行程序 (*.exe)|*.exe";
        var picker = new OpenFileDialog { Filter = filter, CheckFileExists = true };
        if (picker.ShowDialog(this) == true) ActionPath.Text = picker.FileName;
    }

    private void BrowseRdpClick(object sender, RoutedEventArgs e)
    {
        var rdp = new OpenFileDialog { Filter = "远程桌面配置 (*.rdp)|*.rdp", CheckFileExists = true };
        if (rdp.ShowDialog(this) != true) return;
        var mstsc = Path.Combine(Environment.SystemDirectory, "mstsc.exe");
        if (!File.Exists(mstsc)) { EditStatus.Text = "未找到 Windows 远程桌面客户端，请选择实际使用的工具。"; return; }
        ActionPath.Text = mstsc;
        ActionArgs.Text = $"\"{rdp.FileName}\"";
        if (string.IsNullOrWhiteSpace(ActionName.Text)) ActionName.Text = Path.GetFileNameWithoutExtension(rdp.FileName);
    }

    private void SaveClick(object sender, RoutedEventArgs e) => Report(() =>
    {
        var id = (ActionList.SelectedItem as LocalHostAction)?.Id ?? Guid.NewGuid().ToString("N");
        var batch = ActionType.SelectedIndex == 1;
        _agent.SaveAction(new(id, ActionName.Text.Trim(), ActionPath.Text.Trim().Trim('"'), batch ? "" : ActionArgs.Text, batch));
        RenderActions(id);
        EditStatus.Text = "动作已保存。回团购房选择这台设备，并把动作绑定到对应的小号。";
    });

    private void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (ActionList.SelectedItem is not LocalHostAction action) return;
        if (MessageBox.Show(this, $"移除「{action.Name}」？已经绑定这个动作的房间需要重新选择。", "移除本机动作",
            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        Report(() => { _agent.RemoveAction(action.Id); RenderActions(); EditStatus.Text = "动作已移除。"; });
    }

    private async void PairClick(object sender, RoutedEventArgs e)
    {
        PairButton.IsEnabled = false;
        EditStatus.Text = "正在配对…";
        try
        {
            await _agent.PairAsync(ServerBox.Text, CodeBox.Text, NameBox.Text, _lifetime.Token);
            CodeBox.Clear();
            EditStatus.Text = "配对成功。小号脚本和启动参数只保存在此 Windows 用户下。";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (OperationCanceledException) { EditStatus.Text = "配对未确认，请核对服务器地址，必要时重新生成配对码。"; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        { EditStatus.Text = "配对未完成：" + ex.Message; }
        finally { PairButton.IsEnabled = true; }
    }

    private void PauseClick(object sender, RoutedEventArgs e)
    {
        _agent.Paused = PauseBox.IsChecked == true;
        if (_agent.Paused) ConnectionStatus.Text = "已暂停接令，不影响已启动的会话。";
    }

    private void LoadRunAtLogin()
    {
        try { using var key = Registry.CurrentUser.OpenSubKey(RunKey); AutoRunBox.IsChecked = key?.GetValue(RunValue) is string; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { AutoRunBox.IsEnabled = false; }
    }

    private void AutoRunClick(object sender, RoutedEventArgs e)
    {
        var requested = AutoRunBox.IsChecked == true;
        Report(() =>
        {
            var exe = Path.Combine(AppContext.BaseDirectory, HostLaunchAgent.Executable);
            if (requested && !File.Exists(exe)) throw new IOException("助手目录中缺少小号启动器.exe，请使用完整助手包。");
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (requested) key.SetValue(RunValue, $"\"{exe}\"", RegistryValueKind.String);
            else key.DeleteValue(RunValue, throwOnMissingValue: false);
            EditStatus.Text = requested ? "已设置随当前 Windows 用户登录启动。" : "已取消随 Windows 用户登录启动。";
        });
        LoadRunAtLogin();
    }

    private void Report(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
        { EditStatus.Text = ex.Message; }
    }
}
