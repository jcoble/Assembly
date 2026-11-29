using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Common.Projects;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Chat.Sessions.Rail;
using Assembly.Application.Features.Projects;
using Assembly.Engine.Contracts;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Sessions;
using Assembly.Infrastructure.Git;
using Assembly.Infrastructure.Projects;
using Assembly.Infrastructure.Socket;
using Assembly.Tests.Draft.Base.Chat;
using Assembly.Tests.Engine;
using Assembly.Tests.Features.Chat.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Features.Projects;

public sealed class ProjectRemoveWithSessionsTests : IAsyncLifetime
{
    private readonly TopicSet _topics = new();
    private readonly string _root = Directory.CreateTempSubdirectory("project-remove-").FullName;
    private readonly FakeFolderPicker _picker = new();
    private EngineFixture _fixture = null!;
    private EngineRuntime _runtime = null!;
    private ProjectStore _projects = null!;
    private SessionStore _sessions = null!;
    private WebApplication _app = null!;
    private Uri _address = null!;
    private readonly List<string> _stoppedSessions = [];

    public async Task InitializeAsync()
    {
        _fixture = new EngineFixture(topics: _topics);
        _projects = new ProjectStore(_fixture.Db, _fixture.Time);
        var checkouts = Path.Combine(_root, "checkouts");
        _sessions = SessionStore.Open(_fixture.Db, _fixture.Time, checkouts);
        var projectRoots = new ProjectRoots(_projects);
        var cutover = new SessionCutover(_fixture.Db, _sessions, new FakeLauncher(), checkouts, _fixture.Time,
            projectRoots: projectRoots, projectUse: projectRoots);
        _runtime = EngineRuntime.Start(_fixture.Db, _topics, _fixture.Time, _fixture.Limits, cutover: cutover);
        var railEngine = new SessionRailEngineBridge(_runtime, cutover, _fixture.Db, _fixture.Time);
        var mutations = new SessionRailMutations(_sessions, _fixture.Db, _fixture.Time,
            projects: projectRoots, projectUse: projectRoots, railEngine: railEngine,
            stopLocalRuns: (ids, _) => { lock (_stoppedSessions) _stoppedSessions.AddRange(ids); return Task.CompletedTask; },
            owningMachine: _runtime.Machine);
        var cleanup = new ProjectSessionCleanup(mutations, _fixture.Db);
        var folders = new LocalProjectFolders(new GitCli());
        var calls = new SocketDispatcher(_fixture.Db.Writer, _topics, _fixture.Time, NullLogger.Instance);
        new ProjectsFeature(_projects, machine => machine == "local" ? folders : null, _fixture.Db, cleanup, _picker).Register(calls);
        new SessionsFeature(_sessions, new MachineSet(new FakeMachine(null, _sessions)),
            projects: projectRoots, owningMachine: _runtime.Machine, mutations: mutations).Register(calls);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.UseWebSockets();
        var endpoint = new SocketEndpoint("test-project-remove", calls, _fixture.Machine, _fixture.Time, engineMachine: _runtime.Machine);
        _app.Map("/socket", endpoint.HandleAsync);
        _app.Lifetime.ApplicationStopping.Register(endpoint.CloseAll);
        await _app.StartAsync();
        var http = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        _address = new($"ws://{http.Authority}/socket");
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _runtime.DisposeAsync();
        _fixture.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task RemoveWithSessions_deletes_project_and_its_session_trees_atomically_keeps_files_and_publishes_updates()
    {
        var dirA = Directory.CreateDirectory(Path.Combine(_root, "alpha")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "beta")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dirA, "keep.txt"), "safe");

        using var observer = await Open();
        using var writer = await Open();
        await Send(observer, """{"t":"sub","id":10,"topic":"projects"}""");
        await Read(observer);
        await Send(observer, """{"t":"sub","id":11,"topic":"sessions"}""");
        await Read(observer);

        var projectA = Result(await Call(writer, "projects", "add", $$"""{"machine":"local","path":{{JsonSerializer.Serialize(dirA)}}}"""))
            .GetProperty("project").GetProperty("id").GetString()!;
        var projectB = Result(await Call(writer, "projects", "add", $$"""{"machine":"local","path":{{JsonSerializer.Serialize(dirB)}}}"""))
            .GetProperty("project").GetProperty("id").GetString()!;
        await Read(observer);
        await Read(observer);

        var parentInfo = CreateProjectSession("agent-a", dirA, projectA, "Parent A");
        var parentA = parentInfo.SessionId;
        var childA = _sessions.Helper(parentInfo, "agent-a", "Child A").SessionId;
        var sessionB = CreateProjectSession("agent-b", dirB, projectB, "Session B").SessionId;

        var removed = Result(await Call(writer, "projects", "removeWithSessions", $$"""{"id":{{JsonSerializer.Serialize(projectA)}}}"""));
        Assert.Equal(JsonValueKind.Number, removed.GetProperty("project").GetProperty("removedAt").ValueKind);
        var deletedIds = removed.GetProperty("deletedSessionIds").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Contains(parentA, deletedIds);
        Assert.Contains(childA, deletedIds);
        Assert.DoesNotContain(sessionB, deletedIds);

        Assert.Null(_sessions.Get(parentA));
        Assert.Null(_sessions.Get(childA));
        Assert.NotNull(_sessions.Get(sessionB));
        Assert.Equal(0, _fixture.Number("SELECT COUNT(*) FROM engine_session WHERE id IN ($a,$c)", new SqlArg("$a", parentA), new("$c", childA)));
        Assert.Equal(1, _fixture.Number("SELECT COUNT(*) FROM engine_session WHERE id=$b", new SqlArg("$b", sessionB)));
        Assert.Equal("safe", await File.ReadAllTextAsync(Path.Combine(dirA, "keep.txt")));
        Assert.Contains(parentA, _stoppedSessions);
        Assert.Contains(childA, _stoppedSessions);

        var seenProjectRevision = false;
        var seenParentRemoved = false;
        for (var i = 0; i < 16 && (!seenProjectRevision || !seenParentRemoved); i++)
        {
            var push = await Read(observer);
            var sub = push.GetProperty("sub").GetInt64();
            if (sub == 10 && push.GetProperty("item").GetProperty("revision").GetInt64() >= 3)
                seenProjectRevision = true;
            if (sub == 11 && push.GetProperty("key").GetString() == parentA && push.GetProperty("item").ValueKind == JsonValueKind.Null)
                seenParentRemoved = true;
        }
        Assert.True(seenProjectRevision);
        Assert.True(seenParentRemoved);
    }

    [Fact]
    public async Task Concurrent_removeWithSessions_calls_for_same_project_leave_other_projects_intact()
    {
        var dirA = Directory.CreateDirectory(Path.Combine(_root, "race-a")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "race-b")).FullName;
        using var one = await Open();
        using var two = await Open();

        var projectA = Result(await Call(one, "projects", "add", $$"""{"machine":"local","path":{{JsonSerializer.Serialize(dirA)}}}"""))
            .GetProperty("project").GetProperty("id").GetString()!;
        var projectB = Result(await Call(one, "projects", "add", $$"""{"machine":"local","path":{{JsonSerializer.Serialize(dirB)}}}"""))
            .GetProperty("project").GetProperty("id").GetString()!;
        var sessionA = CreateProjectSession("agent-a", dirA, projectA, "Session A").SessionId;
        var sessionB = CreateProjectSession("agent-b", dirB, projectB, "Session B").SessionId;

        var args = $$"""{"id":{{JsonSerializer.Serialize(projectA)}}}""";
        var responses = await Task.WhenAll(
            Call(one, "projects", "removeWithSessions", args),
            Call(two, "projects", "removeWithSessions", args));

        Assert.Contains(responses, frame => frame.GetProperty("t").GetString() == "result");
        Assert.All(responses, frame =>
        {
            var kind = frame.GetProperty("t").GetString();
            Assert.True(kind == "result" || (kind == "error" && frame.GetProperty("code").GetString() == "not_found"),
                $"Unexpected frame: {frame}");
        });
        Assert.Null(_sessions.Get(sessionA));
        Assert.NotNull(_sessions.Get(sessionB));
    }

    [Fact]
    public async Task PickNativeFolder_returns_selected_path_null_on_cancel_and_propagates_cancellation()
    {
        using var socket = await Open();
        _picker.Next = (_, _) => Task.FromResult<string?>("/tmp/chosen-project");
        var picked = Result(await Call(socket, "projects", "pickNativeFolder", """{"initialPath":"/tmp"}"""));
        Assert.Equal("/tmp/chosen-project", picked.GetProperty("path").GetString());

        _picker.Next = (_, _) => Task.FromResult<string?>(null);
        var cancelled = Result(await Call(socket, "projects", "pickNativeFolder", "{}"));
        Assert.Equal(JsonValueKind.Null, cancelled.GetProperty("path").ValueKind);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _picker.Next = async (_, ct) =>
        {
            using var reg = ct.Register(() => canceled.TrySetResult());
            entered.TrySetResult();
            try
            {
                await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(ct);
            }
            finally
            {
                if (ct.IsCancellationRequested) canceled.TrySetResult();
            }
            return null;
        };

        await Send(socket, """{"t":"call","id":77,"feature":"projects","method":"pickNativeFolder","args":{}}""");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Send(socket, """{"t":"cancel","id":77}""");
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var frame = await Read(socket);
        Assert.Equal("error", frame.GetProperty("t").GetString());
        Assert.Equal("cancelled", frame.GetProperty("code").GetString());
    }

    private Assembly.Domain.Sessions.SessionInfo CreateProjectSession(string agent, string folder, string projectId, string title) =>
        _fixture.Db.Writer.Write("test.create",
            scope => _sessions.Create(scope, agent, Guid.NewGuid().ToString("N"), folder, projectId, null, title: title));

    private sealed class FakeFolderPicker : ILocalFolderPicker
    {
        public Func<string?, CancellationToken, Task<string?>> Next { get; set; } = (_, _) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string? initialPath, CancellationToken ct) => Next(initialPath, ct);
    }

    private async Task<ClientWebSocket> Open()
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(_address, default);
        await Send(socket, """{"t":"hello","protocol":1,"token":"test-project-remove"}""");
        Assert.Equal("welcome", (await Read(socket)).GetProperty("t").GetString());
        return socket;
    }

    private static async Task<JsonElement> Call(WebSocket socket, string feature, string method, string args)
    {
        await Send(socket, $$"""{"t":"call","id":1,"feature":"{{feature}}","method":"{{method}}","args":{{args}}}""");
        return await Read(socket);
    }

    private static JsonElement Result(JsonElement frame)
    {
        Assert.Equal("result", frame.GetProperty("t").GetString());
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
