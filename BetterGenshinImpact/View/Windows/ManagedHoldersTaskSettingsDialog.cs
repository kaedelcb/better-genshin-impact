using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoOnline;
using BetterGenshinImpact.Helpers.Ui;
using BetterGenshinImpact.Service.I18n;
using DialogText = Wpf.Ui.Controls.TextBlock;
using Input = Wpf.Ui.Controls.TextBox;

namespace BetterGenshinImpact.View.Windows;

internal static class ManagedHoldersTaskSettingsDialog
{
    private sealed record Choice(string Value, string Label);
    private static string T(string text) => I18nService.Instance.Translate(text);

    internal static async Task<Dictionary<string, object?>?> ShowAsync(Dictionary<string, object?>? previous, Window? owner)
    {
        var rooms = await SwitchAssistantRoomTask.ReadRoomChoicesAsync(Environment.GetEnvironmentVariable("NEXUSBGI_DATA_ROOT"),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Global.UserRoot);
        var loadError = ManagedHoldersTask.ParseSettings(previous, out var current);
        var form = new StackPanel { Margin = new Thickness(8, 0, 12, 8) };
        var dialog = new Wpf.Ui.Controls.MessageBox
        {
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Title = T("独立任务设置 · 小号管理"),
            PrimaryButtonText = T("保存"),
            CloseButtonText = T("取消"),
            Width = 480,
            Content = new ScrollViewer
            {
                Content = form,
                MaxHeight = Math.Min(520, SystemParameters.WorkArea.Height * 0.66),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            }
        };

        void Field(string label, Control input)
        {
            var caption = new DialogText { Text = T(label), Margin = new Thickness(0, 12, 0, 4), TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLabeledBy(input, caption);
            form.Children.Add(caption);
            form.Children.Add(input);
        }

        DialogText Hint(string text)
        {
            var hint = new DialogText { Text = T(text), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            hint.SetResourceReference(DialogText.ForegroundProperty, "TextFillColorSecondaryBrush");
            form.Children.Add(hint);
            return hint;
        }

        if (previous is not null && loadError is not null)
            Hint("原设置无效，请重新选择小号管理参数。").SetResourceReference(DialogText.ForegroundProperty, "SystemFillColorCriticalBrush");
        var room = new ComboBox
        {
            IsEditable = true, IsTextSearchEnabled = false,
            ItemsSource = rooms.Names, Text = current?.Room ?? ""
        };
        Field("房间档案名或房号", room);
        Hint(rooms.Error is null ? "留空使用当前控制房。管理其他房间的小号无需切房。"
            : "暂时无法读取档案列表。可手动填写房号或档案名，留空使用当前控制房。");

        var operation = new ComboBox
        {
            ItemsSource = new Choice[]
            {
                new("start", T("启动小号")), new("stop", T("小号下线")),
                new("cancelStart", T("取消启动")), new("cancelStop", T("取消下线"))
            },
            DisplayMemberPath = nameof(Choice.Label), SelectedValuePath = nameof(Choice.Value),
            SelectedValue = current?.Operation
        };
        Field("操作", operation);
        var all = new CheckBox
        {
            Content = T("全部已绑定的小号"), IsChecked = current?.Uids.Length == 0,
            Margin = new Thickness(0, 12, 0, 0)
        };
        form.Children.Add(all);
        var uids = new Input
        {
            Text = current is null ? "" : string.Join(", ", current.Uids),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinLines = 2, MaxLines = 4,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Field("指定小号 UID", uids);
        Hint("可填一个或多个游戏 UID，用逗号、空格或换行分隔。");

        var waitMode = new ComboBox
        {
            ItemsSource = new[] { T("确认受理后继续"), T("等待全部完成"), T("限时等待，到时记录未完成项并继续") },
            SelectedIndex = current?.WaitSeconds switch { -1 => 1, > 0 => 2, _ => 0 }
        };
        Field("等待方式", waitMode);
        var seconds = new Input { Text = current is { WaitSeconds: > 0 } ? current.WaitSeconds.ToString(CultureInfo.InvariantCulture) : "" };
        var limit = new StackPanel();
        var durationLabel = new DialogText { Text = T("等待秒数"), Margin = new Thickness(0, 8, 0, 4) };
        AutomationProperties.SetLabeledBy(seconds, durationLabel);
        limit.Children.Add(durationLabel);
        limit.Children.Add(seconds);
        form.Children.Add(limit);
        var error = Hint("");
        error.SetResourceReference(DialogText.ForegroundProperty, "SystemFillColorCriticalBrush");
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);

        Dictionary<string, object?> draft = previous is null ? new() : new(previous, previous.Comparer);
        void Validate()
        {
            uids.IsEnabled = all.IsChecked != true;
            limit.Visibility = waitMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            var targets = uids.Text.Split([',', '，', '、', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            draft["room"] = room.Text.Trim();
            draft["operation"] = operation.SelectedValue;
            draft["uids"] = all.IsChecked == true ? Array.Empty<string>() : targets;
            var wait = waitMode.SelectedIndex == 1 ? -1 : 0;
            var invalidLimit = waitMode.SelectedIndex == 2 && (!int.TryParse(seconds.Text.Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out wait) || wait <= 0);
            draft["waitSeconds"] = wait;
            var reason = ManagedHoldersTask.ParseSettings(draft, out _)
                ?? (all.IsChecked != true && targets.Length == 0 ? "请填写小号 UID，或勾选全部已绑定的小号。"
                    : invalidLimit ? "请填写正整数秒数。" : null);
            error.Text = reason is null ? "" : T(reason);
            error.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = reason is null;
        }

        room.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Validate()));
        operation.SelectionChanged += (_, _) => Validate();
        all.Checked += (_, _) => Validate();
        all.Unchecked += (_, _) => Validate();
        uids.TextChanged += (_, _) => Validate();
        waitMode.SelectionChanged += (_, _) => Validate();
        seconds.TextChanged += (_, _) => Validate();
        Validate();
        WindowHelper.CenterOnVisibleOwner(dialog);
        if (await dialog.ShowDialogAsync() != Wpf.Ui.Controls.MessageBoxResult.Primary) return null;
        Validate();
        return dialog.IsPrimaryButtonEnabled ? draft : null;
    }
}
