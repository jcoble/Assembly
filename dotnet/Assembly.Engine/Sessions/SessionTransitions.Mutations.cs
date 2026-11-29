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
    /// transaction, respecting SQLite foreign-key constraints.
    /// </summary>
    internal static IReadOnlyList<string> DeleteTree(IWriteScope scope, IReadOnlyList<string> rootSessionIds)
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
            DeleteEngineSessionTree(scope, allIds);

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

    private static void DeleteEngineSessionTree(IWriteScope scope, IReadOnlyList<string> allIds)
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
    }

    private static bool TableExists(IReadScope scope, string name) =>
        scope.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name",
            row => row.Long(0), new SqlArg("$name", name)) > 0;

    private static bool ColumnExists(IReadScope scope, string table, string column) =>
        scope.Query($"PRAGMA table_info({table})", row => row.Text(1)).Any(name => string.Equals(name, column, StringComparison.Ordinal));
}
