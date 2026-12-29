using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using MultiplayerHoeingAssistant.Helpers;

namespace MultiplayerHoeingAssistant.Views;

internal partial class HolderLaunchHelpWindow : Window
{
    internal HolderLaunchHelpWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;

        // An owned window has its own resource scope.
        foreach (var key in new[] { "RoomInputSurface", "RoomSurface", "RoomInk", "RoomEdge", "RoomPaneHeading",
                     "RoomSectionHeading", "RoomHelperText", "RoomAction", "RoomFocusVisual" })
            if (owner.TryFindResource(key) is { } resource) Resources[key] = resource;

        if (DpiAwarenessController.GetLogicalWorkAreaRect(this, owner) is { } area)
        {
            Width = Math.Min(Width, area.Width);
            MaxHeight = Math.Min(MaxHeight, area.Height);
        }
    }

    private void DragHeader(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void OpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            using var folder = Process.Start(new ProcessStartInfo(AppContext.BaseDirectory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"无法打开当前助手文件夹。\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
