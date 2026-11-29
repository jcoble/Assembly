using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Engine;
using Assembly.Application.Common.Projects;
using Assembly.Domain.Sessions;

namespace Assembly.Application.Features.Chat.Sessions.Rail;

/// <summary>
/// Owner-driven Session Rail mutations and reads: rename, pin, move-to-project, main orchestrator, delete, and
/// provider CLI resume command. Keeps local SQLite, Engine state, remote owners, and topics consistent.
/// </summary>
internal sealed class SessionRailMutations(
    SessionStore store,
    IAppDatabase db,
    TimeProvider time,
    IProjectRoots? projects = null,
    IProjectUse? projectUse = null,
    ISessionRailEngine? railEngine = null,
    ISessionRailRemote? remote = null,
    Func<string, CancellationToken, Task>? recordFirstUse = null,
    Func<IReadOnlyList<string>, CancellationToken, Task>? stopLocalRuns = null,
    Func<IReadOnlyList<AgentDescriptor>>? configuredAgents = null,
    string? owningMachine = null)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private const string ProjectOnceTriggerSql = """
        CREATE TRIGGER IF NOT EXISTS session_project_once
        BEFORE UPDATE OF project_id ON session_info
        WHEN OLD.project_id IS NOT NULL AND NEW.project_id IS NOT OLD.project_id
        BEGIN SELECT RAISE(ABORT, 'a session''s project never changes'); END;
        """;

    public async Task<Func<IWriteScope, SessionsFeature.RenameResult>> PrepareRenameAsync(
        SessionsFeature.RenameArgs args, CallContext call)
    {
        RequireOwner(call);
        var title = NormalizeTitle(args.Title);
        var expected = ResolveExpectedSource(args.ExpectedSource, call);
        var session = await EnsureKnownSessionAsync(args.Session, call.Cancellation);
        ValidateSessionSource(session, expected, call.Cancellation);

        if (session.Machine is { } route)
        {
            if (remote is null) throw new CallFailed("Remote session rename is unavailable.", "configuration_unavailable");
            await remote.RenameAsync(route, args.Session, title, expected, call);
        }

        var exactUtf8 = StrictUtf8.GetBytes(title);
        return scope =>
        {
            call.Cancellation.ThrowIfCancellationRequested();
            call.SourceGuard?.EnsureCurrent();
            var current = store.Get(scope, args.Session) ?? throw new CallFailed("unknown session", "not_found");
            scope.Execute("""
                UPDATE session_info SET title = CAST($title AS TEXT), title_source = 'user'
                WHERE session_id = $id
                """, new SqlArg("$title", exactUtf8), new("$id", args.Session));
            if (current.Machine is null)
                railEngine?.Titled(scope, args.Session, title, exactUtf8);
            PublishSession(scope, args.Session);
            return new SessionsFeature.RenameResult(true, title);
        };
    }

    public async Task<Func<IWriteScope, SessionsFeature.SetPinnedResult>> PrepareSetPinnedAsync(
        SessionsFeature.SetPinnedArgs args, CallContext call)
    {
        RequireOwner(call);
        var expected = ResolveExpectedSource(args.ExpectedSource, call);
        var session = await EnsureKnownSessionAsync(args.Session, call.Cancellation);
        ValidateSessionSource(session, expected, call.Cancellation);

        return scope =>
        {
            call.Cancellation.ThrowIfCancellationRequested();
            var current = store.Get(scope, args.Session) ?? throw new CallFailed("unknown session", "not_found");
            var existing = scope.QueryFirst("SELECT pinned_at FROM session_info WHERE session_id=$id",
                row => row.IsNull(0) ? (long?)null : row.Long(0), new SqlArg("$id", current.SessionId));
            long? nextPinnedAt = args.Pinned ? existing ?? NowMs() : null;
            scope.Execute("UPDATE session_info SET pinned_at=$at WHERE session_id=$id",
                new SqlArg("$at", nextPinnedAt), new("$id", current.SessionId));
            PublishSession(scope, current.SessionId);
            return new SessionsFeature.SetPinnedResult(true, nextPinnedAt);
        };
    }

    public async Task<Func<IWriteScope, SessionsFeature.MoveProjectResult>> PrepareMoveToProjectAsync(
        SessionsFeature.MoveProjectArgs args, CallContext call)
    {
        RequireOwner(call);
        var expected = ResolveExpectedSource(args.ExpectedSource, call);
        if (args.ProjectId is not null && string.IsNullOrWhiteSpace(args.ProjectId))
            throw new CallBadArguments("projectId must be null or a non-empty project id.");

        var session = await EnsureKnownSessionAsync(args.Session, call.Cancellation);
        ValidateSessionSource(session, expected, call.Cancellation);

        ProjectRoot? destination = null;
        if (args.ProjectId is { } targetProjectId && projects is not null)
        {
            destination = projects.Find(targetProjectId);
            if (destination is null || destination.Removed)
                throw new KeyNotFoundException("That project is gone.");
            var sessionMachine = session.Machine ?? "local";
            if (!string.Equals(destination.Machine, sessionMachine, StringComparison.Ordinal))
                throw new CallFailed("The session and destination project must exist on the same machine.", "wrong_machine");
        }

        if (session.Machine is { } route)
        {
            if (remote is null) throw new CallFailed("Remote session move is unavailable.", "configuration_unavailable");
            await remote.MoveToProjectAsync(route, args.Session, args.ProjectId, expected, call);
        }

        return scope =>
        {
            call.Cancellation.ThrowIfCancellationRequested();
            call.SourceGuard?.EnsureCurrent();
            var current = store.Get(scope, args.Session) ?? throw new CallFailed("unknown session", "not_found");
            ProjectRoot? committedProject = null;
            if (args.ProjectId is { } projectId && projects is not null)
            {
                committedProject = projects.Find(scope, projectId);
                if (committedProject is null || committedProject.Removed)
                    throw new KeyNotFoundException("That project is gone.");
                var sessionMachine = current.Machine ?? "local";
                if (!string.Equals(committedProject.Machine, sessionMachine, StringComparison.Ordinal))
                    throw new CallFailed("The session and destination project must exist on the same machine.", "wrong_machine");
            }

            UpdateSessionProject(scope, current, args.ProjectId, committedProject?.RootPath);
            if (current.Machine is null)
                railEngine?.MoveProject(scope, current.SessionId, args.ProjectId);
            if (committedProject is not null)
                projectUse?.Touched(scope, committedProject.Id);
            PublishSession(scope, current.SessionId);
            return new SessionsFeature.MoveProjectResult(true, args.ProjectId);
        };
    }

    public async Task<Func<IWriteScope, SessionsFeature.SetMainOrchestratorResult>> PrepareSetMainOrchestratorAsync(
        SessionsFeature.SetMainOrchestratorArgs args, CallContext call)
    {
        RequireOwner(call);
        var expected = ResolveExpectedSource(args.ExpectedSource, call);
        var session = await EnsureKnownSessionAsync(args.Session, call.Cancellation);
        ValidateSessionSource(session, expected, call.Cancellation);

        if (args.Enabled && session.ParentSessionId is not null)
            throw new CallBadArguments("Only a top-level session can be the main orchestrator.");

        return scope =>
        {
            call.Cancellation.ThrowIfCancellationRequested();
            var current = store.Get(scope, args.Session) ?? throw new CallFailed("unknown session", "not_found");
            if (args.Enabled && current.ParentSessionId is not null)
                throw new CallBadArguments("Only a top-level session can be the main orchestrator.");

            List<string> cleared = [];
            long? nextOrchestratorAt;
            if (args.Enabled)
            {
                cleared = scope.Query(
                    "SELECT session_id FROM session_info WHERE orchestrator_at IS NOT NULL AND session_id <> $id",
                    row => row.Text(0), new SqlArg("$id", current.SessionId));
                if (cleared.Count > 0)
                    scope.Execute("UPDATE session_info SET orchestrator_at = NULL WHERE orchestrator_at IS NOT NULL AND session_id <> $id",
                        new SqlArg("$id", current.SessionId));
                var existing = scope.QueryFirst("SELECT orchestrator_at FROM session_info WHERE session_id=$id",
                    row => row.IsNull(0) ? (long?)null : row.Long(0), new SqlArg("$id", current.SessionId));
                nextOrchestratorAt = existing ?? NowMs();
                scope.Execute("UPDATE session_info SET orchestrator_at=$at WHERE session_id=$id",
                    new SqlArg("$at", nextOrchestratorAt), new("$id", current.SessionId));
            }
            else
            {
                nextOrchestratorAt = null;
                scope.Execute("UPDATE session_info SET orchestrator_at=NULL WHERE session_id=$id",
                    new SqlArg("$id", current.SessionId));
            }

            foreach (var otherId in cleared)
                PublishSession(scope, otherId);
            PublishSession(scope, current.SessionId);
            return new SessionsFeature.SetMainOrchestratorResult(true, nextOrchestratorAt);
        };
    }

    public async Task<Func<IWriteScope, SessionsFeature.DeleteResult>> PrepareDeleteAsync(
        SessionsFeature.DeleteArgs args, CallContext call)
    {
        RequireOwner(call);
        var expected = ResolveExpectedSource(args.ExpectedSource, call);
        var session = store.Get(args.Session);
        string? routeMachine = session?.Machine;
        if (session is null && remote is not null)
            routeMachine = await remote.FindMirroredRouteMachineAsync(args.Session, call.Cancellation);

        var hasLocalEngine = session is null && routeMachine is null && ExistsInLocalEngine(args.Session, call.Cancellation);
        if (session is null && routeMachine is null && !hasLocalEngine)
            return _ => new SessionsFeature.DeleteResult(true, false, []);

        ValidateRouteSource(routeMachine, expected, call.Cancellation);

        IReadOnlyList<string> remoteDeleted = [];
        if (routeMachine is not null)
        {
            if (remote is null) throw new CallFailed("Remote session delete is unavailable.", "configuration_unavailable");
            remoteDeleted = await remote.DeleteAsync(routeMachine, args.Session, expected, call);
        }
        else
        {
            var localTree = FindLocalDescendantIds([args.Session], call.Cancellation);
            if (stopLocalRuns is not null && localTree.Count > 0)
                await stopLocalRuns(localTree, call.Cancellation);
        }

        return scope =>
        {
            call.Cancellation.ThrowIfCancellationRequested();
            call.SourceGuard?.EnsureCurrent();
            var seeds = remoteDeleted.Count > 0
                ? remoteDeleted.Append(args.Session).Distinct(StringComparer.Ordinal).ToArray()
                : [args.Session];
            var deleted = DeleteInScope(scope, seeds);
            return new SessionsFeature.DeleteResult(true, deleted.Count > 0, deleted);
        };
    }

    public async Task<SessionsFeature.ResumeCommandResult> ReadResumeCommandAsync(
        SessionsFeature.ResumeCommandArgs args, CallContext call)
    {
        RequireOwner(call);
        var expected = ResolveExpectedSource(args.ExpectedSource, call);
        var session = store.Get(args.Session);
        string? routeMachine = session?.Machine;
        if (session is null && remote is not null)
            routeMachine = await remote.FindMirroredRouteMachineAsync(args.Session, call.Cancellation);

        if (routeMachine is not null)
        {
            ValidateRouteSource(routeMachine, expected, call.Cancellation);
            if (remote is null) throw new CallFailed("Remote resume command lookup is unavailable.", "configuration_unavailable");
            var forwarded = await remote.ResumeCommandAsync(routeMachine, args.Session, expected, call);
            return new SessionsFeature.ResumeCommandResult(forwarded.Command, forwarded.NativeSessionId, forwarded.Folder, forwarded.Agent);
        }

        ValidateRouteSource(null, expected, call.Cancellation);
        var identity = railEngine?.ReadNativeIdentity(args.Session, call.Cancellation) ?? (null, null, null);
        if (session is null && identity.Provider is null)
            throw new KeyNotFoundException("unknown session");

        var agent = session?.Agent ?? identity.Provider!;
        var nativeId = !string.IsNullOrWhiteSpace(identity.ProviderSessionId)
            ? identity.ProviderSessionId.Trim()
            : !string.IsNullOrWhiteSpace(session?.AcpSessionId) ? session.AcpSessionId.Trim() : null;
        var folder = !string.IsNullOrWhiteSpace(identity.Folder)
            ? identity.Folder.Trim()
            : !string.IsNullOrWhiteSpace(session?.CheckoutRoot) ? session.CheckoutRoot.Trim()
            : !string.IsNullOrWhiteSpace(session?.WorkingFolder) ? session.WorkingFolder.Trim()
            : session is not null ? store.Root(session) : null;

        var descriptors = configuredAgents?.Invoke() ?? [];
        var command = FormatResumeCommand(agent, nativeId, folder, descriptors);
        return new SessionsFeature.ResumeCommandResult(command, nativeId, folder, agent);
    }

    /// <summary>Stops live local turns for any local sessions in <paramref name="rootIds"/> and their descendants.</summary>
    public async Task StopLocalSessionTreesAsync(IReadOnlyList<string> rootIds, CancellationToken ct)
    {
        if (stopLocalRuns is null || rootIds.Count == 0) return;
        var allIds = FindLocalDescendantIds(rootIds, ct);
        if (allIds.Count > 0)
            await stopLocalRuns(allIds, ct);
    }

    /// <summary>Deletes every session in <paramref name="rootSessionIds"/> and all of their descendants inside one transaction.</summary>
    public IReadOnlyList<string> DeleteInScope(IWriteScope scope, IReadOnlyList<string> rootSessionIds)
    {
        var seeds = rootSessionIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (seeds.Length == 0) return [];

        var seedJson = JsonSerializer.Serialize<IReadOnlyList<string>>(seeds, SessionsJson.Default.IReadOnlyListString);
        var infoTree = scope.Query("""
            WITH RECURSIVE tree(id) AS (
              SELECT session_id FROM session_info WHERE session_id IN (SELECT value FROM json_each($seeds))
              UNION
              SELECT s.session_id FROM session_info s JOIN tree t ON s.parent_session_id = t.id
            )
            SELECT DISTINCT id FROM tree
            """, row => row.Text(0), new SqlArg("$seeds", seedJson));

        var combinedSeeds = seeds.Concat(infoTree).Distinct(StringComparer.Ordinal).ToArray();
        var engineTree = railEngine is not null
            ? railEngine.DeleteSessionTree(scope, combinedSeeds)
            : DeleteEngineMirrorFallback(scope, combinedSeeds);

        var allIds = infoTree.Concat(engineTree).Distinct(StringComparer.Ordinal).ToArray();
        if (allIds.Length == 0) return [];

        var idsJson = JsonSerializer.Serialize<IReadOnlyList<string>>(allIds, SessionsJson.Default.IReadOnlyListString);
        var existed = scope.Query(
            "SELECT session_id FROM session_info WHERE session_id IN (SELECT value FROM json_each($ids))",
            row => row.Text(0), new SqlArg("$ids", idsJson));

        DeleteIfTableExists(scope, "tool_terminal_refs", "DELETE FROM tool_terminal_refs WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "acp_terminal_details", "DELETE FROM acp_terminal_details WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "tool_details", "DELETE FROM tool_details WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "rows", "DELETE FROM rows WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "sessions", "DELETE FROM sessions WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "remote_tool_details", "DELETE FROM remote_tool_details WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "remote_rows", "DELETE FROM remote_rows WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "remote_history", "DELETE FROM remote_history WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "session_draft", "DELETE FROM session_draft WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "session_config", "DELETE FROM session_config WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "session_commands", "DELETE FROM session_commands WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "helper_messages", "DELETE FROM helper_messages WHERE from_session IN (SELECT value FROM json_each($ids)) OR to_session IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "session_handle", "DELETE FROM session_handle WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        DeleteIfTableExists(scope, "workspace_snapshot", "DELETE FROM workspace_snapshot WHERE session_id IN (SELECT value FROM json_each($ids))", idsJson);
        scope.Execute("DELETE FROM session_info WHERE session_id IN (SELECT value FROM json_each($ids))", new SqlArg("$ids", idsJson));

        var deleted = existed.Concat(engineTree).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in deleted)
        {
            scope.Publish(SessionsFeature.Topic, id, (SessionItem)null!, SessionsJson.Default.SessionItem);
            scope.Publish(SessionsFeature.RailTopic, id, new SessionsFeature.RailChange(id), SessionsJson.Default.RailChange);
        }
        return deleted;
    }

    internal static string? FormatResumeCommand(string agent, string? nativeSessionId, string? folder, IReadOnlyList<AgentDescriptor> agents)
    {
        if (string.IsNullOrWhiteSpace(nativeSessionId)) return null;
        var id = nativeSessionId.Trim();
        var descriptor = agents.FirstOrDefault(item => string.Equals(item.Id, agent, StringComparison.Ordinal));
        var vendorFamily = descriptor?.VendorFamily ?? agent;
        var limitKind = AccountContext.ContextLimitKind(vendorFamily);
        var glyph = ProviderGlyph.Of(vendorFamily);
        var executable = !string.IsNullOrWhiteSpace(descriptor?.Cli)
            ? descriptor.Cli.Trim()
            : glyph == "icons/rocket.svg" ? "agy" : agent;
        if (string.IsNullOrWhiteSpace(executable)) return null;

        var quotedExec = ShellQuote(executable);
        var quotedId = ShellQuote(id);
        var command = limitKind switch
        {
            ContextLimitSource.JsonAutoCompactWindow => $"{quotedExec} --resume {quotedId}",
            ContextLimitSource.TomlAutoCompactLimit => $"{quotedExec} resume {quotedId}",
            _ => glyph == "icons/rocket.svg"
                ? $"{quotedExec} --conversation {quotedId}"
                : !string.IsNullOrWhiteSpace(descriptor?.Cli) ? $"{quotedExec} --resume {quotedId}" : null
        };
        if (command is null) return null;
        if (string.IsNullOrWhiteSpace(folder)) return command;
        return $"cd {ShellQuote(folder.Trim())} && {command}";
    }

    internal static string ShellQuote(string value)
    {
        if (value.Length > 0 && value.All(IsShellSafe)) return value;
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static bool IsShellSafe(char ch) =>
        ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '@' or '%' or '+' or '=' or ':' or ',' or '.' or '/' or '-';

    private void UpdateSessionProject(IWriteScope scope, SessionInfo current, string? projectId, string? projectRootPath)
    {
        var hasTrigger = scope.QueryFirst(
            "SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='session_project_once'",
            row => row.Long(0)) > 0;
        var bypassTrigger = hasTrigger && current.ProjectId is not null && current.ProjectId != projectId;
        if (bypassTrigger)
            scope.Execute("DROP TRIGGER session_project_once;");
        try
        {
            var isBare = projectId is null ? 1 : 0;
            if (current.Machine is null && !string.IsNullOrWhiteSpace(projectRootPath))
            {
                scope.Execute("""
                    UPDATE session_info SET project_id=$project, is_bare=$bare, repo_url=$repo
                    WHERE session_id=$id
                    """, new SqlArg("$project", projectId), new("$bare", isBare), new("$repo", projectRootPath), new("$id", current.SessionId));
            }
            else
            {
                scope.Execute("UPDATE session_info SET project_id=$project, is_bare=$bare WHERE session_id=$id",
                    new SqlArg("$project", projectId), new("$bare", isBare), new("$id", current.SessionId));
            }
        }
        finally
        {
            if (bypassTrigger)
                scope.Execute(ProjectOnceTriggerSql);
        }
    }

    private async Task<SessionInfo> EnsureKnownSessionAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new CallBadArguments("A session id is required.");
        if (store.Get(sessionId) is { } known) return known;
        if (recordFirstUse is not null)
        {
            try { await recordFirstUse(sessionId, ct); }
            catch (CallFailed error) when (error.Reason == "source_changed") { }
        }
        return store.Get(sessionId) ?? throw new CallFailed("unknown session", "not_found");
    }

    private IReadOnlyList<string> FindLocalDescendantIds(IReadOnlyList<string> seeds, CancellationToken ct)
    {
        var clean = seeds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (clean.Length == 0) return [];
        var json = JsonSerializer.Serialize<IReadOnlyList<string>>(clean, SessionsJson.Default.IReadOnlyListString);
        return db.Query("""
            WITH RECURSIVE tree(id) AS (
              SELECT session_id FROM session_info WHERE session_id IN (SELECT value FROM json_each($seeds)) AND machine IS NULL
              UNION
              SELECT s.session_id FROM session_info s JOIN tree t ON s.parent_session_id = t.id WHERE s.machine IS NULL
            )
            SELECT DISTINCT id FROM tree
            """, row => row.Text(0), ct, new SqlArg("$seeds", json));
    }

    private bool ExistsInLocalEngine(string sessionId, CancellationToken ct) =>
        railEngine?.ReadNativeIdentity(sessionId, ct).Provider is not null;

    private static IReadOnlyList<string> DeleteEngineMirrorFallback(IWriteScope scope, IReadOnlyList<string> seeds)
    {
        var idsJson = JsonSerializer.Serialize(seeds, SessionsJson.Default.IReadOnlyListString);
        if (TableExists(scope, "engine_mirror_row"))
        {
            var mirrored = scope.Query(
                "SELECT DISTINCT entity_id FROM engine_mirror_row WHERE entity_kind='session' AND entity_id IN (SELECT value FROM json_each($ids))",
                row => row.Text(0), new SqlArg("$ids", idsJson));
            scope.Execute("""
                DELETE FROM engine_mirror_row
                WHERE (entity_kind='session' AND entity_id IN (SELECT value FROM json_each($ids)))
                   OR (entity_kind='needs_me' AND json_extract(row_json,'$.sessionId') IN (SELECT value FROM json_each($ids)))
                """, new SqlArg("$ids", idsJson));
            return mirrored;
        }
        return [];
    }

    private static void DeleteIfTableExists(IWriteScope scope, string table, string sql, string idsJson)
    {
        if (TableExists(scope, table))
            scope.Execute(sql, new SqlArg("$ids", idsJson));
    }

    private static bool TableExists(IReadScope scope, string name) =>
        scope.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name",
            row => row.Long(0), new SqlArg("$name", name)) > 0;

    private void PublishSession(IWriteScope scope, string sessionId)
    {
        if (store.Get(scope, sessionId) is not { } session) return;
        var item = store.Item(scope, session);
        scope.Publish(SessionsFeature.Topic, session.SessionId, item, SessionsJson.Default.SessionItem,
            keyedOnly: session.ParentSessionId is not null && !session.Helper);
        scope.Publish(SessionsFeature.RailTopic, session.SessionId,
            new SessionsFeature.RailChange(session.SessionId), SessionsJson.Default.RailChange);
    }

    private void ValidateSessionSource(SessionInfo session, ExpectedSource? expected, CancellationToken ct) =>
        ValidateRouteSource(session.Machine, expected, ct);

    private void ValidateRouteSource(string? routeMachine, ExpectedSource? expected, CancellationToken ct)
    {
        if (expected is null) return;
        if (routeMachine is null)
        {
            if (expected.RouteMachine is not null || expected.Generation != 0 ||
                (owningMachine is not null && expected.Machine != owningMachine))
                throw new CallFailed("The selected session source changed.", "source_changed");
            return;
        }
        if (expected.RouteMachine != routeMachine)
            throw new CallFailed("The selected session source changed.", "source_changed");
        if (db.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='engine_mirror'", row => row.Long(0), ct) > 0)
        {
            var live = db.QueryFirst(
                "SELECT COUNT(*) FROM engine_mirror WHERE name=$route AND machine=$m AND generation=$g AND state='live'",
                row => row.Long(0), ct,
                new SqlArg("$route", routeMachine), new("$m", expected.Machine), new("$g", expected.Generation));
            if (live != 1)
                throw new CallFailed("The selected session source changed.", "source_changed");
        }
    }

    private static ExpectedSource? ResolveExpectedSource(ExpectedSource? argsSource, CallContext call)
    {
        if (argsSource is not null && call.ExpectedSource is not null && argsSource != call.ExpectedSource)
            throw new CallBadArguments("The session source arguments contradict the frame.");
        return argsSource ?? call.ExpectedSource;
    }

    private static string NormalizeTitle(string raw)
    {
        var title = (raw ?? "").Trim();
        if (title.Length == 0)
            throw new CallBadArguments("A session title is required.");
        if (title.Length > 200)
            throw new CallBadArguments("Session title must be 200 characters or fewer.");
        if (title.Any(ch => ch is '\r' or '\n' or '\0' or '\u0085' or '\u2028' or '\u2029'))
            throw new CallBadArguments("Session title must be a single line.");
        return title;
    }

    private static void RequireOwner(CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw new CallFailed("Forbidden.", "forbidden");
        call.Cancellation.ThrowIfCancellationRequested();
        call.Closed.ThrowIfCancellationRequested();
    }

    private long NowMs() => time.GetUtcNow().ToUnixTimeMilliseconds();
}
