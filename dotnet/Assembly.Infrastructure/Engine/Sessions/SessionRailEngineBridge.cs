using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Engine;
using Assembly.Engine.Contracts;
using Assembly.Engine.Sessions;

namespace Assembly.Infrastructure.Engine.Sessions;

/// <summary>Bridges Session Rail mutations to Engine commands inside the caller's atomic transaction.</summary>
internal sealed class SessionRailEngineBridge(EngineRuntime engine, SessionCutover? cutover, IAppDatabase db, TimeProvider time)
    : ISessionRailEngine
{
    public void Titled(IWriteScope scope, string sessionId, string title, ReadOnlyMemory<byte> exactTitleUtf8)
    {
        if (cutover is not null)
        {
            cutover.Titled(scope, sessionId, title, exactTitleUtf8);
            return;
        }
        var row = scope.QueryFirst("""
            SELECT version, epoch, CAST(title AS BLOB) FROM engine_session
            WHERE id=$id AND machine=$machine AND holder='local' AND state<>'foreign'
            """, r => new { Version = r.Long(0), Epoch = r.Long(1), Title = new System.Text.UTF8Encoding(false, true).GetString(r.Blob(2)) },
            new SqlArg("$id", sessionId), new("$machine", engine.Machine));
        if (row is null || row.Title == title) return;
        var context = new CommandContext(Guid.NewGuid(), engine.Machine, new(ActorKind.System, "session.titled"),
            sessionId, row.Version, row.Epoch, time.GetUtcNow().ToUnixTimeMilliseconds());
        engine.Commands.Apply(scope, context, new ReportSessionTitle(title));
    }

    public void MoveProject(IWriteScope scope, string sessionId, string? projectId)
    {
        var row = scope.QueryFirst("""
            SELECT version, epoch, project_id FROM engine_session
            WHERE id=$id AND machine=$machine AND holder='local' AND state<>'foreign'
            """, r => new { Version = r.Long(0), Epoch = r.Long(1), ProjectId = r.IsNull(2) ? null : r.Text(2) },
            new SqlArg("$id", sessionId), new("$machine", engine.Machine));
        if (row is null || row.ProjectId == projectId) return;
        var context = new CommandContext(Guid.NewGuid(), engine.Machine, new(ActorKind.Window, "owner"),
            sessionId, row.Version, row.Epoch, time.GetUtcNow().ToUnixTimeMilliseconds());
        var result = engine.Commands.Apply(scope, context, new MoveSessionProject(projectId));
        if (!result.Applied)
            throw new CallFailed($"Could not update session project: {result.Error}.");
    }

    public IReadOnlyList<string> DeleteSessionTree(IWriteScope scope, IReadOnlyList<string> sessionIds) =>
        engine.Commands.DeleteSessionTree(scope, sessionIds, time.GetUtcNow().ToUnixTimeMilliseconds());

    public (string? ProviderSessionId, string? Folder, string? Provider) ReadNativeIdentity(string sessionId, CancellationToken ct)
    {
        var row = db.QueryFirst("""
            SELECT provider_session_id, folder, provider FROM engine_session
            WHERE id=$id AND machine=$machine AND holder='local' AND state<>'foreign'
            """, r => (
                ProviderSessionId: r.IsNull(0) ? null : r.Text(0),
                Folder: r.IsNull(1) ? null : r.Text(1),
                Provider: r.IsNull(2) ? null : r.Text(2)),
            ct, new SqlArg("$id", sessionId), new("$machine", engine.Machine));
        return row;
    }
}
