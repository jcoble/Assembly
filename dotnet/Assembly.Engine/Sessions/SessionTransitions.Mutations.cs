using System.Text.Json;
using Assembly.Application.Common.Database;
using Assembly.Engine.Contracts;
using Assembly.Engine.Persistence;

namespace Assembly.Engine.Sessions;

public static partial class SessionTransitions
{
    private static CommandResult MoveProject(IWriteScope scope, CommandContext context, Session current, MoveSessionProject command)
    {
        if (context.Actor.Kind is not (ActorKind.Window or ActorKind.System))
            return Refused(context, "forbidden", current);
        if (command.ProjectId is not null && string.IsNullOrWhiteSpace(command.ProjectId))
            return Refused(context, "bad_args", current);
        if (current.ProjectId == command.ProjectId)
            return new(true, false, null, current.Version, 0, current.Epoch);
        scope.Execute("UPDATE engine_session SET project_id=$project,version=version+1,updated_ms=$now WHERE id=$id",
            new SqlArg("$project", command.ProjectId), new("$id", context.EntityId), new("$now", context.NowMs));
        return EngineJournal.Commit(scope, context, current.Version + 1, current.Epoch,
            [new("session.changed", "session", context.EntityId, current.Version + 1, false,
                new(context.EntityId, current.RunId, null, current.ParentId, current.State, current.Epoch))], []);
    }

    /// <summary>
    /// Removes a set of sessions and all Engine descendants/runs/steps/needs/messages referencing them inside one
    /// transaction, respecting SQLite foreign-key constraints and recording deletion events on the Engine stream.
    /// </summary>
    internal static IReadOnlyList<string> DeleteTree(IWriteScope scope, IReadOnlyList<string> rootSessionIds, long nowMs)
    {
        var seeds = rootSessionIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (seeds.Length == 0) return [];

        var seedJson = JsonSerializer.Serialize<IReadOnlyList<string>>(seeds, EngineJson.Default.IReadOnlyListString);
        List<string> allIds = TableExists(scope, "engine_session")
            ? scope.Query("""
                WITH RECURSIVE tree(id) AS (
                  SELECT id FROM engine_session WHERE id IN (SELECT value FROM json_each($seeds))
                  UNION
                  SELECT e.id FROM engine_session e JOIN tree t ON e.parent_id = t.id
                )
                SELECT DISTINCT id FROM tree
                """, row => row.Text(0), new SqlArg("$seeds", seedJson))
            : [];

        if (allIds.Count > 0)
            DeleteEngineSessionTree(scope, allIds, nowMs);

        var mirrorSeeds = seeds.Concat(allIds).Distinct(StringComparer.Ordinal).ToArray();
        var mirrorJson = JsonSerializer.Serialize<IReadOnlyList<string>>(mirrorSeeds, EngineJson.Default.IReadOnlyListString);
        List<string> mirroredIds = [];
        if (TableExists(scope, "engine_mirror_row"))
        {
            mirroredIds = scope.Query("""
                SELECT DISTINCT entity_id FROM engine_mirror_row
                WHERE entity_kind='session' AND entity_id IN (SELECT value FROM json_each($ids))
                """, row => row.Text(0), new SqlArg("$ids", mirrorJson));
            scope.Execute("""
                DELETE FROM engine_mirror_row
                WHERE (entity_kind='session' AND entity_id IN (SELECT value FROM json_each($ids)))
                   OR (entity_kind='needs_me' AND json_extract(row_json,'$.sessionId') IN (SELECT value FROM json_each($ids)))
                """, new SqlArg("$ids", mirrorJson));
        }

        return allIds.Concat(mirroredIds).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static void DeleteEngineSessionTree(IWriteScope scope, IReadOnlyList<string> allIds, long nowMs)
    {
        var idsJson = JsonSerializer.Serialize(allIds, EngineJson.Default.IReadOnlyListString);
        var runIds = TableExists(scope, "engine_run")
            ? scope.Query("SELECT id FROM engine_run WHERE owner_session_id IN (SELECT value FROM json_each($ids))",
                row => row.Text(0), new SqlArg("$ids", idsJson))
            : [];
        var runsJson = JsonSerializer.Serialize<IReadOnlyList<string>>(runIds, EngineJson.Default.IReadOnlyListString);
        var stepIds = runIds.Count > 0 && TableExists(scope, "engine_step")
            ? scope.Query("SELECT id FROM engine_step WHERE run_id IN (SELECT value FROM json_each($runs))",
                row => row.Text(0), new SqlArg("$runs", runsJson))
            : [];
        var stepsJson = JsonSerializer.Serialize<IReadOnlyList<string>>(stepIds, EngineJson.Default.IReadOnlyListString);
        var needIds = TableExists(scope, "engine_needs_me")
            ? scope.Query("""
                SELECT id FROM engine_needs_me
                WHERE session_id IN (SELECT value FROM json_each($ids))
                   OR addressee_session_id IN (SELECT value FROM json_each($ids))
                   OR run_id IN (SELECT value FROM json_each($runs))
                   OR step_id IN (SELECT value FROM json_each($steps))
                """, row => row.Text(0), new SqlArg("$ids", idsJson), new("$runs", runsJson), new("$steps", stepsJson))
            : [];
        var needsJson = JsonSerializer.Serialize<IReadOnlyList<string>>(needIds, EngineJson.Default.IReadOnlyListString);
        var localMachine = TableExists(scope, "engine_meta") && TableExists(scope, "engine_event")
            ? scope.QueryFirst("SELECT machine_id FROM engine_meta WHERE singleton=1", row => row.Text(0))
            : null;
        var deletedEvents = localMachine is null
            ? []
            : CollectDeletedEvents(scope, localMachine, idsJson, runsJson, stepsJson, needsJson,
                runIds.Count > 0, stepIds.Count > 0, needIds.Count > 0);

        scope.Execute("UPDATE engine_session SET run_id=NULL WHERE id IN (SELECT value FROM json_each($ids)) OR run_id IN (SELECT value FROM json_each($runs))",
            new SqlArg("$ids", idsJson), new("$runs", runsJson));
        if (TableExists(scope, "engine_step"))
        {
            scope.Execute("UPDATE engine_step SET session_id=NULL WHERE session_id IN (SELECT value FROM json_each($ids))", new SqlArg("$ids", idsJson));
            if (stepIds.Count > 0 && ColumnExists(scope, "engine_step", "workspace_id"))
                scope.Execute("UPDATE engine_step SET workspace_id=NULL WHERE id IN (SELECT value FROM json_each($steps))", new SqlArg("$steps", stepsJson));
        }
        if (runIds.Count > 0 && TableExists(scope, "engine_run"))
            scope.Execute("UPDATE engine_run SET pr_id=NULL WHERE id IN (SELECT value FROM json_each($runs))", new SqlArg("$runs", runsJson));
        if (needIds.Count > 0 && TableExists(scope, "engine_sign_in"))
            scope.Execute("UPDATE engine_sign_in SET origin_need_id=NULL WHERE origin_need_id IN (SELECT value FROM json_each($needs))", new SqlArg("$needs", needsJson));

        if (stepIds.Count > 0)
        {
            if (TableExists(scope, "engine_step_fact"))
                scope.Execute("DELETE FROM engine_step_fact WHERE step_id IN (SELECT value FROM json_each($steps))", new SqlArg("$steps", stepsJson));
            if (TableExists(scope, "engine_step_attempt"))
                scope.Execute("DELETE FROM engine_step_attempt WHERE step_id IN (SELECT value FROM json_each($steps))", new SqlArg("$steps", stepsJson));
            if (TableExists(scope, "engine_step_dependency"))
                scope.Execute("DELETE FROM engine_step_dependency WHERE step_id IN (SELECT value FROM json_each($steps)) OR dependency_id IN (SELECT value FROM json_each($steps))",
                    new SqlArg("$steps", stepsJson));
        }

        if (TableExists(scope, "engine_workflow_policy"))
            scope.Execute("""
                DELETE FROM engine_workflow_policy
                WHERE run_id IN (SELECT value FROM json_each($runs))
                   OR step_id IN (SELECT value FROM json_each($steps))
                   OR need_id IN (SELECT value FROM json_each($needs))
                """, new SqlArg("$runs", runsJson), new("$steps", stepsJson), new("$needs", needsJson));
        if (TableExists(scope, "engine_workflow_receipt"))
            scope.Execute("""
                DELETE FROM engine_workflow_receipt
                WHERE session_id IN (SELECT value FROM json_each($ids))
                   OR run_id IN (SELECT value FROM json_each($runs))
                   OR step_id IN (SELECT value FROM json_each($steps))
                """, new SqlArg("$ids", idsJson), new("$runs", runsJson), new("$steps", stepsJson));
        if (TableExists(scope, "engine_workflow_history"))
            scope.Execute("DELETE FROM engine_workflow_history WHERE run_id IN (SELECT value FROM json_each($runs)) OR step_id IN (SELECT value FROM json_each($steps))",
                new SqlArg("$runs", runsJson), new("$steps", stepsJson));
        if (TableExists(scope, "engine_workflow_workspace"))
            scope.Execute("DELETE FROM engine_workflow_workspace WHERE run_id IN (SELECT value FROM json_each($runs)) OR step_id IN (SELECT value FROM json_each($steps))",
                new SqlArg("$runs", runsJson), new("$steps", stepsJson));
        if (TableExists(scope, "engine_workflow_snapshot"))
            scope.Execute("DELETE FROM engine_workflow_snapshot WHERE run_id IN (SELECT value FROM json_each($runs))", new SqlArg("$runs", runsJson));
        if (TableExists(scope, "engine_workflow_start"))
            scope.Execute("DELETE FROM engine_workflow_start WHERE owner_id IN (SELECT value FROM json_each($ids)) OR run_id IN (SELECT value FROM json_each($runs))",
                new SqlArg("$ids", idsJson), new("$runs", runsJson));

        if (TableExists(scope, "engine_outbox"))
            scope.Execute("DELETE FROM engine_outbox WHERE session_id IN (SELECT value FROM json_each($ids)) OR run_id IN (SELECT value FROM json_each($runs))",
                new SqlArg("$ids", idsJson), new("$runs", runsJson));
        if (needIds.Count > 0 && TableExists(scope, "engine_needs_me"))
            scope.Execute("DELETE FROM engine_needs_me WHERE id IN (SELECT value FROM json_each($needs))", new SqlArg("$needs", needsJson));
        if (TableExists(scope, "engine_message"))
            scope.Execute("""
                DELETE FROM engine_message
                WHERE from_session_id IN (SELECT value FROM json_each($ids))
                   OR to_session_id IN (SELECT value FROM json_each($ids))
                   OR run_id IN (SELECT value FROM json_each($runs))
                   OR step_id IN (SELECT value FROM json_each($steps))
                """, new SqlArg("$ids", idsJson), new("$runs", runsJson), new("$steps", stepsJson));
        if (TableExists(scope, "engine_handoff"))
            scope.Execute("DELETE FROM engine_handoff WHERE session_id IN (SELECT value FROM json_each($ids))", new SqlArg("$ids", idsJson));
        if (TableExists(scope, "engine_tool_call"))
            scope.Execute("""
                DELETE FROM engine_tool_call
                WHERE session_id IN (SELECT value FROM json_each($ids))
                   OR run_id IN (SELECT value FROM json_each($runs))
                   OR step_id IN (SELECT value FROM json_each($steps))
                """, new SqlArg("$ids", idsJson), new("$runs", runsJson), new("$steps", stepsJson));
        if (TableExists(scope, "engine_usage"))
            scope.Execute("""
                DELETE FROM engine_usage
                WHERE session_id IN (SELECT value FROM json_each($ids))
                   OR run_id IN (SELECT value FROM json_each($runs))
                   OR step_id IN (SELECT value FROM json_each($steps))
                """, new SqlArg("$ids", idsJson), new("$runs", runsJson), new("$steps", stepsJson));
        if (TableExists(scope, "engine_pr_observation"))
            scope.Execute("DELETE FROM engine_pr_observation WHERE session_id IN (SELECT value FROM json_each($ids)) OR run_id IN (SELECT value FROM json_each($runs))",
                new SqlArg("$ids", idsJson), new("$runs", runsJson));
        if (TableExists(scope, "engine_pr"))
        {
            if (ColumnExists(scope, "engine_pr", "owner_session_id"))
                scope.Execute("DELETE FROM engine_pr WHERE run_id IN (SELECT value FROM json_each($runs)) OR owner_session_id IN (SELECT value FROM json_each($ids))",
                    new SqlArg("$runs", runsJson), new("$ids", idsJson));
            else if (runIds.Count > 0)
                scope.Execute("DELETE FROM engine_pr WHERE run_id IN (SELECT value FROM json_each($runs))", new SqlArg("$runs", runsJson));
        }
        if (stepIds.Count > 0 && TableExists(scope, "engine_step"))
            scope.Execute("DELETE FROM engine_step WHERE id IN (SELECT value FROM json_each($steps))", new SqlArg("$steps", stepsJson));
        if (runIds.Count > 0 && TableExists(scope, "engine_run"))
            scope.Execute("DELETE FROM engine_run WHERE id IN (SELECT value FROM json_each($runs))", new SqlArg("$runs", runsJson));

        scope.Execute("UPDATE engine_session SET parent_id=NULL WHERE id IN (SELECT value FROM json_each($ids))", new SqlArg("$ids", idsJson));
        scope.Execute("DELETE FROM engine_session WHERE id IN (SELECT value FROM json_each($ids))", new SqlArg("$ids", idsJson));

        if (localMachine is not null && deletedEvents.Count > 0)
        {
            var context = new CommandContext(Guid.NewGuid(), localMachine, new(ActorKind.Window, "owner"),
                allIds[0], 0, 0, nowMs);
            EngineJournal.Commit(scope, context, 0, 0, deletedEvents, []);
        }
    }

    private static List<EventDraft> CollectDeletedEvents(IWriteScope scope, string machine, string idsJson, string runsJson,
        string stepsJson, string needsJson, bool hasRuns, bool hasSteps, bool hasNeeds)
    {
        List<EventDraft> drafts = [];
        if (hasNeeds && TableExists(scope, "engine_needs_me"))
            drafts.AddRange(scope.Query("""
                SELECT id, version, session_id, run_id, step_id FROM engine_needs_me
                WHERE machine=$machine AND id IN (SELECT value FROM json_each($needs)) ORDER BY id
                """, row => new EventDraft("needs_me.deleted", "needs_me", row.Text(0), checked(row.Long(1) + 1), false,
                    new(row.Text(2), OptionalText(row, 3), OptionalText(row, 4), null, "deleted", null)),
                new SqlArg("$machine", machine), new("$needs", needsJson)));
        if (TableExists(scope, "engine_message"))
            drafts.AddRange(scope.Query("""
                SELECT id, version, to_session_id, run_id, step_id FROM engine_message
                WHERE machine=$machine AND (
                    from_session_id IN (SELECT value FROM json_each($ids))
                    OR to_session_id IN (SELECT value FROM json_each($ids))
                    OR run_id IN (SELECT value FROM json_each($runs))
                    OR step_id IN (SELECT value FROM json_each($steps)))
                ORDER BY id
                """, row => new EventDraft("message.deleted", "message", row.Text(0), checked(row.Long(1) + 1), false,
                    new(row.Text(2), OptionalText(row, 3), OptionalText(row, 4), null, "deleted", null)),
                new SqlArg("$machine", machine), new("$ids", idsJson), new("$runs", runsJson), new("$steps", stepsJson)));
        if (TableExists(scope, "engine_handoff"))
            drafts.AddRange(scope.Query("""
                SELECT h.id, h.version, h.session_id, s.run_id FROM engine_handoff h
                LEFT JOIN engine_session s ON s.id = h.session_id
                WHERE h.machine=$machine AND h.session_id IN (SELECT value FROM json_each($ids)) ORDER BY h.id
                """, row => new EventDraft("handoff.deleted", "handoff", row.Text(0), checked(row.Long(1) + 1), false,
                    new(row.Text(2), OptionalText(row, 3), null, null, "deleted", null)),
                new SqlArg("$machine", machine), new("$ids", idsJson)));
        if (TableExists(scope, "engine_pr_observation"))
            drafts.AddRange(scope.Query("""
                SELECT id, version, session_id, run_id, step_id FROM engine_pr_observation
                WHERE machine=$machine AND (session_id IN (SELECT value FROM json_each($ids)) OR run_id IN (SELECT value FROM json_each($runs)))
                ORDER BY id
                """, row => new EventDraft("pr_observation.deleted", "pr_observation", row.Text(0), checked(row.Long(1) + 1), false,
                    new(row.Text(2), OptionalText(row, 3), OptionalText(row, 4), null, "deleted", null)),
                new SqlArg("$machine", machine), new("$ids", idsJson), new("$runs", runsJson)));
        if (TableExists(scope, "engine_pr"))
        {
            if (ColumnExists(scope, "engine_pr", "owner_session_id"))
                drafts.AddRange(scope.Query("""
                    SELECT id, version, owner_session_id, run_id FROM engine_pr
                    WHERE machine=$machine AND (run_id IN (SELECT value FROM json_each($runs)) OR owner_session_id IN (SELECT value FROM json_each($ids)))
                    ORDER BY id
                    """, row => new EventDraft("pr.deleted", "pr", row.Text(0), checked(row.Long(1) + 1), false,
                        new(OptionalText(row, 2), OptionalText(row, 3), null, null, "deleted", null)),
                    new SqlArg("$machine", machine), new("$runs", runsJson), new("$ids", idsJson)));
            else if (hasRuns)
                drafts.AddRange(scope.Query("""
                    SELECT id, version, run_id FROM engine_pr
                    WHERE machine=$machine AND run_id IN (SELECT value FROM json_each($runs)) ORDER BY id
                    """, row => new EventDraft("pr.deleted", "pr", row.Text(0), checked(row.Long(1) + 1), false,
                        new(null, OptionalText(row, 2), null, null, "deleted", null)),
                    new SqlArg("$machine", machine), new("$runs", runsJson)));
        }
        if (hasSteps && TableExists(scope, "engine_step"))
            drafts.AddRange(scope.Query("""
                SELECT id, version, session_id, run_id FROM engine_step
                WHERE machine=$machine AND id IN (SELECT value FROM json_each($steps)) ORDER BY id
                """, row => new EventDraft("step.deleted", "step", row.Text(0), checked(row.Long(1) + 1), false,
                    new(OptionalText(row, 2), row.Text(3), row.Text(0), null, "deleted", null)),
                new SqlArg("$machine", machine), new("$steps", stepsJson)));
        if (hasRuns && TableExists(scope, "engine_run"))
            drafts.AddRange(scope.Query("""
                SELECT id, version, owner_session_id FROM engine_run
                WHERE machine=$machine AND id IN (SELECT value FROM json_each($runs)) ORDER BY id
                """, row => new EventDraft("run.deleted", "run", row.Text(0), checked(row.Long(1) + 1), false,
                    new(row.Text(2), row.Text(0), null, null, "deleted", null)),
                new SqlArg("$machine", machine), new("$runs", runsJson)));
        drafts.AddRange(scope.Query("""
            SELECT id, version, run_id, parent_id, epoch FROM engine_session
            WHERE machine=$machine AND id IN (SELECT value FROM json_each($ids)) ORDER BY id
            """, row => new EventDraft("session.deleted", "session", row.Text(0), checked(row.Long(1) + 1), false,
                new(row.Text(0), OptionalText(row, 2), null, OptionalText(row, 3), "deleted", row.Long(4))),
            new SqlArg("$machine", machine), new("$ids", idsJson)));
        return drafts;
    }

    private static string? OptionalText(IRow row, int index) => row.IsNull(index) ? null : row.Text(index);

    private static bool TableExists(IReadScope scope, string name) =>
        scope.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name",
            row => row.Long(0), new SqlArg("$name", name)) > 0;

    private static bool ColumnExists(IReadScope scope, string table, string column) =>
        scope.Query($"PRAGMA table_info({table})", row => row.Text(1)).Any(name => string.Equals(name, column, StringComparison.Ordinal));
}
