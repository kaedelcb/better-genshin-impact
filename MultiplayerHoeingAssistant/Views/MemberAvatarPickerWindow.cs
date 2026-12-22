using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using BgiCoordinatorServer.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

internal sealed class MemberAvatarPickerWindow : Window
{
    private static readonly (string Label, string Hex)[] Rings = [
        ("浅蓝", "#8FC1E8"), ("冰蓝", "#9FD1E8"), ("青绿", "#6FD8CE"), ("暖红", "#E88A6F"),
        ("紫色", "#C9A0E8"), ("金色", "#D9A84E"), ("草绿", "#A8D878")];
    private readonly ListBox _choices = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly Image _preview = new() { Stretch = Stretch.UniformToFill };
    private readonly Border _previewBorder;
    private string? _id;
    private BitmapSource? _original, _cropped;
    private string? _ring;
    private bool _saving;

    public MemberAvatarPickerWindow(Window owner, MemberViewModel member, Func<string, byte[]?, string?, Task> save)
    {
        Owner = owner; Title = "更换成员头像"; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 650; Height = 620; MinWidth = 430; MinHeight = 400;
        Background = new SolidColorBrush(Color.FromRgb(38, 35, 78));
        Foreground = (Brush)owner.FindResource("White");
        var dim = (Brush)owner.FindResource("Dim");
        var panel = new DockPanel { Margin = new Thickness(18) };
        Content = panel;
        Button Button(string text, bool primary = false) => new() { Content = text, MinHeight = 32, MinWidth = 72,
            Style = (Style)owner.FindResource(primary ? "BtnGold" : "BtnGhost"), Margin = new Thickness(0, 0, 8, 0) };
        TextBlock Label(string text) => new() { Text = text, Foreground = Foreground, TextWrapping = TextWrapping.Wrap, FontSize = 13 };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(header, Dock.Top); panel.Children.Add(header);
        header.Children.Add(new TextBlock { Text = member.PlayerName + " · 头像设置", Foreground = Foreground, FontSize = 19, FontWeight = FontWeights.SemiBold });
        header.Children.Add(new TextBlock { Text = "头像将同步到同一协调服务器上的 PC 和网页端", Foreground = dim, Margin = new Thickness(0, 6, 0, 0) });
        var search = new TextBox { MinHeight = 30, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetName(search, "搜索角色名称");
        header.Children.Add(Label("搜索角色名称（中文或英文）")); header.Children.Add(search);

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom); panel.Children.Add(footer);
        var previewRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10) };
        _previewBorder = new Border { Width = 82, Height = 82, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(14),
            ClipToBounds = true, Child = _preview, Margin = new Thickness(0, 0, 12, 0) };
        DockPanel.SetDock(_previewBorder, Dock.Left); previewRow.Children.Add(_previewBorder);
        var customPanel = new StackPanel(); previewRow.Children.Add(customPanel);
        var description = Label("当前头像"); customPanel.Children.Add(description);
        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var import = Button("导入自定义图片"); var reset = Button("恢复默认");
        actions.Children.Add(import); actions.Children.Add(reset); customPanel.Children.Add(actions);
        footer.Children.Add(previewRow);

        var crop = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 10) };
        footer.Children.Add(crop);
        Slider Slider(string name, double max, double value) {
            var row = new DockPanel(); var label = Label(name); label.Width = 82; DockPanel.SetDock(label, Dock.Left); row.Children.Add(label);
            var slider = new Slider { Minimum = max == 1 ? 0 : 1, Maximum = max, Value = value, TickFrequency = .05, Margin = new Thickness(0, 3, 0, 3) };
            AutomationProperties.SetName(slider, name); row.Children.Add(slider); crop.Children.Add(row); return slider;
        }
        var zoom = Slider("裁剪缩放", 4, 1); var horizontal = Slider("水平位置", 1, .5); var vertical = Slider("垂直位置", 1, .5);
        var ringRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) }; crop.Children.Add(ringRow);
        var ringLabel = Label("描边颜色"); ringLabel.Width = 82; DockPanel.SetDock(ringLabel, Dock.Left); ringRow.Children.Add(ringLabel);
        var rings = new ComboBox { ItemsSource = Rings.Select(r => r.Label), SelectedIndex = 0, MinHeight = 28 };
        AutomationProperties.SetName(rings, "头像描边颜色"); ringRow.Children.Add(rings);
        var status = Label(""); status.Foreground = dim; footer.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var confirm = Button("保存", true); confirm.IsEnabled = false; confirm.IsDefault = true;
        var cancel = Button("取消"); cancel.IsCancel = true;
        buttons.Children.Add(confirm); buttons.Children.Add(cancel); footer.Children.Add(buttons);

        ScrollViewer.SetHorizontalScrollBarVisibility(_choices, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_choices, ScrollBarVisibility.Auto);
        _choices.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(WrapPanel)));
        _choices.Foreground = Foreground;
        AutomationProperties.SetName(_choices, "角色头像列表");
        panel.Children.Add(_choices);
        var all = MemberAvatarCatalog.Choices;
        void SetPreview(ImageSource? image, string ring) {
            _preview.Source = image;
            _previewBorder.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ring));
        }
        SetPreview(member.AvatarImage, member.AvatarRing);
        bool rebuilding = false;
        void RefreshChoices() {
            rebuilding = true;
            _choices.Items.Clear();
            var query = search.Text.Trim();
            foreach (var option in all.Where(c => c.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                                                || c.EnglishName.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                var photo = new Image { Source = MemberAvatarPictures.Character(option.Id), Width = 53, Height = 53 };
                var label = Label(option.Name); label.TextAlignment = TextAlignment.Center; label.MaxWidth = 86;
                var tile = new StackPanel { Width = 88, Margin = new Thickness(2, 4, 2, 4) };
                tile.Children.Add(photo); tile.Children.Add(label);
                var item = new ListBoxItem { Content = tile, Tag = option, Foreground = Foreground, Padding = new Thickness(2) };
                AutomationProperties.SetName(item, option.Name);
                _choices.Items.Add(item);
                if (option.Id == (_id ?? member.SelectedAvatar?.Id)) _choices.SelectedItem = item;
            }
            rebuilding = false;
            if (_choices.Items.Count == 0 && !_saving) status.Text = "没有匹配的角色";
            else if (!_saving) status.Text = "";
        }
        _choices.SelectionChanged += (_, _) => {
            if (rebuilding || _choices.SelectedItem is not ListBoxItem { Tag: MemberAvatarChoice option }) return;
            _id = option.Id; _ring = option.Ring; _original = _cropped = null; crop.Visibility = Visibility.Collapsed;
            SetPreview(MemberAvatarPictures.Character(option.Id), option.Ring); description.Text = option.Name; confirm.IsEnabled = true; status.Text = "";
        };
        search.TextChanged += (_, _) => RefreshChoices();
        void UpdateCrop() {
            if (_id != "custom" || _original is null) return;
            _ring = Rings[Math.Max(0, rings.SelectedIndex)].Hex;
            _cropped = MemberAvatarPictures.Crop(_original, zoom.Value, horizontal.Value, vertical.Value);
            SetPreview(_cropped, _ring); confirm.IsEnabled = true; description.Text = "自定义头像 · 128 × 128";
        }
        zoom.ValueChanged += (_, _) => UpdateCrop(); horizontal.ValueChanged += (_, _) => UpdateCrop(); vertical.ValueChanged += (_, _) => UpdateCrop();
        rings.SelectionChanged += (_, _) => UpdateCrop();
        import.Click += (_, _) => {
            var dialog = new OpenFileDialog { Title = "选择自定义头像", Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif", CheckFileExists = true };
            if (dialog.ShowDialog(this) != true) return;
            try {
                var source = MemberAvatarPictures.ReadCustom(dialog.FileName);
                _original = source; _id = "custom"; _choices.SelectedItem = null;
                zoom.Value = 1; horizontal.Value = vertical.Value = .5;
                crop.Visibility = Visibility.Visible; status.Text = "可调整裁剪位置和缩放"; UpdateCrop();
            } catch (Exception ex) { status.Text = "无法导入图片：" + ex.Message; }
        };
        reset.Click += (_, _) => {
            _id = ""; _ring = null; _original = _cropped = null; _choices.SelectedItem = null;
            crop.Visibility = Visibility.Collapsed; SetPreview(new BitmapImage(new Uri(member.AvatarPath)), member.DefaultAvatarRing);
            description.Text = "恢复系统默认头像"; confirm.IsEnabled = true; status.Text = "";
        };
        confirm.Click += async (_, _) => {
            if (_saving || _id is null) return;
            _saving = true; confirm.IsEnabled = cancel.IsEnabled = import.IsEnabled = reset.IsEnabled = search.IsEnabled = _choices.IsEnabled = crop.IsEnabled = false;
            status.Text = "正在保存并同步…";
            try {
                await save(_id, _cropped is null ? null : MemberAvatarPictures.Pixels(_cropped), _ring);
                _saving = false; DialogResult = true;
            } catch (Exception ex) {
                _saving = false; confirm.IsEnabled = cancel.IsEnabled = import.IsEnabled = reset.IsEnabled = search.IsEnabled = _choices.IsEnabled = crop.IsEnabled = true;
                status.Text = "未确认保存：" + ex.Message;
            }
        };
        Closing += (_, e) => { if (_saving) e.Cancel = true; };
        RefreshChoices(); Loaded += (_, _) => search.Focus();
    }
}
