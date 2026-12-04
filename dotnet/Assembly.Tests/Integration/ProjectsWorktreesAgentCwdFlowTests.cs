using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Common.Projects;
using Assembly.Application.Features.Chat.AgentCwd;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Application.Features.Terminal;
using Assembly.Domain.Events;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.AgentCwd;
using Assembly.Infrastructure.Chat.Files;
using Assembly.Infrastructure.Chat.SourceControl;
using Assembly.Infrastructure.Chat.Worktrees;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Projects;
using Assembly.Infrastructure.Remote;
using Assembly.Tests.Infrastructure.Remote;
using Assembly.Tests.Support;

namespace Assembly.Tests.Integration;

/// <summary>
/// Highest-level end-to-end socket verification across Desktop + Remote (<c>workbox-test</c>) covering:
/// custom project title -> remote session hydration & rail grouping -> remote worktree create ->
/// remote AgentCwdTracker bridged live to Desktop -> FolderView follow across Files, Git, and remote Terminal ->
/// worktree remove closing FolderView terminal, clearing agentCwd, and preserving project & title.
/// </summary>
public sealed class ProjectsWorktreesAgentCwdFlowTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // Must live outside /tmp and /var so DiskAgentCwdProbe inspects real git worktrees instead of temp-dir fast-reject.
    private readonly string _sandbox = Path.Combine(AppContext.BaseDirectory, "tsk1764-e2e-" + Guid.NewGuid().ToString("N"));
    private string MainRepo => Path.Combine(_sandbox, "main-repo");
    private string WorktreeBase => Path.Combine(_sandbox, "worktrees");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(MainRepo);
        Directory.CreateDirectory(WorktreeBase);
        var git = new GitCli();
        await new GitWriter(git).InitAsync(MainRepo, default);
        await File.WriteAllTextAsync(Path.Combine(MainRepo, "README.md"), "# Harbor Core\n");
        Assert.Equal(0, (await git.RunAsync(MainRepo, ["add", "README.md"], null, null, default)).ExitCode);
        Assert.Equal(0, (await git.RunAsync(MainRepo, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-m", "initial"], null, null, default)).ExitCode);
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_sandbox)) Directory.Delete(_sandbox, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Remote_project_worktree_agentCwd_bridge_and_FolderView_follow_work_end_to_end_across_TwoHosts()
    {
        var git = new GitCli();
        var remotePty = new FakePtyStarter();
        var localPty = new FakePtyStarter();
        await using var hosts = new TwoHosts(windowCalls: true, forwardCommands: true);
        await using var localWork = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        await using var remoteWork = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        var localWrites = new CheckoutWrites();
        var remoteWrites = new CheckoutWrites();
        var localOps = new GitOperations(localWork, hosts.Mac.Topics, TimeProvider.System, hosts.Mac.Fixture.Machine);
        var remoteOps = new GitOperations(remoteWork, hosts.Remote.Topics, TimeProvider.System, hosts.Remote.Fixture.Machine);

        TerminalHost? remoteTerminals = null;
        TerminalHost? localTerminals = null;
        RoutedTerminals? routedTerminals = null;
        AgentCwdTracker? remoteAgentCwd = null;
        AgentCwdTracker? localAgentCwd = null;
        AgentCwdRemoteBridge? agentCwdBridge = null;
        ICallRegistry? desktopCalls = null;

        hosts.Remote.AdditionalFeatures = calls =>
        {
            var remoteFolders = new LocalProjectFolders(git);
            new FoldersFeature(remoteFolders).Register(calls);
            remoteTerminals = new TerminalHost(remotePty, hosts.Remote.Topics, TimeProvider.System, ("/bin/sh", null),
                SessionTerminalFolders.ExistingFolder(Path.Combine(_sandbox, "remote-checkouts"), hosts.Remote.Sessions, projects: null));
            new TerminalFeature(remoteTerminals).Register(calls);
            remoteAgentCwd = new AgentCwdTracker(hosts.Remote.Topics, new DiskAgentCwdProbe(git), TimeProvider.System, "remote");
            new AgentCwdFeature(remoteAgentCwd).Register(calls);
            var remoteGit = new SourceControlFeature(hosts.Remote.Sessions, hosts.Remote.Fixture.Db, remoteOps, null, null, git);
            remoteGit.Register(calls);
            new WorktreesFeature(hosts.Remote.Sessions, git, remoteWrites, remoteGit, db: hosts.Remote.Fixture.Db,
                closeViewTerminals: (folder, ct) => CloseViewTerminalsAsync(remoteTerminals, folder, ct),
                onWorktreeRemoved: remoteAgentCwd.OnFolderDeleted,
                defaultWorktreeRoot: WorktreeBase).Register(calls);
            var remoteFileOwners = new FileOwner(hosts.Remote.Sessions, hosts.Remote.Fixture.Db);
            new FilesFeature(hosts.Remote.Sessions, remoteFileOwners, remoteWork).Register(calls);
        };
        hosts.Mac.AdditionalFeatures = calls => desktopCalls = calls;

        try
        {
            await hosts.Start();
            await hosts.StartMirror();

            var projects = new ProjectStore(hosts.Mac.Fixture.Db, TimeProvider.System);
            var roots = new ProjectRoots(projects);
            hosts.Mac.Sessions.BindProjects(roots);
            projects.BindChanged(hosts.Mac.Sessions.ProjectChanged);

            var localFolders = new LocalProjectFolders(git);
            new ProjectsFeature(projects,
                name => name == "local" ? localFolders : name == "workbox-test" ? new RemoteProjectFolders(hosts.Connections, name) : null,
                hosts.Mac.Fixture.Db).Register(desktopCalls!);

            localTerminals = new TerminalHost(localPty, hosts.Mac.Topics, TimeProvider.System, ("/bin/sh", null),
                SessionTerminalFolders.ExistingFolder(Path.Combine(_sandbox, "local-checkouts"), hosts.Mac.Sessions, roots));
            routedTerminals = new RoutedTerminals(localTerminals, hosts.Mac.Sessions,
                new MachineSet(hosts.ConnectedMachine, hosts.ConnectedMachine), hosts.Mac.Topics, localWork, projects: roots);
            new TerminalFeature(routedTerminals).Register(desktopCalls!);

            localAgentCwd = new AgentCwdTracker(hosts.Mac.Topics, new DiskAgentCwdProbe(git), TimeProvider.System, "local");
            agentCwdBridge = new AgentCwdRemoteBridge(hosts.Mac.Topics,
                ct => hosts.Mac.Fixture.Db.Query("SELECT name FROM engine_mirror WHERE state='live'", r => r.Text(0), ct),
                (machine, ct) => OpenRemoteAgentCwdAsync(hosts.Connections, machine, ct),
                TimeProvider.System);
            new AgentCwdFeature(localAgentCwd, agentCwdBridge).Register(desktopCalls!);

            var desktopGit = new SourceControlFeature(hosts.Mac.Sessions, hosts.Mac.Fixture.Db, localOps,
                hosts.Mac.Forwarder, hosts.Connections, git, roots);
            desktopGit.Register(desktopCalls!);
            new WorktreesFeature(hosts.Mac.Sessions, git, localWrites, desktopGit, db: hosts.Mac.Fixture.Db,
                closeViewTerminals: (folder, ct) => CloseViewTerminalsAsync(localTerminals, folder, ct),
                onWorktreeRemoved: localAgentCwd.OnFolderDeleted,
                defaultWorktreeRoot: WorktreeBase).Register(desktopCalls!);

            var desktopFileOwners = new FileOwner(hosts.Mac.Sessions, hosts.Mac.Fixture.Db, roots);
            new FilesFeature(hosts.Mac.Sessions, desktopFileOwners, localWork,
                new FileRemoteRoutes(hosts.Mac.Fixture.Db, desktopFileOwners, hosts.Connections, localWork)).Register(desktopCalls!);

            using var client = await OpenSocketAsync(hosts.Mac.Address, "/socket");
            using var terminalClient = await OpenSocketAsync(hosts.Mac.Address, "/socket/terminal");
            var reqId = 0;

            // 1. Add remote repo with explicit custom title.
            var added = (await CallAsync(client, ++reqId, "projects", "add",
                new { machine = "workbox-test", path = MainRepo, title = "Harbor Core" })).GetProperty("result");
            var projectId = added.GetProperty("project").GetProperty("id").GetString()!;
            Assert.Equal("Harbor Core", added.GetProperty("project").GetProperty("title").GetString());

            // 2. Create remote session linked to project; Desktop hydrates ProjectTitle & groups rail under "Harbor Core".
            var remoteSessionId = hosts.Remote.Sessions.Create("codex", MainRepo, workingFolder: MainRepo).SessionId;
            hosts.Remote.Sessions.SetTitle(remoteSessionId, "Fix issue", "user");
            hosts.Mac.Sessions.Add(remoteSessionId, "codex", MainRepo, "workbox-test", workingFolder: MainRepo);
            hosts.Mac.Sessions.SetTitle(remoteSessionId, "Fix issue", "user");
            hosts.Mac.Fixture.Db.Writer.Write("test.link", s => s.Execute(
                "UPDATE session_info SET project_id=$pid, is_bare=0 WHERE session_id=$sid",
                new SqlArg("$pid", projectId), new SqlArg("$sid", remoteSessionId)));
            hosts.Mac.Sessions.ApplyRemote(new SessionItem(remoteSessionId, "codex", MainRepo, "Fix issue", "workbox-test", null, null,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "idle", null, false, 0, false, false, null, null, null,
                ProjectId: projectId, CheckoutRoot: MainRepo)
            { ProjectTitle = null });

            Assert.Equal("Harbor Core", hosts.Mac.Sessions.Item(hosts.Mac.Sessions.Get(remoteSessionId)!).ProjectTitle);
            var rail = hosts.Mac.Sessions.Rail(new SessionsFeature.RailArgs(GroupBy: new(false, true), Limit: 50));
            Assert.Contains(rail.Sessions, row => row.Kind == "project" && row.Group == "Harbor Core" && row.RepoUrl == MainRepo);
            Assert.Contains(rail.Sessions, row => row.Kind == "session" && row.SessionId == remoteSessionId && row.Group == "Harbor Core" && row.Machine == "workbox-test");

            // 3. Create sibling linked worktree on remote via worktrees/create.
            var created = (await CallAsync(client, ++reqId, "worktrees", "create",
                new { projectId, branch = "feat/agent-cwd", createBranch = true })).GetProperty("result");
            var wtPath = created.GetProperty("worktree").GetProperty("path").GetString()!;
            Assert.True(Directory.Exists(wtPath));
            Assert.Equal("feat/agent-cwd", created.GetProperty("worktree").GetProperty("branch").GetString());
            await File.WriteAllTextAsync(Path.Combine(wtPath, "wt-only.txt"), "sibling worktree file");

            // 4. Subscribe to Desktop agentCwd topic & simulate remote agent executing in sibling worktree.
            await SendAsync(client, """{"t":"sub","id":77,"topic":"agentCwd"}""");
            var subState = await ReadFrameAsync(client);
            Assert.Equal("state", subState.GetProperty("t").GetString());

            var rawInput = JsonSerializer.SerializeToElement(new { cmd = "ls", workdir = wtPath }, Wire);
            remoteAgentCwd!.ObserveBatch(remoteSessionId, MainRepo, "acp-1",
                [new ToolCallChanged(10, "tc-1", Started: true, new ToolCallFields(Name: "exec_command", Kind: "execute", Status: "in_progress", Input: rawInput, AcpSessionId: "acp-1"))]);

            var drifted = await WaitForAgentCwdChangeAsync(client, item =>
                item.GetProperty("sessionId").GetString() == remoteSessionId
                && item.TryGetProperty("observedFolder", out var f) && f.ValueKind == JsonValueKind.String);
            Assert.Equal("workbox-test", drifted.GetProperty("machine").GetString());
            Assert.Equal(wtPath, drifted.GetProperty("observedFolder").GetString());
            Assert.Equal("feat/agent-cwd", drifted.GetProperty("observedBranch").GetString());
            Assert.True(drifted.GetProperty("sameRepo").GetBoolean());
            Assert.True(drifted.GetProperty("isWorktree").GetBoolean());

            // 5. Follow via FolderView across Files, Git (no expectedSource!), and remote Terminal without restarting session.
            var view = FolderView.Id(projectId, wtPath);

            var files = (await CallAsync(client, ++reqId, "files", "list", new { session = view })).GetProperty("result");
            Assert.Contains(files.GetProperty("entries").EnumerateArray(), e => e.GetProperty("name").GetString() == "wt-only.txt");

            var checkouts = (await CallAsync(client, ++reqId, "git", "checkouts", new { session = view })).GetProperty("result");
            Assert.Equal(wtPath, checkouts.GetProperty("sessionRoot").GetString());
            Assert.Contains(checkouts.GetProperty("worktrees").EnumerateArray(), w => w.GetProperty("path").GetString() == MainRepo);

            var gitStatus = (await CallAsync(client, ++reqId, "git", "status", new { session = view })).GetProperty("result");
            Assert.Equal("feat/agent-cwd", gitStatus.GetProperty("branch").GetString());
            Assert.Equal(wtPath, gitStatus.GetProperty("checkoutRoot").GetString());

            var gitBranches = (await CallAsync(client, ++reqId, "git", "branches", new { session = view })).GetProperty("result");
            Assert.Contains(gitBranches.GetProperty("branches").EnumerateArray(),
                b => b.GetProperty("name").GetString() == "feat/agent-cwd" && b.GetProperty("current").GetBoolean());

            var termStartFrame = await CallAsync(terminalClient, ++reqId, "terminal", "start", new { owner = view });
            Assert.True(termStartFrame.GetProperty("t").GetString() == "result", $"terminal/start failed: {termStartFrame}");
            var termStart = termStartFrame.GetProperty("result");
            Assert.Empty(localPty.Started);
            var remoteTermPty = Assert.Single(remotePty.Started);
            Assert.Equal(wtPath, remoteTermPty.Request.Cwd);
            Assert.False(remoteTermPty.Request.Environment.ContainsKey("ASSEMBLY_SESSION_ID"));
            var termList = (await CallAsync(terminalClient, ++reqId, "terminal", "list", new { owner = view })).GetProperty("result");
            Assert.Equal(termStart.GetProperty("id").GetString(), Assert.Single(termList.EnumerateArray()).GetProperty("id").GetString());

            // Session's own recorded working folder on Remote never changed or restarted.
            Assert.Equal(MainRepo, hosts.Remote.Sessions.Get(remoteSessionId)!.WorkingFolder);

            // 6. Remove sibling worktree: closes remote view terminal, clears agentCwd, preserves project & title.
            var removed = await CallAsync(client, ++reqId, "worktrees", "remove", new { projectId, path = wtPath, force = true });
            Assert.Equal("result", removed.GetProperty("t").GetString());
            Assert.False(Directory.Exists(wtPath));
            Assert.True(remoteTermPty.Disposed);
            Assert.Empty((await CallAsync(terminalClient, ++reqId, "terminal", "list", new { owner = view })).GetProperty("result").EnumerateArray());

            var cleared = await WaitForAgentCwdChangeAsync(client, item =>
                item.GetProperty("sessionId").GetString() == remoteSessionId
                && (!item.TryGetProperty("observedFolder", out var f) || f.ValueKind == JsonValueKind.Null));
            Assert.Equal("workbox-test", cleared.GetProperty("machine").GetString());

            var stillProject = projects.Get(projectId);
            Assert.NotNull(stillProject);
            Assert.Null(stillProject!.RemovedAt);
            Assert.Equal("Harbor Core", stillProject.Title);
        }
        finally
        {
            if (agentCwdBridge is not null) await agentCwdBridge.DisposeAsync();
            if (localAgentCwd is not null) await localAgentCwd.DisposeAsync();
            if (remoteAgentCwd is not null) await remoteAgentCwd.DisposeAsync();
            if (routedTerminals is not null) await routedTerminals.DisposeAsync();
            if (localTerminals is not null) await localTerminals.DisposeAsync();
            if (remoteTerminals is not null) await remoteTerminals.DisposeAsync();
            await localOps.DisposeAsync();
            await remoteOps.DisposeAsync();
        }
    }

    private static ValueTask CloseViewTerminalsAsync(TerminalHost terminals, string folder, CancellationToken ct)
    {
        var resolved = FolderViews.Resolved(folder);
        return terminals.CloseMatchingOwnersAsync(info =>
            info.Command is null && FolderView.IsView(info.Owner)
            && (FolderViews.Overlap(FolderViews.Resolved(info.Cwd), resolved, FolderViews.DefaultPathComparison)
                || FolderViews.Overlap(FolderViews.Resolved(FolderView.Parse(info.Owner!).Folder), resolved, FolderViews.DefaultPathComparison)), ct);
    }

    private static async IAsyncEnumerable<JsonElement> OpenRemoteAgentCwdAsync(
        RemoteConnections connections, string machineName, [EnumeratorCancellation] CancellationToken ct)
    {
        var owner = await connections.CaptureProjectOwnerAsync(machineName, ct);
        await foreach (var frame in owner.Machine.TopicFramesAsync(AgentCwdFeature.Topic, owner.Binding, ct))
            yield return frame;
    }

    private static async Task<ClientWebSocket> OpenSocketAsync(Uri address, string path)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://{address.Authority}{path}"), default);
        await SendAsync(socket, """{"t":"hello","protocol":1,"token":"isolated-token"}""");
        Assert.Equal("welcome", (await ReadFrameAsync(socket)).GetProperty("t").GetString());
        return socket;
    }

    private readonly Queue<JsonElement> _bufferedChanges = new();

    private async Task<JsonElement> CallAsync(ClientWebSocket socket, int id, string feature, string method, object args)
    {
        await SendAsync(socket, JsonSerializer.Serialize(new { t = "call", id, feature, method, args }, Wire));
        while (true)
        {
            var frame = await ReadFrameAsync(socket);
            if (frame.TryGetProperty("id", out var reply) && reply.ValueKind == JsonValueKind.Number && reply.GetInt32() == id)
                return frame;
            if (frame.GetProperty("t").GetString() == "change")
                _bufferedChanges.Enqueue(frame.GetProperty("item").Clone());
        }
    }

    private async Task<JsonElement> WaitForAgentCwdChangeAsync(ClientWebSocket socket, Func<JsonElement, bool> match)
    {
        while (_bufferedChanges.Count > 0)
        {
            var buffered = _bufferedChanges.Dequeue();
            if (match(buffered)) return buffered;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var frame = await ReadFrameAsync(socket, limit.Token);
            if (frame.GetProperty("t").GetString() == "change")
            {
                var item = frame.GetProperty("item").Clone();
                if (match(item)) return item;
            }
        }
    }

    private static Task SendAsync(ClientWebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, default);

    private static async Task<JsonElement> ReadFrameAsync(ClientWebSocket socket, CancellationToken ct = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        using var bytes = new MemoryStream();
        var buffer = new byte[16384];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, stop.Token);
            bytes.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        using var doc = JsonDocument.Parse(bytes.ToArray());
        return doc.RootElement.Clone();
    }
}
