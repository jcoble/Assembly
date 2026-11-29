using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Chat.Worktrees;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Sessions;

namespace Assembly.Infrastructure.Chat.SourceControl;

internal sealed partial class SourceControlFeature
{
    internal string EngineMachine => operations.Machine;
    internal bool HasProjectRegistry => projects is not null;

    /// <summary>
    /// Enriches a remote <c>worktrees/startAgentSession</c> request on Desktop before forwarding so the owning remote
    /// host preserves project linkage and inherits the active session's or Desktop's default agent.
    /// </summary>
    internal WorktreesFeature.StartAgentSessionArgs PrepareRemoteStartAgentArgs(
        WorktreesFeature.StartAgentSessionArgs args, Func<string?>? readDefaultAgent, CancellationToken ct)
    {
        var info = !string.IsNullOrWhiteSpace(args.Session) && !FolderView.IsView(args.Session)
            ? sessions.Get(args.Session) : null;
        var mirrored = !string.IsNullOrWhiteSpace(args.Session) && !FolderView.IsView(args.Session) && info is null
            ? FindMirroredRemoteSession(args.Session, ct) : null;

        string? remoteMachine = null;
        if (!string.IsNullOrWhiteSpace(args.Session))
        {
            remoteMachine = FolderView.IsView(args.Session)
                ? views.RemoteMachine(FolderView.Parse(args.Session))
                : info?.Machine ?? mirrored?.RouteMachine;
        }
        if (remoteMachine is null && !string.IsNullOrWhiteSpace(args.ProjectId) &&
            projects?.Find(args.ProjectId) is { Removed: false } explicitProj && explicitProj.Machine != "local")
        {
            remoteMachine = explicitProj.Machine;
        }

        var effectiveProjectId = NonEmpty(args.ProjectId) ?? NonEmpty(info?.ProjectId) ?? NonEmpty(mirrored?.ProjectId);
        var effectiveProjectPath = NonEmpty(args.ProjectPath);
        if (effectiveProjectId is not null && projects is not null)
        {
            var project = projects.Find(effectiveProjectId);
            if (project is { Removed: false } && remoteMachine is not null &&
                string.Equals(project.Machine, remoteMachine, StringComparison.Ordinal))
            {
                effectiveProjectPath = project.RootPath;
            }
            else if (!string.IsNullOrWhiteSpace(args.ProjectId))
            {
                if (project is null || project.Removed)
                    throw new CallFailed("That project is gone.", "source_changed");
                throw new CallFailed("The selected project is unavailable on this owner.", "wrong_machine");
            }
            else
            {
                effectiveProjectId = null;
            }
        }

        var effectiveAgent = NonEmpty(args.Agent)
            ?? NonEmpty(info?.Agent)
            ?? NonEmpty(mirrored?.Provider)
            ?? NonEmpty(readDefaultAgent?.Invoke());

        return args with
        {
            ProjectId = effectiveProjectId,
            ProjectPath = effectiveProjectPath ?? args.ProjectPath,
            Agent = effectiveAgent,
            FromMachine = operations.Machine
        };
    }

    /// <summary>
    /// Routes a worktree read or mutation to the owning machine (local or connected remote) while enforcing
    /// <see cref="ExpectedSource"/> guards and connection-scoped cancellation.
    /// </summary>
    internal async Task<TResult> RouteWorktreeAsync<TArgs, TResult>(
        string method,
        JsonTypeInfo<TArgs> argsType,
        JsonTypeInfo<TResult> resultType,
        TArgs args,
        string? session,
        string? projectId,
        string? explicitRoot,
        ExpectedSource? assertedSource,
        CallContext call,
        bool isWrite,
        Func<string, Task<TResult>> local,
        bool preserveProjectId = false)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Forbidden.", "forbidden");
        call.Cancellation.ThrowIfCancellationRequested();
        call.Closed.ThrowIfCancellationRequested();

        if (call.ExpectedSource is not null && assertedSource is not null && call.ExpectedSource != assertedSource)
            throw new CallFailed("The session's owning machine changed.", "source_changed");
        var expected = assertedSource ?? call.ExpectedSource;
        var json = JsonSerializer.SerializeToElement(args, argsType);

        if (!string.IsNullOrWhiteSpace(session))
        {
            if (FolderView.IsView(session))
            {
                var view = FolderView.Parse(session);
                if (views.RemoteMachine(view) is { } remoteMachine)
                {
                    if (expected is not null && expected.RouteMachine != remoteMachine)
                        throw new CallFailed("The session's owning machine changed.", "source_changed");
                    if (forward is null || connections is null)
                        throw new CallFailed("This host does not own that folder.");
                    var target = await Capture(remoteMachine, null, call.Cancellation, expected);
                    call.SourceGuard = SessionRowSources.CapturedRemote(session, target.Owner.Machine, target.Live, target.EnsureCurrent);
                    return await ForwardWorktreeAsync(method, resultType,
                        RewriteWorktreeForwardArgs(json, target.Owner.Engine, rootOverride: null, clearProjectId: !preserveProjectId),
                        target, call, isWrite);
                }
                RequireLocalExpected(expected);
                var folder = view.LocalFolder();
                call.SourceGuard = new LocalReadSource(() => view.LocalFolder());
                return await local(folder);
            }

            var info = sessions.Get(session);
            if (info is null)
            {
                if (FindMirroredRemoteSession(session, call.Cancellation) is { } mirrored)
                {
                    if (expected is null || expected.RouteMachine != mirrored.RouteMachine)
                        throw new CallFailed("The session's owning machine changed.", "source_changed");
                    if (forward is null || connections is null)
                        throw new CallFailed("This host does not own that session.");
                    var mirroredTarget = await Capture(mirrored.RouteMachine, null, call.Cancellation, expected);
                    call.SourceGuard = SessionRowSources.CapturedRemote(session, mirroredTarget.Owner.Machine, mirroredTarget.Live, () =>
                    {
                        mirroredTarget.EnsureCurrent();
                        if (sessions.Get(session) is { } materialized)
                        {
                            if (materialized.Machine != mirrored.RouteMachine)
                                throw new CallFailed("The session's owning machine changed.", "source_changed");
                        }
                        else if (FindMirroredRemoteSession(session, call.Cancellation)?.RouteMachine != mirrored.RouteMachine)
                        {
                            throw new CallFailed("The session's owning machine changed.", "source_changed");
                        }
                    });
                    return await ForwardWorktreeAsync(method, resultType,
                        RewriteWorktreeForwardArgs(json, mirroredTarget.Owner.Engine, rootOverride: null, clearProjectId: !preserveProjectId),
                        mirroredTarget, call, isWrite);
                }
                if (!string.IsNullOrWhiteSpace(projectId) &&
                    projects?.Find(projectId) is { Removed: false } remoteProject && remoteProject.Machine != "local")
                {
                    if (expected is not null && expected.RouteMachine != remoteProject.Machine)
                        throw new CallFailed("The session's owning machine changed.", "source_changed");
                    if (forward is null || connections is null)
                        throw new CallFailed("This host does not own that project.");
                    var projectTarget = await Capture(remoteProject.Machine, null, call.Cancellation, expected);
                    call.SourceGuard = SessionRowSources.CapturedRemote(remoteProject.Id, projectTarget.Owner.Machine, projectTarget.Live, projectTarget.EnsureCurrent);
                    return await ForwardWorktreeAsync(method, resultType,
                        RewriteWorktreeForwardArgs(json, projectTarget.Owner.Engine,
                            rootOverride: preserveProjectId ? null : remoteProject.RootPath, clearProjectId: !preserveProjectId),
                        projectTarget, call, isWrite);
                }
                throw new CallFailed("unknown session");
            }
            if (info.Machine is null)
            {
                RequireLocalExpected(expected);
                void EnsureLocal()
                {
                    if (sessions.Get(session) is not { Machine: null })
                        throw new CallFailed("The session's owning machine changed.", "source_changed");
                    RequireLocalOwner(db, operations.Machine, session);
                }
                call.SourceGuard = new LocalReadSource(EnsureLocal);
                EnsureLocal();
                var root = ResolveLocalSessionRoot(info, session, explicitRoot, projectId);
                var answer = await local(root);
                EnsureLocal();
                return answer;
            }

            if (expected is null || expected.RouteMachine != info.Machine)
                throw new CallFailed("The session's owning machine changed.", "source_changed");
            if (forward is null || connections is null)
                throw new CallFailed("This host does not own that session.");
            var remoteTarget = await Capture(info.Machine, session, call.Cancellation, expected);
            call.SourceGuard = SessionRowSources.CapturedRemote(session, remoteTarget.Owner.Machine, remoteTarget.Live, remoteTarget.EnsureCurrent);
            return await ForwardWorktreeAsync(method, resultType,
                RewriteWorktreeForwardArgs(json, remoteTarget.Owner.Engine, rootOverride: null, clearProjectId: !preserveProjectId),
                remoteTarget, call, isWrite);
        }

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var project = projects?.Find(projectId);
            if (project is null || project.Removed)
                throw new CallFailed("That project is gone.", "source_changed");
            if (project.Machine != "local")
            {
                if (expected is not null && expected.RouteMachine != project.Machine)
                    throw new CallFailed("The session's owning machine changed.", "source_changed");
                if (forward is null || connections is null)
                    throw new CallFailed("This host does not own that project.");
                var target = await Capture(project.Machine, null, call.Cancellation, expected);
                call.SourceGuard = SessionRowSources.CapturedRemote(project.Id, target.Owner.Machine, target.Live, target.EnsureCurrent);
                return await ForwardWorktreeAsync(method, resultType,
                    RewriteWorktreeForwardArgs(json, target.Owner.Engine,
                        rootOverride: preserveProjectId ? null : project.RootPath, clearProjectId: !preserveProjectId),
                    target, call, isWrite);
            }
            RequireLocalExpected(expected);
            return await local(project.RootPath);
        }

        if (string.IsNullOrWhiteSpace(explicitRoot))
            throw new CallBadArguments("A session, projectId, or root folder is required.");
        RequireLocalExpected(expected);
        return await local(ValidateExplicitRoot(explicitRoot));
    }

    internal Task<bool> IsRemoteWorktreeTargetAsync(string? session, string? projectId, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(session))
        {
            if (FolderView.IsView(session))
                return Task.FromResult(views.RemoteMachine(FolderView.Parse(session)) is not null);
            if (sessions.Get(session) is { } known)
                return Task.FromResult(known.Machine is not null);
            if (FindMirroredRemoteSession(session, ct) is not null)
                return Task.FromResult(true);
        }
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var project = projects?.Find(projectId);
            return Task.FromResult(project is { Removed: false } && project.Machine != "local");
        }
        return Task.FromResult(false);
    }

    private (string RouteMachine, string? ProjectId, string? Provider)? FindMirroredRemoteSession(string sessionId, CancellationToken ct)
    {
        if (db.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='engine_mirror_row'", row => row.Long(0), ct) == 0)
            return null;
        var rows = db.Query("""
            SELECT m.name,
              CASE WHEN json_type(r.row_json,'$.projectId')='text' THEN json_extract(r.row_json,'$.projectId') END,
              CASE WHEN json_type(r.row_json,'$.provider')='text' THEN json_extract(r.row_json,'$.provider') END
            FROM engine_mirror_row r
            JOIN engine_mirror m ON m.machine=r.machine AND m.generation=r.generation AND m.state='live'
            WHERE r.entity_kind='session' AND r.entity_id=$id
            LIMIT 1
            """,
            row => (row.Text(0), row.IsNull(1) ? null : row.Text(1), row.IsNull(2) ? null : row.Text(2)),
            ct, new SqlArg("$id", sessionId));
        return rows.Count > 0 ? rows[0] : null;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void RequireLocalExpected(ExpectedSource? expected)
    {
        if (expected is not null && (expected.Machine != operations.Machine || expected.Generation != 0 || expected.RouteMachine is not null))
            throw new CallFailed("The session's owning machine changed.", "source_changed");
    }

    private string ResolveLocalSessionRoot(Assembly.Domain.Sessions.SessionInfo info, string sessionId, string? explicitRoot, string? projectId)
    {
        var candidateProjectId = NonEmpty(projectId) ?? NonEmpty(info.ProjectId);
        if (candidateProjectId is not null &&
            projects?.Find(candidateProjectId) is { Removed: false, Machine: "local" } project &&
            Directory.Exists(project.RootPath))
            return project.RootPath;
        try
        {
            var sessionRoot = SessionPaths.RootOf(sessions, sessionId);
            if (Directory.Exists(sessionRoot)) return sessionRoot;
        }
        catch (CallFailed)
        {
            if (string.IsNullOrWhiteSpace(explicitRoot)) throw;
        }
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return ValidateExplicitRoot(explicitRoot);
        return SessionPaths.RootOf(sessions, sessionId);
    }

    private static string ValidateExplicitRoot(string rawRoot)
    {
        if (!Path.IsPathFullyQualified(rawRoot) ||
            rawRoot.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(part => part is "." or ".."))
            throw new CallBadArguments("Worktree root must be an absolute path.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawRoot));
        if (!Directory.Exists(full))
            throw new CallFailed("Worktree root does not exist.");
        return full;
    }

    private async Task<TResult> ForwardWorktreeAsync<TResult>(string method, JsonTypeInfo<TResult> resultType,
        JsonElement json, GitTarget target, CallContext call, bool isWrite)
    {
        using var sourceStop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation,
            call.SourceGuard?.Changed ?? CancellationToken.None);
        target.EnsureCurrent();
        JsonElement answer;
        try
        {
            answer = await forward!.CallAsync(target.Owner.Engine, "worktrees", method, json, false,
                sourceStop.Token, target.Owner.Socket, target.Owner.Binding, target.Live, false);
        }
        catch (MachineUnreachable error) when (isWrite && error.MayHaveBeenSent)
        {
            throw new CallUncertain(target.Owner.Engine);
        }
        var result = answer.Deserialize(resultType)
            ?? throw new CallFailed("The owning machine returned an invalid worktree result.");
        try { target.EnsureCurrent(); }
        catch (Exception) when (isWrite) { throw new CallUncertain(target.Owner.Engine); }
        return result;
    }

    private static JsonElement RewriteWorktreeForwardArgs(JsonElement args, string engineMachine,
        string? rootOverride, bool clearProjectId)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            var wroteRoot = false;
            foreach (var property in args.EnumerateObject())
            {
                if (property.Name == "expectedSource") continue;
                if (clearProjectId && property.Name == "projectId") continue;
                if (rootOverride is not null && property.Name == "root")
                {
                    writer.WriteString("root", rootOverride);
                    wroteRoot = true;
                    continue;
                }
                property.WriteTo(writer);
            }
            if (rootOverride is not null && !wroteRoot)
                writer.WriteString("root", rootOverride);
            writer.WritePropertyName("expectedSource");
            JsonSerializer.Serialize(writer, new ExpectedSource(engineMachine, 0, null), SourceControlJson.Default.ExpectedSource);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(bytes.ToArray());
        return document.RootElement.Clone();
    }
}
