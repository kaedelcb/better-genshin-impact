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
    private readonly System.Windows.Shapes.Rectangle _preview = new()
    {
        Width = 82, Height = 82, RadiusX = 14, RadiusY = 14, StrokeThickness = 2,
        VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 12, 0)
    };
    private string? _id;
    private BitmapSource? _original, _cropped;
    private string? _ring;
    private bool _saving;

    public MemberAvatarPickerWindow(Window owner, MemberViewModel member, Func<string, byte[]?, string?, Task> save)
        : this(owner, member, save, ChooseImage)
    {
    }

    private static string? ChooseImage(Window owner)
    {
        var dialog = new OpenFileDialog { Title = "选择自定义头像", Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif", CheckFileExists = true };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    internal MemberAvatarPickerWindow(Window owner, MemberViewModel member, Func<string, byte[]?, string?, Task> save,
        Func<Window, string?> chooseImage)
    {
        Owner = owner; Title = "更换成员头像"; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 650; Height = 620; MinWidth = 430; MinHeight = 520;
        FontFamily = new FontFamily("HarmonyOS Sans SC, Microsoft YaHei");
        Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x19, 0x43));
        Foreground = (Brush)owner.FindResource("White");
        var dim = new SolidColorBrush(Color.FromRgb(0xB8, 0xB1, 0xD4));
        MemberDialogTheme.Apply(this);
        CompositionUiTheme.ApplyEditor(this);
        QuickHoeingConfirmationWindow.FitToOwnerWorkArea(this);
        var panel = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        Content = panel;
        Button Button(string text) => new() { Content = text, Height = 30, MinWidth = 80 };
        TextBlock Label(string text) => new() { Text = text, Foreground = Foreground, TextWrapping = TextWrapping.Wrap, FontSize = 13 };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(header, Dock.Top); panel.Children.Add(header);
        header.Children.Add(new TextBlock
        {
            Text = member.PlayerName + " · 头像设置", Foreground = (Brush)FindResource("Gold"),
            FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = member.PlayerName
        });
        header.Children.Add(new TextBlock
        {
            Text = "头像将同步到同一协调服务器上的 PC 和网页端", Foreground = dim, FontSize = 12,
            TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 10)
        });
        var search = new TextBox { Height = 32, FontSize = 13 };
        AutomationProperties.SetName(search, "搜索角色名称（中文或英文）");
        var searchRow = new DockPanel();
        var searchLabel = Label("搜索角色名称（中文或英文）");
        searchLabel.VerticalAlignment = VerticalAlignment.Center;
        searchLabel.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(searchLabel, Dock.Left);
        searchRow.Children.Add(searchLabel);
        searchRow.Children.Add(search);
        header.Children.Add(searchRow);

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom); panel.Children.Add(footer);
        var previewRow = new DockPanel();
        DockPanel.SetDock(_preview, Dock.Left); previewRow.Children.Add(_preview);
        var customPanel = new StackPanel(); previewRow.Children.Add(customPanel);
        var description = Label("当前头像"); customPanel.Children.Add(description);
        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var import = Button("导入自定义图片"); var reset = Button("恢复默认");
        import.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(import); actions.Children.Add(reset); customPanel.Children.Add(actions);
        footer.Children.Add(new Border
        {
            Style = (Style)FindResource("MemberDialogCard"), Margin = new Thickness(0), Padding = new Thickness(10),
            Child = previewRow
        });

        var crop = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        customPanel.Children.Add(new ScrollViewer
        {
            Content = crop, MaxHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        Slider Slider(string name, double max, double value) {
            var row = new DockPanel(); var label = Label(name); label.Width = 82; label.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(label, Dock.Left); row.Children.Add(label);
            var slider = new Slider { Minimum = max == 1 ? 0 : 1, Maximum = max, Value = value, TickFrequency = .05, Height = 22, Margin = new Thickness(0, 1, 0, 1) };
            AutomationProperties.SetName(slider, name); row.Children.Add(slider); crop.Children.Add(row); return slider;
        }
        var zoom = Slider("裁剪缩放", 4, 1); var horizontal = Slider("水平位置", 1, .5); var vertical = Slider("垂直位置", 1, .5);
        var ringRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) }; crop.Children.Add(ringRow);
        var ringLabel = Label("描边颜色"); ringLabel.Width = 82; DockPanel.SetDock(ringLabel, Dock.Left); ringRow.Children.Add(ringLabel);
        var rings = new ComboBox
        {
            ItemsSource = Rings.Select(r => r.Label), SelectedIndex = 0,
            Style = (Style)FindResource("GoldComboBox"), ItemContainerStyle = (Style)FindResource("GoldComboItem")
        };
        AutomationProperties.SetName(rings, "头像描边颜色"); ringRow.Children.Add(rings);
        var status = Label(""); status.Foreground = dim;
        footer.Children.Add(new ScrollViewer
        {
            Content = status, MaxHeight = 42, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var confirm = Button("保存"); confirm.IsEnabled = false; confirm.IsDefault = true;
        confirm.Style = (Style)FindResource("MemberDialogPrimaryButton");
        var cancel = Button("取消"); cancel.IsCancel = true; cancel.Margin = new Thickness(0, 0, 10, 0);
        buttons.Children.Add(cancel); buttons.Children.Add(confirm); footer.Children.Add(buttons);

        ScrollViewer.SetHorizontalScrollBarVisibility(_choices, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_choices, ScrollBarVisibility.Auto);
        _choices.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(WrapPanel)));
        _choices.Foreground = Foreground;
        AutomationProperties.SetName(_choices, "角色头像列表");
        panel.Children.Add(new Border
        {
            Style = (Style)FindResource("MemberDialogCard"), Margin = new Thickness(0), Padding = new Thickness(4),
            Child = _choices
        });
        var all = MemberAvatarCatalog.Choices;
        void SetPreview(ImageSource? image, string ring) {
            _preview.Fill = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            _preview.Stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ring));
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
                var label = Label(option.Name); label.TextAlignment = TextAlignment.Center;
                label.FontSize = 12; label.Margin = new Thickness(0, 3, 0, 0);
                var tile = new StackPanel { Width = 82 };
                tile.Children.Add(photo); tile.Children.Add(label);
                var item = new ListBoxItem { Content = tile, Tag = option, Padding = new Thickness(3, 5, 3, 5) };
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
            var path = chooseImage(this);
            if (path is null) return;
            try {
                var source = MemberAvatarPictures.ReadCustom(path);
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
