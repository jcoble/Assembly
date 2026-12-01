using System.Text.Json;
using System.Text.Json.Serialization;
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
/// Schema, SQL-windowed reads (<c>board/ownerState</c>), and remote mirror replay projection for owner
/// Build Board state. Authoritative mutations execute strictly through <c>Assembly.Engine.Board.BoardTransitions</c>.
/// </summary>
public sealed class BoardOwnerStore(IAppDatabase db)
{
    public const int MaxNoteChars = 280;
    public const int MaxTargetChars = 200;
    public const int MaxNotesPerTarget = 3;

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

    public static void EnsureSchema(IWriteScope scope) => scope.Execute(SchemaSql);

    public static BoardOwnerStore Open(IAppDatabase db, TimeProvider? _ = null)
    {
        db.Writer.Write("board.owner.schema", scope => scope.Execute(SchemaSql));
        return new BoardOwnerStore(db);
    }

    public static BoardTask? ReadTask(IReadScope scope, string machine, string key) =>
        scope.QueryFirst(
            "SELECT " + WorkflowQueries.TaskRow + " FROM board_tasks t WHERE machine_id=$machine AND task_key=$task;",
            r => JsonSerializer.Deserialize(r.Text(0), WorkflowSchema.Default.BoardTask)!,
            new SqlArg("$machine", machine), new("$task", key));

    public static IReadOnlyList<BoardStep>? ReadSteps(IReadScope scope, string machine, string key) =>
        scope.QueryFirst(
            "SELECT json_extract(payload_json,'$.steps') FROM board_events WHERE machine_id=$machine AND task_key=$task ORDER BY seq DESC LIMIT 1;",
            r => r.IsNull(0) ? null : JsonSerializer.Deserialize(r.Text(0), WorkflowSchema.Default.IReadOnlyListBoardStep),
            new SqlArg("$machine", machine), new("$task", key));

    /// <summary>Projects replayed remote owner-override events into desktop's local mirror table.</summary>
    public static void ApplyReplayedEvent(IWriteScope scope, BoardEvent item)
    {
        if (item.Kind is not ("owner_card_dropped" or "owner_card_undone" or "owner_card_changed"))
            return;
        if (scope.QueryFirst(
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='board_card_overrides'",
            r => r.Long(0)) == 0)
            return;

        switch (item.Kind)
        {
            case "owner_card_dropped":
                scope.Execute("""
                    INSERT INTO board_card_overrides(machine_id, task_key, snoozed_until_ms, dropped_at_ms, updated_at)
                    VALUES($machine, $key, NULL, $at, $at)
                    ON CONFLICT(machine_id, task_key) DO UPDATE SET dropped_at_ms=$at, updated_at=$at
                    """, new SqlArg("$machine", item.MachineId), new("$key", item.TaskKey), new("$at", item.OccurredAt));
                break;
            case "owner_card_undone":
                scope.Execute("""
                    UPDATE board_card_overrides SET dropped_at_ms=NULL, updated_at=$at
                    WHERE machine_id=$machine AND task_key=$key
                    """, new SqlArg("$machine", item.MachineId), new("$key", item.TaskKey), new("$at", item.OccurredAt));
                break;
            case "owner_card_changed":
                scope.Execute("""
                    UPDATE board_card_overrides SET snoozed_until_ms=NULL, updated_at=$at
                    WHERE machine_id=$machine AND task_key=$key
                    """, new SqlArg("$machine", item.MachineId), new("$key", item.TaskKey), new("$at", item.OccurredAt));
                break;
        }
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
}
