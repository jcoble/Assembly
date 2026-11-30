using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Features.Workflows;
using Assembly.Application.Features.Workflows.Contracts;
using Assembly.Infrastructure.Workflows;

namespace Assembly.Tests.Draft.Board;

public sealed class BoardOwnerMutationsTests
{
    [Fact]
    public void ChangeCard_and_AddNote_persist_atomically_across_reload_and_publish_board_topic_only_after_commit()
    {
        using var f = new BoardQueryTests.Fixture();
        var ownerStore = BoardOwnerStore.Open(f.Db, f.Time);
        f.Update(key: "TSK-1", state: "waiting");
        f.Update(key: "TSK-2", state: "completed");

        var observedEvents = new List<(string TaskKey, long Revision, string CommittedTitle, int CommittedNotes)>();
        var sub = f.Topics.Subscribe("board", null, _ => { }, (_, json) =>
        {
            var change = JsonSerializer.Deserialize(json, WorkflowJson.Default.BoardChange)!;
            var committedTitle = change.TaskKey == "TSK-1" ? f.Detail("TSK-1").Task.Title : "";
            var committedNotes = ownerStore.ReadOwnerState("local", CancellationToken.None).Notes.Count;
            observedEvents.Add((change.TaskKey, change.Revision, committedTitle, committedNotes));
        });

        try
        {
            // Edit title/summary/state atomically and verify subscriber reads committed state.
            var edited = f.Db.Writer.Write("test.board.edit", scope =>
                ownerStore.ChangeCard(scope, new("local", "TSK-1", "edit", 2000, Title: "Updated card title", Summary: "New summary", State: "running")));
            Assert.True(edited.Changed);
            Assert.Single(observedEvents);
            Assert.Equal("Updated card title", observedEvents[0].CommittedTitle);
            Assert.Equal("running", f.Detail("TSK-1").Task.State);

            // Snooze persists and publishes delta.
            var snoozed = f.Db.Writer.Write("test.board.snooze", scope =>
                ownerStore.ChangeCard(scope, new("local", "TSK-1", "snooze", 9_000_000)));
            Assert.True(snoozed.Changed);
            Assert.Equal(2, observedEvents.Count);
            Assert.Equal(9_000_000, ownerStore.ReadOwnerState("local", CancellationToken.None).CardOverrides.Single().SnoozedUntilMs);

            // Mark done clears snooze and transitions state to completed.
            var done = f.Db.Writer.Write("test.board.done", scope =>
                ownerStore.ChangeCard(scope, new("local", "TSK-1", "done", 3000)));
            Assert.True(done.Changed);
            Assert.Equal("completed", f.Detail("TSK-1").Task.State);
            Assert.Empty(ownerStore.ReadOwnerState("local", CancellationToken.None).CardOverrides);

            // Drop + Undo persists dropped_at_ms and clears it cleanly.
            var dropped = f.Db.Writer.Write("test.board.drop", scope =>
                ownerStore.ChangeCard(scope, new("local", "TSK-1", "drop", 4000)));
            Assert.True(dropped.Changed);
            Assert.Equal(4000, ownerStore.ReadOwnerState("local", CancellationToken.None).CardOverrides.Single().DroppedAtMs);

            // Duplicate drop is a no-op and publishes nothing.
            var beforeNoOp = observedEvents.Count;
            var secondDrop = f.Db.Writer.Write("test.board.drop2", scope =>
                ownerStore.ChangeCard(scope, new("local", "TSK-1", "drop", 4500)));
            Assert.False(secondDrop.Changed);
            Assert.Equal(beforeNoOp, observedEvents.Count);

            var undone = f.Db.Writer.Write("test.board.undo", scope =>
                ownerStore.ChangeCard(scope, new("local", "TSK-1", "undo", 5000)));
            Assert.True(undone.Changed);
            Assert.Empty(ownerStore.ReadOwnerState("local", CancellationToken.None).CardOverrides);

            // Clear done marks both completed tasks dropped.
            var cleared = f.Db.Writer.Write("test.board.clear", scope =>
                ownerStore.ChangeCard(scope, new("local", "", "clear_done", 6000)));
            Assert.True(cleared.Changed);
            Assert.Equal(2, ownerStore.ReadOwnerState("local", CancellationToken.None).CardOverrides.Count);

            // Add 4 notes on the same target: subscriber sees committed count, SQL window returns newest 3.
            for (var i = 1; i <= 4; i++)
            {
                var added = f.Db.Writer.Write($"test.board.note.{i}", scope =>
                    ownerStore.AddNote(scope, new("local", "card:TSK-1", $"Owner note #{i}", 7000 + i)));
                Assert.True(added.Added);
            }
            Assert.Equal(3, observedEvents[^1].CommittedNotes);
            var reloaded = ownerStore.ReadOwnerState("local", CancellationToken.None);
            Assert.Equal(["Owner note #4", "Owner note #3", "Owner note #2"], reloaded.Notes.Select(n => n.Body).ToArray());

            // Validation rejects bad targets and empty/oversized notes without publishing.
            var beforeInvalid = observedEvents.Count;
            Assert.Throws<CallBadArguments>(() => f.Db.Writer.Write("test.bad.target", scope =>
                ownerStore.AddNote(scope, new("local", "invalid:foo", "hello", 8000))));
            Assert.Throws<CallBadArguments>(() => f.Db.Writer.Write("test.bad.body", scope =>
                ownerStore.AddNote(scope, new("local", "card:TSK-1", "   ", 8000))));
            Assert.Equal(beforeInvalid, observedEvents.Count);
        }
        finally
        {
            f.Topics.Unsubscribe(sub);
        }
    }
}
