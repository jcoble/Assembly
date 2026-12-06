using System.Net;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Machines;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Remote.Install;
using Assembly.Infrastructure.Topics;
using Assembly.Infrastructure.Updates;
using Assembly.Infrastructure.Updates.Providers;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Remote;

namespace Assembly.Tests.Infrastructure.Updates;

public sealed class Tier3RemoteUninstallTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("assembly-tier3-uninstall-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task ReleaseUpdateSource_coalesces_concurrent_reads_and_feed_backs_off_after_429()
    {
        var calls = 0;
        var listingUrl = "https://api.github.com/repos/jcoble/Assembly/releases?per_page=100";
        var latestJson = "{\"version\":\"1.2.3\"}"u8.ToArray();
        var baseUrl = "https://github.com/jcoble/Assembly/releases/download/assembly-v1.2.3/";
        var archiveName = $"assembly-remote-backend-1.2.3-{RemoteReleaseFeed.Target}.tar.gz";
        var listingBody = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new object[]
        {
            new
            {
                tag_name = "assembly-v1.2.3",
                draft = false,
                prerelease = false,
                assets = new object[]
                {
                    new { name = "latest.json", size = latestJson.Length, browser_download_url = baseUrl + "latest.json" },
                    new { name = archiveName, size = 1000, browser_download_url = baseUrl + archiveName },
                    new { name = archiveName + ".download.json", size = 100, browser_download_url = baseUrl + archiveName + ".download.json" },
                    new { name = archiveName + ".download.json.sig", size = 64, browser_download_url = baseUrl + archiveName + ".download.json.sig" }
                }
            }
        }));

        var handler = new DelegateHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            if (url == listingUrl)
            {
                var n = Interlocked.Increment(ref calls);
                if (n == 1)
                {
                    await Task.Delay(30, ct);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(listingBody) };
                }
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120)) }
                };
            }
            if (url == baseUrl + "latest.json")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(latestJson) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var feed = new RemoteReleaseFeed(new HttpClient(handler));
        await using var jobs = new RemoteReleaseJobs(
            new RemoteReleaseInstall(feed, new RecordingRemoteShell(), TimeProvider.System),
            (_, _) => null,
            (_, _) => Task.CompletedTask,
            feed);
        var releaseSource = new ReleaseUpdateSource(new CliReleaseSource(new HttpClient(handler), TimeProvider.System),
            jobs, TimeProvider.System);

        // 5 concurrent callers hit WantedAsync -> 1 listing HTTP request + backoff verified on feed.LatestAsync after 429.
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => releaseSource.WantedAsync(CancellationToken.None)));
        Assert.Equal(1, calls);
        Assert.All(results, r => Assert.Equal("1.2.3", r.App));

        // Direct LatestAsync call triggers 429 rate-limit record; immediate second call backs off without hitting network.
        await Assert.ThrowsAsync<CallFailed>(() => feed.LatestAsync(CancellationToken.None));
        var callsAfterFirst = calls;
        var secondBackoff = await Assert.ThrowsAsync<CallFailed>(() => feed.LatestAsync(CancellationToken.None));
        Assert.Equal("rate_limited", secondBackoff.Reason);
        Assert.Equal(callsAfterFirst, calls);
    }

    [Fact]
    public async Task Tier3_uninstall_leaves_machine_and_mirror_intact_on_unreachable_SSH_then_removes_cleanly_when_reachable()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "assembly.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts"), summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);

        var status = new MachineStatus(topics, ["workbox-old"]);
        var machines = new MachineSet(new LocalMachine(hub, sessions, registry, new Assembly.Infrastructure.Chat.Attachments.AttachmentStore(Path.Combine(_root, "att"))));
        var profiles = new MachineStore(db);
        var profile = new SavedMachine("workbox-old", "workbox-old.example", 2222, SavedMachine.InstalledTokenFile);
        profiles.Import(profile);
        sessions.Add("remote-hist-1", "claude", "/repo", "workbox-old");
        db.Writer.Write("mirror.seed", scope =>
        {
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_mirror(machine TEXT PRIMARY KEY, name TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, through INTEGER NOT NULL DEFAULT 0, at_json TEXT, retained_after INTEGER NOT NULL DEFAULT 0, state TEXT NOT NULL, updated_ms INTEGER NOT NULL DEFAULT 0);");
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_mirror_row(machine TEXT NOT NULL, entity_kind TEXT NOT NULL, entity_id TEXT NOT NULL, generation INTEGER NOT NULL, version INTEGER NOT NULL, row_json TEXT NOT NULL, PRIMARY KEY(machine,generation,entity_kind,entity_id));");
            scope.Execute("CREATE TABLE IF NOT EXISTS engine_event(id TEXT PRIMARY KEY, version INTEGER NOT NULL, machine TEXT NOT NULL, created_ms INTEGER NOT NULL, updated_ms INTEGER NOT NULL, seq INTEGER NOT NULL, kind TEXT NOT NULL, entity_kind TEXT NOT NULL, entity_id TEXT NOT NULL, entity_version INTEGER NOT NULL, at_ms INTEGER NOT NULL, late INTEGER NOT NULL, data_json TEXT NOT NULL);");
            scope.Execute("INSERT INTO engine_mirror(machine,name,generation,through,retained_after,state,updated_ms) VALUES('engine-workbox-old','workbox-old',1,0,0,'live',1000);");
            return 0;
        });

        var failingShell = new FailingRemoteShell();
        var releaseFeed = new RemoteReleaseFeed(new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))));
        var remoteInstallFailing = new RemoteReleaseInstall(releaseFeed, failingShell, TimeProvider.System);
        var machinesFeature = new MachinesFeature(machines, status, () => { }, TimeProvider.System, store: profiles);
        await using var connections = new RemoteConnections(profiles, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null, machinesFeature);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);
        policyStore.SetHold("workbox-old", "claude", true);

        // 1. Unreachable SSH must NOT wipe profile, holds, or mirrored Engine state; lets UI offer explicit list removal.
        var failingSvc = new RemoteHostUninstallService(db, profiles, connections, remoteInstallFailing, safety, policyStore, TimeProvider.System);
        var unreachableReply = await failingSvc.UninstallAsync(new UninstallRemoteArgs("workbox-old", DeleteRemoteData: true, PurgeLocalCache: false), CancellationToken.None);

        Assert.False(unreachableReply.Uninstalled);
        Assert.True(unreachableReply.SshUnreachable);
        Assert.Null(unreachableReply.RetiredMachineId);
        Assert.Equal(1, unreachableReply.PreservedHistoryCount);
        Assert.NotNull(profiles.Get("workbox-old", CancellationToken.None));
        Assert.True(policyStore.HasHold("workbox-old", "claude"));
        Assert.Equal("live", db.QueryFirst("SELECT state FROM engine_mirror WHERE machine='engine-workbox-old'", r => r.Text(0), CancellationToken.None));

        // 2. When SSH succeeds, profile & holds are cleared, mirror is retired, and cached history count is returned when preserved.
        var okShell = new RecordingRemoteShell();
        var remoteInstallOk = new RemoteReleaseInstall(releaseFeed, okShell, TimeProvider.System);
        var okSvc = new RemoteHostUninstallService(db, profiles, connections, remoteInstallOk, safety, policyStore, TimeProvider.System);
        var reply = await okSvc.UninstallAsync(new UninstallRemoteArgs("workbox-old", DeleteRemoteData: false, PurgeLocalCache: false), CancellationToken.None);

        Assert.True(reply.Uninstalled);
        Assert.False(reply.SshUnreachable);
        Assert.Equal("engine-workbox-old", reply.RetiredMachineId);
        Assert.Equal(1, reply.PreservedHistoryCount);
        Assert.Null(profiles.Get("workbox-old", CancellationToken.None));
        Assert.False(policyStore.HasHold("workbox-old", "claude"));
        Assert.Equal("retired", db.QueryFirst("SELECT state FROM engine_mirror WHERE machine='engine-workbox-old'", r => r.Text(0), CancellationToken.None));
    }

    [Fact]
    public async Task RemoteReleaseInstall_UninstallRemoteHostAsync_issues_safe_systemd_stop_and_delete_flags()
    {
        var recordingShell = new RecordingRemoteShell();
        var releaseFeed = new RemoteReleaseFeed(new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))));
        var install = new RemoteReleaseInstall(releaseFeed, recordingShell, TimeProvider.System);
        var machine = new SavedMachine("box-a", "user@box-a", 47000, SavedMachine.InstalledTokenFile);

        await install.UninstallRemoteHostAsync(machine, deleteData: false, CancellationToken.None);
        Assert.Single(recordingShell.Commands);
        Assert.Contains("systemctl --user stop assembly-host.service", recordingShell.Commands[0], StringComparison.Ordinal);
        Assert.Contains("rm -f \"$HOME/.config/systemd/user/assembly-host.service\"", recordingShell.Commands[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\"$HOME/.local/share/assembly\"", recordingShell.Commands[0], StringComparison.Ordinal);

        recordingShell.Commands.Clear();
        await install.UninstallRemoteHostAsync(machine, deleteData: true, CancellationToken.None);
        Assert.Contains("\"$HOME/.local/share/assembly\"", recordingShell.Commands[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tier3_InspectAsync_probes_real_ssh_reachability_when_tunnel_is_offline()
    {
        var topics = new Topics();
        using var db = AppDatabase.Open(Path.Combine(_root, "inspect.db"), TimeProvider.System, topics);
        var store = RowStore.Open(db);
        var summaries = SessionSummaries.Load(store);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts-inspect"), summaries);
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        using var hub = new LiveHub(store, topics: topics, summaries: summaries);
        await using var registry = new SessionRegistry(hub, sessions, new FakeLauncher(), TimeProvider.System, TextWriter.Null, work);
        var status = new MachineStatus(topics, ["workbox-offline"]);
        var machines = new MachineSet(new LocalMachine(hub, sessions, registry, new Assembly.Infrastructure.Chat.Attachments.AttachmentStore(Path.Combine(_root, "att-inspect"))));
        var profiles = new MachineStore(db);
        profiles.Import(new SavedMachine("workbox-offline", "workbox-offline.example", 9797, SavedMachine.InstalledTokenFile));
        var machinesFeature = new MachinesFeature(machines, status, () => { }, TimeProvider.System, store: profiles);
        await using var connections = new RemoteConnections(profiles, db.Writer, machines, status, hub, sessions, topics, TextWriter.Null, machinesFeature);
        var safety = new ProviderSafetyService(db, sessions, summaries, registry, null, null, null);
        var policyStore = new ProviderPolicyStore(new PreferenceStore(db), db.Writer);
        var releaseFeed = new RemoteReleaseFeed(new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))));

        // Tunnel is offline (connections.ByName is null), yet SSH succeeds -> SshUnreachable must be false.
        var okShell = new RecordingRemoteShell();
        var okSvc = new RemoteHostUninstallService(db, profiles, connections,
            new RemoteReleaseInstall(releaseFeed, okShell, TimeProvider.System), safety, policyStore, TimeProvider.System);
        var reachableInspect = await okSvc.InspectAsync("workbox-offline", CancellationToken.None);
        Assert.False(reachableInspect.SshUnreachable);
        Assert.Contains("true", okShell.Commands);

        // Tunnel is offline AND SSH probe fails -> SshUnreachable must be true.
        var failingSvc = new RemoteHostUninstallService(db, profiles, connections,
            new RemoteReleaseInstall(releaseFeed, new FailingRemoteShell(), TimeProvider.System), safety, policyStore, TimeProvider.System);
        var unreachableInspect = await failingSvc.InspectAsync("workbox-offline", CancellationToken.None);
        Assert.True(unreachableInspect.SshUnreachable);
    }

    private sealed class FailingRemoteShell : RemoteReleaseShell
    {
        internal override Task<string> RunAsync(string target, string command, Action<string>? line, CancellationToken ct) =>
            throw new CallFailed("ssh: connect to host unreachable", "ssh_failed");
    }

    private sealed class RecordingRemoteShell : RemoteReleaseShell
    {
        internal readonly List<string> Commands = [];
        internal override Task<string> RunAsync(string target, string command, Action<string>? line, CancellationToken ct)
        {
            Commands.Add(command);
            return Task.FromResult("");
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request, cancellationToken);
    }
}
