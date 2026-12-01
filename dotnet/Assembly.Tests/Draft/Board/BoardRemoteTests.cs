using System.Net.WebSockets;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Chat.Attachments;
using Assembly.Infrastructure.Http;
using Assembly.Infrastructure.Machines;
using Assembly.Infrastructure.Mcp;
using Assembly.Tests.Features.Chat.Sessions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Clock;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Workflows;
using Assembly.Tests.Draft.Base.Chat;
using Assembly.Application.Features.Workflows.Contracts;

using Assembly.Tests.Support;

namespace Assembly.Tests.Draft.Board;

public sealed class BoardRemoteTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // Pins: board#6
    [Fact]
    public async Task StepSnapshotsReplayOnce()
    {
        await using var source = new BoardSocketTests.Host();
        await source.StartAsync();
        using var desktop = new BoardQueryTests.Fixture();
        var steps = BoardQueryTests.Fixture.Steps();
        source.F.Transitions.Update("session", "project", source.F.Report() with { Steps = steps });
        var copied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = 0;
        var sub = desktop.Topics.Subscribe("board", null, _ => { }, (_, _) => { changes++; copied.TrySetResult(); });
        await using var mirror = new RemoteWorkflowMirror(new("Workbox Test", source.Address, "board-test"),
            desktop.Queries, desktop.Transitions, () => { });
        mirror.Reconnect();
        await copied.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var item = Assert.Single(source.F.Queries.Changes(new(0), CancellationToken.None).Events);
        desktop.Transitions.Apply(item, "Workbox Test");
        var detail = desktop.Detail(machine: "Workbox Test");
        Assert.Equal(steps, detail.Steps);
        Assert.Single(detail.Feed);
        Assert.Equal(1, changes);
        Assert.Equal(1, desktop.Queries.Applied("Workbox Test", CancellationToken.None));
        Assert.Equal(steps, (await mirror.TaskAsync(new("Workbox Test", "task", null, null), CancellationToken.None)).Steps);
        desktop.Topics.Unsubscribe(sub);
    }

    // Pins: remote#18
    [Fact]
    public async Task A_board_answer_delivered_on_the_remote_has_the_desktop_follow_its_turn()
    {
        using var source = new BoardQueryTests.Fixture();
        var checkouts = Directory.CreateTempSubdirectory("board-remote-owner-").FullName;
        var sessions = SessionStore.Open(source.Db, source.Time, checkouts);
        var rows = RowStore.Open(source.Db);
        using var hub = new LiveHub(rows, topics: source.Topics);
        var launcher = new FakeLauncher();
        await using var work = new BackgroundWork(source.Time, TextWriter.Null);
        var tokens = new Assembly.Engine.Mcp.McpTokens();
        var endpoint = new Assembly.Infrastructure.Mcp.McpEndpointReady(tokens);
        var limits = new Assembly.Engine.Sessions.SessionLimits(() => 1, () => 5);
        SessionRegistry registry = null!;
        await using var runtime = Assembly.Infrastructure.Engine.EngineRuntime.Start(source.Db, source.Topics, source.Time, limits,
            cutover: new(source.Db, sessions, launcher, checkouts, source.Time, owningHome: checkouts), effectsReady: endpoint.Ready,
            effectsFactory: engine =>
            {
                registry = new SessionRegistry(hub, sessions, launcher, source.Time, TextWriter.Null, work,
                    feed: new Assembly.Infrastructure.Engine.EngineFeed(engine, TextWriter.Null, source.Time),
                    mcp: Assembly.Infrastructure.Mcp.McpSessionCallbacks.Create(engine, endpoint, tokens));
                return new Assembly.Infrastructure.Engine.AdapterEffects(source.Db, registry, sessions, rows);
            });
        await using var registryOwner = registry;
        var machines = new MachineSet(new LocalMachine(hub, sessions, registry, new AttachmentStore("unused")));
        await using var tools = new BoardTools(sessions, registry, source.Transitions, source.Queries, CancellationToken.None);
        var gate = new Assembly.Engine.Mcp.McpGate(runtime, limits, source.Time);
        await using var answers = new Assembly.Infrastructure.Engine.Needs.NeedAnswers(gate, runtime, registry, source.Time);
        var sdk = new Assembly.Infrastructure.Mcp.McpServerHost(tokens, new(runtime, gate, source.Time),
            [new Assembly.Infrastructure.Mcp.BoardUpdateTool(gate, tools), new Assembly.Engine.Mcp.Tools.ListSessionsTool(gate)]);
        await using var app = ApiServer.Build(new ApiServices(hub, sessions, machines, new AttachmentStore("unused"),
            "board-test", sdk, source.Db.Writer, source.Topics,
            [new Assembly.Infrastructure.Engine.EngineCalls(runtime, source.Time, answers),
                new Assembly.Infrastructure.Engine.MachineCalls(runtime, source.Time, launcher, checkouts, answers),
                new WorkflowCalls(source.Queries, tools.AnswerAsync), new RowsFeature(hub, rows, sessions, machines, new DiskPathProbe(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                new SessionsFeature(sessions, machines, owningMachine: runtime.Machine, owningHome: checkouts), new MachinesFeature(machines, new MachineStatus(source.Topics, []), () => { }, source.Time)], tools, Engine: runtime), 0, out _);
        app.Lifetime.ApplicationStopping.Register(endpoint.Stop);
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        endpoint.Listening(address);
        var home = Directory.CreateTempSubdirectory("assembly-board-remote-").FullName;
        // The desktops log goes to the tests output, so a failure shows whether its link to the remote dropped.
        var log = new SharedLog();
        try
        {
            await using var desktop = await DesktopBackend.StartAsync(home, "desktop-test", 0, new FakeLauncher(), log,
                new RemoteConfig("Workbox Test", address, "board-test"));
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new UriBuilder(desktop.Address) { Scheme = "ws", Path = "/socket" }.Uri, CancellationToken.None);
            await BoardSocketTests.Send(socket, """{"t":"hello","protocol":1,"token":"desktop-test"}""");
            await BoardSocketTests.Read(socket);
            await BoardSocketTests.Send(socket, """{"t":"call","id":2,"feature":"sessions","method":"create","args":{"agent":"codex","clientId":"board-remote","machine":"Workbox Test"}}""");
            var created = await BoardSocketTests.Read(socket);
            Assert.True(created.GetProperty("t").GetString() == "result", created.GetRawText());
            Assert.Equal(2, created.GetProperty("id").GetInt32());
            var sessionId = created.GetProperty("result").GetProperty("sessionId").GetString()!;
            tools.Update(sessionId, source.Report(question: source.Ask()));
            // Watching the rail does not open a chat or make the machine follow its rows.
            await BoardSocketTests.Send(socket, """{"t":"sub","id":0,"topic":"sessionRail"}""");
            await BoardSocketTests.Read(socket);
            var answer = source.Answer() with { MachineId = "Workbox Test" };
            await BoardSocketTests.Send(socket, """{"t":"call","id":1,"feature":"board","method":"answer","args":""" +
                JsonSerializer.Serialize(answer, WorkflowJson.Default.BoardAnswerArgs) + "}");
            var agent = await launcher.NextAsync();
            await agent.StartAsync();
            var prompt = await agent.ReadAsync("session/prompt");
            await agent.FinishAsync(prompt, """{"stopReason":"end_turn"}""");
            await agent.CloseAsync();
            using var copiedDb = TestDatabase.Open(Path.Combine(home, "assembly.db"));
            var copied = RowStore.Open(copiedDb);
            var accepted = false;
            while (!accepted || copied.LastTurnEnd(sessionId) == 0)
            {
                var frame = await BoardSocketTests.Read(socket);
                if (frame.GetProperty("t").GetString() == "result" && frame.GetProperty("id").GetInt64() == 1) accepted = true;
            }
            var remoteRows = rows.RowsAfter(sessionId, 0);
            Assert.Contains(remoteRows, row => row.Kind == "turn" && row.Payload.GetProperty("state").GetString() == "started");
            Assert.Equal(remoteRows.Select(RowWire.ToJson), copied.RowsAfter(sessionId, 0).Select(RowWire.ToJson));
        }
        finally
        {
            output.WriteLine(log.ToString());
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public void ReplayOver100Events()
    {
        using var f = new BoardQueryTests.Fixture();
        for (var i = 0; i < 105; i++) f.Update($"task-{i}");
        var first = f.Queries.Changes(new(0), CancellationToken.None);
        Assert.Equal(100, first.Events.Length);
        Assert.Equal(100, first.NextSeq);
        Assert.Equal(105, first.LatestSeq);
        var last = f.Queries.Changes(new(first.NextSeq), CancellationToken.None);
        Assert.Equal(5, last.Events.Length);
        Assert.Equal(last.LatestSeq, last.NextSeq);
        var empty = f.Queries.Changes(new(last.NextSeq), CancellationToken.None);
        Assert.Empty(empty.Events);
        Assert.Equal(last.NextSeq, empty.NextSeq);
    }

    [Fact]
    public void MultiRowEventCommitsTogether()
    {
        using var source = new BoardQueryTests.Fixture();
        using var desktop = new BoardQueryTests.Fixture();
        source.Update(question: source.Ask(), paths: ["path"]);
        var item = Assert.Single(source.Queries.Changes(new(0), CancellationToken.None).Events);
        desktop.Transitions.Apply(item, "Workbox Test");
        var detail = desktop.Detail(machine: "Workbox Test");
        Assert.Equal("Workbox Test", detail.Task.MachineId);
        Assert.Equal("Workbox Test", Assert.Single(detail.Questions).MachineId);
        Assert.Equal("Workbox Test", Assert.Single(detail.Feed).Task.MachineId);
        Assert.Equal(1, desktop.Queries.Applied("Workbox Test", CancellationToken.None));
        Assert.Empty(desktop.Queries.Changes(new(0), CancellationToken.None).Events);
    }

    [Fact]
    public void CrashBeforeMirrorCommitReplaysOnce()
    {
        using var source = new BoardQueryTests.Fixture();
        using var desktop = new BoardQueryTests.Fixture();
        source.Update(question: source.Ask());
        var item = Assert.Single(source.Queries.Changes(new(0), CancellationToken.None).Events);
        desktop.Db.Writer.Write("test.abort-trigger", s => s.Execute(
            "CREATE TRIGGER abort_event BEFORE INSERT ON board_events BEGIN SELECT RAISE(ABORT,'test crash'); END;"));
        Assert.ThrowsAny<Exception>(() => desktop.Transitions.Apply(item, "box"));
        Assert.Equal(0, desktop.Queries.Applied("box", CancellationToken.None));
        Assert.Empty(desktop.Page().Items);
        desktop.Db.Writer.Write("test.drop-trigger", s => s.Execute("DROP TRIGGER abort_event;"));
        desktop.Transitions.Apply(item, "box");
        Assert.Single(desktop.Page().Items);
    }

    [Fact]
    public void DuplicatePageDoesNotRepublish()
    {
        using var source = new BoardQueryTests.Fixture();
        using var desktop = new BoardQueryTests.Fixture();
        source.Update();
        var item = Assert.Single(source.Queries.Changes(new(0), CancellationToken.None).Events);
        var changes = 0;
        var sub = desktop.Topics.Subscribe("board", null, _ => { }, (_, _) => changes++);
        desktop.Transitions.Apply(item, "box");
        desktop.Transitions.Apply(item, "box");
        Assert.Equal(1, changes);
        Assert.Single(desktop.Detail(machine: "box").Feed);
        desktop.Topics.Unsubscribe(sub);
    }

    [Fact]
    public async Task SourceChangeDuringCatchupIsRetained()
    {
        await using var source = new BoardSocketTests.Host();
        await source.StartAsync();
        using var desktop = new BoardQueryTests.Fixture();
        for (var i = 0; i < 105; i++) source.F.Update($"task-{i}");
        var caught = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub = desktop.Topics.Subscribe("board", null, _ => { }, (_, json) =>
        {
            var change = JsonSerializer.Deserialize(json, WorkflowJson.Default.BoardChange)!;
            if (change.Seq == 1) source.F.Update("during-catchup");
            if (change.TaskKey == "during-catchup") caught.TrySetResult();
        });
        await using var mirror = new RemoteWorkflowMirror(new("Workbox Test", source.Address, "board-test"),
            desktop.Queries, desktop.Transitions, () => { });
        mirror.Reconnect();
        await caught.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(106, desktop.Queries.Applied("Workbox Test", CancellationToken.None));
        Assert.Equal(106, desktop.Page().Counts.Total);
        desktop.Topics.Unsubscribe(sub);
    }

    [Fact]
    public async Task SourceRepliesUseConfiguredIdentity()
    {
        await using var source = new BoardSocketTests.Host();
        await source.StartAsync();
        var creator = source.Sessions.Create("codex", "project");
        source.Tools.Update(creator.SessionId, source.F.Report(question: source.F.Ask()));
        await using var desktop = new BoardSocketTests.Host();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var mirror = new RemoteWorkflowMirror(new("Workbox Test", source.Address, "board-test"),
            desktop.F.Queries, desktop.F.Transitions, () => lost.TrySetResult());
        await desktop.StartAsync(mirror);
        var detail = await mirror.TaskAsync(new("Workbox Test", "task", null, null), CancellationToken.None);
        Assert.Equal("Workbox Test", detail.Task.MachineId);
        Assert.Equal("Workbox Test", Assert.Single(detail.Questions).MachineId);
        Assert.Equal("Workbox Test", Assert.Single(detail.Feed).MachineId);
        Assert.Equal("Workbox Test", detail.Feed[0].Task.MachineId);
        Assert.Equal("Workbox Test", detail.Feed[0].Questions[0].MachineId);
        var args = source.F.Answer() with { MachineId = "Workbox Test" };
        var accepted = await mirror.AnswerAsync(args, CancellationToken.None);
        Assert.Equal("Workbox Test", accepted.MachineId);
        Assert.Equal(args.AnswerKey, accepted.AnswerKey);
        Assert.Equal(args.Generation, accepted.Generation);
        Assert.Single(source.Rows.RowsAfter(creator.SessionId, 0), row => row.Kind == "user");
        using var socket = await desktop.ConnectAsync();
        await BoardSocketTests.Send(socket, """{"t":"call","id":1,"feature":"board","method":"task","args":{"machineId":"unknown","taskKey":"task","beforeSeq":null,"questionCursor":null}}""");
        Assert.Equal("unreachable", (await BoardSocketTests.Read(socket)).GetProperty("code").GetString());
        await source.StopAsync();
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var before = desktop.F.Queries.Applied("Workbox Test", CancellationToken.None);
        await Assert.ThrowsAsync<MachineUnreachable>(() => mirror.AnswerAsync(args, CancellationToken.None));
        Assert.Equal(before, desktop.F.Queries.Applied("Workbox Test", CancellationToken.None));
        Assert.Empty(desktop.F.Queries.Changes(new(0), CancellationToken.None).Events);
    }

    [Fact]
    public async Task CancelledSourceCallKeepsTheBoardConnection()
    {
        await using var source = new BoardSocketTests.Host();
        await source.StartAsync();
        var creator = source.Sessions.Create("codex", "project");
        // A running turn holds the answer on the source until the caller cancels it.
        source.Registry.For(creator.SessionId).Send("held");
        source.Tools.Update(creator.SessionId, source.F.Report(question: source.F.Ask()));
        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub = source.F.Topics.Subscribe("board", null, _ => { }, (_, _) => recorded.TrySetResult());
        using var desktop = new BoardQueryTests.Fixture();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var mirror = new RemoteWorkflowMirror(new("Workbox Test", source.Address, "board-test"),
            desktop.Queries, desktop.Transitions, () => lost.TrySetResult());
        var args = source.F.Answer() with { MachineId = "Workbox Test" };
        using var cancel = new CancellationTokenSource();
        var waiting = mirror.AnswerAsync(args, cancel.Token);
        await recorded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        // The same answer again queues behind the cancelled one on the source, so its reply follows the cancel's reply.
        Assert.Equal(args.AnswerKey, (await mirror.AnswerAsync(args, CancellationToken.None)).AnswerKey);
        Assert.False(lost.Task.IsCompleted);
        source.F.Topics.Unsubscribe(sub);
    }

    [Fact]
    public void RestartOfflineRetainsCardsAndRoutesToSource()
    {
        using var source = new BoardQueryTests.Fixture();
        using var file = new TempDatabase();
        var topics = new global::Assembly.Infrastructure.Topics.Topics();
        source.Update(question: source.Ask());
        var item = Assert.Single(source.Queries.Changes(new(0), CancellationToken.None).Events);
        using (var db = AppDatabase.Open(file.Path, source.Time, topics))
        {
            global::Assembly.Application.Features.Workflows.WorkflowSchema.Open(db);
            new global::Assembly.Application.Features.Workflows.WorkflowTransitions(db, source.Time).Apply(item, "Workbox Test");
        }
        using var reopened = AppDatabase.Open(file.Path, source.Time, topics);
        var queries = new global::Assembly.Application.Features.Workflows.WorkflowQueries(reopened);
        Assert.Equal("Workbox Test", Assert.Single(queries.Page(new(null, null, null), CancellationToken.None).Items).Task.MachineId);
        Assert.Equal(1, queries.Applied("Workbox Test", CancellationToken.None));
        // Routing and offline failures are exercised over the actual socket in SourceRepliesUseConfiguredIdentity.
    }

    [Fact]
    public async Task ReconnectWithoutWindowSubscriber()
    {
        await using var source = new BoardSocketTests.Host();
        await source.StartAsync();
        using var desktop = new BoardQueryTests.Fixture();
        var status = new MachineStatus(desktop.Topics, ["Workbox Test"]);
        var far = new FakeMachine("Workbox Test", source.Sessions);
        await using var work = new BackgroundWork(desktop.Time, TextWriter.Null);
        var clock = new BackendClock(desktop.Topics, desktop.Time, work);
        await using var machines = new MachinesFeature(new MachineSet(new FakeMachine(null, source.Sessions), far),
            status, clock.Start, desktop.Time);
        clock.Ticked += machines.Tick;
        await using var mirror = new RemoteWorkflowMirror(new("Workbox Test", source.Address, "board-test"),
            desktop.Queries, desktop.Transitions, () => status.Unreachable("Workbox Test", "Board connection closed"));
        var sub = desktop.Topics.Subscribe("machines", null, _ =>
        {
            clock.Start();
        }, (_, json) =>
        {
            var item = JsonSerializer.Deserialize(json, SessionsJson.Default.MachineItem)!;
            if (item.Name == mirror.Name && item.Reachable) mirror.Reconnect();
        });
        var unavailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        far.Probe = _ => { status.Unreachable("Workbox Test", "offline"); unavailable.TrySetResult(); return Task.CompletedTask; };
        desktop.Time.Advance(TimeSpan.FromSeconds(1));
        await unavailable.Task.WaitAsync(TimeSpan.FromSeconds(10));
        source.F.Update();
        var caught = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var board = desktop.Topics.Subscribe("board", null, _ => { }, (_, _) => caught.TrySetResult());
        far.Probe = _ => { status.Reachable("Workbox Test"); return Task.CompletedTask; };
        // Advance on the actual clock event, so PeriodicTimer never coalesces the test's ticks.
        TaskCompletionSource? tick = null;
        clock.Ticked += _ => tick?.TrySetResult();
        for (var i = 0; i < 15; i++)
        {
            tick = new(TaskCreationOptions.RunContinuationsAsynchronously);
            desktop.Time.Advance(TimeSpan.FromSeconds(1));
            await tick.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        await caught.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(desktop.Page().Items);
        desktop.Topics.Unsubscribe(board);
        desktop.Topics.Unsubscribe(sub);
    }
}
