using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Workflows;
using Assembly.Application.Features.Workflows.Contracts;
using Assembly.Engine.Contracts;
using Assembly.Engine.Persistence;

namespace Assembly.Engine.Board;

/// <summary>
/// Authoritative Engine transitions for owner Build Board mutations (<see cref="ChangeBoardCard"/> and
/// <see cref="AddBoardNote"/>). Validates inputs, persists projections atomically inside the caller's
/// transaction, appends replayable <c>board_events</c> rows for mirror sync, and journals Engine events.
/// </summary>
public static class BoardTransitions
{
    public static CommandResult Apply(IWriteScope scope, CommandContext context, BoardCommand command)
    {
        if (context.Actor.Kind is not (ActorKind.Window or ActorKind.System))
            return Refused(context, "forbidden");
        if (string.IsNullOrWhiteSpace(context.EntityId))
            return Refused(context, "bad_args");

        BoardOwnerStore.EnsureSchema(scope);
        return command switch
        {
            ChangeBoardCard change => ApplyChangeCard(scope, context, change),
            AddBoardNote note => ApplyAddNote(scope, context, note),
            _ => Refused(context, "unsupported_command")
        };
    }

    private static CommandResult ApplyChangeCard(IWriteScope scope, CommandContext context, ChangeBoardCard cmd)
    {
        var action = (cmd.Action ?? "").Trim();
        var at = cmd.At > 0 ? cmd.At : context.NowMs;
        if (action == "clear_done")
            return ClearDone(scope, context, at);

        var key = (cmd.Key ?? "").Trim();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 80 || key.Contains('\n') || key.Contains('\r'))
            return Refused(context, "bad_args");

        if (action is not ("done" or "edit" or "snooze" or "drop" or "undo"))
            return Refused(context, "bad_args");

        if (action == "edit")
        {
            if (cmd.Title is not null)
            {
                var trimmedTitle = cmd.Title.Trim();
                if (string.IsNullOrWhiteSpace(trimmedTitle) || trimmedTitle.Length > 120 ||
                    trimmedTitle.Contains('\n') || trimmedTitle.Contains('\r'))
                    return Refused(context, "bad_args");
            }
            if (cmd.Summary is not null && cmd.Summary.Length > 600)
                return Refused(context, "bad_args");
            if (cmd.State is not null && !WorkflowTransitions.ValidState(NormalizeCardState(cmd.State)))
                return Refused(context, "bad_args");
        }

        var task = BoardOwnerStore.ReadTask(scope, "local", key);
        if (task is null)
            return NoOp(context);

        return action switch
        {
            "done" => MarkDone(scope, context, task, at),
            "edit" => EditCard(scope, context, task, cmd, at),
            "snooze" => SnoozeCard(scope, context, task, at),
            "drop" => DropCard(scope, context, task, at),
            "undo" => UndoDrop(scope, context, task, at),
            _ => Refused(context, "bad_args")
        };
    }

    private static CommandResult ClearDone(IWriteScope scope, CommandContext context, long at)
    {
        var keys = scope.Query("""
            SELECT t.task_key FROM board_tasks t
            LEFT JOIN board_card_overrides o ON o.machine_id=t.machine_id AND o.task_key=t.task_key
            WHERE t.machine_id='local' AND t.state IN ('completed','failed','cancelled')
              AND o.dropped_at_ms IS NULL
            ORDER BY t.task_key
            """, r => r.Text(0));
        if (keys.Count == 0)
            return NoOp(context);

        var pending = new List<(BoardTask Task, BoardEvent Event, string Json)>(keys.Count);
        var nextSeq = scope.QueryFirst(
            "SELECT COALESCE(MAX(seq),0)+1 FROM board_events WHERE machine_id='local';",
            r => r.Long(0));
        foreach (var taskKey in keys)
        {
            var task = BoardOwnerStore.ReadTask(scope, "local", taskKey);
            if (task is null) continue;
            var steps = BoardOwnerStore.ReadSteps(scope, task.MachineId, task.TaskKey);
            var item = new BoardEvent(task.MachineId, nextSeq++, task.TaskKey, "owner_card_dropped", at, task, [], null, steps);
            var json = JsonSerializer.Serialize(item, WorkflowSchema.Default.BoardEvent);
            if (Encoding.UTF8.GetByteCount(json) > 24 * 1024)
                return Refused(context, "bad_args");
            pending.Add((task, item, json));
        }
        if (pending.Count == 0)
            return NoOp(context);

        foreach (var (task, item, json) in pending)
        {
            scope.Execute("""
                INSERT INTO board_card_overrides(machine_id, task_key, snoozed_until_ms, dropped_at_ms, updated_at)
                VALUES('local', $key, NULL, $at, $at)
                ON CONFLICT(machine_id, task_key) DO UPDATE SET dropped_at_ms=$at, updated_at=$at
                """, new SqlArg("$key", task.TaskKey), new("$at", at));
            InsertBoardEventAndPublish(scope, item, json);
        }

        return EngineJournal.Commit(scope, context, pending.Count, 0,
            [new("board.card_changed", "board", "clear_done", pending.Count, false,
                new(null, null, null, null, "clear_done", 0))], []);
    }

    private static CommandResult MarkDone(IWriteScope scope, CommandContext context, BoardTask task, long at)
    {
        if (IsDropped(scope, task.TaskKey))
            return NoOp(context);

        var next = task with
        {
            State = "completed",
            EndedAt = task.EndedAt ?? at,
            UpdatedAt = at,
            Revision = task.Revision + 1
        };

        if (!TryBuildBoardEvent(scope, next, "owner_card_changed", at, out var item, out var json))
            return Refused(context, "bad_args");

        scope.Execute("""
            UPDATE board_card_overrides SET snoozed_until_ms=NULL, updated_at=$now
            WHERE machine_id='local' AND task_key=$key
            """, new SqlArg("$now", at), new("$key", task.TaskKey));

        UpdateTaskRow(scope, next);
        InsertBoardEventAndPublish(scope, item, json);

        return EngineJournal.Commit(scope, context, next.Revision, 0,
            [new("board.card_changed", "board", task.TaskKey, next.Revision, false,
                new(null, null, null, null, "done", 0))], []);
    }

    private static CommandResult EditCard(IWriteScope scope, CommandContext context, BoardTask task, ChangeBoardCard cmd, long at)
    {
        var title = cmd.Title is null ? task.Title : cmd.Title.Trim();
        var summary = cmd.Summary ?? task.Summary;
        var state = cmd.State is null ? task.State : NormalizeCardState(cmd.State);

        if (string.IsNullOrWhiteSpace(title) || title.Length > 120 || title.Contains('\n') || title.Contains('\r') ||
            summary.Length > 600 || !WorkflowTransitions.ValidState(state))
            return Refused(context, "bad_args");

        var terminal = state is "completed" or "failed" or "cancelled";
        var next = task with
        {
            Title = title,
            Summary = summary,
            State = state,
            EndedAt = terminal ? task.EndedAt ?? at : null,
            UpdatedAt = at,
            Revision = task.Revision + 1
        };

        if (!TryBuildBoardEvent(scope, next, "owner_card_changed", at, out var item, out var json))
            return Refused(context, "bad_args");

        if (next.State != task.State)
        {
            scope.Execute("""
                UPDATE board_card_overrides SET snoozed_until_ms=NULL, updated_at=$now
                WHERE machine_id='local' AND task_key=$key
                """, new SqlArg("$now", at), new("$key", task.TaskKey));
        }

        UpdateTaskRow(scope, next);
        InsertBoardEventAndPublish(scope, item, json);

        return EngineJournal.Commit(scope, context, next.Revision, 0,
            [new("board.card_changed", "board", task.TaskKey, next.Revision, false,
                new(null, null, null, null, "edit", 0))], []);
    }

    private static CommandResult SnoozeCard(IWriteScope scope, CommandContext context, BoardTask task, long untilMs)
    {
        if (IsDropped(scope, task.TaskKey))
            return NoOp(context);

        if (!TryBuildBoardEvent(scope, task, "owner_card_snoozed", context.NowMs, out var item, out var json))
            return Refused(context, "bad_args");

        scope.Execute("""
            INSERT INTO board_card_overrides(machine_id, task_key, snoozed_until_ms, dropped_at_ms, updated_at)
            VALUES('local', $key, $until, NULL, $now)
            ON CONFLICT(machine_id, task_key) DO UPDATE SET snoozed_until_ms=$until, updated_at=$now
            WHERE dropped_at_ms IS NULL
            """, new SqlArg("$key", task.TaskKey), new("$until", untilMs), new("$now", context.NowMs));

        InsertBoardEventAndPublish(scope, item, json);

        return EngineJournal.Commit(scope, context, task.Revision, 0,
            [new("board.card_changed", "board", task.TaskKey, task.Revision, false,
                new(null, null, null, null, "snooze", 0))], []);
    }

    private static CommandResult DropCard(IWriteScope scope, CommandContext context, BoardTask task, long atMs)
    {
        if (IsDropped(scope, task.TaskKey))
            return NoOp(context);

        if (!TryBuildBoardEvent(scope, task, "owner_card_dropped", atMs, out var item, out var json))
            return Refused(context, "bad_args");

        scope.Execute("""
            INSERT INTO board_card_overrides(machine_id, task_key, snoozed_until_ms, dropped_at_ms, updated_at)
            VALUES('local', $key, NULL, $at, $at)
            ON CONFLICT(machine_id, task_key) DO UPDATE SET dropped_at_ms=$at, updated_at=$at
            WHERE dropped_at_ms IS NULL
            """, new SqlArg("$key", task.TaskKey), new("$at", atMs));

        InsertBoardEventAndPublish(scope, item, json);

        return EngineJournal.Commit(scope, context, task.Revision, 0,
            [new("board.card_changed", "board", task.TaskKey, task.Revision, false,
                new(null, null, null, null, "drop", 0))], []);
    }

    private static CommandResult UndoDrop(IWriteScope scope, CommandContext context, BoardTask task, long atMs)
    {
        if (!IsDropped(scope, task.TaskKey))
            return NoOp(context);

        if (!TryBuildBoardEvent(scope, task, "owner_card_undone", atMs, out var item, out var json))
            return Refused(context, "bad_args");

        var changed = scope.Execute("""
            UPDATE board_card_overrides SET dropped_at_ms=NULL, updated_at=$now
            WHERE machine_id='local' AND task_key=$key AND dropped_at_ms IS NOT NULL
            """, new SqlArg("$now", atMs), new("$key", task.TaskKey));
        if (changed == 0)
            return NoOp(context);

        InsertBoardEventAndPublish(scope, item, json);

        return EngineJournal.Commit(scope, context, task.Revision, 0,
            [new("board.card_changed", "board", task.TaskKey, task.Revision, false,
                new(null, null, null, null, "undo", 0))], []);
    }

    private static CommandResult ApplyAddNote(IWriteScope scope, CommandContext context, AddBoardNote cmd)
    {
        var noteId = (cmd.NoteId ?? "").Trim();
        var target = (cmd.Target ?? "").Trim();
        var body = (cmd.Body ?? "").Trim();

        if (string.IsNullOrWhiteSpace(noteId) || noteId.Length > 80 ||
            string.IsNullOrWhiteSpace(target) || target.Length > BoardOwnerStore.MaxTargetChars ||
            !(target.StartsWith("card:", StringComparison.Ordinal) ||
              target.StartsWith("session:", StringComparison.Ordinal) ||
              target.StartsWith("run:", StringComparison.Ordinal) ||
              target.StartsWith("step:", StringComparison.Ordinal)) ||
            string.IsNullOrWhiteSpace(body) || body.Length > BoardOwnerStore.MaxNoteChars)
            return Refused(context, "bad_args");

        var createdAt = cmd.CreatedAtMs > 0 ? cmd.CreatedAtMs : context.NowMs;
        BoardTask? cardTask = target.StartsWith("card:", StringComparison.Ordinal)
            ? BoardOwnerStore.ReadTask(scope, "local", target["card:".Length..])
            : null;

        BoardEvent? replayEvent = null;
        string? replayJson = null;
        if (cardTask is not null && !TryBuildBoardEvent(scope, cardTask, "owner_note_added", createdAt, out replayEvent, out replayJson))
            return Refused(context, "bad_args");

        scope.Execute("""
            INSERT INTO board_owner_notes(id, machine_id, target, body, created_at_ms)
            VALUES($id, 'local', $target, $body, $at)
            """, new SqlArg("$id", noteId), new("$target", target), new("$body", body), new("$at", createdAt));

        if (replayEvent is not null && replayJson is not null)
        {
            InsertBoardEventAndPublish(scope, replayEvent, replayJson);
        }
        else
        {
            var latestSeq = scope.QueryFirst(
                "SELECT COALESCE(MAX(seq),0) FROM board_events WHERE machine_id='local';",
                r => r.Long(0));
            var topicKey = JsonSerializer.Serialize(new[] { "local", target }, WorkflowSchema.Default.StringArray);
            scope.Publish("board", topicKey, new BoardChange("local", target, 0, latestSeq), WorkflowSchema.Default.BoardChange);
        }

        return EngineJournal.Commit(scope, context, 1, 0,
            [new("board.note_added", "board", target, 1, false,
                new(null, null, null, null, "note_added", 0))], []);
    }

    private static bool IsDropped(IWriteScope scope, string taskKey) =>
        scope.QueryFirst(
            "SELECT dropped_at_ms IS NOT NULL FROM board_card_overrides WHERE machine_id='local' AND task_key=$key",
            r => r.Long(0) != 0, new SqlArg("$key", taskKey));

    private static bool TryBuildBoardEvent(
        IWriteScope scope, BoardTask task, string kind, long occurredAt,
        out BoardEvent item, out string json)
    {
        var steps = BoardOwnerStore.ReadSteps(scope, task.MachineId, task.TaskKey);
        var seq = scope.QueryFirst(
            "SELECT COALESCE(MAX(seq),0)+1 FROM board_events WHERE machine_id=$machine;",
            r => r.Long(0), new SqlArg("$machine", task.MachineId));
        item = new BoardEvent(task.MachineId, seq, task.TaskKey, kind, occurredAt, task, [], null, steps);
        json = JsonSerializer.Serialize(item, WorkflowSchema.Default.BoardEvent);
        return Encoding.UTF8.GetByteCount(json) <= 24 * 1024;
    }

    private static void UpdateTaskRow(IWriteScope scope, BoardTask task) =>
        scope.Execute("""
            UPDATE board_tasks
            SET title=$title, summary=$summary, state=$state, ended_at=$ended, updated_at=$updated, revision=$rev
            WHERE machine_id=$machine AND task_key=$key
            """, new SqlArg("$title", task.Title), new("$summary", task.Summary), new("$state", task.State),
            new("$ended", task.EndedAt), new("$updated", task.UpdatedAt), new("$rev", task.Revision),
            new("$machine", task.MachineId), new("$key", task.TaskKey));

    private static void InsertBoardEventAndPublish(IWriteScope scope, BoardEvent item, string json)
    {
        scope.Execute("""
            INSERT INTO board_events VALUES($m,$seq,$t,$kind,$at,json_remove($json,'$.machineId','$.seq','$.taskKey','$.kind','$.occurredAt'));
            """, new SqlArg("$m", item.MachineId), new("$seq", item.Seq), new("$t", item.TaskKey),
            new("$kind", item.Kind), new("$at", item.OccurredAt), new("$json", json));
        var topicKey = JsonSerializer.Serialize(new[] { item.MachineId, item.TaskKey }, WorkflowSchema.Default.StringArray);
        scope.Publish("board", topicKey, new BoardChange(item.MachineId, item.TaskKey, item.Task.Revision, item.Seq), WorkflowSchema.Default.BoardChange);
    }

    private static string NormalizeCardState(string state) => state.Trim().ToLowerInvariant() switch
    {
        "done" => "completed",
        "needs_you" => "waiting",
        "in_review" => "running",
        var other => other
    };

    private static CommandResult NoOp(CommandContext context) =>
        new(true, false, null, context.ExpectedVersion, 0, context.Epoch);

    private static CommandResult Refused(CommandContext context, string error) =>
        new(false, false, error, context.ExpectedVersion, 0, context.Epoch);
}
