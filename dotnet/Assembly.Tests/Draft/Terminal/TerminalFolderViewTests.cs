using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Application.Features.Terminal;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Projects;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Socket;
using Assembly.Tests.Infrastructure.Remote;
using Assembly.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Assembly.Tests.Draft.Terminal;

public sealed class TerminalFolderViewTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("terminal-folder-view-").FullName;
    private string MainRepo => Path.Combine(_root, "main-repo");
    private string LinkedWt => Path.Combine(_root, "linked-wt");
    private string UnrelatedDir => Path.Combine(_root, "unrelated");
    private string SymlinkDir => Path.Combine(_root, "symlink-wt");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(MainRepo);
        var git = new GitCli();
        await new GitWriter(git).InitAsync(MainRepo, default);
        await File.WriteAllTextAsync(Path.Combine(MainRepo, "README.md"), "hello");
        Assert.Equal(0, (await git.RunAsync(MainRepo, ["add", "README.md"], null, null, default)).ExitCode);
        Assert.Equal(0, (await git.RunAsync(MainRepo, ["-c", "user.name=T", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-m", "init"], null, null, default)).ExitCode);
        Assert.Equal(0, (await git.RunAsync(MainRepo, ["worktree", "add", "-b", "wt", LinkedWt], null, null, default)).ExitCode);
        Directory.CreateDirectory(UnrelatedDir);
        Directory.CreateSymbolicLink(SymlinkDir, LinkedWt);
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Local_folder_view_validates_project_containment_omits_session_env_enforces_owner_peer_and_closes_matching_views()
    {
        using var file = new TempDatabase();
        using var db = AppDatabase.Open(file.Path, TimeProvider.System, new RecordingTopics());
        RowStore.Open(db);
        global::Assembly.Engine.Persistence.EngineSchema.Open(db, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var projects = new ProjectStore(db, TimeProvider.System);
        var roots = new ProjectRoots(projects);
        var sessions = SessionStore.Open(db, TimeProvider.System, Path.Combine(_root, "checkouts"));
        var project = db.Writer.Write("test.add", s => projects.AddOrRestore(s, "local", MainRepo, "Main", null, explicitTitle: true).Project);
        var session = sessions.Create("claude", MainRepo, workingFolder: MainRepo);

        var pty = new FakePtyStarter();
        await using var host = new TerminalHost(pty, new RecordingTopics(), TimeProvider.System, ("/bin/sh", null),
            SessionTerminalFolders.ExistingFolder(Path.Combine(_root, "checkouts"), sessions, roots));
        var calls = new DirectCalls();
        new TerminalFeature(host).Register(calls);

        // Regular session owner receives ASSEMBLY_SESSION_ID.
        var sessionTerm = await host.StartAsync(new StartArgs(Owner: session.SessionId));
        Assert.Equal(session.SessionId, pty.Started[^1].Request.Environment["ASSEMBLY_SESSION_ID"]);

        // FolderView on project.RootPath AND linked worktree both succeed and omit ASSEMBLY_SESSION_ID.
        var mainView = FolderView.Id(project.Id, MainRepo);
        var wtView = FolderView.Id(project.Id, LinkedWt);
        var mainTerm = await host.StartAsync(new StartArgs(Owner: mainView));
        Assert.False(pty.Started[^1].Request.Environment.ContainsKey("ASSEMBLY_SESSION_ID"));
        Assert.Equal(MainRepo, pty.Started[^1].Request.Cwd);

        var wtTerm = await host.StartAsync(new StartArgs(Owner: wtView));
        Assert.False(pty.Started[^1].Request.Environment.ContainsKey("ASSEMBLY_SESSION_ID"));
        Assert.Equal(LinkedWt, pty.Started[^1].Request.Cwd);

        // Unrelated folder, symlinked worktree, unknown project, and removed project are refused.
        await Assert.ThrowsAsync<CallFailed>(() => host.StartAsync(new StartArgs(Owner: FolderView.Id(project.Id, UnrelatedDir))));
        await Assert.ThrowsAsync<CallFailed>(() => host.StartAsync(new StartArgs(Owner: FolderView.Id(project.Id, SymlinkDir))));
        await Assert.ThrowsAsync<CallFailed>(() => host.StartAsync(new StartArgs(Owner: FolderView.Id("missing-project", MainRepo))));

        // Non-owner peers (PhonePeer) are rejected for view: start/list/closeOwner.
        var phone = new CallContext(default, "c-phone", Peer: new PhonePeer("phone-1"));
        var errStart = await Assert.ThrowsAsync<CallFailed>(() => calls.InvokeAsync("terminal", "start",
            JsonSerializer.SerializeToElement(new StartArgs(Owner: wtView), TerminalJson.Default.StartArgs), phone));
        Assert.Equal("forbidden", errStart.Reason);
        var errList = await Assert.ThrowsAsync<CallFailed>(() => calls.InvokeAsync("terminal", "list",
            JsonSerializer.SerializeToElement(new ListArgs(wtView), TerminalJson.Default.ListArgs), phone));
        Assert.Equal("forbidden", errList.Reason);
        var errClose = await Assert.ThrowsAsync<CallFailed>(() => calls.InvokeAsync("terminal", "closeOwner",
            JsonSerializer.SerializeToElement(new CloseOwnerArgs(wtView), TerminalJson.Default.CloseOwnerArgs), phone));
        Assert.Equal("forbidden", errClose.Reason);

        // CloseMatchingOwnersAsync closes view terminals on the target worktree while preserving mainView & sessionTerm.
        await host.CloseMatchingOwnersAsync(info =>
            FolderView.IsView(info.Owner) && FolderViews.Overlap(FolderView.Parse(info.Owner!).LocalFolder(), LinkedWt, FolderViews.DefaultPathComparison), default);
        var remaining = host.List();
        Assert.DoesNotContain(remaining, t => t.Id == wtTerm.Id);
        Assert.Contains(remaining, t => t.Id == mainTerm.Id);
        Assert.Contains(remaining, t => t.Id == sessionTerm.Id);

        // Removed project refuses new view terminals.
        db.Writer.Write("test.remove", s => projects.Remove(s, project.Id, onlyIfEmpty: false));
        await Assert.ThrowsAsync<CallFailed>(() => host.StartAsync(new StartArgs(Owner: mainView)));
    }

    [Fact]
    public async Task Remote_folder_view_routes_through_RoutedTerminals_and_enforces_ServeRun_safety_guards()
    {
        await using var hosts = new TwoHosts();
        var remotePty = new FakePtyStarter();
        var localPty = new FakePtyStarter();
        await using var work = new BackgroundWork(TimeProvider.System, TextWriter.Null);
        TerminalHost? remoteHost = null;
        hosts.Remote.AdditionalFeatures = calls =>
        {
            // ServeRun has projects: null -> enforces HandoffGit.NoLinks + non-root existing directory.
            remoteHost = new TerminalHost(remotePty, hosts.Remote.Topics, TimeProvider.System, ("/bin/sh", null),
                SessionTerminalFolders.ExistingFolder(Path.Combine(_root, "remote-checkouts"), hosts.Remote.Sessions, projects: null));
            new TerminalFeature(remoteHost).Register(calls);
        };
        await hosts.Start();
        await hosts.StartMirror();

        var projects = new ProjectStore(hosts.Mac.Fixture.Db, TimeProvider.System);
        var roots = new ProjectRoots(projects);
        var remoteProject = hosts.Mac.Fixture.Db.Writer.Write("test.add_remote",
            s => projects.AddOrRestore(s, "workbox-test", MainRepo, "Remote Main", null, explicitTitle: true).Project);

        await using var localHost = new TerminalHost(localPty, hosts.Mac.Topics, TimeProvider.System, ("/bin/sh", null),
            SessionTerminalFolders.ExistingFolder(Path.Combine(_root, "local-checkouts"), hosts.Mac.Sessions, roots));
        await using var routed = new RoutedTerminals(localHost, hosts.Mac.Sessions,
            new MachineSet(hosts.ConnectedMachine, hosts.ConnectedMachine), hosts.Mac.Topics, work, projects: roots);
        try
        {
            var viewOwner = FolderView.Id(remoteProject.Id, LinkedWt);
            var started = await routed.StartAsync(new StartArgs(Owner: viewOwner));
            Assert.Empty(localPty.Started);
            var remoteStarted = Assert.Single(remotePty.Started);
            Assert.Equal(LinkedWt, remoteStarted.Request.Cwd);
            Assert.False(remoteStarted.Request.Environment.ContainsKey("ASSEMBLY_SESSION_ID"));

            var listed = await routed.ListAsync(viewOwner, default);
            Assert.Equal(started.Id, Assert.Single(listed).Id);

            // ServeRun refuses filesystem root and symlinked folders for view owners.
            await Assert.ThrowsAsync<CallFailed>(() => routed.StartAsync(new StartArgs(Owner: FolderView.Id(remoteProject.Id, Path.GetPathRoot(LinkedWt)!))));
            await Assert.ThrowsAsync<CallFailed>(() => routed.StartAsync(new StartArgs(Owner: FolderView.Id(remoteProject.Id, SymlinkDir))));

            // CloseProjectViewTerminalsAsync closes remote view terminals for that project cleanly.
            await routed.CloseProjectViewTerminalsAsync(remoteProject.Id, "workbox-test", default);
            Assert.Empty(await routed.ListAsync(viewOwner, default));
            Assert.True(remoteStarted.Disposed);
        }
        finally
        {
            if (remoteHost is not null) await remoteHost.DisposeAsync();
        }
    }

    private sealed class DirectCalls : ICallRegistry
    {
        private readonly Dictionary<string, Func<JsonElement, CallContext, Task<JsonElement>>> _handlers = [];
        public void Read<TArgs, TResult>(string feature, string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result, Func<TArgs, CallContext, Task<TResult>> handler, bool bulk = false) =>
            _handlers[$"{feature}/{method}"] = async (json, call) => JsonSerializer.SerializeToElement(await handler(json.Deserialize(args)!, call), result);
        public void Write<TArgs, TResult>(string feature, string method, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> args,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> result, Func<TArgs, CallContext, Task<Func<Assembly.Application.Common.Database.IWriteScope, TResult>>> handler,
            Func<TArgs, string?>? order = null, Action<TArgs, CallContext>? failed = null, bool bulk = false)
        { }
        public void Save<T>(string feature, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, Action<string, T, Assembly.Application.Common.Database.IWriteScope> save) { }
        public void Closed(Action<string> connection) { }
        public void Topic<T>(string topic, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, Func<T, string> key, Func<string?, CallContext, IReadOnlyList<T>> state, bool terminal = false) { }
        public void Rows(string topic, Func<string, long?, CallContext, (long Seq, IReadOnlyList<string> Rows)> state, Action<string, CallContext>? opened = null) { }
        internal Task<JsonElement> InvokeAsync(string feature, string method, JsonElement args, CallContext call) => _handlers[$"{feature}/{method}"](args, call);
    }
}
