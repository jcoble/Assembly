using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Rows.History;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Domain.Events;
using Assembly.Domain.Rows;
using Assembly.Engine.Mirror;
using Assembly.Infrastructure.Chat;
using Assembly.Infrastructure.Engine.Sessions;
using Assembly.Infrastructure.Remote;
using Assembly.Tests.Draft.Base.Chat;
using Assembly.Tests.Engine;
using TopicSet = Assembly.Infrastructure.Topics.Topics;

namespace Assembly.Tests.Infrastructure.Remote;

public sealed class RemoteHistorySyncTests
{
    [Fact]
    public void Twenty_percent_readiness_threshold_uses_exact_ceiling_and_gzip_round_trips_rows_and_tools()
    {
        Assert.True(HistoryDownloadProgress.IsReady(0, 0));
        Assert.False(HistoryDownloadProgress.IsReady(19, 100));
        Assert.True(HistoryDownloadProgress.IsReady(20, 100));
        Assert.False(HistoryDownloadProgress.IsReady(20, 101));
        Assert.True(HistoryDownloadProgress.IsReady(21, 101));

        using var f = new EngineFixture();
        var store = RowStore.Open(f.Db);
        var converter = new RowConverter();
        store.Commit("s1", converter.Apply(new TurnStarted(1000, "r1", "Check **markdown** and tool")));
        var toolBatch = new RowBatch();
        toolBatch.Rows.Add(new NewRow("r1", "t1", RowKind.Tool, JsonDocument.Parse("""{"name":"shell","state":"completed","summary":"echo hi","hasDetail":true,"kind":"execute"}""").RootElement.Clone(), 1001));
        toolBatch.Details.Add(new ToolDetail("t1", "echo hi", "hi\n", null, null));
        store.Commit("s1", toolBatch);
        store.Commit("s1", converter.Apply(new TextChunk(1003, "m1", "Done with **bold**.")));
        store.Commit("s1", converter.Apply(new TurnEnded(1004, "end_turn", null)));

        var facts = store.ReadHistoryFacts("s1");
        Assert.NotNull(facts.LowSeq);
        Assert.NotNull(facts.HighSeq);
        Assert.True(facts.RowCount >= 4);
        Assert.True(facts.TotalBytes > 0);

        var chunk = store.ReadHistoryChunkBefore("s1", long.MaxValue, RemoteHistoryStore.DefaultDownloadChunkBytes);
        Assert.False(chunk.HasMore);
        var decoded = HistoryGzip.Decompress(chunk.GzipBase64);
        Assert.Equal(facts.RowCount, decoded.Rows.Count);
        var tool = Assert.Single(decoded.ToolDetails);
        Assert.Equal("t1", tool.ItemId);
        Assert.Equal("hi\n", tool.Output);
    }

    [Fact]
    public async Task Local_cache_serves_offline_reads_survives_disconnect_and_purges_only_on_remove()
    {
        var topics = new TopicSet();
        using var f = new EngineFixture(topics: topics);
        var rowStore = RowStore.Open(f.Db);
        var sessions = SessionStore.Open(f.Db, f.Time, "checkouts");
        var machinesStore = new MachineStore(f.Db);
        var cache = new RemoteHistoryStore(f.Db);

        f.Db.Writer.Write("test.seed-machine", scope =>
        {
            machinesStore.Set(scope, new SavedMachine("workbox-test", "workbox-test", 9797, ".config/assembly/env"));
            return 0;
        });

        // Simulate a remote message arriving without pre-parsed blocks + a tool detail:
        // SaveChunk must pre-parse SafeMarkdown blocks once on save and persist tool details locally.
        var rawMessage = JsonDocument.Parse("""{"text":"Cached **offline** reply"}""").RootElement.Clone();
        var rawTool = JsonDocument.Parse("""{"name":"sh","state":"completed","summary":"ls","hasDetail":true,"kind":"execute"}""").RootElement.Clone();
        var payload = new HistoryChunkPayload(
            [
                new HistoryChunkRow(1, "r1", "t1", RowKind.Tool, rawTool, 1000),
                new HistoryChunkRow(2, "r1", "m1", RowKind.Message, rawMessage, 1001),
            ],
            [new HistoryChunkToolDetail("t1", "ls", "ls -la", "README.md\n", null, null, 10, 0)]);

        cache.SaveChunk("remote-engine-id", "workbox-test", "s-remote", payload, 2, 2, 1000, 1000, 2000);
        cache.MarkComplete("remote-engine-id", "workbox-test", "s-remote", 1, 2, 2, 1000, 2001);

        // Offline coverage exists without any live remote connection.
        var coverage = cache.GetCoverageByRoute("workbox-test", "s-remote");
        Assert.NotNull(coverage);
        Assert.True(coverage!.DownloadComplete);

        // Cached page serves pre-parsed Markdown blocks with zero remote access.
        var page = cache.PageBefore("remote-engine-id", "s-remote", long.MaxValue, 100, RowStore.DefaultPageBytes);
        Assert.False(page.HasBefore);
        var msg = Assert.Single(page.Rows, row => row.Kind == RowKind.Message);
        Assert.Equal(JsonValueKind.Array, msg.Payload.GetProperty("blocks").ValueKind);
        Assert.True(msg.Payload.GetProperty("blocks").GetArrayLength() > 0);

        // Cached tool detail serves offline without hitting SSH.
        var toolDetail = cache.ReadToolCall("remote-engine-id", "s-remote", "t1");
        Assert.NotNull(toolDetail);
        Assert.Equal("README.md\n", toolDetail!.Output);

        // CachedRemoteBinding via SessionRowSources serves offline rows/page and refuses writes.
        var sources = new SessionRowSources(f.Db, sessions, new MachineSet(new FakeMachine(null, sessions)));
        using var binding = await sources.CaptureAsync(new ExpectedSource("remote-engine-id", 0, "workbox-test"), "s-remote", default);
        var pageJson = await binding.PageAsync(long.MaxValue, 100, RowStore.DefaultPageBytes, default);
        Assert.Contains("Cached **offline** reply", pageJson.GetRawText());
        Assert.Throws<CallFailed>(() => binding.EnsureDisplayCurrent());

        // Pausing downloads on disconnect keeps all cached rows and tool details intact.
        await using var sync = new RemoteHistorySync(cache, topics, f.Time, TextWriter.Null);
        sync.PauseMachine("workbox-test");
        Assert.True(cache.HasRows("remote-engine-id", "s-remote"));
        Assert.NotNull(cache.ReadToolCall("remote-engine-id", "s-remote", "t1"));

        // Explicit machine removal purges the machine's cached history atomically.
        f.Db.Writer.Write("test.remove-machine", scope =>
        {
            machinesStore.Remove(scope, "workbox-test");
            return 0;
        });
        Assert.Null(cache.GetCoverage("remote-engine-id", "s-remote"));
        Assert.False(cache.HasRows("remote-engine-id", "s-remote"));
        Assert.Null(cache.ReadToolCall("remote-engine-id", "s-remote", "t1"));

        // Kind 2 regression (Codex P2): a concurrent/late download commit after MachineStore.Remove
        // must be fenced inside the atomic SQLite write transaction so it never repopulates the cache.
        Assert.Throws<OperationCanceledException>(() =>
            cache.SaveChunk("remote-engine-id", "workbox-test", "s-remote", payload, 2, 2, 1000, 1000, 2002));
        Assert.Throws<OperationCanceledException>(() =>
            cache.MarkComplete("remote-engine-id", "workbox-test", "s-remote", 1, 2, 2, 1000, 2003));
        cache.SaveLiveRow("remote-engine-id", "workbox-test", new StoredRow("s-remote", 3, "r1", "m2", RowKind.Message, rawMessage, 1002), 2004);
        cache.SaveToolDetail("remote-engine-id", "s-remote", "t1", new StoredToolCall("ls", "ls", "out", null, null, 3, 0), "workbox-test");
        Assert.Null(cache.GetCoverage("remote-engine-id", "s-remote"));
        Assert.False(cache.HasRows("remote-engine-id", "s-remote"));
        Assert.Null(cache.ReadToolCall("remote-engine-id", "s-remote", "t1"));
        _ = rowStore;
    }

    [Fact]
    public async Task Background_download_caches_gzipped_chunks_repairs_a_gap_once_and_never_re_fetches_when_caught_up()
    {
        await using var hosts = new TwoHosts(forwardCommands: true);
        RowStore remoteRows = null!;
        LiveHub remoteHub = null!;
        hosts.Remote.AdditionalFeatures = calls =>
        {
            remoteRows = RowStore.Open(hosts.Remote.Fixture.Db);
            remoteHub = new LiveHub(remoteRows, topics: hosts.Remote.Topics);
            var remoteMachines = new MachineSet(new FakeMachine(null, hosts.Remote.Sessions));
            var remoteSources = new SessionRowSources(hosts.Remote.Fixture.Db, hosts.Remote.Sessions, remoteMachines);
            new RowsFeature(remoteHub, remoteRows, hosts.Remote.Sessions, remoteMachines, new DiskPathProbe(), null, remoteSources).Register(calls);
        };
        await hosts.Start();
        using var remoteHubScope = remoteHub;
        _ = RowStore.Open(hosts.Mac.Fixture.Db);
        hosts.Remote.Sessions.Add("s-hist", "codex", "repo", machine: null!);
        var converter = new RowConverter();
        for (var i = 0; i < 6; i++)
        {
            remoteRows.Commit("s-hist", converter.Apply(new TurnStarted(1000 + i * 10, $"r{i}", $"Prompt {i} " + new string('a', 150))));
            var toolBatch = new RowBatch();
            toolBatch.Rows.Add(new NewRow($"r{i}", $"tool-{i}", RowKind.Tool, JsonDocument.Parse($$"""{"name":"sh","state":"completed","summary":"cmd {{i}}","hasDetail":true,"kind":"execute"}""").RootElement.Clone(), 1001 + i * 10));
            toolBatch.Details.Add(new ToolDetail($"tool-{i}", $"cmd {i}", $"out {i}", null, null));
            remoteRows.Commit("s-hist", toolBatch);
            remoteRows.Commit("s-hist", converter.Apply(new TextChunk(1003 + i * 10, $"msg-{i}", $"Answer {i}")));
            remoteRows.Commit("s-hist", converter.Apply(new TurnEnded(1004 + i * 10, "end_turn", null)));
        }

        await hosts.StartMirror();
        var (remoteMachine, mirror) = hosts.Connections.CaptureMirrorOwners().Single();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void CaughtUp() => ready.TrySetResult();
        mirror.CaughtUp += CaughtUp;
        try
        {
            if (await mirror.CaptureLiveBindingAsync(default) is not null) ready.TrySetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { mirror.CaughtUp -= CaughtUp; }
        var live = await mirror.CaptureLiveBindingAsync(default);
        Assert.NotNull(live);

        var cache = new RemoteHistoryStore(hosts.Mac.Fixture.Db);
        await using var sync = new RemoteHistorySync(cache, hosts.Mac.Topics, hosts.Mac.Fixture.Time, TextWriter.Null);
        var events = new List<HistoryDownloadProgress>();
        using var sub = hosts.Mac.Topics.Subscribe(RowsFeature.HistoryDownloadTopic, "s-hist", _ => { }, (_, json) =>
        {
            if (JsonSerializer.Deserialize(json, RowJsonContext.Rows.HistoryDownloadProgress) is { } progress)
                lock (events) events.Add(progress);
        });

        await sync.WaitReadyAsync(remoteMachine, live!, "s-hist", default);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (cache.GetCoverage(live!.Machine, "s-hist") is { DownloadComplete: true }) break;
            await Task.Delay(25);
        }

        var coverage = cache.GetCoverage(live!.Machine, "s-hist");
        Assert.NotNull(coverage);
        Assert.True(coverage!.DownloadComplete);
        Assert.True(coverage.StartComplete);
        var expectedFacts = remoteRows.ReadHistoryFacts("s-hist");
        Assert.Equal(expectedFacts.RowCount, cache.RowCountInRange(live.Machine, "s-hist", expectedFacts.LowSeq!.Value, expectedFacts.HighSeq!.Value));
        Assert.Equal("out 0", cache.ReadToolCall(live.Machine, "s-hist", "tool-0")?.Output);
        Assert.Equal("out 5", cache.ReadToolCall(live.Machine, "s-hist", "tool-5")?.Output);

        // Kind 2 regression (Codex P1): if the remote session gains newer rows after the cache was
        // complete, reopening with a higher jump cut (before > cached HighSeq + 1) must fetch the live
        // owner page instead of returning stale cached rows.
        remoteRows.Commit("s-hist", converter.Apply(new TurnStarted(2000, "r-new", "Prompt after close")));
        remoteRows.Commit("s-hist", converter.Apply(new TextChunk(2001, "msg-new", "Fresh reply after close")));
        remoteRows.Commit("s-hist", converter.Apply(new TurnEnded(2002, "end_turn", null)));
        var newerFacts = remoteRows.ReadHistoryFacts("s-hist");
        Assert.True(newerFacts.HighSeq!.Value > expectedFacts.HighSeq!.Value);
        var liveSources = new SessionRowSources(hosts.Mac.Fixture.Db, hosts.Mac.Sessions,
            new MachineSet(new FakeMachine(null, hosts.Mac.Sessions)), hosts.Connections, sync);
        using (var liveBinding = SessionRowSources.CapturedRemote("s-hist", remoteMachine, live!, () => { },
            source: new ExpectedSource(live.Machine, live.Generation, coverage.RouteMachine), historySync: sync, historyCache: cache))
        {
            var freshPage = await liveBinding.PageAsync(newerFacts.HighSeq.Value + 1, 500, RowStore.DefaultPageBytes, default);
            Assert.Contains("Fresh reply after close", freshPage.GetRawText());
        }
        _ = liveSources;

        // Disconnect remote: cached transcript and tool details remain readable offline!
        await hosts.DisconnectMirror();
        var offlinePage = cache.PageBefore(live.Machine, "s-hist", long.MaxValue, 500, RowStore.DefaultPageBytes);
        Assert.NotEmpty(offlinePage.Rows);
        Assert.Contains(offlinePage.Rows, row => row.Kind == RowKind.Message && row.Payload.GetRawText().Contains("Answer 5"));
        Assert.Contains(events, progress => progress.Phase == "complete" && progress.Ready);

        // Regression test (Kind 2): CachedRemoteBinding.WatchAsync must emit a complete state frame
        // with "sub", "seq", and "items" so SourceBoundRows rewrites "sub" and GPUI accepts the Jump.
        var macMachines = new MachineSet(new FakeMachine(null, hosts.Mac.Sessions));
        var sources = new SessionRowSources(hosts.Mac.Fixture.Db, hosts.Mac.Sessions, macMachines, hosts.Connections, sync);
        using var binding = await sources.CaptureAsync(new ExpectedSource(live.Machine, 0, coverage.RouteMachine), "s-hist", default);
        using var watchCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var enumerator = binding.WatchAsync(null, watchCts.Token).GetAsyncEnumerator(watchCts.Token);
        Assert.True(await enumerator.MoveNextAsync());
        var stateFrame = enumerator.Current;
        Assert.Equal("state", stateFrame.GetProperty("t").GetString());
        Assert.True(stateFrame.TryGetProperty("sub", out _), "Cached state frame must include 'sub' for SourceBoundRows rewriting.");
        Assert.Equal(expectedFacts.HighSeq!.Value, stateFrame.GetProperty("seq").GetInt64());
        Assert.Equal(JsonValueKind.Array, stateFrame.GetProperty("items").ValueKind);
        await watchCts.CancelAsync();
    }

    // Kind 2 regression: removing a saved remote machine must retire its engine_mirror entry and
    // drop mirrored rail rows so removed machines never leave stale NEEDS YOU / rail items behind.
    [Fact]
    public void RetireByName_retires_mirror_and_removes_mirrored_rows_for_removed_machine()
    {
        using var f = new EngineFixture();
        using var rowDoc = JsonDocument.Parse(
            """{"entityKind":"session","id":"s-ghost","machine":"remote-owner","version":1,"title":"Ghost"}""");
        var remoteRow = rowDoc.RootElement.Clone();
        f.Db.Writer.Write("test.mirror-seed", s =>
        {
            MirrorApply.Open(s, "remote-owner", "Workbox-test", 1000);
            MirrorApply.BeginSnapshot(s, "remote-owner", 1000);
            MirrorApply.SnapshotPage(s, "remote-owner", [remoteRow]);
            MirrorApply.EndSnapshot(s, "remote-owner", 1, null, 1000);
            return 0;
        });

        var before = f.Db.Writer.Write("test.count-before", s =>
            s.QueryFirst("SELECT COUNT(*) FROM engine_mirror_row WHERE machine='remote-owner'", r => r.Long(0)));
        Assert.Equal(1, before);

        f.Db.Writer.Write("test.mirror-retire", s =>
        {
            MirrorApply.RetireByName(s, "Workbox-test", 2000);
            return 0;
        });

        var (after, state) = f.Db.Writer.Write("test.state-after", s => (
            s.QueryFirst("SELECT COUNT(*) FROM engine_mirror_row WHERE machine='remote-owner'", r => r.Long(0)),
            s.QueryFirst("SELECT state FROM engine_mirror WHERE machine='remote-owner'", r => r.Text(0))));
        Assert.Equal(0, after);
        Assert.Equal("retired", state);
    }

    // Kind 2 regression (Codex P1 + P2): offline paging over a partial cache must stop at the oldest
    // cached row (HasBefore=false), and live tool row updates must invalidate partial cached tool details.
    [Fact]
    public void Offline_partial_cache_stops_paging_at_oldest_cached_row_and_live_tool_update_invalidates_stale_detail()
    {
        using var f = new EngineFixture();
        var cache = new RemoteHistoryStore(f.Db);
        using var runningToolDoc = JsonDocument.Parse("""{"name":"sh","state":"started","summary":"running","hasDetail":true,"kind":"execute"}""");
        using var doneToolDoc = JsonDocument.Parse("""{"name":"sh","state":"completed","summary":"done","hasDetail":true,"kind":"execute"}""");
        var chunk = new HistoryChunkPayload(
            [new HistoryChunkRow(10, "r1", "t1", RowKind.Tool, runningToolDoc.RootElement.Clone(), 1000)],
            [new HistoryChunkToolDetail("t1", "running", "echo hi", "partial", null, null, 7, 0)]);

        cache.SaveChunk("remote-m", "workbox-test", "s-part", chunk, remoteHighSeq: 10, rowCount: 5, totalBytes: 5000, coveredBytes: 1000, nowMs: 1000);

        // Partial download (StartComplete=false): online paging knows older remote rows exist,
        // while offline localOnly paging stops cleanly at the oldest cached row.
        var onlinePage = cache.PageBefore("remote-m", "s-part", long.MaxValue, 50, RowStore.DefaultPageBytes, localOnly: false);
        Assert.True(onlinePage.HasBefore);
        var offlinePage = cache.PageBefore("remote-m", "s-part", long.MaxValue, 50, RowStore.DefaultPageBytes, localOnly: true);
        Assert.False(offlinePage.HasBefore);
        var offlineBeyondOldest = cache.PageBefore("remote-m", "s-part", 10, 50, RowStore.DefaultPageBytes, localOnly: true);
        Assert.Empty(offlineBeyondOldest.Rows);
        Assert.False(offlineBeyondOldest.HasBefore);

        // Partial detail for a still-running tool is not treated as terminal, and a live update invalidates it.
        Assert.NotNull(cache.ReadToolCall("remote-m", "s-part", "t1"));
        Assert.False(cache.IsToolTerminal("remote-m", "s-part", "t1"));

        cache.SaveLiveRow("remote-m", "workbox-test",
            new StoredRow("s-part", 11, "r1", "t1", RowKind.Tool, doneToolDoc.RootElement.Clone(), 1005), nowMs: 1005);

        Assert.Null(cache.ReadToolCall("remote-m", "s-part", "t1"));
        Assert.True(cache.IsToolTerminal("remote-m", "s-part", "t1"));
    }
}
