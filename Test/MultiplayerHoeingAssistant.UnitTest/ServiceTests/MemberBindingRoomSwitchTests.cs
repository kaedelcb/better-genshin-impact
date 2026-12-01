using System.IO;
using System.Reflection;
using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

// AssistConfigManager 启动时会占用隔离数据根的迁移锁，不能与同一进程的其他房间夹具并行。
[Collection("MultiRoomWpf")]
public sealed class MemberBindingRoomSwitchTests
{
    [Fact]
    public void SameUidDoesNotMakeAnotherExecutorOrSpectatorCardALocalEdit()
    {
        var config = new AssistConfig { PlayerUid = "self", ClientInstanceId = "local" };
        var card = new MemberViewModel { PlayerUid = "self", ClientInstanceId = "local", MachineId = "host-a" };
        Assert.True(MainViewModel.EditsLocalMemberBinding(config, card, "host-a"));
        Assert.False(MainViewModel.EditsLocalMemberBinding(config, card, "host-b"));
        card.ClientInstanceId = "second";
        Assert.False(MainViewModel.EditsLocalMemberBinding(config, card, "host-a"));
        card.ClientInstanceId = "local";
        card.IsActiveRoomMember = false;
        Assert.False(MainViewModel.EditsLocalMemberBinding(config, card, "host-a"));
        card.IsActiveRoomMember = true;
        config.ObserverMode = true;
        Assert.False(MainViewModel.EditsLocalMemberBinding(config, card, "host-a"));
    }

    // 直接连接生产同步服务与请求处理器；只替换传输，不需要 BGI 在线或真实房间。
    [Theory]
    [InlineData("controller", false)]
    [InlineData("member", true)]
    [InlineData("web_logviewer_other", true)]
    public async Task CardReadsTheExecutorsChoicesAndPersistsOnlyItsSourceRoom(string caller, bool directOnline)
    {
        using var f = new Executor();
        var target = f.Target with { ProfileId = "" };
        TaskPolicySyncService sync = null!;
        sync = new(async command =>
        {
            var reply = command.Cmd == "task_policy.pull" ? await f.Vm.HandleTaskPolicyPullAsync(command)
                : await f.Vm.HandleTaskPolicyPushAsync(command);
            Assert.NotNull(reply);
            var instance = reply.TargetInstanceId;
            reply.TargetInstanceId = "replacement";
            Assert.False(sync.TryComplete(command.CommandId, reply));
            reply.TargetInstanceId = instance;
            Assert.True(sync.TryComplete(command.CommandId, reply));
            return true;
        }, () => caller, () => "来访成员");
        var read = Assert.IsType<Dictionary<string, string>>(await sync.PullMemberAsync(target.Uid, target));
        Assert.False(read.ContainsKey("catalog")); // 待命/直接上线的编辑不等待旧 BGI 任务目录。
        Assert.DoesNotContain("private-password", JsonSerializer.Serialize(read));
        Assert.DoesNotContain("private-path", JsonSerializer.Serialize(read));
        target = target.AdoptRoomChoices(read, out var choices);
        var room = Assert.Single(choices!);
        Assert.Equal("executor-a", target.ProfileId);
        Assert.Equal("executor-b", room.TargetProfileId);
        var selected = room with { DirectOnline = directOnline };
        var fields = CompletionPolicyFields.Parameters(new() { Policy = TaskConflictPolicy.Stop, RoomSwitch = selected });
        // 一起编辑名单时验证两份原版本并一次落盘；只编辑动作时不得改变旧的一条龙绑定。
        var combined = caller == "web_logviewer_other";
        if (combined)
        {
            fields["memberBindingNames"] = JsonSerializer.Serialize(new[] { "新的绑定" });
            fields["memberBindingTypes"] = JsonSerializer.Serialize(new[] { "group" });
            fields["expectedBindingRevision"] = MainViewModel.OnlineHoeingBindingRevision(["旧的一条龙"], ["onedragon"]);
        }
        var result = await sync.PushMemberAsync(target.Uid, target, fields, read.ToDictionary(p => p.Key, p => (object)p.Value));
        Assert.True(result is { ok: true }, result?.message);
        var saved = JsonSerializer.Deserialize<AssistConfig>(f.Manager.ReadRawJson())!;
        Assert.Equal("switchRoom", saved.OnlineHoeingCompletionPolicy);
        Assert.Equal(selected, saved.OnlineHoeingRoomSwitchCompletion);
        Assert.Equal(selected, saved.ActiveRoomProfile!.OnlineHoeingRoomSwitchCompletion);
        Assert.Equal(new[] { combined ? "新的绑定" : "旧的一条龙" }, saved.OnlineHoeingGroupNames);
        Assert.Equal(new[] { combined ? "group" : "onedragon" }, saved.OnlineHoeingGroupTypes);
        Assert.Equal("resume", saved.RoomProfiles[1].OnlineHoeingCompletionPolicy);
        Assert.Equal("target-private-password", saved.RoomProfiles[1].Password);
        var reopened = await sync.PullMemberAsync(target.Uid, target);
        Assert.Equal(selected, CompletionPolicyFields.RoomSwitchFromParameters(k => reopened!.GetValueOrDefault(k)));
    }

    [Theory]
    [InlineData("instance")]
    [InlineData("machine")]
    [InlineData("source-profile")]
    [InlineData("target-moved")]
    [InlineData("stale-completion")]
    [InlineData("stale-bindings")]
    [InlineData("unscoped")]
    public async Task UnconfirmedDestinationOrEditRevisionDoesNotChangeEitherField(string change)
    {
        using var f = new Executor();
        var target = f.Target;
        var original = CompletionPolicyFields.Parameters(CompletionPolicyFields.Snapshot(f.Config));
        var selected = RoomSwitchCompletion.Choices(f.Config, target.ProfileId).Single() with { DirectOnline = true };
        var fields = CompletionPolicyFields.Parameters(new() { Policy = TaskConflictPolicy.Stop, RoomSwitch = selected });
        fields["expectedCompletionRevision"] = TaskPolicySyncService.CompletionEditRevision(k => original[k].ToString());
        fields["memberBindingNames"] = "[\"replacement\"]";
        fields["memberBindingTypes"] = "[\"group\"]";
        fields["expectedBindingRevision"] = MainViewModel.OnlineHoeingBindingRevision(["旧的一条龙"], ["onedragon"]);
        var command = new RemoteCommand { Cmd = "task_policy.push", Target = [target.Uid], SenderUid = "controller", Params = fields };
        target.Address(command);
        switch (change)
        {
            case "instance": command.TargetInstanceId = "not-this-instance"; break;
            case "machine": fields[MemberBindingTarget.MachineField] = "not-this-machine"; break;
            case "source-profile": fields[MemberBindingTarget.ProfileField] = "monitor-a"; break;
            case "target-moved": f.Config.RoomProfiles[1].RoomCode = "MOVED"; Assert.True(f.Manager.TrySave(f.Config)); break;
            case "stale-completion": fields["expectedCompletionRevision"] = "outdated"; break;
            case "stale-bindings": fields["expectedBindingRevision"] = "outdated"; break;
            case "unscoped": fields.Remove(MemberBindingTarget.VersionField); break;
        }
        var before = f.Manager.ReadRawJson();
        var result = await f.Vm.HandleTaskPolicyPushAsync(command);
        Assert.Equal("false", result.Params!["ok"]);
        Assert.Equal(before, f.Manager.ReadRawJson());
        Assert.Null(f.Config.OnlineHoeingRoomSwitchCompletion);
        Assert.Equal(new[] { "旧的一条龙" }, f.Config.OnlineHoeingGroupNames);
    }

    [Fact]
    public async Task LegacyExecutorStillAcceptsOrdinaryChangesButCannotBeSentANewSwitch()
    {
        var peer = new MemberBindingTarget("legacy-member", "instance", "machine", "ROOM-A");
        var original = CompletionPolicyFields.Parameters(new() { Policy = TaskConflictPolicy.Resume });
        var writes = 0;
        TaskPolicySyncService sync = null!;
        sync = new(cmd =>
        {
            var writing = cmd.Cmd == "task_policy.push";
            if (writing) { writes++; Assert.False(cmd.Params!.ContainsKey(MemberBindingTarget.VersionField)); }
            var fields = new Dictionary<string, object>(writing ? cmd.Params! : original) { ["ok"] = "true" };
            Assert.True(sync.TryComplete(cmd.CommandId, new RemoteCommand { Cmd = writing ? "task_policy.push_result" : "task_policy.data",
                RoomCode = peer.RoomCode, SenderUid = peer.Uid, Target = [cmd.SenderUid], Params = fields }));
            return Task.FromResult(true);
        }, () => "controller", () => "controller");
        var read = (await sync.PullMemberAsync(peer.Uid, peer))!;
        peer = peer.AdoptRoomChoices(read, out var choices);
        Assert.Null(choices);
        var route = new RoomSwitchCompletion("old-a", "https://a.example", peer.RoomCode, "old-b", "https://b.example", "ROOM-B", "乙");
        var denied = await sync.PushMemberAsync(peer.Uid, peer, CompletionPolicyFields.Parameters(new() { RoomSwitch = route }), original);
        Assert.False(denied!.Value.ok);
        Assert.Equal(0, writes);
        var accepted = await sync.PushMemberAsync(peer.Uid, peer, CompletionPolicyFields.Parameters(new() { Policy = TaskConflictPolicy.Stop }), original);
        Assert.True(accepted!.Value.ok, accepted.Value.message);
        Assert.Equal(1, writes);
    }

    private sealed class Executor : IDisposable
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly string _path;
        internal AssistConfig Config { get; } = new()
        {
            PlayerUid = "member", ClientInstanceId = "executor", BgiPath = "private-path", ActiveRoomProfileId = "executor-a",
            LocalRoomProfileId = "executor-a", RoomProfiles = [
                new() { Id = "executor-a", Name = "甲", RoomCode = "ROOM-A", ServerUrl = "https://a.example", Password = "source-private-password",
                    OnlineHoeingGroupNames = ["旧的一条龙"], OnlineHoeingGroupTypes = ["onedragon"] },
                new() { Id = "executor-b", Name = "乙", RoomCode = "ROOM-B", ServerUrl = "https://b.example", Password = "target-private-password" } ]
        };
        internal MemberBindingTarget Target => MemberBindingTarget.ForExecutor(Config);
        internal AssistConfigManager Manager { get; } = new();
        internal MainViewModel Vm { get; } = new();

        internal Executor()
        {
            Assert.True(AssistantDataDirectory.IsExplicit);
            _path = Path.Combine(AssistantDataDirectory.Root, $"member-binding-{Guid.NewGuid():N}.json");
            Config.ActiveRoomProfile!.ApplyTo(Config);
            typeof(AssistConfigManager).GetField("_configPath", Flags)!.SetValue(Manager, _path);
            Assert.True(Manager.TrySave(Config));
            typeof(MainViewModel).GetField("_config", Flags)!.SetValue(Vm, Config);
            typeof(MainViewModel).GetField("_configManager", Flags)!.SetValue(Vm, Manager);
            typeof(MainViewModel).GetField("_reportStatusRunning", Flags)!.SetValue(Vm, 1);
        }

        public void Dispose() => File.Delete(_path);
    }
}
