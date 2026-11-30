using Assembly.Application.Common.Database;
using Assembly.Engine.Sessions;

namespace Assembly.Engine;

public sealed partial class EngineCommands
{
    /// <summary>Deletes a session tree and all Engine rows referencing it inside the caller's atomic transaction.</summary>
    public IReadOnlyList<string> DeleteSessionTree(IWriteScope scope, IReadOnlyList<string> rootSessionIds, long nowMs) =>
        SessionTransitions.DeleteTree(scope, rootSessionIds, nowMs);
}
