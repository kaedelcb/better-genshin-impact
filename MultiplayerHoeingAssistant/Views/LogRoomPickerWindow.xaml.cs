using System.Windows;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class LogRoomPickerWindow : Window
{
    public LogRoomPickerWindow()
    {
        InitializeComponent();
        MemberDialogTheme.Apply(this);
        Helpers.DpiAwarenessController.Initialize(this);
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is LogBrowserViewModel.LogRoomChoice[] rooms && rooms.Any(r => r.Selected)) DialogResult = true;
        else MessageBox.Show(this, "请至少选择一个房间", Title);
    }
}
