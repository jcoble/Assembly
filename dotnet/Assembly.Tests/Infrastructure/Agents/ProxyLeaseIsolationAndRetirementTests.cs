using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Remote.Forwarding;
using Assembly.Infrastructure.Transcript;
using Assembly.Remote.Record;
using Assembly.Tests.Core.Acp;

namespace Assembly.Tests.Infrastructure.Agents;

public sealed class ProxyLeaseIsolationAndRetirementTests : IDisposable
{
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(5);
    private readonly string _work = Directory.CreateTempSubdirectory("assembly-proxy-iso-").FullName;

    [Fact]
    public async Task Injects_proxy_env_strictly_into_leased_provider_and_clears_on_connection_close()
    {
        var registry = new RuntimeProxyRegistry();
        using var connA = new CancellationTokenSource();
        using var connB = new CancellationTokenSource();
        var calls = new ProviderProxyCalls(registry: registry, probeTcpAsync: (_, _, _) => Task.FromResult(true));

        // Connection A leases a US proxy strictly for muse.
        var setReply = await calls.SetLeaseAsync(
            new SetProxyLeaseArgs("muse", "http://assembly:secretA@127.0.0.1:41001", "ssh", ProbeReachability: true),
            new CallContext(CancellationToken.None, "conn-A", connA.Token, Peer: new OwnerPeer()));
        Assert.True(setReply.Active);
        Assert.True(setReply.Reachable);

        // Connection B is isolated and has a non-owner check rejected.
        await Assert.ThrowsAsync<CallFailed>(() => calls.SetLeaseAsync(
            new SetProxyLeaseArgs("muse", "http://assembly:bad@127.0.0.1:41002", "ssh", ProbeReachability: false),
            new CallContext(CancellationToken.None, "conn-B", connB.Token, Peer: new UnknownPeer())));

        var launcher = new AdapterLauncher([], _work, new UnclaimedPermissions(), registry);

        var museEnv = new Dictionary<string, string?>(StringComparer.Ordinal);
        launcher.ApplyRuntimeEnvironment("muse", museEnv);
        Assert.Equal("http://assembly:secretA@127.0.0.1:41001", museEnv["HTTPS_PROXY"]);
        Assert.Equal("http://assembly:secretA@127.0.0.1:41001", museEnv["https_proxy"]);
        Assert.Equal("http://assembly:secretA@127.0.0.1:41001", museEnv["ALL_PROXY"]);
        Assert.Equal("http://assembly:secretA@127.0.0.1:41001", museEnv["all_proxy"]);

        // Sibling providers receive ZERO proxy env vars.
        var claudeEnv = new Dictionary<string, string?>(StringComparer.Ordinal);
        var codexEnv = new Dictionary<string, string?>(StringComparer.Ordinal);
        launcher.ApplyRuntimeEnvironment("claude", claudeEnv);
        launcher.ApplyRuntimeEnvironment("codex", codexEnv);
        Assert.Empty(claudeEnv);
        Assert.Empty(codexEnv);
        Assert.NotEqual("", launcher.RuntimeTag("muse"));
        Assert.Equal("", launcher.RuntimeTag("claude"));

        // Connection A closes -> lease is immediately cleared automatically.
        await connA.CancelAsync();
        Assert.Null(registry.GetActiveLease("muse"));
        Assert.Equal("", launcher.RuntimeTag("muse"));
    }

    [Fact]
    public async Task SharedAdapter_retires_warm_idle_adapter_immediately_when_RuntimeTag_changes()
    {
        var registry = new RuntimeProxyRegistry();
        using var conn = new CancellationTokenSource();
        var descriptor = new AgentDescriptor("muse", "Muse", "/usr/bin/env", ["muse", "acp"], new Dictionary<string, string>(), VendorFamily: "muse");
        var launcher = new ScriptedRuntimeLauncher(descriptor, registry);
        await using var shared = new SharedAdapter(launcher, "muse", TimeProvider.System, TextWriter.Null);

        // Turn 1: launches warm adapter #1 with no proxy lease (RuntimeTag == "").
        var first = await shared.GetAsync(new StageTimes(TimeProvider.System), CancellationToken.None);
        Assert.Equal(1, launcher.Launches);
        await shared.ReleaseAsync(first);

        // Without lease change, warm adapter #1 is reused during IdleGrace.
        var reused = await shared.GetAsync(new StageTimes(TimeProvider.System), CancellationToken.None);
        Assert.Same(first, reused);
        Assert.Equal(1, launcher.Launches);
        await shared.ReleaseAsync(reused);

        // Enable US proxy lease -> RuntimeTag changes -> SharedAdapter MUST retire warm adapter #1 immediately!
        registry.SetLease("muse", "conn-1", "http://assembly:tok1@127.0.0.1:42001", "ssh", conn.Token);
        var proxied = await shared.GetAsync(new StageTimes(TimeProvider.System), CancellationToken.None);
        Assert.NotSame(first, proxied);
        Assert.Equal(2, launcher.Launches);
        Assert.Equal("http://assembly:tok1@127.0.0.1:42001", launcher.ObservedProxyUrls[^1]);
        await first.Link.Exited.WaitAsync(Bounded);
        await shared.ReleaseAsync(proxied);
    }

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { }
    }

    private sealed record UnknownPeer : CallPeer;

    private sealed class ScriptedRuntimeLauncher(AgentDescriptor descriptor, RuntimeProxyRegistry registry) : IAgentLauncher
    {
        public int Launches { get; private set; }
        public List<string?> ObservedProxyUrls { get; } = [];
        public IReadOnlyList<AgentDescriptor> Agents => [descriptor];
        public bool CanRunTerminalAuthentication => false;
        public void ValidateFolder(string folder) { }
        public string RuntimeTag(string agentId) => registry.RuntimeTag(agentId);

        public Task<IAgentLink> LaunchAsync(string agentId, StageTimes stages, CancellationToken cancellationToken) =>
            LaunchConfiguredAsync(descriptor, new Dictionary<string, string>(), stages, cancellationToken);

        public Task<IAgentLink> LaunchConfiguredAsync(AgentDescriptor d, IReadOnlyDictionary<string, string> env,
            StageTimes stages, CancellationToken cancellationToken)
        {
            Launches++;
            ObservedProxyUrls.Add(registry.GetActiveLease(d.Id)?.ProxyUrl);
            var agent = new FakeAgent();
            var client = new AcpClient(agent.ClientReads, agent.ClientWrites, new AllowOncePolicy(), TranscriptLog.Discard());
            var link = new ScriptedLink(agent, client);
            return Task.FromResult<IAgentLink>(link);
        }

        public Task<IAgentLink> LaunchSignInAsync(AgentDescriptor d, IReadOnlyDictionary<string, string> env,
            IPermissionPolicy policy, StageTimes stages, CancellationToken cancellationToken) =>
            LaunchConfiguredAsync(d, env, stages, cancellationToken);
    }

    private sealed class ScriptedLink : IAgentLink
    {
        private readonly FakeAgent _agent;
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _responder;

        public ScriptedLink(FakeAgent agent, AcpClient client)
        {
            _agent = agent;
            Client = client;
            _responder = RespondAsync();
        }

        public AcpClient Client { get; }
        public Task Exited => _exited.Task;

        private async Task RespondAsync()
        {
            try
            {
                var request = await _agent.ReadAsync("initialize");
                await _agent.ReplyAsync(request, """{"protocolVersion":2,"info":{"name":"muse","version":"1.4.25"},"capabilities":{}}""");
            }
            catch (Exception) { }
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            _agent.CloseOutput();
            try { await _responder; } catch (Exception) { }
            _exited.TrySetResult();
        }
    }
}
