using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Transcript;

internal sealed record ListProviderConversationsArgs(
    int? Limit = null,
    string? Machine = null);

internal sealed record ListProviderConversationsResult(
    IReadOnlyList<DiscoveredExternalSession> Sessions,
    bool Truncated = false);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ListProviderConversationsArgs))]
[JsonSerializable(typeof(ListProviderConversationsResult))]
[JsonSerializable(typeof(DiscoveredExternalSession))]
internal sealed partial class ProviderDiscoveryJson : JsonSerializerContext;

/// <summary>
/// Read-only, bounded, symlink-safe discovery of external provider CLI sessions on local and connected remote machines
/// via <c>sessions/listProviderConversations</c>. Provider directory and format details stay strictly behind
/// <see cref="IProviderTranscriptAdapter"/>.
/// </summary>
internal sealed class ProviderConversationDiscoveryFeature : IFeature
{
    internal const int DefaultLimit = 200;
    internal const int MaxLimit = 250;
    internal const int MaxPayloadBytes = 2 * 1024 * 1024;
    internal static readonly TimeSpan DefaultRemoteTimeout = TimeSpan.FromSeconds(10);

    internal delegate Task<ListProviderConversationsResult> RemoteListQuery(
        ListProviderConversationsArgs args,
        CancellationToken ct);

    private readonly IAppDatabase _db;
    private readonly EngineRuntime _engine;
    private readonly IAgentLauncher _launcher;
    private readonly RemoteConnections? _connections;
    private readonly TimeSpan _remoteTimeout;
    private readonly Func<IReadOnlyList<(string Name, RemoteListQuery Query)>>? _remoteSources;

    public ProviderConversationDiscoveryFeature(
        IAppDatabase db,
        EngineRuntime engine,
        IAgentLauncher launcher,
        RemoteConnections? connections = null,
        TimeSpan? remoteTimeout = null,
        Func<IReadOnlyList<(string Name, RemoteListQuery Query)>>? remoteSources = null)
    {
        _db = db;
        _engine = engine;
        _launcher = launcher;
        _connections = connections;
        _remoteTimeout = remoteTimeout is { } t && t > TimeSpan.Zero ? t : DefaultRemoteTimeout;
        _remoteSources = remoteSources;
    }

    public void Register(ICallRegistry calls) =>
        calls.Read(
            SessionsFeature.Topic,
            "listProviderConversations",
            ProviderDiscoveryJson.Default.ListProviderConversationsArgs,
            ProviderDiscoveryJson.Default.ListProviderConversationsResult,
            ListAsync);

    internal async Task<ListProviderConversationsResult> ListAsync(
        ListProviderConversationsArgs args,
        CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        var ct = call.Cancellation;
        ct.ThrowIfCancellationRequested();

        var limit = Math.Clamp(args.Limit ?? DefaultLimit, 1, MaxLimit);
        var requestedMachine = args.Machine?.Trim();
        var includeLocal = string.IsNullOrEmpty(requestedMachine) ||
            string.Equals(requestedMachine, "local", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(requestedMachine, _engine.Machine, StringComparison.Ordinal);

        var targets = ResolveRemoteTargets(requestedMachine, includeLocal);
        var remoteTasks = targets.Count == 0
            ? Array.Empty<Task<(IReadOnlyList<DiscoveredExternalSession> Sessions, bool Truncated)>>()
            : targets.Select(target => QueryRemoteSafeAsync(target.Name, target.Query, limit, ct)).ToArray();

        List<DiscoveredExternalSession> localSessions = [];
        var truncated = false;

        try
        {
            if (includeLocal)
                (localSessions, truncated) = ScanLocal(limit, ct);
        }
        catch (OperationCanceledException)
        {
            if (remoteTasks.Length > 0)
                _ = await Task.WhenAll(remoteTasks).ConfigureAwait(false);
            throw;
        }

        var remoteBatches = remoteTasks.Length == 0
            ? []
            : await Task.WhenAll(remoteTasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var merged = new List<DiscoveredExternalSession>(localSessions.Count);
        merged.AddRange(localSessions);
        foreach (var batch in remoteBatches)
        {
            merged.AddRange(batch.Sessions);
            truncated |= batch.Truncated;
        }

        var deduplicated = DeduplicateAndSort(merged);
        var (bounded, budgetTrimmed) = EnforceByteBudget(deduplicated, MaxPayloadBytes);
        return new ListProviderConversationsResult(bounded, truncated || budgetTrimmed);
    }

    private (List<DiscoveredExternalSession> Sessions, bool Truncated) ScanLocal(int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var discovered = new List<DiscoveredExternalSession>();
        var ownedByNative = LoadLocalOwnedSessionsByNativeId(ct);
        var baseEnv = ReadProcessEnvironment();
        var truncated = false;

        var homeGroups = new List<(AgentDescriptor Primary, string Family, string ProviderHome, List<AgentDescriptor> Descriptors)>();
        var groupIndexByKey = new Dictionary<(string Family, string Home), int>();

        foreach (var descriptor in _launcher.Agents)
        {
            ct.ThrowIfCancellationRequested();
            if (descriptor.IsOpenAi || string.IsNullOrWhiteSpace(descriptor.Id))
                continue;

            var family = string.IsNullOrWhiteSpace(descriptor.VendorFamily) ? descriptor.Id : descriptor.VendorFamily;
            var providerHome = ResolveProviderHome(descriptor, family, baseEnv);
            if (providerHome is null) continue;

            var key = (family.Trim().ToLowerInvariant(), providerHome);
            if (groupIndexByKey.TryGetValue(key, out var existingIndex))
            {
                homeGroups[existingIndex].Descriptors.Add(descriptor);
                continue;
            }
            groupIndexByKey[key] = homeGroups.Count;
            homeGroups.Add((descriptor, family, providerHome, [descriptor]));
        }

        foreach (var (primary, family, providerHome, descriptors) in homeGroups)
        {
            ct.ThrowIfCancellationRequested();
            var adapter = ProviderTranscriptRegistry.ForVendorFamily(family);
            var icon = ProviderGlyph.Of(family);
            // Ask for limit + 1 so we know accurately whether more sessions exist beyond the cap.
            var found = adapter.DiscoverExternalSessions(providerHome, primary.Id, icon, limit + 1, ct);
            if (found.Count > limit)
                truncated = true;

            var take = Math.Min(found.Count, limit);
            for (var i = 0; i < take; i++)
            {
                var item = found[i];
                var nativeKey = item.NativeSessionId.Trim();
                OwnedNativeMatch? ownedMatch = null;
                AgentDescriptor effectiveDescriptor = primary;

                foreach (var candidateDescriptor in descriptors)
                {
                    var agentKey = candidateDescriptor.Id.Trim().ToLowerInvariant();
                    if (ownedByNative.TryGetValue((agentKey, nativeKey), out var candidate) &&
                        (ownedMatch is null || candidate.UpdatedAt > ownedMatch.Value.UpdatedAt))
                    {
                        ownedMatch = candidate;
                        effectiveDescriptor = candidateDescriptor;
                    }
                }

                var resumeCommand = !string.IsNullOrWhiteSpace(effectiveDescriptor.Cli)
                    ? ProviderTranscriptRegistry.FormatResumeCommand(family, effectiveDescriptor.Cli, item.NativeSessionId, item.Cwd) ?? item.ResumeCommand
                    : item.ResumeCommand;
                discovered.Add(item with
                {
                    Machine = "local",
                    Provider = ownedMatch?.Agent ?? item.Provider,
                    ResumeCommand = resumeCommand,
                    OwnedSessionId = ownedMatch?.SessionId
                });
            }
        }

        var ordered = DeduplicateAndSort(discovered);
        if (ordered.Count > limit)
        {
            ordered = ordered.GetRange(0, limit);
            truncated = true;
        }
        return (ordered, truncated);
    }

    private readonly record struct OwnedNativeMatch(string SessionId, string Agent, long UpdatedAt);

    private Dictionary<(string AgentLower, string NativeSessionId), OwnedNativeMatch> LoadLocalOwnedSessionsByNativeId(CancellationToken ct)
    {
        var map = new Dictionary<(string AgentLower, string NativeSessionId), OwnedNativeMatch>();
        var rows = _db.Query("""
            SELECT session_id, agent, acp_session_id, updated_at
            FROM session_info
            WHERE COALESCE(machine, '') = ''
              AND acp_session_id IS NOT NULL
              AND acp_session_id <> ''
            ORDER BY updated_at DESC
            """, r => (SessionId: r.Text(0), Agent: r.Text(1), NativeId: r.Text(2), UpdatedAt: r.Long(3)), ct);
        foreach (var (sessionId, agent, nativeId, updatedAt) in rows)
        {
            var trimmedAgent = agent.Trim();
            var agentKey = trimmedAgent.ToLowerInvariant();
            var nativeKey = nativeId.Trim();
            if (agentKey.Length > 0 && nativeKey.Length > 0)
                map.TryAdd((agentKey, nativeKey), new OwnedNativeMatch(sessionId, trimmedAgent, updatedAt));
        }
        return map;
    }

    internal static HashSet<string> SiblingAgentIds(
        IReadOnlyList<AgentDescriptor> agents,
        AgentDescriptor target)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(target.Id))
            ids.Add(target.Id.Trim());

        var targetFamily = (string.IsNullOrWhiteSpace(target.VendorFamily) ? target.Id : target.VendorFamily).Trim();
        if (string.IsNullOrEmpty(targetFamily))
            return ids;

        var baseEnv = ReadProcessEnvironment();
        var targetHome = ResolveProviderHome(target, targetFamily, baseEnv);
        if (targetHome is null)
            return ids;

        foreach (var candidate in agents)
        {
            if (candidate.IsOpenAi || string.IsNullOrWhiteSpace(candidate.Id))
                continue;
            var candidateFamily = (string.IsNullOrWhiteSpace(candidate.VendorFamily) ? candidate.Id : candidate.VendorFamily).Trim();
            if (!string.Equals(candidateFamily, targetFamily, StringComparison.OrdinalIgnoreCase))
                continue;
            var candidateHome = ResolveProviderHome(candidate, candidateFamily, baseEnv);
            if (candidateHome is not null && string.Equals(candidateHome, targetHome, StringComparison.Ordinal))
                ids.Add(candidate.Id.Trim());
        }
        return ids;
    }

    private IReadOnlyList<(string Name, RemoteListQuery Query)> ResolveRemoteTargets(
        string? requestedMachine,
        bool includeLocal)
    {
        if (!string.IsNullOrEmpty(requestedMachine) && includeLocal)
            return [];

        if (_remoteSources is not null)
        {
            var custom = _remoteSources();
            if (string.IsNullOrEmpty(requestedMachine))
                return custom;
            return custom
                .Where(entry => string.Equals(entry.Name, requestedMachine, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        if (_connections is null)
            return [];

        if (string.IsNullOrEmpty(requestedMachine))
        {
            return _connections.ActiveMachines()
                .Select(entry => (entry.Name, CreateRemoteQuery(entry.Machine)))
                .ToArray();
        }

        var remote = _connections.ByName(requestedMachine) ?? TryByEngineMachine(requestedMachine);
        if (remote is null)
            return [];

        var name = string.IsNullOrWhiteSpace(remote.Name) ? requestedMachine : remote.Name;
        return [(name, CreateRemoteQuery(remote))];
    }

    private static RemoteListQuery CreateRemoteQuery(RemoteMachine remote) =>
        async (remoteArgs, ct) =>
        {
            var payload = JsonSerializer.SerializeToElement(
                remoteArgs,
                ProviderDiscoveryJson.Default.ListProviderConversationsArgs);
            var raw = await remote.CallAsync(
                SessionsFeature.Topic,
                "listProviderConversations",
                payload,
                bulk: false,
                ct).ConfigureAwait(false);
            return raw.Deserialize(ProviderDiscoveryJson.Default.ListProviderConversationsResult)
                ?? new ListProviderConversationsResult([]);
        };

    private async Task<(IReadOnlyList<DiscoveredExternalSession> Sessions, bool Truncated)> QueryRemoteSafeAsync(
        string remoteName,
        RemoteListQuery query,
        int limit,
        CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(_remoteTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var response = await query(new ListProviderConversationsArgs(limit, Machine: "local"), linked.Token)
                .ConfigureAwait(false);
            if (response.Sessions is null || response.Sessions.Count == 0)
                return ([], response.Truncated);

            var stamped = new List<DiscoveredExternalSession>(Math.Min(response.Sessions.Count, limit));
            foreach (var item in response.Sessions)
            {
                if (stamped.Count >= limit) break;
                if (item is null ||
                    string.IsNullOrWhiteSpace(item.NativeSessionId) ||
                    string.IsNullOrWhiteSpace(item.Provider) ||
                    string.IsNullOrWhiteSpace(item.TranscriptPath) ||
                    string.IsNullOrWhiteSpace(item.Cwd))
                    continue;
                stamped.Add(item with { Machine = remoteName });
            }
            return (stamped, response.Truncated || response.Sessions.Count > limit);
        }
        catch (OperationCanceledException)
        {
            return ([], false);
        }
        catch (Exception error) when (error is MachineUnreachable or CallFailed or IOException or WebSocketException or JsonException or ObjectDisposedException)
        {
            return ([], false);
        }
    }

    private RemoteMachine? TryByEngineMachine(string machine)
    {
        try { return _connections?.ByEngineMachine(_db, machine); }
        catch (Exception error) when (error is KeyNotFoundException or MachineUnreachable) { return null; }
    }

    private static Dictionary<string, string> ReadProcessEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
                env[key] = value;
        }
        return env;
    }

    private static string? ResolveProviderHome(
        AgentDescriptor descriptor,
        string family,
        Dictionary<string, string> baseEnv)
    {
        Dictionary<string, string> effectiveEnv;
        if (descriptor.Env is { Count: > 0 })
        {
            effectiveEnv = new Dictionary<string, string>(baseEnv, StringComparer.Ordinal);
            foreach (var pair in descriptor.Env)
                effectiveEnv[pair.Key] = pair.Value;
        }
        else
        {
            effectiveEnv = baseEnv;
        }

        var configHome = AccountContext.ConfigHome(family, effectiveEnv);
        if (!string.IsNullOrWhiteSpace(configHome))
            return ProviderTranscriptRegistry.TryCanonicalExistingDirectory(configHome);

        // Only fall back to default home folder when no explicit config-home override variable was configured.
        var variable = AccountContext.ConfigHomeVariable(family);
        if (variable is not null &&
            effectiveEnv.TryGetValue(variable, out var configured) &&
            !string.IsNullOrWhiteSpace(configured))
            return null;

        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userHome) || string.IsNullOrWhiteSpace(family))
            return null;

        var defaultFolder = Path.Combine(userHome, AccountContext.DefaultHomeFolder(family));
        return ProviderTranscriptRegistry.TryCanonicalExistingDirectory(defaultFolder);
    }

    private static List<DiscoveredExternalSession> DeduplicateAndSort(List<DiscoveredExternalSession> items)
    {
        items.Sort(static (left, right) =>
        {
            var cmp = right.UpdatedAtMs.CompareTo(left.UpdatedAtMs);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(left.Machine, right.Machine);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(left.Provider, right.Provider);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(left.NativeSessionId, right.NativeSessionId);
        });

        var seen = new HashSet<(string Machine, string Provider, string Id)>();
        var result = new List<DiscoveredExternalSession>(items.Count);
        foreach (var item in items)
        {
            var key = (
                (item.Machine ?? "local").Trim().ToLowerInvariant(),
                item.Provider.Trim().ToLowerInvariant(),
                item.NativeSessionId.Trim());
            if (seen.Add(key))
                result.Add(item);
        }
        return result;
    }

    private static (List<DiscoveredExternalSession> Kept, bool Trimmed) EnforceByteBudget(
        List<DiscoveredExternalSession> items,
        int maxBytes)
    {
        var kept = new List<DiscoveredExternalSession>(items.Count);
        var used = 64; // Envelope overhead: {"sessions":[],"truncated":false}
        var trimmed = false;

        foreach (var item in items)
        {
            var itemBytes = JsonSerializer.SerializeToUtf8Bytes(
                item,
                ProviderDiscoveryJson.Default.DiscoveredExternalSession).Length + 1;
            if (used + itemBytes > maxBytes)
            {
                trimmed = true;
                break;
            }
            used += itemBytes;
            kept.Add(item);
        }
        return (kept, trimmed);
    }
}
