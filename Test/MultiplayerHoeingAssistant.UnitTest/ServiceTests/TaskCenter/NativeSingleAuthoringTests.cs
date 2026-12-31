using System.Text.Json;
using MultiplayerHoeingAssistant.Models;
using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests.TaskCenter;

public sealed class NativeSingleAuthoringTests : IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),"single-ui-"+Guid.NewGuid().ToString("N"));
    public void Dispose(){if(Directory.Exists(_root))Directory.Delete(_root,true);}
    [Fact]
    public void IndependentTaskUsesSelectedExecutorAndCannotBeAddedFromCache()
    {
        var catalog = new ResourceCatalogService(() => null, Path.Combine(_root, "cache.json"));
        var edit = new WorkflowEditVm(new WorkflowDocument { Name = "计划", Nodes = [] }, "rev", catalog);
        void Load(string id, string name, bool cached = false)
        {
            catalog.SetRemoteSnapshot(new ResourceCatalogSnapshot { Entries = [new()
            {
                Kind = TaskCenterResourceKind.IndependentTask, StableId = "independent:" + id, DisplayName = name,
                ConfigRevision = "independent-v1", SingleExecutionSupported = true, IsFromCache = cached
            }] });
            edit.RefreshCatalog(catalog);
        }
        Load("domain", "自动秘境");
        Assert.Equal("domain", Assert.Single(edit.AppendSources).TaskId);
        edit.AppendNodeCommand.Execute(null);
        var node = Assert.Single(edit.BuildSubmissionCopy().Nodes);
        Assert.Equal("resource.independentTask", node.Kind);
        Assert.Equal("domain", node.Ref!.TaskId);
        Assert.Equal("自动秘境", node.Ref.Config);
        Load("cook", "自动烹饪");
        Assert.Equal("cook", Assert.Single(edit.AppendSources).TaskId);
        Assert.Equal(-1, edit.AppendSourceIndex);
        Load("domain", "自动秘境", cached: true);
        Assert.Empty(edit.AppendSources);
        Assert.Equal("自动秘境 · 独立任务", Assert.Single(edit.Nodes).DisplayName);
    }

    [Fact]
    public async Task LiveSupportedSingleAppendsExactOwnerTaskAndRevision()
    {
        var transport=new LiveTransport();
        var catalog=new ResourceCatalogService(()=>transport,Path.Combine(_root,"cache.json"));
        await catalog.RefreshAsync();
        var draft=new WorkflowDocument{Name="mixed",Nodes=[]};
        var edit=new WorkflowEditVm(draft,"rev",catalog);
        var singles = edit.AppendSources.Where(s => s.Kind == TaskCenterResourceKind.SingleTask).ToArray();
        Assert.Equal(new[] { "task-duplicate-2", "disabled" }, singles.Select(s => s.TaskId));
        var source = singles[0];
        Assert.Contains("配置:原生 / 重复领取邮件",source.Line);
        edit.AppendSourceIndex=edit.AppendSources.IndexOf(source);
        edit.AppendNodeCommand.Execute(null);
        var node=Assert.Single(edit.BuildSubmissionCopy().Nodes);
        Assert.Equal("resource.singleTask",node.Kind);
        Assert.Equal("配置:原生",node.Ref!.Config);
        Assert.Equal("task-duplicate-2",node.Ref.TaskId);
        Assert.Equal("revision-current",node.Ref.Revision);
        Assert.Empty(draft.Nodes.Single().Strategies);
        transport.Ready=false;await catalog.RefreshAsync();edit.RefreshCatalog(catalog);
        Assert.DoesNotContain(edit.AppendSources,s=>s.Kind==TaskCenterResourceKind.SingleTask);
        Assert.Equal("重复领取邮件", Assert.Single(edit.Nodes).DisplayName);
        var reopened = new WorkflowEditVm(edit.BuildSubmissionCopy(), "rev", catalog);
        Assert.Equal("重复领取邮件", Assert.Single(reopened.Nodes).DisplayName);
    }

    [Fact]
    public void SingleTitleUsesOnlyCurrentTargetAndExactOwnerWithoutExposingId()
    {
        const string id = "f1234854-f84f-9596-e2da-38fdde65f7b9";
        var catalog = new ResourceCatalogService(() => null, Path.Combine(_root, "cache.json"));
        var edit = new WorkflowEditVm(new WorkflowDocument { Name = "计划", Nodes = [new()
        {
            NodeId = "single", Kind = "resource.singleTask", Ref = new() { Config = "清体", TaskId = id }
        }] }, "rev", catalog);
        var node = Assert.Single(edit.Nodes);
        Assert.Equal("清体 · 单项名称不可用", node.DisplayName);

        TaskCenterResourceEntry Entry(string owner, string name) => new()
        {
            Kind = TaskCenterResourceKind.SingleTask, OwnerConfig = owner, StableId = $"single:{owner}:{id}",
            DisplayName = name, Enabled = false, SingleExecutionSupported = true
        };
        void ShowTarget(params TaskCenterResourceEntry[] entries)
        {
            catalog.SetRemoteSnapshot(new ResourceCatalogSnapshot { Entries = [.. entries] });
            edit.RefreshCatalog(catalog);
            Assert.Equal(entries.Select(e => e.StableId), edit.AppendSources.Select(s => s.StableId));
        }
        ShowTarget(Entry("其他", "领取邮件"), Entry("清体", "合成树脂"));
        Assert.Equal("合成树脂", node.DisplayName);
        ShowTarget(Entry("清体", "领取邮件"));
        Assert.Equal("领取邮件", node.DisplayName);
        ShowTarget(Entry("其他", "合成树脂"));
        Assert.Equal("清体 · 单项名称不可用", node.DisplayName);
        ShowTarget(Entry("清体", id));
        Assert.DoesNotContain(id, node.DisplayName);
        Assert.Equal(id, Assert.Single(edit.BuildSubmissionCopy().Nodes).Ref!.TaskId);
    }
    private sealed class LiveTransport:IResourceCatalogTransport
    {
        public bool Ready=true;
        public bool IsReady=>Ready;
        public bool HasCapability(string name)=>true;
        public Task<string?> SendAsync(string operation,object payload,CancellationToken ct)=>Task.FromResult<string?>(operation==BgiExternalCatalogTransport.OpConfigList
            ? "{\"configGroups\":[],\"oneClickConfigs\":[\"配置:原生\"]}"
            : JsonSerializer.Serialize(new{configRevision="revision-current",tasks=new[]{
                new{taskId="task-duplicate-2",name="重复领取邮件",enabled=true,singleExecutionSupported=true},
                new{taskId="disabled",name="disabled",enabled=false,singleExecutionSupported=true},
                new{taskId="unsupported",name="unsupported",enabled=true,singleExecutionSupported=false}}}));
    }
}
