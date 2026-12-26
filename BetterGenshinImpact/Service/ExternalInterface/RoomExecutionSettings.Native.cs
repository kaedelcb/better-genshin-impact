using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using Mistletoe.Shared;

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
        panel.Visibility = Visibility.Collapsed;
        var generation = 0;
        async Task LoadAsync()
        {
            var id = ++generation;
            panel.Children.Clear();
            panel.Visibility = Visibility.Collapsed;
            try
            {
                var room = await BoundRoomAsync(project, type);
                if (id != generation || room == null || TaskIdentity(project) is not { } identity) return;
                var profile = ReadPersonal(Global.UserRoot, room.Registration, room.Uid, room.Type, project.GroupInfo!.Name, identity);
                if (profile.Values.Count == 0 && room.Rules!.Count == 0) return;
                panel.Visibility = Visibility.Visible;
                panel.Children.Add(new TextBlock { Text = $"{room.Name} · {room.Code} · 以下设置优先于原配置，可在助手中解除", TextWrapping = TextWrapping.Wrap });
                foreach (var rule in RoomExecutionRules.For(room.Type).Where(f => room.Rules!.ContainsKey(f.Key)))
                    panel.Children.Add(new TextBlock { Text = $"房间统一 · {rule.Label}：{room.Rules![rule.Key]}", TextWrapping = TextWrapping.Wrap });
                foreach (var field in PersonalFields(room.Type).Where(f => profile.Values.ContainsKey(f.Key)))
                    panel.Children.Add(new TextBlock { Text = $"旧设置 · {field.Label}：{profile.Values[field.Key]}", TextWrapping = TextWrapping.Wrap });
            }
            catch (Exception)
            {
                if (id != generation) return;
                panel.Visibility = Visibility.Visible;
                panel.Children.Add(new TextBlock { Text = "暂时无法核对房间设置" });
            }
        }
        panel.Loaded += async (_, _) => await LoadAsync();
        panel.Unloaded += (_, _) => generation++;
        return panel;
    }
}
