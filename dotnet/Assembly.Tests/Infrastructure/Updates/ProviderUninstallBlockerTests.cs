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
