using System.Net.WebSockets;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Transcript;

/// <summary>
/// Bounded provider-native sub-agent listing (<c>agents/listSubagents</c>) and remote offline fallback
/// for <see cref="AgentsTranscriptFeature"/>. Keeps <c>web/</c> decoupled from raw Chat <c>rows/*</c> APIs.
/// </summary>
internal sealed partial class AgentsTranscriptFeature
{
    internal const string SubagentsTopic = "agents-subagents";
    internal const int DefaultSubagentsLimit = 100;
    internal const int MaxSubagentsLimit = 200;

    internal async Task<SessionSubagentsSnapshot> ListSubagentsAsync(ListSubagentsArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(args.ParentSessionId))
            throw new CallBadArguments("parentSessionId is required.");

        var parentId = args.ParentSessionId.Trim();
        var limit = Math.Clamp(args.Limit <= 0 ? DefaultSubagentsLimit : args.Limit, 1, MaxSubagentsLimit);

        var targetMachine = ResolveRemoteTarget(args.Machine, parentId, "");
        if (targetMachine is not null)
            return await ListRemoteSubagentsAsync(targetMachine, parentId, limit, call.Cancellation).ConfigureAwait(false);

        using var scope = _db.OpenSnapshot(call.Cancellation);
        var provider = ReadParentProvider(scope, parentId);
        var items = ReadSubagentsFromTable(scope, "rows", null, parentId, provider, limit, call.Cancellation);
        return new SessionSubagentsSnapshot(parentId, items);
    }

    private async Task<SessionSubagentsSnapshot> ListRemoteSubagentsAsync(
        string targetMachine, string parentId, int limit, CancellationToken ct)
    {
        Exception? disconnectError = null;
        RemoteMachine? remote = null;
        try
        {
            remote = _connections?.ByName(targetMachine) ?? TryByEngineMachine(targetMachine);
        }
        catch (MachineUnreachable error)
        {
            disconnectError = error;
        }

        if (remote is not null)
        {
            try
            {
                var remoteArgs = JsonSerializer.SerializeToElement(
                    new ListSubagentsArgs(parentId, null, limit),
                    AgentsTranscriptJson.Default.ListSubagentsArgs);
                var raw = await remote.CallAsync("agents", "listSubagents", remoteArgs, false, ct).ConfigureAwait(false);
                _remoteBridge?.ReattachDisconnected(isSocketOpen: true, routeFilter: remote.Name);
                return raw.Deserialize(AgentsTranscriptJson.Default.SessionSubagentsSnapshot)
                    ?? throw new CallFailed("Remote machine returned an invalid sub-agents snapshot.");
            }
            catch (CallFailed error) when (string.Equals(error.Reason, "not_found", StringComparison.Ordinal))
            {
                // Older remote without agents/listSubagents: degrade cleanly to locally cached rows.
                return TryReadCachedRemoteSubagents(targetMachine, parentId, limit, ct)
                    ?? new SessionSubagentsSnapshot(parentId, []);
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is MachineUnreachable or IOException or WebSocketException or ObjectDisposedException)
            {
                disconnectError = error;
            }
        }

        var cached = TryReadCachedRemoteSubagents(targetMachine, parentId, limit, ct);
        if (cached is not null) return cached;

        if (disconnectError is MachineUnreachable unreachable)
            throw unreachable;
        return new SessionSubagentsSnapshot(parentId, []);
    }

    private SessionSubagentsSnapshot? TryReadCachedRemoteSubagents(
        string routeOrMachine, string parentId, int limit, CancellationToken ct)
    {
        using var scope = _db.OpenSnapshot(ct);
        var provider = ReadParentProvider(scope, parentId);

        var machine = ResolveCachedRemoteMachine(scope, routeOrMachine, parentId);
        if (machine is not null)
        {
            var fromRemoteRows = ReadSubagentsFromTable(scope, "remote_rows", machine, parentId, provider, limit, ct);
            if (fromRemoteRows.Count > 0)
                return new SessionSubagentsSnapshot(parentId, fromRemoteRows);
        }

        // Also check copied local rows (e.g. from RemoteFollower) before giving up.
        var fromLocalCopy = ReadSubagentsFromTable(scope, "rows", null, parentId, provider, limit, ct);
        if (fromLocalCopy.Count > 0)
            return new SessionSubagentsSnapshot(parentId, fromLocalCopy);

        return machine is not null ? new SessionSubagentsSnapshot(parentId, []) : null;
    }

    private static List<SessionSubagentSummary> ReadSubagentsFromTable(
        IReadScope scope,
        string table,
        string? remoteMachine,
        string parentId,
        string? provider,
        int limit,
        CancellationToken ct)
    {
        var whereMachine = remoteMachine is null ? "" : "r.machine=$machine AND ";
        var newerWhereMachine = remoteMachine is null ? "" : "newer.machine=r.machine AND ";
        var args = remoteMachine is null
            ? new SqlArg[] { new("$parent", parentId), new("$limit", limit) }
            : [new("$machine", remoteMachine), new("$parent", parentId), new("$limit", limit)];

        var rawRows = scope.Query($"""
            SELECT r.seq, r.item_id, r.payload, r.created_at
            FROM {table} r
            WHERE {whereMachine}r.session_id=$parent
              AND r.kind='subagent'
              AND r.item_id IS NOT NULL
              AND json_extract(r.payload,'$.helper') IS NOT 1
              AND NOT EXISTS (
                    SELECT 1 FROM {table} newer
                    WHERE {newerWhereMachine}newer.session_id = r.session_id
                      AND newer.kind = 'subagent'
                      AND newer.item_id = r.item_id
                      AND newer.seq > r.seq)
            ORDER BY r.created_at DESC, r.seq DESC
            LIMIT $limit
            """,
            r => (Seq: r.Long(0), ItemId: r.Text(1), Payload: r.Text(2), CreatedAt: r.Long(3)),
            args);

        var result = new List<SessionSubagentSummary>(rawRows.Count);
        foreach (var row in rawRows)
        {
            ct.ThrowIfCancellationRequested();
            if (ProjectSubagentSummary(scope, table, remoteMachine, parentId, provider, row.Seq, row.ItemId, row.Payload, row.CreatedAt) is { } summary)
                result.Add(summary);
        }
        return result;
    }

    private static SessionSubagentSummary? ProjectSubagentSummary(
        IReadScope scope,
        string table,
        string? remoteMachine,
        string parentId,
        string? provider,
        long seq,
        string itemId,
        string payloadJson,
        long createdAtMs)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payloadJson); }
        catch (JsonException) { return null; }

        string? title;
        string? description;
        string state;
        string? stopReason;
        string? error;
        string? agent;

        using (doc)
        {
            var p = doc.RootElement;
            if (p.ValueKind != JsonValueKind.Object) return null;
            title = AgentsTranscriptRows.GetString(p, "title");
            description = AgentsTranscriptRows.GetString(p, "description");
            state = AgentsTranscriptRows.GetString(p, "state") ?? "unknown";
            stopReason = AgentsTranscriptRows.GetString(p, "stopReason");
            error = AgentsTranscriptRows.GetString(p, "error");
            agent = AgentsTranscriptRows.GetString(p, "agent");
        }

        // Some adapters emit a final "unknown" state after reporting idle/end_turn; recover that terminal
        // outcome (and any earlier title/description) from the most recent non-unknown row for the same card.
        RecoverLastKnownSubagentState(scope, table, remoteMachine, parentId, itemId, seq,
            ref title, ref description, ref state, ref stopReason, ref error);

        var childId = ProviderTranscriptRegistry.NormalizeChildSessionId(itemId);
        return new SessionSubagentSummary(
            childId,
            itemId,
            title ?? string.Empty,
            string.IsNullOrWhiteSpace(description) ? null : description,
            state,
            string.IsNullOrWhiteSpace(stopReason) ? null : stopReason,
            string.IsNullOrWhiteSpace(error) ? null : error,
            seq,
            createdAtMs,
            string.IsNullOrWhiteSpace(agent) ? provider : agent);
    }

    private static void RecoverLastKnownSubagentState(
        IReadScope scope,
        string table,
        string? remoteMachine,
        string parentId,
        string itemId,
        long seq,
        ref string? title,
        ref string? description,
        ref string state,
        ref string? stopReason,
        ref string? error)
    {
        if (!string.Equals(state, "unknown", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(stopReason) ||
            !string.IsNullOrWhiteSpace(error))
            return;

        var prior = ReadLastKnownSubagentPayload(scope, table, remoteMachine, parentId, itemId, seq);
        if (prior is null) return;

        if (string.Equals(prior.State, "idle", StringComparison.OrdinalIgnoreCase))
        {
            state = prior.State;
            stopReason = prior.StopReason;
            error = prior.Error;
        }
        if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(prior.Title))
            title = prior.Title;
        if (string.IsNullOrWhiteSpace(description) && !string.IsNullOrWhiteSpace(prior.Description))
            description = prior.Description;
    }

    private static SubagentMetadata? ReadLastKnownSubagentPayload(
        IReadScope scope, string table, string? remoteMachine, string parentId, string itemId, long beforeSeq)
    {
        var whereMachine = remoteMachine is null ? "" : "machine=$machine AND ";
        var args = remoteMachine is null
            ? new SqlArg[] { new("$parent", parentId), new("$item", itemId), new("$seq", beforeSeq) }
            : [new("$machine", remoteMachine), new("$parent", parentId), new("$item", itemId), new("$seq", beforeSeq)];

        var row = scope.QueryFirst($"""
            SELECT seq, payload, created_at FROM {table}
            WHERE {whereMachine}session_id=$parent AND kind='subagent' AND item_id=$item AND seq < $seq
              AND COALESCE(json_extract(payload,'$.state'), 'unknown') <> 'unknown'
            ORDER BY seq DESC LIMIT 1
            """, r => (Seq: r.Long(0), Payload: r.Text(1), CreatedAt: r.Long(2)), args);
        if (row.Payload is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(row.Payload);
            var p = doc.RootElement;
            return new SubagentMetadata(
                row.Seq,
                itemId,
                AgentsTranscriptRows.GetString(p, "title"),
                AgentsTranscriptRows.GetString(p, "description"),
                AgentsTranscriptRows.GetString(p, "state") ?? "unknown",
                AgentsTranscriptRows.GetString(p, "stopReason"),
                AgentsTranscriptRows.GetString(p, "error"),
                row.CreatedAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string? ReadParentProvider(IReadScope scope, string parentId)
    {
        return scope.QueryFirst(
            "SELECT agent FROM session_info WHERE session_id=$id LIMIT 1",
            r => r.IsNull(0) ? null : r.Text(0),
            new SqlArg("$id", parentId))
            ?? scope.QueryFirst(
                "SELECT provider FROM engine_session WHERE id=$id LIMIT 1",
                r => r.IsNull(0) ? null : r.Text(0),
                new SqlArg("$id", parentId));
    }

    private static string? ResolveCachedRemoteMachine(IReadScope scope, string routeOrMachine, string sessionId)
    {
        return scope.QueryFirst("""
            SELECT machine FROM remote_history
            WHERE session_id=$session AND (route_machine=$target OR machine=$target)
            ORDER BY updated_at DESC LIMIT 1
            """, r => r.Text(0), new SqlArg("$session", sessionId), new("$target", routeOrMachine))
            ?? scope.QueryFirst("""
                SELECT machine FROM engine_mirror
                WHERE (name=$target OR machine=$target) AND state<>'retired'
                LIMIT 1
                """, r => r.Text(0), new SqlArg("$target", routeOrMachine));
    }

    private static SubagentMetadata? ReadSubagentRow(
        IReadScope scope, string table, string? remoteMachine, string parentId, string childId)
    {
        var normalized = ProviderTranscriptRegistry.NormalizeChildSessionId(childId);
        var compoundSuffix = ":subagent:" + normalized;
        var whereMachine = remoteMachine is null ? "" : "machine=$machine AND ";
        var args = remoteMachine is null
            ? new SqlArg[] { new("$parent", parentId), new("$child", childId), new("$norm", normalized), new("$suffix", compoundSuffix) }
            : [new("$machine", remoteMachine), new("$parent", parentId), new("$child", childId), new("$norm", normalized), new("$suffix", compoundSuffix)];

        var row = scope.QueryFirst($"""
            SELECT seq, item_id, payload, created_at FROM {table}
            WHERE {whereMachine}session_id=$parent AND kind='subagent'
              AND (item_id=$child
                   OR item_id=$norm
                   OR item_id='subagent:' || $norm
                   OR (length(item_id) >= length($suffix) AND substr(item_id, -length($suffix)) = $suffix)
                   OR (json_extract(payload,'$.sessionId')=$child AND json_extract(payload,'$.sessionId') <> $parent))
            ORDER BY seq DESC LIMIT 1
            """, r => (Seq: r.Long(0), ItemId: r.IsNull(1) ? childId : r.Text(1), Payload: r.Text(2), CreatedAt: r.Long(3)),
            args);
        if (row.Payload is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(row.Payload);
            var p = doc.RootElement;
            var title = AgentsTranscriptRows.GetString(p, "title");
            var description = AgentsTranscriptRows.GetString(p, "description");
            var state = AgentsTranscriptRows.GetString(p, "state") ?? "idle";
            var stopReason = AgentsTranscriptRows.GetString(p, "stopReason");
            var error = AgentsTranscriptRows.GetString(p, "error");
            RecoverLastKnownSubagentState(scope, table, remoteMachine, parentId, row.ItemId, row.Seq,
                ref title, ref description, ref state, ref stopReason, ref error);
            return new SubagentMetadata(
                row.Seq,
                row.ItemId,
                title,
                description,
                state,
                stopReason,
                error,
                row.CreatedAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<ChildTranscriptEntry> BuildSubagentMetadataEntries(SubagentMetadata meta)
    {
        var entries = new List<ChildTranscriptEntry>();
        if (!string.IsNullOrWhiteSpace(meta.Description))
            entries.Add(new ChildTranscriptEntry(meta.Seq, "status", ProviderTranscriptRegistry.Clip(meta.Description, MaxEntryChars), null, meta.State, meta.CreatedAtMs));
        if (!string.IsNullOrWhiteSpace(meta.Error))
            entries.Add(new ChildTranscriptEntry(meta.Seq + 1, "error", ProviderTranscriptRegistry.Clip(meta.Error, MaxEntryChars), null, "failed", meta.CreatedAtMs));
        else if (entries.Count == 0 && !string.IsNullOrWhiteSpace(meta.StopReason))
            entries.Add(new ChildTranscriptEntry(meta.Seq, "status", $"Finished ({meta.StopReason})", null, meta.State, meta.CreatedAtMs));
        return entries;
    }

    private sealed record SubagentMetadata(long Seq, string ItemId, string? Title, string? Description, string State, string? StopReason, string? Error, long CreatedAtMs);
}
