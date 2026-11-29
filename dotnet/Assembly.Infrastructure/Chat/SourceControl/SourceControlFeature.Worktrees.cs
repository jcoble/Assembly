using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Sessions;

namespace Assembly.Infrastructure.Chat.SourceControl;

internal sealed partial class SourceControlFeature
{
    internal string EngineMachine => operations.Machine;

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
        Func<string, Task<TResult>> local)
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
                        RewriteWorktreeForwardArgs(json, target.Owner.Engine, rootOverride: null, clearProjectId: true),
                        target, call, isWrite);
                }
                RequireLocalExpected(expected);
                var folder = view.LocalFolder();
                call.SourceGuard = new LocalReadSource(() => view.LocalFolder());
                return await local(folder);
            }

            var info = sessions.Get(session) ?? throw new CallFailed("unknown session");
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
                var root = ResolveLocalSessionRoot(info, session, explicitRoot);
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
                RewriteWorktreeForwardArgs(json, remoteTarget.Owner.Engine, rootOverride: null, clearProjectId: true),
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
                    RewriteWorktreeForwardArgs(json, target.Owner.Engine, rootOverride: project.RootPath, clearProjectId: true),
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

    internal async Task<bool> IsRemoteWorktreeTargetAsync(string? session, string? projectId)
    {
        if (!string.IsNullOrWhiteSpace(session))
        {
            if (FolderView.IsView(session))
                return views.RemoteMachine(FolderView.Parse(session)) is not null;
            return sessions.Get(session)?.Machine is not null;
        }
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var project = projects?.Find(projectId);
            return project is { Removed: false } && project.Machine != "local";
        }
        return false;
    }

    private void RequireLocalExpected(ExpectedSource? expected)
    {
        if (expected is not null && (expected.Machine != operations.Machine || expected.Generation != 0 || expected.RouteMachine is not null))
            throw new CallFailed("The session's owning machine changed.", "source_changed");
    }

    private string ResolveLocalSessionRoot(Assembly.Domain.Sessions.SessionInfo info, string sessionId, string? explicitRoot)
    {
        try { return SessionPaths.RootOf(sessions, sessionId); }
        catch (CallFailed)
        {
            if (info.ProjectId is { } projectId && projects?.Find(projectId) is { Removed: false, Machine: "local" } project &&
                Directory.Exists(project.RootPath))
                return project.RootPath;
            if (!string.IsNullOrWhiteSpace(explicitRoot))
                return ValidateExplicitRoot(explicitRoot);
            throw;
        }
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
