using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using BetterGenshinImpact.Core.Monitor;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.Instance.MessageHandlers;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Instance;

public class InstanceIpcProtocolTests
{
    [Fact]
    public void AssistantVisibilityPreservesNormalStartupAndTaskArguments()
    {
        string[] plain = ["BetterGI.exe", "--assistant-hidden=123"];
        Assert.Single(CommandLineOptions.WithoutAssistantOption(plain, out var pid));
        Assert.Equal(123, pid);
        Assert.Equal(CommandLineAction.None, CommandLineOptions.Parse(plain).Action);
        var groups = CommandLineOptions.Parse([.. plain, "--startGroups", "第一组", "--assistant-hidden=456"]);
        Assert.Equal(123, groups.AssistantProcessId);
        Assert.Equal(CommandLineAction.StartGroups, groups.Action);
        Assert.Equal(new[] { "第一组", "--assistant-hidden=456" }, groups.GroupNames);
        var restart = CommandLineOptions.Parse([.. plain, "--TaskProgress", "续跑", "--restart-from-pid", "99"]);
        Assert.Equal(CommandLineAction.TaskProgress, restart.Action);
        Assert.Equal(99, restart.RestartFromProcessId);
        Assert.Equal("续跑", Assert.Single(restart.GroupNames));
        Assert.Equal(CommandLineAction.StartOneDragon, CommandLineOptions.Parse([.. plain, "startOneDragon", "配置"]).Action);
        Assert.Null(CommandLineOptions.Parse(["BetterGI.exe", "--assistant-hidden=0"]).AssistantProcessId);
    }

    [Fact]
    public void CommandLineParser_ShouldSeparateInstanceMetadataAndActivation()
    {
        var options = CommandLineOptions.Parse(
        [
            "BetterGI.exe",
            "--instance",
            "childSession",
            "--restart-from-pid",
            "1234",
            "bettergi://start"
        ]);

        Assert.Equal(BetterGiInstanceType.ChildSession, options.InstanceType);
        Assert.True(options.HasExplicitInstanceType);
        Assert.Equal(1234, options.RestartFromProcessId);
        Assert.Equal(CommandLineAction.Start, options.Action);
    }

    [Fact]
    public void CommandLineParser_ShouldRecognizeWebViewWithoutTaskArguments()
    {
        var options = CommandLineOptions.Parse(
        [
            "BetterGI.exe",
            "--instance",
            "webview"
        ]);

        Assert.Equal(BetterGiInstanceType.WebView, options.InstanceType);
        Assert.True(options.HasExplicitInstanceType);
        Assert.Equal(CommandLineAction.None, options.Action);
    }

    [Fact]
    public void CommandLineParser_ShouldTolerateInvalidInstanceMetadata()
    {
        var options = CommandLineOptions.Parse(
        [
            "BetterGI.exe",
            "--instance",
            "unsupported",
            "--restart-from-pid",
            "invalid-process-id"
        ]);

        Assert.Equal(BetterGiInstanceType.Primary, options.InstanceType);
        Assert.False(options.HasExplicitInstanceType);
        Assert.Null(options.RestartFromProcessId);
        Assert.Equal(CommandLineAction.None, options.Action);
    }

    [Fact]
    public void CommandLineParser_ShouldRecognizeExplicitPrimaryInstance()
    {
        var options = CommandLineOptions.Parse(
        [
            "BetterGI.exe",
            "--instance",
            "primary"
        ]);

        Assert.Equal(BetterGiInstanceType.Primary, options.InstanceType);
        Assert.False(options.HasExplicitInstanceType);
        Assert.Equal(CommandLineAction.None, options.Action);
    }

    [Theory]
    [InlineData("startContinuousOneDragon")]
    [InlineData("--startContinuousOneDragon")]
    [InlineData("STARTCONTINUOUSONEDRAGON")]
    [InlineData("--STARTCONTINUOUSONEDRAGON")]
    public void CommandLineParser_ShouldRecognizeContinuousOneDragonCompatibilityCommand(string command)
    {
        var options = CommandLineOptions.Parse(
        [
            "BetterGI.exe",
            command,
            "日常计划"
        ]);

        Assert.Equal(CommandLineAction.StartContinuousOneDragon, options.Action);
        Assert.Equal("日常计划", options.ContinuousPlanName);
        Assert.True(options.ShouldDeferGameStart);
    }

    [Theory]
    [InlineData("startContinuousOneDragon")]
    [InlineData("--startContinuousOneDragon")]
    public void CommandLineParser_ShouldAllowUnnamedContinuousOneDragonCompatibilityCommand(string command)
    {
        var options = CommandLineOptions.Parse(["BetterGI.exe", command]);

        Assert.Equal(CommandLineAction.StartContinuousOneDragon, options.Action);
        Assert.Null(options.ContinuousPlanName);
    }

    [Theory]
    [InlineData("startContinuousOneDragon", true)]
    [InlineData("--startContinuousOneDragon", true)]
    [InlineData("--STARTCONTINUOUSONEDRAGON", true)]
    [InlineData("startOneDragon", false)]
    [InlineData("--startOneDragon", false)]
    [InlineData("start", false)]
    [InlineData("--startGroups", false)]
    [InlineData("--TaskProgress", false)]
    [InlineData("--startContinuousOneDragon-extra", false)]
    public void ColdStartContinuousCommand_ShouldRecognizeOnlySupportedAliases(string command, bool expected)
    {
        // 冷启动宿主与解析器共用这个判定，避免冷启动只打开主页、热启动却能执行。
        Assert.Equal(expected, CommandLineOptions.IsContinuousOneDragonCommand(command));
    }

    [Theory]
    [InlineData("startContinuousOneDragon")]
    [InlineData("--startContinuousOneDragon")]
    public async Task ForwardedActivation_ShouldPreserveContinuousPlanAndInstanceMetadata(string command)
    {
        var request = InstanceIpcEnvelope.Request(InstanceOperations.ActivationDispatch, new ActivationDispatchRequest
        {
            Arguments = new[] { "BetterGI.exe", "--instance", "webview", "--instance-name", "测试窗口", command, "日常 计划" }
        });
        await using var stream = new MemoryStream();
        await InstanceIpcProtocol.WriteJsonAsync(stream, request, CancellationToken.None);
        stream.Position = 0;
        var frame = await InstanceIpcProtocol.ReadFrameAsync(stream, CancellationToken.None);
        var forwarded = InstanceIpcProtocol.ReadJson(frame!.Value);
        var args = forwarded.Data!.ToObject<ActivationDispatchRequest>(InstanceIpcProtocol.Serializer)!.Arguments;

        var options = CommandLineOptions.Parse(args);

        Assert.Equal(InstanceOperations.ActivationDispatch, forwarded.Operation);
        Assert.Equal(CommandLineAction.StartContinuousOneDragon, options.Action);
        Assert.Equal("日常 计划", options.ContinuousPlanName);
        Assert.Equal(BetterGiInstanceType.WebView, options.InstanceType);
        Assert.Equal("测试窗口", options.InstanceName);
        Assert.True(options.ShouldDeferGameStart);
    }

    [Theory]
    [InlineData("startOneDragon", CommandLineAction.StartOneDragon)]
    [InlineData("--startOneDragon", CommandLineAction.StartOneDragon)]
    [InlineData("start", CommandLineAction.Start)]
    [InlineData("--startGroups", CommandLineAction.StartGroups)]
    [InlineData("--TaskProgress", CommandLineAction.TaskProgress)]
    public void CommandLineParser_ShouldPreserveOtherActivationCommands(string command, CommandLineAction expected)
    {
        var options = CommandLineOptions.Parse(["BetterGI.exe", command, "测试配置"]);

        Assert.Equal(expected, options.Action);
        Assert.Null(options.ContinuousPlanName);
        if (expected == CommandLineAction.StartOneDragon)
            Assert.Equal("测试配置", options.OneDragonConfigName);
        if (expected is CommandLineAction.StartGroups or CommandLineAction.TaskProgress)
            Assert.Equal(new[] { "测试配置" }, options.GroupNames);
    }

    [Fact]
    public void RootPipeName_ShouldBeStableForWindowsUser()
    {
        const string userSid = "S-1-5-21-1000-2000-3000-4000";

        var pipeName = InstancePipeNames.ForUserSid(userSid);

        Assert.Equal($"BetterGI.v2.user-{userSid}.root", pipeName);
    }

    [Fact]
    public async Task Server_ShouldDeriveClientProcessAndSessionFromPipe()
    {
        var pipeName = $"BetterGI.UnitTest.{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        await using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        var waitForConnection = server.WaitForConnectionAsync();
        await client.ConnectAsync();
        await waitForConnection;

        var result = InstancePipePeerInfo.TryGetClientProcessAndSession(
            server.SafePipeHandle,
            out var processId,
            out var sessionId);

        Assert.True(result);
        Assert.Equal(Environment.ProcessId, processId);
        Assert.Equal(Process.GetCurrentProcess().SessionId, sessionId);
    }

    [Fact]
    public async Task JsonFrame_ShouldRoundTrip()
    {
        var request = InstanceIpcEnvelope.Request(InstanceOperations.Ping);
        await using var stream = new MemoryStream();

        await InstanceIpcProtocol.WriteJsonAsync(stream, request, CancellationToken.None);
        stream.Position = 0;
        var frame = await InstanceIpcProtocol.ReadFrameAsync(stream, CancellationToken.None);
        var result = InstanceIpcProtocol.ReadJson(frame!.Value);

        Assert.Equal(InstanceIpcProtocol.Version, result.Version);
        Assert.Equal(request.RequestId, result.RequestId);
        Assert.Equal(InstanceOperations.Ping, result.Operation);
        Assert.Null(result.ErrorCode);
    }

    [Fact]
    public async Task RelativeMouseBatch_ShouldRoundTripSignedDeltasAndTimestamps()
    {
        var timestamp = new DateTime(638900000000000000, DateTimeKind.Utc);
        RelativeMouseSample[] samples =
        [
            new(-12, 8, timestamp),
            new(3, -5, timestamp.AddTicks(320))
        ];
        await using var stream = new MemoryStream();

        await InstanceIpcProtocol.WriteRelativeMouseBatchAsync(
            stream,
            42,
            samples,
            CancellationToken.None);
        stream.Position = 0;
        var frame = await InstanceIpcProtocol.ReadFrameAsync(stream, CancellationToken.None);
        var result = InstanceIpcProtocol.ReadRelativeMouseBatch(frame!.Value);

        Assert.Equal(42UL, result.FirstSequence);
        Assert.Equal(samples, result.Samples);
    }

    [Theory]
    [InlineData(long.MaxValue, 1)]
    [InlineData(3155378975999999999L, 1)]
    [InlineData(0L, -1)]
    public void RelativeMouseBatch_ShouldRejectInvalidTimestamp(
        long baseTicks,
        int offsetMicroseconds)
    {
        var payload = new byte[30];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, 1);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(10), baseTicks);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(26), offsetMicroseconds);
        var frame = new InstanceIpcFrame(
            InstanceIpcPayloadType.RelativeMouseBatch,
            payload);

        Assert.Throws<InvalidDataException>(
            () => InstanceIpcProtocol.ReadRelativeMouseBatch(frame));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RelativeMouseResult_ShouldRoundTripHandledState(bool handled)
    {
        var expected = new RelativeMouseResult(57, handled);
        await using var stream = new MemoryStream();

        await InstanceIpcProtocol.WriteRelativeMouseResultAsync(
            stream,
            expected,
            CancellationToken.None);
        stream.Position = 0;
        var frame = await InstanceIpcProtocol.ReadFrameAsync(stream, CancellationToken.None);
        var result = InstanceIpcProtocol.ReadRelativeMouseResult(frame!.Value);

        Assert.Equal(expected, result);
    }

    /// <summary>
    /// GetStringOrNull 归一化：客户端显式发 "key":null 时 JObject["key"] 是 JValue(Null)，
    /// 直接 ?.ToString() 会得到 ""——必须归一化为 C# null，否则 task.start 的
    /// groupName 被 "" 短路（队列日志 name=""、generation 幂等去重误判）。
    /// </summary>
    [Fact]
    public void GetStringOrNull_ShouldNormalizeJsonNullAndEmptyToNull()
    {
        var data = Newtonsoft.Json.Linq.JObject.Parse("""
            {
                "explicitNull": null,
                "empty": "",
                "whitespace": "   ",
                "normal": "联机锄地"
            }
            """);

        Assert.Null(InstanceIpcProtocol.GetStringOrNull(data, "explicitNull"));
        Assert.Null(InstanceIpcProtocol.GetStringOrNull(data, "empty"));
        Assert.Null(InstanceIpcProtocol.GetStringOrNull(data, "whitespace"));
        Assert.Null(InstanceIpcProtocol.GetStringOrNull(data, "missing"));
        Assert.Null(InstanceIpcProtocol.GetStringOrNull(null, "normal"));
        Assert.Equal("联机锄地", InstanceIpcProtocol.GetStringOrNull(data, "normal"));
    }
}
