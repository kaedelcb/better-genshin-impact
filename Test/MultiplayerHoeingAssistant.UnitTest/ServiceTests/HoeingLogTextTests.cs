using MultiplayerHoeingAssistant.Services;
using MultiplayerHoeingAssistant.ViewModels;
using Xunit;

namespace MultiplayerHoeingAssistant.UnitTest.ServiceTests;

public sealed class HoeingLogTextTests
{
    [Fact]
    public void PeerRejectionIdentifiesMemberAndStepWithoutClaimingAStopOrDisconnect()
    {
        const string reason = "participant_preparation_failed:100000123:registering:原切房上线的连接或停止授权已变化";
        var member = new MemberViewModel { Online = true };
        member.ApplyHoeingStatus("batch-a", "failed", "联机锄地失败：" + reason, false);
        var text = member.HoeingStartMessage!;
        Assert.Contains("10****123", text);
        Assert.Contains("成员登记", text);
        Assert.Contains("未能确认", text);
        Assert.DoesNotContain("participant_", text);
        Assert.DoesNotContain("100000123", text);
        Assert.DoesNotContain("按下", text);
        Assert.Contains("原因码：participant_preparation_failed", HoeingLogText.Reason(reason, diagnostic: true));
        Assert.Equal("failed", member.HoeingStartPhase);
    }

    [Theory]
    [InlineData("participant_unknown:100000123:running:查询失败：IPC: timeout", "结果未确认", "查询失败：IPC: timeout")]
    [InlineData("participant_takeover_failed:100000123:takeover:忙", "未能接管", "忙")]
    [InlineData("completed_with_task_errors:100000123,100000456", "普通任务出错", "10****123、成员 10****456")]
    [InlineData("registration_timeout", "未收齐", "成员登记")]
    public void KnownReasonsKeepObservedFacts(string raw, string first, string second)
    {
        var text = HoeingLogText.Reason(raw);
        Assert.Contains(first, text);
        Assert.Contains(second, text);
    }

    [Theory]
    [InlineData("future_reason:extra:details")]
    [InlineData("participant_preparation_failed")]
    [InlineData("配置未找到：D:\\sample:other")]
    public void UnknownOrIncompleteReasonsPreserveOriginalText(string raw)
        => Assert.Equal(raw, HoeingLogText.Reason(raw));

    [Fact]
    public void BeginErrorDecodesWrappedReasonAndKeepsUnknownServerDetail()
    {
        var wrapped = new MultiplayerHoeingAssistant.Services.Gateway.GatewayErrorException("internal_error", "previous_batch_active");
        Assert.Contains("上一批", HoeingLogText.BeginError(wrapped));
        Assert.Equal("internal_error", wrapped.Code);
        var unknown = new MultiplayerHoeingAssistant.Services.Gateway.GatewayErrorException("new_code", "来自服务器的详细说明");
        Assert.Equal(unknown.Message, HoeingLogText.BeginError(unknown));
    }

    [Fact]
    public void RegistrationTimeoutNamesOnlyMembersReportedMissingByServer()
    {
        var snapshot = new CoordinatedBatchSnapshot("batch-a", 1, 0, 0, 3, "aborted", "registration_timeout")
            { MissingRegistrationUids = ["100000123"] };
        var line = HoeingLogText.TeamSnapshot(snapshot);
        Assert.Contains("未完成登记：成员 10****123", line);
        Assert.Contains("原因码：registration_timeout", line);
        Assert.Contains("批次=batch-a", line);
        Assert.DoesNotContain("未完成登记：", HoeingLogText.TeamSnapshot(snapshot with { MissingRegistrationUids = [] }));
        Assert.Equal("registration_timeout", snapshot.Reason);
    }

    [Fact]
    public void EmptyOrUnconfirmedResultDoesNotBecomeSuccess()
    {
        Assert.Equal("未提供原因", HoeingLogText.Reason(null));
        Assert.Null(HoeingLogText.Message(null));
        Assert.Equal("本端联机锄地已完成，队友结果单独记录", HoeingLogText.Message("本端联机锄地已完成，队友结果单独记录"));
    }
}
