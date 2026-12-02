using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Acp.V2;
using Assembly.Domain.Events;
using Assembly.Infrastructure.Transcript;
using Assembly.Remote.Record;
using Assembly.Tests.Core.Acp;

namespace Assembly.Tests.Acp;

/// <summary>Generic V1 native sub-agent normalization, child cancellation, post-turn child permissions, and resume filtering.</summary>
public sealed class V1SubagentNormalizationTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private sealed class TrackingPolicy : IPermissionPolicy
    {
        public List<RequestPermissionRequest> Asked { get; } = [];
        public List<string> Cancelled { get; } = [];

        public Task<PermissionOutcome> DecideAsync(RequestPermissionRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (Asked) Asked.Add(request);
            var allow = request.Options.FirstOrDefault(o => o.Kind == "allow_once") ?? request.Options[0];
            return Task.FromResult(PermissionOutcome.Selected(allow.OptionId));
        }

        public void Cancelling(string sessionId)
        {
            lock (Cancelled) Cancelled.Add(sessionId);
        }
    }

    private static async Task<AcpClient> StartV1Async(FakeAgent agent, IPermissionPolicy? fallback = null)
    {
        var client = new AcpClient(agent.ClientReads, agent.ClientWrites, fallback ?? new AllowOncePolicy(), TranscriptLog.Discard());
        var call = client.InitializeAsync(new("test", "1"), default);
        await agent.ReplyAsync(await agent.ReadAsync(), """
            {"protocolVersion":1,"agentInfo":{"name":"generic-v1","version":"1.0"},"agentCapabilities":{"sessionCapabilities":{"resume":{}}}}
            """);
        await call.WaitAsync(Wait);
        return client;
    }

    [Fact]
    public async Task All_v1_subagent_shapes_emit_canonical_subagent_update_and_mirrored_child_state_while_Task_stays_a_tool()
    {
        var agent = new FakeAgent();
        await using var client = await StartV1Async(agent);

        // 1. Legacy subagent_spawned with prompt -> subagent_update + session_message + child state_update(running).
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"p1","update":{"sessionUpdate":"subagent_spawned","subagentSessionId":"c1","name":"Reviewer","description":"Checks diff","prompt":"Review file.cs","canCancel":true}}}""");
        // 2. Legacy subagent_state_update -> subagent_update + child state_update(idle/end_turn).
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"p1","update":{"sessionUpdate":"subagent_state_update","subagentSessionId":"c1","state":"completed"}}}""");
        // 3. RFD subagent_update with string state -> subagent_update + child state_update(running).
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"p1","update":{"sessionUpdate":"subagent_update","sessionId":"c2","title":"Helper","state":"running","capabilities":{"cancel":{}}}}}""");
        // 4. Legacy tool_call(kind: subagent) WITH childSessionId -> subagent_update + child state_update.
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"p1","update":{"sessionUpdate":"tool_call","toolCallId":"tc-sub","kind":"subagent","childSessionId":"c3","label":"Explorer","status":"in_progress"}}}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"p1","update":{"sessionUpdate":"tool_call_update","toolCallId":"tc-sub","kind":"subagent","childSessionId":"c3","status":"failed","rawOutput":"boom"}}}""");
        // 5. Generic Task / invoke_subagent tool calls WITHOUT childSessionId MUST remain normal tool_call_update!
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"p1","update":{"sessionUpdate":"tool_call","toolCallId":"tc-task","title":"Task","kind":"other","status":"in_progress"}}}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"p1","update":{"sessionUpdate":"tool_call","toolCallId":"tc-inv","title":"invoke_subagent","kind":"subagent","status":"in_progress"}}}""");

        var seen = new List<SessionNotification>();
        for (var i = 0; i < 13; i++) seen.Add(await client.Updates.ReadAsync().AsTask().WaitAsync(Wait));

        // Verify c1: subagent_update + session_message + mirrored state_update(running), then subagent_update + state_update(idle).
        Assert.Equal(("p1", "subagent_update"), (seen[0].SessionId, seen[0].Kind));
        Assert.Equal(("c1", "Reviewer", "running"), (seen[0].Update.GetProperty("sessionId").GetString(),
            seen[0].Update.GetProperty("title").GetString(), seen[0].Update.GetProperty("state").GetProperty("state").GetString()));
        Assert.Equal(("p1", "session_message"), (seen[1].SessionId, seen[1].Kind));
        Assert.Equal("Review file.cs", seen[1].Update.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(("c1", "state_update"), (seen[2].SessionId, seen[2].Kind));
        Assert.Equal("running", seen[2].Update.GetProperty("state").GetString());

        Assert.Equal(("p1", "subagent_update"), (seen[3].SessionId, seen[3].Kind));
        Assert.Equal(("idle", "end_turn"), (seen[3].Update.GetProperty("state").GetProperty("state").GetString(),
            seen[3].Update.GetProperty("state").GetProperty("stopReason").GetString()));
        Assert.Equal(("c1", "state_update"), (seen[4].SessionId, seen[4].Kind));
        Assert.Equal("idle", seen[4].Update.GetProperty("state").GetString());

        // Verify c2 RFD subagent_update + mirrored state_update.
        Assert.Equal(("p1", "subagent_update"), (seen[5].SessionId, seen[5].Kind));
        Assert.Equal(("c2", "state_update"), (seen[6].SessionId, seen[6].Kind));

        // Verify c3 tool_call(kind: subagent, childSessionId) -> subagent_update + mirrored state_update(error).
        var c3End = seen[9];
        Assert.Equal(("p1", "subagent_update"), (c3End.SessionId, c3End.Kind));
        Assert.Equal("boom", c3End.Update.GetProperty("state").GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(("c3", "state_update"), (seen[10].SessionId, seen[10].Kind));
        Assert.Equal("error", seen[10].Update.GetProperty("stopReason").GetString());

        // Verify generic Task and invoke_subagent without childSessionId remain tool_call_update.
        var reader = new UpdateReader();
        Assert.IsType<ToolCallChanged>(Assert.Single(reader.Read(seen[11])));
        Assert.IsType<ToolCallChanged>(Assert.Single(reader.Read(seen[12])));
        Assert.Equal("Task", seen[11].Update.GetProperty("name").GetString());
        Assert.Equal("invoke_subagent", seen[12].Update.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Child_permission_works_after_parent_prompt_reply_and_cancel_cancels_active_v1_children()
    {
        var agent = new FakeAgent();
        var policy = new TrackingPolicy();
        await using var client = await StartV1Async(agent, policy);
        client.SetSessionPolicy("parent", policy);

        // Parent runs a prompt that spawns an active V1 child, then parent PromptReply ends while child stays running.
        var turn = client.PromptAsync("parent", [TextBlock.Of("spawn")], default);
        var promptReq = await agent.ReadAsync();
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"parent","update":{"sessionUpdate":"subagent_spawned","subagentSessionId":"child-1","name":"Worker","canCancel":true}}}""");
        await agent.ReplyAsync(promptReq, """{"stopReason":"end_turn"}""");
        await turn.Ended.WaitAsync(Wait);

        // Child asks for permission AFTER parent PromptReply ended — must route to parent's policy and be allowed!
        await agent.SendAsync("""{"jsonrpc":"2.0","id":42,"method":"session/request_permission","params":{"sessionId":"child-1","toolCall":{"toolCallId":"ct1","title":"Run check","kind":"execute"},"options":[{"optionId":"allow","name":"Allow","kind":"allow_once"}]}}""");
        var answer = await agent.ReadAsync();
        Assert.Equal(42, answer.GetProperty("id").GetInt32());
        Assert.Equal("allow", answer.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString());
        Assert.Single(policy.Asked);

        // Cancelling the parent cancels the active V1 child: notifies policy.Cancelling(child), sends session/cancel for child, waits for child idle.
        var cancelling = client.CancelAsync("parent", default);
        var cancelReq = await agent.ReadAsync();
        Assert.Equal("session/cancel", cancelReq.GetProperty("method").GetString());
        Assert.Equal("child-1", cancelReq.GetProperty("params").GetProperty("sessionId").GetString());
        Assert.Contains("child-1", policy.Cancelled);
        Assert.False(cancelling.IsCompleted);

        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"parent","update":{"sessionUpdate":"subagent_state_update","subagentSessionId":"child-1","state":"cancelled"}}}""");
        await cancelling.WaitAsync(Wait);
    }

    [Fact]
    public async Task Non_replay_parent_resume_suppresses_child_updates_while_resuming()
    {
        var agent = new FakeAgent();
        await using var client = await StartV1Async(agent);
        // Announce child before resuming, then resume without ReplayFrom: child updates arriving during resume must be dropped.
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"parent","update":{"sessionUpdate":"subagent_spawned","subagentSessionId":"child-2","name":"Bg"}}}""");
        await client.Updates.ReadAsync().AsTask().WaitAsync(Wait); // subagent_update on parent
        await client.Updates.ReadAsync().AsTask().WaitAsync(Wait); // mirrored state_update on child-2

        var resume = client.ResumeSessionAsync(new("parent", "/work", []), default);
        var req = await agent.ReadAsync();
        Assert.Equal("session/resume", req.GetProperty("method").GetString());
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"parent","update":{"sessionUpdate":"subagent_spawned","subagentSessionId":"child-3","name":"Replayed"}}}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"child-3","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"stale"}}}}""");
        await agent.ReplyAsync(req, "{}");
        await resume.WaitAsync(Wait);

        Assert.False(client.Updates.TryRead(out _));
    }

    [Fact]
    public async Task Cancel_on_idle_session_or_non_cancellable_child_does_not_poison_future_permissions()
    {
        var agent = new FakeAgent();
        var policy = new TrackingPolicy();
        await using var client = await StartV1Async(agent, policy);
        client.SetSessionPolicy("parent", policy);

        // Case 1: Cancel on an idle V1 child must not leave _cancelRequested=true / _work cancelled for the next turn.
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"parent","update":{"sessionUpdate":"subagent_spawned","subagentSessionId":"child-idle","name":"IdleWorker","canCancel":true}}}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"parent","update":{"sessionUpdate":"subagent_state_update","subagentSessionId":"child-idle","state":"completed"}}}""");
        for (var i = 0; i < 4; i++) await client.Updates.ReadAsync().AsTask().WaitAsync(Wait);

        await client.CancelAsync("child-idle", default).WaitAsync(Wait);

        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"parent","update":{"sessionUpdate":"subagent_state_update","subagentSessionId":"child-idle","state":"running"}}}""");
        for (var i = 0; i < 2; i++) await client.Updates.ReadAsync().AsTask().WaitAsync(Wait);

        await agent.SendAsync("""{"jsonrpc":"2.0","id":71,"method":"session/request_permission","params":{"sessionId":"child-idle","toolCall":{"toolCallId":"ct-idle","title":"Run after idle cancel","kind":"execute"},"options":[{"optionId":"allow","name":"Allow","kind":"allow_once"}]}}""");
        var childAnswer = await agent.ReadAsync();
        Assert.Equal(71, childAnswer.GetProperty("id").GetInt32());
        Assert.Equal("allow", childAnswer.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString());

        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"parent","update":{"sessionUpdate":"subagent_state_update","subagentSessionId":"child-idle","state":"completed"}}}""");
        for (var i = 0; i < 2; i++) await client.Updates.ReadAsync().AsTask().WaitAsync(Wait);

        // Case 2: Cancel on an idle parent with a non-cancellable active child must not poison parent or child _work.
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"parent","update":{"sessionUpdate":"subagent_spawned","subagentSessionId":"child-nocancel","name":"Unstoppable","canCancel":false}}}""");
        for (var i = 0; i < 2; i++) await client.Updates.ReadAsync().AsTask().WaitAsync(Wait);

        await client.CancelAsync("parent", default).WaitAsync(Wait);

        await agent.SendAsync("""{"jsonrpc":"2.0","id":72,"method":"session/request_permission","params":{"sessionId":"child-nocancel","toolCall":{"toolCallId":"ct-nc","title":"Child ask","kind":"execute"},"options":[{"optionId":"allow","name":"Allow","kind":"allow_once"}]}}""");
        var noCancelChildAnswer = await agent.ReadAsync();
        Assert.Equal(72, noCancelChildAnswer.GetProperty("id").GetInt32());
        Assert.Equal("allow", noCancelChildAnswer.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString());

        // Parent's own next turn permission also remains healthy.
        var turn = client.PromptAsync("parent", [TextBlock.Of("next")], default);
        var promptReq = await agent.ReadAsync();
        await agent.SendAsync("""{"jsonrpc":"2.0","id":73,"method":"session/request_permission","params":{"sessionId":"parent","toolCall":{"toolCallId":"pt-1","title":"Parent ask","kind":"execute"},"options":[{"optionId":"allow","name":"Allow","kind":"allow_once"}]}}""");
        var parentAnswer = await agent.ReadAsync();
        Assert.Equal(73, parentAnswer.GetProperty("id").GetInt32());
        Assert.Equal("allow", parentAnswer.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString());
        await agent.ReplyAsync(promptReq, """{"stopReason":"end_turn"}""");
        await turn.Ended.WaitAsync(Wait);
    }
}
