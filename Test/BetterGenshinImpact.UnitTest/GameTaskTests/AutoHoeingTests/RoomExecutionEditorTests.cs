using System.Reflection;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoHoeingTests;

[Collection("GlobalConfigService")]
public sealed class RoomExecutionEditorTests : IDisposable
{
    private static readonly PropertyInfo ConfigProperty = typeof(ConfigService).GetProperty(nameof(ConfigService.Config))!;
    private readonly AllConfig? _previousConfig = ConfigService.Config;
    private readonly AllConfig _config = new();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("room-editor-");
    private readonly TaskConfigurationContract _store;
    private string GroupFile => Path.Combine(_root.FullName, "ScriptGroup", "G.json");

    public RoomExecutionEditorTests()
    {
        ConfigProperty.SetValue(null, _config);
        _store = new TaskConfigurationContract(_root.FullName);
    }

    public void Dispose()
    {
        ConfigProperty.SetValue(null, _previousConfig);
        _root.Delete(true);
    }

    private async Task<TaskConfigurationContract.Snapshot> OpenAsync(string json)
    {
        _root.CreateSubdirectory("ScriptGroup");
        await File.WriteAllTextAsync(GroupFile, json);
        return await _store.ReadAsync("G", false);
    }

    private Task<TaskConfigurationContract.Snapshot> SaveAsync(TaskConfigurationContract.Snapshot before, string? taskId,
        JObject changes, bool editor = true)
        => _store.PatchRoomGroupAsync("G", before.Revision,
            copy => RoomExecutionSettings.Patch(copy, "hoeing", taskId, changes, _root.FullName, editor),
            action => { action(); return Task.CompletedTask; }, (_, _, publish) => publish());

    private JObject Project(TaskConfigurationContract.Snapshot snapshot)
        => JObject.FromObject(RoomExecutionSettings.Project("hoeing", "G", snapshot, _config, _root.FullName, editor: true));

    [Fact]
    public async Task WebPathingPatchKeepsUnknownValuesAndNeverWritesAnInvalidChange()
    {
        var initial = await OpenAsync("""
            { "name":"G", "futureGroup":"2027-01-02T08:30:00Z", "config":{
              "shellConfig":{"futureShell":"value"}, "pathingConfig":{"autoRunEnabled":true,"futurePathing":{"x":2}}
            }, "projects":[] }
            """);
        async Task<TaskConfigurationContract.Snapshot> Save(string revision, JObject fields) =>
            await _store.PatchRoomGroupAsync("G", revision, snapshot => TaskConfigurationContract.PatchWebPathingFields(snapshot.Document, fields),
                action => { action(); return Task.CompletedTask; }, (_, _, publish) => publish());
        var updated = await Save(initial.Revision, new JObject { ["autoRunEnabled"] = false });
        var saved = await File.ReadAllTextAsync(GroupFile);
        Assert.False(updated.Document["config"]!["pathingConfig"]!["autoRunEnabled"]!.Value<bool>());
        Assert.Contains("2027-01-02T08:30:00Z", saved);
        Assert.Equal("value", (string?)updated.Document["config"]!["shellConfig"]!["futureShell"]);
        Assert.Equal(2, (int?)updated.Document["config"]!["pathingConfig"]!["futurePathing"]!["x"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(initial.Revision, new JObject { ["autoRunEnabled"] = true }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(updated.Revision, new JObject { ["autoRunEnabled"] = true, ["shellConfig"] = true }));
        Assert.Equal(saved, await File.ReadAllTextAsync(GroupFile));
    }

    [Fact]
    public async Task CombinedSaveUsesTheNewRoleAndNeverPublishesHalfAGroup()
    {
        var original = await OpenAsync("""
            {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","runNum":1,
            "soloTaskSettingsObject":{"multiplayerEnabled":true,"multiplayerRole":"member","pickupDelay":50}}]}
            """);
        var bytes = await File.ReadAllBytesAsync(GroupFile);
        Task<TaskConfigurationContract.Snapshot> SaveBoth(string duration) => _store.PatchRoomGroupAsync("G", original.Revision,
            copy => RoomExecutionSettings.Patch(copy, "hoeing", copy.Tasks.Single().TaskId, new() { ["角色"] = "房主" }, _root.FullName, true)
                | RoomExecutionSettings.Patch(copy, "hoeing", null, new() { ["光柱拾取（秒）"] = duration }, _root.FullName, true),
            action => { action(); return Task.CompletedTask; }, (_, _, publish) => publish());
        await Assert.ThrowsAsync<InvalidDataException>(() => SaveBoth("-1"));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(GroupFile));
        var saved = await SaveBoth("18");
        var projection = Project(saved);
        Assert.Equal("房主", projection["Tasks"]![0]!["Values"]!["角色"]!.ToString());
        Assert.Equal("18", projection["GroupValues"]!["光柱拾取（秒）"]!.ToString());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task NewTaskUsesTargetDefaultsAndSavesThePrefilledFields(string initialSettings)
    {
        var defaults = _config.AutoHoeingConfig;
        defaults.MultiplayerEnabled = false;
        defaults.AccountName = "本机账户";
        defaults.ExpectedPlayerCount = 3;
        defaults.PartyTimeoutAction = 1;
        defaults.FightTimeoutSeconds = 75;
        defaults.PickupDelay = 120;
        defaults.MultiplayerUseFixedFightStrategy = false;
        defaults.MedicineFoodPeriod3 = 90;
        var before = await OpenAsync($$"""
            {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled",
              "soloTaskSettingsObject":{{initialSettings}}}]}
            """);
        var bytes = await File.ReadAllBytesAsync(GroupFile);
        var task = Assert.Single(Project(before)["Tasks"]!);
        Assert.True(task["NewTask"]!.Value<bool>());
        var values = task["Values"]!;
        Assert.Equal("开启", values["联机模式"]!.ToString());
        Assert.Equal("本机账户", values["账户名称"]!.ToString());
        Assert.Equal("3", values["期望人数"]!.ToString());
        Assert.Equal("现有人数开始", values["组队超时动作"]!.ToString());
        Assert.Equal("75", values["联机战斗超时（秒）"]!.ToString());
        Assert.Equal("120", values["拾取延迟（毫秒）"]!.ToString());
        Assert.Equal("关闭", values["固定联机策略"]!.ToString());
        Assert.Equal("90", values["食物3周期"]!.ToString());
        Assert.Contains("玩家名称", task["Missing"]!.Values<string>());
        Assert.Contains("玩家 UID", task["Missing"]!.Values<string>());
        Assert.Contains("拾取延迟（毫秒）", task["Missing"]!.Values<string>());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(GroupFile));

        // 房间登记提供玩家信息，执行端提供其余预填值。
        var changes = new JObject
        {
            ["玩家名称"] = "听风", ["玩家 UID"] = "100000001", ["角色"] = "房主",
            ["账户名称"] = values["账户名称"], ["期望人数"] = values["期望人数"],
            ["组队超时动作"] = values["组队超时动作"], ["联机战斗超时（秒）"] = values["联机战斗超时（秒）"],
            ["拾取延迟（毫秒）"] = values["拾取延迟（毫秒）"], ["固定联机策略"] = values["固定联机策略"],
            ["食物3周期"] = values["食物3周期"]
        };
        var saved = await SaveAsync(before, before.Tasks.Single().TaskId, changes);
        var settings = saved.Document["projects"]![0]!["soloTaskSettingsObject"]!;
        Assert.True(settings["multiplayerEnabled"]!.Value<bool>());
        Assert.Equal("host", settings["multiplayerRole"]!.ToString());
        Assert.Equal("byHostName", settings["memberJoinMode"]!.ToString());
        Assert.Equal("听风", settings["playerName"]!.ToString());
        Assert.Equal("100000001", settings["playerUid"]!.ToString());
        Assert.Equal("本机账户", settings["accountName"]!.ToString());
        Assert.Equal(3, settings["expectedPlayerCount"]!.Value<int>());
        Assert.Equal(1, settings["partyTimeoutAction"]!.Value<int>());
        Assert.Equal(75, settings["fightTimeoutSeconds"]!.Value<int>());
        Assert.Equal(120, settings["pickupDelay"]!.Value<int>());
        Assert.False(settings["multiplayerUseFixedFightStrategy"]!.Value<bool>());
        Assert.Equal(90, settings["medicineFoodPeriod3"]!.Value<int>());
        Assert.False(defaults.MultiplayerEnabled);
        var readback = Assert.Single(Project(saved)["Tasks"]!);
        Assert.False(readback["NewTask"]!.Value<bool>());
        foreach (var change in changes.Properties())
        {
            Assert.DoesNotContain(change.Name, readback["Missing"]!.Values<string>());
            Assert.Equal(change.Value.ToString(), readback["Values"]![change.Name]!.ToString());
        }
    }

    [Theory]
    [InlineData("期望人数", "1")]
    [InlineData("期望人数", "5")]
    [InlineData("玩家 UID", "100A")]
    [InlineData("玩家 UID", "123456789012345678901")]
    [InlineData("玩家名称", " ")]
    [InlineData("账户名称", "../其他账户")]
    [InlineData("查找 F 间隔（毫秒）", "9")]
    [InlineData("拾取延迟（毫秒）", "501")]
    [InlineData("滚动延迟（毫秒）", "15")]
    [InlineData("滚动周期（毫秒）", "3001")]
    [InlineData("联机服务器地址", "https://user:password@task.invalid")]
    [InlineData("线路下载地址", "https://route.invalid/?token=secret")]
    [InlineData("执行线路", "../其他线路")]
    [InlineData("聚物总超时（秒）", "5")]
    [InlineData("联机模式", "关闭")]
    [InlineData("未知参数", "1")]
    public async Task InvalidTaskChangesLeaveTheWholeGroupFileUntouched(string label, string value)
    {
        var before = await OpenAsync("""
            {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","soloTaskSettingsObject":{
              "multiplayerEnabled":true,"multiplayerRole":"host","playerUid":"100000001","playerName":"听风","pickupDelay":80,
              "enableKazuhaSync":true,"kazuhaWaitSkillCdSeconds":5,"kazuhaSyncTimeoutSeconds":25}}]}
            """);
        var bytes = await File.ReadAllBytesAsync(GroupFile);
        var id = before.Tasks.Single().TaskId;
        var changes = new JObject { ["联机战斗超时（秒）"] = "90", [label] = value };
        var original = before.Document.DeepClone();
        Assert.Throws<InvalidDataException>(() => RoomExecutionSettings.Patch(before, "hoeing", id, changes, _root.FullName, editor: true));
        Assert.True(JToken.DeepEquals(original, before.Document));
        await Assert.ThrowsAsync<InvalidDataException>(() => SaveAsync(before, id, changes));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(GroupFile));
    }

    [Theory]
    [InlineData("生命之契判断阈值", "-1")]
    [InlineData("生命之契判断阈值", "221")]
    [InlineData("恰斯卡弹槽识别阈值", "1.01")]
    [InlineData("恰斯卡弹槽识别阈值", "NaN")]
    [InlineData("恰斯卡序列槽数量", "0")]
    [InlineData("恰斯卡序列槽数量", "6")]
    [InlineData("恰斯卡序列槽数量", "2.5")]
    [InlineData("旋转寻敌系数", "14")]
    [InlineData("战斗盾奶位", "5")]
    [InlineData("二次检查间隔（毫秒）", "-1")]
    [InlineData("检查战斗结束的延时（秒）", "2;钟离,-1;")]
    [InlineData("Q 释放的序号顺序", "1,1")]
    [InlineData("自动 Q 过程中的技能设置", "5H")]
    [InlineData("玩家 UID", "100000001")]
    public async Task InvalidBattleChangesCannotPartiallySaveGroupSettings(string label, string value)
    {
        var before = await OpenAsync("""
            {"name":"G","config":{"pathingConfig":{"autoFightConfig":{"qiKong":10}}},"projects":[
              {"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","soloTaskSettingsObject":{"multiplayerEnabled":true}}]}
            """);
        var bytes = await File.ReadAllBytesAsync(GroupFile);
        var changes = new JObject { ["玛薇卡摩托状态检测"] = "开启", [label] = value };
        await Assert.ThrowsAsync<InvalidDataException>(() => SaveAsync(before, null, changes));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(GroupFile));
    }

    [Fact]
    public async Task EditingAnExistingTaskPreservesDisabledMultiplayerAndUnrelatedProjects()
    {
        var before = await OpenAsync("""
            {"name":"G","projects":[
              {"name":"其他任务","type":"Javascript","status":"Enabled","jsScriptSettingsObject":{"password":"private-script"}},
              {"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","runNum":1,"soloTaskSettingsObject":{
                "multiplayerEnabled":false,"multiplayerRole":"member","playerUid":"100000001","playerName":"听风",
                "memberJoinMode":"random","targetHostName":"旧房主","pickupDelay":85,"future":{"keep":[1,2]}}}]}
            """);
        var projection = Project(before);
        var task = Assert.Single(projection["Tasks"]!);
        Assert.Equal(before.Tasks[1].TaskId, task["TaskId"]!.ToString());
        Assert.False(task["NewTask"]!.Value<bool>());
        Assert.Equal("关闭", task["Values"]!["联机模式"]!.ToString());
        Assert.Equal("85", task["Values"]!["拾取延迟（毫秒）"]!.ToString());
        Assert.DoesNotContain("拾取延迟（毫秒）", task["Missing"]!.Values<string>());
        Assert.Contains("账户名称", task["Missing"]!.Values<string>());
        Assert.DoesNotContain("private-script", projection.ToString());

        var saved = await SaveAsync(before, before.Tasks[1].TaskId, new() { ["拾取延迟（毫秒）"] = "120" });
        var projects = saved.Document["projects"]!;
        Assert.True(JToken.DeepEquals(before.Document["projects"]![0], projects[0]));
        var settings = projects[1]!["soloTaskSettingsObject"]!;
        Assert.False(settings["multiplayerEnabled"]!.Value<bool>());
        Assert.Equal("member", settings["multiplayerRole"]!.ToString());
        Assert.Equal("random", settings["memberJoinMode"]!.ToString());
        Assert.Equal("旧房主", settings["targetHostName"]!.ToString());
        Assert.Equal(120, settings["pickupDelay"]!.Value<int>());
        Assert.True(JToken.DeepEquals(before.Document["projects"]![1]!["soloTaskSettingsObject"]!["future"], settings["future"]));
        Assert.Null(settings["coordinatorServerUrl"]);
        Assert.Null(settings["routeDownloadUrl"]);

        var bytes = await File.ReadAllBytesAsync(GroupFile);
        await Assert.ThrowsAsync<InvalidDataException>(() => SaveAsync(saved, before.Tasks[1].TaskId, new() { ["期望人数"] = "3" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => SaveAsync(saved, null, new() { ["游泳检测"] = "关闭" }));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(GroupFile));
    }

    [Fact]
    public async Task LegacyTaskCredentialsStayOnDiskWhenEditingAnUnrelatedField()
    {
        var before = await OpenAsync("""
            {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","soloTaskSettingsObject":{
              "multiplayerEnabled":true,"playerName":"听风","playerUid":"100000001",
              "coordinatorServerUrl":"https://user:private-password@task.invalid",
              "routeDownloadUrl":"https://route.invalid/?token=private-download",
              "foreignToken":"private-token","routeFilterKeywords":"C:\\private-directory\\旧路线"}}]}
            """);
        var projection = Project(before);
        var values = Assert.Single(projection["Tasks"]!)["Values"]!;
        Assert.NotNull(values["联机服务器地址"]);
        Assert.NotNull(values["线路下载地址"]);
        Assert.DoesNotContain("private-", projection.ToString());
        var saved = await SaveAsync(before, before.Tasks.Single().TaskId, new() { ["联机队伍"] = "日常队伍" });
        var original = before.Document["projects"]![0]!["soloTaskSettingsObject"]!;
        var settings = saved.Document["projects"]![0]!["soloTaskSettingsObject"]!;
        Assert.Equal("日常队伍", settings["multiplayerPartyName"]!.ToString());
        foreach (var key in new[] { "coordinatorServerUrl", "routeDownloadUrl", "foreignToken", "routeFilterKeywords" })
            Assert.True(JToken.DeepEquals(original[key], settings[key]));
        Assert.DoesNotContain("private-", Project(saved).ToString());
    }

    [Fact]
    public async Task ChangingTheSelectedRouteKeepsTheOriginalCustomDirectoryAndMode()
    {
        var route = _root.CreateSubdirectory("AutoHoeingRoutes/current/builtin/精英日常");
        File.WriteAllText(Path.Combine(route.FullName, "线路.json"), "{}");
        var before = await OpenAsync("""
            {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","soloTaskSettingsObject":{
              "multiplayerEnabled":true,"multiplayerRole":"host","useFixedDebugRoutes":false,
              "selectedBuiltinRoute":"旧线路","fixedDebugRoutePath":"C:\\private-route\\手动线路"}}]}
            """);
        var projection = Project(before);
        Assert.Contains("精英日常", projection["TaskOptions"]!["执行线路"]!.Values<string>());
        Assert.Contains("自定义", Assert.Single(projection["Tasks"]!)["RouteNotice"]!.ToString());
        Assert.DoesNotContain("private-route", projection.ToString());
        var id = before.Tasks.Single().TaskId;
        var changes = new JObject { ["执行线路"] = "精英日常" };
        var bytes = await File.ReadAllBytesAsync(GroupFile);
        await Assert.ThrowsAsync<InvalidDataException>(() => SaveAsync(before, id, changes));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(GroupFile));

        // 旧版请求仍能写入内置线路选择，原有手工目录及模式继续保留。
        var saved = await SaveAsync(before, id, changes, editor: false);
        var settings = saved.Document["projects"]![0]!["soloTaskSettingsObject"]!;
        Assert.Equal("精英日常", settings["selectedBuiltinRoute"]!.ToString());
        Assert.Equal(@"C:\private-route\手动线路", settings["fixedDebugRoutePath"]!.ToString());
        Assert.False(settings["useFixedDebugRoutes"]!.Value<bool>());
        Assert.True(settings["multiplayerEnabled"]!.Value<bool>());
    }

    [Fact]
    public async Task BulkRouteEditsAreAtomicAndDoNotTouchOtherSlotsOrPreferences()
    {
        var folder = _root.CreateSubdirectory("AutoHoeingLocalRoutes/湖畔短线/A变体");
        var changes = new JObject();
        for (var i = 0; i < 300; i++)
        {
            var file = $"线路{i:D3}_a.json";
            File.WriteAllText(Path.Combine(folder.FullName, file), "{}");
            changes["线路角色 1 · local/湖畔短线/A变体/" + file] = "枫原万叶";
        }
        var before = await OpenAsync("""
            {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","runNum":1,
              "soloTaskSettingsObject":{"multiplayerEnabled":true,"multiplayerRole":"member","medicineFoodPeriod1":90,
              "perRouteSwitchRoles":[{"routeId":"local/湖畔短线/A变体/线路000_a.json","position2":"钟离","future":9}]}}]}
            """);
        var id = before.Tasks.Single().TaskId;
        var bytes = await File.ReadAllBytesAsync(GroupFile);
        await Assert.ThrowsAsync<InvalidDataException>(() => SaveAsync(before, id, changes, editor: false));
        changes["线路角色 1 · local/湖畔短线/A变体/不存在.json"] = "钟离";
        await Assert.ThrowsAsync<InvalidDataException>(() => SaveAsync(before, id, changes));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(GroupFile));
        changes.Remove("线路角色 1 · local/湖畔短线/A变体/不存在.json");
        var saved = await SaveAsync(before, id, changes);
        var settings = saved.Document["projects"]![0]!["soloTaskSettingsObject"]!;
        var roles = settings["perRouteSwitchRoles"]!;
        Assert.Equal(300, roles.Count());
        Assert.All(roles, row => Assert.Equal("枫原万叶", row["position1"]!.ToString()));
        Assert.Equal("钟离", roles[0]!["position2"]!.ToString());
        Assert.Equal(9, roles[0]!["future"]!.Value<int>());
        Assert.Equal(90, settings["medicineFoodPeriod1"]!.Value<int>());
    }

    [Fact]
    public async Task HostSelectsAnInstalledRouteAndKeepsTheUneditedRouteEntries()
    {
        var folder = _root.CreateSubdirectory("AutoHoeingLocalRoutes/湖畔短线/山谷/A变体");
        File.WriteAllText(Path.Combine(folder.FullName, "线路_a.json"), "{}");
        _root.CreateSubdirectory("AutoHoeingLocalRoutes/空线路");
        var before = await OpenAsync("""
            {"name":"G","projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","soloTaskSettingsObject":{
              "multiplayerEnabled":true,"multiplayerRole":"host","useFixedDebugRoutes":true,"selectedBuiltinRoute":"旧线路",
              "perRouteSwitchRoles":[{"routeId":"其他/原线路.json","position1":"钟离","future":9}],"variantPreferences":{"其他":"B变体"}}}]}
            """);
        var projection = Project(before);
        var choices = projection["TaskOptions"]!["执行线路"]!.Values<string>();
        Assert.Contains("local/湖畔短线", choices);
        Assert.DoesNotContain("local/空线路", choices);
        var changes = new JObject
        {
            ["执行线路"] = "local/湖畔短线", ["线路角色 1 · local/湖畔短线/山谷/A变体/线路_a.json"] = "枫原万叶",
            ["线路变体 · 山谷"] = "A变体", ["联机服务器地址"] = "https://task.invalid:8443", ["线路下载地址"] = "https://route.invalid"
        };
        var saved = await SaveAsync(before, before.Tasks.Single().TaskId, changes);
        var settings = saved.Document["projects"]![0]!["soloTaskSettingsObject"]!;
        Assert.Equal("local/湖畔短线", settings["selectedBuiltinRoute"]!.ToString());
        Assert.True(settings["useFixedDebugRoutes"]!.Value<bool>());
        Assert.Equal("https://task.invalid:8443", settings["coordinatorServerUrl"]!.ToString());
        Assert.Equal("https://route.invalid", settings["routeDownloadUrl"]!.ToString());
        Assert.Equal(9, settings["perRouteSwitchRoles"]![0]!["future"]!.Value<int>());
        Assert.Equal("B变体", settings["variantPreferences"]!["其他"]!.ToString());
        var values = Assert.Single(Project(saved)["Tasks"]!)["Values"]!;
        foreach (var change in changes.Properties())
            Assert.Equal(change.Value.ToString(), values[change.Name]!.ToString());
    }

    [Fact]
    public async Task CharacterAndBattleDetailsRoundTripThroughTheNativeGroupConfiguration()
    {
        var before = await OpenAsync("""
            {"name":"G","config":{"pathingConfig":{
              "enabled":true,"autoFightEnabled":true,"guardianAvatarIndex":"4","autoEatEnabled":false,
              "autoFightOfficialConfig":{"timeout":42},
              "autoFightConfig":{
                "skillCdForQ":9,"qiKong":35,"chascaBulletThreshold":0.64,"chascaSequenceSlotCount":2,
                "guardianAvatar":"1","mavuikaMotorcycleCheckEnabled":false,"future":{"keep":7},
                "finishDetectConfig":{"endModel":true,"doubleEndEnbled":false,"doubleEndDelay":650,"future":[4,5]}
              }
            }},"projects":[{"name":"锄地一条龙（联机）","type":"SoloTask","status":"Enabled","soloTaskSettingsObject":{"multiplayerEnabled":true}}]}
            """);
        var values = Project(before)["GroupValues"]!;
        Assert.Equal("35", values["生命之契判断阈值"]!.ToString());
        Assert.Equal("0.64", values["恰斯卡弹槽识别阈值"]!.ToString());
        Assert.Equal("1", values["战斗盾奶位"]!.ToString());
        Assert.Equal("650", values["二次检查间隔（毫秒）"]!.ToString());

        var changes = new JObject
        {
            ["玛薇卡摩托状态检测"] = "开启", ["阿蕾奇诺红血才放 Q"] = "开启", ["阿蕾奇诺普攻自动 EQ"] = "开启",
            ["生命之契判断阈值"] = "220", ["艾梅莉埃文本策略仅放一次 E"] = "开启",
            ["恰斯卡弹槽识别阈值"] = "0.91", ["恰斯卡序列槽数量"] = "5",
            ["战斗盾奶位"] = "3", ["长按 E 技能"] = "开启", ["禁用盾奶位战斗策略"] = "开启", ["自动释放 Q"] = "开启",
            ["自动战斗技能"] = "开启", ["Q 释放的序号顺序"] = "3C,2,1", ["自动 Q 过程中的技能设置"] = "2H,1A(800)",
            ["快速连续检查模式"] = "关闭", ["检查战斗结束的延时（秒）"] = "1.5;钟离,1.2;",
            ["派蒙检查模式"] = "开启", ["派蒙模式二次检查"] = "开启", ["二次检查间隔（毫秒）"] = "890",
            ["旋转寻敌"] = "开启", ["旋转寻敌的 Q 前检测"] = "开启", ["尝试面敌"] = "开启", ["不等待旋转结束"] = "关闭",
            ["战斗中自动吃药"] = "开启", ["检测间隔（毫秒）"] = "320", ["吃药间隔（毫秒）"] = "2200",
            ["单次吃药上限"] = "4", ["战后检测吃药回血"] = "开启", ["战后仅通过技能回血"] = "开启"
        };
        var saved = await SaveAsync(before, null, changes);
        var party = ScriptGroup.FromJson(await File.ReadAllTextAsync(GroupFile)).Config.PathingConfig;
        var fight = party.AutoFightConfig;
        Assert.True(fight.MavuikaMotorcycleCheckEnabled);
        Assert.True(fight.ArlecchinoBurstLowHpGateEnabled);
        Assert.True(fight.ArlecchinoAutoEnabled);
        Assert.Equal(220, fight.QiKong);
        Assert.Equal(9, fight.SkillCdForQ);
        Assert.True(fight.EmilieTxtSkillOnceEnabled);
        Assert.Equal(0.91, fight.ChascaBulletThreshold);
        Assert.Equal(5, fight.ChascaSequenceSlotCount);
        Assert.Equal("3", fight.GuardianAvatar);
        Assert.Equal("4", party.GuardianAvatarIndex);
        Assert.True(fight.GuardianAvatarHold);
        Assert.True(fight.GuardianCombatSkip);
        Assert.True(fight.BurstEnabled);
        Assert.True(fight.AutoCombatEq);
        Assert.Equal("3C,2,1", fight.UseEqList);
        Assert.Equal("2H,1A(800)", fight.UseSkillList);
        Assert.False(party.AutoEatEnabled);
        Assert.True(fight.TakeMedicineEnabled);
        Assert.Equal(320, fight.CheckInterval);
        Assert.Equal(2200, fight.MedicineInterval);
        Assert.Equal(4, fight.RecoverMaxCount);
        Assert.True(fight.EndBloodCheackEnabled);
        Assert.True(fight.QRecoverAvatar);

        var detect = fight.FinishDetectConfig;
        Assert.False(detect.EndModel);
        Assert.Equal("1.5;钟离,1.2;", detect.CheckEndDelay);
        Assert.True(detect.PaimonEndModel);
        Assert.True(detect.DoubleEndEnbled);
        Assert.Equal(890, detect.DoubleEndDelay);
        Assert.True(detect.RotateFindEnemyEnabled);
        Assert.True(detect.CheckBeforeBurst);
        Assert.True(detect.IsFirstCheck);
        Assert.False(detect.RotationMode);

        var pathing = saved.Document["config"]!["pathingConfig"]!;
        Assert.Equal(42, pathing["autoFightOfficialConfig"]!["timeout"]!.Value<int>());
        Assert.Equal(7, pathing["autoFightConfig"]!["future"]!["keep"]!.Value<int>());
        Assert.Equal(new[] { 4, 5 }, pathing["autoFightConfig"]!["finishDetectConfig"]!["future"]!.Values<int>());
        Assert.True(JToken.DeepEquals(before.Document["projects"], saved.Document["projects"]));
        var readback = Project(saved)["GroupValues"]!;
        foreach (var change in changes.Properties())
            Assert.Equal(change.Value.ToString(), readback[change.Name]!.ToString());
    }

    [Fact]
    public async Task UnboundEditorReadsExecutorGlobalsWithoutExposingServerCredentials()
    {
        var startup = Global.StartUpPath;
        try
        {
            Global.StartUpPath = _root.FullName;
            Assert.StartsWith(_root.FullName, Global.UserRoot);
            _config.TpConfig.UseOfficialTeleport = true;
            _config.TpConfig.StepIntervalMilliseconds = 23;
            _config.TpTaskFastDragConfig.MapZoomDistanceForce = 1.5;
            _config.PathingConditionConfig.MapMatchingMethod = "SIFT";
            _config.PathingConditionConfig.UseNewCameraOrientation = true;
            _config.PathingConditionConfig.EnableCameraOrientationGrayFallback = false;
            _config.OnlineServerConfig.AssistantRoomServerUrl = "https://room.invalid:8443";
            _config.OnlineServerConfig.HoeingTaskServerUrl = "https://user:private-password@task.invalid";
            _config.OnlineServerConfig.RouteDownloadServerUrl = "https://route.invalid/?token=private-download";
            var request = InstanceIpcEnvelope.Request("ext.roomSettings.read", new { roomType = "hoeing", editor = true });
            var reply = await RoomExecutionSettings.ReadAsync(request, default);
            Assert.True(reply.Success, reply.ErrorMessage);
            Assert.Empty(reply.Data!["tasks"]!);
            var defaults = reply.Data["defaults"]!;
            Assert.Equal("公版", defaults["传送"]!.ToString());
            Assert.Equal("23", defaults["鼠标移动间隔（毫秒）"]!.ToString());
            Assert.Equal("1.5", defaults["传送整体识别延时"]!.ToString());
            Assert.Equal("SIFT", defaults["地图匹配"]!.ToString());
            Assert.Equal("开启", defaults["新版物理边界算法"]!.ToString());
            Assert.Equal("关闭", defaults["低置信度时灰度回退"]!.ToString());
            Assert.Equal("https://room.invalid:8443", defaults["助手房间服务器"]!.ToString());
            Assert.DoesNotContain("private-", reply.Data.ToString());

            var legacy = await RoomExecutionSettings.ReadAsync(
                InstanceIpcEnvelope.Request("ext.roomSettings.read", new { roomType = "hoeing" }), default);
            Assert.True(legacy.Success, legacy.ErrorMessage);
            Assert.Null(legacy.Data!["globalOptions"]!["鼠标移动间隔（毫秒）"]);
            Assert.NotNull(legacy.Data["globalOptions"]!["传送操作间隔（毫秒）"]);
            Assert.DoesNotContain("private-", legacy.Data.ToString());
        }
        finally { Global.StartUpPath = startup; }
    }
}
