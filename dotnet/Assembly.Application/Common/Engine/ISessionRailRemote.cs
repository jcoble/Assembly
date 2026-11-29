using Assembly.Application.Common.Calls;

namespace Assembly.Application.Common.Engine;

/// <summary>Routes owner Session Rail mutations and reads to the remote machine that owns a session.</summary>
public interface ISessionRailRemote
{
    Task RenameAsync(string routeMachine, string sessionId, string title, ExpectedSource? expected, CallContext call);
    Task MoveToProjectAsync(string routeMachine, string sessionId, string? projectId, ExpectedSource? expected, CallContext call);
    Task<IReadOnlyList<string>> DeleteAsync(string routeMachine, string sessionId, ExpectedSource? expected, CallContext call);
    Task<(string? Command, string? NativeSessionId, string? Folder, string? Agent)> ResumeCommandAsync(
        string routeMachine, string sessionId, ExpectedSource? expected, CallContext call);
    Task<IReadOnlyList<string>> FindMirroredProjectSessionsAsync(string routeMachine, string projectId, CancellationToken ct);
    Task<string?> FindMirroredRouteMachineAsync(string sessionId, CancellationToken ct);
}
