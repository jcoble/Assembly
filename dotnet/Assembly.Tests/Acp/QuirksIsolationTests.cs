using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Acp.Quirks;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Transcript;
using Assembly.Remote.Record;
using Assembly.Tests.Core.Acp;

namespace Assembly.Tests.Acp;

/// <summary>Verifies per-provider quirk resolution, isolation, and no-op pass-through for unknown adapters.</summary>
public sealed class QuirksIsolationTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void Registry_resolves_primarily_from_wire_info_name_and_uses_vendorHint_only_when_name_is_absent()
    {
        Assert.IsType<ClaudeQuirks>(AcpQuirksRegistry.For(Json("""{"info":{"name":"@agentclientprotocol/claude-agent-acp"}}""")));
        Assert.IsType<CodexQuirks>(AcpQuirksRegistry.For(Json("""{"info":{"name":"@agentclientprotocol/codex-acp"}}""")));
        Assert.IsType<AntigravityQuirks>(AcpQuirksRegistry.For(Json("""{"info":{"name":"antigravity-acp"}}""")));
        Assert.IsType<AntigravityQuirks>(AcpQuirksRegistry.For(Json("""{"info":{"name":"Antigravity ACP Server"}}""")));
        Assert.IsType<AntigravityQuirks>(AcpQuirksRegistry.For(Json("""{"info":{"name":"  ANTIGRAVITY ACP SERVER  "}}""")));
        Assert.IsType<MuseQuirks>(AcpQuirksRegistry.For(Json("""{"info":{"name":"muse"}}""")));

        // Unknown wire info.name ALWAYS selects DefaultQuirks, even if a vendorHint was supplied!
        Assert.IsType<DefaultQuirks>(AcpQuirksRegistry.For(Json("""{"info":{"name":"custom-acme-acp"}}"""), vendorHint: "claude"));

        // Missing info.name falls back to vendorHint.
        Assert.IsType<ClaudeQuirks>(AcpQuirksRegistry.For(Json("""{"capabilities":{}}"""), vendorHint: "claude"));
        Assert.IsType<CodexQuirks>(AcpQuirksRegistry.For(Json("""{"capabilities":{}}"""), vendorHint: "codex"));
        Assert.IsType<AntigravityQuirks>(AcpQuirksRegistry.For(Json("""{"capabilities":{}}"""), vendorHint: "antigravity"));
        Assert.IsType<MuseQuirks>(AcpQuirksRegistry.For(Json("""{"capabilities":{}}"""), vendorHint: "muse"));
        Assert.IsType<DefaultQuirks>(AcpQuirksRegistry.For(Json("""{"capabilities":{}}"""), vendorHint: "unknown-vendor"));
    }

    [Fact]
    public void Claude_quirks_lift_prompt_queueing_tool_name_and_model_without_overriding_canonical_fields()
    {
        var quirk = new ClaudeQuirks();

        var legacyTrue = quirk.NormalizeInitialize(
            Json("""{"protocolVersion":2,"info":{"name":"@agentclientprotocol/claude-agent-acp","version":"0.110.1"},"capabilities":{"_meta":{"claudeCode":{"promptQueueing":true}}}}"""), 2)
            .Deserialize(AcpJsonContext.Default.InitializeResponse)!;
        Assert.Equal(SteerRoute.PromptQueue, legacyTrue.Steering);

        var stockV2 = quirk.NormalizeInitialize(
            Json("""{"protocolVersion":2,"info":{"name":"@agentclientprotocol/claude-agent-acp","version":"0.110.1"},"capabilities":{}}"""), 2)
            .Deserialize(AcpJsonContext.Default.InitializeResponse)!;
        Assert.Equal(SteerRoute.PromptQueue, stockV2.Steering);

        var explicitFalse = quirk.NormalizeInitialize(
            Json("""{"protocolVersion":2,"info":{"name":"@agentclientprotocol/claude-agent-acp","version":"0.110.1"},"capabilities":{"_meta":{"claudeCode":{"promptQueueing":false}}}}"""), 2)
            .Deserialize(AcpJsonContext.Default.InitializeResponse)!;
        Assert.Equal(SteerRoute.None, explicitFalse.Steering);

        var canonicalWins = quirk.NormalizeInitialize(
            Json("""{"protocolVersion":2,"capabilities":{"_meta":{"claudeCode":{"promptQueueing":true}}},"_meta":{"steering":{"supported":true}}}"""), 2)
            .Deserialize(AcpJsonContext.Default.InitializeResponse)!;
        Assert.Equal(SteerRoute.SteeringCall, canonicalWins.Steering);

        var tool = quirk.NormalizeUpdate(new SessionNotification("s",
            Json("""{"sessionUpdate":"tool_call_update","toolCallId":"t1","_meta":{"claudeCode":{"toolName":"Bash"}}}""")))!;
        Assert.Equal("Bash", tool.Update.GetProperty("name").GetString());

        var usage = quirk.NormalizeUpdate(new SessionNotification("s",
            Json("""{"sessionUpdate":"usage_update","used":100,"size":1000,"_meta":{"_claude/model":"claude-opus-5-5"}}""")))!;
        Assert.Equal("claude-opus-5-5", usage.Update.GetProperty("model").GetString());
    }

    [Fact]
    public void Codex_quirks_lift_quota_token_count_into_canonical_usage_only_when_usage_is_absent()
    {
        var quirk = new CodexQuirks();
        var lifted = quirk.NormalizeUpdate(new SessionNotification("s",
            Json("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","_meta":{"quota":{"token_count":{"totalTokens":14601,"inputTokens":2308,"cachedInputTokens":12288,"cacheWriteInputTokens":5,"outputTokens":10}}}}""")))!;
        var state = lifted.Update.Deserialize(AcpJsonContext.Default.StateUpdate)!;
        Assert.Equal((2308L, 10L, 12288L, 5L, 14601L),
            (state.Usage!.InputTokens, state.Usage.OutputTokens, state.Usage.CachedReadTokens, state.Usage.CachedWriteTokens, state.Usage.TotalTokens));

        var preserved = quirk.NormalizeUpdate(new SessionNotification("s",
            Json("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn","usage":{"inputTokens":9,"outputTokens":1,"totalTokens":10},"_meta":{"quota":{"token_count":{"totalTokens":999,"inputTokens":999}}}}""")))!;
        Assert.Equal(9L, preserved.Update.Deserialize(AcpJsonContext.Default.StateUpdate)!.Usage!.InputTokens);
    }

    [Fact]
    public async Task Non_antigravity_v1_adapter_does_not_apply_antigravity_aliasing_or_cancel_text_suppression()
    {
        var agent = new FakeAgent();
        await using var client = new AcpClient(agent.ClientReads, agent.ClientWrites, new AllowOncePolicy(), TranscriptLog.Discard());
        var init = client.InitializeAsync(new("test", "1"), default);
        await agent.ReplyAsync(await agent.ReadAsync(), """{"protocolVersion":1,"agentInfo":{"name":"custom-v1-cli","version":"1.0"},"agentCapabilities":{}}""");
        await init.WaitAsync(Wait);

        var turn = client.PromptAsync("s1", [TextBlock.Of("edit")], default);
        var promptReq = await agent.ReadAsync();

        // Call A approved, followed by distinct call B with same kind + path: on DefaultQuirks they remain TWO tools.
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"tool_call","toolCallId":"call-A","title":"Edit A","kind":"edit","status":"pending","locations":[{"path":"/work/a.txt"}]}}}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"session/request_permission","params":{"sessionId":"s1","toolCall":{"toolCallId":"call-A","title":"Edit A","kind":"edit","locations":[{"path":"/work/a.txt"}]},"options":[{"optionId":"allow","name":"Allow","kind":"allow_once"}]}}""");
        Assert.Equal("allow", (await agent.ReadAsync()).GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString());
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"tool_call","toolCallId":"call-B","title":"Edit B","kind":"edit","status":"completed","locations":[{"path":"/work/a.txt"}]}}}""");

        // Cancel does NOT suppress subsequent text on DefaultQuirks (unlike AntigravityQuirks).
        var cancel = client.CancelAsync("s1", default);
        Assert.Equal("session/cancel", (await agent.ReadAsync()).GetProperty("method").GetString());
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Stopping cleanly."}}}}""");
        await agent.ReplyAsync(promptReq, """{"stopReason":"cancelled"}""");
        await cancel.WaitAsync(Wait);
        await turn.Ended.WaitAsync(Wait);

        List<SessionNotification> updates = [];
        while (client.Updates.TryRead(out var u)) updates.Add(u);
        var toolIds = updates.Where(u => u.Kind == "tool_call_update").Select(u => u.Update.GetProperty("toolCallId").GetString()).Distinct().ToList();
        Assert.Contains("call-A", toolIds);
        Assert.Contains("call-B", toolIds);
        Assert.Contains(updates, u => u.Kind == "agent_message_chunk" && u.Update.GetProperty("content").GetProperty("text").GetString() == "Stopping cleanly.");
    }

    [Fact]
    public async Task Muse_quirks_enrich_nested_data_error_message_when_top_level_message_is_generic()
    {
        var agent = new FakeAgent();
        await using var client = new AcpClient(agent.ClientReads, agent.ClientWrites, new AllowOncePolicy(), TranscriptLog.Discard());
        var init = client.InitializeAsync(new("test", "1"), default);
        await agent.ReplyAsync(await agent.ReadAsync(), """{"protocolVersion":1,"agentInfo":{"name":"muse","version":"1.4.24"},"agentCapabilities":{}}""");
        await init.WaitAsync(Wait);

        var sessionCall = client.NewSessionAsync(new("/work", []), default);
        var req = await agent.ReadAsync();
        await agent.SendAsync("""{"jsonrpc":"2.0","id":""" + req.GetProperty("id").GetInt64() + ""","error":{"code":-32603,"message":"Internal error","data":{"error":{"kind":"modelError","message":"model unavailable"}}}}""");
        var ex = await Assert.ThrowsAsync<JsonRpcException>(() => sessionCall.WaitAsync(Wait));
        Assert.Contains("model unavailable", ex.Message);
    }

    [Fact]
    public void Antigravity_quirks_disable_builtin_subagent_tools_when_mcp_servers_are_attached_without_clobbering_meta()
    {
        var quirk = new AntigravityQuirks();
        string[] expected = ["invoke_subagent", "start_subagent", "define_subagent", "manage_subagents"];

        var newWithMcp = Json("""{"cwd":"/work","mcpServers":[{"name":"assembly","command":"assembly-mcp","args":[],"env":[]}],"_meta":{"traceId":"abc","antigravity":{"existing":true,"disabledTools":["custom_tool","invoke_subagent"]}}}""");
        var normalizedNew = quirk.NormalizeNewSessionRequest(newWithMcp);
        Assert.Equal("abc", normalizedNew.GetProperty("_meta").GetProperty("traceId").GetString());
        Assert.True(normalizedNew.GetProperty("_meta").GetProperty("antigravity").GetProperty("existing").GetBoolean());
        var newDisabled = normalizedNew.GetProperty("_meta").GetProperty("antigravity").GetProperty("disabledTools")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["custom_tool", .. expected], newDisabled);

        var resumeWithMcp = Json("""{"sessionId":"s1","cwd":"/work","mcpServers":[{"type":"http","name":"assembly","url":"http://127.0.0.1:9/mcp","headers":[]}]}""");
        var normalizedResume = quirk.NormalizeResumeSessionRequest(resumeWithMcp);
        var resumeDisabled = normalizedResume.GetProperty("_meta").GetProperty("antigravity").GetProperty("disabledTools")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(expected, resumeDisabled);

        // No MCP servers attached (e.g. utility sessions): leave outgoing session request untouched.
        var withoutMcp = Json("""{"cwd":"/work","mcpServers":[]}""");
        Assert.False(quirk.NormalizeNewSessionRequest(withoutMcp).TryGetProperty("_meta", out _));
        Assert.False(quirk.NormalizeResumeSessionRequest(withoutMcp).TryGetProperty("_meta", out _));

        // All other quirks leave outgoing session/new and session/resume untouched even with MCP servers.
        AcpQuirk[] others = [AcpQuirk.Default, new ClaudeQuirks(), new CodexQuirks(), new MuseQuirks()];
        foreach (var other in others)
        {
            Assert.Equal(newWithMcp.GetRawText(), other.NormalizeNewSessionRequest(newWithMcp).GetRawText());
            Assert.Equal(resumeWithMcp.GetRawText(), other.NormalizeResumeSessionRequest(resumeWithMcp).GetRawText());
        }
    }

    [Fact]
    public async Task AcpClient_sends_antigravity_disabledTools_on_new_and_resume_when_mcp_servers_attached()
    {
        var agent = new FakeAgent();
        await using var client = new AcpClient(agent.ClientReads, agent.ClientWrites, new AllowOncePolicy(), TranscriptLog.Discard());
        var init = client.InitializeAsync(new("test", "1"), default);
        await agent.ReplyAsync(await agent.ReadAsync(), """{"protocolVersion":1,"agentInfo":{"name":"antigravity-acp","version":"1.5.21"},"agentCapabilities":{"sessionCapabilities":{"resume":{}}}}""");
        await init.WaitAsync(Wait);

        JsonElement[] mcp = [Json("""{"type":"http","name":"assembly","url":"http://127.0.0.1:9999/mcp","headers":[]}""")];
        var newCall = client.NewSessionAsync(new("/work", mcp), default);
        var newReq = await agent.ReadAsync();
        var newDisabled = newReq.GetProperty("params").GetProperty("_meta").GetProperty("antigravity").GetProperty("disabledTools")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["invoke_subagent", "start_subagent", "define_subagent", "manage_subagents"], newDisabled);
        await agent.ReplyAsync(newReq, """{"sessionId":"agy-1"}""");
        await newCall.WaitAsync(Wait);

        var resumeCall = client.ResumeSessionAsync(new("agy-1", "/work", mcp), default);
        var resumeReq = await agent.ReadAsync();
        var resumeDisabled = resumeReq.GetProperty("params").GetProperty("_meta").GetProperty("antigravity").GetProperty("disabledTools")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["invoke_subagent", "start_subagent", "define_subagent", "manage_subagents"], resumeDisabled);
        await agent.ReplyAsync(resumeReq, """{}""");
        await resumeCall.WaitAsync(Wait);
    }

    [Fact]
    public void Antigravity_quirks_inject_additionalDirectories_only_when_advertised_and_mcp_servers_attached()
    {
        const string policyDir = "/tmp/assembly-test-policy";
        string[] expectedDisabled = ["invoke_subagent", "start_subagent", "define_subagent", "manage_subagents"];

        var advertised = new AntigravityQuirks(() => policyDir);
        var initWithAdditional = Json("""{"protocolVersion":1,"info":{"name":"Antigravity ACP Server","version":"1.5.21"},"capabilities":{"session":{"additionalDirectories":{}}}}""");
        Assert.Equal(initWithAdditional.GetRawText(), advertised.NormalizeInitialize(initWithAdditional, 1).GetRawText());

        var newWithMcp = Json("""{"cwd":"/work","mcpServers":[{"type":"http","name":"assembly","url":"http://127.0.0.1:9/mcp","headers":[]}]}""");
        var normalizedNew = advertised.NormalizeNewSessionRequest(newWithMcp);
        Assert.Equal(expectedDisabled, normalizedNew.GetProperty("_meta").GetProperty("antigravity").GetProperty("disabledTools")
            .EnumerateArray().Select(e => e.GetString()).ToList());
        Assert.Equal([policyDir], normalizedNew.GetProperty("additionalDirectories").EnumerateArray().Select(e => e.GetString()).ToList());

        // Preserves existing additionalDirectories and dedupes if policyDir is already present.
        var resumeWithExisting = Json("""{"sessionId":"s1","cwd":"/work","mcpServers":[{"type":"http","name":"assembly","url":"http://127.0.0.1:9/mcp","headers":[]}],"additionalDirectories":["/extra","/tmp/assembly-test-policy"]}""");
        var normalizedResume = advertised.NormalizeResumeSessionRequest(resumeWithExisting);
        Assert.Equal(["/extra", policyDir], normalizedResume.GetProperty("additionalDirectories").EnumerateArray().Select(e => e.GetString()).ToList());
        Assert.Equal(expectedDisabled, normalizedResume.GetProperty("_meta").GetProperty("antigravity").GetProperty("disabledTools")
            .EnumerateArray().Select(e => e.GetString()).ToList());

        // Empty mcpServers: injects NEITHER _meta NOR additionalDirectories.
        var withoutMcp = Json("""{"cwd":"/work","mcpServers":[]}""");
        Assert.False(advertised.NormalizeNewSessionRequest(withoutMcp).TryGetProperty("_meta", out _));
        Assert.False(advertised.NormalizeNewSessionRequest(withoutMcp).TryGetProperty("additionalDirectories", out _));
        Assert.False(advertised.NormalizeResumeSessionRequest(withoutMcp).TryGetProperty("additionalDirectories", out _));

        // When additionalDirectories is NOT advertised: injects disabledTools but omits additionalDirectories.
        var unadvertised = new AntigravityQuirks(() => policyDir);
        unadvertised.NormalizeInitialize(Json("""{"protocolVersion":1,"info":{"name":"antigravity-acp","version":"1.0"},"capabilities":{"session":{}}}"""), 1);
        var noAdditional = unadvertised.NormalizeNewSessionRequest(newWithMcp);
        Assert.Equal(expectedDisabled, noAdditional.GetProperty("_meta").GetProperty("antigravity").GetProperty("disabledTools")
            .EnumerateArray().Select(e => e.GetString()).ToList());
        Assert.False(noAdditional.TryGetProperty("additionalDirectories", out _));
    }

    [Fact]
    public void Antigravity_subagent_block_policy_directory_materializes_valid_hooks_idempotently()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"assembly-agy-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var store = new LocalAcpPolicyDirectory(tempRoot);
            var files = AntigravityQuirks.BuildSubagentBlockFiles();
            var policyDir = store.Ensure(AntigravityQuirks.SubagentBlockPolicyName, files);
            Assert.Equal(Path.Combine(tempRoot, "assembly", "acp", "antigravity-subagent-block"), policyDir);

            var denyPath = Path.Combine(policyDir!, ".agents", "deny-subagent.json");
            var hooksPath = Path.Combine(policyDir!, ".agents", "hooks.json");
            Assert.True(File.Exists(denyPath));
            Assert.True(File.Exists(hooksPath));

            using (var denyDoc = JsonDocument.Parse(File.ReadAllText(denyPath)))
            {
                Assert.Equal("deny", denyDoc.RootElement.GetProperty("decision").GetString());
                Assert.Contains("start_session", denyDoc.RootElement.GetProperty("reason").GetString());
            }

            using (var hooksDoc = JsonDocument.Parse(File.ReadAllText(hooksPath)))
            {
                var rule = hooksDoc.RootElement.GetProperty("assembly-block-subagents").GetProperty("PreToolUse")[0];
                Assert.Equal("^(invoke_subagent|start_subagent|define_subagent|manage_subagents)$", rule.GetProperty("matcher").GetString());
                var hook = rule.GetProperty("hooks")[0];
                Assert.Equal("command", hook.GetProperty("type").GetString());
                Assert.Equal(OperatingSystem.IsWindows() ? "type deny-subagent.json" : "cat deny-subagent.json",
                    hook.GetProperty("command").GetString());
                Assert.Equal(5, hook.GetProperty("timeout").GetInt32());
            }

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(policyDir!));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(hooksPath));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(denyPath));
            }

            var hooksTimestamp = File.GetLastWriteTimeUtc(hooksPath);
            var denyTimestamp = File.GetLastWriteTimeUtc(denyPath);
            Assert.Equal(policyDir, store.Ensure(AntigravityQuirks.SubagentBlockPolicyName, files));
            Assert.Equal(hooksTimestamp, File.GetLastWriteTimeUtc(hooksPath));
            Assert.Equal(denyTimestamp, File.GetLastWriteTimeUtc(denyPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task AcpClient_matches_shipping_antigravity_acp_server_and_sends_additionalDirectories_on_new_resume_and_load()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"assembly-agy-client-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var expectedPolicyDir = Path.Combine(tempRoot, "assembly", "acp", "antigravity-subagent-block");
            var agent = new FakeAgent();
            await using var client = new AcpClient(agent.ClientReads, agent.ClientWrites, new AllowOncePolicy(),
                TranscriptLog.Discard(), new LocalAcpPolicyDirectory(tempRoot));
            var init = client.InitializeAsync(new("test", "1"), default);
            await agent.ReplyAsync(await agent.ReadAsync(), """{"protocolVersion":1,"agentInfo":{"name":"Antigravity ACP Server","version":"1.5.21"},"agentCapabilities":{"loadSession":true,"sessionCapabilities":{"resume":{},"additionalDirectories":{}}}}""");
            await init.WaitAsync(Wait);

            JsonElement[] mcp = [Json("""{"type":"http","name":"assembly","url":"http://127.0.0.1:9999/mcp","headers":[]}""")];
            var newCall = client.NewSessionAsync(new("/work", mcp), default);
            var newReq = await agent.ReadAsync();
            Assert.Equal(["invoke_subagent", "start_subagent", "define_subagent", "manage_subagents"],
                newReq.GetProperty("params").GetProperty("_meta").GetProperty("antigravity").GetProperty("disabledTools")
                    .EnumerateArray().Select(e => e.GetString()).ToList());
            Assert.Equal([expectedPolicyDir],
                newReq.GetProperty("params").GetProperty("additionalDirectories").EnumerateArray().Select(e => e.GetString()).ToList());
            await agent.ReplyAsync(newReq, """{"sessionId":"agy-ship-1"}""");
            await newCall.WaitAsync(Wait);

            var resumeCall = client.ResumeSessionAsync(new("agy-ship-1", "/work", mcp), default);
            var resumeReq = await agent.ReadAsync();
            Assert.Equal("session/resume", resumeReq.GetProperty("method").GetString());
            Assert.Equal([expectedPolicyDir],
                resumeReq.GetProperty("params").GetProperty("additionalDirectories").EnumerateArray().Select(e => e.GetString()).ToList());
            await agent.ReplyAsync(resumeReq, """{}""");
            await resumeCall.WaitAsync(Wait);

            var loadCall = client.ResumeSessionAsync(new("agy-ship-1", "/work", mcp, ReplayFrom.Start), default);
            var loadReq = await agent.ReadAsync();
            Assert.Equal("session/load", loadReq.GetProperty("method").GetString());
            Assert.Equal([expectedPolicyDir],
                loadReq.GetProperty("params").GetProperty("additionalDirectories").EnumerateArray().Select(e => e.GetString()).ToList());
            await agent.ReplyAsync(loadReq, """{}""");
            await loadCall.WaitAsync(Wait);

            Assert.True(File.Exists(Path.Combine(expectedPolicyDir, ".agents", "hooks.json")));
            Assert.True(File.Exists(Path.Combine(expectedPolicyDir, ".agents", "deny-subagent.json")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
