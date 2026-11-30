using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Features.Workflows.Contracts;

namespace Assembly.Application.Features.Workflows;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(BoardChangeCardArgs))]
[JsonSerializable(typeof(BoardChangeCardResult))]
[JsonSerializable(typeof(BoardAddNoteArgs))]
[JsonSerializable(typeof(BoardOwnerNote))]
[JsonSerializable(typeof(BoardAddNoteResult))]
[JsonSerializable(typeof(BoardCardOverride))]
[JsonSerializable(typeof(BoardOwnerStateArgs))]
[JsonSerializable(typeof(BoardOwnerStateResult))]
internal sealed partial class BoardOwnerJson : JsonSerializerContext;

/// <summary>
/// Atomic SQLite persistence for owner Build Board mutations (<c>board/changeCard</c>, <c>board/addNote</c>) and
/// SQL-windowed reads (<c>board/ownerState</c>). Every write publishes a <c>board</c> topic delta via
/// <see cref="IWriteScope.Publish"/> so subscribers only observe committed state.
/// </summary>
public sealed class BoardOwnerStore(IAppDatabase db, TimeProvider time)
{
    internal const int MaxNoteChars = 280;
    internal const int MaxTargetChars = 200;
    internal const int MaxNotesPerTarget = 3;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS board_card_overrides(
          machine_id TEXT NOT NULL,
          task_key TEXT NOT NULL,
          snoozed_until_ms INTEGER,
          dropped_at_ms INTEGER,
          updated_at INTEGER NOT NULL,
          PRIMARY KEY(machine_id, task_key));
        CREATE TABLE IF NOT EXISTS board_owner_notes(
          id TEXT NOT NULL PRIMARY KEY,
          machine_id TEXT NOT NULL,
          target TEXT NOT NULL,
          body TEXT NOT NULL,
          created_at_ms INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS board_owner_notes_target
          ON board_owner_notes(machine_id, target, created_at_ms DESC, id DESC);
        """;

    public static BoardOwnerStore Open(IAppDatabase db, TimeProvider time)
    {
        db.Writer.Write("board.owner.schema", scope => scope.Execute(SchemaSql));
        return new BoardOwnerStore(db, time);
    }

    public BoardChangeCardResult ChangeCard(IWriteScope scope, BoardChangeCardArgs args)
    {
        var machine = NormalizeMachine(args.MachineId);
        var action = (args.Action ?? "").Trim();
        var now = args.At > 0 ? args.At : time.GetUtcNow().ToUnixTimeMilliseconds();

        if (action == "clear_done")
            return ClearDone(scope, machine, now);

        ValidateKey(args.Key);
        var key = args.Key.Trim();
        var task = ReadTask(scope, machine, key);
        if (task is null)
            return new BoardChangeCardResult(false, machine, key, action);

        return action switch
        {
            "done" => MarkDone(scope, task, now),
            "edit" => EditCard(scope, task, args, now),
            "snooze" => SnoozeCard(scope, machine, key, task.Revision, now),
            "drop" => DropCard(scope, machine, key, task.Revision, now),
            "undo" => UndoDrop(scope, machine, key, task.Revision, now),
            _ => throw new CallBadArguments($"Unknown board card action '{action}'.")
        };
    }

    public BoardAddNoteResult AddNote(IWriteScope scope, BoardAddNoteArgs args)
    {
        var machine = NormalizeMachine(args.MachineId);
        var target = (args.Target ?? "").Trim();
        if (string.IsNullOrEmpty(target) || target.Length > MaxTargetChars ||
            !(target.StartsWith("card:", StringComparison.Ordinal) ||
              target.StartsWith("session:", StringComparison.Ordinal) ||
              target.StartsWith("run:", StringComparison.Ordinal) ||
              target.StartsWith("step:", StringComparison.Ordinal)))
            throw new CallBadArguments("Note target must start with card:, session:, run:, or step:.");

        var body = (args.Body ?? "").Trim();
        if (string.IsNullOrEmpty(body) || body.Length > MaxNoteChars)
            throw new CallBadArguments($"Owner notes must be 1 to {MaxNoteChars} characters.");

        var createdAt = args.NowMs > 0 ? args.NowMs : time.GetUtcNow().ToUnixTimeMilliseconds();
        var id = Guid.NewGuid().ToString("D");

        scope.Execute("""
            INSERT INTO board_owner_notes(id, machine_id, target, body, created_at_ms)
            VALUES($id, $machine, $target, $body, $at)
            """, new SqlArg("$id", id), new("$machine", machine), new("$target", target), new("$body", body), new("$at", createdAt));

        var note = new BoardOwnerNote(id, machine, target, body, createdAt);
        var topicKey = JsonSerializer.Serialize(new[] { machine, target }, WorkflowSchema.Default.StringArray);
        var latestSeq = scope.QueryFirst("SELECT COALESCE(MAX(seq),0) FROM board_events WHERE machine_id=$machine;",
            r => r.Long(0), new SqlArg("$machine", machine));
        scope.Publish("board", topicKey, new BoardChange(machine, target, 0, latestSeq), WorkflowSchema.Default.BoardChange);
        return new BoardAddNoteResult(true, note);
    }

    public BoardOwnerStateResult ReadOwnerState(string? machineId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var filterMachine = string.IsNullOrWhiteSpace(machineId) ? null : machineId.Trim();
        using var scope = db.OpenSnapshot(ct);

        var overrides = scope.Query("""
            SELECT machine_id, task_key, snoozed_until_ms, dropped_at_ms
            FROM board_card_overrides
            WHERE ($machine IS NULL OR machine_id=$machine)
              AND (snoozed_until_ms IS NOT NULL OR dropped_at_ms IS NOT NULL)
            ORDER BY machine_id, task_key
            """, r => new BoardCardOverride(
                r.Text(0),
                r.Text(1),
                r.IsNull(2) ? null : r.Long(2),
                r.IsNull(3) ? null : r.Long(3)),
            new SqlArg("$machine", filterMachine));

        var notes = scope.Query("""
            SELECT id, machine_id, target, body, created_at_ms FROM (
              SELECT id, machine_id, target, body, created_at_ms,
                     ROW_NUMBER() OVER (PARTITION BY machine_id, target ORDER BY created_at_ms DESC, id DESC) AS place
              FROM board_owner_notes
              WHERE $machine IS NULL OR machine_id=$machine
            ) WHERE place <= $cap
            ORDER BY machine_id, target, created_at_ms DESC, id DESC
            """, r => new BoardOwnerNote(r.Text(0), r.Text(1), r.Text(2), r.Text(3), r.Long(4)),
            new SqlArg("$machine", filterMachine), new("$cap", MaxNotesPerTarget));

        return new BoardOwnerStateResult(overrides, notes);
    }

    private BoardChangeCardResult ClearDone(IWriteScope scope, string machine, long now)
    {
        var keys = scope.Query("""
            SELECT t.task_key FROM board_tasks t
            LEFT JOIN board_card_overrides o ON o.machine_id=t.machine_id AND o.task_key=t.task_key
            WHERE t.machine_id=$machine AND t.state IN ('completed','failed','cancelled')
              AND o.dropped_at_ms IS NULL
            """, r => r.Text(0), new SqlArg("$machine", machine));
        if (keys.Count == 0)
            return new BoardChangeCardResult(false, machine, "", "clear_done");

        foreach (var taskKey in keys)
        {
            scope.Execute("""
                INSERT INTO board_card_overrides(machine_id, task_key, snoozed_until_ms, dropped_at_ms, updated_at)
                VALUES($machine, $key, NULL, $at, $at)
                ON CONFLICT(machine_id, task_key) DO UPDATE SET dropped_at_ms=$at, updated_at=$at
                """, new SqlArg("$machine", machine), new("$key", taskKey), new("$at", now));
        }

        PublishDelta(scope, machine, keys[0], 0);
        return new BoardChangeCardResult(true, machine, "", "clear_done");
    }

    private BoardChangeCardResult MarkDone(IWriteScope scope, BoardTask task, long now)
    {
        var isDropped = scope.QueryFirst(
            "SELECT dropped_at_ms IS NOT NULL FROM board_card_overrides WHERE machine_id=$machine AND task_key=$key",
            r => r.Long(0) != 0, new SqlArg("$machine", task.MachineId), new("$key", task.TaskKey));
        if (isDropped) return new BoardChangeCardResult(false, task.MachineId, task.TaskKey, "done");

        var next = task with
        {
            State = "completed",
            EndedAt = task.EndedAt ?? now,
            UpdatedAt = now,
            Revision = task.Revision + 1
        };

        scope.Execute("""
            UPDATE board_card_overrides SET snoozed_until_ms=NULL, updated_at=$now
            WHERE machine_id=$machine AND task_key=$key
            """, new SqlArg("$now", now), new("$machine", task.MachineId), new("$key", task.TaskKey));

        CommitTaskUpdate(scope, next, now);
        return new BoardChangeCardResult(true, task.MachineId, task.TaskKey, "done");
    }

    private BoardChangeCardResult EditCard(IWriteScope scope, BoardTask task, BoardChangeCardArgs args, long now)
    {
        var title = args.Title is null ? task.Title : args.Title.Trim();
        var summary = args.Summary ?? task.Summary;
        var state = args.State is null ? task.State : NormalizeCardState(args.State);

        if (string.IsNullOrWhiteSpace(title) || title.Length > 120 || title.Contains('\n') || title.Contains('\r'))
            throw new CallBadArguments("Card title must be one line of 1 to 120 characters.");
        if (summary.Length > 600)
            throw new CallBadArguments("Card summary must be at most 600 characters.");
        if (!WorkflowTransitions.ValidState(state))
            throw new CallBadArguments($"Unsupported card state '{args.State}'.");

        var terminal = state is "completed" or "failed" or "cancelled";
        var next = task with
        {
            Title = title,
            Summary = summary,
            State = state,
            EndedAt = terminal ? task.EndedAt ?? now : null,
            UpdatedAt = now,
            Revision = task.Revision + 1
        };

        if (next.State != task.State)
        {
            scope.Execute("""
                UPDATE board_card_overrides SET snoozed_until_ms=NULL, updated_at=$now
                WHERE machine_id=$machine AND task_key=$key
                """, new SqlArg("$now", now), new("$machine", task.MachineId), new("$key", task.TaskKey));
        }

        CommitTaskUpdate(scope, next, now);
        return new BoardChangeCardResult(true, task.MachineId, task.TaskKey, "edit");
    }

    private BoardChangeCardResult SnoozeCard(IWriteScope scope, string machine, string key, long revision, long untilMs)
    {
        var isDropped = scope.QueryFirst(
            "SELECT dropped_at_ms IS NOT NULL FROM board_card_overrides WHERE machine_id=$machine AND task_key=$key",
            r => r.Long(0) != 0, new SqlArg("$machine", machine), new("$key", key));
        if (isDropped) return new BoardChangeCardResult(false, machine, key, "snooze");

        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        scope.Execute("""
            INSERT INTO board_card_overrides(machine_id, task_key, snoozed_until_ms, dropped_at_ms, updated_at)
            VALUES($machine, $key, $until, NULL, $now)
            ON CONFLICT(machine_id, task_key) DO UPDATE SET snoozed_until_ms=$until, updated_at=$now
            WHERE dropped_at_ms IS NULL
            """, new SqlArg("$machine", machine), new("$key", key), new("$until", untilMs), new("$now", now));

        PublishDelta(scope, machine, key, revision);
        return new BoardChangeCardResult(true, machine, key, "snooze");
    }

    private BoardChangeCardResult DropCard(IWriteScope scope, string machine, string key, long revision, long atMs)
    {
        var existing = scope.QueryFirst(
            "SELECT dropped_at_ms FROM board_card_overrides WHERE machine_id=$machine AND task_key=$key",
            r => r.IsNull(0) ? (long?)null : r.Long(0), new SqlArg("$machine", machine), new("$key", key));
        if (existing is not null)
            return new BoardChangeCardResult(false, machine, key, "drop");

        scope.Execute("""
            INSERT INTO board_card_overrides(machine_id, task_key, snoozed_until_ms, dropped_at_ms, updated_at)
            VALUES($machine, $key, NULL, $at, $at)
            ON CONFLICT(machine_id, task_key) DO UPDATE SET dropped_at_ms=$at, updated_at=$at
            WHERE dropped_at_ms IS NULL
            """, new SqlArg("$machine", machine), new("$key", key), new("$at", atMs));

        PublishDelta(scope, machine, key, revision);
        return new BoardChangeCardResult(true, machine, key, "drop");
    }

    private BoardChangeCardResult UndoDrop(IWriteScope scope, string machine, string key, long revision, long nowMs)
    {
        var changed = scope.Execute("""
            UPDATE board_card_overrides SET dropped_at_ms=NULL, updated_at=$now
            WHERE machine_id=$machine AND task_key=$key AND dropped_at_ms IS NOT NULL
            """, new SqlArg("$now", nowMs), new("$machine", machine), new("$key", key));
        if (changed == 0)
            return new BoardChangeCardResult(false, machine, key, "undo");

        PublishDelta(scope, machine, key, revision);
        return new BoardChangeCardResult(true, machine, key, "undo");
    }

    private static void CommitTaskUpdate(IWriteScope scope, BoardTask task, long now)
    {
        var steps = scope.QueryFirst(
            "SELECT json_extract(payload_json,'$.steps') FROM board_events WHERE machine_id=$machine AND task_key=$task ORDER BY seq DESC LIMIT 1;",
            r => r.IsNull(0) ? null : JsonSerializer.Deserialize(r.Text(0), WorkflowSchema.Default.IReadOnlyListBoardStep),
            new SqlArg("$machine", task.MachineId), new("$task", task.TaskKey));

        var seq = scope.QueryFirst(
            "SELECT COALESCE(MAX(seq),0)+1 FROM board_events WHERE machine_id=$machine;",
            r => r.Long(0), new SqlArg("$machine", task.MachineId));

        var item = new BoardEvent(task.MachineId, seq, task.TaskKey, "owner_card_changed", now, task, [], null, steps);
        var json = JsonSerializer.Serialize(item, WorkflowSchema.Default.BoardEvent);
        if (Encoding.UTF8.GetByteCount(json) > 24 * 1024)
            throw new CallBadArguments("Updated card payload exceeds maximum size.");

        scope.Execute("""
            UPDATE board_tasks
            SET title=$title, summary=$summary, state=$state, ended_at=$ended, updated_at=$updated, revision=$rev
            WHERE machine_id=$machine AND task_key=$key
            """, new SqlArg("$title", task.Title), new("$summary", task.Summary), new("$state", task.State),
            new("$ended", task.EndedAt), new("$updated", task.UpdatedAt), new("$rev", task.Revision),
            new("$machine", task.MachineId), new("$key", task.TaskKey));

        scope.Execute("""
            INSERT INTO board_events VALUES($m,$seq,$t,$kind,$at,json_remove($json,'$.machineId','$.seq','$.taskKey','$.kind','$.occurredAt'));
            """, new SqlArg("$m", item.MachineId), new("$seq", item.Seq), new("$t", item.TaskKey),
            new("$kind", item.Kind), new("$at", item.OccurredAt), new("$json", json));

        var topicKey = JsonSerializer.Serialize(new[] { item.MachineId, item.TaskKey }, WorkflowSchema.Default.StringArray);
        scope.Publish("board", topicKey, new BoardChange(item.MachineId, item.TaskKey, item.Task.Revision, item.Seq), WorkflowSchema.Default.BoardChange);
    }

    private static void PublishDelta(IWriteScope scope, string machine, string taskKey, long revision)
    {
        var seq = scope.QueryFirst("SELECT COALESCE(MAX(seq),0) FROM board_events WHERE machine_id=$machine;",
            r => r.Long(0), new SqlArg("$machine", machine));
        var topicKey = JsonSerializer.Serialize(new[] { machine, taskKey }, WorkflowSchema.Default.StringArray);
        scope.Publish("board", topicKey, new BoardChange(machine, taskKey, revision, seq), WorkflowSchema.Default.BoardChange);
    }

    private static BoardTask? ReadTask(IWriteScope scope, string machine, string key) =>
        scope.QueryFirst(
            "SELECT " + WorkflowQueries.TaskRow + " FROM board_tasks t WHERE machine_id=$machine AND task_key=$task;",
            r => JsonSerializer.Deserialize(r.Text(0), WorkflowSchema.Default.BoardTask)!,
            new SqlArg("$machine", machine), new("$task", key));

    private static string NormalizeMachine(string? machineId)
    {
        var trimmed = string.IsNullOrWhiteSpace(machineId) ? "local" : machineId.Trim();
        return trimmed.Length <= 120 ? trimmed : throw new CallBadArguments("Invalid machine identifier.");
    }

    private static void ValidateKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 80 || key.Contains('\n') || key.Contains('\r'))
            throw new CallBadArguments("Card key must be one line of 1 to 80 characters.");
    }

    private static string NormalizeCardState(string state) => state.Trim().ToLowerInvariant() switch
    {
        "done" => "completed",
        "needs_you" => "waiting",
        "in_review" => "running",
        var other => other
    };
}
