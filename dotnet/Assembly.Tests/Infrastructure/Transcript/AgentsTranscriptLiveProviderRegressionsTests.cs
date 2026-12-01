using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Domain.Rows;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Transcript;
using Assembly.Tests.Draft.Base.Chat;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Http;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Infrastructure.Transcript;

/// <summary>
/// Kind 2 regression tests for live-provider sub-agent defects caught on real Claude Code and Codex sessions:
/// - Bug 2: normalizing <c>subagent:</c> and compound <c>&lt;parent&gt;:subagent:&lt;child&gt;</c> IDs
/// - Bug 3A: Claude <c>SubagentHandback</c> reply projection and <c>tool_use.input</c> detail extraction
/// - Bug 3B: Codex <c>custom_tool_call</c>, <c>source.subagent.thread_spawn</c> matching, and <c>&lt;environment_context&gt;</c> stripping
/// </summary>
public sealed class AgentsTranscriptLiveProviderRegressionsTests : IAsyncLifetime
{
    private readonly TempDatabase _db = new();
    private readonly FakeLauncher _launcher = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.FromUnixTimeMilliseconds(5_000_000));
    private readonly global::Assembly.Infrastructure.Topics.Topics _topics = new();
    private readonly DirectoryInfo _tempHome = Directory.CreateTempSubdirectory("assembly-subagent-regressions-");

    private AppDatabase _database = null!;
    private RowStore _store = null!;
    private LiveHub _hub = null!;
    private SessionStore _sessionStore = null!;
    private EngineRuntime _engine = null!;
    private AgentsTranscriptFeature _feature = null!;

    public Task InitializeAsync()
    {
        var claudeHome = Path.Combine(_tempHome.FullName, "claude-home");
        var codexHome = Path.Combine(_tempHome.FullName, "codex-home");
        Directory.CreateDirectory(claudeHome);
        Directory.CreateDirectory(codexHome);
        _launcher.Agents =
        [
            new("claude", "Claude Code", "claude-agent-acp", [], new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = claudeHome }, VendorFamily: "claude"),
            new("codex", "Codex", "codex-acp", [], new Dictionary<string, string> { ["CODEX_HOME"] = codexHome }, VendorFamily: "codex"),
        ];

        _database = AppDatabase.Open(_db.Path, _time, _topics);
        _store = RowStore.Open(_database);
        var summaries = SessionSummaries.Load(_store);
        _sessionStore = SessionStore.Open(_database, _time, "checkouts", summaries);
        _hub = new LiveHub(_store, topics: _topics, summaries: summaries, summaryChanged: _sessionStore.PublishSummary);
        _engine = EngineRuntime.Start(_database, _topics, _time, new SessionLimits(() => 5, () => 10));
        _feature = new AgentsTranscriptFeature(_database, _engine, _sessionStore, _launcher, null, _topics, _hub);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _feature.Dispose();
        await _engine.DisposeAsync();
        _hub.Dispose();
        _database.Dispose();
        _db.Dispose();
        if (_tempHome.Exists) _tempHome.Delete(recursive: true);
    }

    [Fact]
    public async Task Claude_native_subagent_discovers_jsonl_with_subagent_prefix_and_projects_SubagentHandback_and_tool_input()
    {
        const string parentId = "parent-claude-native";
        const string parentAcp = "0c4af3c9-7a79-4e7b-922e-66a8784bfe7d";
        const string nativeChildId = "a60b31c9474a669c0";
        const string rowItemId = "subagent:" + nativeChildId;

        SeedParent(parentId, "claude", parentAcp);
        CommitSubagentRow(parentId, rowItemId, new SubagentPayload(parentId, "Run pwd check", "general-purpose", "idle", "end_turn", null, false, null), 10_000);

        var subagentsDir = Path.Combine(_tempHome.FullName, "claude-home", "projects", "-tmp-repo", parentAcp, "subagents");
        Directory.CreateDirectory(subagentsDir);
        var childFile = Path.Combine(subagentsDir, $"agent-{nativeChildId}.jsonl");
        await File.WriteAllLinesAsync(childFile,
        [
            $$$"""{"type":"user","isSidechain":true,"sessionId":"{{{parentAcp}}}","timestamp":"2026-12-01T06:40:00Z","message":{"role":"user","content":"Run `pwd` using Bash and report SUBAGENT-LOCAL-CLAUDE-OK"}}""",
            $$$"""{"type":"user","isMeta":true,"isSidechain":true,"sessionId":"{{{parentAcp}}}","timestamp":"2026-12-01T06:40:01Z","message":{"role":"user","content":"<system-reminder>Deliver via SubagentHandback</system-reminder>"}}""",
            $$$"""{"type":"assistant","isSidechain":true,"sessionId":"{{{parentAcp}}}","timestamp":"2026-12-01T06:40:02Z","message":{"model":"claude-sonnet-5-5","role":"assistant","content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"pwd","description":"Print working directory"}}]}}""",
            $$$"""{"type":"assistant","isSidechain":true,"sessionId":"{{{parentAcp}}}","timestamp":"2026-12-01T06:40:04Z","message":{"model":"claude-sonnet-5-5","role":"assistant","content":[{"type":"tool_use","id":"t2","name":"SubagentHandback","input":{"message":"pwd output: /tmp/repo\n\nSUBAGENT-LOCAL-CLAUDE-OK"}}]}}"""
        ]);

        var ownerCall = new CallContext(CancellationToken.None, "conn-1", Peer: new OwnerPeer());
        foreach (var requestedId in new[] { nativeChildId, rowItemId })
        {
            var snap = await _feature.ReadChildTranscriptAsync(new ReadChildTranscriptArgs(parentId, requestedId), ownerCall);
            Assert.Equal("provider_transcript", snap.Source);
            Assert.Contains(snap.Entries, e => e.Role == "user" && e.Text.Contains("Run `pwd`", StringComparison.Ordinal));
            var bash = Assert.Single(snap.Entries, e => e.Role == "tool");
            Assert.Equal("Bash", bash.ToolName);
            Assert.Equal("pwd", bash.Command);
            Assert.Contains("pwd", bash.Text, StringComparison.Ordinal);
            var reply = Assert.Single(snap.Entries, e => e.Role == "assistant");
            Assert.Contains("SUBAGENT-LOCAL-CLAUDE-OK", reply.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(snap.Entries, e => e.ToolName == "SubagentHandback");
        }
    }

    [Fact]
    public async Task Codex_native_subagent_normalizes_compound_id_parses_custom_tool_call_and_strips_environment_context()
    {
        const string parentId = "parent-codex-native";
        const string parentAcp = "01a23061-738b-7e53-bf73-4ce45c5dd48d";
        const string childThreadId = "01a23061-895b-7670-b1ad-aa5477e336f5";
        var rowItemId = $"subagent:{parentAcp}:subagent:{childThreadId}";

        SeedParent(parentId, "codex", parentAcp);
        CommitSubagentRow(parentId, rowItemId, new SubagentPayload(parentId, "", null, "unknown", null, null, false, null), 20_000);

        var rolloutDir = Path.Combine(_tempHome.FullName, "codex-home", "sessions", "2026", "12", "01");
        Directory.CreateDirectory(rolloutDir);
        var childFile = Path.Combine(rolloutDir, $"rollout-2026-12-01T06-53-48-{childThreadId}.jsonl");
        await File.WriteAllLinesAsync(childFile,
        [
            "{\"type\":\"session_meta\",\"timestamp\":\"2026-12-01T06:53:48Z\",\"payload\":{\"id\":\"" + childThreadId + "\",\"source\":{\"subagent\":{\"thread_spawn\":{\"parent_thread_id\":\"" + parentAcp + "\",\"agent_role\":\"worker\"}}}}}",
            """{"type":"response_item","timestamp":"2026-12-01T06:53:49Z","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"# AGENTS.md instructions\n\nLots of boilerplate"},{"type":"input_text","text":"<environment_context>\n  <cwd>/tmp/repo</cwd>\n</environment_context>"}]}}""",
            """{"type":"response_item","timestamp":"2026-12-01T06:53:50Z","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"<environment_context>\n  <cwd>/tmp/repo</cwd>\n</environment_context>\nCheck git status and reply CODEX-SUBAGENT-OK"}]}}""",
            """{"type":"response_item","timestamp":"2026-12-01T06:53:51Z","payload":{"type":"custom_tool_call","call_id":"call_1","name":"exec_command","input":"{\"cmd\":\"git status --short\"}"}}""",
            """{"type":"response_item","timestamp":"2026-12-01T06:53:52Z","payload":{"type":"custom_tool_call_output","call_id":"call_1","output":"M file.cs"}}""",
            """{"type":"response_item","timestamp":"2026-12-01T06:53:53Z","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Clean tree: CODEX-SUBAGENT-OK"}]}}"""
        ]);

        var ownerCall = new CallContext(CancellationToken.None, "conn-1", Peer: new OwnerPeer());
        foreach (var requestedId in new[] { childThreadId, rowItemId })
        {
            var snap = await _feature.ReadChildTranscriptAsync(new ReadChildTranscriptArgs(parentId, requestedId), ownerCall);
            Assert.Equal("provider_transcript", snap.Source);
            var prompt = Assert.Single(snap.Entries, e => e.Role == "user");
            Assert.Equal("Check git status and reply CODEX-SUBAGENT-OK", prompt.Text);
            Assert.DoesNotContain(snap.Entries, e => e.Text.Contains("<environment_context>", StringComparison.Ordinal));
            Assert.DoesNotContain(snap.Entries, e => e.Text.Contains("AGENTS.md", StringComparison.Ordinal));
            var tool = Assert.Single(snap.Entries, e => e.Role == "tool");
            Assert.Equal("exec_command", tool.ToolName);
            Assert.Equal("git status --short", tool.Command);
            var reply = Assert.Single(snap.Entries, e => e.Role == "assistant");
            Assert.Equal("Clean tree: CODEX-SUBAGENT-OK", reply.Text);
        }
    }

    [Fact]
    public async Task ListSubagents_returns_native_subagents_preserves_prior_idle_over_unknown_and_publishes_live_topics()
    {
        const string parentId = "parent-list-native";
        const string codexParentAcp = "01a23061-738b-7e53-bf73-4ce45c5dd48d";
        const string codexChildId = "01a23061-895b-7670-b1ad-aa5477e336f5";
        var codexItemId = $"subagent:{codexParentAcp}:subagent:{codexChildId}";
        SeedParent(parentId, "codex", codexParentAcp);

        var parentNotices = new List<SessionSubagentsUpdate>();
        var childNotices = new List<ChildTranscriptUpdate>();
        using var parentSub = _topics.Subscribe(
            AgentsTranscriptFeature.SubagentsTopic,
            parentId,
            _ => { },
            (_, json) =>
            {
                if (JsonSerializer.Deserialize(json, AgentsTranscriptJson.Default.SessionSubagentsUpdate) is { } u)
                    parentNotices.Add(u);
            });
        using var childSub = _topics.Subscribe(
            AgentsTranscriptFeature.ChildTranscriptTopic,
            codexChildId,
            _ => { },
            (_, json) =>
            {
                if (JsonSerializer.Deserialize(json, AgentsTranscriptJson.Default.ChildTranscriptUpdate) is { } u)
                    childNotices.Add(u);
            });

        // 1. Native Codex sub-agent lifecycle: running -> idle(end_turn) -> unknown (plus an excluded helper card).
        CommitSubagentRow(parentId, codexItemId, new SubagentPayload(parentId, "Inspect tree", "worker", "running", null, null, false, null), 10_000);
        CommitSubagentRow(parentId, codexItemId, new SubagentPayload(parentId, "Inspect tree", "worker", "idle", "end_turn", null, false, null), 11_000);
        CommitSubagentRow(parentId, codexItemId, new SubagentPayload(parentId, "", null, "unknown", null, null, false, null), 12_000);
        CommitSubagentRow(parentId, "subagent:helper-1", new SubagentPayload("helper-1", "MCP Helper", null, "running", null, null, false, null, Helper: true), 13_000);

        // Both agents-subagents (parent) and agents-childTranscript (normalized child ID) must receive pushes.
        Assert.Equal(4, parentNotices.Count);
        Assert.Equal(3, childNotices.Count);
        Assert.All(childNotices, u => Assert.Equal(codexChildId, u.ChildId));

        var ownerCall = new CallContext(CancellationToken.None, "conn-1", Peer: new OwnerPeer());
        var listed = await _feature.ListSubagentsAsync(new ListSubagentsArgs(parentId), ownerCall);

        var item = Assert.Single(listed.Subagents);
        Assert.Equal(codexChildId, item.ChildId);
        Assert.Equal(codexItemId, item.ItemId);
        Assert.Equal("Inspect tree", item.Title);
        Assert.Equal("worker", item.Description);
        Assert.Equal("idle", item.State);
        Assert.Equal("end_turn", item.StopReason);
        Assert.Equal("codex", item.Provider);
    }

    [Fact]
    public async Task ReadChildTranscript_recovers_prior_idle_state_and_title_when_codex_clears_subagent_to_unknown()
    {
        const string parentId = "parent-codex-recover-state";
        const string codexParentAcp = "01a23061-738b-7e53-bf73-4ce45c5dd48d";
        const string codexChildId = "01a23061-9999-7670-b1ad-aa5477e336f5";
        var codexItemId = $"subagent:{codexParentAcp}:subagent:{codexChildId}";
        SeedParent(parentId, "codex", codexParentAcp);

        CommitSubagentRow(parentId, codexItemId, new SubagentPayload(parentId, "Verify repo", "worker", "running", null, null, false, null), 10_000);
        CommitSubagentRow(parentId, codexItemId, new SubagentPayload(parentId, "Verify repo", "worker", "idle", "end_turn", null, false, null), 11_000);
        CommitSubagentRow(parentId, codexItemId, new SubagentPayload(parentId, "", null, "unknown", null, null, false, null), 12_000);

        var ownerCall = new CallContext(CancellationToken.None, "conn-1", Peer: new OwnerPeer());
        var snap = await _feature.ReadChildTranscriptAsync(new ReadChildTranscriptArgs(parentId, codexChildId), ownerCall);

        Assert.Equal("idle", snap.State);
        Assert.Equal("Verify repo", snap.Title);
        Assert.Equal("subagent_summary", snap.Source);
        Assert.Contains(snap.Entries, e => e.Role == "status" && e.Text == "worker");
    }

    [Fact]
    public async Task ReadChildTranscript_falls_back_to_cached_remote_rows_when_active_remote_socket_is_lost()
    {
        const string routeName = "workbox-test";
        const string remoteEngineId = "remote-engine-uuid-1";
        const string parentId = "remote-parent-offline";
        const string childId = "remote-helper-offline";

        var machines = new MachineSet(new FakeMachine(null, _sessionStore));
        var status = new MachineStatus(_topics, []);
        var machineStore = new MachineStore(_database);
        await using var machinesFeature = new MachinesFeature(machines, status, () => { }, _time);
        await using var connections = new RemoteConnections(
            machineStore, _database.Writer, machines, status, _hub, _sessionStore, _topics, TextWriter.Null,
            machinesFeature,
            open: (_, _) => Task.FromResult<(RemoteConfig, IAsyncDisposable?)>(
                (new("ssh-workbox-test", new Uri("http://127.0.0.1:1"), "token"), null)));
        connections.Start(new(routeName, "ssh-workbox-test"));
        await connections.ReadyAsync(routeName);
        Assert.NotNull(connections.ByName(routeName)); // Connected entry exists, but its WebSocket is closed.

        _database.Writer.Write("test.seed_remote_cache", scope =>
        {
            var userJson = JsonSerializer.Serialize(new UserPayload("Remote prompt cached"), RowJsonContext.Rows.UserPayload);
            var replyJson = JsonSerializer.Serialize(new MessagePayload([], "Cached remote assistant reply"), RowJsonContext.Rows.MessagePayload);
            scope.Execute("""
                INSERT INTO session_info(session_id, agent, repo_url, title, machine, created_at, updated_at, parent_session_id, helper, working_folder)
                VALUES ($parent, 'claude', '/repo', 'Remote Parent', $route, 1000, 1000, NULL, 0, '/repo'),
                       ($child, 'claude', '/repo', 'Remote Helper', $route, 1000, 2000, $parent, 1, '/repo');
                INSERT INTO remote_history(machine, route_machine, session_id, low_seq, high_seq, remote_high_seq, row_count, total_bytes, covered_bytes, start_complete, download_complete, updated_at)
                VALUES ($machine, $route, $child, 1, 2, 2, 2, 200, 200, 1, 1, 2000);
                INSERT INTO remote_rows(machine, session_id, seq, run_id, item_id, kind, payload, created_at)
                VALUES ($machine, $child, 1, 'r1', NULL, 'user', $user, 1500),
                       ($machine, $child, 2, 'r1', 'm1', 'message', $reply, 1800);
                """,
                new SqlArg("$parent", parentId),
                new("$child", childId),
                new("$route", routeName),
                new("$machine", remoteEngineId),
                new("$user", userJson),
                new("$reply", replyJson));
            return 0;
        });

        using var featureWithRemote = new AgentsTranscriptFeature(_database, _engine, _sessionStore, _launcher, connections, _topics, _hub);
        var ownerCall = new CallContext(CancellationToken.None, "conn-1", Peer: new OwnerPeer());
        var snap = await featureWithRemote.ReadChildTranscriptAsync(
            new ReadChildTranscriptArgs(parentId, childId, Machine: routeName), ownerCall);

        Assert.Equal("session_rows", snap.Source);
        Assert.Equal(2, snap.Entries.Count);
        Assert.Equal("Remote prompt cached", snap.Entries[0].Text);
        Assert.Equal("Cached remote assistant reply", snap.Entries[1].Text);
    }

    [Fact]
    public async Task Remote_topic_bridge_forwards_live_updates_emits_attach_sync_and_cancels_on_unsubscribe()
    {
        var remoteFrames = Channel.CreateUnbounded<JsonElement>();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? observedMachine = null;
        string? observedTopic = null;
        string? observedKey = null;

        async IAsyncEnumerable<JsonElement> FakeRemoteTopic(
            string machine, string topic, string key, [EnumeratorCancellation] CancellationToken ct)
        {
            observedMachine = machine;
            observedTopic = topic;
            observedKey = key;
            using var reg = ct.Register(() => cancelled.TrySetResult());
            await foreach (var frame in remoteFrames.Reader.ReadAllAsync(ct))
                yield return frame;
        }

        using var bridgedFeature = new AgentsTranscriptFeature(
            _database, _engine, _sessionStore, _launcher, connections: null, topics: _topics, hub: _hub, openRemoteTopic: FakeRemoteTopic);

        var received = new List<ChildTranscriptUpdate>();
        var gotAttach = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotChange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        const string localKey = "workbox-test::remote-helper-live";
        var ownerCall = new CallContext(CancellationToken.None, "conn-1", Peer: new OwnerPeer());

        // Simulate SocketDispatcher registering topic + subscribing with machine-scoped key.
        using var sub = _topics.Subscribe(
            AgentsTranscriptFeature.ChildTranscriptTopic,
            localKey,
            _ => bridgedFeature.OnTopicSubscribed(AgentsTranscriptFeature.ChildTranscriptTopic, localKey, ownerCall),
            (_, json) =>
            {
                if (JsonSerializer.Deserialize(json, AgentsTranscriptJson.Default.ChildTranscriptUpdate) is { } update)
                {
                    received.Add(update);
                    if (update.LatestSeq == 0) gotAttach.TrySetResult();
                    if (update.LatestSeq == 42) gotChange.TrySetResult();
                }
            });

        // 1. Remote "state" frame emits a post-attach sync invalidation so early turns aren't missed.
        remoteFrames.Writer.TryWrite(JsonDocument.Parse("""{"t":"state","sub":1,"items":[]}""").RootElement.Clone());
        await gotAttach.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(("workbox-test", AgentsTranscriptFeature.ChildTranscriptTopic, "remote-helper-live"),
            (observedMachine, observedTopic, observedKey));

        // 2. Remote "change" frame forwards straight to the desktop subscriber.
        remoteFrames.Writer.TryWrite(JsonDocument.Parse("""{"t":"change","sub":1,"key":"remote-helper-live","item":{"childId":"remote-helper-live","latestSeq":42,"updatedAtMs":9999}}""").RootElement.Clone());
        await gotChange.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(received, u => u.ChildId == "remote-helper-live" && u.LatestSeq == 42 && u.UpdatedAtMs == 9999);

        // 3. Unsubscribing immediately cancels the remote stream.
        sub.Dispose();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Remote_topic_bridge_reattaches_after_disconnect_when_remote_reconnects_while_subscriber_remains()
    {
        var attempt = 0;
        var secondAttemptFrames = Channel.CreateUnbounded<JsonElement>();
        var firstAttached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reattached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotAfterReconnect = new TaskCompletionSource<ChildTranscriptUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<JsonElement> FlakyRemoteTopic(
            string machine, string topic, string key, [EnumeratorCancellation] CancellationToken ct)
        {
            var current = Interlocked.Increment(ref attempt);
            if (current == 1)
            {
                yield return JsonDocument.Parse("""{"t":"state","sub":1,"items":[]}""").RootElement.Clone();
                firstAttached.TrySetResult();
                throw new MachineUnreachable(machine, "transient socket loss");
            }

            reattached.TrySetResult();
            try
            {
                await foreach (var frame in secondAttemptFrames.Reader.ReadAllAsync(ct))
                    yield return frame;
            }
            finally
            {
                if (ct.IsCancellationRequested) secondCancelled.TrySetResult();
            }
        }

        using var bridgedFeature = new AgentsTranscriptFeature(
            _database, _engine, _sessionStore, _launcher, connections: null, topics: _topics, hub: _hub, openRemoteTopic: FlakyRemoteTopic);

        const string localKey = "workbox-test::remote-helper-reconnect";
        var ownerCall = new CallContext(CancellationToken.None, "conn-1", Peer: new OwnerPeer());
        var sub = _topics.Subscribe(
            AgentsTranscriptFeature.ChildTranscriptTopic,
            localKey,
            _ => bridgedFeature.OnTopicSubscribed(AgentsTranscriptFeature.ChildTranscriptTopic, localKey, ownerCall),
            (_, json) =>
            {
                if (JsonSerializer.Deserialize(json, AgentsTranscriptJson.Default.ChildTranscriptUpdate) is { LatestSeq: 77 } update)
                    gotAfterReconnect.TrySetResult(update);
            });

        try
        {
            await firstAttached.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Simulate remote mirror catching up after reconnect while the local subscriber is still active.
            _topics.Publish("__engine_mirrored", "remote-engine-uuid", """{"through":2,"reset":true}""");

            await reattached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            secondAttemptFrames.Writer.TryWrite(JsonDocument.Parse("""{"t":"state","sub":2,"items":[]}""").RootElement.Clone());
            secondAttemptFrames.Writer.TryWrite(JsonDocument.Parse("""{"t":"change","sub":2,"key":"remote-helper-reconnect","item":{"childId":"remote-helper-reconnect","latestSeq":77,"updatedAtMs":12345}}""").RootElement.Clone());

            var delivered = await gotAfterReconnect.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("remote-helper-reconnect", delivered.ChildId);
            Assert.Equal(77, delivered.LatestSeq);
        }
        finally
        {
            sub.Dispose();
        }

        await secondCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Once the last local subscriber leaves, subsequent mirror notifications must NOT reattach.
        _topics.Publish("__engine_mirrored", "remote-engine-uuid", """{"through":3,"reset":false}""");
        Assert.Equal(2, Volatile.Read(ref attempt));
    }

    private void SeedParent(string parentId, string agent, string acpSessionId)
    {
        _database.Writer.Write("test.seed_parent", scope =>
        {
            scope.Execute("""
                INSERT INTO sessions(session_id, next_seq) VALUES ($parent, 1) ON CONFLICT DO NOTHING;
                INSERT INTO session_info(session_id, agent, repo_url, title, acp_session_id, created_at, updated_at, parent_session_id, helper, working_folder)
                VALUES ($parent, $agent, '/repo', 'Parent', $acp, 1000, 1000, NULL, 0, '/repo');
                """,
                new SqlArg("$parent", parentId),
                new("$agent", agent),
                new("$acp", acpSessionId));
            return 0;
        });
    }

    private void CommitSubagentRow(string parentId, string itemId, SubagentPayload payload, long atMs)
    {
        var batch = new RowBatch();
        batch.Rows.Add(new NewRow("run-1", itemId, RowKind.Subagent,
            JsonSerializer.SerializeToElement(payload, RowJsonContext.Rows.SubagentPayload), atMs));
        _hub.Publish(parentId, batch);
    }
}
