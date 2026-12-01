using System.Security.Claims;
using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Projects;
using Assembly.Domain.Sessions;
using Assembly.Engine;
using Assembly.Engine.Contracts;
using Assembly.Engine.Mcp;
using Assembly.Engine.Mcp.Tools;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Projects;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Topics = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Engine.Sessions;

public sealed class RemoteProjectChildStartTests
{
    [Fact]
    public async Task Remote_mcp_start_session_and_child_started_inherit_parent_project_when_projects_table_is_empty()
    {
        await using var h = new Harness();
        var parentId = h.SeedOwnedParent("parent-remote", "proj-1", h.ProjectFolder);
        Assert.Equal(0L, h.Fixture.Number("SELECT COUNT(*) FROM projects"));

        var response = await h.CallStartAsync(parentId, """{"prompt":"Verify sub-agent","title":"Remote Helper"}""");
        Assert.False(response.IsError, Text(response));
        using var json = JsonDocument.Parse(Text(response));
        var mcpChildId = json.RootElement.GetProperty("sessionId").GetString()!;
        Assert.Equal("proj-1", h.Fixture.Text("SELECT project_id FROM engine_session WHERE id=$id", new SqlArg("$id", mcpChildId)));
        Assert.Equal("proj-1", h.Sessions.Get(mcpChildId)!.ProjectId);
        Assert.Equal(parentId, h.Fixture.Text("SELECT parent_id FROM engine_session WHERE id=$id", new SqlArg("$id", mcpChildId)));

        var directChild = h.Fixture.Db.Writer.Write("test.child.started", scope =>
            h.Sessions.Create(scope, "antigravity", "remote_child_started", h.ProjectFolder,
                projectId: null, checkout: null, parentSessionId: parentId, title: "Direct Child", initiatingSessionId: parentId));
        Assert.Equal("proj-1", h.Fixture.Text("SELECT project_id FROM engine_session WHERE id=$id", new SqlArg("$id", directChild.SessionId)));
        Assert.Equal("proj-1", h.Sessions.Get(directChild.SessionId)!.ProjectId);
    }

    [Fact]
    public async Task Empty_projects_table_still_refuses_root_mismatched_and_foreign_parent_projects()
    {
        await using var h = new Harness();
        var parentId = h.SeedOwnedParent("parent-remote", "proj-1", h.ProjectFolder);
        h.Fixture.Db.Writer.Write("test.foreign-parent", scope => scope.Execute("""
            INSERT INTO engine_session(id,version,machine,created_ms,updated_ms,provider,model,folder,title,state,
                activity_state,holder,epoch,cancel_requested,project_id)
            VALUES('foreign-parent',0,'other-machine',1000,1000,'antigravity','gemini-3.8-flash',$folder,'Foreign','foreign',
                'idle','local',0,0,'proj-1')
            """, new SqlArg("$folder", h.ProjectFolder)));

        // Root session (parentId == null) claiming an unknown project_id must still fail with wrong_machine.
        var rootStartError = Assert.Throws<CallFailed>(() => h.ApplyStart("root-bad", null, "proj-1"));
        Assert.Equal("wrong_machine", rootStartError.Reason);
        var rootStartedError = Assert.Throws<CallFailed>(() => h.Fixture.Db.Writer.Write("test.root.started", scope =>
            h.Sessions.Create(scope, "antigravity", "root_bad_client", h.ProjectFolder, "proj-1", null)));
        Assert.Equal("wrong_machine", rootStartedError.Reason);

        // Child session claiming a different project_id than its owned parent is refused by Engine and by SessionCutover directly.
        var mismatchApply = h.Fixture.Db.Writer.Write("test.apply.mismatch", scope =>
            h.Runtime.Commands.Apply(scope,
                new(Guid.NewGuid(), h.Runtime.Machine, new(ActorKind.Session, parentId), "child-mismatch", 0, 0, 2000),
                new StartSession("antigravity", "gemini-3.8-flash", h.ProjectFolder, "Child", parentId, null, null,
                    ManagedCheckout: false, ProjectId: "proj-other")));
        Assert.False(mismatchApply.Applied);
        Assert.Equal("project_mismatch", mismatchApply.Error);

        var mismatchProjectStartError = Assert.Throws<CallFailed>(() => h.Fixture.Db.Writer.Write("test.projectstart.mismatch", scope =>
        {
            scope.Execute("""
                INSERT INTO engine_session(id,version,machine,created_ms,updated_ms,provider,model,folder,title,state,
                    activity_state,holder,epoch,cancel_requested,parent_id,project_id)
                VALUES('child-direct-mismatch',0,$machine,2000,2000,'antigravity','gemini-3.8-flash',$folder,'Child','starting',
                    'idle','local',0,0,$parent,'proj-other')
                """, new("$machine", h.Runtime.Machine), new("$folder", h.ProjectFolder), new("$parent", parentId));
            h.Cutover.ProjectStart(scope,
                new(Guid.NewGuid(), h.Runtime.Machine, new(ActorKind.Session, parentId), "child-direct-mismatch", 0, 0, 2000),
                new StartSession("antigravity", "gemini-3.8-flash", h.ProjectFolder, "Child", parentId, null, null,
                    ManagedCheckout: false, ProjectId: "proj-other"));
            return 0;
        }));
        Assert.Equal("wrong_machine", mismatchProjectStartError.Reason);

        var mismatchStartedError = Assert.Throws<CallFailed>(() => h.Fixture.Db.Writer.Write("test.started.mismatch", scope =>
        {
            var session = new SessionInfo("started-mismatch", "antigravity", h.ProjectFolder, "Child", null, 2000,
                ParentSessionId: parentId, Helper: true, WorkingFolder: h.ProjectFolder, ProjectId: "proj-other");
            h.Cutover.Started(scope, session, parentId, projectId: "proj-other");
            return 0;
        }));
        Assert.Equal("wrong_machine", mismatchStartedError.Reason);

        // Child referencing a foreign (non-local) parent must still fail with wrong_machine in SessionCutover.ProjectStart.
        var foreignParentError = Assert.Throws<CallFailed>(() => h.Fixture.Db.Writer.Write("test.projectstart.foreign", scope =>
        {
            scope.Execute("""
                INSERT INTO engine_session(id,version,machine,created_ms,updated_ms,provider,model,folder,title,state,
                    activity_state,holder,epoch,cancel_requested,parent_id,project_id)
                VALUES('child-foreign-parent',0,$machine,2000,2000,'antigravity','gemini-3.8-flash',$folder,'Child','starting',
                    'idle','local',0,0,'foreign-parent','proj-1')
                """, new("$machine", h.Runtime.Machine), new("$folder", h.ProjectFolder));
            h.Cutover.ProjectStart(scope,
                new(Guid.NewGuid(), h.Runtime.Machine, new(ActorKind.System, "machine:other-machine"), "child-foreign-parent", 0, 0, 2000),
                new StartSession("antigravity", "gemini-3.8-flash", h.ProjectFolder, "Child", "foreign-parent", null, null,
                    ManagedCheckout: false, ProjectId: "proj-1"));
            return 0;
        }));
        Assert.Equal("wrong_machine", foreignParentError.Reason);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("non_local")]
    public async Task Local_projects_table_still_refuses_removed_or_non_local_project_even_with_matching_parent(string kind)
    {
        await using var h = new Harness();
        var projectId = h.Fixture.Db.Writer.Write("test.project", scope =>
        {
            var project = h.Projects.AddOrRestore(scope, kind == "non_local" ? "workbox-test" : "local",
                h.ProjectFolder, "Notes", null).Project;
            if (kind == "removed") h.Projects.Remove(scope, project.Id, false);
            return project.Id;
        });
        var parentId = h.SeedOwnedParent("desktop-parent", projectId, h.ProjectFolder);

        var startError = Assert.Throws<CallFailed>(() => h.ApplyStart("child-desktop-bad", parentId, projectId));
        Assert.Equal("wrong_machine", startError.Reason);

        var startedError = Assert.Throws<CallFailed>(() => h.Fixture.Db.Writer.Write("test.desktop.started", scope =>
            h.Sessions.Create(scope, "antigravity", $"desktop_{kind}", h.ProjectFolder,
                projectId: null, checkout: null, parentSessionId: parentId, title: "Child", initiatingSessionId: parentId)));
        Assert.Equal("wrong_machine", startedError.Reason);
    }

    private static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private sealed class Harness : IAsyncDisposable
    {
        private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("assembly-remote-child-");
        public string ProjectFolder { get; }
        public Topics Topics { get; } = new();
        public EngineFixture Fixture { get; }
        public SessionStore Sessions { get; }
        public ProjectStore Projects { get; }
        public SessionCutover Cutover { get; }
        public EngineRuntime Runtime { get; }
        public McpGate Gate { get; }
        public StartSessionTool Start { get; }

        public Harness()
        {
            ProjectFolder = Directory.CreateDirectory(Path.Combine(_home.FullName, "notes-repo")).FullName;
            var limits = new SessionLimits(() => 1, () => 5);
            Fixture = new(topics: Topics, limits: limits);
            Sessions = SessionStore.Open(Fixture.Db, Fixture.Time, Path.Combine(_home.FullName, "checkouts"));
            Projects = new ProjectStore(Fixture.Db, Fixture.Time);
            var roots = new ProjectRoots(Projects);
            var launcher = new Launcher();
            Cutover = new SessionCutover(Fixture.Db, Sessions, launcher, Path.Combine(_home.FullName, "checkouts"),
                Fixture.Time, projectRoots: roots, projectUse: roots, owningHome: _home.FullName);
            Runtime = EngineRuntime.Start(Fixture.Db, Topics, Fixture.Time, limits, cutover: Cutover);
            Gate = new(Runtime, limits, Fixture.Time);
            Start = new(Gate, () => ["antigravity", "codex", "claude"], Directory.Exists);
        }

        public string SeedOwnedParent(string id, string projectId, string folder)
        {
            Fixture.Db.Writer.Write("test.seed.parent", scope =>
            {
                scope.Execute("""
                    INSERT INTO engine_session(id,version,machine,created_ms,updated_ms,provider,model,folder,title,state,
                        activity_state,holder,epoch,cancel_requested,project_id)
                    VALUES($id,0,$machine,1000,1000,'antigravity','gemini-3.8-flash',$folder,'Parent','idle',
                        'idle','local',0,0,$project)
                    """, new("$id", id), new("$machine", Runtime.Machine), new("$folder", folder), new("$project", projectId));
                Sessions.ProjectEngineSession(scope, new(id, "antigravity", folder, "Parent", null, 1000), "gemini-3.8-flash", folder);
                Sessions.Assigned(scope, id, projectId);
                return 0;
            });
            return id;
        }

        public void ApplyStart(string childId, string? parentId, string projectId, EngineActor? actor = null) =>
            Fixture.Db.Writer.Write("test.apply.start", scope =>
            {
                var startActor = actor ?? (parentId is null ? new EngineActor(ActorKind.Window, "owner") : new EngineActor(ActorKind.Session, parentId));
                var result = Runtime.Commands.Apply(scope,
                    new(Guid.NewGuid(), Runtime.Machine, startActor, childId, 0, 0, 2000),
                    new StartSession("antigravity", "gemini-3.8-flash", ProjectFolder, "Child", parentId, null, null,
                        ManagedCheckout: false, ProjectId: projectId));
                Assert.True(result.Applied, result.Error);
                return 0;
            });

        public async Task<CallToolResult> CallStartAsync(string sessionId, string arguments)
        {
            using var input = new MemoryStream();
            using var output = new MemoryStream();
            await using var server = McpServer.Create(new StreamServerTransport(input, output), new());
            var values = JsonSerializer.Deserialize(arguments, McpJson.Default.DictionaryStringJsonElement)!;
            var request = new RequestContext<CallToolRequestParams>(server, new() { Method = "tools/call", Id = new RequestId(1) },
                new() { Name = Start.ProtocolTool.Name, Arguments = values })
            { User = new ClaimsPrincipal(new ClaimsIdentity([new("assembly:session", sessionId), new("assembly:epoch", "0")], "test")) };
            return await Start.InvokeAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            Fixture.Dispose();
            _home.Delete(true);
        }
    }

    private sealed class Launcher : IAgentLauncher
    {
        public IReadOnlyList<AgentDescriptor> Agents { get; } =
            [new("antigravity", "Antigravity", "unused", [], null, VendorFamily: "antigravity")];
        public bool CanRunTerminalAuthentication => false;
        public void ValidateFolder(string folder) { if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder); }
        public Task<IAgentLink> LaunchAsync(string agentId, StageTimes stages, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No provider launch in unit test.");
        public Task<IAgentLink> LaunchConfiguredAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> environment,
            StageTimes stages, CancellationToken cancellationToken) => LaunchAsync(descriptor.Id, stages, cancellationToken);
        public Task<IAgentLink> LaunchSignInAsync(AgentDescriptor descriptor, IReadOnlyDictionary<string, string> environment,
            IPermissionPolicy policy, StageTimes stages, CancellationToken cancellationToken) => LaunchAsync(descriptor.Id, stages, cancellationToken);
    }
}
