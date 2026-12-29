using System.Windows;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class MemberLogPackPickerWindow : Window
{
    private readonly MemberLogPackChoice[] _members;
    public DateTime SelectedDate { get; private set; } = DateTime.Today;

    internal MemberLogPackPickerWindow(IEnumerable<MemberLogPackChoice> members)
    {
        InitializeComponent();
        MemberDialogTheme.Apply(this);
        Helpers.DpiAwarenessController.Initialize(this);
        _members = members.ToArray();
        MembersList.ItemsSource = _members;
        PackDatePicker.SelectedDate = DateTime.Today;
        PackDatePicker.DisplayDateEnd = DateTime.Today;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var member in _members) member.Selected = true;
    }

    private void UnselectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var member in _members) member.Selected = false;
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        if (PackDatePicker.SelectedDate is not DateTime date)
        {
            MessageBox.Show(this, "请选择日志日期", Title);
            return;
        }
        if (date.Date > DateTime.Today)
        {
            MessageBox.Show(this, "不能选择未来日期", Title);
            return;
        }
        if (!_members.Any(member => member.Selected))
        {
            MessageBox.Show(this, "请至少选择一位成员", Title);
            return;
        }
        SelectedDate = date.Date;
        DialogResult = true;
    }
}
