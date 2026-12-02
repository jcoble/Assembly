using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Agents;
using Assembly.Infrastructure.Agents.OpenAi;
using Assembly.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Assembly.Tests.Infrastructure.Agents;

public sealed class OpenAiAcpLinkTests : IAsyncDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("assembly-openai-acp-").FullName;

    [Fact]
    public async Task Initialize_returns_v2_non_null_info_and_session_new_enforces_api_key_and_model_config()
    {
        await using var server = await MockOpenAiAndMcpServer.StartAsync();
        using var secrets = new OsSecretStore(Path.Combine(_home, "secrets", "provider-keys.json"), TimeProvider.System, useOsKeyring: false);
        var sessions = new OpenAiSessionStore(_home);
        var descriptor = MakeDescriptor("oai-test", server.BaseUrl, ["model-a", "model-b"], "model-a", requiresKey: true);

        await using var link = new OpenAiAcpLink(
            descriptor, secrets, sessions, new OpenAiEndpointClient(OpenAiEndpointClient.CreateSafeHttpClient()),
            new AutoPermissionPolicy(allow: true), TranscriptLog.Discard(), TimeProvider.System);

        var init = await link.Client.InitializeAsync(new("test-client", "1.0"), default);
        Assert.Equal(2, init.ProtocolVersion);
        Assert.Equal(2, link.Client.DetectedProtocolVersion);
        Assert.NotNull(init.Info);
        Assert.Equal("assembly-openai-compat", init.Info!.Name);
        Assert.False(string.IsNullOrWhiteSpace(init.Info.Version));
        var sessionCaps = init.Capabilities.GetProperty("session");
        Assert.Equal(JsonValueKind.Object, sessionCaps.GetProperty("mcp").GetProperty("http").ValueKind);
        Assert.Equal(JsonValueKind.Object, sessionCaps.GetProperty("prompt").ValueKind);
        Assert.False(init.Capabilities.TryGetProperty("mcp", out _));
        Assert.False(init.Capabilities.TryGetProperty("prompt", out _));

        // Missing API key throws JSON-RPC -32000 (IsAuthRequired).
        var missingKey = await Assert.ThrowsAsync<JsonRpcException>(() =>
            link.Client.NewSessionAsync(new(_home, []), default));
        Assert.Equal(-32000, missingKey.Code);
        Assert.True(missingKey.Error.IsAuthRequired);

        // Once stored in ISecretStore, session/new succeeds and exposes model select configOptions.
        await secrets.PutAsync(OpenAiAcpLink.SecretService, descriptor.Id, Encoding.UTF8.GetBytes("sk-valid-key-123"), default);
        var created = await link.Client.NewSessionAsync(new(_home, []), default);
        Assert.False(string.IsNullOrWhiteSpace(created.SessionId));
        var models = ConfigOptions.Models(created.ConfigOptions);
        Assert.Equal(["model-a", "model-b"], models.Select(m => m.Id));
        Assert.Equal("model-a", ConfigOptions.ModelValue(created.ConfigOptions));

        var updated = await link.Client.SetConfigOptionAsync(created.SessionId, "model", "model-b", default);
        Assert.Equal("model-b", ConfigOptions.ModelValue(updated.ConfigOptions));
        Assert.Equal("model-b", sessions.Load(created.SessionId, descriptor.Id)?.Model);
    }

    [Fact]
    public async Task Prompt_streams_thought_text_usage_and_runs_mcp_tool_loop_behind_request_permission()
    {
        await using var server = await MockOpenAiAndMcpServer.StartAsync();
        using var secrets = new OsSecretStore(Path.Combine(_home, "secrets", "provider-keys.json"), TimeProvider.System, useOsKeyring: false);
        await secrets.PutAsync(OpenAiAcpLink.SecretService, "oai-tools", Encoding.UTF8.GetBytes("sk-tool-secret-456"), default);
        var sessions = new OpenAiSessionStore(_home);
        var descriptor = MakeDescriptor("oai-tools", server.BaseUrl, ["model-tool"], "model-tool", requiresKey: true);

        // First call: model requests MCP tool; permission policy allows -> MCP server executes -> model answers.
        server.EnqueueToolRound("echo_tool", """{"text":"ping"}""", "Thinking about tool...", "Final answer from tool!");
        var allowPolicy = new AutoPermissionPolicy(allow: true);
        await using (var link = new OpenAiAcpLink(
            descriptor, secrets, sessions, new OpenAiEndpointClient(OpenAiEndpointClient.CreateSafeHttpClient()),
            allowPolicy, TranscriptLog.Discard(), TimeProvider.System))
        {
            await link.Client.InitializeAsync(new("test-client", "1.0"), default);
            var created = await link.Client.NewSessionAsync(new(_home, [server.McpServerEntry()]), default);

            var received = new List<SessionNotification>();
            using var reading = new CancellationTokenSource();
            var pump = DrainUpdatesAsync(link.Client, received, reading.Token);

            var run = link.Client.PromptAsync(created.SessionId, [TextBlock.Of("Use echo tool")], default);
            var msgId = await run.Inserted.WaitAsync(TimeSpan.FromSeconds(10));
            var ended = await run.Ended.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("end_turn", ended.StopReason);
            Assert.Equal(1, server.McpEchoCalls);
            Assert.Single(allowPolicy.SeenRequests);
            Assert.Equal("mcp__test__echo_tool", allowPolicy.SeenRequests[0].ToolTitle);

            await link.Client.CloseSessionAsync(created.SessionId, default);
            reading.Cancel();
            await pump;

            Assert.Contains(received, u => u.Kind == "user_message" && u.Update.GetProperty("messageId").GetString() == msgId);
            Assert.Contains(received, u => u.Kind == "agent_thought_chunk");
            Assert.Contains(received, u => u.Kind == "agent_message_chunk" && u.Update.GetProperty("content").GetProperty("text").GetString() == "Final answer from tool!");
            Assert.Contains(received, u => u.Kind == "usage_update");
            Assert.Contains(received, u => u.Kind == "state_update" && u.Update.GetProperty("state").GetString() == "idle");
        }

        // Second call: permission policy rejects -> MCP tool is NOT invoked.
        server.EnqueueToolRound("echo_tool", """{"text":"blocked"}""", "", "Okay, declined.");
        var denyPolicy = new AutoPermissionPolicy(allow: false);
        await using (var link = new OpenAiAcpLink(
            descriptor, secrets, sessions, new OpenAiEndpointClient(OpenAiEndpointClient.CreateSafeHttpClient()),
            denyPolicy, TranscriptLog.Discard(), TimeProvider.System))
        {
            await link.Client.InitializeAsync(new("test-client", "1.0"), default);
            var created = await link.Client.NewSessionAsync(new(_home, [server.McpServerEntry()]), default);
            var run = link.Client.PromptAsync(created.SessionId, [TextBlock.Of("Try blocked tool")], default);
            var ended = await run.Ended.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("end_turn", ended.StopReason);
            Assert.Equal(1, server.McpEchoCalls); // Still 1 from the approved turn!
        }

        // Third call: exhausting all 25 tool rounds without a final assistant reply reports stopReason "max_turns".
        for (var i = 0; i < 25; i++)
            server.EnqueueToolCallOnly("echo_tool", $$"""{"text":"round-{{i}}"}""");
        await using (var link = new OpenAiAcpLink(
            descriptor, secrets, sessions, new OpenAiEndpointClient(OpenAiEndpointClient.CreateSafeHttpClient()),
            new AutoPermissionPolicy(allow: true), TranscriptLog.Discard(), TimeProvider.System))
        {
            await link.Client.InitializeAsync(new("test-client", "1.0"), default);
            var created = await link.Client.NewSessionAsync(new(_home, [server.McpServerEntry()]), default);
            var run = link.Client.PromptAsync(created.SessionId, [TextBlock.Of("Loop forever")], default);
            var ended = await run.Ended.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("max_turns", ended.StopReason);
        }
    }

    [Fact]
    public async Task Cancel_preserves_partial_output_emits_cancelled_idle_and_resume_restores_transcript()
    {
        await using var server = await MockOpenAiAndMcpServer.StartAsync();
        using var secrets = new OsSecretStore(Path.Combine(_home, "secrets", "provider-keys.json"), TimeProvider.System, useOsKeyring: false);
        const string secretKey = "sk-cancel-secret-789";
        await secrets.PutAsync(OpenAiAcpLink.SecretService, "oai-resume", Encoding.UTF8.GetBytes(secretKey), default);
        var sessions = new OpenAiSessionStore(_home);
        var descriptor = MakeDescriptor("oai-resume", server.BaseUrl, ["model-r"], "model-r", requiresKey: true);

        string sessionId;
        var firstChunkArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.EnqueueHangingStream("Partial hello ");

        var link1 = new OpenAiAcpLink(
            descriptor, secrets, sessions, new OpenAiEndpointClient(OpenAiEndpointClient.CreateSafeHttpClient()),
            new AutoPermissionPolicy(allow: true), TranscriptLog.Discard(), TimeProvider.System);
        try
        {
            await link1.Client.InitializeAsync(new("test-client", "1.0"), default);
            sessionId = (await link1.Client.NewSessionAsync(new(_home, []), default)).SessionId;

            using var readStop = new CancellationTokenSource();
            var updates = new List<SessionNotification>();
            var reader = DrainUpdatesAsync(link1.Client, updates, readStop.Token, note =>
            {
                if (note.Kind == "agent_message_chunk") firstChunkArrived.TrySetResult();
            });

            var run = link1.Client.PromptAsync(sessionId, [TextBlock.Of("Start long reply")], default);
            await firstChunkArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await link1.Client.CancelAsync(sessionId, default).WaitAsync(TimeSpan.FromSeconds(10));
            var ended = await run.Ended.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("cancelled", ended.StopReason);

            readStop.Cancel();
            await reader;
        }
        finally
        {
            await link1.DisposeAsync();
        }
        Assert.True(link1.Exited.IsCompleted);

        // Persisted session file keeps partial output and never contains the API key.
        var sessionFile = Path.Combine(_home, "openai-sessions", $"{sessionId}.json");
        Assert.True(File.Exists(sessionFile));
        var rawFile = File.ReadAllText(sessionFile);
        Assert.DoesNotContain(secretKey, rawFile);
        Assert.Contains("Partial hello ", rawFile);

        // Fresh link resumes the saved transcript and sends prior messages on the next turn.
        server.EnqueueSimpleReply("Continued!");
        await using var link2 = new OpenAiAcpLink(
            descriptor, secrets, sessions, new OpenAiEndpointClient(OpenAiEndpointClient.CreateSafeHttpClient()),
            new AutoPermissionPolicy(allow: true), TranscriptLog.Discard(), TimeProvider.System);
        await link2.Client.InitializeAsync(new("test-client", "1.0"), default);

        // Missing and path-traversal session IDs return -32002.
        var missing = await Assert.ThrowsAsync<JsonRpcException>(() =>
            link2.Client.ResumeSessionAsync(new("oai_missing_1234", _home, []), default));
        Assert.Equal(-32002, missing.Code);
        var traversal = await Assert.ThrowsAsync<JsonRpcException>(() =>
            link2.Client.ResumeSessionAsync(new("../escape", _home, []), default));
        Assert.Equal(-32002, traversal.Code);

        var resumed = await link2.Client.ResumeSessionAsync(new(sessionId, _home, []), default);
        Assert.Equal("model-r", ConfigOptions.ModelValue(resumed.ConfigOptions));
        var run2 = link2.Client.PromptAsync(sessionId, [TextBlock.Of("Continue please")], default);
        var ended2 = await run2.Ended.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("end_turn", ended2.StopReason);

        var lastPayload = server.CapturedRequests.Last();
        Assert.Contains("Start long reply", lastPayload);
        Assert.Contains("Partial hello ", lastPayload);
        Assert.Contains("Continue please", lastPayload);
    }

    private static AgentDescriptor MakeDescriptor(string id, string baseUrl, IReadOnlyList<string> models, string defaultModel, bool requiresKey) =>
        new(id, id, "openai-compatible", [], null, Origin: "openai",
            Api: new OpenAiCompatibleConfig(baseUrl, models, defaultModel, "custom", requiresKey),
            ProtocolVersion: 2);

    private static async Task DrainUpdatesAsync(
        AcpClient client, List<SessionNotification> target, CancellationToken ct, Action<SessionNotification>? onEach = null)
    {
        try
        {
            await foreach (var update in client.Updates.ReadAllAsync(ct))
            {
                target.Add(update);
                onEach?.Invoke(update);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_home, recursive: true);
        return ValueTask.CompletedTask;
    }

    private sealed class AutoPermissionPolicy(bool allow) : IPermissionPolicy
    {
        public bool AllowAutomaticBoardUpdates => false;
        public List<RequestPermissionRequest> SeenRequests { get; } = [];
        public Task<PermissionOutcome> DecideAsync(RequestPermissionRequest request, CancellationToken cancellationToken)
        {
            SeenRequests.Add(request);
            return Task.FromResult(PermissionOutcome.Selected(allow ? "allow_once" : "reject_once"));
        }
        public Task<ElicitationResponse> ElicitAsync(ElicitationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ElicitationResponse.Cancel);
        public ValueTask<bool> ElicitUrlAsync(string? sessionId, Uri url, string host, CancellationToken ct) =>
            ValueTask.FromResult(false);
    }

    private sealed class MockOpenAiAndMcpServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentQueue<Func<HttpContext, string, Task>> _handlers = new();
        private int _mcpEchoCalls;

        public string BaseUrl { get; }
        public int McpEchoCalls => Volatile.Read(ref _mcpEchoCalls);
        public ConcurrentQueue<string> CapturedRequests { get; } = new();

        private MockOpenAiAndMcpServer(WebApplication app, Uri address)
        {
            _app = app;
            BaseUrl = $"{address.GetLeftPart(UriPartial.Authority)}/v1";
        }

        public JsonElement McpServerEntry()
        {
            var url = BaseUrl[..^3] + "/mcp";
            using var doc = JsonDocument.Parse($$"""{"type":"http","name":"test","url":"{{url}}","headers":[]}""");
            return doc.RootElement.Clone();
        }

        public void EnqueueSimpleReply(string text)
        {
            _handlers.Enqueue(async (ctx, _) =>
            {
                ctx.Response.ContentType = "text/event-stream";
                await WriteSseAsync(ctx, JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }));
                await WriteSseAsync(ctx, """{"usage":{"prompt_tokens":5,"completion_tokens":3,"total_tokens":8},"choices":[{"delta":{},"finish_reason":"stop"}]}""");
                await ctx.Response.WriteAsync("data: [DONE]\n\n");
            });
        }

        public void EnqueueHangingStream(string firstChunk)
        {
            _handlers.Enqueue(async (ctx, _) =>
            {
                ctx.Response.ContentType = "text/event-stream";
                await WriteSseAsync(ctx, JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = firstChunk } } } }));
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted); }
                catch (OperationCanceledException) { }
            });
        }

        public void EnqueueToolCallOnly(string toolName, string argsJson, string thought = "")
        {
            _handlers.Enqueue(async (ctx, _) =>
            {
                ctx.Response.ContentType = "text/event-stream";
                if (!string.IsNullOrEmpty(thought))
                    await WriteSseAsync(ctx, JsonSerializer.Serialize(new { choices = new[] { new { delta = new { reasoning_content = thought } } } }));
                var qualified = $"mcp__test__{toolName}";
                await WriteSseAsync(ctx, JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new
                        {
                            delta = new
                            {
                                tool_calls = new[]
                                {
                                    new
                                    {
                                        index = 0,
                                        id = "call_1",
                                        type = "function",
                                        function = new { name = qualified, arguments = argsJson }
                                    }
                                }
                            }
                        }
                    }
                }));
                await WriteSseAsync(ctx, """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""");
                await ctx.Response.WriteAsync("data: [DONE]\n\n");
            });
        }

        public void EnqueueToolRound(string toolName, string argsJson, string thought, string finalReply)
        {
            EnqueueToolCallOnly(toolName, argsJson, thought);
            EnqueueSimpleReply(finalReply);
        }

        public static async Task<MockOpenAiAndMcpServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            MockOpenAiAndMcpServer? holder = null;

            var tool = McpServerTool.Create(
                (string text) =>
                {
                    Interlocked.Increment(ref holder!._mcpEchoCalls);
                    return $"echo:{text}";
                },
                new McpServerToolCreateOptions { Name = "echo_tool", Description = "Echoes text" });

            builder.Services.AddMcpServer(o => o.ServerInfo = new ModelContextProtocol.Protocol.Implementation { Name = "test", Version = "1.0" })
                .WithHttpTransport(o => o.Stateless = true)
                .WithTools([tool]);

            var app = builder.Build();
            app.MapMcp("/mcp");
            app.MapGet("/v1/models", async ctx =>
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"data":[{"id":"model-a"},{"id":"model-b"}]}""");
            });
            app.MapPost("/v1/chat/completions", async ctx =>
            {
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync(ctx.RequestAborted);
                holder!.CapturedRequests.Enqueue(body);
                if (holder._handlers.TryDequeue(out var handler))
                    await handler(ctx, body);
                else
                {
                    ctx.Response.StatusCode = 500;
                    await ctx.Response.WriteAsync("""{"error":{"message":"no queued response"}}""");
                }
            });

            await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            holder = new MockOpenAiAndMcpServer(app, address);
            return holder;
        }

        private static async Task WriteSseAsync(HttpContext ctx, string json)
        {
            await ctx.Response.WriteAsync($"data: {json}\n\n");
            await ctx.Response.Body.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
