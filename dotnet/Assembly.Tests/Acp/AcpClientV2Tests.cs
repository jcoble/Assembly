using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Infrastructure.Transcript;
using Assembly.Remote.Record;
using Assembly.Tests.Core.Acp;

namespace Assembly.Tests.Acp;

public sealed class AcpClientV2Tests
{
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(5);
    private static AcpClient Connect(FakeAgent agent) =>
        new(agent.ClientReads, agent.ClientWrites, new AllowOncePolicy(), TranscriptLog.Discard());
    private static Task Update(FakeAgent agent, string update) =>
        agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s","update":UPDATE}}""".Replace("UPDATE", update));
    private static Task Ack(FakeAgent agent, string id) => Update(agent,
        """{"sessionUpdate":"user_message_chunk","messageId":"ID","content":{"type":"text","text":"hi"}}""".Replace("ID", id));
    private const string Running = """{"sessionUpdate":"state_update","state":"running"}""";
    private const string End = """{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}""";
    private const string SteeringCall = """{"protocolVersion":2,"capabilities":{},"_meta":{"steering":{"supported":true}}}""";
    private const string PromptQueue = """{"protocolVersion":2,"info":{"name":"@agentclientprotocol/claude-agent-acp","version":"0.110.1"},"capabilities":{"_meta":{"claudeCode":{"promptQueueing":true}}}}""";
    private static async Task Initialize(FakeAgent agent, AcpClient client, string response)
    {
        var call = client.InitializeAsync(new("fixture", "1"), default);
        await agent.ReplyAsync(await agent.ReadAsync(), response);
        await call.WaitAsync(Bounded);
    }

    [Fact]
    public async Task Prompt_completes_on_its_own_idle_when_updates_race_the_response()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        var run = client.PromptAsync("s", [TextBlock.Of("hi")], default);
        var request = await agent.ReadAsync();
        await Ack(agent, "m-1"); await Update(agent, Running); await Update(agent, End);
        await agent.ReplyAsync(request, """{"messageId":"m-1"}""");
        var result = await run.Ended.WaitAsync(Bounded);
        Assert.Equal(("m-1", "end_turn"), (result.MessageId, result.StopReason));
        Assert.Equal("m-1", await run.Inserted.WaitAsync(Bounded));
    }

    [Fact]
    public async Task Two_prompts_complete_in_insertion_order()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        var first = client.PromptAsync("s", [TextBlock.Of("first")], default);
        var r1 = await agent.ReadAsync();
        var second = client.PromptAsync("s", [TextBlock.Of("second")], default);
        var r2 = await agent.ReadAsync();
        await Ack(agent, "m-1"); await Update(agent, Running); await Update(agent, End);
        await Ack(agent, "m-2"); await Update(agent, Running); await Update(agent, End);
        // Reverse the responses to exercise the independent id bindings.
        await agent.ReplyAsync(r2, """{"messageId":"m-2"}""");
        await agent.ReplyAsync(r1, """{"messageId":"m-1"}""");
        Assert.Equal("m-1", (await first.Ended.WaitAsync(Bounded)).MessageId);
        Assert.Equal("m-2", (await second.Ended.WaitAsync(Bounded)).MessageId);
    }

    [Fact]
    public async Task Repeated_idle_and_running_before_ack_do_not_end_the_prompt()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        var run = client.PromptAsync("s", [TextBlock.Of("hi")], default);
        var request = await agent.ReadAsync();
        await Update(agent, Running); await Ack(agent, "m");
        await Update(agent, """{"sessionUpdate":"state_update","state":"idle"}""");
        await agent.ReplyAsync(request, """{"messageId":"m"}""");
        await run.Inserted.WaitAsync(Bounded);
        Assert.False(run.Ended.IsCompleted);
        await Update(agent, Running); await Update(agent, End);
        Assert.Equal("end_turn", (await run.Ended.WaitAsync(Bounded)).StopReason);
    }

    [Fact]
    public async Task Error_stop_reason_is_a_result_not_an_exception()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        var run = client.PromptAsync("s", [TextBlock.Of("hi")], default); var request = await agent.ReadAsync();
        await Ack(agent, "m");
        await Update(agent, """{"sessionUpdate":"state_update","state":"idle","stopReason":"error","error":{"code":-32603,"message":"oops"}}""");
        await agent.ReplyAsync(request, """{"messageId":"m"}""");
        Assert.Equal(-32603, (await run.Ended.WaitAsync(Bounded)).Error!.Code);
    }

    [Fact]
    public async Task Inserted_completes_at_the_response_and_faults_on_an_error_before_insertion()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        var run = client.PromptAsync("s", [TextBlock.Of("hi")], default); var request = await agent.ReadAsync();
        await agent.ReplyErrorAsync(request, -32000, "Sign in");
        Assert.True((await Assert.ThrowsAsync<JsonRpcException>(() => run.Inserted.WaitAsync(Bounded))).Error.IsAuthRequired);
        await Assert.ThrowsAsync<JsonRpcException>(() => run.Ended.WaitAsync(Bounded));
    }

    [Fact]
    public async Task Steer_prompt_required_is_returned_without_waiting()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent); await Initialize(agent, client, SteeringCall);
        var call = client.Steer("s", [TextBlock.Of("hi")], default).Delivered; var request = await agent.ReadAsync();
        Assert.Equal("promptRequired", request.GetProperty("params").GetProperty("_meta").GetProperty("steering").GetProperty("idleBehavior").GetString());
        await agent.ReplyAsync(request, """{"outcome":"promptRequired"}""");
        Assert.Equal(SteerOutcome.PromptRequired, await call.WaitAsync(Bounded));
    }

    [Theory]
    [InlineData("reply")]
    [InlineData("refused")]
    [InlineData("caller cancelled")]
    public async Task Queueing_steer_is_a_session_prompt_settled_only_by_the_adapter(string answer)
    {
        var agent = new FakeAgent(); await using var client = Connect(agent); await Initialize(agent, client, PromptQueue);
        using var waiting = new CancellationTokenSource();
        var call = client.Steer("s", [TextBlock.Of("also")], waiting.Token).Delivered; var request = await agent.ReadAsync();
        Assert.Equal("session/prompt", request.GetProperty("method").GetString());
        Assert.False(call.IsCompleted);
        switch (answer)
        {
            case "reply":
                await Ack(agent, "m-2"); await agent.ReplyAsync(request, """{"messageId":"m-2"}""");
                Assert.Equal(SteerOutcome.Injected, await call.WaitAsync(Bounded));
                break;
            case "refused":
                await agent.ReplyErrorAsync(request, -32800, "Request cancelled");
                Assert.Equal(SteerOutcome.PromptRequired, await call.WaitAsync(Bounded));
                break;
            default:
                waiting.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Bounded));
                // The wire request was never cancelled: the agent's late answer is still read, and the pipe still works.
                await Ack(agent, "m-2"); await agent.ReplyAsync(request, """{"messageId":"m-2"}""");
                var cancel = client.CancelAsync("s", default);
                Assert.Equal("session/cancel", (await agent.ReadAsync()).GetProperty("method").GetString());
                await Update(agent, """{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled"}""");
                await cancel.WaitAsync(Bounded);
                break;
        }
    }

    [Theory]
    [InlineData("queue echo then reply", "echo:m-2,inserted,idle!,idle")]
    [InlineData("queue reply then echo", "inserted,echo:m-2,idle!,idle")]
    [InlineData("steering call", "inserted,idle!,idle")]
    [InlineData("queue refused", "idle!,idle")]
    [InlineData("steering call, reasonless end", "inserted,idle!,idle")]
    public async Task Steer_insertion_and_prompt_end_are_marked_in_pipe_order(string order, string expected)
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        await Initialize(agent, client, order.StartsWith("steering call", StringComparison.Ordinal) ? SteeringCall : PromptQueue);
        var run = client.PromptAsync("s", [TextBlock.Of("hi")], default); var prompt = await agent.ReadAsync();
        await Ack(agent, "m-1"); await Update(agent, Running); await agent.ReplyAsync(prompt, """{"messageId":"m-1"}""");
        var steer = client.Steer("s", [TextBlock.Of("also")], default); var request = await agent.ReadAsync();
        switch (order)
        {
            case "queue echo then reply": await Ack(agent, "m-2"); await agent.ReplyAsync(request, """{"messageId":"m-2"}"""); break;
            case "queue reply then echo": await agent.ReplyAsync(request, """{"messageId":"m-2"}"""); await Ack(agent, "m-2"); break;
            case "queue refused": await agent.ReplyErrorAsync(request, -32800, "Request cancelled"); break;
            default: await agent.ReplyAsync(request, """{"outcome":"injected"}"""); break;
        }
        // The prompt's end: an active boundary ends on a reasonless idle too; the idle after it ends nothing.
        await Update(agent, order == "steering call, reasonless end" ? """{"sessionUpdate":"state_update","state":"idle"}""" : End);
        await Update(agent, """{"sessionUpdate":"state_update","state":"idle"}""");
        var seen = new List<string>();
        var count = expected.Split(',').Length + 2;
        while (seen.Count < count)
        {
            var update = await client.Updates.ReadAsync().AsTask().WaitAsync(Bounded);
            seen.Add(update.Kind switch
            {
                AcpClient.SteerInsertedKind => update.Update.GetProperty("steerId").GetString() == steer.Id ? "inserted" : "inserted elsewhere",
                "user_message_chunk" => "echo:" + update.Update.GetProperty("messageId").GetString(),
                "state_update" => update.Update.GetProperty("state").GetString() + (update.EndsPrompt ? "!" : ""),
                _ => update.Kind
            });
        }
        Assert.Equal("echo:m-1,running," + expected, string.Join(',', seen));
        Assert.Equal(order == "queue refused" ? SteerOutcome.PromptRequired : SteerOutcome.Injected, await steer.Delivered.WaitAsync(Bounded));
        Assert.Equal("end_turn", (await run.Ended.WaitAsync(Bounded)).StopReason);
    }

    [Fact]
    public async Task Cancel_completes_on_idle_cancelled()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        var call = client.CancelAsync("s", default);
        Assert.Equal("session/cancel", (await agent.ReadAsync()).GetProperty("method").GetString());
        Assert.False(call.IsCompleted);
        await Update(agent, """{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled"}""");
        await call.WaitAsync(Bounded);
    }

    [Fact]
    public async Task Resume_sends_no_replay_by_default_and_start_when_asked()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        foreach (var from in new ReplayFrom?[] { null, ReplayFrom.Start })
        {
            var call = client.ResumeSessionAsync(new("s", "/tmp", [], from), default); var request = await agent.ReadAsync();
            var parameters = request.GetProperty("params");
            Assert.Equal(from is not null, parameters.TryGetProperty("replayFrom", out var replay));
            if (from is not null) Assert.Equal("start", replay.GetProperty("type").GetString());
            await agent.ReplyAsync(request, "{}"); await call.WaitAsync(Bounded);
        }
    }

    [Theory]
    [InlineData("\"sessionId\":\"s\",\"requestId\":3,")]
    [InlineData("")]
    public async Task Elicitation_requires_exactly_one_id(string ids)
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        await agent.SendAsync("""{"jsonrpc":"2.0","id":7,"method":"elicitation/create","params":{IDS"mode":"form","requestedSchema":{}}}""".Replace("IDS", ids));
        Assert.Equal(-32602, (await agent.ReadAsync()).GetProperty("error").GetProperty("code").GetInt32());
    }
    [Fact]
    public async Task Resume_preserves_the_required_current_state_snapshot_before_live_traffic()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        var call = client.ResumeSessionAsync(new("s", "/tmp", []), default); var request = await agent.ReadAsync();
        await Update(agent, Running);
        await agent.ReplyAsync(request, "{}"); await call.WaitAsync(Bounded);
        Assert.Equal("running", (await client.Updates.ReadAsync().AsTask().WaitAsync(Bounded)).Update.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Started_new_turn_is_a_protocol_error_with_prompt_required_steering()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent); await Initialize(agent, client, SteeringCall);
        var call = client.Steer("s", [TextBlock.Of("hi")], default).Delivered; var request = await agent.ReadAsync();
        await agent.ReplyAsync(request, """{"outcome":"startedNewTurn"}""");
        await Assert.ThrowsAsync<JsonRpcException>(() => call.WaitAsync(Bounded));
    }

    [Fact]
    public async Task Agent_initiated_foreground_work_can_ask_permission_without_a_pending_prompt()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        await Update(agent, """{"sessionUpdate":"state_update","state":"requires_action"}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","id":9,"method":"session/request_permission","params":{"sessionId":"s","title":"Read output","subject":{"type":"command","command":"cat output.txt"},"options":[{"optionId":"yes","name":"Allow","kind":"allow_once"}]}}""");
        var response = await agent.ReadAsync();
        Assert.Equal("yes", response.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString());
    }

    [Fact]
    public async Task Idle_settles_permission_even_when_the_prompt_response_is_late()
    {
        var agent = new FakeAgent();
        await using var client = new AcpClient(agent.ClientReads, agent.ClientWrites,
            new WaitUntilCancelledPolicy(), TranscriptLog.Discard());
        var run = client.PromptAsync("s", [TextBlock.Of("hi")], default);
        var request = await agent.ReadAsync();
        await Ack(agent, "m");
        await Update(agent, """{"sessionUpdate":"state_update","state":"requires_action"}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","id":9,"method":"session/request_permission","params":{"sessionId":"s","title":"Read","options":[{"optionId":"yes","name":"Allow","kind":"allow_once"}]}}""");
        await Update(agent, End);
        Assert.Equal("cancelled", (await agent.ReadAsync()).GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString());
        await agent.ReplyAsync(request, """{"messageId":"m"}""");
        await run.Ended.WaitAsync(Bounded);
    }

    [Fact]
    public async Task Config_select_request_uses_the_v2_id_discriminator()
    {
        var agent = new FakeAgent(); await using var client = Connect(agent);
        var setting = client.SetConfigOptionAsync("s", "thought-choice", "high", default);
        var request = await agent.ReadAsync();
        await agent.ReplyAsync(request, """{"configOptions":[]}""");
        await setting.WaitAsync(Bounded);
        var parameters = request.GetProperty("params");
        Assert.Equal("id", parameters.GetProperty("type").GetString());
        Assert.Equal("thought-choice", parameters.GetProperty("configId").GetString());
        Assert.Equal("high", parameters.GetProperty("value").GetString());
    }
}
