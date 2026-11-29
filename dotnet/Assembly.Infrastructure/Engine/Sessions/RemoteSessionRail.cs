using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Engine;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Engine.Sessions;

/// <summary>Forwards Session Rail mutations and reads to the remote machine that owns a session.</summary>
internal sealed class RemoteSessionRail(RemoteConnections connections, IAppDatabase db) : ISessionRailRemote
{
    public async Task RenameAsync(string routeMachine, string sessionId, string title, ExpectedSource? expected, CallContext call)
    {
        var (owner, live, ensureCurrent) = await CaptureOwnerAsync(routeMachine, sessionId, expected, call);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, live.Invalidated, owner.Binding.Invalidated);
        var args = JsonSerializer.SerializeToElement(
            new SessionsFeature.RenameArgs(sessionId, title, new ExpectedSource(owner.Engine, 0, null)),
            SessionsJson.Default.RenameArgs);
        await owner.Machine.CallAsync("sessions", "rename", args, false, stop.Token, owner.Engine, owner.Socket, owner.Binding, live);
        ensureCurrent();
    }

    public async Task MoveToProjectAsync(string routeMachine, string sessionId, string? projectId, ExpectedSource? expected, CallContext call)
    {
        var (owner, live, ensureCurrent) = await CaptureOwnerAsync(routeMachine, sessionId, expected, call);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, live.Invalidated, owner.Binding.Invalidated);
        var args = JsonSerializer.SerializeToElement(
            new SessionsFeature.MoveProjectArgs(sessionId, projectId, new ExpectedSource(owner.Engine, 0, null)),
            SessionsJson.Default.MoveProjectArgs);
        await owner.Machine.CallAsync("sessions", "moveToProject", args, false, stop.Token, owner.Engine, owner.Socket, owner.Binding, live);
        ensureCurrent();
    }

    public async Task<IReadOnlyList<string>> DeleteAsync(string routeMachine, string sessionId, ExpectedSource? expected, CallContext call)
    {
        var (owner, live, ensureCurrent) = await CaptureOwnerAsync(routeMachine, sessionId, expected, call);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, live.Invalidated, owner.Binding.Invalidated);
        var args = JsonSerializer.SerializeToElement(
            new SessionsFeature.DeleteArgs(sessionId, new ExpectedSource(owner.Engine, 0, null)),
            SessionsJson.Default.DeleteArgs);
        try
        {
            var raw = await owner.Machine.CallAsync("sessions", "delete", args, false, stop.Token, owner.Engine, owner.Socket, owner.Binding, live);
            ensureCurrent();
            var reply = raw.Deserialize(SessionsJson.Default.DeleteResult);
            return reply?.DeletedIds is { Count: > 0 } ids ? ids : [sessionId];
        }
        catch (CallFailed error) when (error.Reason == "not_found" || error.Message == "unknown session")
        {
            ensureCurrent();
            return [sessionId];
        }
    }

    public async Task<(string? Command, string? NativeSessionId, string? Folder, string? Agent)> ResumeCommandAsync(
        string routeMachine, string sessionId, ExpectedSource? expected, CallContext call)
    {
        var (owner, live, ensureCurrent) = await CaptureOwnerAsync(routeMachine, sessionId, expected, call);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation, live.Invalidated, owner.Binding.Invalidated);
        var args = JsonSerializer.SerializeToElement(
            new SessionsFeature.ResumeCommandArgs(sessionId, new ExpectedSource(owner.Engine, 0, null)),
            SessionsJson.Default.ResumeCommandArgs);
        var raw = await owner.Machine.CallAsync("sessions", "resumeCommand", args, false, stop.Token, owner.Engine, owner.Socket, owner.Binding, live);
        ensureCurrent();
        var reply = raw.Deserialize(SessionsJson.Default.ResumeCommandResult)
            ?? throw new CallFailed("The owning machine returned an invalid resume command result.");
        return (reply.Command, reply.NativeSessionId, reply.Folder, reply.Agent);
    }

    public Task<IReadOnlyList<string>> FindMirroredProjectSessionsAsync(string routeMachine, string projectId, CancellationToken ct)
    {
        var ids = db.Query("""
            SELECT DISTINCT r.entity_id FROM engine_mirror_row r
            JOIN engine_mirror m ON m.machine=r.machine AND m.generation=r.generation AND m.state='live'
            WHERE m.name=$route AND r.entity_kind='session' AND json_extract(r.row_json,'$.projectId')=$project
            """, row => row.Text(0), ct, new SqlArg("$route", routeMachine), new("$project", projectId));
        return Task.FromResult<IReadOnlyList<string>>(ids);
    }

    public Task<string?> FindMirroredRouteMachineAsync(string sessionId, CancellationToken ct)
    {
        var route = db.QueryFirst("""
            SELECT m.name FROM engine_mirror_row r
            JOIN engine_mirror m ON m.machine=r.machine AND m.generation=r.generation AND m.state='live'
            WHERE r.entity_kind='session' AND r.entity_id=$id
            LIMIT 1
            """, row => row.Text(0), ct, new SqlArg("$id", sessionId));
        return Task.FromResult(route);
    }

    private async Task<(RemoteConnections.ProjectOwner Owner, EngineMirror.LiveMirrorBinding Live, Action EnsureCurrent)> CaptureOwnerAsync(
        string routeMachine, string sessionId, ExpectedSource? expected, CallContext call)
    {
        var matches = db.Query("SELECT machine, generation FROM engine_mirror WHERE name=$name AND state='live' LIMIT 2",
            row => new ExpectedSource(row.Text(0), row.Long(1), routeMachine), call.Cancellation, new SqlArg("$name", routeMachine));
        if (matches.Count != 1 || (expected is not null && matches[0] != expected))
            throw new CallFailed("The session's owning machine changed.", "source_changed");
        var source = await connections.CaptureSessionOpenSourceAsync(db, matches[0], call.Cancellation);
        var owner = await connections.CaptureProjectOwnerAsync(routeMachine, call.Cancellation);
        if (owner.Engine != matches[0].Machine || !ReferenceEquals(owner.Machine, source.Machine) ||
            !ReferenceEquals(owner.Binding, source.Live.OwnerBinding))
            throw new CallFailed("The session's owning machine changed.", "source_changed");
        void EnsureCurrent()
        {
            connections.RequireProjectOwner(owner, call.Cancellation);
            source.EnsureCurrent();
        }
        EnsureCurrent();
        call.SourceGuard = SessionRowSources.CapturedRemote(sessionId, owner.Machine, source.Live, EnsureCurrent);
        return (owner, source.Live, EnsureCurrent);
    }
}
