using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Features.Agents;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Remote;
using Assembly.Remote.Serve;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Assembly.Tests.Infrastructure.Agents;

public sealed partial class ProviderRuntimeForwardTests
{
    [Fact]
    public async Task End_to_end_custom_v1_v2_and_openai_providers_work_on_local_and_remote_ServeRun_then_remove_cleanly()
    {
        var root = Directory.CreateTempSubdirectory("assembly-custom-e2e-").FullName;
        var localHome = Path.Combine(root, "local");
        var remoteHome = Path.Combine(root, "remote");
        Directory.CreateDirectory(localHome);
        Directory.CreateDirectory(remoteHome);
        using var remoteStop = new CancellationTokenSource();
        Task<int>? remoteTask = null;

        try
        {
            const string localApiKey = "sk-e2e-local-only-key-11111";
            const string remoteApiKey = "sk-e2e-remote-only-key-22222";

            // 1. Live loopback OpenAI-compatible SSE server verifying per-host keys.
            var openAiBuilder = WebApplication.CreateSlimBuilder();
            openAiBuilder.Logging.ClearProviders();
            openAiBuilder.WebHost.UseUrls("http://127.0.0.1:0");
            var openAiApp = openAiBuilder.Build();
            openAiApp.MapPost("/v1/chat/completions", async ctx =>
            {
                var auth = ctx.Request.Headers.Authorization.ToString();
                var tag = auth == $"Bearer {localApiKey}" ? "LOCAL_OPENAI_OK"
                    : auth == $"Bearer {remoteApiKey}" ? "REMOTE_OPENAI_OK"
                    : null;
                if (tag is null)
                {
                    ctx.Response.StatusCode = 401;
                    await ctx.Response.WriteAsync("""{"error":{"message":"unauthorized"}}""");
                    return;
                }
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.WriteAsync($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{tag}\"}}}}]}}\n\n");
                await ctx.Response.WriteAsync("data: {\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2,\"total_tokens\":6},\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n");
                await ctx.Response.WriteAsync("data: [DONE]\n\n");
            });
            await openAiApp.StartAsync();
            await using var openAiDispose = openAiApp;
            var openAiAuthority = new Uri(openAiApp.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
                .GetLeftPart(UriPartial.Authority);

            // 2. Scripted Custom ACP V1 and V2 Node adapters.
            var v1Script = Path.Combine(root, "custom-v1.mjs");
            File.WriteAllText(v1Script, """
                import readline from 'node:readline';
                const rl = readline.createInterface({ input: process.stdin });
                rl.on('line', (line) => {
                  if (!line.trim()) return;
                  const msg = JSON.parse(line);
                  if (msg.method === 'initialize') {
                    console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {
                      protocolVersion: 1,
                      agentInfo: { name: 'custom-v1-agent', version: '1.0.0' },
                      agentCapabilities: {},
                      authMethods: []
                    }}));
                  } else if (msg.method === 'session/new') {
                    console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'v1-s1', configOptions: [] } }));
                  } else if (msg.method === 'session/prompt') {
                    console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: {
                      sessionId: msg.params.sessionId,
                      update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'CUSTOM_V1_OK' } }
                    }}));
                    console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } }));
                  } else if (msg.method === 'session/close') {
                    console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {} }));
                  }
                });
                """);

            var v2Script = Path.Combine(root, "custom-v2.mjs");
            File.WriteAllText(v2Script, """
                import readline from 'node:readline';
                const rl = readline.createInterface({ input: process.stdin });
                rl.on('line', (line) => {
                  if (!line.trim()) return;
                  const msg = JSON.parse(line);
                  if (msg.method === 'initialize') {
                    console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {
                      protocolVersion: 2,
                      info: { name: 'custom-v2-agent', version: '2.0.0' },
                      capabilities: {},
                      authMethods: []
                    }}));
                  } else if (msg.method === 'session/new') {
                    console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'v2-s1', configOptions: [] } }));
                  } else if (msg.method === 'session/prompt') {
                    const sid = msg.params.sessionId;
                    console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { messageId: 'u1' } }));
                    console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: {
                      sessionId: sid,
                      update: { sessionUpdate: 'user_message', messageId: 'u1', content: [{ type: 'text', text: 'hi' }] }
                    }}));
                    console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: {
                      sessionId: sid,
                      update: { sessionUpdate: 'state_update', state: 'running' }
                    }}));
                    console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: {
                      sessionId: sid,
                      update: { sessionUpdate: 'agent_message_chunk', messageId: 'a1', content: { type: 'text', text: 'CUSTOM_V2_OK' } }
                    }}));
                    console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: {
                      sessionId: sid,
                      update: { sessionUpdate: 'state_update', state: 'idle', stopReason: 'end_turn' }
                    }}));
                  } else if (msg.method === 'session/close') {
                    console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {} }));
                  }
                });
                """);

            // 3. Start real ServeRun remote host and real DesktopBackend connected to it.
            var remoteAgentsPath = Path.Combine(remoteHome, "agents.json");
            File.WriteAllText(remoteAgentsPath, Descriptor("/fixture/remote"));
            var remoteTokenPath = Path.Combine(remoteHome, "token");
            File.WriteAllText(remoteTokenPath, "ASSEMBLY_TOKEN=runtime-host-token\n");
            var remoteReady = new TaskCompletionSource<(Uri Address, EngineRuntime Runtime)>(TaskCreationOptions.RunContinuationsAsynchronously);
            remoteTask = ServeRun.RunAsync(new(0, remoteHome, remoteTokenPath, remoteAgentsPath), null, null,
                (address, runtime) => remoteReady.TrySetResult((address, runtime)), remoteStop.Token);
            if (await Task.WhenAny(remoteReady.Task, remoteTask).WaitAsync(TimeSpan.FromSeconds(20)) == remoteTask) await remoteTask;
            var remoteHost = await remoteReady.Task.WaitAsync(TimeSpan.FromSeconds(20));

            var localAgentsPath = Path.Combine(localHome, "agents.json");
            var localAgents = Source(localAgentsPath, "/fixture/local");
            var localLauncher = new AdapterLauncher(localAgents, Path.Combine(localHome, "sessions"), new UnclaimedPermissions());
            EngineRuntime? localRuntime = null;
            await using var desktop = await DesktopBackend.StartAsync(
                localHome, "runtime-host-token", 0, localLauncher, TextWriter.Null,
                remote: new RemoteConfig("workbox-test", remoteHost.Address, "runtime-host-token"),
                engineStarted: rt => localRuntime = rt,
                agentsFile: localAgents);
            Assert.NotNull(localRuntime);

            using var socket = await OpenHost(desktop.Address);
            var callId = 1;

            // 4. Add local Custom V1, Custom V2, and OpenAI providers + remote OpenAI provider via forwarded RPC.
            var localV1 = Result(await Call(socket, callId++, "add", JsonSerializer.SerializeToElement(
                new ProviderAddArgs(localRuntime!.Machine, "custom-v1", "Custom V1", "custom", "node", [v1Script], ProtocolVersion: 1),
                ProviderRuntimeJson.Default.ProviderAddArgs)));
            var localV2 = Result(await Call(socket, callId++, "add", JsonSerializer.SerializeToElement(
                new ProviderAddArgs(localRuntime.Machine, "custom-v2", "Custom V2", "custom", "node", [v2Script], ProtocolVersion: 2),
                ProviderRuntimeJson.Default.ProviderAddArgs)));
            var localOai = Result(await Call(socket, callId++, "add", JsonSerializer.SerializeToElement(
                new ProviderAddArgs(localRuntime.Machine, "custom-oai", "Local OpenAI", "openai",
                    Api: new OpenAiCompatibleConfig($"{openAiAuthority}/v1", ["demo-model"], "demo-model", "custom", true),
                    ApiKey: localApiKey),
                ProviderRuntimeJson.Default.ProviderAddArgs)));
            var remoteOai = Result(await Call(socket, callId++, "add", JsonSerializer.SerializeToElement(
                new ProviderAddArgs(remoteHost.Runtime.Machine, "remote-oai", "Remote OpenAI", "openai",
                    Api: new OpenAiCompatibleConfig($"{openAiAuthority}/v1", ["remote-model"], "remote-model", "custom", true),
                    ApiKey: remoteApiKey),
                ProviderRuntimeJson.Default.ProviderAddArgs)));

            Assert.Equal(remoteHost.Runtime.Machine, remoteOai.Machine);
            Assert.True(localOai.HasKey);
            Assert.True(remoteOai.HasKey);

            // Verify strict secret isolation: remote key lives ONLY on remote, never local or agents.json!
            Assert.DoesNotContain(localApiKey, File.ReadAllText(localAgentsPath));
            Assert.DoesNotContain(remoteApiKey, File.ReadAllText(remoteAgentsPath));
            var localSecretsText = File.ReadAllText(Path.Combine(localHome, "secrets", "provider-keys.json"));
            var remoteSecretsText = File.ReadAllText(Path.Combine(remoteHome, "secrets", "provider-keys.json"));
            Assert.Contains(localApiKey, localSecretsText);
            Assert.DoesNotContain(remoteApiKey, localSecretsText);
            Assert.Contains(remoteApiKey, remoteSecretsText);
            Assert.DoesNotContain(localApiKey, remoteSecretsText);

            // 5. Verify machines/agents advertises additive metadata on local and remote.
            var localList = await FeatureCallAsync(socket, callId++, "machines", "agents", """{"machine":""}""");
            Assert.Contains(localList.GetProperty("agents").EnumerateArray(),
                a => a.GetProperty("id").GetString() == "custom-oai"
                    && a.GetProperty("origin").GetString() == "openai"
                    && a.GetProperty("isApiKey").GetBoolean()
                    && a.GetProperty("hasKey").GetBoolean());
            var remoteList = await FeatureCallAsync(socket, callId++, "machines", "agents", """{"machine":"workbox-test"}""");
            Assert.Contains(remoteList.GetProperty("agents").EnumerateArray(),
                a => a.GetProperty("id").GetString() == "remote-oai"
                    && a.GetProperty("isApiKey").GetBoolean()
                    && a.GetProperty("hasKey").GetBoolean());

            // 6. Run real end-to-end chat turns on local V1, local V2, local OpenAI, and remote OpenAI!
            Assert.Contains("CUSTOM_V1_OK", await RunSingleTurnAsync(desktop.Address, "custom-v1", null));
            Assert.Contains("CUSTOM_V2_OK", await RunSingleTurnAsync(desktop.Address, "custom-v2", null));
            Assert.Contains("LOCAL_OPENAI_OK", await RunSingleTurnAsync(desktop.Address, "custom-oai", null));
            Assert.Contains("REMOTE_OPENAI_OK", await RunSingleTurnAsync(desktop.Address, "remote-oai", "workbox-test"));

            // 7. Remove custom OpenAI providers cleanly over the socket.
            var curLocal = Result(await Call(socket, callId++, "runtimeRead", JsonSerializer.SerializeToElement(
                new ProviderRuntimeReadArgs(localRuntime.Machine, "custom-oai"), ProviderRuntimeJson.Default.ProviderRuntimeReadArgs)));
            var removedLocal = await Call(socket, callId++, "remove", JsonSerializer.SerializeToElement(
                new ProviderRemoveArgs(localRuntime.Machine, "custom-oai", curLocal.Revision), ProviderRuntimeJson.Default.ProviderRemoveArgs));
            Assert.Equal("result", removedLocal.GetProperty("t").GetString());
            Assert.True(removedLocal.GetProperty("result").GetProperty("removed").GetBoolean());

            var removedRemote = await Call(socket, callId++, "remove", JsonSerializer.SerializeToElement(
                new ProviderRemoveArgs(remoteHost.Runtime.Machine, "remote-oai", remoteOai.Revision), ProviderRuntimeJson.Default.ProviderRemoveArgs));
            Assert.Equal("result", removedRemote.GetProperty("t").GetString());
            Assert.True(removedRemote.GetProperty("result").GetProperty("removed").GetBoolean());

            // Verify remote secret & OpenAI sessions are gone and machines/agents no longer lists removed providers.
            Assert.False(File.Exists(Path.Combine(remoteHome, "secrets", "provider-keys.json")));
            var remoteSessionsDir = Path.Combine(remoteHome, "openai-sessions");
            if (Directory.Exists(remoteSessionsDir))
                Assert.Empty(Directory.GetFiles(remoteSessionsDir, "*.json"));

            var remoteAfter = await FeatureCallAsync(socket, callId++, "machines", "agents", """{"machine":"workbox-test"}""");
            Assert.DoesNotContain(remoteAfter.GetProperty("agents").EnumerateArray(),
                a => a.GetProperty("id").GetString() == "remote-oai");

            await openAiApp.StopAsync();
        }
        finally
        {
            remoteStop.Cancel();
            if (remoteTask is not null)
                try { await remoteTask.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (OperationCanceledException) { }
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<JsonElement> FeatureCallAsync(ClientWebSocket socket, int id, string feature, string method, string argsJson)
    {
        await Send(socket, $$"""{"t":"call","id":{{id}},"feature":"{{feature}}","method":"{{method}}","args":{{argsJson}}}""");
        var frame = await Read(socket);
        Assert.True(frame.GetProperty("t").GetString() == "result", $"Expected result for {feature}/{method}, got: {frame.GetRawText()}");
        return frame.GetProperty("result");
    }

    private static async Task<string> RunSingleTurnAsync(Uri address, string agentId, string? machine)
    {
        using var socket = await OpenHost(address);
        var createArgs = machine is null
            ? JsonSerializer.Serialize(new { agent = agentId, clientId = Guid.NewGuid().ToString("N") })
            : JsonSerializer.Serialize(new { agent = agentId, clientId = Guid.NewGuid().ToString("N"), machine });
        var created = await FeatureCallAsync(socket, 1, "sessions", "create", createArgs);
        var sessionId = created.GetProperty("sessionId").GetString()!;

        await Send(socket, $$"""{"t":"sub","id":2,"topic":"rows","key":{{JsonSerializer.Serialize(sessionId)}}}""");
        var stateFrame = await Read(socket);
        Assert.Equal("state", stateFrame.GetProperty("t").GetString());

        var sendArgs = JsonSerializer.Serialize(new { session = sessionId, text = "ping", clientId = Guid.NewGuid().ToString("N") });
        await Send(socket, $$"""{"t":"call","id":3,"feature":"send","method":"send","args":{{sendArgs}}}""");

        var transcript = new StringBuilder();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var frame = await Read(socket);
            var type = frame.GetProperty("t").GetString();
            if (type == "result") continue;
            if (type == "error") Assert.Fail($"Unexpected socket error: {frame.GetRawText()}");
            if (type != "rows") continue;
            var row = frame.GetProperty("row");
            var kind = row.GetProperty("kind").GetString();
            var raw = row.GetRawText();
            transcript.AppendLine(raw);
            if (kind == "turn" && row.TryGetProperty("payload", out var payload)
                && payload.TryGetProperty("state", out var st) && st.GetString() is { } state && state != "started")
            {
                Assert.True(state == "finished", $"Turn did not end cleanly: {raw}");
                break;
            }
        }
        return transcript.ToString();
    }
}
