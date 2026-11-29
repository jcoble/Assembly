using Assembly.Application.Common.Database;

namespace Assembly.Application.Common.Projects;

/// <summary>Stops and deletes all sessions belonging to a project inside its atomic removal transaction.</summary>
public interface IProjectSessionCleanup
{
    /// <summary>Stops live local turns and removes remote-owned sessions before the atomic local database write.</summary>
    Task<IReadOnlyList<string>> PrepareDeleteAsync(string projectId, string machine, CancellationToken ct);

    /// <summary>Deletes all local session rows, Engine rows, and facades for the project inside the removal transaction.</summary>
    IReadOnlyList<string> DeleteInScope(IWriteScope scope, string projectId, IReadOnlyList<string> preparedSessionIds);
}
