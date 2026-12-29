using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.Views;

public sealed record QuickHoeingConfirmationMember(string Uid, string Name, string Bindings,
    CoordinatedCompletionAction? CompletionAction, string? PurchaseBulkRoute = null, string? PurchaseWaitingTask = null,
    string? PurchaseCompletionDescription = null);

/// <summary>仅选择本次是否复用“绑定”中的动作，不创建或保存另一份动作配置。</summary>
public sealed class QuickHoeingConfirmationWindow : Window
{
    private readonly IReadOnlyDictionary<string, CoordinatedCompletionAction> _displayedActions;
    private readonly Dictionary<string, (TextBlock Binding, TextBlock Bulk, TextBlock Waiting, TextBlock Completion)> _purchaseRows = new(StringComparer.Ordinal);
    public bool Confirmed { get; private set; }
    public bool UseCompletionActions => CompletionOption.IsEnabled && CompletionOption.IsChecked == true;
    public bool UseWaitingTasks => WaitingOption?.IsChecked == true;
    internal IReadOnlyDictionary<string, CoordinatedCompletionAction>? ConfirmedCompletionActions { get; private set; }
    internal CheckBox CompletionOption { get; }
    internal CheckBox? WaitingOption { get; }
    internal Button ConfirmButton { get; }

    public QuickHoeingConfirmationWindow(IReadOnlyList<QuickHoeingConfirmationMember> members,
        bool supportsCompletionChoice, bool isPurchase = false)
    {
        _displayedActions = members.GroupBy(m => m.Uid, StringComparer.Ordinal)
            .Where(g => g.Count() == 1 && g.First().CompletionAction != null)
            .ToDictionary(g => g.Key, g => g.First().CompletionAction!, StringComparer.Ordinal);
        Title = isPurchase ? "确认下发狗粮团购" : "确认下发一键锄地";
        Width = 620;
        ReserveFourMemberHeight(this, isPurchase);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = new FontFamily("HarmonyOS Sans SC, Microsoft YaHei");
        Background = Brush(0x1B, 0x19, 0x43);
        MemberDialogTheme.Apply(this);
        FitToOwnerWorkArea(this);

        var grid = new Grid { Margin = new Thickness(20) };
        foreach (var size in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            grid.RowDefinitions.Add(new RowDefinition { Height = size });
        var heading = Text(isPurchase ? $"确认安排 {members.Count} 个主号执行狗粮团购？每组分配三个占位小号。"
            : $"确认对 {members.Count} 个成员下发「一键锄地」？", 15, Brush(0xE8, 0xC9, 0x6D));
        heading.FontWeight = FontWeights.SemiBold;
        heading.TextAlignment = TextAlignment.Center;
        grid.Children.Add(heading);

        var list = new StackPanel();
        foreach (var member in members)
        {
            var row = new StackPanel { Tag = member.Uid };
            var name = Text(member.Name, 13, Brush(0xF4, 0xF2, 0xFA));
            name.FontWeight = FontWeights.SemiBold;
            row.Children.Add(name);
            if (isPurchase)
            {
                var binding = Text("", 12, Brush(0xB8, 0xB1, 0xD4));
                var bulk = Text("", 12, Brush(0xF4, 0xF2, 0xFA));
                var waiting = Text("", 12, Brush(0xB8, 0xB1, 0xD4));
                var completion = Text("", 12, Brush(0xE8, 0xC9, 0x6D));
                _purchaseRows[member.Uid] = (binding, bulk, waiting, completion);
                foreach (var part in new[] { binding, bulk, waiting, completion }) row.Children.Add(part);
                UpdatePurchaseMember(member);
            }
            else
            {
                row.Children.Add(Text("绑定任务：" + (member.Bindings.Length == 0 ? "未绑定" : member.Bindings), 12, Brush(0xB8, 0xB1, 0xD4)));
                row.Children.Add(Text("锄地后动作：" + (member.CompletionAction?.Description ?? "尚未上报（需更新该成员助手）"),
                    12, Brush(0xE8, 0xC9, 0x6D)));
            }
            list.Children.Add(new Border
            {
                Child = row, Style = (Style)FindResource("MemberDialogCard")
            });
        }
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 12, 0, 8) };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);

        if (isPurchase)
        {
            var options = new StackPanel();
            CheckBox Choice(string label) => new()
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                IsChecked = false, Foreground = Brush(0xF4, 0xF2, 0xFA), FontSize = 13, Margin = new Thickness(0, 6, 0, 4)
            };
            WaitingOption = Choice("执行各主号在“绑定”中设置的等待期间任务");
            CompletionOption = Choice("执行各参与成员在“绑定”中设置的完成后动作");
            options.Children.Add(WaitingOption);
            options.Children.Add(CompletionOption);
            options.Children.Add(Text("等待不勾选：不额外启动任务；已有任务继续。完成后不勾选：本次团购结束后停止；占位小号按最后实际开轮的选择处理。",
                12, Brush(0xB8, 0xB1, 0xD4)));
            options.Children.Add(Text("今日批发收尾标记仅供参考，不影响人工团购。本次选项不修改原绑定。", 12, Brush(0xB8, 0xB1, 0xD4)));
            Grid.SetRow(options, 2);
            grid.Children.Add(options);
        }
        else
        {
            var options = new CompletionActionChoicePanel(supportsCompletionChoice,
                members.Select(m => _displayedActions.GetValueOrDefault(m.Uid)).ToArray());
            CompletionOption = options.CompletionOption;
            Grid.SetRow(options, 2);
            grid.Children.Add(options);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "取消", Width = 90, Height = 32, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        ConfirmButton = new Button { Content = "确认下发", Width = 100, Height = 32, IsDefault = true,
            Style = (Style)FindResource("MemberDialogPrimaryButton") };
        ConfirmButton.Click += (_, _) =>
        {
            ConfirmedCompletionActions = !isPurchase && UseCompletionActions ? _displayedActions : null;
            Confirmed = true;
            DialogResult = true;
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ConfirmButton);
        Grid.SetRow(buttons, 3);
        grid.Children.Add(buttons);
        Content = grid;
    }

    internal void UpdatePurchaseMember(QuickHoeingConfirmationMember member)
    {
        if (!_purchaseRows.TryGetValue(member.Uid, out var row)) return;
        row.Binding.Text = "绑定团购组：" + (member.Bindings.Length == 0 ? "未绑定" : member.Bindings);
        row.Bulk.Text = "今日批发：" + (member.PurchaseBulkRoute ?? "无法判定");
        row.Waiting.Text = "等待期间任务：" + (member.PurchaseWaitingTask ?? "尚未上报");
        row.Completion.Text = "完成后动作：" + (member.PurchaseCompletionDescription ?? ArtifactsPurchaseBinding.CompletionDescription(member.CompletionAction));
    }

    // 所有按成员列出任务的快捷确认窗至少按四名成员预留高度，长内容仍可继续增长。
    internal static void ReserveFourMemberHeight(Window window, bool isPurchase = false)
    {
        var preferredHeight = isPurchase ? 740d : 630d;
        window.MaxHeight = Math.Min(isPurchase ? 760 : 690, Math.Max(240, SystemParameters.WorkArea.Height - 24));
        window.MinHeight = Math.Min(preferredHeight, window.MaxHeight);
        window.SizeToContent = SizeToContent.Height;
    }

    // Both manual confirmation dialogs keep their content scrollable and buttons visible on the owner's screen.
    internal static void FitToOwnerWorkArea(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            if (window.WindowStartupLocation != WindowStartupLocation.CenterOwner
                || Helpers.DpiAwarenessController.GetLogicalWorkAreaRect(window, window.Owner) is not { } work) return;
            const double margin = 12;
            window.MaxWidth = Math.Min(window.MaxWidth, Math.Max(280, work.Width - margin * 2));
            window.MinWidth = Math.Min(window.MinWidth, window.MaxWidth);
            window.Width = Math.Min(window.Width, window.MaxWidth);
            var availableHeight = Math.Max(240, work.Height - margin * 2);
            if (window.SizeToContent == SizeToContent.Height)
            {
                window.MaxHeight = Math.Min(window.MaxHeight, availableHeight);
                window.MinHeight = Math.Min(window.MinHeight, window.MaxHeight);
                // 自适应窗口先由 WPF 按属主居中，最终内容渲染后再用实测高度定位。
                // 使用 MaxHeight 提前定位会让很矮的确认框停在屏幕顶端。
                window.ContentRendered += (_, _) =>
                    Helpers.DpiAwarenessController.PlaceWithinWorkArea(window, work, window.ActualHeight, margin);
                window.SizeChanged += (_, e) =>
                {
                    if (window.IsLoaded && e.HeightChanged && window.Top + window.ActualHeight > work.Bottom - margin)
                        Helpers.DpiAwarenessController.PlaceWithinWorkArea(window, work, window.ActualHeight, margin);
                };
            }
            else
            {
                window.MaxHeight = availableHeight;
                window.MinHeight = Math.Min(window.MinHeight, window.MaxHeight);
                window.Height = Math.Min(window.Height, window.MaxHeight);
                Helpers.DpiAwarenessController.PlaceWithinWorkArea(window, work, window.Height, margin);
            }
        };
    }

    private static SolidColorBrush Brush(byte r, byte g, byte b) => new(Color.FromRgb(r, g, b));
    private static TextBlock Text(string value, double size, Brush color) => new()
    {
        Text = value, FontSize = size, Foreground = color, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 0)
    };
}
