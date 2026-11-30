using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Workflows;
using Assembly.Application.Features.Workflows.Contracts;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Workflows;

/// <summary>Owner calls select exactly one source; page reads always use the desktop's SQL.</summary>
public sealed class WorkflowCalls : IFeature
{
    private readonly WorkflowQueries _queries;
    private readonly Func<BoardAnswerArgs, CancellationToken, Task<BoardAnswerResult>> _answer;
    private readonly RemoteWorkflowMirror? _mirror;
    private readonly BoardOwnerStore? _ownerStore;
    private readonly RemoteConnections? _connections;

    public WorkflowCalls(
        WorkflowQueries queries,
        Func<BoardAnswerArgs, CancellationToken, Task<BoardAnswerResult>> answer,
        RemoteWorkflowMirror? mirror = null,
        BoardOwnerStore? ownerStore = null)
        : this(queries, answer, mirror, ownerStore, null)
    {
    }

    internal WorkflowCalls(
        WorkflowQueries queries,
        Func<BoardAnswerArgs, CancellationToken, Task<BoardAnswerResult>> answer,
        RemoteWorkflowMirror? mirror,
        BoardOwnerStore? ownerStore,
        RemoteConnections? connections)
    {
        _queries = queries;
        _answer = answer;
        _mirror = mirror;
        _ownerStore = ownerStore;
        _connections = connections;
    }

    public void Register(ICallRegistry calls)
    {
        calls.Topic("board", WorkflowJson.Default.BoardChange,
            x => JsonSerializer.Serialize(new[] { x.MachineId, x.TaskKey }, WorkflowJson.Default.StringArray),
            (key, _) => key is null ? [] : throw new CallFailed("invalid_argument"));
        calls.Read("board", "page", WorkflowJson.Default.BoardPageArgs, WorkflowJson.Default.BoardPageResult,
            (args, context) => Task.FromResult(_queries.Page(args, context.Cancellation)));
        calls.Read("board", "changes", WorkflowJson.Default.BoardChangesArgs, WorkflowJson.Default.BoardChangesResult,
            (args, context) => Task.FromResult(_queries.Changes(args, context.Cancellation)));
        calls.Read("board", "task", WorkflowJson.Default.BoardTaskArgs, WorkflowJson.Default.BoardTaskResult,
            (args, context) => args.MachineId == "local"
                ? Task.FromResult(_queries.Task(args, context.Cancellation))
                : _mirror is not null && args.MachineId == _mirror.Name ? _mirror.TaskAsync(args, context.Cancellation)
                : throw new MachineUnreachable(args.MachineId, "Unknown Board source"));
        calls.Write("board", "answer", WorkflowJson.Default.BoardAnswerArgs, WorkflowJson.Default.BoardAnswerResult,
            async (args, context) =>
            {
                var result = args.MachineId == "local" ? await _answer(args, context.Cancellation) :
                    _mirror is not null && args.MachineId == _mirror.Name ? await _mirror.AnswerAsync(args, context.Cancellation) :
                    throw new MachineUnreachable(args.MachineId, "Unknown Board source");
                return _ => result;
            }, args => JsonSerializer.Serialize(new[] { args.MachineId, args.TaskKey, args.QuestionKey }, WorkflowJson.Default.StringArray));

        if (_ownerStore is not null)
        {
            calls.Write("board", "changeCard", WorkflowJson.Default.BoardChangeCardArgs, WorkflowJson.Default.BoardChangeCardResult,
                PrepareChangeCardAsync,
                args => JsonSerializer.Serialize(new[] { args.MachineId, args.Key }, WorkflowJson.Default.StringArray));
            calls.Write("board", "addNote", WorkflowJson.Default.BoardAddNoteArgs, WorkflowJson.Default.BoardAddNoteResult,
                PrepareAddNoteAsync,
                args => JsonSerializer.Serialize(new[] { args.MachineId, args.Target }, WorkflowJson.Default.StringArray));
            calls.Read("board", "ownerState", WorkflowJson.Default.BoardOwnerStateArgs, WorkflowJson.Default.BoardOwnerStateResult,
                ReadOwnerStateAsync);
        }
    }

    private async Task<Func<IWriteScope, BoardChangeCardResult>> PrepareChangeCardAsync(
        BoardChangeCardArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        var machine = string.IsNullOrWhiteSpace(args.MachineId) ? "local" : args.MachineId.Trim();
        if (machine == "local")
            return scope => _ownerStore!.ChangeCard(scope, args with { MachineId = "local" });

        if (_mirror is not null && machine == _mirror.Name)
        {
            var remoteResult = await _mirror.ChangeCardAsync(args, call.Cancellation).ConfigureAwait(false);
            return _ => remoteResult;
        }

        if (_connections?.ByName(machine) is { } remote)
        {
            var payload = JsonSerializer.SerializeToElement(
                args with { MachineId = "local" },
                WorkflowJson.Default.BoardChangeCardArgs);
            var raw = await remote.CallAsync("board", "changeCard", payload, false, call.Cancellation).ConfigureAwait(false);
            var remoteResult = raw.Deserialize(WorkflowJson.Default.BoardChangeCardResult)
                ?? throw new CallFailed("Remote board returned an invalid card update result.");
            return _ => remoteResult with { MachineId = machine };
        }

        throw new MachineUnreachable(machine, "Unknown Board source");
    }

    private async Task<Func<IWriteScope, BoardAddNoteResult>> PrepareAddNoteAsync(
        BoardAddNoteArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        var machine = string.IsNullOrWhiteSpace(args.MachineId) ? "local" : args.MachineId.Trim();
        if (machine == "local")
            return scope => _ownerStore!.AddNote(scope, args with { MachineId = "local" });

        if (_mirror is not null && machine == _mirror.Name)
        {
            var remoteResult = await _mirror.AddNoteAsync(args, call.Cancellation).ConfigureAwait(false);
            return _ => remoteResult;
        }

        if (_connections?.ByName(machine) is { } remote)
        {
            var payload = JsonSerializer.SerializeToElement(
                args with { MachineId = "local" },
                WorkflowJson.Default.BoardAddNoteArgs);
            var raw = await remote.CallAsync("board", "addNote", payload, false, call.Cancellation).ConfigureAwait(false);
            var remoteResult = raw.Deserialize(WorkflowJson.Default.BoardAddNoteResult)
                ?? throw new CallFailed("Remote board returned an invalid note result.");
            return _ => remoteResult with { Note = remoteResult.Note with { MachineId = machine } };
        }

        throw new MachineUnreachable(machine, "Unknown Board source");
    }

    private async Task<BoardOwnerStateResult> ReadOwnerStateAsync(BoardOwnerStateArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        var local = _ownerStore!.ReadOwnerState(args.MachineId, call.Cancellation);
        if (!string.IsNullOrWhiteSpace(args.MachineId) && args.MachineId == "local")
            return local;

        var overrides = new List<BoardCardOverride>(local.CardOverrides);
        var notes = new List<BoardOwnerNote>(local.Notes);

        if (_mirror is not null && (string.IsNullOrWhiteSpace(args.MachineId) || args.MachineId == _mirror.Name))
        {
            try
            {
                var remoteState = await _mirror.OwnerStateAsync(call.Cancellation).ConfigureAwait(false);
                overrides.AddRange(remoteState.CardOverrides);
                notes.AddRange(remoteState.Notes);
            }
            catch (Exception error) when (error is MachineUnreachable or CallFailed)
            {
                // Offline remote board stays degraded rather than blocking local owner state.
            }
        }

        return new BoardOwnerStateResult(overrides, notes);
    }
}
