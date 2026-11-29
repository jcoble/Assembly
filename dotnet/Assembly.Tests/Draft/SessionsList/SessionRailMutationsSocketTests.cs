using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Chat.Sessions.Rail;
using Assembly.Application.Features.Projects;
using Assembly.Engine.Contracts;
using Assembly.Engine.Messages;
using Assembly.Engine.NeedsMe;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Sessions;
using Assembly.Infrastructure.Projects;
using Assembly.Infrastructure.Socket;
using Assembly.Tests.Draft.Base.Chat;
using Assembly.Tests.Engine;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Remote;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Draft.SessionsList;

public sealed class SessionRailMutationsSocketTests : IDisposable
{
    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string _root = Directory.CreateTempSubdirectory("rail-mutations-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task Local_rail_mutations_persist_to_sqlite_and_engine_and_preserve_project_once_trigger()
    {
        var dirA = Directory.CreateDirectory(Path.Combine(_root, "proj a's dir")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "proj-b")).FullName;
        var checkouts = Directory.CreateDirectory(Path.Combine(_root, "checkouts")).FullName;
        var topics = new TopicSet();
        using var fixture = new EngineFixture(topics: topics);
        var projects = new ProjectStore(fixture.Db, fixture.Time);
        var projectRoots = new ProjectRoots(projects);
        var sessions = SessionStore.Open(fixture.Db, fixture.Time, checkouts);
        var cutover = new SessionCutover(fixture.Db, sessions, new FakeLauncher(), checkouts, fixture.Time,
            projectRoots: projectRoots, projectUse: projectRoots);
        await using var runtime = EngineRuntime.Start(fixture.Db, topics, fixture.Time, fixture.Limits, cutover: cutover);
        IReadOnlyList<AgentDescriptor> catalog =
        [
            new("custom-cli", "Custom", "/usr/bin/custom-acp", [], null, Cli: "/usr/local/bin/custom-cli"),
        ];
        var railEngine = new SessionRailEngineBridge(runtime, cutover, fixture.Db, fixture.Time);
        var mutations = new SessionRailMutations(sessions, fixture.Db, fixture.Time,
            projects: projectRoots, projectUse: projectRoots, railEngine: railEngine,
            configuredAgents: () => catalog, owningMachine: runtime.Machine);
        var calls = new SocketDispatcher(fixture.Db.Writer, topics, fixture.Time, NullLogger.Instance);
        new SessionsFeature(sessions, new MachineSet(new FakeMachine(null, sessions)),
            projects: projectRoots, owningMachine: runtime.Machine, mutations: mutations).Register(calls);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        var endpoint = new SocketEndpoint("isolated-token", calls, fixture.Machine, fixture.Time, engineMachine: runtime.Machine);
        app.Map("/socket", endpoint.HandleAsync);
        app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

        var projectA = fixture.Db.Writer.Write("test.add", s => projects.AddOrRestore(s, "local", dirA, "Alpha", null).Project);
        var projectB = fixture.Db.Writer.Write("test.add", s => projects.AddOrRestore(s, "local", dirB, "Beta", null).Project);
        var remoteProject = fixture.Db.Writer.Write("test.add", s => projects.AddOrRestore(s, "workbox-test", "/remote/app", "Remote", null).Project);

        var s1Info = fixture.Db.Writer.Write("test.create",
            scope => sessions.Create(scope, "custom-cli", Guid.NewGuid().ToString("N"), dirA, projectA.Id, null, title: "Old title"));
        var s1 = s1Info.SessionId;
        var child = sessions.Helper(s1Info, "custom-cli", "Child").SessionId;
        var s2 = fixture.Db.Writer.Write("test.create",
            scope => sessions.Create(scope, "custom-cli", Guid.NewGuid().ToString("N"), dirB, projectB.Id, null, title: "Second")).SessionId;
        sessions.SetAcpSession(s1, "native-42");

        // Attach FK-constrained Engine rows (needs + message) to verify FK-safe tree deletion.
        fixture.Apply(new OpenNeed(s1, null, null, "question", "Check?", [], null, null, null), "need-1");
        fixture.Apply(new SendMessage(s1, child, "hello", "wake"), "msg-1");

        using var socket = await Open(address);

        // 1. Rename updates both session_info and engine_session; blank title is bad_args.
        var badTitle = await Call(socket, "rename", $$"""{"session":"{{s1}}","title":"   "}""");
        Assert.Equal("bad_args", badTitle.GetProperty("code").GetString());
        var renamed = Result(await Call(socket, "rename", $$"""{"session":"{{s1}}","title":"  Fresh Title  "}"""));
        Assert.Equal("Fresh Title", renamed.GetProperty("title").GetString());
        Assert.Equal("Fresh Title", sessions.Get(s1)!.Title);
        Assert.Equal("Fresh Title", fixture.Text("SELECT title FROM engine_session WHERE id=$id", new SqlArg("$id", s1)));

        // 2. Pin / unpin persists pinned_at.
        var pinned = Result(await Call(socket, "setPinned", $$"""{"session":"{{s1}}","pinned":true}"""));
        Assert.Equal(JsonValueKind.Number, pinned.GetProperty("pinnedAt").ValueKind);
        Assert.NotNull(fixture.Db.QueryFirst("SELECT pinned_at FROM session_info WHERE session_id=$id",
            r => r.IsNull(0) ? (long?)null : r.Long(0), default, new SqlArg("$id", s1)));
        var unpinned = Result(await Call(socket, "setPinned", $$"""{"session":"{{s1}}","pinned":false}"""));
        Assert.Equal(JsonValueKind.Null, unpinned.GetProperty("pinnedAt").ValueKind);
        Assert.Null(fixture.Db.QueryFirst("SELECT pinned_at FROM session_info WHERE session_id=$id",
            r => r.IsNull(0) ? (long?)null : r.Long(0), default, new SqlArg("$id", s1)));

        // 3. Move between projects & back to bare preserves session_project_once trigger and refuses cross-machine move.
        var wrongMachine = await Call(socket, "moveToProject", $$"""{"session":"{{s1}}","projectId":"{{remoteProject.Id}}"}""");
        Assert.Equal("wrong_machine", wrongMachine.GetProperty("code").GetString());

        Result(await Call(socket, "moveToProject", $$"""{"session":"{{s1}}","projectId":"{{projectB.Id}}"}"""));
        Assert.Equal(projectB.Id, sessions.Get(s1)!.ProjectId);
        Assert.Equal(projectB.Id, fixture.Text("SELECT project_id FROM engine_session WHERE id=$id", new SqlArg("$id", s1)));
        Assert.Equal(1, fixture.Number("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='session_project_once'"));
        Assert.ThrowsAny<Exception>(() => fixture.Db.Writer.Write("test.trigger", scope =>
        {
            scope.Execute("UPDATE session_info SET project_id=$p WHERE session_id=$id", new SqlArg("$p", projectA.Id), new("$id", s1));
            return 0;
        }));

        Result(await Call(socket, "moveToProject", $$"""{"session":"{{s1}}","projectId":null}"""));
        Assert.Null(sessions.Get(s1)!.ProjectId);
        Assert.True(sessions.Get(s1)!.IsBare);

        // 4. Main orchestrator uniqueness and child refusal.
        var childRefused = await Call(socket, "setMainOrchestrator", $$"""{"session":"{{child}}","enabled":true}""");
        Assert.Equal("bad_args", childRefused.GetProperty("code").GetString());
        Result(await Call(socket, "setMainOrchestrator", $$"""{"session":"{{s1}}","enabled":true}"""));
        Assert.NotNull(OrchestratorAt(fixture.Db, s1));
        Result(await Call(socket, "setMainOrchestrator", $$"""{"session":"{{s2}}","enabled":true}"""));
        Assert.Null(OrchestratorAt(fixture.Db, s1));
        Assert.NotNull(OrchestratorAt(fixture.Db, s2));

        // 5. Resume command quotes paths with spaces & quotes and returns null when native id is missing.
        var resume1 = Result(await Call(socket, "resumeCommand", $$"""{"session":"{{s1}}"}"""));
        Assert.Equal($"cd '{dirA.Replace("'", "'\\''", StringComparison.Ordinal)}' && /usr/local/bin/custom-cli --resume native-42",
            resume1.GetProperty("command").GetString());
        var resume2 = Result(await Call(socket, "resumeCommand", $$"""{"session":"{{s2}}"}"""));
        Assert.Equal(JsonValueKind.Null, resume2.GetProperty("command").ValueKind);

        // 6. Delete removes parent + child + FK Engine rows cleanly.
        var deleted = Result(await Call(socket, "delete", $$"""{"session":"{{s1}}"}"""));
        Assert.True(deleted.GetProperty("deleted").GetBoolean());
        var deletedIds = deleted.GetProperty("deletedIds").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Contains(s1, deletedIds);
        Assert.Contains(child, deletedIds);
        Assert.Null(sessions.Get(s1));
        Assert.Null(sessions.Get(child));
        Assert.Equal(0, fixture.Number("SELECT COUNT(*) FROM engine_session WHERE id IN ($a,$b)", new SqlArg("$a", s1), new("$b", child)));
        Assert.Equal(0, fixture.Number("SELECT COUNT(*) FROM engine_needs_me WHERE id='need-1'"));
        Assert.Equal(0, fixture.Number("SELECT COUNT(*) FROM engine_message WHERE id='msg-1'"));
        Assert.NotNull(sessions.Get(s2));
        await app.StopAsync();
    }

    [Fact]
    public async Task Remote_rail_mutations_forward_to_owner_and_reject_stale_expected_source()
    {
        await using var hosts = new TwoHosts(windowCalls: true, forwardCommands: true);
        IReadOnlyList<AgentDescriptor> remoteCatalog =
        [
            new("custom-cli", "Custom", "/usr/bin/custom-acp", [], null, Cli: "/usr/local/bin/custom-cli"),
        ];
        hosts.Remote.SessionFeature = h =>
        {
            var bridge = new SessionRailEngineBridge(h.Runtime, null, h.Fixture.Db, h.Fixture.Time);
            var mutations = new SessionRailMutations(h.Sessions, h.Fixture.Db, h.Fixture.Time,
                railEngine: bridge, configuredAgents: () => remoteCatalog, owningMachine: h.Runtime.Machine);
            return new SessionsFeature(h.Sessions, new MachineSet(new FakeMachine(null, h.Sessions)),
                owningMachine: h.Runtime.Machine, mutations: mutations);
        };
        ICallRegistry? macCalls = null;
        hosts.Mac.SessionFeature = _ => new EmptyFeature();
        hosts.Mac.AdditionalFeatures = calls => macCalls = calls;
        await hosts.Start();
        await hosts.StartMirror();
        {
            var bridge = new SessionRailEngineBridge(hosts.Mac.Runtime, null, hosts.Mac.Fixture.Db, hosts.Mac.Fixture.Time);
            var remote = new RemoteSessionRail(hosts.Connections, hosts.Mac.Fixture.Db);
            var mutations = new SessionRailMutations(hosts.Mac.Sessions, hosts.Mac.Fixture.Db, hosts.Mac.Fixture.Time,
                railEngine: bridge, remote: remote, owningMachine: hosts.Mac.Runtime.Machine);
            new SessionsFeature(hosts.Mac.Sessions, new MachineSet(new FakeMachine(null, hosts.Mac.Sessions)),
                owningMachine: hosts.Mac.Runtime.Machine, mutations: mutations).Register(macCalls!);
        }

        var remoteSession = hosts.Remote.Sessions.Create("custom-cli", "/remote/repo", workingFolder: "/remote/repo").SessionId;
        hosts.Remote.Sessions.SetAcpSession(remoteSession, "remote-native-7");
        hosts.Remote.Fixture.Apply(new StartSession("custom-cli", null, "/remote/repo", "Remote Title", null, null, null), remoteSession);
        await hosts.Reached(hosts.Remote.Through);
        hosts.Mac.Sessions.Add(remoteSession, "custom-cli", "/remote/repo", "workbox-test", workingFolder: "/remote/repo");

        var origin = hosts.Mac.Fixture.Db.QueryFirst(
            "SELECT machine,generation,name FROM engine_mirror WHERE state='live' AND name='workbox-test'",
            row => new ExpectedSource(row.Text(0), row.Long(1), row.Text(2)), default)!;
        var stale = new ExpectedSource(origin.Machine, origin.Generation + 99, origin.RouteMachine);

        using var client = await Open(hosts.Mac.Address);

        // Stale ExpectedSource is refused on forwarded and desktop-local mutations without touching Remote.
        Assert.Equal("source_changed", (await Call(client, "rename", JsonSerializer.Serialize(new { session = remoteSession, title = "Blocked", expectedSource = stale }, Camel))).GetProperty("code").GetString());
        Assert.Equal("source_changed", (await Call(client, "setPinned", JsonSerializer.Serialize(new { session = remoteSession, pinned = true, expectedSource = stale }, Camel))).GetProperty("code").GetString());
        Assert.Equal("Remote Title", hosts.Remote.Fixture.Text("SELECT title FROM engine_session WHERE id=$id", new SqlArg("$id", remoteSession)));

        // Valid ExpectedSource forwards rename, resumeCommand, and delete to Remote.
        Result(await Call(client, "rename", JsonSerializer.Serialize(new { session = remoteSession, title = "Renamed Remotely", expectedSource = origin }, Camel)));
        Assert.Equal("Renamed Remotely", hosts.Remote.Sessions.Get(remoteSession)!.Title);
        Assert.Equal("Renamed Remotely", hosts.Remote.Fixture.Text("SELECT title FROM engine_session WHERE id=$id", new SqlArg("$id", remoteSession)));

        var resume = Result(await Call(client, "resumeCommand", JsonSerializer.Serialize(new { session = remoteSession, expectedSource = origin }, Camel)));
        Assert.Equal("cd /remote/repo && /usr/local/bin/custom-cli --resume remote-native-7", resume.GetProperty("command").GetString());

        Result(await Call(client, "delete", JsonSerializer.Serialize(new { session = remoteSession, expectedSource = origin }, Camel)));
        Assert.Null(hosts.Remote.Sessions.Get(remoteSession));
        Assert.Null(hosts.Mac.Sessions.Get(remoteSession));
        Assert.Equal(0, hosts.Remote.Fixture.Number("SELECT COUNT(*) FROM engine_session WHERE id=$id", new SqlArg("$id", remoteSession)));

        // Disconnecting mirror refuses subsequent remote mutations cleanly.
        var second = hosts.Remote.Sessions.Create("custom-cli", "/remote/repo", workingFolder: "/remote/repo").SessionId;
        hosts.Mac.Sessions.Add(second, "custom-cli", "/remote/repo", "workbox-test", workingFolder: "/remote/repo");
        await hosts.DisconnectMirror();
        var disconnected = await Call(client, "rename", JsonSerializer.Serialize(new { session = second, title = "Offline", expectedSource = origin }, Camel));
        Assert.Equal("source_changed", disconnected.GetProperty("code").GetString());
        Assert.NotNull(hosts.Remote.Sessions.Get(second));
    }

    private static long? OrchestratorAt(IAppDatabase db, string sessionId) =>
        db.QueryFirst("SELECT orchestrator_at FROM session_info WHERE session_id=$id",
            r => r.IsNull(0) ? (long?)null : r.Long(0), default, new SqlArg("$id", sessionId));

    private sealed class EmptyFeature : IFeature
    {
        public void Register(ICallRegistry calls) { }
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
        await Send(socket, $$"""{"t":"call","id":1,"feature":"sessions","method":"{{method}}","args":{{argsJson}}}""");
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
