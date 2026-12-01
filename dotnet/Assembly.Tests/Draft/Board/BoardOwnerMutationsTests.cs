using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Workflows;
using Assembly.Application.Features.Workflows.Contracts;
using Assembly.Desktop.Serve;
using Assembly.Engine;
using Assembly.Engine.Persistence;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Machines;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Workflows;
using Assembly.Tests.Features.Chat.Sessions;
using Microsoft.Data.Sqlite;

namespace Assembly.Tests.Draft.Board;

public sealed class BoardOwnerMutationsTests
{
    private static (BoardOwnerStore Store, EngineCommands Commands, string Machine, WorkflowCalls Calls) OpenEngineBoard(
        BoardQueryTests.Fixture f)
    {
        var store = BoardOwnerStore.Open(f.Db, f.Time);
        var machine = EngineSchema.Open(f.Db, f.Time.GetUtcNow().ToUnixTimeMilliseconds());
        var commands = new EngineCommands(machine, new SessionLimits(() => 4, () => 8));
        var calls = new WorkflowCalls(
            f.Queries,
            (_, _) => Task.FromResult(new BoardAnswerResult("local", "t", "q", 1, "k", 0)),
            mirror: null,
            ownerStore: store,
            connections: null,
            engine: null,
            time: f.Time,
            engineCommands: commands,
            engineMachine: machine);
        return (store, commands, machine, calls);
    }

    [Fact]
    public async Task ChangeCard_and_AddNote_persist_atomically_across_reload_and_publish_board_topic_only_after_commit()
    {
        using var f = new BoardQueryTests.Fixture();
        var (ownerStore, _, machine, calls) = OpenEngineBoard(f);
        var owner = new CallContext(default, "t", Peer: new OwnerPeer());
        f.Update(key: "TSK-1", state: "waiting");
        f.Update(key: "TSK-2", state: "completed");

        var observedEvents = new List<(string TaskKey, long Revision, long Seq, string CommittedTitle, int CommittedNotes)>();
        var sub = f.Topics.Subscribe("board", null, _ => { }, (_, json) =>
        {
            var change = JsonSerializer.Deserialize(json, WorkflowJson.Default.BoardChange)!;
            var committedTitle = change.TaskKey == "TSK-1" ? f.Detail("TSK-1").Task.Title : "";
            var committedNotes = ownerStore.ReadOwnerState("local", CancellationToken.None).Notes.Count;
            observedEvents.Add((change.TaskKey, change.Revision, change.Seq, committedTitle, committedNotes));
        });

        try
        {
            // Edit title/summary/state atomically through Engine and verify subscriber reads committed state.
            var editApply = await calls.PrepareChangeCardAsync(
                new("local", "TSK-1", "edit", 2000, Title: "Updated card title", Summary: "New summary", State: "running"), owner);
            var edited = f.Db.Writer.Write("test.board.edit", editApply);
            Assert.True(edited.Changed);
            Assert.Single(observedEvents);
            Assert.Equal("Updated card title", observedEvents[0].CommittedTitle);
            Assert.Equal("running", f.Detail("TSK-1").Task.State);

            // Snooze persists, advances board_events seq, and publishes delta.
            var seqBeforeSnooze = f.Queries.Applied("local", CancellationToken.None);
            var snoozeApply = await calls.PrepareChangeCardAsync(new("local", "TSK-1", "snooze", 9_000_000), owner);
            var snoozed = f.Db.Writer.Write("test.board.snooze", snoozeApply);
            Assert.True(snoozed.Changed);
            Assert.Equal(2, observedEvents.Count);
            Assert.True(f.Queries.Applied("local", CancellationToken.None) > seqBeforeSnooze);
            Assert.Equal(9_000_000, ownerStore.ReadOwnerState("local", CancellationToken.None).CardOverrides.Single().SnoozedUntilMs);

            // Mark done clears snooze and transitions state to completed.
            var doneApply = await calls.PrepareChangeCardAsync(new("local", "TSK-1", "done", 3000), owner);
            var done = f.Db.Writer.Write("test.board.done", doneApply);
            Assert.True(done.Changed);
            Assert.Equal("completed", f.Detail("TSK-1").Task.State);
            Assert.Empty(ownerStore.ReadOwnerState("local", CancellationToken.None).CardOverrides);

            // Drop + duplicate drop (no-op) + Undo advance board_events seq only on real transitions.
            var seqBeforeDrop = f.Queries.Applied("local", CancellationToken.None);
            var dropApply = await calls.PrepareChangeCardAsync(new("local", "TSK-1", "drop", 4000), owner);
            var dropped = f.Db.Writer.Write("test.board.drop", dropApply);
            Assert.True(dropped.Changed);
            Assert.True(f.Queries.Applied("local", CancellationToken.None) > seqBeforeDrop);
            Assert.Equal(4000, ownerStore.ReadOwnerState("local", CancellationToken.None).CardOverrides.Single().DroppedAtMs);

            var beforeNoOp = observedEvents.Count;
            var secondDropApply = await calls.PrepareChangeCardAsync(new("local", "TSK-1", "drop", 4500), owner);
            var secondDrop = f.Db.Writer.Write("test.board.drop2", secondDropApply);
            Assert.False(secondDrop.Changed);
            Assert.Equal(beforeNoOp, observedEvents.Count);

            var seqBeforeUndo = f.Queries.Applied("local", CancellationToken.None);
            var undoApply = await calls.PrepareChangeCardAsync(new("local", "TSK-1", "undo", 5000), owner);
            var undone = f.Db.Writer.Write("test.board.undo", undoApply);
            Assert.True(undone.Changed);
            Assert.True(f.Queries.Applied("local", CancellationToken.None) > seqBeforeUndo);
            Assert.Empty(ownerStore.ReadOwnerState("local", CancellationToken.None).CardOverrides);

            // Clear done marks both completed tasks dropped and appends replayable board_events.
            var seqBeforeClear = f.Queries.Applied("local", CancellationToken.None);
            var clearApply = await calls.PrepareChangeCardAsync(new("local", "", "clear_done", 6000), owner);
            var cleared = f.Db.Writer.Write("test.board.clear", clearApply);
            Assert.True(cleared.Changed);
            Assert.Equal(2, ownerStore.ReadOwnerState("local", CancellationToken.None).CardOverrides.Count);
            Assert.Equal(seqBeforeClear + 2, f.Queries.Applied("local", CancellationToken.None));

            // Add 4 notes on the same target: advances board_events seq, subscriber sees committed count, SQL returns newest 3.
            var seqBeforeNotes = f.Queries.Applied("local", CancellationToken.None);
            for (var i = 1; i <= 4; i++)
            {
                var noteApply = await calls.PrepareAddNoteAsync(new("local", "card:TSK-1", $"Owner note #{i}", 7000 + i), owner);
                var added = f.Db.Writer.Write($"test.board.note.{i}", noteApply);
                Assert.True(added.Added);
            }
            Assert.Equal(seqBeforeNotes + 4, f.Queries.Applied("local", CancellationToken.None));
            Assert.Equal(3, observedEvents[^1].CommittedNotes);
            var reloaded = ownerStore.ReadOwnerState("local", CancellationToken.None);
            Assert.Equal(["Owner note #4", "Owner note #3", "Owner note #2"], reloaded.Notes.Select(n => n.Body).ToArray());

            // Verify Engine journal recorded board commands and events atomically.
            var engineBoardEvents = f.Db.QueryFirst(
                "SELECT COUNT(*) FROM engine_event WHERE machine=$m AND entity_kind='board'",
                r => r.Long(0), CancellationToken.None, new SqlArg("$m", machine));
            Assert.Equal(10, engineBoardEvents);
            var engineReceipts = f.Db.QueryFirst(
                "SELECT COUNT(*) FROM engine_command_receipt",
                r => r.Long(0), CancellationToken.None);
            Assert.True(engineReceipts >= 11);

            // Validation rejects bad targets and empty notes via Engine without publishing.
            var beforeInvalid = observedEvents.Count;
            var badTargetApply = await calls.PrepareAddNoteAsync(new("local", "invalid:foo", "hello", 8000), owner);
            Assert.Throws<CallBadArguments>(() => f.Db.Writer.Write("test.bad.target", badTargetApply));
            var badBodyApply = await calls.PrepareAddNoteAsync(new("local", "card:TSK-1", "   ", 8000), owner);
            Assert.Throws<CallBadArguments>(() => f.Db.Writer.Write("test.bad.body", badBodyApply));
            Assert.Equal(beforeInvalid, observedEvents.Count);
        }
        finally
        {
            f.Topics.Unsubscribe(sub);
        }
    }

    [Fact]
    public async Task Board_page_excludes_dropped_cards_before_SQL_limit_so_dropping_40_cards_still_returns_remaining_cards()
    {
        using var f = new BoardQueryTests.Fixture();
        var (_, _, _, calls) = OpenEngineBoard(f);
        var owner = new CallContext(default, "t", Peer: new OwnerPeer());

        for (var i = 1; i <= 45; i++)
            f.Update(key: $"TSK-{i:000}", state: "running");

        var initialPage = f.Page();
        Assert.Equal(40, initialPage.Items.Length);
        Assert.Equal(45, initialPage.Counts.Total);
        Assert.NotNull(initialPage.NextCursor);

        var first40Keys = initialPage.Items.Select(item => item.Task.TaskKey).ToArray();
        foreach (var key in first40Keys)
        {
            var dropApply = await calls.PrepareChangeCardAsync(new("local", key, "drop", 10_000), owner);
            var dropped = f.Db.Writer.Write($"test.drop.{key}", dropApply);
            Assert.True(dropped.Changed);
        }

        // Dropping the first 40 cards must NOT yield an empty page; SQL must exclude dropped cards before LIMIT 40.
        var afterDrop = f.Page();
        Assert.Equal(5, afterDrop.Items.Length);
        Assert.Equal(5, afterDrop.Counts.Total);
        Assert.Null(afterDrop.NextCursor);
        Assert.All(afterDrop.Items, item => Assert.DoesNotContain(item.Task.TaskKey, first40Keys));

        // Undoing one drop immediately brings it back into the page and counts.
        var undoApply = await calls.PrepareChangeCardAsync(new("local", first40Keys[0], "undo", 11_000), owner);
        Assert.True(f.Db.Writer.Write("test.undo.one", undoApply).Changed);
        var afterUndo = f.Page();
        Assert.Equal(6, afterUndo.Items.Length);
        Assert.Equal(6, afterUndo.Counts.Total);
        Assert.Contains(afterUndo.Items, item => item.Task.TaskKey == first40Keys[0]);
    }

    [Fact]
    public async Task Remote_override_and_note_changes_propagate_through_RemoteWorkflowMirror_and_publish_desktop_invalidations()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-board-mirror-overrides-");
        try
        {
            var remoteHome = Path.Combine(temp.FullName, "remote-home");
            Directory.CreateDirectory(remoteHome);
            await using var remoteBackend = await DesktopBackend.StartAsync(
                remoteHome, "remote-token", 0, new FakeLauncher(), TextWriter.Null);

            using (var conn = new SqliteConnection($"Data Source={Path.Combine(remoteHome, "assembly.db")};Mode=ReadWrite"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO board_tasks(machine_id, task_key, creator_session_id, project, title, summary, state, task_url, pr_url, started_at, ended_at, updated_at, revision)
                    VALUES
                      ('local', 'REM-42', 'creator-1', 'proj', 'Remote active card', 'Working', 'running', NULL, NULL, 1000, NULL, 2000, 1),
                      ('local', 'REM-DONE', 'creator-1', 'proj', 'Remote finished card', 'Done', 'completed', NULL, NULL, 1000, 1500, 1500, 1);
                    INSERT INTO board_events(machine_id, seq, task_key, kind, occurred_at, payload_json)
                    VALUES
                      ('local', 1, 'REM-42', 'task_reported', 2000, '{"task":{"machineId":"local","taskKey":"REM-42","creatorSessionId":"creator-1","project":"proj","title":"Remote active card","summary":"Working","state":"running","taskUrl":null,"prUrl":null,"startedAt":1000,"endedAt":null,"updatedAt":2000,"revision":1},"questions":[],"changedPaths":null}'),
                      ('local', 2, 'REM-DONE', 'task_reported', 1500, '{"task":{"machineId":"local","taskKey":"REM-DONE","creatorSessionId":"creator-1","project":"proj","title":"Remote finished card","summary":"Done","state":"completed","taskUrl":null,"prUrl":null,"startedAt":1000,"endedAt":1500,"updatedAt":1500,"revision":1},"questions":[],"changedPaths":null}');
                    """;
                cmd.ExecuteNonQuery();
            }

            using var desktop = new BoardQueryTests.Fixture();
            _ = BoardOwnerStore.Open(desktop.Db, desktop.Time);

            var gate = new object();
            var waiters = new List<(Func<BoardChange, bool> Match, TaskCompletionSource<BoardChange> Signal)>();
            Task<BoardChange> WaitForDesktopChange(Func<BoardChange, bool> predicate)
            {
                var tcs = new TaskCompletionSource<BoardChange>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (gate) waiters.Add((predicate, tcs));
                return tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }

            var sub = desktop.Topics.Subscribe("board", null, _ => { }, (_, json) =>
            {
                var change = JsonSerializer.Deserialize(json, WorkflowJson.Default.BoardChange)!;
                lock (gate)
                {
                    for (var i = waiters.Count - 1; i >= 0; i--)
                    {
                        if (!waiters[i].Match(change)) continue;
                        waiters[i].Signal.TrySetResult(change);
                        waiters.RemoveAt(i);
                    }
                }
            });

            try
            {
                var initialSync = WaitForDesktopChange(c => c.MachineId == "Workbox Test" && c.Seq >= 2);
                await using var mirror = new RemoteWorkflowMirror(
                    new RemoteConfig("Workbox Test", remoteBackend.Address, "remote-token"),
                    desktop.Queries,
                    desktop.Transitions,
                    () => { });
                mirror.Reconnect();
                await initialSync;
                Assert.Equal(2, desktop.Page().Items.Length);

                // 1. Snooze advances remote board_events seq and triggers desktop invalidation without reload.
                var seqAfterInit = desktop.Queries.Applied("Workbox Test", CancellationToken.None);
                var snoozeSeen = WaitForDesktopChange(c => c.MachineId == "Workbox Test" && c.TaskKey == "REM-42" && c.Seq > seqAfterInit);
                var snoozeRes = await mirror.ChangeCardAsync(new("Workbox Test", "REM-42", "snooze", 9_999_000L), CancellationToken.None);
                Assert.True(snoozeRes.Changed);
                var snoozeChange = await snoozeSeen;
                Assert.True(snoozeChange.Seq > seqAfterInit);

                // 2. Drop propagates through mirror and immediately excludes REM-42 from desktop board/page.
                var dropSeen = WaitForDesktopChange(c => c.MachineId == "Workbox Test" && c.TaskKey == "REM-42" && c.Seq > snoozeChange.Seq);
                var dropRes = await mirror.ChangeCardAsync(new("Workbox Test", "REM-42", "drop", 5_000L), CancellationToken.None);
                Assert.True(dropRes.Changed);
                var dropChange = await dropSeen;
                Assert.DoesNotContain(desktop.Page().Items, item => item.Task.TaskKey == "REM-42");

                // 3. Undo propagates through mirror and restores REM-42 to desktop board/page.
                var undoSeen = WaitForDesktopChange(c => c.MachineId == "Workbox Test" && c.TaskKey == "REM-42" && c.Seq > dropChange.Seq);
                var undoRes = await mirror.ChangeCardAsync(new("Workbox Test", "REM-42", "undo", 6_000L), CancellationToken.None);
                Assert.True(undoRes.Changed);
                var undoChange = await undoSeen;
                Assert.Contains(desktop.Page().Items, item => item.Task.TaskKey == "REM-42");

                // 4. Clear done propagates through mirror and excludes REM-DONE on desktop.
                var clearSeen = WaitForDesktopChange(c => c.MachineId == "Workbox Test" && c.TaskKey == "REM-DONE" && c.Seq > undoChange.Seq);
                var clearRes = await mirror.ChangeCardAsync(new("Workbox Test", "", "clear_done", 7_000L), CancellationToken.None);
                Assert.True(clearRes.Changed);
                var clearChange = await clearSeen;
                Assert.DoesNotContain(desktop.Page().Items, item => item.Task.TaskKey == "REM-DONE");

                // 5. Card note advances board_events seq and propagates to desktop subscriber.
                var cardNoteSeen = WaitForDesktopChange(c => c.MachineId == "Workbox Test" && c.TaskKey == "REM-42" && c.Seq > clearChange.Seq);
                var cardNoteRes = await mirror.AddNoteAsync(new("Workbox Test", "card:REM-42", "Mirror card note", 8_000L), CancellationToken.None);
                Assert.True(cardNoteRes.Added);
                var cardNoteChange = await cardNoteSeen;
                Assert.True(cardNoteChange.Seq > clearChange.Seq);

                // 6. Non-card (session) note publishes live desktop invalidation without polluting board_tasks.
                var sessionNoteSeen = WaitForDesktopChange(c => c.MachineId == "Workbox Test" && c.TaskKey == "session:s-rem-1");
                var sessionNoteRes = await mirror.AddNoteAsync(new("Workbox Test", "session:s-rem-1", "Mirror session note", 9_000L), CancellationToken.None);
                Assert.True(sessionNoteRes.Added);
                await sessionNoteSeen;
                Assert.DoesNotContain(desktop.Page().Items, item => item.Task.TaskKey == "session:s-rem-1");
            }
            finally
            {
                desktop.Topics.Unsubscribe(sub);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReadOwnerState_queries_connected_remote_machines_even_without_a_mirror_and_tags_machine_names()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-board-remote-owner-state-");
        try
        {
            var remoteHome = Path.Combine(temp.FullName, "remote-home");
            Directory.CreateDirectory(remoteHome);
            await using var remoteBackend = await DesktopBackend.StartAsync(
                remoteHome, "remote-token", 0, new FakeLauncher(), TextWriter.Null);

            using (var conn = new SqliteConnection($"Data Source={Path.Combine(remoteHome, "assembly.db")};Mode=ReadWrite"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO board_tasks(machine_id, task_key, creator_session_id, project, title, summary, state, task_url, pr_url, started_at, ended_at, updated_at, revision)
                    VALUES('local', 'REMOTE-1', 'creator-1', 'proj', 'Remote task', 'Summary', 'waiting', NULL, NULL, 1000, NULL, 1000, 1)
                    """;
                cmd.ExecuteNonQuery();
            }

            using var localFixture = new BoardQueryTests.Fixture();
            var localOwnerStore = BoardOwnerStore.Open(localFixture.Db, localFixture.Time);
            var localRows = RowStore.Open(localFixture.Db);
            var localSessions = SessionStore.Open(localFixture.Db, localFixture.Time, localFixture.Folder);
            using var localHub = new LiveHub(localRows, topics: localFixture.Topics);
            var remoteStatus = new MachineStatus(localFixture.Topics, []);
            await using var remoteMachine = new RemoteMachine(
                "workbox-extra",
                remoteBackend.Address,
                "remote-token",
                localHub,
                localSessions,
                TextWriter.Null,
                remoteStatus,
                topics: localFixture.Topics,
                time: TimeProvider.System);
            await remoteMachine.ProbeAsync(CancellationToken.None);

            var calls = new WorkflowCalls(
                localFixture.Queries,
                (_, _) => Task.FromResult(new BoardAnswerResult("local", "t", "q", 1, "k", 0)),
                mirror: null,
                ownerStore: localOwnerStore,
                connections: null,
                engine: null,
                time: localFixture.Time,
                activeRemotes: () => [("workbox-extra", remoteMachine)]);

            var owner = new CallContext(default, "t", Peer: new OwnerPeer());
            var snoozeApply = await calls.PrepareChangeCardAsync(
                new("workbox-extra", "REMOTE-1", "snooze", 5_555_000L), owner);
            var snoozed = localFixture.Db.Writer.Write("test.remote.snooze", snoozeApply);
            Assert.True(snoozed.Changed);
            Assert.Equal("workbox-extra", snoozed.MachineId);

            var noteApply = await calls.PrepareAddNoteAsync(
                new("workbox-extra", "card:REMOTE-1", "Remote note survives reload", 6_000L), owner);
            var added = localFixture.Db.Writer.Write("test.remote.note", noteApply);
            Assert.True(added.Added);
            Assert.Equal("workbox-extra", added.Note.MachineId);

            var allState = await calls.ReadOwnerStateAsync(new(null), owner);
            var ov = Assert.Single(allState.CardOverrides);
            Assert.Equal("workbox-extra", ov.MachineId);
            Assert.Equal("REMOTE-1", ov.TaskKey);
            Assert.Equal(5_555_000L, ov.SnoozedUntilMs);

            var note = Assert.Single(allState.Notes);
            Assert.Equal("workbox-extra", note.MachineId);
            Assert.Equal("Remote note survives reload", note.Body);

            var filteredLocal = await calls.ReadOwnerStateAsync(new("local"), owner);
            Assert.Empty(filteredLocal.CardOverrides);
            Assert.Empty(filteredLocal.Notes);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
