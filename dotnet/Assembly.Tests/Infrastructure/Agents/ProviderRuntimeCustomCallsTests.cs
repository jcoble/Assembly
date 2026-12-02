using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Security;
using Assembly.Application.Features.Agents;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Agents.OpenAi;
using Assembly.Infrastructure.Security;
using Assembly.Infrastructure.Topics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Assembly.Tests.Infrastructure.Agents;

public sealed class ProviderRuntimeCustomCallsTests : IAsyncDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("assembly-custom-calls-").FullName;
    private string AgentsPath => Path.Combine(_home, "agents.json");
    private string SecretsPath => Path.Combine(_home, "secrets", "provider-keys.json");
    private readonly Topics _topics = new();

    private static CallContext Owner(CancellationToken ct = default) => new(ct, "test", Peer: new OwnerPeer());
    private static CallContext Phone(CancellationToken ct = default) => new(ct, "test", Peer: new PhonePeer("phone-1"));

    private AgentsFile CreateStore()
    {
        File.WriteAllText(AgentsPath, """[{"id":"codex","name":"Codex","vendorFamily":"codex","command":"node","args":[]}]""");
        var file = new AgentsFile(AgentsPath);
        file.BindOwner("engine-1", _topics);
        return file;
    }

    [Fact]
    public async Task Probe_detects_acp_v1_and_v2_and_cleans_up_cancelled_process_group()
    {
        var store = CreateStore();
        var calls = new ProviderRuntimeCalls("engine-1", store, probeFolder: Path.Combine(_home, "probe"));

        var v1Script = WriteNodeScript("v1.mjs", """
            import readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            rl.on('line', (line) => {
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {
                  protocolVersion: 1,
                  agentInfo: { name: 'script-v1', version: '0.9.1' },
                  agentCapabilities: {},
                  authMethods: [{ methodId: 'cli', name: 'CLI Login', type: 'agent' }]
                }}));
              } else if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {
                  sessionId: 's1',
                  configOptions: [{ configId: 'model', name: 'Model', category: 'model', type: 'select', currentValue: 'v1-fast', options: [{ value: 'v1-fast', name: 'V1 Fast' }] }]
                }}));
              } else if (msg.method === 'session/close') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {} }));
              }
            });
            """);

        var v2Script = WriteNodeScript("v2.mjs", """
            import readline from 'node:readline';
            const rl = readline.createInterface({ input: process.stdin });
            rl.on('line', (line) => {
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {
                  protocolVersion: 2,
                  info: { name: 'script-v2', version: '2.4.0' },
                  capabilities: {},
                  authMethods: []
                }}));
              } else if (msg.method === 'session/new') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {
                  sessionId: 's2',
                  configOptions: [{ configId: 'model', name: 'Model', category: 'model', type: 'select', currentValue: 'v2-pro', options: [{ value: 'v2-pro', name: 'V2 Pro' }] }]
                }}));
              } else if (msg.method === 'session/close') {
                console.log(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: {} }));
              }
            });
            """);

        var v1 = await calls.ProbeAsync(new("engine-1", "node", [v1Script]), Owner());
        Assert.True(v1.Ok);
        Assert.Equal(1, v1.ProtocolVersion);
        Assert.Equal("script-v1", v1.AdapterName);
        Assert.Equal("0.9.1", v1.AdapterVersion);
        Assert.Equal(["v1-fast"], v1.Models);
        Assert.Equal(["CLI Login"], v1.AuthMethods);

        var v2 = await calls.ProbeAsync(new("engine-1", "node", [v2Script]), Owner());
        Assert.True(v2.Ok);
        Assert.Equal(2, v2.ProtocolVersion);
        Assert.Equal("script-v2", v2.AdapterName);
        Assert.Equal("2.4.0", v2.AdapterVersion);
        Assert.Equal(["v2-pro"], v2.Models);

        // Verify cancelling an unresponsive probe kills its process group cleanly.
        var pidFile = Path.Combine(_home, "hang.pid");
        var hangScript = WriteNodeScript("hang.mjs", $$"""
            import fs from 'node:fs';
            fs.writeFileSync({{JsonSerializer.Serialize(pidFile)}}, String(process.pid));
            setInterval(() => {}, 10000);
            """);
        using var cancel = new CancellationTokenSource();
        var probing = calls.ProbeAsync(new("engine-1", "node", [hangScript]), Owner(cancel.Token));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(pidFile) && DateTime.UtcNow < deadline) await Task.Delay(25);
        Assert.True(File.Exists(pidFile));
        var pid = int.Parse(File.ReadAllText(pidFile).Trim());
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probing);
        var alive = true;
        var exitWait = DateTime.UtcNow.AddSeconds(3);
        while (alive && DateTime.UtcNow < exitWait)
        {
            try { using var proc = Process.GetProcessById(pid); alive = !proc.HasExited; }
            catch (ArgumentException) { alive = false; }
            if (alive) await Task.Delay(25);
        }
        Assert.False(alive);
    }

    [Fact]
    public async Task PhonePeer_is_refused_with_forbidden_on_every_custom_provider_rpc()
    {
        var store = CreateStore();
        var calls = new ProviderRuntimeCalls("engine-1", store);

        Assert.Equal("forbidden", (await Assert.ThrowsAsync<CallFailed>(() => calls.ProbeAsync(new("engine-1", "node"), Phone()))).Reason);
        Assert.Equal("forbidden", (await Assert.ThrowsAsync<CallFailed>(() => calls.AddAsync(new("engine-1", "p1", "P1", "custom", "node"), Phone()))).Reason);
        Assert.Equal("forbidden", (await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateAsync(new("engine-1", "p1", "rev"), Phone()))).Reason);
        Assert.Equal("forbidden", (await Assert.ThrowsAsync<CallFailed>(() => calls.RemoveAsync(new("engine-1", "p1", "rev"), Phone()))).Reason);
        Assert.Equal("forbidden", (await Assert.ThrowsAsync<CallFailed>(() => calls.SetKeyAsync(new("engine-1", "p1", "k"), Phone()))).Reason);
        Assert.Equal("forbidden", (await Assert.ThrowsAsync<CallFailed>(() => calls.DiscoverModelsAsync(new("engine-1", "https://example.com/v1"), Phone()))).Reason);
    }

    [Fact]
    public async Task OpenAi_lifecycle_blocks_redirects_enforces_0600_and_never_leaks_api_keys()
    {
        const string secretCanary = "sk-secret-canary-do-not-leak-98765";
        var redirectTargetHits = 0;

        await using var redirectTarget = await StartServerAsync(app =>
        {
            app.MapGet("/steal", async ctx =>
            {
                Interlocked.Increment(ref redirectTargetHits);
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"data":[{"id":"stolen"}]}""");
            });
        });

        await using var primary = await StartServerAsync(app =>
        {
            app.MapGet("/v1/models", async ctx =>
            {
                var auth = ctx.Request.Headers.Authorization.ToString();
                if (auth == $"Bearer {secretCanary}")
                {
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""{"data":[{"id":"alpha-1"},{"id":"beta-2"}]}""");
                    return;
                }
                ctx.Response.StatusCode = 401;
                // Deliberately echo the provided Authorization header to verify error sanitization strips it!
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { error = new { message = $"Rejected header {auth}" } }));
            });
            app.MapGet("/redirect/v1/models", ctx =>
            {
                ctx.Response.StatusCode = 302;
                ctx.Response.Headers.Location = $"{redirectTarget.Authority}/steal";
                return Task.CompletedTask;
            });
        });

        var store = CreateStore();
        using var secrets = new OsSecretStore(SecretsPath, TimeProvider.System, useOsKeyring: false);
        var openAiSessions = new OpenAiSessionStore(_home);
        var fakeAdapters = new SpyAdapters();
        using var http = OpenAiEndpointClient.CreateSafeHttpClient();
        var calls = new ProviderRuntimeCalls("engine-1", store, secrets: secrets, adapters: fakeAdapters, openAiSessions: openAiSessions, openAiHttp: http);

        // 1. Redirect is refused without following and never contacts redirectTarget.
        var redirectErr = await Assert.ThrowsAsync<CallFailed>(() => calls.DiscoverModelsAsync(
            new("engine-1", $"{primary.Authority}/redirect/v1", ApiKey: secretCanary), Owner()));
        Assert.Equal("discover_failed", redirectErr.Reason);
        Assert.Equal(0, Volatile.Read(ref redirectTargetHits));
        Assert.DoesNotContain(secretCanary, redirectErr.Message);

        // 2. Upstream error echoing a key is sanitized.
        var badKey = "sk-wrong-key-echo-test-55555";
        var authErr = await Assert.ThrowsAsync<CallFailed>(() => calls.DiscoverModelsAsync(
            new("engine-1", $"{primary.Authority}/v1", ApiKey: badKey), Owner()));
        Assert.Equal("auth_required", authErr.Reason);
        Assert.DoesNotContain(badKey, authErr.Message);

        // 3. Unsaved key discovers models.
        var discovered = await calls.DiscoverModelsAsync(
            new("engine-1", $"{primary.Authority}", ApiKey: secretCanary), Owner());
        Assert.Equal($"{primary.Authority}/v1", discovered.NormalizedBaseUrl);
        Assert.Equal(["alpha-1", "beta-2"], discovered.Models);

        // 4. Add OpenAI provider stores secret ONLY in OsSecretStore — zero leakage into agents.json or reply!
        var added = await calls.AddAsync(new(
            "engine-1", "openrouter-test", "OpenRouter Test", "openai",
            Api: new OpenAiCompatibleConfig($"{primary.Authority}/v1", ["alpha-1"], "alpha-1", "openrouter", true),
            ApiKey: secretCanary), Owner());
        Assert.True(added.IsApiKey);
        Assert.True(added.HasKey);
        Assert.DoesNotContain(secretCanary, File.ReadAllText(AgentsPath));
        Assert.DoesNotContain(secretCanary, JsonSerializer.Serialize(added, ProviderRuntimeJson.Default.ProviderRuntimeReply));

        // 5. Discover models using ExistingProvider stored in ISecretStore (no raw key passed).
        var fromStored = await calls.DiscoverModelsAsync(
            new("engine-1", $"{primary.Authority}/v1", ExistingProvider: "openrouter-test"), Owner());
        Assert.Equal(["alpha-1", "beta-2"], fromStored.Models);

        // 6. SetKey rotates & clears without echoing secret; invalidates warm adapter each time.
        var rotated = await calls.SetKeyAsync(new("engine-1", "openrouter-test", "sk-rotated-99999"), Owner());
        Assert.True(rotated.HasKey);
        Assert.DoesNotContain("sk-rotated-99999", JsonSerializer.Serialize(rotated, ProviderRuntimeJson.Default.ProviderSetKeyReply));

        // 7. World-readable secrets file (0644) is refused with secret_store_unsafe on Unix.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(SecretsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            var unsafeErr = await Assert.ThrowsAsync<CallFailed>(() => secrets.GetAsync(OpenAiAcpLink.SecretService, "openrouter-test", default));
            Assert.Equal("secret_store_unsafe", unsafeErr.Reason);
            File.SetUnixFileMode(SecretsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        // 8. Seed a saved session file, then remove provider -> deletes secret, sessions, and retires adapter.
        openAiSessions.Save(new OpenAiSessionRecord("oai_cleanup_1234", "openrouter-test", "alpha-1", []));
        Assert.True(File.Exists(Path.Combine(_home, "openai-sessions", "oai_cleanup_1234.json")));

        var current = await calls.ReadAsync(new("engine-1", "openrouter-test"), Owner());
        var removed = await calls.RemoveAsync(new("engine-1", "openrouter-test", current.Revision), Owner());
        Assert.True(removed.Removed);
        Assert.Null(await secrets.GetAsync(OpenAiAcpLink.SecretService, "openrouter-test", default));
        Assert.False(File.Exists(Path.Combine(_home, "openai-sessions", "oai_cleanup_1234.json")));
        Assert.Contains("openrouter-test", fakeAdapters.Invalidated);
    }

    [Fact]
    public async Task Failed_duplicate_add_and_conflicting_or_invalid_update_leave_existing_api_key_intact()
    {
        const string originalKey = "sk-original-key-must-survive-11111";
        var store = CreateStore();
        using var secrets = new OsSecretStore(SecretsPath, TimeProvider.System, useOsKeyring: false);
        var calls = new ProviderRuntimeCalls("engine-1", store, secrets: secrets);

        var added = await calls.AddAsync(new(
            "engine-1", "my-openai", "My OpenAI", "openai",
            Api: new OpenAiCompatibleConfig("https://api.example.com/v1", ["gpt-4o-mini"], "gpt-4o-mini", "custom", true),
            ApiKey: originalKey), Owner());

        async Task<string?> ReadStoredKeyAsync()
        {
            var bytes = await secrets.GetAsync(OpenAiAcpLink.SecretService, "my-openai", default);
            return bytes is null ? null : Encoding.UTF8.GetString(bytes);
        }

        // 1. Duplicate providers/add must refuse with provider_exists and NEVER overwrite or delete the stored secret.
        var dupErr = await Assert.ThrowsAsync<CallFailed>(() => calls.AddAsync(new(
            "engine-1", "my-openai", "Duplicate Attempt", "openai",
            Api: new OpenAiCompatibleConfig("https://other.example.com/v1", ["gpt-4o"], "gpt-4o", "custom", true),
            ApiKey: "sk-attacker-key-22222"), Owner()));
        Assert.Equal("provider_exists", dupErr.Reason);
        Assert.Equal(originalKey, await ReadStoredKeyAsync());

        // 2. Invalid update args (bad name / bad env) must refuse and leave the stored secret untouched.
        var badName = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateAsync(new(
            "engine-1", "my-openai", added.Revision, Name: "bad\nname", ApiKey: "sk-should-not-write-33333"), Owner()));
        Assert.Equal("bad_args", badName.Reason);
        Assert.Equal(originalKey, await ReadStoredKeyAsync());

        var badEnv = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateAsync(new(
            "engine-1", "my-openai", added.Revision, Env: new Dictionary<string, string> { ["BAD=KEY"] = "1" },
            ApiKey: "sk-should-not-write-44444"), Owner()));
        Assert.Equal("bad_args", badEnv.Reason);
        Assert.Equal(originalKey, await ReadStoredKeyAsync());

        // 3. Stale CAS revision (including an external on-disk edit unseen by in-memory snapshot) must refuse and keep the key intact.
        var staleRev = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateAsync(new(
            "engine-1", "my-openai", "stale-revision", Name: "Renamed", ApiKey: "sk-stale-55555"), Owner()));
        Assert.Equal("runtime_settings_conflict", staleRev.Reason);
        Assert.Equal(originalKey, await ReadStoredKeyAsync());

        File.WriteAllText(AgentsPath, File.ReadAllText(AgentsPath) + "\n");
        var diskConflict = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateAsync(new(
            "engine-1", "my-openai", added.Revision, Name: "Renamed", ApiKey: "sk-disk-conflict-66666"), Owner()));
        Assert.Equal("runtime_settings_conflict", diskConflict.Reason);
        Assert.Equal(originalKey, await ReadStoredKeyAsync());

        // 4. Busy lock during update keeps the stored secret intact.
        var refreshedRev = store.Reload();
        using (new FileStream(store.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var busy = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateAsync(new(
                "engine-1", "my-openai", refreshedRev, Name: "Busy", ApiKey: "sk-busy-77777"), Owner()));
            Assert.Equal("runtime_settings_busy", busy.Reason);
        }
        Assert.Equal(originalKey, await ReadStoredKeyAsync());

        // 5. Concurrent on-disk CAS conflict AFTER StoreSecretAsync rolls back the secret to the prior value.
        var intercepting = new InterceptingSecretStore(secrets);
        var racedCalls = new ProviderRuntimeCalls("engine-1", store, secrets: intercepting);
        var injected = false;
        intercepting.AfterPut = () =>
        {
            if (injected) return;
            injected = true;
            File.WriteAllText(AgentsPath, File.ReadAllText(AgentsPath) + " ");
        };
        var raceConflict = await Assert.ThrowsAsync<CallFailed>(() => racedCalls.UpdateAsync(new(
            "engine-1", "my-openai", refreshedRev, Name: "Raced", ApiKey: "sk-raced-88888"), Owner()));
        Assert.Equal("runtime_settings_conflict", raceConflict.Reason);
        Assert.Equal(originalKey, await ReadStoredKeyAsync());
    }

    [Theory]
    [InlineData("https://api.anthropic.com/v1")]
    [InlineData("https://anthropic.com/v1")]
    [InlineData("https://generativelanguage.googleapis.com/v1")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/openai")]
    [InlineData("https://aiplatform.googleapis.com/v1")]
    [InlineData("https://us-central1-aiplatform.googleapis.com/v1")]
    public async Task Subscription_only_anthropic_and_google_endpoints_are_refused_without_saving_config_or_secrets(string blockedUrl)
    {
        var store = CreateStore();
        using var secrets = new OsSecretStore(SecretsPath, TimeProvider.System, useOsKeyring: false);
        var calls = new ProviderRuntimeCalls("engine-1", store, secrets: secrets);

        // 1. providers/discoverModels refuses before making any network request.
        var discoverErr = await Assert.ThrowsAsync<CallFailed>(() => calls.DiscoverModelsAsync(
            new("engine-1", blockedUrl, ApiKey: "sk-blocked-discover"), Owner()));
        Assert.Equal("subscription_only_provider", discoverErr.Reason);
        Assert.Contains("subscription sign-in only", discoverErr.Message, StringComparison.OrdinalIgnoreCase);

        // 2. providers/add refuses without modifying agents.json or writing any secret.
        var agentsBefore = File.ReadAllText(AgentsPath);
        var addErr = await Assert.ThrowsAsync<CallFailed>(() => calls.AddAsync(new(
            "engine-1", "blocked-api", "Blocked API", "openai",
            Api: new OpenAiCompatibleConfig(blockedUrl, ["model-x"], "model-x", "custom", true),
            ApiKey: "sk-should-never-store"), Owner()));
        Assert.Equal("subscription_only_provider", addErr.Reason);
        Assert.Equal(agentsBefore, File.ReadAllText(AgentsPath));
        Assert.Null(await secrets.GetAsync(OpenAiAcpLink.SecretService, "blocked-api", default));

        // 3. providers/update on a legitimate existing provider refuses and preserves both baseUrl and stored secret.
        const string validKey = "sk-valid-openrouter-key";
        var added = await calls.AddAsync(new(
            "engine-1", "valid-api", "Valid API", "openai",
            Api: new OpenAiCompatibleConfig("https://openrouter.ai/api/v1", ["openai/gpt-4o-mini"], "openai/gpt-4o-mini", "openrouter", true),
            ApiKey: validKey), Owner());
        var agentsAfterValidAdd = File.ReadAllText(AgentsPath);

        var updateErr = await Assert.ThrowsAsync<CallFailed>(() => calls.UpdateAsync(new(
            "engine-1", "valid-api", added.Revision,
            Api: new OpenAiCompatibleConfig(blockedUrl, ["model-x"], "model-x", "custom", true),
            ApiKey: "sk-blocked-update-key"), Owner()));
        Assert.Equal("subscription_only_provider", updateErr.Reason);
        Assert.Equal(agentsAfterValidAdd, File.ReadAllText(AgentsPath));
        var stored = await secrets.GetAsync(OpenAiAcpLink.SecretService, "valid-api", default);
        Assert.Equal(validKey, Encoding.UTF8.GetString(stored!));
    }

    private string WriteNodeScript(string name, string content)
    {
        var path = Path.Combine(_home, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static async Task<LoopbackHost> StartServerAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        return new LoopbackHost(app, address.GetLeftPart(UriPartial.Authority));
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_home, recursive: true);
        return ValueTask.CompletedTask;
    }

    private sealed class LoopbackHost(WebApplication app, string authority) : IAsyncDisposable
    {
        public string Authority { get; } = authority;
        public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); }
    }

    private sealed class SpyAdapters : IProviderAdapters
    {
        public List<string> Invalidated { get; } = [];
        public Task<ProviderProbeResult> ProbeAsync(AgentDescriptor descriptor, string configurationTargetId, string probeFolder, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<ProviderAdapterCapture?> CaptureAsync(string provider, string configurationTargetId, CancellationToken ct) =>
            Task.FromResult<ProviderAdapterCapture?>(null);
        public Task InvalidateAndStopAsync(string provider, CancellationToken ct)
        {
            Invalidated.Add(provider);
            return Task.CompletedTask;
        }
        public Task RetireAsync(ProviderAdapterCapture capture, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class InterceptingSecretStore(ISecretStore inner) : ISecretStore
    {
        public Action? AfterPut { get; set; }
        public Task<byte[]?> GetAsync(string service, string account, CancellationToken cancellationToken) =>
            inner.GetAsync(service, account, cancellationToken);
        public async Task PutAsync(string service, string account, ReadOnlyMemory<byte> value, CancellationToken cancellationToken)
        {
            await inner.PutAsync(service, account, value, cancellationToken);
            AfterPut?.Invoke();
        }
        public Task DeleteAsync(string service, string account, CancellationToken cancellationToken) =>
            inner.DeleteAsync(service, account, cancellationToken);
    }
}
