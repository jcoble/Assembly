using System.Net;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Machines;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Remote.Install;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class ProviderUninstallBlockerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-uninstall-blockers-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task UninstallAsync_refuses_when_active_sign_in_or_workflow_exists_even_with_StopActiveSessions()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "user")).FullName;
        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);

        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        using var db = AppDatabase.Open(Path.Combine(home, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var launcher = new AgentsOnlyLauncher(() => agents);
        await using var registry = new SessionRegistry(hub, sessions, launcher, TimeProvider.System, TextWriter.Null, work);
        var profiles = new MachineStore(db);
        var status = new MachineStatus(topics, []);
        var machines = new MachineSet(new LocalMachine(hub, sessions, registry, new Assembly.Infrastructure.Chat.Attachments.AttachmentStore(Path.Combine(home, "att"))));
        var machinesFeature = new MachinesFeature(machines, status, () => { }, TimeProvider.System, store: profiles);
        await using var connections = new RemoteConnections(profiles, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null, machinesFeature);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);
        using var opsStore = new ProviderOpsStore(topics, TimeProvider.System);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null, opsStore.ActiveOpsFor);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);

        var stopCalled = false;
        using var http = new HttpClient(new NotFoundHandler());
        var service = new ProviderProvisioningService(
            policyStore, opsStore, safety, loginEnv, agents, launcher, profiles, connections,
            new StubUpdateSource(), new RemoteReleaseFeed(http), work, TimeProvider.System, http, TextWriter.Null,
            home, owningHome, () => [],
            (_, _, _) => Task.CompletedTask,
            (_, _, _) => { stopCalled = true; return Task.CompletedTask; });

        db.Writer.Write("seed.signin", scope =>
        {
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_meta (singleton INTEGER PRIMARY KEY, machine_id TEXT NOT NULL)");
            scope.Execute("INSERT OR REPLACE INTO engine_meta (singleton, machine_id) VALUES (1, 'local-engine')");
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_sign_in (id TEXT PRIMARY KEY, machine TEXT NOT NULL, provider TEXT NOT NULL, state TEXT NOT NULL)");
            scope.Execute("INSERT INTO engine_sign_in (id, machine, provider, state) VALUES ('signin-1', 'local-engine', 'claude', 'waiting_for_person')");
            return 0;
        });

        // 1. Active sign-in blocks uninstall even when StopActiveSessions is true.
        var signInErr = await Assert.ThrowsAsync<CallFailed>(() => service.UninstallAsync(
            new ProviderUninstallArgs("provider_machine", "local", "claude", "all", StopActiveSessions: true),
            CancellationToken.None));
        Assert.Equal("provider_busy", signInErr.Reason);
        Assert.False(stopCalled, "Must refuse before stopping unrelated sessions when non-session blockers exist.");
        Assert.Empty(opsStore.ActiveOpsFor("local", "claude"));

        // 2. Active workflow blocks uninstall even when StopActiveSessions is true.
        var wfSession = sessions.Create("claude", _root);
        db.Writer.Write("seed.workflow", scope =>
        {
            scope.Execute("DELETE FROM engine_sign_in WHERE id='signin-1'");
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_run (id TEXT PRIMARY KEY, machine TEXT NOT NULL, title TEXT, state TEXT NOT NULL, ended_ms INTEGER)");
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_step (id TEXT PRIMARY KEY, run_id TEXT NOT NULL, session_id TEXT)");
            scope.Execute("INSERT INTO engine_run (id, machine, title, state, ended_ms) VALUES ('run-1', 'local-engine', 'Deploy workflow', 'running', NULL)");
            scope.Execute("INSERT INTO engine_step (id, run_id, session_id) VALUES ('step-1', 'run-1', $s)",
                new SqlArg("$s", wfSession.SessionId));
            return 0;
        });

        var workflowErr = await Assert.ThrowsAsync<CallFailed>(() => service.UninstallAsync(
            new ProviderUninstallArgs("provider_machine", "local", "claude", "all", StopActiveSessions: true),
            CancellationToken.None));
        Assert.Equal("provider_busy", workflowErr.Reason);
        Assert.False(stopCalled);
        Assert.Empty(opsStore.ActiveOpsFor("local", "claude"));
    }

    [Fact]
    public async Task RemoteProviderOpClient_StopRemoteSessionsAsync_drains_remote_helper_sessions_before_returning()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "remote-stop-home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "remote-stop-user")).FullName;
        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);

        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        using var db = AppDatabase.Open(Path.Combine(home, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-remote-stop"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var launcher = new AgentsOnlyLauncher(() => agents);
        await using var registry = new SessionRegistry(hub, sessions, launcher, TimeProvider.System, TextWriter.Null, work);
        using var opsStore = new ProviderOpsStore(topics, TimeProvider.System);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null, opsStore.ActiveOpsFor);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);

        var drained = new List<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feature = new ProviderRemoteOpsFeature(
            loginEnv, agents, launcher, opsStore, safety, work, home, owningHome,
            new HttpClient(new NotFoundHandler()), TimeProvider.System, () => [],
            closeSessionsAsync: async (ids, ct) =>
            {
                await gate.Task.WaitAsync(ct);
                drained.AddRange(ids);
            });

        var calls = new SimpleCallRegistry();
        feature.Register(calls);

        var stopTask = RemoteProviderOpClient.StopRemoteSessionsAsync(
            calls.InvokeOwnerAsync, ["helper-session-1", "turn-session-2"], CancellationToken.None);
        Assert.False(stopTask.IsCompleted, "StopRemoteSessionsAsync must wait until remote close/drain finishes.");
        gate.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["helper-session-1", "turn-session-2"], drained);
    }

    [Fact]
    public async Task ProviderRemoteOpsFeature_startUninstallOp_enforces_remote_blockers_drains_helpers_and_retires_adapter()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "remote-uninst-home")).FullName;
        var owningHome = Directory.CreateDirectory(Path.Combine(_root, "remote-uninst-user")).FullName;
        var agentsPath = Path.Combine(home, "agents.json");
        AgentsFile.EnsureEmptyFile(agentsPath);

        var topics = new Topics();
        var agents = new AgentsFile(agentsPath);
        agents.BindOwner("local", topics);
        using var db = AppDatabase.Open(Path.Combine(home, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-remote-uninst"), summaries);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var launcher = new AgentsOnlyLauncher(() => agents);
        await using var registry = new SessionRegistry(hub, sessions, launcher, TimeProvider.System, TextWriter.Null, work);
        using var opsStore = new ProviderOpsStore(topics, TimeProvider.System);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null, opsStore.ActiveOpsFor);
        var loginEnv = new LoginEnvironmentSnapshot("/bin/sh", owningHome, home);

        var closedIds = new List<string>();
        var retiredProviders = new List<string>();
        var remoteOnlySession = sessions.Create("antigravity", _root);
        // Simulate remote-only active background helper (Background > 0, RunId == null).
        summaries.ApplyRemote(sessions.Item(remoteOnlySession) with { Background = 1 });

        var feature = new ProviderRemoteOpsFeature(
            loginEnv, agents, launcher, opsStore, safety, work, home, owningHome,
            new HttpClient(new NotFoundHandler()), TimeProvider.System, () => [],
            closeSessionsAsync: (ids, _) =>
            {
                closedIds.AddRange(ids);
                foreach (var id in ids)
                    if (sessions.Get(id) is { } s)
                        summaries.ApplyRemote(sessions.Item(s) with { Background = 0 });
                return Task.CompletedTask;
            },
            retireProviderAsync: (provider, _) =>
            {
                retiredProviders.Add(provider);
                return Task.FromResult(true);
            });

        var calls = new SimpleCallRegistry();
        feature.Register(calls);

        // 1. Without StopActiveSessions, remote-only background helper refuses uninstall cleanly.
        var refused = await RemoteProviderOpClient.RunAsync(
            calls.InvokeOwnerAsync,
            "startUninstallOp",
            JsonSerializer.SerializeToElement(new RemoteLocalUninstallArgs("antigravity", "all", StopActiveSessions: false), ProviderOpsJson.Default.RemoteLocalUninstallArgs),
            onProgress: null,
            CancellationToken.None);
        Assert.False(refused.Succeeded);
        Assert.Equal("active_sessions_running", refused.ErrorCode);
        Assert.Empty(closedIds);
        Assert.Empty(retiredProviders);

        // 2. With StopActiveSessions=true, remote drains helper sessions and retires warm SharedAdapter before uninstall.
        var allowed = await RemoteProviderOpClient.RunAsync(
            calls.InvokeOwnerAsync,
            "startUninstallOp",
            JsonSerializer.SerializeToElement(new RemoteLocalUninstallArgs("antigravity", "all", StopActiveSessions: true), ProviderOpsJson.Default.RemoteLocalUninstallArgs),
            onProgress: null,
            CancellationToken.None);
        Assert.True(allowed.Succeeded, allowed.ErrorDetail);
        Assert.Equal([remoteOnlySession.SessionId], closedIds);
        Assert.Equal(["antigravity"], retiredProviders);

        // 3. Remote-only engine_sign_in refuses uninstall with provider_busy even when StopActiveSessions=true.
        db.Writer.Write("seed.remote.signin", scope =>
        {
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_meta (singleton INTEGER PRIMARY KEY, machine_id TEXT NOT NULL)");
            scope.Execute("INSERT OR REPLACE INTO engine_meta (singleton, machine_id) VALUES (1, 'remote-engine')");
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_sign_in (id TEXT PRIMARY KEY, machine TEXT NOT NULL, provider TEXT NOT NULL, state TEXT NOT NULL)");
            scope.Execute("INSERT INTO engine_sign_in (id, machine, provider, state) VALUES ('rem-si', 'remote-engine', 'antigravity', 'finishing')");
            return 0;
        });
        var busy = await RemoteProviderOpClient.RunAsync(
            calls.InvokeOwnerAsync,
            "startUninstallOp",
            JsonSerializer.SerializeToElement(new RemoteLocalUninstallArgs("antigravity", "all", StopActiveSessions: true), ProviderOpsJson.Default.RemoteLocalUninstallArgs),
            onProgress: null,
            CancellationToken.None);
        Assert.False(busy.Succeeded);
        Assert.Equal("provider_busy", busy.ErrorCode);
    }

    private sealed class SimpleCallRegistry : ICallRegistry
    {
        private readonly Dictionary<string, Func<JsonElement, CallContext, Task<JsonElement>>> _reads = new(StringComparer.Ordinal);

        public void Read<TArgs, TResult>(string feature, string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result, Func<TArgs, CallContext, Task<TResult>> handler, bool bulk = false)
        {
            _reads[$"{feature}/{method}"] = async (json, call) =>
            {
                var parsed = json.Deserialize(args)!;
                var value = await handler(parsed, call);
                return JsonSerializer.SerializeToElement(value, result);
            };
        }

        internal Task<JsonElement> InvokeOwnerAsync(string feature, string method, JsonElement args, CancellationToken ct) =>
            _reads[$"{feature}/{method}"](args, new CallContext(ct, "owner-conn", Peer: new OwnerPeer()));

        public void Write<TArgs, TResult>(string feature, string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result, Func<TArgs, CallContext, Task<Func<IWriteScope, TResult>>> handler,
            Func<TArgs, string?>? order = null, Action<TArgs, CallContext>? failed = null, bool bulk = false) => throw new NotSupportedException();
        public void Save<TValue>(string feature, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TValue> value, Action<string, TValue, IWriteScope> save) => throw new NotSupportedException();
        public void Closed(Action<string> connection) => throw new NotSupportedException();
        public void Topic<TItem>(string topic, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TItem> item, Func<TItem, string> key, Func<string?, CallContext, IReadOnlyList<TItem>> state, bool terminal = false) => throw new NotSupportedException();
        public void Rows(string topic, Func<string, long?, CallContext, (long Seq, IReadOnlyList<string> Rows)> state, Action<string, CallContext>? opened = null) => throw new NotSupportedException();
    }

    private sealed class StubUpdateSource : IUpdateSource
    {
        public Task<UpdateWanted> WantedAsync(CancellationToken ct, bool fresh = false) =>
            Task.FromResult(new UpdateWanted(
                null,
                null,
                new Dictionary<string, string?>(),
                null,
                new Dictionary<string, string?>()));
        public bool StartsRemoteUpdates(string machine) => false;
        public Task InstallAsync(string machine, Action<string> progress, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateAsync(IReadOnlyList<MachineBehind> machines, bool automatic, Action<string> progress, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
