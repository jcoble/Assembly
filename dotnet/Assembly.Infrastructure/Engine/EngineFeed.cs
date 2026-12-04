using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Calls;
using Assembly.Application.Features.Chat.AgentCwd;
using Assembly.Application.Features.Chat.Rows;
using Assembly.Engine;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Domain.Events;
using Assembly.Domain.Rows;
using Assembly.Engine.Contracts;
using Assembly.Engine.Messages;
using Assembly.Engine.Hosting;
using Assembly.Engine.NeedsMe;
using Assembly.Engine.Recording;
using Assembly.Engine.Sessions;
using Assembly.Infrastructure.Engine.Helpers;

namespace Assembly.Infrastructure.Engine;

/// <summary>Translates owning provider facts inside the chat writer; owns no adapter or background work.</summary>
public sealed partial class EngineFeed(EngineRuntime runtime, TextWriter log, TimeProvider time,
    EngineHelperCards? helperCards = null, AgentCwdTracker? cwdTracker = null) : ISessionFeed
{
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(null, global::Assembly.Engine.EngineJson.Default.String);

    public SessionObservation? Capture(string sessionId)
    {
        var observed = ((IEngineRuntime)runtime).Read(scope => CaptureObservation(scope, sessionId), CancellationToken.None);
        if (observed is null) Diagnostic("owning_session_missing");
        return observed;
    }

    private SessionObservation? CaptureObservation(IReadScope scope, string sessionId) => scope.QueryFirst("""
        SELECT s.id,COALESCE(st.run_id,s.run_id),st.id,st.attempt,s.epoch
        FROM engine_session s LEFT JOIN engine_step st ON st.id=(
            SELECT id FROM engine_step WHERE session_id=s.id AND state IN ('running','waiting')
            ORDER BY updated_ms DESC,id LIMIT 1)
        WHERE s.id=$id AND s.machine=$machine AND s.holder='local' AND s.reserved_epoch IS NULL
          AND s.state NOT IN ('foreign','ended','handing_off')
        """, r => new SessionObservation(r.Text(0), Text(r, 1), Text(r, 2),
            r.IsNull(3) ? null : checked((int)r.Long(3)), r.Long(4)),
        new SqlArg("$id", sessionId), new SqlArg("$machine", runtime.Machine));

    public void ObserveBatch(IWriteScope scope, SessionObservation observed, string acpSessionId, IReadOnlyList<AgentEvent> events)
    {
        foreach (var e in events)
            switch (e)
            {
                case TurnStarted: State(scope, observed, "running", acpSessionId, null); break;
                case TurnEnded: State(scope, observed, "idle", acpSessionId, null); break;
                case TurnFailed failed: State(scope, observed, "idle", acpSessionId, failed.Code ?? "provider_failed"); break;
                case AgentLost: State(scope, observed, "lost", null, "provider_gone"); break;
                case ToolCallChanged tool: Tool(scope, observed, acpSessionId, tool); break;
            }
        if (events.Any(e => e is TurnStarted or TurnEnded or TurnFailed or AgentLost))
            helperCards?.Observe(scope, observed.SessionId);
        if (cwdTracker is not null && events.Any(e => e is ToolCallChanged or TerminalChanged { Cwd.Length: > 0 } or AgentLost))
        {
            var sessionInfo = scope.QueryFirst(
                "SELECT folder, provider_session_id FROM engine_session WHERE id=$id AND machine=$machine",
                r => (Folder: r.Text(0), ProviderSessionId: Text(r, 1)),
                new SqlArg("$id", observed.SessionId), new SqlArg("$machine", runtime.Machine));
            if (!string.IsNullOrWhiteSpace(sessionInfo.Folder)
                && (sessionInfo.ProviderSessionId is null || string.Equals(sessionInfo.ProviderSessionId, acpSessionId, StringComparison.Ordinal)))
            {
                var capturedEvents = events.ToArray();
                var capturedFolder = sessionInfo.Folder;
                scope.AfterCommit(() => cwdTracker.ObserveBatch(observed.SessionId, capturedFolder, acpSessionId, capturedEvents));
            }
        }
    }

    public void Connected(IWriteScope scope, SessionObservation observed, string acpSessionId, bool canSteer)
    {
        var result = Apply(scope, observed, "session", observed.SessionId,
            new ReportCapabilities(canSteer, acpSessionId, AttributionOf(observed)));
        if (!result.Applied) throw new CallFailed("provider_fact_refused", "provider_fact_refused");
        if (CurrentState(scope, observed.SessionId) == "lost") State(scope, observed, "idle", acpSessionId, null);
        helperCards?.Observe(scope, observed.SessionId);
        if (cwdTracker is not null)
            scope.AfterCommit(() => cwdTracker.OnSessionConnected(observed.SessionId, acpSessionId));
    }

    public void Lost(IWriteScope scope, SessionObservation observed, string reason)
    {
        State(scope, observed, "lost", null, reason);
        helperCards?.Observe(scope, observed.SessionId);
        if (cwdTracker is not null)
            scope.AfterCommit(() => cwdTracker.OnSessionRestarted(observed.SessionId));
    }

    private void State(IWriteScope scope, SessionObservation observed, string state, string? acpSessionId, string? reason)
    {
        var current = scope.QueryFirst("SELECT state,activity_state FROM engine_session WHERE id=$id AND machine=$machine",
            r => (State: r.Text(0), Activity: r.Text(1)), new SqlArg("$id", observed.SessionId), new SqlArg("$machine", runtime.Machine));
        if (current.State == state || current.State == "needs_me" && current.Activity == state) return;
        Apply(scope, observed, "session", observed.SessionId, new SetSessionState(state, acpSessionId, reason));
    }

    public Action<IWriteScope> PrepareAsked(SessionObservation observed, string askId, AskPayload card, JsonRpcRequestContext request)
    {
        var command = EngineCommands.PrepareNeedCommand(new OpenNeed(observed.SessionId, observed.RunId, observed.StepId,
            card.Kind, card.Message ?? card.Title ?? "", card.Options?.Select(o => o.OptionId).ToArray() ?? [],
            request.ProviderRequestId, askId, null, JsonSerializer.SerializeToElement(card, RowJsonContext.Rows.AskPayload)));
        var factId = Guid.NewGuid();
        return scope => ApplyNeedFact(scope, observed, askId, command, factId, opening: true);
    }

    public Action<IWriteScope> PrepareSettled(SessionObservation observed, string askId, string how, JsonElement? answer, string reason)
    {
        var command = EngineCommands.PrepareNeedCommand(new ResolveNeed(how, answer, reason));
        var factId = Guid.NewGuid();
        return scope => ApplyNeedFact(scope, observed, askId, command, factId, opening: false);
    }

    public Action<IWriteScope> PreparePolicyAnswered(SessionObservation observed, JsonRpcRequestContext request, string method, JsonElement outcome)
    {
        var requestId = request.ProviderRequestId;
        var command = EngineCommands.PrepareNeedCommand(new ResolveNeed("answered", outcome, "policy_answered"));
        var factId = Guid.NewGuid();
        return scope =>
        {
            var id = scope.QueryFirst("""
                SELECT id FROM engine_needs_me WHERE session_id=$session AND machine=$machine AND provider_request_id=$request
                """, r => r.Text(0), new SqlArg("$session", observed.SessionId), new SqlArg("$machine", runtime.Machine),
                new SqlArg("$request", requestId));
            if (id is not null) ApplyNeedFact(scope, observed, id, command, factId, opening: false);
        };
    }

    private void ApplyNeedFact(IWriteScope scope, SessionObservation observed, string askId,
        PreparedNeedCommand command, Guid factId, bool opening)
    {
        var need = scope.QueryFirst("""
            SELECT version,state FROM engine_needs_me WHERE id=$id AND session_id=$session AND machine=$machine
            """, r => new { Version = r.Long(0), State = r.Text(1) }, new SqlArg("$id", askId),
            new SqlArg("$session", observed.SessionId), new SqlArg("$machine", runtime.Machine));
        if (!opening && (need is null || need.State != "open")) return;
        var current = scope.QueryFirst("""
            SELECT s.id,COALESCE(st.run_id,s.run_id),st.id,st.attempt,s.epoch
            FROM engine_session s LEFT JOIN engine_step st ON st.id=(
                SELECT id FROM engine_step WHERE session_id=s.id AND state IN ('running','waiting')
                ORDER BY updated_ms DESC,id LIMIT 1)
            WHERE s.id=$id AND s.machine=$machine AND s.holder='local' AND s.reserved_epoch IS NULL
                AND s.state NOT IN ('foreign','ended','handing_off')
            """, r => new SessionObservation(r.Text(0), Text(r, 1), Text(r, 2),
                r.IsNull(3) ? null : checked((int)r.Long(3)), r.Long(4)),
            new SqlArg("$id", observed.SessionId), new SqlArg("$machine", runtime.Machine));
        if (current != observed) throw new CallFailed("provider_request_changed");
        var result = runtime.Commands.ApplyPreparedNeed(scope,
            new(factId, runtime.Machine, new(ActorKind.System, "adapter"), askId, opening ? 0 : need!.Version,
                observed.Epoch, time.GetUtcNow().ToUnixTimeMilliseconds(), new("adapter", null, null)), command);
        if (!result.Applied) throw new CallFailed(result.Error ?? "provider_fact_refused", result.Error);
    }

    private void Tool(IWriteScope scope, SessionObservation observed, string acpSessionId, ToolCallChanged change)
    {
        if (change.Fields.AcpSessionId != acpSessionId) { Diagnostic("tool_session_mismatch"); return; }
        var boundary = acpSessionId + "/" + change.ToolCallId;
        var original = scope.QueryFirst("""
            SELECT id,session_id,run_id,step_id,attempt,epoch,ended_ms FROM engine_tool_call
            WHERE machine=$machine AND session_id=$session AND boundary='acp' AND boundary_id=$boundary
            """, r => new
        {
            Id = r.Text(0),
            A = new Attribution(r.Text(1), Text(r, 2), Text(r, 3),
                r.IsNull(4) ? null : checked((int)r.Long(4)), r.Long(5)),
            Ended = !r.IsNull(6)
        },
            new SqlArg("$machine", runtime.Machine), new SqlArg("$session", observed.SessionId), new SqlArg("$boundary", boundary));
        if (original is null)
        {
            // Started means first observed by UpdateReader; a bare terminal patch is not an original start.
            if (!change.Started || string.IsNullOrWhiteSpace(change.Fields.Name))
            { Diagnostic("tool_start_provenance_missing"); return; }
            var input = change.Fields.Input ?? Empty;
            var id = Guid.NewGuid().ToString("N");
            var start = new ToolStarted(AttributionOf(observed), "acp", boundary,
                change.Fields.Name, input, Bytes(input));
            var result = Apply(scope, observed, "tool_call", id, start);
            if (!result.Applied) return;
            original = new { Id = id, A = start.Attribution, Ended = false };
        }
        if (original.Ended || change.Fields.Status is not ("completed" or "failed" or "cancelled")) return;
        var output = JsonSerializer.SerializeToElement(change.Fields.Output, global::Assembly.Engine.EngineJson.Default.String);
        var originalObservation = new SessionObservation(original.A.SessionId, original.A.RunId, original.A.StepId, original.A.Attempt, original.A.Epoch);
        Apply(scope, originalObservation, "tool_call", original.Id,
            new ToolEnded(original.A, change.Fields.Status, output, change.Fields.Output is { } text ? Encoding.UTF8.GetByteCount(text) : 0));
    }

    public bool Complete(IWriteScope scope, SessionObservation observed, string acpSessionId, SessionTurnFinalization final)
    {
        if (string.IsNullOrWhiteSpace(final.ProviderMessageId)) { Diagnostic("provider_message_id_missing"); return false; }
        try
        {
            var u = final.Usage;
            if (u?.InputTokens < 0 || u?.OutputTokens < 0 || u?.CachedReadTokens < 0 || u?.CachedWriteTokens < 0 || final.CostUsd < 0)
                throw new OverflowException();
            long? input = u is { InputTokens: { } uncached, CachedReadTokens: { } read, CachedWriteTokens: { } write }
                ? checked(uncached + read + write) : null;
            long? cost = final.CostUsd is { } usd
                ? checked((long)decimal.Round(usd * 1_000_000_000m, 0, MidpointRounding.ToEven)) : null;
            var duration = checked(Math.Max(final.EndedAt, final.StartedAt) - final.StartedAt);
            return Apply(scope, observed, "usage", Guid.NewGuid().ToString("N"), new TurnUsage(AttributionOf(observed),
                final.ProviderMessageId, input, u?.OutputTokens, u?.CachedReadTokens, cost, duration)).Applied;
        }
        catch (OverflowException) { Diagnostic("invalid_usage_metric"); return false; }
    }

    private CommandResult Apply(IWriteScope scope, SessionObservation observed, string kind, string id, EngineCommand command)
    {
        var result = runtime.SubmitCurrent(scope, kind, id, command, observed.Epoch);
        if (!result.Applied) Diagnostic(result.Error ?? "fact_refused");
        return result;
    }
    private string? CurrentState(IReadScope scope, string id) => scope.QueryFirst(
        "SELECT state FROM engine_session WHERE id=$id AND machine=$machine", r => r.Text(0),
        new SqlArg("$id", id), new SqlArg("$machine", runtime.Machine));
    private static Attribution AttributionOf(SessionObservation observed) =>
        new(observed.SessionId, observed.RunId, observed.StepId, observed.Attempt, observed.Epoch);
    private static string? Text(IRow r, int column) => r.IsNull(column) ? null : r.Text(column);
    private static long Bytes(JsonElement value) => Encoding.UTF8.GetByteCount(value.GetRawText());
    private void Diagnostic(string code) => log.WriteLine($"engine feed: {code}");
    public void BlockSignInNeeded(IWriteScope scope, SessionObservation observed, string acpSessionId, AuthTerminalProof binding)
    {
        BlockAuth(scope, observed, binding, acpSessionId);
    }

    public void SignInNeeded(IWriteScope scope, SessionObservation observed, string acpSessionId, long terminalSeq, AuthTerminalProof proof)
    {
        ReportAuth(scope, observed, terminalSeq, proof, acpSessionId);
    }

    public void BlockFailedOpenSignInNeeded(IWriteScope scope, SessionObservation observed, AuthTerminalProof binding)
    {
        BlockAuth(scope, observed, binding, null);
    }

    public void FailedOpenSignInNeeded(IWriteScope scope, SessionObservation observed, long terminalSeq, AuthTerminalProof proof)
    {
        ReportAuth(scope, observed, terminalSeq, proof, null);
    }

    public void RetryStarted(IWriteScope scope, SessionObservation observed, AuthRetryExecution execution)
    {
        var context = new CommandContext(Guid.Parse(execution.ChatRunId), runtime.Machine, new(ActorKind.System, "adapter"),
            "auth-retry/" + execution.ChatRunId, 0, execution.Epoch, time.GetUtcNow().ToUnixTimeMilliseconds());
        var result = runtime.Commands.Apply(scope, context, new RecordAuthRetryStarted(observed.SessionId, execution),
            CaptureObservation(scope, observed.SessionId) == observed ? null : "provider_auth_fact_refused");
        if (!result.Applied) throw new CallFailed(result.Error ?? "provider_auth_fact_refused", result.Error);
    }

    private void BlockAuth(IWriteScope scope, SessionObservation observed, AuthTerminalProof binding, string? acp)
    {
        var context = new CommandContext(binding.BlockCommandId, runtime.Machine, new(ActorKind.System, "adapter"),
            "auth-blocker/" + binding.BlockCommandId.ToString("N"), 0, binding.Epoch, time.GetUtcNow().ToUnixTimeMilliseconds());
        var result = runtime.Commands.Apply(scope, context, new BlockSignInNeeded(observed.SessionId, binding), AuthObservationError(scope, observed, binding, acp));
        RequireAuthResult(result, observed);
    }

    private void ReportAuth(IWriteScope scope, SessionObservation observed, long terminalSeq, AuthTerminalProof proof, string? acp)
    {
        var context = new CommandContext(proof.ObservationId, runtime.Machine, new(ActorKind.System, "adapter"),
            "auth-terminal/" + proof.ObservationId.ToString("N"), 0, proof.Epoch, time.GetUtcNow().ToUnixTimeMilliseconds());
        var result = runtime.Commands.Apply(scope, context, new ReportSignInNeeded(observed.SessionId, terminalSeq, proof), AuthObservationError(scope, observed, proof, acp));
        RequireAuthResult(result, observed);
    }

    private string? AuthObservationError(IReadScope scope, SessionObservation observed, AuthTerminalProof proof, string? acp)
    {
        if (proof.Epoch != observed.Epoch || proof.Delivery is null ||
            (acp is not null
                ? string.IsNullOrWhiteSpace(acp) || proof.Version != 1 || proof.AcpSessionId != acp || proof.OpenFailure is not null
                : proof.Version != 2 || proof.AcpSessionId is not null || proof.ProviderMessageId is not null ||
                    proof.OpenFailure is not { } stage || !Enum.IsDefined(stage)))
            return "provider_auth_fact_refused";
        var original = proof.Delivery!;
        var state = scope.QueryFirst("""
            SELECT state FROM engine_outbox WHERE id=$id AND machine=$machine AND session_id=$session AND kind='send' AND attempt=$claim
            """, row => row.Text(0), new SqlArg("$id", original.EffectId), new("$machine", runtime.Machine),
            new("$session", observed.SessionId), new("$claim", original.ClaimAttempt));
        if (state == "done")
            // Original historical workflow authority is a held source gate; the latest tuple cannot replace it.
            return observed.RunId is not null || observed.StepId is not null || observed.Attempt is not null ? "provider_auth_fact_refused" : null;
        return state == "inflight" && CaptureObservation(scope, observed.SessionId) == observed ? null : "provider_auth_fact_refused";
    }

    private static void RequireAuthResult(CommandResult result, SessionObservation observed)
    {
        if (!result.Applied && !(result is { Late: false, Error: "expired_unbound_terminal", Version: 0, Seq: 0 } && result.Epoch == observed.Epoch))
            throw new CallFailed(result.Error ?? "provider_auth_fact_refused", result.Error);
    }
}
