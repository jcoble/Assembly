using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Projects;
using Assembly.Engine.Contracts;
using Assembly.Engine.Hosting;
using Assembly.Engine.Workflows.Definitions;
using Assembly.Engine.Workflows.Runs;
using Assembly.Infrastructure.Remote;
using EngineWorkflowQueries = Assembly.Engine.Workflows.Reading.WorkflowQueries;

namespace Assembly.Infrastructure.Engine.Workflows;

public sealed record WorkflowCreateRunArgs(
    string WorkflowPath,
    string? ProjectId = null,
    string? RepoRoot = null,
    string? OwnerSessionId = null,
    string? Request = null,
    string? RequestKey = null,
    JsonElement? Task = null,
    JsonElement? Inputs = null,
    string? Machine = null);

internal sealed partial class WorkflowCalls
{
    private void RegisterCreateRun(ICallRegistry calls) =>
        calls.Write(
            "workflow",
            "createRun",
            WorkflowReadCallsJson.Default.WorkflowCreateRunArgs,
            WorkflowReadCallsJson.Default.JsonElement,
            CreateRunAsync,
            order: args => $"workflow:create:{args.Machine ?? "local"}:{args.ProjectId ?? args.RepoRoot}");

    internal async Task<Func<IWriteScope, JsonElement>> CreateRunAsync(WorkflowCreateRunArgs args, CallContext call)
    {
        Owner(call);
        if (string.IsNullOrWhiteSpace(args.WorkflowPath))
            throw new CallBadArguments("workflowPath is required.");

        var requestedMachine = string.IsNullOrWhiteSpace(args.Machine) ? null : args.Machine.Trim();
        if (requestedMachine is not null &&
            !string.Equals(requestedMachine, "local", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(requestedMachine, runtime.Machine, StringComparison.Ordinal))
        {
            var forwarded = await ForwardCreateRunAsync(requestedMachine, args, call.Cancellation).ConfigureAwait(false);
            return _ => forwarded;
        }

        // Check if the referenced project belongs to a remote machine.
        if (projects is not null && !string.IsNullOrWhiteSpace(args.ProjectId) &&
            projects.Get(args.ProjectId.Trim()) is { RemovedAt: null } remoteProject &&
            remoteProject.Machine != "local")
        {
            var forwarded = await ForwardCreateRunAsync(
                remoteProject.Machine,
                args with { RepoRoot = remoteProject.RootPath, ProjectId = null },
                call.Cancellation).ConfigureAwait(false);
            return _ => forwarded;
        }

        using var emptyInputs = JsonDocument.Parse("{}");
        var inputs = args.Inputs is { ValueKind: JsonValueKind.Object } supplied ? supplied.Clone() : emptyInputs.RootElement.Clone();
        var task = args.Task is { ValueKind: JsonValueKind.Object } suppliedTask ? suppliedTask.Clone() : (JsonElement?)null;
        var requestText = ResolveRequestText(args.Request, task, args.WorkflowPath);
        var requestKey = string.IsNullOrWhiteSpace(args.RequestKey) ? Guid.NewGuid().ToString("N") : args.RequestKey.Trim();

        var preparedTuple = ((IEngineRuntime)runtime).Read(scope =>
        {
            var project = ResolveLocalProject(scope, runtime.Machine, args.ProjectId, args.RepoRoot);
            var (ownerSessionId, ownerEpoch) = ResolveOwnerSession(scope, runtime.Machine, args.OwnerSessionId, project.Id);
            var context = new CommandContext(
                Guid.NewGuid(),
                runtime.Machine,
                new(ActorKind.Window, "owner"),
                Guid.NewGuid().ToString("N"),
                0,
                ownerEpoch,
                0,
                new CommandOrigin("desktop", null, null));
            var startRequest = new WorkflowStartRequest(
                context.CommandId,
                context.EntityId,
                0,
                ownerEpoch,
                ownerSessionId,
                requestKey,
                args.WorkflowPath.Trim(),
                project.RootPath,
                requestText,
                task,
                inputs);
            var existing = WorkflowStarts.PrepareExisting(scope, context, startRequest, project, call.Cancellation);
            return (Project: project, Context: context, Request: startRequest, Existing: existing);
        }, call.Cancellation);

        var prepared = preparedTuple.Existing;
        if (prepared is null)
        {
            try
            {
                var snapshot = WorkflowLoader.Load(preparedTuple.Project.RootPath, preparedTuple.Request.Path, call.Cancellation);
                prepared = WorkflowStarts.Prepare(preparedTuple.Context, preparedTuple.Request, snapshot, preparedTuple.Project, call.Cancellation);
            }
            catch (WorkflowFieldException error) { throw new CallBadArguments(error.Message); }
            catch (ArgumentException error) { throw new CallBadArguments(error.Message); }
        }

        var nowProvider = time ?? TimeProvider.System;
        return scope =>
        {
            call.Cancellation.ThrowIfCancellationRequested();
            var ack = WorkflowStarts.Apply(
                scope,
                runtime.Commands,
                preparedTuple.Context with { NowMs = nowProvider.GetUtcNow().ToUnixTimeMilliseconds() },
                prepared);
            if (!ack.Result.Applied)
                throw new CallFailed(ack.Result.Error ?? "Could not start workflow run.", ack.Result.Error ?? "workflow_start_failed");
            return EngineWorkflowQueries.Run(scope, ack.RunId, null);
        };
    }

    private async Task<JsonElement> ForwardCreateRunAsync(string targetMachine, WorkflowCreateRunArgs args, CancellationToken ct)
    {
        var remote = ResolveRemoteMachine(targetMachine)
            ?? throw new MachineUnreachable(targetMachine, "Remote machine is disconnected.");
        var payload = JsonSerializer.SerializeToElement(
            args with { Machine = null },
            WorkflowReadCallsJson.Default.WorkflowCreateRunArgs);
        return await remote.CallAsync("workflow", "createRun", payload, false, ct).ConfigureAwait(false);
    }

    private RemoteMachine? ResolveRemoteMachine(string targetMachine)
    {
        if (connections is null) return null;
        if (connections.ByName(targetMachine) is { } byName) return byName;
        if (db is null) return null;
        try { return connections.ByEngineMachine(db, targetMachine); }
        catch (KeyNotFoundException) { return null; }
    }

    private static ProjectRecord ResolveLocalProject(IReadScope scope, string machine, string? projectId, string? repoRoot)
    {
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var found = scope.QueryFirst("""
                SELECT id,machine,root_path,title,repo_key,pinned_at,removed_at,created_at,last_used_at
                FROM projects WHERE id=$id AND machine IN ($machine,'local') AND removed_at IS NULL
                LIMIT 1
                """, ReadProject, new SqlArg("$id", projectId.Trim()), new("$machine", machine));
            if (found is not null) return found;
        }

        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            var cleanRoot = Path.TrimEndingDirectorySeparator(repoRoot.Trim());
            var all = scope.Query("""
                SELECT id,machine,root_path,title,repo_key,pinned_at,removed_at,created_at,last_used_at
                FROM projects WHERE machine IN ($machine,'local') AND removed_at IS NULL
                """, ReadProject, new SqlArg("$machine", machine));

            ProjectRecord? best = null;
            var bestLen = -1;
            foreach (var candidate in all)
            {
                var candidateRoot = Path.TrimEndingDirectorySeparator(candidate.RootPath);
                if (string.Equals(cleanRoot, candidateRoot, StringComparison.Ordinal) ||
                    cleanRoot.StartsWith(candidateRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    if (candidateRoot.Length > bestLen)
                    {
                        best = candidate;
                        bestLen = candidateRoot.Length;
                    }
                }
            }
            if (best is not null) return best;
        }

        throw new CallFailed("Select an added project before starting a workflow run.", "project_not_found");
    }

    private static (string SessionId, long Epoch) ResolveOwnerSession(
        IReadScope scope, string machine, string? requestedSessionId, string projectId)
    {
        if (!string.IsNullOrWhiteSpace(requestedSessionId))
        {
            var currentId = requestedSessionId.Trim();
            for (var depth = 0; depth < 8; depth++)
            {
                var row = scope.QueryFirst("""
                    SELECT id, parent_id, epoch, state, holder, reserved_epoch
                    FROM engine_session WHERE id=$id AND machine=$machine
                    LIMIT 1
                    """, r => (
                        Id: r.Text(0),
                        ParentId: r.IsNull(1) ? null : r.Text(1),
                        Epoch: r.Long(2),
                        State: r.Text(3),
                        Holder: r.Text(4),
                        Reserved: !r.IsNull(5)),
                    new SqlArg("$id", currentId), new("$machine", machine));
                if (row.Id is null) break;
                if (row.ParentId is not null)
                {
                    currentId = row.ParentId;
                    continue;
                }
                if (row.Holder == "local" && !row.Reserved && row.State is not ("foreign" or "ended" or "handing_off"))
                    return (row.Id, row.Epoch);
                break;
            }
        }

        var byProject = scope.QueryFirst("""
            SELECT id, epoch FROM engine_session
            WHERE machine=$machine AND holder='local' AND parent_id IS NULL
              AND reserved_epoch IS NULL AND state NOT IN ('foreign','ended','handing_off')
              AND project_id=$project
            ORDER BY updated_ms DESC, id DESC
            LIMIT 1
            """, r => (Id: r.Text(0), Epoch: r.Long(1)),
            new SqlArg("$machine", machine), new("$project", projectId));
        if (byProject.Id is not null) return (byProject.Id, byProject.Epoch);

        var anyLocal = scope.QueryFirst("""
            SELECT id, epoch FROM engine_session
            WHERE machine=$machine AND holder='local' AND parent_id IS NULL
              AND reserved_epoch IS NULL AND state NOT IN ('foreign','ended','handing_off')
            ORDER BY updated_ms DESC, id DESC
            LIMIT 1
            """, r => (Id: r.Text(0), Epoch: r.Long(1)),
            new SqlArg("$machine", machine));
        if (anyLocal.Id is not null) return (anyLocal.Id, anyLocal.Epoch);

        throw new CallFailed("Open or start a session before launching a workflow run.", "owner_session_required");
    }

    private static string ResolveRequestText(string? request, JsonElement? task, string workflowPath)
    {
        if (!string.IsNullOrWhiteSpace(request)) return request.Trim();
        if (task is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(body.GetString()))
                return body.GetString()!.Trim();
            if (obj.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(title.GetString()))
                return title.GetString()!.Trim();
        }
        return $"Run {Path.GetFileName(workflowPath)}";
    }

    private static ProjectRecord ReadProject(IRow r) =>
        new(r.Text(0), r.Text(1), r.Text(2), r.Text(3),
            r.IsNull(4) ? null : r.Text(4),
            r.IsNull(5) ? null : r.Long(5),
            r.IsNull(6) ? null : r.Long(6),
            r.Long(7),
            r.IsNull(8) ? null : r.Long(8));
}
