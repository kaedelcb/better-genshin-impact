using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.Service.Execution;
using Mistletoe.Shared;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Service.ExternalInterface;

internal static partial class RoomExecutionSettings
{
    // 不从磁盘上的助手镜像推断本房身份。原任务编辑器仅在实时连接确认后显示个人覆盖。
    private static async Task<AssistantRoomPickerPipe.ExecutionRoom?> BoundRoomAsync(ScriptGroupProject project, string type)
    {
        if (!OverridesEnabled) return null;
        var root = Environment.GetEnvironmentVariable("NEXUSBGI_DATA_ROOT");
        if (string.IsNullOrEmpty(root)) root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NexusBGI");
        var reply = await AssistantRoomPickerPipe.ReadAsync(AssistantRoomPickerPipe.PipeName(root), AssistantRoomPickerPipe.PathScope(Global.UserRoot));
        if (reply.Error != null || reply.ActiveExecution is not { } room || room.Type != type && !(type == "hoeing" && room.Type == "chuansan") || project.GroupInfo is not { } group
            || !room.Groups.Contains(group.Name) || room.Rules == null || string.IsNullOrEmpty(room.Code) || string.IsNullOrEmpty(room.Revision)
            || project.Status != "Enabled" || project.RunNum <= 0 || group.Projects.Count(p => p.Type == "SoloTask" && Relevant(type, p.Name)
                && p.Status == "Enabled" && p.RunNum > 0) != 1) return null;
        return room;
    }

    internal static FrameworkElement NativeRoomPanel(ScriptGroupProject project, string type)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var entries = new StackPanel();
        var expand = new Expander { Header = "本房个人设置", Content = entries };
        panel.Children.Add(status);
        panel.Children.Add(expand);
        panel.Visibility = Visibility.Collapsed;
        var generation = 0;
        async Task LoadAsync()
        {
            var id = ++generation;
            try
            {
                var room = await BoundRoomAsync(project, type);
                if (id != generation || room == null || TaskIdentity(project) is not { } identity) return;
                var group = project.GroupInfo!.Name;
                var user = Global.UserRoot;
                var profile = ReadPersonal(user, room.Registration, room.Uid, room.Type, group, identity);
                var baseValues = type == "purchase" ? PurchaseValues(project.SoloTaskSettingsObject) : HoeingValues(project.SoloTaskSettingsObject);
                var changes = new JObject();
                panel.Visibility = Visibility.Visible;
                status.Text = $"{room.Name} · {room.Code} · {room.Uid} · 下一次任务使用";
                entries.Children.Clear();
                foreach (var rule in RoomExecutionRules.For(room.Type).Where(f => room.Rules.ContainsKey(f.Key)))
                    entries.Children.Add(new TextBlock { Text = $"房间统一 · {rule.Label}：{room.Rules[rule.Key]}", TextWrapping = TextWrapping.Wrap });
                foreach (var field in PersonalFields(room.Type))
                {
                    var inherited = baseValues.GetValueOrDefault(field.Label) ?? "未单独设置";
                    var saved = profile.Values.GetValueOrDefault(field.Key);
                    entries.Children.Add(new TextBlock { Text = $"{field.Label} · 原任务：{inherited} · 本房：{saved ?? "继承"}", TextWrapping = TextWrapping.Wrap });
                    void Track(string? value)
                    {
                        if (value == saved) changes.Remove(field.Label);
                        else changes[field.Label] = value == null ? JValue.CreateNull() : new JValue(value);
                    }
                    var choices = field.Flag ? Switch : field.Choices;
                    if (choices != null)
                    {
                        var choice = new ComboBox { ItemsSource = choices.Prepend("继承"), SelectedItem = saved ?? "继承" };
                        choice.SelectionChanged += (_, _) => { if (choice.SelectedItem is string value) Track(value == "继承" ? null : value); };
                        entries.Children.Add(choice);
                    }
                    else
                    {
                        var input = new TextBox { Text = saved ?? "" };
                        input.TextChanged += (_, _) => Track(input.Text);
                        var reset = new Button { Content = "恢复继承" };
                        reset.Click += (_, _) => { input.Text = ""; Track(null); input.ToolTip = "继承"; };
                        var row = new DockPanel();
                        DockPanel.SetDock(reset, Dock.Right);
                        row.Children.Add(reset);
                        row.Children.Add(input);
                        entries.Children.Add(row);
                    }
                }
                var save = new Button { Content = "仅保存本房个人设置", IsEnabled = WritesEnabled };
                entries.Children.Add(save);
                save.Click += async (_, _) =>
                {
                    if (changes.Count == 0) { status.Text = "本房个人设置没有变化"; return; }
                    entries.IsEnabled = false;
                    try
                    {
                        var current = await BoundRoomAsync(project, type);
                        if (id != generation || current == null || current.Registration != room.Registration || current.Uid != room.Uid
                            || current.Revision != room.Revision || user != Global.UserRoot || TaskIdentity(project) != identity || project.GroupInfo?.Name != group
                            || !panel.IsLoaded || !PreemptionGate.Authorize(null)) throw new InvalidOperationException("房间或任务已变化，请重新打开");
                        var snapshot = await TaskConfigurationContract.Default.ReadAsync(group, false);
                        if (TaskIdentity(type, snapshot) != identity || id != generation || !panel.IsLoaded || !PreemptionGate.Authorize(null))
                            throw new InvalidOperationException("配置组已变化，请重新打开");
                        SavePersonal(user, profile, changes, Guid.NewGuid().ToString("N"), () => WritesEnabled && panel.IsLoaded && id == generation && PreemptionGate.Authorize(null));
                        NotifyChanged();
                        await LoadAsync();
                        status.Text = $"{room.Name} · 本房个人设置已保存，原任务仍需单独保存";
                    }
                    catch (Exception ex) { status.Text = ex is InvalidDataException ? ex.Message : "未确认保存，请重新打开并核对本房设置"; }
                    finally { entries.IsEnabled = true; }
                };
            }
            catch (Exception) { if (generation == id) status.Text = "暂时无法读取本房个人设置"; }
        }
        panel.Loaded += async (_, _) => await LoadAsync();
        panel.Unloaded += (_, _) => generation++;
        return panel;
    }
}
