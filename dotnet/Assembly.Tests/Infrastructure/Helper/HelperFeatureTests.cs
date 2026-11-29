using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Helper;
using Assembly.Infrastructure.Socket;
using Assembly.Tests.Core.Acp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.Helper;

public sealed class HelperFeatureTests
{
    [Fact]
    public async Task Socket_round_trip_persists_0600_secret_clears_on_empty_and_never_echoes_secret()
    {
        const string CanarySecret = "sk-canary-never-echo-987654321";
        var home = Directory.CreateTempSubdirectory("assembly-helper-test-").FullName;
        var secretsPath = Path.Combine(home, "secrets", "helper-keys.json");
        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider();
            using var secrets = new HelperSecretStore(secretsPath, time, useOsKeyring: false);
            var httpHandler = new FakeApiHandler();
            using var http = new HttpClient(httpHandler);
            IReadOnlyList<AgentDescriptor> configured =
            [
                new("claude", "Claude Code", "/bin/true", [], null, Cli: "claude", VendorFamily: "claude"),
                new("codex", "Codex", "/bin/true", [], null, Cli: "codex", VendorFamily: "codex")
            ];
            var feature = new HelperFeature(db, () => configured, secrets, http, time, default,
                (_, _, _, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(new UtilityResult(UtilityStatus.Succeeded, "Short Title", null));
                });

            var calls = new SocketDispatcher(db.Writer, new TopicSet(), time, new Assembly.Tests.Infrastructure.Socket.SocketTests.FakeLog());
            feature.Register(calls);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            await using var app = builder.Build();
            app.UseWebSockets();
            var endpoint = new SocketEndpoint("helper-tok", calls, "local-machine", time);
            app.Map("/socket", endpoint.HandleAsync);
            app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
            await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

            using var socket = await Open(address, "helper-tok");

            // 1. Default readSettings picks first configured CLI agent and cli route.
            await Send(socket, new { t = "call", id = 1, feature = "helper", method = "readSettings", args = new { } });
            var initial = await Read(socket);
            Assert.Equal("result", initial.GetProperty("t").GetString());
            Assert.Equal("cli", initial.GetProperty("result").GetProperty("route").GetString());
            Assert.Equal("claude", initial.GetProperty("result").GetProperty("vendor").GetString());
            Assert.False(initial.GetProperty("result").GetProperty("hasKey").GetBoolean());

            // 2. CLI test succeeds cleanly.
            await Send(socket, new { t = "call", id = 2, feature = "helper", method = "test", args = new { } });
            var cliTest = await Read(socket);
            Assert.True(cliTest.GetProperty("result").GetProperty("ok").GetBoolean());

            // 3. Switch to API route without key -> reports No key cleanly.
            await Send(socket, new { t = "call", id = 3, feature = "helper", method = "writeSettings", args = new { vendor = "claude", model = "claude-haiku-4-5", route = "api" } });
            var written = await Read(socket);
            Assert.Equal("api", written.GetProperty("result").GetProperty("route").GetString());
            Assert.False(written.GetProperty("result").GetProperty("hasKey").GetBoolean());

            await Send(socket, new { t = "call", id = 4, feature = "helper", method = "test", args = new { } });
            var noKeyTest = await Read(socket);
            Assert.False(noKeyTest.GetProperty("result").GetProperty("ok").GetBoolean());
            Assert.Contains("No key", noKeyTest.GetProperty("result").GetProperty("message").GetString(), StringComparison.Ordinal);

            // 4. Save API key -> 0600 file created, never echoed in any frame, API test sends header and succeeds.
            await Send(socket, new { t = "call", id = 5, feature = "helper", method = "setKey", args = new { vendor = "claude", key = CanarySecret } });
            var saved = await Read(socket);
            Assert.True(saved.GetProperty("result").GetProperty("hasKey").GetBoolean());
            Assert.DoesNotContain(CanarySecret, saved.GetRawText(), StringComparison.Ordinal);
            Assert.True(File.Exists(secretsPath));
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(secretsPath);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            await Send(socket, new { t = "call", id = 6, feature = "helper", method = "readSettings", args = new { } });
            var reread = await Read(socket);
            Assert.True(reread.GetProperty("result").GetProperty("hasKey").GetBoolean());
            Assert.DoesNotContain(CanarySecret, reread.GetRawText(), StringComparison.Ordinal);

            await Send(socket, new { t = "call", id = 7, feature = "helper", method = "test", args = new { } });
            var apiTest = await Read(socket);
            Assert.True(apiTest.GetProperty("result").GetProperty("ok").GetBoolean());
            Assert.Equal(CanarySecret, httpHandler.LastApiKey);
            Assert.DoesNotContain(CanarySecret, apiTest.GetRawText(), StringComparison.Ordinal);

            // 5. Clear API key with whitespace -> removes secret file completely and sets hasKey=false.
            await Send(socket, new { t = "call", id = 8, feature = "helper", method = "setKey", args = new { vendor = "claude", key = "   " } });
            var cleared = await Read(socket);
            Assert.False(cleared.GetProperty("result").GetProperty("hasKey").GetBoolean());
            Assert.False(File.Exists(secretsPath));

            socket.Abort();
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task Refuses_non_owner_and_cancels_in_flight_probe()
    {
        var home = Directory.CreateTempSubdirectory("assembly-helper-cancel-").FullName;
        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider();
            using var secrets = new HelperSecretStore(Path.Combine(home, "secrets", "helper-keys.json"), time, useOsKeyring: false);
            using var http = new HttpClient(new FakeApiHandler());
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            IReadOnlyList<AgentDescriptor> configured = [new("claude", "Claude", "/bin/true", [], null, Cli: "claude", VendorFamily: "claude")];
            var feature = new HelperFeature(db, () => configured, secrets, http, time, default,
                async (_, _, _, ct) =>
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return new UtilityResult(UtilityStatus.Succeeded, "done", null);
                });

            var forbidden = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.ReadSettingsAsync(new(), new(default, "t", Peer: new PhonePeer("p1"))));
            Assert.Equal("forbidden", forbidden.Reason);

            using var cancel = new CancellationTokenSource();
            var pending = feature.TestAsync(new(), new(cancel.Token, "t", Peer: new OwnerPeer()));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task Utility_model_CompleteAsync_routes_via_api_key_and_respects_legacy_off_preference()
    {
        var home = Directory.CreateTempSubdirectory("assembly-helper-utility-").FullName;
        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = new FakeTimeProvider();
            using var secrets = new HelperSecretStore(Path.Combine(home, "secrets", "helper-keys.json"), time, useOsKeyring: false);
            var handler = new FakeApiHandler();
            using var http = new HttpClient(handler);
            var cliCalls = 0;
            IReadOnlyList<AgentDescriptor> configured =
            [
                new("claude", "Claude Code", "/bin/true", [], null, Cli: "claude", VendorFamily: "claude")
            ];
            var feature = new HelperFeature(db, () => configured, secrets, http, time, default,
                (_, _, _, _) =>
                {
                    cliCalls++;
                    return Task.FromResult(new UtilityResult(UtilityStatus.Succeeded, "CLI Title", null));
                });

            // 1. Legacy preferences.utilityModel = "\"off\"" disables default fallback.
            db.Writer.Write("test.legacy-off", scope => scope.Execute(
                "INSERT INTO preferences(key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
                new Assembly.Application.Common.Database.SqlArg("$key", HelperFeature.UtilityModelKey),
                new Assembly.Application.Common.Database.SqlArg("$value", "\"off\"")));
            var viewOff = await feature.ReadSettingsAsync(new(), new(default, "t", Peer: new OwnerPeer()));
            Assert.Null(viewOff.Vendor);
            var offResult = await feature.CompleteAsync("Name this chat", default);
            Assert.Equal(UtilityStatus.Unavailable, offResult.Status);
            Assert.Equal("utility_off", offResult.Reason);

            // 2. Switching to API route without key returns Unavailable(utility_no_key), never invoking CLI.
            var writeApi = await feature.WriteSettingsAsync(new("claude", "claude-haiku-4-5", "api"), new(default, "t", Peer: new OwnerPeer()));
            _ = db.Writer.Write("test.write-api", writeApi);
            var missingKey = await feature.CompleteAsync("Name this chat", default);
            Assert.Equal(UtilityStatus.Unavailable, missingKey.Status);
            Assert.Equal("utility_no_key", missingKey.Reason);
            Assert.Equal(0, cliCalls);

            // 3. Saving API key powers IUtilityModel.CompleteAsync directly via HelperApiClient.
            var saveKey = await feature.SetKeyAsync(new("claude", "sk-utility-route-key"), new(default, "t", Peer: new OwnerPeer()));
            _ = db.Writer.Write("test.save-key", saveKey);
            var apiResult = await feature.CompleteAsync("Name this chat", default);
            Assert.Equal(UtilityStatus.Succeeded, apiResult.Status);
            Assert.Equal("Quick Test", apiResult.Text);
            Assert.Equal("sk-utility-route-key", handler.LastApiKey);
            Assert.Equal(0, cliCalls);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void ShouldUseOsKeyring_isolates_dev_lanes_temp_and_checkout_from_owner_keychain()
    {
        const string userHome = "/home/owner";
        const string temp = "/tmp";
        static string? NoEnv(string _) => null;

        Assert.True(HelperSecretStore.ShouldUseOsKeyring("/home/owner/assembly-dotnet/mac", userHome, temp, NoEnv, supportedOs: true));
        Assert.True(HelperSecretStore.ShouldUseOsKeyring("/home/owner/Library/Application Support/Assembly", userHome, temp, NoEnv, supportedOs: true));
        Assert.False(HelperSecretStore.ShouldUseOsKeyring("/home/owner/assembly-dotnet-lane7/ui-check/mac", userHome, temp, NoEnv, supportedOs: true));
        Assert.False(HelperSecretStore.ShouldUseOsKeyring("/home/owner/assembly-dev/worktrees/lane-abc", userHome, temp, NoEnv, supportedOs: true));
        Assert.False(HelperSecretStore.ShouldUseOsKeyring("/tmp/assembly-test-123", userHome, temp, NoEnv, supportedOs: true));
        Assert.False(HelperSecretStore.ShouldUseOsKeyring("/home/owner/assembly-dotnet/mac", userHome, temp, k => k == "ASSEMBLY_DEV_CHECKOUT" ? "/repo" : null, supportedOs: true));
        Assert.False(HelperSecretStore.ShouldUseOsKeyring("/home/owner/assembly-dotnet/mac", userHome, temp, k => k == "ASSEMBLY_LANE" ? "7" : null, supportedOs: true));
        Assert.False(HelperSecretStore.ShouldUseOsKeyring("/home/owner/assembly-dotnet/mac", userHome, temp, k => k == "ASSEMBLY_DISABLE_OS_KEYRING" ? "1" : null, supportedOs: true));
    }

    [Fact]
    public async Task Cli_route_applies_configured_model_via_set_config_option_before_prompting()
    {
        var home = Directory.CreateTempSubdirectory("assembly-helper-cli-model-").FullName;
        try
        {
            using var dbFile = new TempDatabase();
            using var db = TestDatabase.Open(dbFile.Path);
            var time = TimeProvider.System;
            using var secrets = new HelperSecretStore(Path.Combine(home, "secrets", "helper-keys.json"), time, useOsKeyring: false);
            using var http = new HttpClient(new FakeApiHandler());
            IReadOnlyList<AgentDescriptor> configured = [new("claude", "Claude Code", "adapter-cmd", ["--acp"], null, Cli: "claude", VendorFamily: "claude")];
            var wire = new FakeAgent();
            FakeLink? owned = null;
            var runner = new HelperCliRunner(configured, time, TextWriter.Null, (_, permissions) => owned = new(wire, permissions));
            var feature = new HelperFeature(db, () => configured, secrets, http, time, default, runner.RunAsync);

            var writeCli = await feature.WriteSettingsAsync(new("claude", "haiku", "cli"), new(default, "t", Peer: new OwnerPeer()));
            var savedView = db.Writer.Write("test.write-cli-model", writeCli);
            Assert.Equal("haiku", savedView.Model);

            var completing = feature.CompleteAsync("Name this chat", default);
            await wire.ReplyAsync(await wire.ReadAsync(), """{"protocolVersion":2,"capabilities":{},"authMethods":[]}""");
            var create = await wire.ReadAsync();
            Assert.Equal("session/new", create.GetProperty("method").GetString());
            await wire.ReplyAsync(create,
                """{"sessionId":"utility","configOptions":[{"configId":"model","name":"Model","category":"model","type":"select","currentValue":"sonnet","options":[{"value":"sonnet","name":"Sonnet"},{"value":"haiku","name":"Haiku"}]}]}""");

            var setConfig = await wire.ReadAsync();
            Assert.Equal("session/set_config_option", setConfig.GetProperty("method").GetString());
            Assert.Equal("utility", setConfig.GetProperty("params").GetProperty("sessionId").GetString());
            Assert.Equal("model", setConfig.GetProperty("params").GetProperty("configId").GetString());
            Assert.Equal("haiku", setConfig.GetProperty("params").GetProperty("value").GetString());
            await wire.ReplyAsync(setConfig, """{"configOptions":[]}""");

            var prompt = await wire.ReadAsync();
            Assert.Equal("session/prompt", prompt.GetProperty("method").GetString());
            await wire.ReplyAsync(prompt, """{"messageId":"input"}""");
            await wire.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"utility","update":{"sessionUpdate":"user_message_chunk","messageId":"input","content":{"type":"text","text":"Name this chat"}}}}""");
            await wire.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"utility","update":{"sessionUpdate":"state_update","state":"running"}}}""");
            await wire.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"utility","update":{"sessionUpdate":"agent_message","messageId":"answer","content":[{"type":"text","text":"Applied Haiku"}]}}}""");
            await wire.SendAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"utility","update":{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}}}""");
            var close = await wire.ReadAsync();
            Assert.Equal("session/close", close.GetProperty("method").GetString());
            await wire.ReplyAsync(close, "{}");

            var result = await completing;
            Assert.Equal(new UtilityResult(UtilityStatus.Succeeded, "Applied Haiku", null), result);
            Assert.True(owned!.Disposed);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteAsync_throws_when_os_keyring_delete_fails_or_times_out_and_succeeds_when_tool_missing()
    {
        var home = Directory.CreateTempSubdirectory("assembly-helper-delete-").FullName;
        var secretsPath = Path.Combine(home, "secrets", "helper-keys.json");
        try
        {
            var time = new FakeTimeProvider();
            using (var seed = new HelperSecretStore(secretsPath, time, useOsKeyring: false))
                await seed.PutAsync(HelperFeature.SecretService, "anthropic", Encoding.UTF8.GetBytes("sk-fallback-1"), default);
            Assert.True(File.Exists(secretsPath));

            // 1. OS keyring timeout clears fallback copy and throws secret_delete_failed.
            using (var timedOut = new HelperSecretStore(secretsPath, time, useOsKeyring: true,
                (_, _, _, _) => Task.FromResult(new HelperSecretStore.ToolResult(HelperSecretStore.ToolRunKind.TimedOut, -1, [], [])),
                isMacOs: true, isLinux: false))
            {
                var error = await Assert.ThrowsAsync<CallFailed>(() =>
                    timedOut.DeleteAsync(HelperFeature.SecretService, "anthropic", default));
                Assert.Equal("secret_delete_failed", error.Reason);
                Assert.False(File.Exists(secretsPath));
            }

            // 2. Non-zero OS keyring error (e.g. locked keyring with stderr) throws secret_delete_failed.
            using (var errored = new HelperSecretStore(secretsPath, time, useOsKeyring: true,
                (_, _, _, _) => Task.FromResult(new HelperSecretStore.ToolResult(HelperSecretStore.ToolRunKind.Completed, 1, [], Encoding.UTF8.GetBytes("keyring locked"))),
                isMacOs: false, isLinux: true))
            {
                var error = await Assert.ThrowsAsync<CallFailed>(() =>
                    errored.DeleteAsync(HelperFeature.SecretService, "anthropic", default));
                Assert.Equal("secret_delete_failed", error.Reason);
            }

            // 3. Missing OS keyring binary falls back cleanly and deletes the fallback file without error.
            using (var seed = new HelperSecretStore(secretsPath, time, useOsKeyring: false))
                await seed.PutAsync(HelperFeature.SecretService, "anthropic", Encoding.UTF8.GetBytes("sk-fallback-2"), default);
            using (var missing = new HelperSecretStore(secretsPath, time, useOsKeyring: true,
                (_, _, _, _) => Task.FromResult(new HelperSecretStore.ToolResult(HelperSecretStore.ToolRunKind.Missing, -1, [], [])),
                isMacOs: false, isLinux: true))
            {
                await missing.DeleteAsync(HelperFeature.SecretService, "anthropic", default);
                Assert.False(File.Exists(secretsPath));
            }

            // 4. Already-absent keyring entry (macOS 44 / Linux exit 1 empty stderr) succeeds cleanly.
            using (var alreadyAbsent = new HelperSecretStore(secretsPath, time, useOsKeyring: true,
                (_, _, _, _) => Task.FromResult(new HelperSecretStore.ToolResult(HelperSecretStore.ToolRunKind.Completed, 44, [], [])),
                isMacOs: true, isLinux: false))
            {
                await alreadyAbsent.DeleteAsync(HelperFeature.SecretService, "anthropic", default);
            }
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    private sealed class FakeLink : IAgentLink
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AcpClient Client { get; }
        public Task Exited => _exit.Task;
        public bool Disposed { get; private set; }
        public FakeLink(FakeAgent wire, IPermissionPolicy permissions) =>
            Client = new(wire.ClientReads, wire.ClientWrites, permissions, TranscriptLog.Discard());
        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            Disposed = true;
            _exit.TrySetResult();
        }
    }

    private static async Task<ClientWebSocket> Open(Uri address, string token)
    {
        var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await socket.ConnectAsync(new Uri($"ws://{address.Authority}/socket"), timeout.Token);
        await Send(socket, new { t = "hello", protocol = 1, token });
        Assert.Equal("welcome", (await Read(socket)).GetProperty("t").GetString());
        return socket;
    }

    private static Task Send(ClientWebSocket socket, object value) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> Read(ClientWebSocket socket)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), stop.Token);
            output.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(output.ToArray());
        return json.RootElement.Clone();
    }

    private sealed class FakeApiHandler : HttpMessageHandler
    {
        public string? LastApiKey { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.Headers.TryGetValues("x-api-key", out var values))
                LastApiKey = values.FirstOrDefault();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"content":[{"type":"text","text":"Quick Test"}],"usage":{"input_tokens":12,"output_tokens":4}}""",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }
}
