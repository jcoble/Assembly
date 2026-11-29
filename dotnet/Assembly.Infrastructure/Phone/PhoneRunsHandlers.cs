using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Engine.Contracts;
using Assembly.Engine.Hosting;
using Assembly.Engine.Runs;
using Assembly.Engine.Workflows;
using Assembly.Engine.Workflows.Runs;
using Assembly.Infrastructure.Engine;
using Assembly.Infrastructure.Engine.Workflows;
using Assembly.Infrastructure.Http;
using Microsoft.AspNetCore.Http;

namespace Assembly.Infrastructure.Phone;

/// <summary>Phone workflow runs read and control endpoints backed by <see cref="EngineRuntime"/>.</summary>
internal sealed class PhoneRunsHandlers(
    EngineRuntime engine,
    TimeProvider time,
    WorkflowCommandRecovery? workflowRecovery = null)
{
    private const string NoRun = "No such run";

    public Task ListAsync(HttpContext context)
    {
        var (active, recent) = ((IEngineRuntime)engine).Read(scope =>
        {
            var all = ReadRuns(scope, null);
            var activeList = new List<RunProjection>();
            var recentList = new List<RunProjection>();
            foreach (var run in all)
            {
                if (IsTerminal(run.RawState))
                {
                    if (recentList.Count < 20) recentList.Add(run);
                }
                else activeList.Add(run);
            }
            return (activeList, recentList);
        }, context.RequestAborted);

        return JsonReply.WriteAsync(context, StatusCodes.Status200OK, json =>
        {
            json.WriteStartObject();
            json.WriteStartArray("active");
            foreach (var run in active) WriteRunRow(json, run);
            json.WriteEndArray();
            json.WriteStartArray("recent");
            foreach (var run in recent) WriteRunRow(json, run);
            json.WriteEndArray();
            json.WriteEndObject();
        });
    }

    public async Task DetailAsync(HttpContext context)
    {
        var runId = Uri.UnescapeDataString(PhoneReadHandlers.RouteId(context, "id"));
        var detail = ((IEngineRuntime)engine).Read(scope => ReadRunDetail(scope, runId), context.RequestAborted);
        if (detail is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoRun);
            return;
        }
        await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json => WriteRunDetail(json, detail));
    }

    public async Task ControlAsync(HttpContext context)
    {
        var peer = PhonePairRoutes.PeerOf(context)!;
        var runId = Uri.UnescapeDataString(PhoneReadHandlers.RouteId(context, "id"));
        var action = PhoneReadHandlers.RouteId(context, "action");
        EngineCommand? command = action switch
        {
            "pause" => new PauseWorkflow(),
            "resume" => new ResumeWorkflow(),
            "stop" or "cancel" => new CancelRun(),
            _ => null,
        };
        if (command is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, "Unknown run action");
            return;
        }
        var target = ((IEngineRuntime)engine).Read(scope => ReadRunTarget(scope, runId), context.RequestAborted);
        if (target is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoRun);
            return;
        }
        try
        {
            var result = ((IEngineRuntime)engine).Write(scope =>
            {
                PhoneDevices.EnsureCurrentPeer(scope, peer);
                var ctx = new CommandContext(Guid.NewGuid(), engine.Machine, new(ActorKind.Window, "owner"),
                    runId, target.Version, target.Epoch, time.GetUtcNow().ToUnixTimeMilliseconds(),
                    new CommandOrigin("phone", peer.DeviceId, null));
                return engine.Commands.Apply(scope, ctx, command);
            });
            if (!result.Applied)
            {
                await RefuseCommandAsync(context, result.Error, action);
                return;
            }
            var updated = ((IEngineRuntime)engine).Read(scope => ReadRuns(scope, runId).FirstOrDefault(), context.RequestAborted);
            if (updated is null) { await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoRun); return; }
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json => WriteRunRow(json, updated));
        }
        catch (UnauthorizedAccessException)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status401Unauthorized, PhonePairRoutes.RemovedError);
        }
    }

    public async Task RetryStepAsync(HttpContext context)
    {
        var peer = PhonePairRoutes.PeerOf(context)!;
        var runId = Uri.UnescapeDataString(PhoneReadHandlers.RouteId(context, "id"));
        var stepParam = Uri.UnescapeDataString(PhoneReadHandlers.RouteId(context, "step"));
        var (body, tooLarge) = await PhonePairRoutes.ReadBoundedJsonAsync(context, PhonePairRoutes.MaxBodyBytes);
        if (tooLarge) { await JsonReply.ErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "The request body is over 64 KiB"); return; }
        if (body is null || !body.Value.TryGetProperty("attempt", out var attemptEl) ||
            attemptEl.ValueKind != JsonValueKind.Number || !attemptEl.TryGetInt32(out var attempt) || attempt < 0)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status400BadRequest, "The request body is not valid");
            return;
        }
        var target = ((IEngineRuntime)engine).Read(scope => ReadStepTarget(scope, runId, stepParam), context.RequestAborted);
        if (target is null)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, "No such run or step");
            return;
        }
        var commandId = DeterministicGuid($"phone:retry:{runId}:{target.StepId}:{attempt}");
        var origin = new CommandOrigin("phone", peer.DeviceId, null);
        var retryCommand = new RetryWorkflowStep(target.StepId);
        var windowCommand = new WindowCommand(commandId, runId, target.RunVersion, target.Epoch, retryCommand);
        var prepared = await WorkflowControlRetryPreparation.PrepareAsync(engine, time, workflowRecovery, windowCommand, origin, context.RequestAborted);
        try
        {
            var result = ((IEngineRuntime)engine).Write(scope =>
            {
                PhoneDevices.EnsureCurrentPeer(scope, peer);
                if (prepared is not null) return prepared(scope);
                var ctx = new CommandContext(commandId, engine.Machine, new(ActorKind.Window, "owner"),
                    runId, target.RunVersion, target.Epoch, time.GetUtcNow().ToUnixTimeMilliseconds(), origin);
                return engine.Commands.Apply(scope, ctx, retryCommand);
            });
            if (!result.Applied)
            {
                await RefuseCommandAsync(context, result.Error, "retry");
                return;
            }
            var updated = ((IEngineRuntime)engine).Read(scope => ReadRuns(scope, runId).FirstOrDefault(), context.RequestAborted);
            if (updated is null) { await JsonReply.ErrorAsync(context, StatusCodes.Status404NotFound, NoRun); return; }
            await JsonReply.WriteAsync(context, StatusCodes.Status200OK, json => WriteRunRow(json, updated));
        }
        catch (UnauthorizedAccessException)
        {
            await JsonReply.ErrorAsync(context, StatusCodes.Status401Unauthorized, PhonePairRoutes.RemovedError);
        }
    }

    private static Task RefuseCommandAsync(HttpContext context, string? error, string action)
    {
        var message = error switch
        {
            "invalid_transition" when action == "pause" => "Only a running workflow can be paused",
            "invalid_transition" when action == "resume" => "Only a paused workflow can be resumed",
            "invalid_transition" when action == "retry" => "Only a failed or waiting step can be retried",
            "invalid_transition" => "That run cannot perform this action right now",
            "version_conflict" or "stale_epoch" => "The run changed; refresh and try again",
            _ => error ?? "Action refused",
        };
        return JsonReply.ErrorAsync(context, StatusCodes.Status409Conflict, message);
    }

    private List<RunProjection> ReadRuns(IReadScope scope, string? runId) => scope.Query("""
        SELECT r.id, r.state, r.paused, r.title, r.definition_path, r.branch, r.created_ms, r.updated_ms,
               (SELECT COALESCE(st.definition_key, st.name, st.id) FROM engine_step st
                WHERE st.run_id=r.id AND st.state IN ('waiting','running')
                ORDER BY CASE WHEN st.state='waiting' THEN 0 ELSE 1 END, st.updated_ms DESC LIMIT 1),
               (SELECT COALESCE(MAX(st.round), MAX(st.attempt), 1) FROM engine_step st WHERE st.run_id=r.id),
               (SELECT pr.url FROM engine_pr pr WHERE pr.run_id=r.id ORDER BY pr.updated_ms DESC LIMIT 1),
               (SELECT n.id FROM engine_needs_me n WHERE n.run_id=r.id AND n.state='open' ORDER BY n.created_ms DESC LIMIT 1)
        FROM engine_run r
        WHERE r.machine=$machine AND ($id IS NULL OR r.id=$id)
        ORDER BY r.updated_ms DESC, r.id DESC
        LIMIT 100
        """, row =>
    {
        var id = row.Text(0);
        var rawState = row.Text(1);
        var paused = row.Long(2) != 0;
        var title = row.IsNull(3) ? null : row.Text(3);
        var defPath = row.IsNull(4) ? null : row.Text(4);
        var workflow = string.IsNullOrWhiteSpace(defPath) ? "Workflow" : Path.GetFileNameWithoutExtension(defPath);
        return new RunProjection(
            Id: id,
            RawState: rawState,
            DisplayState: MapRunState(rawState, paused),
            TaskKey: null,
            TaskTitle: title,
            Workflow: workflow,
            Branch: row.IsNull(5) ? null : row.Text(5),
            StartedAt: row.Long(6),
            UpdatedAt: row.Long(7),
            CurrentStep: row.IsNull(8) ? null : row.Text(8),
            Round: Math.Max(1, (int)row.Long(9)),
            PrUrl: row.IsNull(10) ? null : row.Text(10),
            WaitingItemId: row.IsNull(11) ? null : row.Text(11));
    }, new SqlArg("$machine", engine.Machine), new("$id", runId));

    private RunDetailProjection? ReadRunDetail(IReadScope scope, string runId)
    {
        var run = ReadRuns(scope, runId).FirstOrDefault();
        if (run is null) return null;
        var steps = scope.Query("""
            SELECT COALESCE(definition_key, id), kind, state, attempt, started_ms, ended_ms,
                   COALESCE(explanation, detail, outcome_reason)
            FROM engine_step WHERE run_id=$run
            ORDER BY created_ms ASC, id ASC
            """, row => new StepProjection(
                Id: row.Text(0),
                Kind: MapStepKind(row.IsNull(1) ? null : row.Text(1)),
                State: MapStepState(row.Text(2)),
                Attempt: Math.Max(1, (int)row.Long(3)),
                StartedAt: row.IsNull(4) ? null : row.Long(4),
                EndedAt: row.IsNull(5) ? null : row.Long(5),
                Summary: row.IsNull(6) ? null : row.Text(6)),
            new SqlArg("$run", runId));
        var timeline = scope.Query("""
            SELECT at_ms, kind, step_id, safe_body_json FROM engine_workflow_history
            WHERE run_id=$run AND machine=$machine
            ORDER BY history_seq DESC LIMIT 20
            """, row =>
        {
            var kind = row.Text(1).Replace('_', ' ');
            var step = row.IsNull(2) ? null : row.Text(2);
            var text = step is null ? kind : $"{step}: {kind}";
            return (At: row.Long(0), Text: text);
        }, new SqlArg("$run", runId), new("$machine", engine.Machine));
        timeline.Reverse();
        return new RunDetailProjection(run, steps, timeline);
    }

    private RunTarget? ReadRunTarget(IReadScope scope, string runId) => scope.QueryFirst("""
        SELECT r.version, s.epoch FROM engine_run r JOIN engine_session s ON s.id=r.owner_session_id
        WHERE r.id=$run AND r.machine=$machine
        """, row => new RunTarget(row.Long(0), row.Long(1)),
        new SqlArg("$run", runId), new("$machine", engine.Machine));

    private StepTarget? ReadStepTarget(IReadScope scope, string runId, string stepKeyOrId) => scope.QueryFirst("""
        SELECT st.id, r.version, s.epoch FROM engine_step st
        JOIN engine_run r ON r.id=st.run_id
        JOIN engine_session s ON s.id=r.owner_session_id
        WHERE st.run_id=$run AND r.machine=$machine AND (st.id=$step OR st.definition_key=$step)
        LIMIT 1
        """, row => new StepTarget(row.Text(0), row.Long(1), row.Long(2)),
        new SqlArg("$run", runId), new("$machine", engine.Machine), new("$step", stepKeyOrId));

    private static void WriteRunRow(Utf8JsonWriter json, RunProjection run)
    {
        json.WriteStartObject();
        WriteRunFields(json, run);
        json.WriteEndObject();
    }

    private static void WriteRunDetail(Utf8JsonWriter json, RunDetailProjection detail)
    {
        json.WriteStartObject();
        WriteRunFields(json, detail.Run);
        if (detail.Run.Branch is null) json.WriteNull("branch"); else json.WriteString("branch", detail.Run.Branch);
        json.WriteStartArray("steps");
        foreach (var step in detail.Steps)
        {
            json.WriteStartObject();
            json.WriteString("id", step.Id);
            json.WriteString("kind", step.Kind);
            json.WriteString("state", step.State);
            json.WriteStartArray("attempts");
            json.WriteStartObject();
            json.WriteNumber("n", step.Attempt);
            json.WriteString("state", step.State);
            if (step.StartedAt is { } started) json.WriteNumber("startedAt", started); else json.WriteNull("startedAt");
            if (step.EndedAt is { } ended) json.WriteNumber("endedAt", ended); else json.WriteNull("endedAt");
            if (step.Summary is null) json.WriteNull("summary"); else json.WriteString("summary", step.Summary);
            json.WriteNull("findings");
            json.WriteStartArray("failingCommands");
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteStartArray("timeline");
        foreach (var entry in detail.Timeline)
        {
            json.WriteStartObject();
            json.WriteNumber("at", entry.At);
            json.WriteString("text", entry.Text);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void WriteRunFields(Utf8JsonWriter json, RunProjection run)
    {
        json.WriteString("id", run.Id);
        if (run.TaskKey is null) json.WriteNull("taskKey"); else json.WriteString("taskKey", run.TaskKey);
        if (run.TaskTitle is null) json.WriteNull("taskTitle"); else json.WriteString("taskTitle", run.TaskTitle);
        json.WriteString("workflow", run.Workflow);
        json.WriteString("state", run.DisplayState);
        if (run.CurrentStep is null) json.WriteNull("currentStep"); else json.WriteString("currentStep", run.CurrentStep);
        json.WriteNumber("round", run.Round);
        json.WriteNumber("startedAt", run.StartedAt);
        json.WriteNumber("updatedAt", run.UpdatedAt);
        json.WriteBoolean("iMerge", false);
        if (run.PrUrl is null) json.WriteNull("prUrl"); else json.WriteString("prUrl", run.PrUrl);
        if (run.WaitingItemId is null) json.WriteNull("waitingItemId"); else json.WriteString("waitingItemId", run.WaitingItemId);
    }

    private static bool IsTerminal(string state) => state is "completed" or "succeeded" or "failed" or "cancelled";

    private static string MapRunState(string state, bool paused) => state switch
    {
        "succeeded" or "completed" => "completed",
        "failed" => "failed",
        "cancelled" or "cancelling" => "cancelled",
        _ when paused => "paused",
        "needs_me" => "waiting-input",
        _ => "running",
    };

    private static string MapStepKind(string? kind) => kind switch
    {
        "command" => "run",
        "review" => "review",
        "gate" => "gate",
        _ => "agent",
    };

    private static string MapStepState(string state) => state switch
    {
        "succeeded" => "completed",
        "waiting" => "waiting-input",
        "pending" => "blocked",
        _ => state,
    };

    private static Guid DeterministicGuid(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    private sealed record RunTarget(long Version, long Epoch);
    private sealed record StepTarget(string StepId, long RunVersion, long Epoch);
    private sealed record RunProjection(string Id, string RawState, string DisplayState, string? TaskKey, string? TaskTitle,
        string Workflow, string? Branch, long StartedAt, long UpdatedAt, string? CurrentStep, int Round, string? PrUrl, string? WaitingItemId);
    private sealed record StepProjection(string Id, string Kind, string State, int Attempt, long? StartedAt, long? EndedAt, string? Summary);
    private sealed record RunDetailProjection(RunProjection Run, IReadOnlyList<StepProjection> Steps, IReadOnlyList<(long At, string Text)> Timeline);
}
