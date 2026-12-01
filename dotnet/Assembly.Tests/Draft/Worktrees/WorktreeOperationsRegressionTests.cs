using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Chat.Worktrees;
using Assembly.Infrastructure.Engine.Sessions;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Projects;
using Assembly.Tests.Draft.Base.Chat;
using Assembly.Tests.Infrastructure.Remote;

using Assembly.Tests.Support;

namespace Assembly.Tests.Draft.Worktrees;

public sealed class WorktreeOperationsRegressionTests : IDisposable
{
    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string _temp = Directory.CreateTempSubdirectory("worktree-regressions-").FullName;
    private readonly GitCli _git = new();

    public void Dispose()
    {
        if (Directory.Exists(_temp)) Directory.Delete(_temp, true);
    }

    [Fact]
    public async Task Archive_and_remove_from_session_inside_linked_worktree_succeed_and_count_renames_once()
    {
        var repo = Path.Combine(_temp, "harbor-api");
        await InitRepoAsync(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "original.txt"), "hello\n");
        await File.WriteAllTextAsync(Path.Combine(repo, "second.txt"), "two\n");
        await GitAsync(repo, "add", "original.txt", "second.txt");
        await GitAsync(repo, "-c", "commit.gpgsign=false", "commit", "-m", "Add baseline files");
        await GitAsync(repo, "push", "origin", "main");

        var linkedClean = Path.Combine(_temp, "harbor-api-clean");
        var linkedDirty = Path.Combine(_temp, "harbor-api-dirty");
        await GitAsync(repo, "worktree", "add", "-b", "feature/clean", linkedClean);
        await GitAsync(repo, "worktree", "add", "-b", "feature/dirty", linkedDirty);
        // Stage one rename (emits two NUL records in `git status --porcelain=v1 -z`) plus one modified file = 2 dirty files total.
        await GitAsync(linkedDirty, "mv", "original.txt", "renamed.txt");
        await File.WriteAllTextAsync(Path.Combine(linkedDirty, "second.txt"), "two-edited\n");

        await using var host = new TwoHosts.Host(windowCalls: true);
        await using var work = new BackgroundWork(host.Fixture.Time, TextWriter.Null);
        var ops = new GitOperations(work, host.Topics, host.Fixture.Time, host.Fixture.Machine);
        var routes = new SourceControlFeature(host.Sessions, host.Fixture.Db, ops, null, null, _git);
        host.AdditionalFeatures = calls =>
            new WorktreesFeature(host.Sessions, _git, new CheckoutWrites(), routes, time: host.Fixture.Time).Register(calls);
        await host.Start();

        var sessionClean = host.Sessions.Create("custom-cli", linkedClean, workingFolder: linkedClean).SessionId;
        var sessionDirty = host.Sessions.Create("custom-cli", linkedDirty, workingFolder: linkedDirty).SessionId;
        using var socket = await Open(host.Address);

        // Primary checkout is still refused even when invoked from inside a linked worktree session.
        var refuseMainArchive = await Call(socket, "archive", JsonSerializer.Serialize(new { session = sessionDirty, path = repo }, Camel));
        Assert.Equal("failed", refuseMainArchive.GetProperty("code").GetString());
        Assert.Contains("primary checkout", refuseMainArchive.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        var refuseMainRemove = await Call(socket, "remove", JsonSerializer.Serialize(new { session = sessionDirty, path = repo, force = true }, Camel));
        Assert.Equal("failed", refuseMainRemove.GetProperty("code").GetString());
        Assert.Contains("primary checkout", refuseMainRemove.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        // Archiving the linked worktree from the session whose checkout IS that linked worktree succeeds and names archive after primary repo.
        var archived = Result(await Call(socket, "archive", JsonSerializer.Serialize(new { session = sessionDirty, path = linkedDirty }, Camel)));
        var archiveDir = archived.GetProperty("archivePath").GetString()!;
        Assert.True(Directory.Exists(archiveDir));
        Assert.Contains($"{Path.DirectorySeparatorChar}harbor-api{Path.DirectorySeparatorChar}", archiveDir);

        // Careful remove of clean linked worktree from its own session succeeds.
        Result(await Call(socket, "remove", JsonSerializer.Serialize(new { session = sessionClean, path = linkedClean, force = false }, Camel)));
        Assert.False(Directory.Exists(linkedClean));

        // Force remove of dirty linked worktree from its own session succeeds and counts the rename once (2 files total, not 3).
        var forced = Result(await Call(socket, "remove", JsonSerializer.Serialize(new { session = sessionDirty, path = linkedDirty, force = true }, Camel)));
        Assert.False(Directory.Exists(linkedDirty));
        Assert.Contains("Deleted 2 files with changes that were never committed.", forced.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Remote_startAgentSession_preserves_project_id_selects_configured_agent_and_routes_mirrored_sessions()
    {
        var remoteRepo = Path.Combine(_temp, "remote-harbor");
        await InitRepoAsync(remoteRepo);
        var remoteWt = Path.Combine(_temp, "remote-harbor-wt");
        await GitAsync(remoteRepo, "worktree", "add", "-b", "feature/remote-agent", remoteWt);

        var checkouts = Directory.CreateDirectory(Path.Combine(_temp, "remote-agent-checkouts")).FullName;
        var remoteLauncher = new MultiAgentLauncher([
            new("provider-first", "First", "/usr/bin/first", [], null),
            new("provider-second", "Second", "/usr/bin/second", [], null)
        ]);
        var desktopDefault = "provider-second";

        await using var hosts = new TwoHosts(windowCalls: true, forwardCommands: true, machineLauncher: remoteLauncher, checkouts: checkouts);
        var projects = new ProjectStore(hosts.Mac.Fixture.Db, hosts.Mac.Fixture.Time);
        var projectRoots = new ProjectRoots(projects);
        await using var localWork = new BackgroundWork(hosts.Mac.Fixture.Time, TextWriter.Null);
        await using var remoteWork = new BackgroundWork(hosts.Remote.Fixture.Time, TextWriter.Null);
        var localOps = new GitOperations(localWork, hosts.Mac.Topics, hosts.Mac.Fixture.Time, hosts.Mac.Fixture.Machine);
        var remoteOps = new GitOperations(remoteWork, hosts.Remote.Topics, hosts.Remote.Fixture.Time, hosts.Remote.Fixture.Machine);

        ICallRegistry? macCalls = null;
        hosts.Mac.SessionFeature = _ => new EmptyFeature();
        hosts.Mac.AdditionalFeatures = calls => macCalls = calls;
        hosts.Remote.SessionFeature = h =>
        {
            var local = new FakeMachine(null, h.Sessions)
            {
                Agents =
                [
                    new("provider-first", "First", new string('a', 64), "", "first/"),
                    new("provider-second", "Second", new string('b', 64), "", "second/")
                ]
            };
            var machines = new MachineSet(local);
            return new SessionsFeature(h.Sessions, machines,
                new SessionRowSources(h.Fixture.Db, h.Sessions, machines),
                owningMachine: h.Runtime.Machine, owningHome: checkouts,
                remoteFolders: new LocalProjectFolders(_git));
        };
        hosts.Remote.AdditionalFeatures = calls =>
        {
            var remoteRoutes = new SourceControlFeature(hosts.Remote.Sessions, hosts.Remote.Fixture.Db, remoteOps, null, null, _git);
            var remoteStarter = new WorktreeAgentStarter(hosts.Remote.Runtime, remoteLauncher, projects: null, hosts.Remote.Fixture.Time,
                readDefaultAgent: () => "provider-second",
                projectOfSession: id => hosts.Remote.Sessions.Get(id)?.ProjectId,
                agentOfSession: id => hosts.Remote.Sessions.Get(id)?.Agent,
                cutover: hosts.Remote.Cutover);
            new WorktreesFeature(hosts.Remote.Sessions, _git, new CheckoutWrites(), remoteRoutes, agentStarter: remoteStarter,
                time: hosts.Remote.Fixture.Time, readDefaultAgent: () => "provider-second").Register(calls);
        };
        await hosts.Start();
        await hosts.StartMirror();

        var localRoutes = new SourceControlFeature(hosts.Mac.Sessions, hosts.Mac.Fixture.Db, localOps, hosts.Mac.Forwarder, hosts.Connections, _git, projectRoots);
        new WorktreesFeature(hosts.Mac.Sessions, _git, new CheckoutWrites(), localRoutes, time: hosts.Mac.Fixture.Time,
            readDefaultAgent: () => desktopDefault).Register(macCalls!);
        var macMachines = new MachineSet(new FakeMachine(null, hosts.Mac.Sessions));
        new SessionsFeature(hosts.Mac.Sessions, macMachines,
            new SessionRowSources(hosts.Mac.Fixture.Db, hosts.Mac.Sessions, macMachines, hosts.Connections),
            projects: projectRoots, owningMachine: hosts.Mac.Runtime.Machine, owningHome: checkouts,
            remoteCreate: (args, call) => hosts.Connections.CreateSessionAsync(hosts.Mac.Fixture.Db, projects, hosts.Mac.Runtime.Machine, args, call))
            .Register(macCalls!);

        var project = hosts.Mac.Fixture.Db.Writer.Write("test.remote-proj", s => projects.AddOrRestore(s, "workbox-test", remoteRepo, "Remote Harbor", null).Project);
        var origin = hosts.Mac.Fixture.Db.QueryFirst(
            "SELECT machine,generation,name FROM engine_mirror WHERE state='live' AND name='workbox-test'",
            row => new ExpectedSource(row.Text(0), row.Long(1), row.Text(2)), default)!;

        using var client = await Open(hosts.Mac.Address);

        // Create a real remote session linked to project using provider-second.
        await Send(client, $$"""{"t":"call","id":1,"feature":"sessions","method":"create","args":{{JsonSerializer.Serialize(
            new SessionsFeature.CreateArgs("provider-second", "wt-parent-1", project.Id, "workbox-test", ExpectedSource: origin),
            SessionsJson.Default.CreateArgs)}}}""");
        var parentSession = Result(await Read(client)).GetProperty("sessionId").GetString()!;
        await hosts.Reached(hosts.Remote.Through);

        // 1. Start worktree agent session on remote host without passing agent or projectId explicitly:
        //    Desktop resolves projectId + active session's agent and Remote persists project_id in engine_session, session_info, and mirror.
        var started = Result(await Call(client, "startAgentSession", JsonSerializer.Serialize(new
        {
            session = parentSession,
            cwd = remoteWt,
            title = "Remote worktree review",
            prompt = "Inspect the remote linked worktree.",
            expectedSource = origin
        }, Camel)));
        var startedId = started.GetProperty("sessionId").GetString()!;
        Assert.Equal("provider-second", started.GetProperty("agent").GetString());
        Assert.Equal(project.Id, hosts.Remote.Fixture.Text("SELECT project_id FROM engine_session WHERE id=$id", new SqlArg("$id", startedId)));
        Assert.Equal(remoteWt, hosts.Remote.Fixture.Text("SELECT folder FROM engine_session WHERE id=$id", new SqlArg("$id", startedId)));
        Assert.Equal(project.Id, hosts.Remote.Sessions.Get(startedId)!.ProjectId);
        await hosts.Reached(hosts.Remote.Through);
        Assert.Equal(project.Id, hosts.Mac.Fixture.Text("""
            SELECT json_extract(r.row_json,'$.projectId') FROM engine_mirror_row r
            JOIN engine_mirror m ON m.machine=r.machine AND m.generation=r.generation AND m.state='live'
            WHERE r.entity_kind='session' AND r.entity_id=$id
            """, new SqlArg("$id", startedId)));

        // 2. Mirrored-only remote session (startedId is in engine_mirror_row, NOT yet in Mac's session_info!) routes cleanly to Remote
        //    for worktrees/list and worktrees/archive + worktrees/remove from inside remoteWt!
        Assert.Null(hosts.Mac.Sessions.Get(startedId));
        var listed = Result(await Call(client, "list", JsonSerializer.Serialize(new { session = startedId, expectedSource = origin }, Camel)));
        Assert.Contains(listed.GetProperty("worktrees").EnumerateArray(), w => w.GetProperty("path").GetString() == remoteWt);

        // 3. If Desktop prefers an agent not configured on Remote, Remote falls back cleanly to its configured defaultAgent.
        desktopDefault = "desktop-only-agent";
        var fallback = Result(await Call(client, "startAgentSession", JsonSerializer.Serialize(new
        {
            projectId = project.Id,
            cwd = remoteWt,
            title = "Fallback remote review",
            prompt = "Verify fallback provider selection.",
            expectedSource = origin
        }, Camel)));
        Assert.Equal("provider-second", fallback.GetProperty("agent").GetString());
        Assert.Equal(project.Id, hosts.Remote.Fixture.Text("SELECT project_id FROM engine_session WHERE id=$id",
            new SqlArg("$id", fallback.GetProperty("sessionId").GetString()!)));

        // 4. Archive & remove remoteWt from startedId (whose checkout IS remoteWt on Remote!) succeeds cleanly.
        var archived = Result(await Call(client, "archive", JsonSerializer.Serialize(new { session = startedId, path = remoteWt, expectedSource = origin }, Camel)));
        Assert.True(Directory.Exists(archived.GetProperty("archivePath").GetString()!));
        Result(await Call(client, "remove", JsonSerializer.Serialize(new { session = startedId, path = remoteWt, force = false, expectedSource = origin }, Camel)));
        Assert.False(Directory.Exists(remoteWt));
    }

    [Fact]
    public async Task Remote_startAgentSession_publishes_sessionRail_change_and_prefers_signed_in_provider()
    {
        var remoteRepo = Path.Combine(_temp, "rail-live-repo");
        await InitRepoAsync(remoteRepo);
        var remoteWt = Path.Combine(_temp, "rail-live-wt");
        await GitAsync(remoteRepo, "worktree", "add", "-b", "feature/live-rail", remoteWt);

        var checkouts = Directory.CreateDirectory(Path.Combine(_temp, "rail-live-checkouts")).FullName;
        var remoteLauncher = new MultiAgentLauncher([
            new("provider-first", "First", "/usr/bin/first", [], null),
            new("provider-second", "Second", "/usr/bin/second", [], null)
        ]);

        await using var hosts = new TwoHosts(windowCalls: true, forwardCommands: true, machineLauncher: remoteLauncher, checkouts: checkouts);
        hosts.Mirrored = (scope, machine) =>
            scope.Publish(SessionsFeature.RailTopic, $"machine:{machine}",
                new SessionsFeature.RailChange($"machine:{machine}"), SessionsJson.Default.RailChange);
        var projects = new ProjectStore(hosts.Mac.Fixture.Db, hosts.Mac.Fixture.Time);
        var projectRoots = new ProjectRoots(projects);
        await using var localWork = new BackgroundWork(hosts.Mac.Fixture.Time, TextWriter.Null);
        await using var remoteWork = new BackgroundWork(hosts.Remote.Fixture.Time, TextWriter.Null);
        var localOps = new GitOperations(localWork, hosts.Mac.Topics, hosts.Mac.Fixture.Time, hosts.Mac.Fixture.Machine);
        var remoteOps = new GitOperations(remoteWork, hosts.Remote.Topics, hosts.Remote.Fixture.Time, hosts.Remote.Fixture.Machine);

        ICallRegistry? macCalls = null;
        hosts.Mac.SessionFeature = _ => new EmptyFeature();
        hosts.Mac.AdditionalFeatures = calls => macCalls = calls;
        hosts.Remote.AdditionalFeatures = calls =>
        {
            var remoteRoutes = new SourceControlFeature(hosts.Remote.Sessions, hosts.Remote.Fixture.Db, remoteOps, null, null, _git);
            var remoteStarter = new WorktreeAgentStarter(hosts.Remote.Runtime, remoteLauncher, projects: null, hosts.Remote.Fixture.Time,
                readDefaultAgent: null,
                projectOfSession: id => hosts.Remote.Sessions.Get(id)?.ProjectId,
                agentOfSession: id => hosts.Remote.Sessions.Get(id)?.Agent,
                cutover: hosts.Remote.Cutover,
                db: hosts.Remote.Fixture.Db);
            new WorktreesFeature(hosts.Remote.Sessions, _git, new CheckoutWrites(), remoteRoutes, agentStarter: remoteStarter,
                time: hosts.Remote.Fixture.Time).Register(calls);
        };
        await hosts.Start();
        await hosts.StartMirror();

        // Seed engine_provider on Remote: provider-first needs sign-in, provider-second is signed_in.
        hosts.Remote.Fixture.Db.Writer.Write("test.seed-providers", scope =>
        {
            var now = hosts.Remote.Fixture.Time.GetUtcNow().ToUnixTimeMilliseconds();
            scope.Execute("""
                INSERT INTO engine_provider(id,version,machine,created_ms,updated_ms,provider,account_context,installation,auth_state)
                VALUES('p1',1,$m,$now,$now,'provider-first','','installed','needs_sign_in'),
                      ('p2',1,$m,$now,$now,'provider-second','','installed','signed_in');
                """, new SqlArg("$m", hosts.Remote.Runtime.Machine), new("$now", now));
            return 0;
        });

        var localRoutes = new SourceControlFeature(hosts.Mac.Sessions, hosts.Mac.Fixture.Db, localOps, hosts.Mac.Forwarder, hosts.Connections, _git, projectRoots);
        new WorktreesFeature(hosts.Mac.Sessions, _git, new CheckoutWrites(), localRoutes, time: hosts.Mac.Fixture.Time).Register(macCalls!);
        var macMachines = new MachineSet(new FakeMachine(null, hosts.Mac.Sessions));
        new SessionsFeature(hosts.Mac.Sessions, macMachines,
            new SessionRowSources(hosts.Mac.Fixture.Db, hosts.Mac.Sessions, macMachines, hosts.Connections),
            projects: projectRoots, owningMachine: hosts.Mac.Runtime.Machine, owningHome: checkouts)
            .Register(macCalls!);

        var project = hosts.Mac.Fixture.Db.Writer.Write("test.live-proj", s => projects.AddOrRestore(s, "workbox-test", remoteRepo, "Live Rail Harbor", null).Project);
        var origin = hosts.Mac.Fixture.Db.QueryFirst(
            "SELECT machine,generation,name FROM engine_mirror WHERE state='live' AND name='workbox-test'",
            row => new ExpectedSource(row.Text(0), row.Long(1), row.Text(2)), default)!;

        // Subscribe a second socket on Host A to the live `sessionRail` topic (exact flow SessionRailStore uses).
        using var railSocket = await Open(hosts.Mac.Address);
        await Send(railSocket, """{"t":"sub","id":77,"topic":"sessionRail"}""");
        var initialState = await Read(railSocket);
        Assert.Equal("state", initialState.GetProperty("t").GetString());

        using var client = await Open(hosts.Mac.Address);
        var started = Result(await Call(client, "startAgentSession", JsonSerializer.Serialize(new
        {
            projectId = project.Id,
            cwd = remoteWt,
            title = "Live rail remote worktree",
            prompt = "Check this worktree live.",
            expectedSource = origin
        }, Camel)));
        var startedId = started.GetProperty("sessionId").GetString()!;
        Assert.Equal("provider-second", started.GetProperty("agent").GetString());

        // Expect live `change` frames on `sessionRail` — both immediate and mirror-driven — without manual refresh.
        var sawMirrorChange = false;
        var sawSessionChange = false;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((!sawMirrorChange || !sawSessionChange) && DateTime.UtcNow < deadline)
        {
            var frame = await Read(railSocket);
            if (frame.GetProperty("t").GetString() != "change") continue;
            var key = frame.GetProperty("key").GetString();
            if (key == startedId) sawSessionChange = true;
            if (key == $"machine:{origin.Machine}") sawMirrorChange = true;
        }
        Assert.True(sawSessionChange, "Expected immediate sessionRail change for started remote session.");
        Assert.True(sawMirrorChange, "Expected mirror-driven sessionRail change when EngineMirror committed remote session.");

        // After the mirror-driven change arrives, sessions/rail immediately includes the new remote session under the remote project.
        await Send(client, $$"""{"t":"call","id":2,"feature":"sessions","method":"rail","args":{{JsonSerializer.Serialize(
            new SessionsFeature.RailArgs(Locations: ["remote"], GroupBy: new(false, true)),
            SessionsJson.Default.RailArgs)}}}""");
        var rail = Result(await Read(client));
        var row = Assert.Single(rail.GetProperty("sessions").EnumerateArray(),
            entry => entry.GetProperty("kind").GetString() == "session" && entry.GetProperty("sessionId").GetString() == startedId);
        Assert.Equal(remoteRepo, row.GetProperty("repoUrl").GetString());
        Assert.Equal("Live rail remote worktree", row.GetProperty("title").GetString());
    }

    private async Task InitRepoAsync(string root)
    {
        Directory.CreateDirectory(root);
        var origin = root + "-origin.git";
        await GitAsync(_temp, "init", "--bare", origin);
        await GitAsync(root, "init", "-b", "main");
        await GitAsync(root, "config", "user.name", "Worktree Test");
        await GitAsync(root, "config", "user.email", "worktree@example.invalid");
        await GitAsync(root, "-c", "commit.gpgsign=false", "commit", "--allow-empty", "-m", "Initial commit");
        await GitAsync(root, "remote", "add", "origin", origin);
        await GitAsync(root, "push", "-u", "origin", "main");
    }

    private async Task GitAsync(string folder, params string[] args)
    {
        var run = await _git.RunAsync(folder, args, null, null, CancellationToken.None);
        Assert.True(run.ExitCode == 0, $"git {string.Join(' ', args)} failed: {run.Error}");
    }

    [Fact]
    public async Task Archive_preserves_untracked_symlinks_without_dereferencing_targets()
    {
        var repo = Path.Combine(_temp, "symlink-repo");
        await InitRepoAsync(repo);
        var linked = Path.Combine(_temp, "symlink-repo-wt");
        await GitAsync(repo, "worktree", "add", "-b", "feature/symlinks", linked);

        var externalFile = Path.Combine(_temp, "external-secret.txt");
        await File.WriteAllTextAsync(externalFile, "outside-repo-content\n");
        var externalDir = Directory.CreateDirectory(Path.Combine(_temp, "external-dir")).FullName;
        await File.WriteAllTextAsync(Path.Combine(externalDir, "nested.txt"), "outside-dir\n");

        await File.WriteAllTextAsync(Path.Combine(linked, "plain.txt"), "regular-untracked\n");
        File.CreateSymbolicLink(Path.Combine(linked, "ext-link"), externalFile);
        Directory.CreateDirectory(Path.Combine(linked, "nested"));
        File.CreateSymbolicLink(Path.Combine(linked, "nested", "broken-link"), "../does-not-exist.txt");
        Directory.CreateSymbolicLink(Path.Combine(linked, "dir-link"), externalDir);

        await using var host = new TwoHosts.Host(windowCalls: true);
        await using var work = new BackgroundWork(host.Fixture.Time, TextWriter.Null);
        var ops = new GitOperations(work, host.Topics, host.Fixture.Time, host.Fixture.Machine);
        var routes = new SourceControlFeature(host.Sessions, host.Fixture.Db, ops, null, null, _git);
        host.AdditionalFeatures = calls =>
            new WorktreesFeature(host.Sessions, _git, new CheckoutWrites(), routes, time: host.Fixture.Time).Register(calls);
        await host.Start();

        var sessionId = host.Sessions.Create("custom-cli", linked, workingFolder: linked).SessionId;
        using var socket = await Open(host.Address);
        var archived = Result(await Call(socket, "archive", JsonSerializer.Serialize(new { session = sessionId, path = linked }, Camel)));
        var archiveDir = archived.GetProperty("archivePath").GetString()!;

        var manifest = await File.ReadAllTextAsync(Path.Combine(archiveDir, "untracked.txt"));
        Assert.Contains("plain.txt", manifest);
        Assert.Contains("ext-link", manifest);
        Assert.Contains("nested/broken-link", manifest);
        Assert.Contains("dir-link", manifest);

        var plainArchive = new FileInfo(Path.Combine(archiveDir, "untracked", "plain.txt"));
        Assert.True(plainArchive.Exists);
        Assert.Null(plainArchive.LinkTarget);
        Assert.Equal("regular-untracked\n", await File.ReadAllTextAsync(plainArchive.FullName));

        var fileLinkArchive = new FileInfo(Path.Combine(archiveDir, "untracked", "ext-link"));
        Assert.Equal(externalFile, fileLinkArchive.LinkTarget);
        File.Delete(externalFile);
        await Assert.ThrowsAsync<FileNotFoundException>(() => File.ReadAllTextAsync(fileLinkArchive.FullName));
        Assert.Equal(externalFile, new FileInfo(fileLinkArchive.FullName).LinkTarget);

        var brokenLinkArchive = new FileInfo(Path.Combine(archiveDir, "untracked", "nested", "broken-link"));
        Assert.Equal("../does-not-exist.txt", brokenLinkArchive.LinkTarget);

        var dirLinkArchive = new FileInfo(Path.Combine(archiveDir, "untracked", "dir-link"));
        Assert.Equal(externalDir, dirLinkArchive.LinkTarget);
    }

    private sealed class EmptyFeature : IFeature
    {
        public void Register(ICallRegistry calls) { }
    }

    private sealed class MultiAgentLauncher(IReadOnlyList<AgentDescriptor> agents) : IAgentLauncher
    {
        public IReadOnlyList<AgentDescriptor> Agents => agents;
        public bool CanRunTerminalAuthentication => false;
        public void ValidateFolder(string folder)
        {
            if (!Directory.Exists(folder)) throw new CallFailed("Folder does not exist.");
        }
        public Task<IAgentLink> LaunchAsync(string agentId, StageTimes stages, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<IAgentLink> LaunchConfiguredAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment,
            StageTimes stages, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IAgentLink> LaunchSignInAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> effectiveEnvironment,
            IPermissionPolicy policy, StageTimes stages, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static async Task<ClientWebSocket> Open(Uri httpAddress)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://{httpAddress.Authority}/socket"), default);
        await Send(socket, """{"t":"hello","protocol":1,"token":"isolated-token"}""");
        Assert.Equal("welcome", (await Read(socket)).GetProperty("t").GetString());
        return socket;
    }

    private static async Task<JsonElement> Call(WebSocket socket, string method, string argsJson)
    {
        await Send(socket, $$"""{"t":"call","id":1,"feature":"worktrees","method":"{{method}}","args":{{argsJson}}}""");
        return await Read(socket);
    }

    private static JsonElement Result(JsonElement frame)
    {
        Assert.True(frame.GetProperty("t").GetString() == "result", $"Expected result frame, got: {frame}");
        return frame.GetProperty("result");
    }

    private static Task Send(WebSocket socket, string frame) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, default);

    private static async Task<JsonElement> Read(WebSocket socket)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), deadline.Token);
            bytes.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(bytes.ToArray());
        return json.RootElement.Clone();
    }
}
