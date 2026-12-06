using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Engine;
using Assembly.Application.Common.Projects;
using Assembly.Application.Features.Chat.Sessions.Rail;

namespace Assembly.Infrastructure.Engine.Sessions;

/// <summary>Stops and deletes all sessions attached to a project during atomic project removal.</summary>
internal sealed class ProjectSessionCleanup(SessionRailMutations mutations, IAppDatabase db, ISessionRailRemote? remote = null,
    Func<string, string, CancellationToken, Task>? closeViewTerminals = null)
    : IProjectSessionCleanup
{
    public async Task<IReadOnlyList<string>> PrepareDeleteAsync(string projectId, string machine, CancellationToken ct)
    {
        if (closeViewTerminals is not null)
            await closeViewTerminals(projectId, machine, ct);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in db.Query("SELECT session_id FROM session_info WHERE project_id=$project",
            row => row.Text(0), ct, new SqlArg("$project", projectId)))
            ids.Add(id);

        if (machine == "local")
        {
            if (TableExists(ct, "engine_session"))
                foreach (var id in db.Query("SELECT id FROM engine_session WHERE project_id=$project AND holder='local' AND state<>'foreign'",
                    row => row.Text(0), ct, new SqlArg("$project", projectId)))
                    ids.Add(id);
            var localList = ids.ToArray();
            await mutations.StopLocalSessionTreesAsync(localList, ct);
            return localList;
        }

        if (remote is not null)
        {
            foreach (var mirrored in await remote.FindMirroredProjectSessionsAsync(machine, projectId, ct))
                ids.Add(mirrored);
            var deleted = new HashSet<string>(ids, StringComparer.Ordinal);
            foreach (var sessionId in ids)
            {
                var call = new CallContext(ct, "project-remove", ct, Peer: new OwnerPeer());
                try
                {
                    foreach (var removedId in await remote.DeleteAsync(machine, sessionId, null, call))
                        deleted.Add(removedId);
                }
                finally { call.SourceGuard?.Dispose(); }
            }
            return deleted.ToArray();
        }

        return ids.ToArray();
    }

    public IReadOnlyList<string> DeleteInScope(IWriteScope scope, string projectId, IReadOnlyList<string> preparedSessionIds)
    {
        var ids = new HashSet<string>(preparedSessionIds, StringComparer.Ordinal);
        foreach (var id in scope.Query("SELECT session_id FROM session_info WHERE project_id=$project",
            row => row.Text(0), new SqlArg("$project", projectId)))
            ids.Add(id);
        if (scope.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='engine_session'", row => row.Long(0)) > 0)
            foreach (var id in scope.Query("SELECT id FROM engine_session WHERE project_id=$project",
                row => row.Text(0), new SqlArg("$project", projectId)))
                ids.Add(id);
        return ids.Count == 0 ? [] : mutations.DeleteInScope(scope, ids.ToArray());
    }

    private bool TableExists(CancellationToken ct, string name) =>
        db.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name",
            row => row.Long(0), ct, new SqlArg("$name", name)) > 0;
}
