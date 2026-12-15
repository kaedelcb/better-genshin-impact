using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.ViewModels;

namespace MultiplayerHoeingAssistant.Views;

public partial class QuickStartControl : UserControl
{
    public QuickStartControl()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Editor.IsOpen = false;
        IsVisibleChanged += (_, _) => { if (!IsVisible) Editor.IsOpen = false; };
        Plans.SelectionChanged += (_, _) => Error.Visibility = Visibility.Collapsed;
    }

    private QuickStartSettings? _openedSettings;

    private async void SwitchClick(object sender, RoutedEventArgs e)
    {
        // 首次开启需先确认计划，取消浮层不会留下半套设置。
        Switch.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
        if (DataContext is not MistletoeViewModel vm) return;
        if (!vm.QuickStart.Enabled) { ConfigureClick(sender, e); return; }
        Editor.IsOpen = false;
        var settings = vm.QuickStart;
        if (await vm.SaveQuickStartAsync(settings, settings with { Enabled = false }) is { } error)
            vm.QuickStartFeedback(error, true);
        else vm.QuickStartFeedback("已关闭快速启动，已运行的任务不受影响。点击设置计划表和执行时间。");
    }

    private void ConfigureClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MistletoeViewModel { CanEditQuickStart: true, CanShowTaskCenter: true } vm) return;
        var settings = _openedSettings = vm.QuickStart;
        var choices = vm.TaskCenter.BasicFlows.Where(item => item.CanStart).ToList();
        Plans.ItemsSource = choices;
        Plans.SelectedValue = string.IsNullOrEmpty(settings.WorkflowId) ? vm.TaskCenter.SelectedWorkflowId : settings.WorkflowId;
        if (string.IsNullOrEmpty(settings.WorkflowId) && Plans.SelectedItem == null && choices.Count == 1) Plans.SelectedIndex = 0;
        FromTime.Value = settings.Start;
        UntilTime.Value = settings.End;
        AtTime.Value = settings.TriggerTime;
        Daily.IsChecked = settings.RepeatDaily;
        Limited.IsChecked = settings.LimitWindow;
        Immediate.IsChecked = !settings.Scheduled;
        Scheduled.IsChecked = settings.Scheduled;
        Save.Content = settings.Enabled ? "保存" : "保存并开启";
        EffectHint.Text = vm.HasPendingQuickStart ? "修改会取消本次等待，下次启动生效。" : "下次启动助手时生效";
        ModeChanged(this, EventArgs.Empty);
        if (choices.Count == 0) ShowError("没有可用的计划表，请先在左侧新建计划表。");
        else if (Plans.SelectedItem == null && !string.IsNullOrEmpty(settings.WorkflowId)) ShowError("原计划表已不可用，请重新选择。");
        Save.IsEnabled = choices.Count > 0;
        Editor.IsOpen = true;
        Plans.Focus();
    }

    private void ModeChanged(object? sender, EventArgs e)
    {
        var scheduled = Scheduled.IsChecked == true;
        var limited = Limited.IsChecked == true;
        ScheduledOptions.Visibility = scheduled ? Visibility.Visible : Visibility.Collapsed;
        ImmediateOptions.Visibility = scheduled ? Visibility.Collapsed : Visibility.Visible;
        WindowTimes.Visibility = limited ? Visibility.Visible : Visibility.Collapsed;
        Error.Visibility = Visibility.Collapsed;
        Explanation.Text = scheduled
            ? Daily.IsChecked == true ? "助手运行期间，每天到点执行一次。" : "保持助手运行，到点执行一次。今天已过点则等到明天。"
            : !limited ? "每次打开助手，立即执行所选计划表一次。"
            : FromTime.Value == UntilTime.Value ? "起止时间不能相同。全天执行请取消「仅限时段」。"
            : (string.CompareOrdinal(FromTime.Value, UntilTime.Value) > 0 ? "跨午夜。" : "")
                + "仅在时段内打开助手才立即执行，时段外不执行、不等待。";
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (!Editor.IsOpen || _openedSettings is not { } expected || DataContext is not MistletoeViewModel vm) return;
        var settings = new QuickStartSettings
        {
            Enabled = true, WorkflowId = Plans.SelectedValue as string ?? "",
            Scheduled = Scheduled.IsChecked == true, TriggerTime = AtTime.Value, RepeatDaily = Daily.IsChecked == true,
            LimitWindow = Limited.IsChecked == true, Start = FromTime.Value, End = UntilTime.Value
        };
        if (settings.Validate() is { } error) { ShowError(error); return; }
        var plan = vm.TaskCenter.BasicFlows.FirstOrDefault(item => item.CanStart && item.WorkflowId == settings.WorkflowId);
        if (plan == null) { ShowError("计划表已不可用，请重新打开快速启动选择。"); return; }
        var failure = await vm.SaveQuickStartAsync(expected, settings);
        if (failure != null)
        {
            if (DataContext == vm && Editor.IsOpen) ShowError(failure);
            else vm.QuickStartFeedback(failure, true);
            return;
        }
        if (DataContext == vm) Editor.IsOpen = false;
        vm.QuickStartFeedback($"已保存「{plan.ChoiceLabel}」· {vm.QuickStartSummary}，下次启动助手时生效。");
    }

    private void ShowError(string message)
    {
        Error.Text = message;
        Error.Visibility = Visibility.Visible;
    }

    private void CancelClick(object sender, RoutedEventArgs e) => Editor.IsOpen = false;

    private void EditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Plans.IsDropDownOpen) return;
        Editor.IsOpen = false;
        Configure.Focus();
        e.Handled = true;
    }
}
