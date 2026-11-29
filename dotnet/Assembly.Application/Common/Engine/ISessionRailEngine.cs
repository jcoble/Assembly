using Assembly.Application.Common.Database;

namespace Assembly.Application.Common.Engine;

/// <summary>Engine-owned operational transitions invoked by Session Rail mutations inside the caller's transaction.</summary>
public interface ISessionRailEngine
{
    void Titled(IWriteScope scope, string sessionId, string title, ReadOnlyMemory<byte> exactTitleUtf8);
    void MoveProject(IWriteScope scope, string sessionId, string? projectId);
    IReadOnlyList<string> DeleteSessionTree(IWriteScope scope, IReadOnlyList<string> sessionIds);
    (string? ProviderSessionId, string? Folder, string? Provider) ReadNativeIdentity(string sessionId, CancellationToken ct);
}
