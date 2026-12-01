using Assembly.Application.Features.Chat.Rows;
using Assembly.Domain.Events;
using Assembly.Domain.Rows;
using Assembly.Infrastructure.Persistence;

namespace Assembly.Tests.Acp;

public sealed class ReplacementPersistenceTests
{
    [Fact]
    public void Reopening_the_store_keeps_the_replacement_and_later_append_as_one_item()
    {
        using var file = new TempDatabase();
        using (var db = TestDatabase.Open(file.Path))
        {
            var store = RowStore.Open(db);
            var converter = new RowConverter();
            foreach (var e in new AgentEvent[] {
                new TurnStarted(0, "r", "hi"), new TextChunk(1, "m", "old content"),
                new TextChunk(2, "m", "new", Replace: true), new TextChunk(3, "m", " content"),
                new TurnEnded(4, "end_turn", null) })
                store.Commit("s", converter.Apply(e));
        }
        using var reopened = TestDatabase.Open(file.Path);
        var page = RowStore.Open(reopened).PageBefore("s", long.MaxValue, 20);
        var message = Assert.Single(page.Rows, row => row.ItemId == "m");
        Assert.Equal(RowKind.Message, message.Kind);
        Assert.Contains("new content", message.Payload.GetRawText());
        Assert.DoesNotContain("old", message.Payload.GetRawText());
    }

    [Theory]
    [InlineData(false, false, "new")]
    [InlineData(false, false, "")]
    [InlineData(false, true, "new")]
    [InlineData(false, true, "")]
    [InlineData(true, false, "new")]
    [InlineData(true, false, "")]
    [InlineData(true, true, "new")]
    [InlineData(true, true, "")]
    public void Whole_replacement_clears_every_interrupted_segment_on_reopen(bool thinking, bool tool, string replacement)
    {
        using var file = new TempDatabase();
        using (var db = TestDatabase.Open(file.Path))
        {
            var store = RowStore.Open(db);
            var converter = new RowConverter();
            AgentEvent Chunk(long at, string text, bool replace = false) => thinking
                ? new ThoughtChunk(at, "m", text, replace) : new TextChunk(at, "m", text, replace);
            AgentEvent interruption = tool
                ? new ToolCallChanged(1100, "tool", true, new ToolCallFields(Name: "Read", Status: "completed"))
                : thinking ? new TextChunk(1100, "other", "answer") : new ThoughtChunk(1100, "other", "reason");
            foreach (var e in new AgentEvent[] { new TurnStarted(0, "r", "hi"), Chunk(1000, "old first"),
                interruption, Chunk(1200, "old second"), Chunk(1300, replacement, true) })
                store.Commit("s", converter.Apply(e));
            var current = store.PageBefore("s", long.MaxValue, 50).Rows;
            Assert.All(current, row => Assert.DoesNotContain("old", row.Payload.GetRawText()));
            store.Commit("s", converter.Apply(Chunk(1400, " later")));
            store.Commit("s", converter.Apply(new TurnEnded(1500, "end_turn", null)));
        }
        using var reopened = TestDatabase.Open(file.Path);
        var rows = RowStore.Open(reopened).PageBefore("s", long.MaxValue, 50).Rows;
        Assert.All(rows, row => Assert.DoesNotContain("old", row.Payload.GetRawText()));
        var updated = Assert.Single(rows, row => row.ItemId == (thinking ? "m:thinking:2" : "m:2"));
        Assert.Contains((replacement + " later").Trim(), updated.Payload.GetRawText());
        if (thinking) Assert.True(updated.Payload.GetProperty("done").GetBoolean());
        Assert.Contains(rows, row => row.ItemId == (tool ? "tool" : thinking ? "other" : "other:thinking"));
    }

    [Fact]
    public void Completed_tools_preserve_run_attribution_and_partial_merge_state_across_turns()
    {
        var converter = new RowConverter();
        converter.Apply(new TurnStarted(0, "r1", "first"));
        converter.Apply(new ToolCallChanged(1, "v2-tool", true,
            new ToolCallFields(Name: "Read", Status: "completed", Output: "initial", AcpSessionId: "P1", Snapshot: true)));
        converter.Apply(new ToolCallChanged(2, "partial-tool", true,
            new ToolCallFields(Name: "Read", Output: "kept", AcpSessionId: "P1")));
        converter.Apply(new ToolCallChanged(3, "partial-tool", false,
            new ToolCallFields(Status: "completed", AcpSessionId: "P1")));
        var r1End = converter.Apply(new TurnEnded(4, "end_turn", null));
        var r1Stats = Assert.Single(r1End.Rows, row => row.Kind == RowKind.Stats);
        Assert.Equal(2, r1Stats.Payload.GetProperty("toolCalls").GetInt32());

        converter.Apply(new TurnStarted(5, "r2", "second"));
        Assert.True(converter.KnowsTool("v2-tool"));
        Assert.True(converter.KnowsTool("partial-tool"));

        // Duplicate completed V2 snapshot in turn 2 stays deduplicated and emits nothing.
        var duplicate = converter.Apply(new ToolCallChanged(6, "v2-tool", false,
            new ToolCallFields(Name: "Read", Status: "completed", Output: "initial", AcpSessionId: "P1", Snapshot: true)));
        Assert.True(duplicate.IsEmpty);

        // Late V2 output patch in turn 2 stays attributed to r1 and never increments r2's tool count.
        var lateV2 = converter.Apply(new ToolCallChanged(7, "v2-tool", false,
            new ToolCallFields(Name: "Read", Status: "completed", Output: "late v2", AcpSessionId: "P1", Snapshot: true)));
        Assert.Equal("late v2", Assert.Single(lateV2.Details).Output);
        Assert.Empty(lateV2.Rows);

        var lateV2Row = converter.Apply(new ToolCallChanged(8, "v2-tool", false,
            new ToolCallFields(Name: "Read", Title: "late title", Status: "completed", Output: "late v2", AcpSessionId: "P1", Snapshot: true)));
        Assert.Equal("r1", Assert.Single(lateV2Row.Rows).RunId);

        // Late partial-producer patch in turn 2 keeps r1 attribution and preserves earlier output.
        var latePartial = converter.Apply(new ToolCallChanged(9, "partial-tool", false,
            new ToolCallFields(Title: "late partial", AcpSessionId: "P1")));
        Assert.Equal("r1", Assert.Single(latePartial.Rows).RunId);
        Assert.Empty(latePartial.Details);

        var r2End = converter.Apply(new TurnEnded(10, "end_turn", null));
        var r2Stats = Assert.Single(r2End.Rows, row => row.Kind == RowKind.Stats);
        Assert.Equal(0, r2Stats.Payload.GetProperty("toolCalls").GetInt32());

        // A new provider session reusing the same tool ID in turn 3 opens cleanly under r3.
        converter.Apply(new TurnStarted(11, "r3", "third"));
        var reused = converter.Apply(new ToolCallChanged(12, "v2-tool", true,
            new ToolCallFields(Name: "Read", Status: "completed", Output: "fresh", AcpSessionId: "P2", Snapshot: true)));
        Assert.Equal("r3", Assert.Single(reused.Rows).RunId);
        var r3End = converter.Apply(new TurnEnded(13, "end_turn", null));
        var r3Stats = Assert.Single(r3End.Rows, row => row.Kind == RowKind.Stats);
        Assert.Equal(1, r3Stats.Payload.GetProperty("toolCalls").GetInt32());
    }
}
