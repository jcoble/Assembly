using System.Text.Json.Serialization;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Terminal;

namespace Assembly.Infrastructure.Updates;

internal sealed record ActiveSessionBlockRef(
    string SessionId,
    string Title,
    string? Machine,
    string? Provider,
    string Kind,
    string? Detail = null);

internal sealed record ApplyPreviewSession(
    string Machine,
    string SessionId,
    string Title,
    string? Provider,
    string? Reason);

internal sealed record ApplyPreviewTerminal(
    string Machine,
    string TerminalId,
    string? Title,
    string? Cwd);

internal sealed record ApplyPreviewMachine(
    string Machine,
    string? StagedVersion,
    bool Idle,
    int ActiveSessionCount,
    int OpenTerminalCount);

internal sealed record ApplyPreviewReply(
    string? TargetVersion,
    bool CanApplyImmediately,
    IReadOnlyList<ApplyPreviewSession> ActiveAgentSessions,
    IReadOnlyList<ApplyPreviewTerminal> OpenTerminals,
    IReadOnlyList<string> IdleStagedMachines,
    IReadOnlyList<string> BusyStagedMachines,
    IReadOnlyList<ApplyPreviewMachine>? Machines = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ApplyPreviewArgs(string? Machine = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ApplyAllArgs(string? Machine = null, string Mode = "now_if_idle", bool AllowCloseTerminals = false);

internal sealed record ApplyAllReply(
    bool Started,
    bool? WaitingIdle = null,
    int? ActiveCount = null,
    IReadOnlyList<string>? AppliedMachines = null,
    IReadOnlyList<string>? DeferredMachines = null,
    string? Reason = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CancelApplyWaitArgs(string? Machine = null);

internal sealed record CancelApplyWaitReply(bool Cancelled);

internal sealed record ProviderIdleStatus(bool Idle, int ActiveSessionCount, bool AdapterBusy);

/// <summary>
/// Authoritative per-(machine, provider) and machine-wide safety checker separating active agent work
/// (turns, subagents, pending asks, workflows, OAuth sign-ins, running provider ops, active/retired adapters)
/// from interactive <see cref="TerminalHost"/> PTYs. Never kills active turns without explicit confirmation.
/// </summary>
internal sealed class ProviderSafetyService(
    IAppDatabase db,
    SessionStore sessions,
    SessionSummaries summaries,
    SessionRegistry registry,
    TerminalHost? localTerminals,
    Func<string, CancellationToken, Task<IReadOnlyList<TerminalInfo>>>? remoteTerminalsReader,
    Func<string, CancellationToken, Task>? remoteTerminalCloser,
    Func<string?, string?, IReadOnlyList<ActiveSessionBlockRef>>? activeOpsReader = null)
{
    internal async Task<ProviderIdleStatus> CheckProviderIdleAsync(string machineKey, string providerId, CancellationToken ct)
    {
        var blockers = FindProviderBlockers(machineKey, providerId, ct);
        if (blockers.Count > 0)
            return new(Idle: false, ActiveSessionCount: blockers.Count, AdapterBusy: false);

        if (machineKey == "local")
        {
            if (registry.HasLiveAdapterWork(providerId))
                return new(Idle: false, ActiveSessionCount: 0, AdapterBusy: true);
            if (!await registry.RetireProviderIfIdleAsync(providerId, ct))
                return new(Idle: false, ActiveSessionCount: 0, AdapterBusy: true);
        }
        return new(Idle: true, ActiveSessionCount: 0, AdapterBusy: false);
    }

    internal async Task<bool> IsProviderIdleAsync(string machineKey, string providerId, CancellationToken ct) =>
        (await CheckProviderIdleAsync(machineKey, providerId, ct)).Idle;

    internal async Task<bool> RetireLocalAdapterIfIdleAsync(string providerId, CancellationToken ct) =>
        await registry.RetireProviderIfIdleAsync(providerId, ct);

    internal IReadOnlyList<ActiveSessionBlockRef> FindProviderBlockers(string machineKey, string providerId, CancellationToken ct)
    {
        var list = new List<ActiveSessionBlockRef>();
        var targetMachineFilter = machineKey == "local" ? null : machineKey;
        var summarySnapshot = summaries.Snapshot();
        foreach (var (sessionId, summary) in summarySnapshot)
        {
            if (summary.RunId is null && summary.Background <= 0 && !summary.PendingAsk) continue;
            var info = sessions.Get(sessionId);
            if (info is null) continue;
            if (!string.Equals(info.Machine, targetMachineFilter, StringComparison.Ordinal)) continue;
            if (!string.Equals(info.Agent, providerId, StringComparison.Ordinal)) continue;
            var kind = summary.PendingAsk ? "turn" : summary.Background > 0 && summary.RunId is null ? "helper" : "turn";
            var detail = summary.PendingAsk ? "waiting_approval" : summary.Background > 0 ? "subagent_active" : "running_turn";
            list.Add(new(sessionId, string.IsNullOrWhiteSpace(info.Title) ? sessionId : info.Title, machineKey, providerId, kind, detail));
        }

        // Check in-progress Engine sign-ins and workflow runs mapped by engine_mirror (for remote) or local machine.
        var engineMachine = ResolveEngineMachineId(machineKey, ct);
        if (engineMachine is not null)
        {
            if (TableExists("engine_sign_in", ct))
            {
                var signIns = db.Query(
                    "SELECT id, state FROM engine_sign_in WHERE machine=$machine AND provider=$provider AND state IN ('starting','waiting_for_person','finishing')",
                    row => new ActiveSessionBlockRef(row.Text(0), $"{providerId} sign-in", machineKey, providerId, "sign_in", row.Text(1)),
                    ct, new SqlArg("$machine", engineMachine), new SqlArg("$provider", providerId));
                list.AddRange(signIns);
            }

            if (TableExists("engine_run", ct) && TableExists("engine_step", ct))
            {
                var workflows = db.Query("""
                    SELECT DISTINCT r.id, COALESCE(NULLIF(r.title,''), r.id)
                    FROM engine_run r
                    JOIN engine_step s ON s.run_id = r.id
                    LEFT JOIN session_info si ON si.session_id = s.session_id
                    WHERE r.machine=$machine AND r.ended_ms IS NULL
                      AND r.state NOT IN ('succeeded','failed','cancelled','completed')
                      AND (si.agent=$provider OR si.agent IS NULL)
                    """,
                    row => new ActiveSessionBlockRef(row.Text(0), row.Text(1), machineKey, providerId, "workflow", "workflow_running"),
                    ct, new SqlArg("$machine", engineMachine), new SqlArg("$provider", providerId));
                list.AddRange(workflows);
            }
        }

        if (activeOpsReader is not null)
        {
            foreach (var op in activeOpsReader(machineKey, providerId))
                list.Add(op);
        }
        return list;
    }

    internal async Task<IReadOnlyList<ActiveSessionBlockRef>> FindMachineBlockersAsync(
        string machineKey,
        bool includeTerminals,
        CancellationToken ct)
    {
        var blockers = new List<ActiveSessionBlockRef>();
        var targetMachineFilter = machineKey == "local" ? null : machineKey;
        foreach (var (sessionId, summary) in summaries.Snapshot())
        {
            if (summary.RunId is null && summary.Background <= 0 && !summary.PendingAsk) continue;
            var info = sessions.Get(sessionId);
            if (info is null || !string.Equals(info.Machine, targetMachineFilter, StringComparison.Ordinal)) continue;
            var kind = summary.PendingAsk ? "turn" : summary.Background > 0 && summary.RunId is null ? "helper" : "turn";
            var reason = summary.PendingAsk ? "pending_ask" : summary.Background > 0 && summary.RunId is null ? "subagent" : "running_turn";
            blockers.Add(new(sessionId, string.IsNullOrWhiteSpace(info.Title) ? sessionId : info.Title, machineKey, info.Agent, kind, reason));
        }

        var engineMachine = ResolveEngineMachineId(machineKey, ct);
        if (engineMachine is not null)
        {
            if (TableExists("engine_sign_in", ct))
            {
                blockers.AddRange(db.Query(
                    "SELECT id, provider, state FROM engine_sign_in WHERE machine=$machine AND state IN ('starting','waiting_for_person','finishing')",
                    row => new ActiveSessionBlockRef(row.Text(0), $"{row.Text(1)} sign-in", machineKey, row.Text(1), "sign_in", "sign_in"),
                    ct, new SqlArg("$machine", engineMachine)));
            }
            if (TableExists("engine_run", ct))
            {
                blockers.AddRange(db.Query(
                    "SELECT id, COALESCE(NULLIF(title,''), id) FROM engine_run WHERE machine=$machine AND ended_ms IS NULL AND state NOT IN ('succeeded','failed','cancelled','completed')",
                    row => new ActiveSessionBlockRef(row.Text(0), row.Text(1), machineKey, null, "workflow", "workflow_running"),
                    ct, new SqlArg("$machine", engineMachine)));
            }
        }

        if (activeOpsReader is not null)
            blockers.AddRange(activeOpsReader(machineKey, null));

        if (includeTerminals)
        {
            var terms = await ReadOpenTerminalsAsync(machineKey, ct);
            foreach (var term in terms)
                blockers.Add(new(term.Id, string.IsNullOrWhiteSpace(term.Command) ? Path.GetFileName(term.Cwd) : term.Command!, machineKey, null, "terminal", term.Cwd));
        }
        return blockers;
    }

    internal async Task<ApplyPreviewReply> BuildApplyPreviewAsync(
        string? targetMachine,
        IReadOnlyList<(string Machine, string? StagedVersion)> stagedMachines,
        CancellationToken ct)
    {
        var filterKey = string.IsNullOrEmpty(targetMachine) ? null : targetMachine;
        var scoped = filterKey is null
            ? stagedMachines
            : stagedMachines.Where(m => string.Equals(m.Machine, filterKey, StringComparison.Ordinal)).ToArray();

        var allSessions = new List<ApplyPreviewSession>();
        var allTerminals = new List<ApplyPreviewTerminal>();
        var idleMachines = new List<string>();
        var busyMachines = new List<string>();
        var machineInfos = new List<ApplyPreviewMachine>();
        string? targetVersion = null;

        foreach (var (machine, stagedVersion) in scoped)
        {
            targetVersion ??= stagedVersion;
            var blockers = await FindMachineBlockersAsync(machine, includeTerminals: false, ct);
            var terms = await ReadOpenTerminalsAsync(machine, ct);
            foreach (var blocker in blockers)
                allSessions.Add(new(machine, blocker.SessionId, blocker.Title, blocker.Provider, blocker.Detail ?? blocker.Kind));
            foreach (var term in terms)
                allTerminals.Add(new(machine, term.Id, string.IsNullOrWhiteSpace(term.Command) ? Path.GetFileName(term.Cwd) : term.Command, term.Cwd));

            var isIdle = blockers.Count == 0 && terms.Count == 0;
            if (isIdle) idleMachines.Add(machine);
            else busyMachines.Add(machine);

            machineInfos.Add(new(machine, stagedVersion, isIdle, blockers.Count, terms.Count));
        }

        var canApplyImmediately = scoped.Count > 0 && busyMachines.Count == 0 && allSessions.Count == 0 && allTerminals.Count == 0;
        return new(targetVersion, canApplyImmediately, allSessions, allTerminals, idleMachines, busyMachines, machineInfos);
    }

    internal async Task<IReadOnlyList<TerminalInfo>> ReadOpenTerminalsAsync(string machineKey, CancellationToken ct)
    {
        if (machineKey == "local")
        {
            if (localTerminals is null) return [];
            return localTerminals.List().Where(info => info.ExitCode is null).ToArray();
        }
        if (remoteTerminalsReader is null) return [];
        try
        {
            var list = await remoteTerminalsReader(machineKey, ct);
            return list.Where(info => info.ExitCode is null).ToArray();
        }
        catch (Exception error) when (error is CallFailed or OperationCanceledException or IOException)
        {
            return [];
        }
    }

    internal async Task CloseOpenTerminalsAsync(string machineKey, CancellationToken ct)
    {
        if (machineKey == "local")
        {
            if (localTerminals is null) return;
            foreach (var term in localTerminals.List().Where(info => info.ExitCode is null).ToArray())
                await localTerminals.CloseAsync(term.Id, ct);
            return;
        }
        if (remoteTerminalCloser is not null)
            await remoteTerminalCloser(machineKey, ct);
    }

    private bool TableExists(string tableName, CancellationToken ct) =>
        db.QueryFirst("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$tbl", row => row.Long(0), ct, new SqlArg("$tbl", tableName)) > 0;

    private string? ResolveEngineMachineId(string machineKey, CancellationToken ct)
    {
        if (machineKey == "local")
        {
            if (!TableExists("engine_meta", ct)) return null;
            return db.QueryFirst("SELECT machine_id FROM engine_meta WHERE singleton=1", row => row.Text(0), ct);
        }
        if (!TableExists("engine_mirror", ct)) return null;
        return db.QueryFirst("SELECT machine FROM engine_mirror WHERE name=$name AND state<>'retired'", row => row.Text(0), ct, new SqlArg("$name", machineKey));
    }
}
