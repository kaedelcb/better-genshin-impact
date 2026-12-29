using System.Windows;
using System.Windows.Controls;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class UuShortcutWindow : Window
{
    private readonly ScreenshotViewModel _monitor;
    private readonly UuRoom _room;
    private UuShortcut? _previous;
    private UuMember? _member;
    private UuShortcut? SavedCredentials => (SavedRoom.SelectedItem as UuSavedChoice)?.Shortcut ?? _previous;
    internal UuShortcut? ConnectEntry { get; private set; }

    internal UuShortcutWindow(ScreenshotViewModel monitor, UuRoom room, List<UuMember> members, UuMember? selected)
    {
        InitializeComponent();
        MemberDialogTheme.Apply(this);
        CompositionUiTheme.ApplyEditor(this);
        QuickHoeingConfirmationWindow.FitToOwnerWorkArea(this);
        _monitor = monitor;
        _room = room;
        Permission.Visibility = room.Observer ? Visibility.Collapsed : Visibility.Visible;
        Peer.ItemsSource = members;
        Peer.SelectedItem = selected ?? members.First();
        Loaded += (_, _) => { if (_previous?.Bound == true) Code.Focus(); else AssistId.Focus(); };
        Closed += (_, _) => Code.Clear();
    }

    private void Peer_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Peer.SelectedItem is not UuMember member || member == _member) return;
        if (_member != null && (AssistId.Text != (_previous?.AssistId ?? "") || Code.Password.Length != 0
            || AllowLaunch.IsChecked != (_previous?.AllowLaunch == true)) && MessageBox.Show(this,
            "切换队友将放弃未保存的修改，继续吗？", Title, MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            Peer.SelectedItem = _member;
            return;
        }
        _member = member;
        Code.Clear();
        Error.Text = "";
        SavedRoom.ItemsSource = null;
        Conflict.Visibility = Visibility.Collapsed;
        try
        {
            _previous = _room.Store.Find(member.Uid, out var choices);
            if (_previous?.NeedsChoice == true)
            {
                SavedRoom.ItemsSource = choices;
                Conflict.Visibility = Visibility.Visible;
            }
        }
        catch (Exception)
        {
            _previous = null;
            Error.Text = "读取本机设置失败，请关闭后重试。";
        }
        AssistId.Text = _previous?.AssistId ?? "";
        AllowLaunch.IsChecked = _previous?.AllowLaunch == true;
        Save.IsEnabled = SaveConnect.IsEnabled = Error.Text.Length == 0;
        Remove.Visibility = _previous is { Bound: true } or { NeedsChoice: true } ? Visibility.Visible : Visibility.Collapsed;
        UpdateCodeHint();
    }

    private void SavedRoom_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SavedRoom.SelectedItem is not UuSavedChoice choice) return;
        AssistId.Text = choice.Shortcut.AssistId;
        Code.Clear();
        Error.Text = "";
        UpdateCodeHint();
    }

    private void UpdateCodeHint()
    {
        CodeHint.Text = SavedCredentials?.Bound == true ? "留空沿用已保存的验证码。修改时输入新验证码，换控制号也需重新填写。"
            : "推荐使用固定验证码。临时验证码刷新后需要重新填写。";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_member == null) return;
        var connect = sender == SaveConnect;
        var id = string.Concat(AssistId.Text.Where(c => !char.IsWhiteSpace(c) && c != '-'));
        var code = Code.Password.Trim();
        var allow = AllowLaunch.IsChecked == true;
        if (_previous?.NeedsChoice == true && id.Length == 0)
        {
            Error.Text = "请选择已有记录或填写新的控制号和验证码。";
            SavedRoom.Focus();
            return;
        }
        if (id.Length > 0 || code.Length > 0 || connect || _previous?.Bound == true)
        {
            if (id.Length is < 6 or > 20 || !id.All(char.IsAsciiDigit))
            {
                Error.Text = "请填写对方的数字控制号，可直接粘贴带空格的号码。";
                AssistId.Focus();
                return;
            }
            if (code.Length == 0 && SavedCredentials is { } saved && saved.AssistId == id) code = saved.Code;
            if (code.Length is 0 or > 16 || code.Any(char.IsControl))
            {
                Error.Text = "请填写此控制号对应的 UU 远程协助验证码。";
                Code.Focus();
                return;
            }
        }
        else if (!allow && _previous == null)
        {
            Error.Text = "请填写队友的 UU 信息，或勾选启动授权。";
            return;
        }
        Apply(new(_member.Uid, _member.Name, id, code, allow), connect);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_previous == null || MessageBox.Show(this, $"解除 {_member?.Name} 在本机同一服务器所有房间的 UU 绑定？各房间的启动授权不变。",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Apply(_previous with { AssistId = "", Code = "", NeedsChoice = false }, false);
    }

    private void Apply(UuShortcut entry, bool connect)
    {
        if (!_monitor.IsCurrent(_room)) { Error.Text = "当前房间已变化，请重新打开。"; return; }
        try
        {
            _room.Store.Save(entry, _previous);
            if (connect) ConnectEntry = entry;
            _monitor.UuStatus = $"UU · {entry.Name}：" + (entry.Bound ? "已保存快捷方式。" : "未绑定快捷方式。")
                + (entry.AllowLaunch ? "允许对方启动本机 UU。" : "未授权对方启动本机 UU。");
            DialogResult = true;
        }
        catch (Exception) { Error.Text = "未能保存，设置可能已被修改。请重新打开后重试。"; }
    }
}
