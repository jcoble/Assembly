using Assembly.Application.Common.Calls;

namespace Assembly.Application.Features.Chat.AgentCwd;

/// <summary>Registers the ephemeral <c>agentCwd</c> push topic on Desktop and Remote hosts.</summary>
public sealed class AgentCwdFeature(AgentCwdTracker tracker, IAgentCwdRemoteSource? remote = null) : IFeature
{
    public const string Topic = "agentCwd";

    public void Register(ICallRegistry calls)
    {
        calls.Topic(Topic, AgentCwdJson.Default.AgentCwdChange, item => item.SessionId, (key, _) =>
        {
            remote?.EnsureSubscribed();
            var local = tracker.SnapshotAll();
            var mirrored = remote?.SnapshotAll() ?? [];
            if (key is null)
                return mirrored.Count == 0 ? local : [.. local, .. mirrored];
            var match = local.FirstOrDefault(item => string.Equals(item.SessionId, key, StringComparison.Ordinal))
                ?? mirrored.FirstOrDefault(item => string.Equals(item.SessionId, key, StringComparison.Ordinal));
            return match is null ? [] : [match];
        });
    }
}
