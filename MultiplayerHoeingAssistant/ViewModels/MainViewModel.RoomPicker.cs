using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Mistletoe.Shared;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;

namespace MultiplayerHoeingAssistant.ViewModels;

public partial class MainViewModel
{
    private CancellationTokenSource? _roomPickerStop;

    private void StartRoomPickerPipe()
    {
        try
        {
            var pipe = AssistantRoomPickerPipe.CreateServer(AssistantRoomPickerPipe.PipeName(AssistantDataDirectory.Root));
            _roomPickerStop = new CancellationTokenSource();
            _ = ServeRoomPickerAsync(pipe, _roomPickerStop);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AddLog("BGI 无法连接本机房间选择通道，请确认助手仅在本会话启动一次。");
        }
    }

    private async Task ServeRoomPickerAsync(System.IO.Pipes.NamedPipeServerStream pipe, CancellationTokenSource stop)
    {
        using (pipe)
        try
        {
            await AssistantRoomPickerPipe.ServeAsync(pipe, (scope, ct) => Application.Current.Dispatcher
                .InvokeAsync(() => ReadExecutorRoomPickerAsync(scope, ct), DispatcherPriority.Normal, ct).Task.Unwrap(), stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception) when (stop.IsCancellationRequested) { }
        catch (Exception) { AddLog("BGI 房间选择通道已关闭，重新打开助手后可再试。"); }
        finally
        {
            if (ReferenceEquals(_roomPickerStop, stop)) _roomPickerStop = null;
            stop.Dispose();
        }
    }

    private async Task<AssistantRoomPickerPipe.Reply> ReadExecutorRoomPickerAsync(string bgiUserScope, CancellationToken ct)
    {
        using var effect = TryEnterAssistantRoomEffect();
        if (_disposing || effect is null || _config is not { StandaloneMode: false } config)
            return new([], Error: AssistantRoomPickerPipe.Unavailable);
        if (!config.ObserverMode)
        {
            var unavailable = new AssistantRoomPickerPipe.Reply([], Error: AssistantRoomPickerPipe.Unavailable);
            var root = TryResolveBgiUserConfigRoot(config.BgiPath);
            if (root == null || bgiUserScope != AssistantRoomPickerPipe.PathScope(root) || config.ActiveRoomProfile is not { } profile
                || !IsExecutorMode || GetBoundTaskCenterClient() is not { State: BgiExternalLinkState.Ready } client
                || !client.HasCapability("roomSettings.read.v1") || _signalRClient is not { IsControlRoomReady: true } gateway) return unavailable;
            var context = CurrentControlContext();
            var session = client.SessionId;
            var connection = gateway.DesktopControlContext;
            try
            {
                var rules = await ReadRoomRulesAsync(profile, ct);
                if (rules == null || rules.RoomCode != RoomCode || CurrentControlContext() != context || !ReferenceEquals(config, _config)
                    || !ReferenceEquals(config.ActiveRoomProfile, profile) || !ReferenceEquals(client, GetBoundTaskCenterClient())
                    || session != client.SessionId || !ReferenceEquals(gateway, _signalRClient) || !gateway.IsControlRoomReady
                    || connection != gateway.DesktopControlContext || ct.IsCancellationRequested) return unavailable;
                var binding = ReadRoomOrchestrationEdit(profile.Id);
                var groups = RoomOrchestrationBinding.From(binding.Names, binding.Types).Where(b => b.Type == "group").Select(b => b.Name).ToArray();
                return new([], config.ClientInstanceId) { ActiveExecution = new(profile.Name, rules.RoomCode, config.PlayerUid,
                    rules.RoomType, rules.Registration, rules.Revision, groups, rules.Values) };
            }
            catch (Exception) { return unavailable; }
        }

        var room = RoomCode;
        var uid = config.PlayerUid;
        var secret = config.ControlRoomPassword;
        if (string.IsNullOrWhiteSpace(room) || string.IsNullOrWhiteSpace(uid) || string.IsNullOrEmpty(secret)
            || !RoomServerAddress.TryNormalize(config.ServerUrl, out var server))
            return new([], Error: AssistantRoomPickerPipe.Unavailable);

        var read = new RemoteCommand
        {
            Cmd = AssistantRoomPickerPipe.RoomNamesCommand, RoomCode = room, SenderUid = uid,
            Target = config.TeamUids.Prepend(uid).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal).ToList(),
            CommandId = Guid.NewGuid().ToString("N"),
            Params = new() { ["bgiUserScope"] = bgiUserScope }
        };
        const string replyCommand = AssistantRoomPickerPipe.RoomNamesCommand + "_result";
        try
        {
            var executors = await LocalConfigEditChannel.FindAllAsync(read, secret, replyCommand,
                serverUrl: server, cancellationToken: ct);
            if (executors.Count > 1)
                return new([], Error: "同一控制房间有多个匹配的同机执行端，无法确定配置组将由谁执行。请在目标执行端的 BGI 中修改。");
            if (executors.Count != 1 || !StillCurrent()) return new([], Error: AssistantRoomPickerPipe.Unavailable);
            var executor = executors[0];
            read.CommandId = Guid.NewGuid().ToString("N");
            var reply = await LocalConfigEditChannel.SendAsync(executor, read, secret,
                TimeSpan.FromSeconds(2), server, ct);
            var json = GetRemoteParam(reply?.Params, "roomNames");
            if (!StillCurrent() || reply?.Cmd != replyCommand || reply.TargetInstanceId is not { Length: > 0 } instance
                || json is null || JsonSerializer.Deserialize<string[]>(json) is not { } names)
                return new([], Error: AssistantRoomPickerPipe.Unavailable);
            return new(names, $"{executor.ProcessId}:{instance}");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException
            or UnauthorizedAccessException or InvalidOperationException or Win32Exception or JsonException)
        {
            return new([], Error: AssistantRoomPickerPipe.Unavailable);
        }

        bool StillCurrent() => !_disposing && ReferenceEquals(config, _config) && config.ObserverMode && !config.StandaloneMode
            && RoomCode == room && config.PlayerUid == uid && config.ControlRoomPassword == secret
            && RoomServerAddress.Same(config.ServerUrl, server);
    }
}
