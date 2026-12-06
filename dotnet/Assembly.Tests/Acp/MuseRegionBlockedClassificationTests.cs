using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Acp.V2;
using Assembly.Infrastructure.Transcript;
using Assembly.Remote.Record;
using Assembly.Tests.Core.Acp;

namespace Assembly.Tests.Acp;

public sealed class MuseRegionBlockedClassificationTests
{
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(5);
    private const string MuseSession = "01a1fb07-ac0e-7643-9237-67d62364b5f2";

    [Fact]
    public async Task Replayed_muse_model_error_classifies_as_region_blocked_while_preserving_jsonrpc_code()
    {
        var agent = new FakeAgent();
        await using var client = new AcpClient(agent.ClientReads, agent.ClientWrites, new AllowOncePolicy(), TranscriptLog.Discard());
        var recording = new V1Recording(agent, "acp-v1/muse-resume.jsonl");

        var init = client.InitializeAsync(new("fixture", "1"), default);
        await recording.PlayToReplyAsync(1);
        await init.WaitAsync(Bounded);

        var resume = client.ResumeSessionAsync(new(MuseSession, "/fixture", []), default);
        await recording.PlayToReplyAsync(2);
        await resume.WaitAsync(Bounded);

        var setModel = client.SetConfigOptionAsync(MuseSession, "model", "muse-spark-1.3", default);
        await recording.PlayToReplyAsync(3);
        await setModel.WaitAsync(Bounded);

        var run = client.PromptAsync(MuseSession, [TextBlock.Of("recorded")], default);
        await recording.PlayToReplyAsync(4);

        var error = await Assert.ThrowsAsync<JsonRpcException>(() => run.Inserted.WaitAsync(Bounded));
        Assert.Equal(JsonRpcException.InternalError, error.Code);
        Assert.True(error.Error.IsRegionBlocked);

        var failed = UpdateReader.TurnFailure(error, 12345);
        Assert.Equal("region_blocked", failed.Code);
        Assert.Contains("does not exist or you lack access", failed.Message, StringComparison.OrdinalIgnoreCase);

        // Unrelated -32603 errors without modelError + region phrase keep numeric "-32603".
        using var unrelatedDoc = JsonDocument.Parse("""{"error":{"kind":"rateLimit","message":"too many requests"}}""");
        var unrelated = new JsonRpcException(JsonRpcException.InternalError, "too many requests", unrelatedDoc.RootElement.Clone());
        Assert.False(unrelated.Error.IsRegionBlocked);
        Assert.Equal("-32603", UpdateReader.TurnFailure(unrelated, 12346).Code);
    }
}
