using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Acp.V1;
using Assembly.Application.Common.Acp.V2;
using Assembly.Application.Common.Agents;
using Assembly.Application.Features.Preferences;
using Assembly.Domain.Events;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Transcript;
using Assembly.Remote.Record;
using Assembly.Tests.Core.Acp;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Acp;

/// <summary>Generic ACP V1 ↔ V2 protocol normalization (zero provider-specific logic).</summary>
public sealed class V1NormalizationTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static AcpClient Connect(FakeAgent agent, IPermissionPolicy? policy = null) =>
        new(agent.ClientReads, agent.ClientWrites, policy ?? new AllowOncePolicy(), TranscriptLog.Discard());

    private static string Compact(string json) =>
        System.Text.Json.Nodes.JsonNode.Parse(json)!.ToJsonString();

    private static async Task<InitializeResponse> InitV1Async(FakeAgent agent, AcpClient client,
        string? replyJson = null)
    {
        var call = client.InitializeAsync(new("test", "1"), terminalAuthentication: true, cancellationToken: default);
        var req = await agent.ReadAsync();
        Assert.Equal("initialize", req.GetProperty("method").GetString());
        await agent.ReplyAsync(req, Compact(replyJson ?? """
            {
              "protocolVersion": 1,
              "agentInfo": { "name": "generic-v1-cli", "version": "1.0.0" },
              "agentCapabilities": {
                "loadSession": true,
                "promptCapabilities": { "image": true, "audio": false, "embeddedContext": true, "_meta": { "vendor": "x" } },
                "mcpCapabilities": { "http": true, "sse": true, "acp": true },
                "sessionCapabilities": { "list": {}, "resume": {}, "close": {}, "delete": {}, "additionalDirectories": {} },
                "auth": { "logout": {} },
                "_meta": { "top": true }
              },
              "authMethods": [
                { "id": "agent-oauth", "name": "Sign in" },
                { "id": "cli-term", "name": "Terminal", "type": "terminal", "args": ["--login"], "env": { "LOGIN_MODE": "1", "TERM_AUTH": "yes" } }
              ]
            }
            """));
        return await call.WaitAsync(Wait);
    }

    private static List<SessionNotification> Drain(AcpClient client)
    {
        List<SessionNotification> list = [];
        while (client.Updates.TryRead(out var u)) list.Add(u);
        return list;
    }

    [Fact]
    public async Task Initialize_normalizes_capabilities_auth_env_snake_case_and_rejects_unknown_versions()
    {
        var agent = new FakeAgent();
        await using var client = Connect(agent);
        var init = await InitV1Async(agent, client);

        Assert.Equal(ProtocolShape.Version1, client.DetectedProtocolVersion);
        Assert.Equal(("generic-v1-cli", "1.0.0"), (init.Info?.Name, init.Info?.Version));
        Assert.True(init.AcceptsImages);
        Assert.True(init.CanDelete);
        Assert.True(init.CanLogout);

        var caps = init.Capabilities;
        Assert.False(caps.TryGetProperty("loadSession", out _));
        Assert.False(caps.TryGetProperty("promptCapabilities", out _));
        Assert.False(caps.TryGetProperty("mcpCapabilities", out _));
        Assert.False(caps.TryGetProperty("sessionCapabilities", out _));
        Assert.True(caps.TryGetProperty("_meta", out var topMeta) && topMeta.GetProperty("top").GetBoolean());

        var session = caps.GetProperty("session");
        Assert.False(session.TryGetProperty("list", out _));
        Assert.False(session.TryGetProperty("resume", out _));
        Assert.False(session.TryGetProperty("close", out _));
        Assert.Equal(JsonValueKind.Object, session.GetProperty("additionalDirectories").ValueKind);

        var prompt = session.GetProperty("prompt");
        Assert.Equal(JsonValueKind.Object, prompt.GetProperty("image").ValueKind);
        Assert.Equal(JsonValueKind.Object, prompt.GetProperty("embeddedContext").ValueKind);
        Assert.False(prompt.TryGetProperty("audio", out _));
        Assert.Equal("x", prompt.GetProperty("_meta").GetProperty("vendor").GetString());

        var mcp = session.GetProperty("mcp");
        Assert.Equal(JsonValueKind.Object, mcp.GetProperty("stdio").ValueKind);
        Assert.Equal(JsonValueKind.Object, mcp.GetProperty("http").ValueKind);
        Assert.Equal(JsonValueKind.Object, mcp.GetProperty("acp").ValueKind);
        Assert.False(mcp.TryGetProperty("sse", out _));

        // Terminal auth method with V1 env object survives AuthMethodsConverter as V2 [{name, value}].
        Assert.Equal(2, init.AuthMethods.Count);
        Assert.Equal(("agent-oauth", "agent"), (init.AuthMethods[0].MethodId, init.AuthMethods[0].Type));
        var term = init.AuthMethods[1];
        Assert.Equal(("cli-term", "terminal"), (term.MethodId, term.Type));
        Assert.NotNull(term.Env);
        Assert.Contains(new AuthEnv("LOGIN_MODE", "1"), term.Env);
        Assert.Contains(new AuthEnv("TERM_AUTH", "yes"), term.Env);

        // Snake-case aliases + missing protocolVersion with agent_capabilities still normalize cleanly.
        using var snakeDoc = JsonDocument.Parse("""
            {"agent_info":{"name":"snake-cli","version":"0.2"},"agent_capabilities":{"load_session":true,"prompt_capabilities":{"image":true,"embedded_context":true},"mcp_capabilities":{"http":false,"sse":true},"session_capabilities":{"resume":{},"delete":{}}}}
            """);
        Assert.Equal(ProtocolShape.Version1, ProtocolShape.Of(snakeDoc.RootElement));
        var (snakeNorm, snakeCaps) = InitializeNormalizer.NormalizeWithCapabilities(snakeDoc.RootElement);
        Assert.True(snakeCaps.CanLoad);
        Assert.True(snakeCaps.CanResume);
        Assert.False(snakeCaps.CanClose);
        Assert.Equal("snake-cli", snakeNorm.GetProperty("info").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Object, snakeNorm.GetProperty("capabilities").GetProperty("session").GetProperty("prompt").GetProperty("embeddedContext").ValueKind);
        Assert.False(snakeNorm.GetProperty("capabilities").GetProperty("session").GetProperty("mcp").TryGetProperty("http", out _));

        // Empty object or unsupported version is rejected with -32022.
        using var badDoc = JsonDocument.Parse("""{"protocolVersion":99,"capabilities":{}}""");
        Assert.Equal(99, ProtocolShape.Of(badDoc.RootElement));
        using var emptyDoc = JsonDocument.Parse("{}");
        var badAgent = new FakeAgent();
        await using var badClient = Connect(badAgent);
        var badCall = badClient.InitializeAsync(new("test", "1"), default);
        await badAgent.ReplyAsync(await badAgent.ReadAsync(), emptyDoc.RootElement.GetRawText());
        Assert.Equal(-32022, (await Assert.ThrowsAsync<JsonRpcException>(() => badCall.WaitAsync(Wait))).Code);
    }

    [Fact]
    public async Task Opt_in_shared_adapter_v1_reconnect_sends_canonical_v1_client_capabilities()
    {
        var launcher = new FakeLauncher
        {
            Agents = [new("custom-v1", "Custom V1", "custom-v1-cli", [], null)],
        };
        await using var shared = new SharedAdapter(launcher, "custom-v1", TimeProvider.System, TextWriter.Null,
            reconnectV1ClientCapabilities: true);

        var getting = shared.GetAsync(new StageTimes(TimeProvider.System), default);
        var first = await launcher.NextAsync();
        var initV2 = await first.ReadAsync("initialize");
        Assert.Equal(2, initV2.GetProperty("params").GetProperty("protocolVersion").GetInt32());
        await first.ReplyAsync(initV2, """{"protocolVersion":1,"agentInfo":{"name":"custom-v1","version":"1.0"},"agentCapabilities":{"loadSession":true}}""");

        var second = await launcher.NextAsync();
        var initV1 = await second.ReadAsync("initialize");
        var p = initV1.GetProperty("params");
        Assert.Equal(1, p.GetProperty("protocolVersion").GetInt32());
        Assert.Equal("assembly-backend", p.GetProperty("clientInfo").GetProperty("name").GetString());
        var clientCaps = p.GetProperty("clientCapabilities");
        Assert.Equal(JsonValueKind.Object, clientCaps.GetProperty("plan").ValueKind);
        Assert.Equal(JsonValueKind.Object, clientCaps.GetProperty("subagents").ValueKind);
        Assert.Equal(JsonValueKind.Object, clientCaps.GetProperty("session").GetProperty("compaction").ValueKind);
        Assert.Equal(JsonValueKind.Object, clientCaps.GetProperty("session").GetProperty("notices").ValueKind);

        await second.ReplyAsync(initV1, """{"protocolVersion":1,"agentInfo":{"name":"custom-v1","version":"1.0"},"agentCapabilities":{"loadSession":true}}""");
        var running = await getting.WaitAsync(Wait);
        Assert.True(first.Disposed);
        Assert.Equal(2, launcher.Launches);
        await shared.ReleaseAsync(running);

        var builtWithTerminal = InitializeNormalizer.BuildV1InitializeRequest(new("c", "1"), terminalAuthentication: true);
        Assert.True(builtWithTerminal.GetProperty("clientCapabilities").GetProperty("auth").GetProperty("terminal").GetBoolean());
    }

    [Fact]
    public async Task Session_setup_config_legacy_modes_commands_and_load_replay_normalize_bidirectionally()
    {
        var agent = new FakeAgent();
        await using var client = Connect(agent);
        await InitV1Async(agent, client, """
            {
              "protocolVersion": 1,
              "agentInfo": { "name": "generic-v1", "version": "1.0" },
              "agentCapabilities": { "loadSession": true, "sessionCapabilities": {} }
            }
            """);

        // Outgoing NewSessionRequest normalizes V2 stdio MCP server to V1 (omits type, ensures args/env).
        using var mcpStdio = JsonDocument.Parse("""{"type":"stdio","name":"fs","command":"/usr/bin/mcp"}""");
        using var mcpHttp = JsonDocument.Parse("""{"type":"http","name":"remote","url":"https://example.test/mcp"}""");
        var newCall = client.NewSessionAsync(new("/work", [mcpStdio.RootElement.Clone(), mcpHttp.RootElement.Clone()]), default);
        var newReq = await agent.ReadAsync();
        var servers = newReq.GetProperty("params").GetProperty("mcpServers");
        Assert.False(servers[0].TryGetProperty("type", out _));
        Assert.Equal(JsonValueKind.Array, servers[0].GetProperty("args").ValueKind);
        Assert.Equal(JsonValueKind.Array, servers[0].GetProperty("env").ValueKind);
        Assert.Equal(JsonValueKind.Array, servers[1].GetProperty("headers").ValueKind);

        await agent.ReplyAsync(newReq, Compact("""
            {
              "sessionId": "s1",
              "modes": {
                "currentModeId": "ask",
                "availableModes": [
                  { "id": "ask", "name": "Ask", "description": "Prompt before tools" },
                  { "id": "code", "name": "Code" }
                ]
              },
              "configOptions": [
                { "id": "model", "group": "g1", "category": "model", "type": "select", "name": "Model", "currentValue": "m1", "options": [{ "value": "m1", "name": "M1" }] }
              ],
              "availableCommands": [
                { "name": "search", "description": "Search", "input": { "hint": "query" } }
              ]
            }
            """));
        var created = await newCall.WaitAsync(Wait);
        Assert.Equal("s1", created.SessionId);
        Assert.Equal(2, created.ConfigOptions.GetArrayLength());
        Assert.Equal(("model", "g1"), (created.ConfigOptions[0].GetProperty("configId").GetString(), created.ConfigOptions[0].GetProperty("groupId").GetString()));
        Assert.Equal(("mode", "ask"), (created.ConfigOptions[1].GetProperty("configId").GetString(), created.ConfigOptions[1].GetProperty("currentValue").GetString()));
        Assert.Equal("command", created.AvailableCommands[0].GetProperty("type").GetString());
        Assert.Equal("text", created.AvailableCommands[0].GetProperty("input").GetProperty("type").GetString());

        // SetConfigOption omits "type":"id" for V1 string selects.
        var setModel = client.SetConfigOptionAsync("s1", "model", "m1", default);
        var setModelReq = await agent.ReadAsync();
        Assert.Equal("session/set_config_option", setModelReq.GetProperty("method").GetString());
        Assert.False(setModelReq.GetProperty("params").TryGetProperty("type", out _));
        await agent.ReplyAsync(setModelReq, """{"configOptions":[{"id":"model","category":"model","type":"select","name":"Model","currentValue":"m1","options":[{"value":"m1","name":"M1"}]}]}""");
        var setModelResp = await setModel.WaitAsync(Wait);
        Assert.Equal(2, setModelResp.ConfigOptions.GetArrayLength()); // synthetic mode option preserved

        // Setting synthetic legacy mode routes to session/set_mode and returns canonical SetConfigOptionResponse.
        var setMode = client.SetConfigOptionAsync("s1", "mode", "code", default);
        var setModeReq = await agent.ReadAsync();
        Assert.Equal("session/set_mode", setModeReq.GetProperty("method").GetString());
        Assert.Equal("code", setModeReq.GetProperty("params").GetProperty("modeId").GetString());
        await agent.ReplyAsync(setModeReq, "{}");
        var setModeResp = await setMode.WaitAsync(Wait);
        Assert.Equal("code", setModeResp.ConfigOptions[1].GetProperty("currentValue").GetString());

        // current_mode_update translates into canonical config_option_update with updated mode value.
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"current_mode_update","currentModeId":"ask"}}}""");
        var modeUpdate = await client.Updates.ReadAsync().AsTask().WaitAsync(Wait);
        Assert.Equal("config_option_update", modeUpdate.Kind);
        Assert.Equal("ask", modeUpdate.Update.GetProperty("configOptions")[1].GetProperty("currentValue").GetString());

        // Resume with ReplayFrom.Start uses session/load, strips replayFrom, forwards replay chunks, and emits replay_complete.
        var resumeReplay = client.ResumeSessionAsync(new("s1", "/work", [], ReplayFrom.Start), default);
        var loadReq = await agent.ReadAsync();
        Assert.Equal("session/load", loadReq.GetProperty("method").GetString());
        Assert.False(loadReq.GetProperty("params").TryGetProperty("replayFrom", out _));
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"history"},"_meta":{"replay":true}}}}""");
        await agent.ReplyAsync(loadReq, "{}");
        await resumeReplay.WaitAsync(Wait);
        var replayed = Drain(client);
        Assert.Equal(["agent_message_chunk", "replay_complete"], replayed.Select(u => u.Kind));

        // Non-replay resume on load-only V1 adapter suppresses pre-reply updates.
        var resumeQuiet = client.ResumeSessionAsync(new("s1", "/work", []), default);
        var loadQuietReq = await agent.ReadAsync();
        Assert.Equal("session/load", loadQuietReq.GetProperty("method").GetString());
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"suppressed"}}}}""");
        await agent.ReplyAsync(loadQuietReq, "{}");
        await resumeQuiet.WaitAsync(Wait);
        Assert.Empty(Drain(client));
    }

    [Fact]
    public async Task Tool_updates_preserve_name_strip_nulls_clamp_lines_diff_ops_and_normalize_plans_terminals_usage_and_compaction()
    {
        var agent = new FakeAgent();
        await using var client = Connect(agent);
        await InitV1Async(agent, client);

        // 1. Creation synthesizes name; subsequent patch with new title + null fields must NOT overwrite name or clear fields.
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Read file","kind":"read","status":"pending","locations":[{"path":"/a.cs","line":0}],"content":{"type":"diff","path":"/empty.txt","newText":""}}}}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"tool_call_update","toolCallId":"t1","title":"Reading 50%","status":"in_progress","locations":null,"content":null,"rawInput":null}}}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed","content":[{"type":"diff","path":"/gone.txt","oldText":""}]}}}""");

        // 2. Repeated tool_call on already-seen ID resets omitted fields cleanly.
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Restarted","status":"pending"}}}""");

        // 3. Terminal metadata with CR/LF split across chunks + unrelated _meta preserved.
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"tool_call","toolCallId":"cmd1","title":"Run","kind":"execute","status":"in_progress","_meta":{"keep":"yes","terminal_info":{"terminal_id":"term1","command":"ls","cwd":"/work","cols":80,"rows":24},"terminal_output_delta":{"terminal_id":"term1","data":"line1\npart\r"}}}}}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"tool_call_update","toolCallId":"cmd1","status":"completed","_meta":{"terminal_output_delta":{"terminal_id":"term1","data":"\nline3\n"},"terminal_exit":{"terminal_id":"term1","exit_code":0,"signal":null}}}}}""");

        // 4. Legacy plan, token_count, context_compaction.
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"plan","entries":[{"content":"Step 1","priority":"high","status":"pending"}]}}}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"token_count","used":1200,"size":200000}}}""");
        await agent.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"context_compaction","trigger":"auto","pre_tokens":100000,"post_tokens":20000}}}""");

        var updates = new List<SessionNotification>();
        for (var i = 0; i < 13; i++) updates.Add(await client.Updates.ReadAsync().AsTask().WaitAsync(Wait));

        // Verify tool normalization through V2 UpdateReader.
        var reader = new UpdateReader();
        var t1Create = Assert.IsType<ToolCallChanged>(Assert.Single(reader.Read(updates[0])));
        Assert.Equal("Read file", t1Create.Fields.Name);
        Assert.Equal(1, updates[0].Update.GetProperty("locations")[0].GetProperty("line").GetInt32());
        var addDiff = updates[0].Update.GetProperty("content")[0];
        Assert.Equal("add", addDiff.GetProperty("changes")[0].GetProperty("operation").GetString());
        Assert.False(addDiff.TryGetProperty("patch", out _)); // empty-file add keeps changes without patch

        var t1Patch = Assert.IsType<ToolCallChanged>(Assert.Single(reader.Read(updates[1])));
        Assert.Equal("Read file", t1Patch.Fields.Name); // NOT overwritten by progress title!
        Assert.Equal("Reading 50%", t1Patch.Fields.Title);
        Assert.Equal(["/a.cs"], t1Patch.Fields.Paths); // null patch stripped, so locations survived!
        Assert.Single(t1Patch.Fields.Diffs!); // null content stripped, so diff survived!

        var t1Done = Assert.IsType<ToolCallChanged>(Assert.Single(reader.Read(updates[2])));
        Assert.Equal("delete", updates[2].Update.GetProperty("content")[0].GetProperty("changes")[0].GetProperty("operation").GetString());
        Assert.Equal("Read file", t1Done.Fields.Name);

        var t1Restart = Assert.IsType<ToolCallChanged>(Assert.Single(reader.Read(updates[3])));
        Assert.Equal("Restarted", t1Restart.Fields.Title);
        Assert.Null(t1Restart.Fields.Paths); // omitted fields cleared on repeated tool_call!
        Assert.Null(t1Restart.Fields.Diffs);

        // Verify terminal extraction + stateful CR/LF across chunks + preserved _meta.keep.
        var termUpdates = updates.Where(u => u.Kind is "terminal_update" or "terminal_output_chunk").ToList();
        Assert.Equal("terminal_update", termUpdates[0].Kind);
        Assert.Equal("ls", termUpdates[0].Update.GetProperty("command").GetString());
        var cmdCreate = updates.First(u => u.Kind == "tool_call_update" && u.Update.GetProperty("toolCallId").GetString() == "cmd1");
        Assert.Equal("yes", cmdCreate.Update.GetProperty("_meta").GetProperty("keep").GetString());
        Assert.False(cmdCreate.Update.GetProperty("_meta").TryGetProperty("terminal_info", out _));
        var chunks = termUpdates.Where(u => u.Kind == "terminal_output_chunk")
            .Select(u => Encoding.UTF8.GetString(Convert.FromBase64String(u.Update.GetProperty("data").GetString()!)))
            .ToArray();
        Assert.Equal(["line1\r\npart\r", "\nline3\r\n"], chunks); // \r + \n across chunk boundary did NOT double into \r\r\n!
        Assert.Equal(0L, termUpdates[^1].Update.GetProperty("exitStatus").GetProperty("exitCode").GetInt64());

        // Verify plan, usage_update, compaction_update.
        var plan = updates.Single(u => u.Kind == "plan_update");
        Assert.Equal("items", plan.Update.GetProperty("plan").GetProperty("type").GetString());
        Assert.Equal("v1:plan", plan.Update.GetProperty("plan").GetProperty("planId").GetString());
        var usage = updates.Single(u => u.Kind == "usage_update");
        Assert.Equal((1200L, 200000L), (usage.Update.GetProperty("used").GetInt64(), usage.Update.GetProperty("size").GetInt64()));
        var compact = updates.Single(u => u.Kind == "compaction_update");
        Assert.Equal(("completed", 100000L, 20000L), (compact.Update.GetProperty("status").GetString(),
            compact.Update.GetProperty("preTokens").GetInt64(), compact.Update.GetProperty("postTokens").GetInt64()));
    }

    [Fact]
    public async Task Deterministic_v1_message_ids_make_AcpUtilityModel_succeed_on_v1_adapters()
    {
        using var db = new TempDatabase();
        using var database = TestDatabase.Open(db.Path);
        var preferences = new PreferenceStore(database);
        var wire = new FakeAgent();
        var model = new AcpUtilityModel([new("v1-cli", "V1 CLI", "v1-cli", [], null)], () => preferences.Read("utilityModel"),
            TimeProvider.System, TextWriter.Null, (_, permissions) => new UtilityLink(wire, permissions));

        var completing = model.CompleteAsync("Summarize", default);
        await wire.ReplyAsync(await wire.ReadAsync(), """{"protocolVersion":1,"agentInfo":{"name":"v1-cli","version":"1"},"agentCapabilities":{}}""");
        await wire.ReplyAsync(await wire.ReadAsync(), """{"sessionId":"u1"}""");
        var prompt = await wire.ReadAsync();
        await wire.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"u1","update":{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"thinking"}}}}""");
        await wire.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"u1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hello "}}}}""");
        await wire.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"u1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"world"}}}}""");
        await wire.ReplyAsync(prompt, """{"stopReason":"end_turn"}""");
        var close = await wire.ReadAsync();
        await wire.ReplyAsync(close, "{}");

        var result = await completing.WaitAsync(Wait);
        Assert.Equal(new UtilityResult(UtilityStatus.Succeeded, "Hello world", null), result);
    }

    [Fact]
    public void Permission_normalizer_handles_json_null_title_permission_prompt_meta_and_full_tool_normalization()
    {
        using var nullTitle = JsonDocument.Parse("""
            {
              "sessionId": "s1",
              "toolCall": {
                "toolCallId": "c1",
                "title": null,
                "kind": "edit",
                "locations": [{ "path": "/f.cs", "line": 0 }],
                "content": { "type": "diff", "path": "/f.cs", "oldText": "a\n", "newText": "b\n" }
              },
              "options": [{ "optionId": "allow", "name": "Allow", "kind": "allow_once" }]
            }
            """);
        var normalizedNull = PermissionNormalizer.Normalize(nullTitle.RootElement);
        Assert.Equal("", normalizedNull.GetProperty("title").GetString());
        var tool = normalizedNull.GetProperty("subject").GetProperty("toolCall");
        Assert.Equal("edit", tool.GetProperty("name").GetString());
        Assert.Equal(1, tool.GetProperty("locations")[0].GetProperty("line").GetInt32());
        Assert.Equal("modify", tool.GetProperty("content")[0].GetProperty("changes")[0].GetProperty("operation").GetString());

        using var withPromptMeta = JsonDocument.Parse("""
            {
              "sessionId": "s1",
              "toolCall": { "toolCallId": "c2", "title": "Raw tool title" },
              "_meta": { "permission_prompt": { "title": "Approve write?", "description": "Writes config.json" }, "extra": 1 },
              "options": [{ "optionId": "allow", "name": "Allow", "kind": "allow_once" }]
            }
            """);
        var normalizedMeta = PermissionNormalizer.Normalize(withPromptMeta.RootElement);
        Assert.Equal("Approve write?", normalizedMeta.GetProperty("title").GetString());
        Assert.Equal("Writes config.json", normalizedMeta.GetProperty("description").GetString());
        Assert.False(normalizedMeta.GetProperty("_meta").TryGetProperty("permission_prompt", out _));
        Assert.Equal(1, normalizedMeta.GetProperty("_meta").GetProperty("extra").GetInt32());
    }

    [Fact]
    public void Terminal_anchor_is_reattached_when_followup_tool_update_replaces_content_array()
    {
        var normalizer = new UpdateNormalizer(new SessionNormalizer(), new SubagentNormalizer(), new TerminalNormalizer());

        using var initial = JsonDocument.Parse("""
            {
              "sessionUpdate": "tool_call",
              "toolCallId": "cmd-anchor",
              "title": "Run make",
              "kind": "execute",
              "status": "in_progress",
              "_meta": { "terminal_info": { "terminal_id": "term-anchor", "command": "make" } }
            }
            """);
        var initialOut = normalizer.Normalize(new SessionNotification("s1", initial.RootElement.Clone()));
        var initialTool = Assert.Single(initialOut, u => u.Kind == "tool_call_update");
        Assert.Contains(initialTool.Update.GetProperty("content").EnumerateArray(),
            item => item.GetProperty("type").GetString() == "terminal"
                && item.GetProperty("terminalId").GetString() == "term-anchor");

        using var followup = JsonDocument.Parse("""
            {
              "sessionUpdate": "tool_call_update",
              "toolCallId": "cmd-anchor",
              "status": "completed",
              "content": [{ "type": "content", "content": { "type": "text", "text": "done" } }],
              "_meta": { "terminal_exit": { "terminal_id": "term-anchor", "exit_code": 0 } }
            }
            """);
        var followupOut = normalizer.Normalize(new SessionNotification("s1", followup.RootElement.Clone()));
        Assert.DoesNotContain(followupOut, u => u.Kind == "tool_call_content_chunk");
        var followupTool = Assert.Single(followupOut, u => u.Kind == "tool_call_update");
        var content = followupTool.Update.GetProperty("content").EnumerateArray().ToList();
        Assert.Contains(content, item => item.GetProperty("type").GetString() == "content"
            && item.GetProperty("content").GetProperty("text").GetString() == "done");
        Assert.Contains(content, item => item.GetProperty("type").GetString() == "terminal"
            && item.GetProperty("terminalId").GetString() == "term-anchor");
    }

    [Fact]
    public void Multi_turn_v1_messages_and_thoughts_across_restarted_normalizers_never_collide()
    {
        using var thoughtChunk = JsonDocument.Parse("""{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"thinking"}}""");
        using var msgChunk = JsonDocument.Parse("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"reply"}}""");

        static (string ThoughtId, string MessageId) RunTurn(string turnPromptId, JsonElement thought, JsonElement msg)
        {
            var normalizer = new UpdateNormalizer(new SessionNormalizer(), new SubagentNormalizer(), new TerminalNormalizer());
            normalizer.BeginTurn("s1", turnPromptId);
            var t = Assert.Single(normalizer.Normalize(new SessionNotification("s1", thought.Clone())));
            var m = Assert.Single(normalizer.Normalize(new SessionNotification("s1", msg.Clone())));
            normalizer.EndTurn("s1");
            return (t.Update.GetProperty("messageId").GetString()!, m.Update.GetProperty("messageId").GetString()!);
        }

        var turn1 = RunTurn("v1:turn-aaa", thoughtChunk.RootElement, msgChunk.RootElement);
        var turn2 = RunTurn("v1:turn-bbb", thoughtChunk.RootElement, msgChunk.RootElement);
        var turn3 = RunTurn("v1:turn-ccc", thoughtChunk.RootElement, msgChunk.RootElement);

        Assert.Equal("v1:turn-aaa:thought:1", turn1.ThoughtId);
        Assert.Equal("v1:turn-aaa:msg:1", turn1.MessageId);
        Assert.NotEqual(turn1.MessageId, turn2.MessageId);
        Assert.NotEqual(turn2.MessageId, turn3.MessageId);
        Assert.NotEqual(turn1.ThoughtId, turn2.ThoughtId);
        Assert.NotEqual(turn2.ThoughtId, turn3.ThoughtId);
    }

    private sealed class UtilityLink : IAgentLink
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AcpClient Client { get; }
        public Task Exited => _exit.Task;
        public UtilityLink(FakeAgent wire, IPermissionPolicy permissions) =>
            Client = new(wire.ClientReads, wire.ClientWrites, permissions, TranscriptLog.Discard());
        public async ValueTask DisposeAsync() { await Client.DisposeAsync(); _exit.TrySetResult(); }
    }
}
