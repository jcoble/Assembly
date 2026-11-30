using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Domain.Rows;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Transcript;
using Assembly.Tests.Features.Chat.Sessions;
using Assembly.Tests.Infrastructure.Http;
using Microsoft.Extensions.Time.Testing;

namespace Assembly.Tests.Infrastructure.Transcript;

/// <summary>
/// Kind 1 &amp; Kind 2 tests for <see cref="AgentsTranscriptFeature"/>:
/// pub/sub lifecycle of <c>agents-childTranscript</c> (publishes on watched child row commits, zero work after
/// unsubscribe) and rich tool metadata / multi-row deduplication / duration / large markdown preservation.
/// </summary>
public sealed class AgentsTranscriptFeatureTests : IAsyncLifetime
{
    private readonly TempDatabase _db = new();
    private readonly FakeLauncher _launcher = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.FromUnixTimeMilliseconds(5_000_000));
    private readonly global::Assembly.Infrastructure.Topics.Topics _topics = new();

    private AppDatabase _database = null!;
    private RowStore _store = null!;
    private LiveHub _hub = null!;
    private SessionStore _sessionStore = null!;
    private EngineRuntime _engine = null!;
    private AgentsTranscriptFeature _feature = null!;

    public Task InitializeAsync()
    {
        _database = AppDatabase.Open(_db.Path, _time, _topics);
        _store = RowStore.Open(_database);
        var summaries = SessionSummaries.Load(_store);
        _sessionStore = SessionStore.Open(_database, _time, "checkouts", summaries);
        _hub = new LiveHub(_store, topics: _topics, summaries: summaries, summaryChanged: _sessionStore.PublishSummary);
        var limits = new SessionLimits(() => 5, () => 10);
        _engine = EngineRuntime.Start(_database, _topics, _time, limits);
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
    }

    [Fact]
    public void Child_transcript_topic_publishes_on_watched_child_commit_and_stops_after_unsubscribe()
    {
        const string childId = "child-live-1";
        const string otherId = "child-other-2";

        var received = new List<(string? Key, ChildTranscriptUpdate Update)>();
        var sub = _topics.Subscribe(
            AgentsTranscriptFeature.ChildTranscriptTopic,
            childId,
            _ => { },
            (key, json) =>
            {
                var update = JsonSerializer.Deserialize(json, AgentsTranscriptJson.Default.ChildTranscriptUpdate);
                if (update is not null) received.Add((key, update));
            });

        // Unrelated session commits must not trigger updates for childId.
        var otherBatch = new RowBatch();
        otherBatch.Rows.Add(new NewRow(null, null, RowKind.User,
            JsonSerializer.SerializeToElement(new UserPayload("Unrelated"), RowJsonContext.Rows.UserPayload), 1000));
        _hub.Publish(otherId, otherBatch);
        Assert.Empty(received);

        // Committing rows to the watched child publishes a lightweight update with latest seq.
        var childBatch = new RowBatch();
        childBatch.Rows.Add(new NewRow("run-1", "t-1", RowKind.Tool,
            JsonSerializer.SerializeToElement(
                new ToolPayload("Bash", "completed", "pnpm test", null, null, null, false, Kind: "execute"),
                RowJsonContext.Rows.ToolPayload),
            2000));
        var saved = _hub.Publish(childId, childBatch);

        Assert.Single(received);
        Assert.Equal(childId, received[0].Key);
        Assert.Equal(childId, received[0].Update.ChildId);
        Assert.Equal(saved[^1].Seq, received[0].Update.LatestSeq);
        Assert.Equal(2000, received[0].Update.UpdatedAtMs);

        // Unsubscribing cleanly detaches so subsequent commits emit nothing and idle subscriber count is zero.
        _topics.Unsubscribe(sub);
        Assert.False(_topics.HasSubscribers(AgentsTranscriptFeature.ChildTranscriptTopic, childId));

        var afterUnsub = new RowBatch();
        afterUnsub.Rows.Add(new NewRow("run-1", "m-1", RowKind.Message,
            JsonSerializer.SerializeToElement(new MessagePayload([], "After unsubscribe"), RowJsonContext.Rows.MessagePayload), 3000));
        _hub.Publish(childId, afterUnsub);
        Assert.Single(received);
    }

    [Fact]
    public async Task ReadChildTranscript_preserves_rich_tool_metadata_large_markdown_streaming_delta_and_beforeSeq()
    {
        const string parentId = "parent-rich-1";
        const string childId = "child-rich-1";
        SeedParentAndChild(parentId, childId);

        // 1. User prompt
        var batch1 = new RowBatch();
        batch1.Rows.Add(new NewRow("run-1", null, RowKind.User,
            JsonSerializer.SerializeToElement(new UserPayload("Audit the build pipeline"), RowJsonContext.Rows.UserPayload), 10_000));
        // 2. Multi-row tool call (started -> completed) sharing item_id: collapses to one entry with durationMs = 5250
        batch1.Rows.Add(new NewRow("run-1", "call-bash-1", RowKind.Tool,
            JsonSerializer.SerializeToElement(
                new ToolPayload("Bash", "started", "pnpm --dir web check", null, null, null, false, Kind: "execute"),
                RowJsonContext.Rows.ToolPayload),
            11_000));
        batch1.Rows.Add(new NewRow("run-1", "call-bash-1", RowKind.Tool,
            JsonSerializer.SerializeToElement(
                new ToolPayload("Bash", "completed", "pnpm --dir web check", null, null, null, false, Kind: "execute"),
                RowJsonContext.Rows.ToolPayload),
            16_250));
        // 3. Large markdown reply (> 2500 chars, previously truncated at 1000 chars)
        var longMarkdown = "## Summary\n\n" + string.Join("\n", Enumerable.Range(1, 50).Select(i => $"- Verified check #{i}: all assertions pass in `web/src/pages/agents`."));
        Assert.True(longMarkdown.Length > 2500);
        batch1.Rows.Add(new NewRow("run-1", "msg-1", RowKind.Message,
            JsonSerializer.SerializeToElement(new MessagePayload([], longMarkdown), RowJsonContext.Rows.MessagePayload), 17_000));
        // 4. Open streaming delta without a committed message yet
        batch1.Rows.Add(new NewRow("run-2", "msg-streaming", RowKind.Delta,
            JsonSerializer.SerializeToElement(new DeltaPayload(0, [], "Still checking "), RowJsonContext.Rows.DeltaPayload), 18_000));
        batch1.Rows.Add(new NewRow("run-2", "msg-streaming", RowKind.Delta,
            JsonSerializer.SerializeToElement(new DeltaPayload(0, [], "final file..."), RowJsonContext.Rows.DeltaPayload), 18_200));
        _hub.Publish(childId, batch1);

        var ownerCall = new CallContext(CancellationToken.None, "conn-1", Peer: new OwnerPeer());
        var snapshot = await _feature.ReadChildTranscriptAsync(
            new ReadChildTranscriptArgs(parentId, childId), ownerCall);

        Assert.Equal("session_rows", snapshot.Source);
        Assert.Equal(4, snapshot.Entries.Count);

        Assert.Equal("user", snapshot.Entries[0].Role);
        Assert.Equal("Audit the build pipeline", snapshot.Entries[0].Text);

        var tool = snapshot.Entries[1];
        Assert.Equal("tool", tool.Role);
        Assert.Equal("Bash", tool.ToolName);
        Assert.Equal("execute", tool.ToolKind);
        Assert.Equal("completed", tool.ToolState);
        Assert.Equal("pnpm --dir web check", tool.Command);
        Assert.Equal(5250, tool.DurationMs);

        var reply = snapshot.Entries[2];
        Assert.Equal("assistant", reply.Role);
        Assert.Equal(longMarkdown, reply.Text);

        var streaming = snapshot.Entries[3];
        Assert.Equal("assistant", streaming.Role);
        Assert.Equal("Still checking final file...", streaming.Text);

        // BeforeSeq returns strictly older entries (and excludes open streaming deltas).
        var older = await _feature.ReadChildTranscriptAsync(
            new ReadChildTranscriptArgs(parentId, childId, Limit: 10, BeforeSeq: reply.Seq), ownerCall);
        Assert.Equal(2, older.Entries.Count);
        Assert.All(older.Entries, e => Assert.True(e.Seq < reply.Seq));
    }

    private void SeedParentAndChild(string parentId, string childId)
    {
        _database.Writer.Write("test.seed_child", scope =>
        {
            scope.Execute("""
                INSERT INTO sessions(session_id, next_seq) VALUES ($parent, 1), ($child, 1) ON CONFLICT DO NOTHING;
                INSERT INTO session_info(session_id, agent, repo_url, title, acp_session_id, created_at, updated_at, parent_session_id, helper, working_folder)
                VALUES ($parent, 'claude', '/repo', 'Parent', 'acp-p', 1000, 1000, NULL, 0, '/repo'),
                       ($child, 'claude', '/repo', 'Worker child', 'acp-c', 1000, 2000, $parent, 1, '/repo');
                """,
                new SqlArg("$parent", parentId),
                new SqlArg("$child", childId));
            return 0;
        });
    }
}
