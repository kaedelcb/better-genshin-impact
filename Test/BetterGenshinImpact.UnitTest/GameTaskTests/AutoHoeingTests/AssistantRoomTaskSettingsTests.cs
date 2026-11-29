using BetterGenshinImpact.GameTask.AutoOnline;
using MultiplayerHoeingAssistant.Models;
using System.Text.Json;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

public sealed class AssistantRoomTaskSettingsTests
{
    [Fact]
    public async Task ReadsSavedNamesFromTheChosenAssistantRoot()
    {
        var fixture = Directory.CreateTempSubdirectory("bgi-room-choices-");
        try
        {
            var roamingRoot = Directory.CreateDirectory(Path.Combine(fixture.FullName, "NexusBGI"));
            var explicitRoot = Directory.CreateDirectory(Path.Combine(fixture.FullName, "explicit"));
            var config = new AssistConfig
            {
                RoomProfiles =
                [
                    new() { Id = "a", Name = "周末房间", RoomCode = "G12345", Password = "test-password" },
                    new() { Id = "b", Name = "平日房间", RoomCode = "G12345", ServerUrl = "https://other.example.test" },
                    new() { Id = "c", Name = "重复 C", RoomCode = "AAAABC" },
                    new() { Id = "d", Name = "重复 c", RoomCode = "AAAABD" },
                    new() { Id = "draft", Name = "待补房号" }
                ]
            };
            File.WriteAllText(Path.Combine(roamingRoot.FullName, "assistant-config.json"), JsonSerializer.Serialize(config));
            Assert.Equal(["周末房间", "平日房间"], (await SwitchAssistantRoomTask.ReadRoomChoicesAsync(null, fixture.FullName, fixture.FullName,
                (_, _) => throw new InvalidOperationException("执行端本机选房不应请求监控端通道"))).Names);
            Assert.Empty((await SwitchAssistantRoomTask.ReadRoomChoicesAsync(explicitRoot.FullName, fixture.FullName, fixture.FullName)).Names);
            Assert.Empty((await SwitchAssistantRoomTask.ReadRoomChoicesAsync("relative", fixture.FullName, fixture.FullName)).Names);
            File.WriteAllText(Path.Combine(explicitRoot.FullName, "assistant-config.json"), "{ invalid json");
            Assert.Empty((await SwitchAssistantRoomTask.ReadRoomChoicesAsync(explicitRoot.FullName, fixture.FullName, fixture.FullName)).Names);
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("executor", null)]
    [InlineData(null, "无可确认的执行端")]
    [InlineData(null, null)]
    public async Task ObserverUsesOnlyConfirmedExecutorNames(string? source, string? error)
    {
        var fixture = Directory.CreateTempSubdirectory("bgi-monitor-room-choices-");
        try
        {
            var config = new AssistConfig
            {
                ObserverMode = true,
                RoomProfiles = [new() { Id = "a", Name = "监控端档案", RoomCode = "G12345" }]
            };
            File.WriteAllText(Path.Combine(fixture.FullName, "assistant-config.json"), JsonSerializer.Serialize(config));
            var requestCount = 0;
            var reply = await SwitchAssistantRoomTask.ReadRoomChoicesAsync(fixture.FullName, fixture.FullName, fixture.FullName, (pipe, scope) =>
            {
                Assert.StartsWith("BetterGI.Assistant.RoomPicker.v1.s", pipe);
                Assert.Equal(64, scope.Length);
                requestCount++;
                return Task.FromResult(new Mistletoe.Shared.AssistantRoomPickerPipe.Reply(
                    error is null ? ["执行端档案"] : [], source, error));
            });
            Assert.Equal(1, requestCount);
            Assert.DoesNotContain("监控端档案", reply.Names);
            if (source is not null)
            {
                Assert.Equal(["执行端档案"], reply.Names);
                Assert.Equal("executor", reply.SourceId);
                Assert.Null(reply.Error);
            }
            else
            {
                Assert.Empty(reply.Names);
                Assert.NotNull(reply.Error);
            }
        }
        finally { fixture.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"targetRoomName\":\"\"}", false)]
    [InlineData("{\"targetRoomName\":\"  周末房间  \"}", true)]
    public void OnlineTaskDistinguishesCurrentRoomFromExplicitTarget(string json, bool targeted)
    {
        var settings = JsonSerializer.Deserialize<Dictionary<string, object?>>(json);
        Assert.Equal(targeted, NotifyOnlineTask.HasTargetRoom(settings));
        Assert.Contains(BetterGenshinImpact.GameTask.SoloTaskRegistry.GetSettingItems(NotifyOnlineTask.TaskName),
            item => item.Name == SwitchAssistantRoomTask.TargetRoomName);
    }

    [Fact]
    public void ReadsPreviouslySavedTaskTarget()
    {
        var settings = JsonSerializer.Deserialize<Dictionary<string, object?>>("""{"targetRoomName":"  周末房间  "}""");
        Assert.Equal("周末房间", SwitchAssistantRoomTask.ReadTargetRoomName(settings));
        Assert.Null(SwitchAssistantRoomTask.ReadTargetRoomName(null));
    }
}
