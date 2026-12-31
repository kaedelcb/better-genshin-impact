using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.ViewModel.Pages;
using BetterGenshinImpact.Service.Execution;
using BetterGenshinImpact.Service.ExternalInterface;
using BetterGenshinImpact.Service.Instance;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.ServiceTests.Instance;
public sealed class NativeSingleCatalogTests:IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),"single-catalog-"+Guid.NewGuid().ToString("N"));
    public void Dispose(){if(Directory.Exists(_root))Directory.Delete(_root,true);}
    [Fact]
    public async Task DescribeNativeTaskExposesActualSingleExecutionCapability()
    {
        Directory.CreateDirectory(Path.Combine(_root,"OneDragon"));
        File.WriteAllText(Path.Combine(_root,"OneDragon","native.json"),"{\"Name\":\"native\",\"TaskEnabledList\":{\"task-1\":true},\"TaskDefinitions\":{\"task-1\":\"领取邮件\"},\"TaskOrder\":[\"task-1\"]}");
        var response=await ExternalInterfaceConfigurationPlane.DispatchAsync(new InstanceIpcEnvelope{
            Operation=ExternalInterfaceOperations.ConfigDescribe,RequestId=Guid.NewGuid(),Data=new JObject{["configName"]="native"}},new TaskConfigurationContract(_root));
        Assert.True(response.Success,response.ErrorMessage);
        var task=Assert.Single(response.Data!["tasks"]!.Children());
        Assert.Equal("task-1",task["taskId"]!.Value<string>());
        Assert.True(task["singleExecutionSupported"]!.Value<bool>());
        Assert.Equal("native",task["schema"]!.Value<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitSingleUsesExactIdEvenWhenDisabledAndLeavesWholePlanIntact(bool otherEnabled)
    {
        Directory.CreateDirectory(Path.Combine(_root, "OneDragon"));
        var path = Path.Combine(_root, "OneDragon", "daily.json");
        var config = new OneDragonFlowConfig
        {
            Name = "daily", TaskOrder = ["other", "resin"], NextTaskId = otherEnabled ? "other" : "", CompletionAction = "关闭软件",
            TaskDefinitions = new() { ["other"] = "合成树脂", ["resin"] = "合成树脂" },
            TaskEnabledList = new() { ["other"] = otherEnabled, ["resin"] = true }
        };
        File.WriteAllText(path, JObject.FromObject(config).ToString());
        var store = new TaskConfigurationContract(_root);
        var before = await store.ReadAsync("daily", true);
        var request = InstanceIpcEnvelope.Request("ext.task.start", new
            { configName = "daily", taskId = "resin", expectedConfigRevision = before.Revision });
        await ExternalInterfaceConfigurationPlane.PrepareExecutionAsync(request, store);
        config.TaskEnabledList["resin"] = false;
        var disabled = JObject.FromObject(config).ToString();
        File.WriteAllText(path, disabled);
        var stale = await Assert.ThrowsAsync<InvalidOperationException>(() => ExternalInterfaceConfigurationPlane.PrepareExecutionAsync(request, store));
        Assert.Equal("configuration_changed", stale.Message);
        request.Data!["expectedConfigRevision"] = (await store.ReadAsync("daily", true)).Revision;
        var prepared = await ExternalInterfaceConfigurationPlane.PrepareExecutionAsync(request, store);
        var execution = prepared.Snapshot!.Document.ToObject<OneDragonFlowConfig>()!;
        OneDragonFlowExecutionGuards.SelectSingleTask(execution, "resin");
        Assert.Equal("resin", Assert.Single(execution.TaskOrder));
        Assert.True(execution.TaskEnabledList["resin"]);
        Assert.Empty(execution.NextTaskId);
        Assert.Empty(execution.CompletionAction);
        Assert.Equal(disabled, File.ReadAllText(path));
        var whole = await store.ReadAsync("daily", true);
        Assert.Equal(new[] { otherEnabled, false }, whole.Tasks.Select(t => t.Enabled));
        Assert.Equal(otherEnabled ? "other" : "", whole.Document["NextTaskId"]!.Value<string>());
        Assert.Equal("关闭软件", whole.Document["CompletionAction"]!.Value<string>());
        request.Data["taskId"] = "deleted";
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => ExternalInterfaceConfigurationPlane.PrepareExecutionAsync(request, store));
        Assert.Equal("task_not_found", missing.Message);
    }

    [Theory]
    [InlineData("ScriptGroup","groupName","{\"name\":\"broken\"}","配置组「broken」","User\\ScriptGroup","缺少 projects 列表")]
    [InlineData("OneDragon","configName","{\"unrelated\":1}","一条龙配置「broken」","User\\OneDragon",null)]
    public async Task DescribeInvalidConfigurationReturnsReadableFailureInsteadOfThrowing(
        string folder,string key,string content,string label,string where,string? reason)
    {
        // 坏文件若让 InvalidDataException 逃出请求处理，整条 ext 管道会被关闭，助手重连后循环断线。
        Directory.CreateDirectory(Path.Combine(_root,folder));
        File.WriteAllText(Path.Combine(_root,folder,"broken.json"),content);
        var response=await ExternalInterfaceConfigurationPlane.DispatchAsync(new InstanceIpcEnvelope{
            Operation=ExternalInterfaceOperations.ConfigDescribe,RequestId=Guid.NewGuid(),Data=new JObject{[key]="broken"}},new TaskConfigurationContract(_root));
        Assert.False(response.Success);
        Assert.Equal("configuration_failed",response.ErrorCode);
        Assert.Contains(label,response.ErrorMessage);
        Assert.Contains(where,response.ErrorMessage);
        if(reason!=null)Assert.Contains(reason,response.ErrorMessage);
    }
}
