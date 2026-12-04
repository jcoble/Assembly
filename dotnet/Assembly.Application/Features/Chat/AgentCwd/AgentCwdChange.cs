using System.Text.Json.Serialization;

namespace Assembly.Application.Features.Chat.AgentCwd;

/// <summary>Live push payload on the in-memory <c>agentCwd</c> topic, keyed by <see cref="SessionId"/>.</summary>
public sealed record AgentCwdChange(
    string SessionId,
    string Machine,
    string SessionFolder,
    string? ObservedFolder,
    string? ObservedBranch,
    string? ObservedRepoRoot,
    bool SameRepo,
    bool IsWorktree,
    DateTimeOffset ObservedAt);

public enum AgentCwdProbeKind
{
    Ignored,
    ReturnedToSession,
    Observed,
}

public sealed record AgentCwdProbeResult(
    AgentCwdProbeKind Kind,
    string? ObservedFolder = null,
    string? ObservedBranch = null,
    string? ObservedRepoRoot = null,
    bool SameRepo = false,
    bool IsWorktree = false)
{
    public static readonly AgentCwdProbeResult Ignored = new(AgentCwdProbeKind.Ignored);
    public static readonly AgentCwdProbeResult ReturnedToSession = new(AgentCwdProbeKind.ReturnedToSession);
}

/// <summary>Infrastructure seam for filesystem canonicalization, noise suppression, and Git inspection.</summary>
public interface IAgentCwdProbe
{
    Task<AgentCwdProbeResult> ProbeAsync(string sessionFolder, string candidatePath, bool isFilePath, CancellationToken ct);
    bool Overlaps(string pathA, string pathB);
}

/// <summary>Desktop remote-bridge seam feeding mirrored remote <c>agentCwd</c> items into <see cref="AgentCwdFeature"/>.</summary>
public interface IAgentCwdRemoteSource
{
    void EnsureSubscribed();
    IReadOnlyList<AgentCwdChange> SnapshotAll();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentCwdChange))]
internal sealed partial class AgentCwdJson : JsonSerializerContext;
