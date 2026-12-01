using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Workflows;
using Assembly.Application.Features.Workflows.Contracts;
using Assembly.Engine;
using Assembly.Engine.Board;
using Assembly.Engine.Contracts;
using Assembly.Infrastructure.Engine;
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
    private readonly EngineCommands? _engineCommands;
    private readonly string? _engineMachine;
    private readonly TimeProvider _time;
    private readonly Func<IReadOnlyList<(string Name, RemoteMachine Machine)>>? _activeRemotes;

    public WorkflowCalls(
        WorkflowQueries queries,
        Func<BoardAnswerArgs, CancellationToken, Task<BoardAnswerResult>> answer,
        RemoteWorkflowMirror? mirror = null,
        BoardOwnerStore? ownerStore = null)
        : this(queries, answer, mirror, ownerStore, null, null, null, null, null, null)
    {
    }

    internal WorkflowCalls(
        WorkflowQueries queries,
        Func<BoardAnswerArgs, CancellationToken, Task<BoardAnswerResult>> answer,
        RemoteWorkflowMirror? mirror,
        BoardOwnerStore? ownerStore,
        RemoteConnections? connections,
        EngineRuntime? engine = null,
        TimeProvider? time = null,
        EngineCommands? engineCommands = null,
        string? engineMachine = null,
        Func<IReadOnlyList<(string Name, RemoteMachine Machine)>>? activeRemotes = null)
    {
        _queries = queries;
        _answer = answer;
        _mirror = mirror;
        _ownerStore = ownerStore;
        _connections = connections;
        _engineCommands = engineCommands ?? engine?.Commands;
        _engineMachine = engineMachine ?? engine?.Machine;
        _time = time ?? TimeProvider.System;
        _activeRemotes = activeRemotes;
    }

    private IReadOnlyList<(string Name, RemoteMachine Machine)> ActiveRemotes() =>
        _activeRemotes?.Invoke() ?? _connections?.ActiveMachines() ?? [];

    private RemoteMachine? FindRemote(string machine) =>
        _connections?.ByName(machine) ?? ActiveRemotes().FirstOrDefault(entry => entry.Name == machine).Machine;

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

    internal async Task<Func<IWriteScope, BoardChangeCardResult>> PrepareChangeCardAsync(
        BoardChangeCardArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        var machine = NormalizeMachine(args.MachineId);
        if (machine == "local")
        {
            if (_engineCommands is null || string.IsNullOrWhiteSpace(_engineMachine))
                throw new CallFailed("An owning Engine is required.", "configuration_unavailable");

            var action = (args.Action ?? "").Trim();
            var key = (args.Key ?? "").Trim();
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var at = args.At > 0 ? args.At : now;
            var entityId = action == "clear_done" ? "clear_done" : key;
            var command = new ChangeBoardCard(key, action, at, args.Title, args.Summary, args.State);

            return scope =>
            {
                var context = new CommandContext(
                    Guid.NewGuid(),
                    _engineMachine,
                    new EngineActor(ActorKind.Window, "owner"),
                    entityId,
                    0,
                    0,
                    now);
                var result = _engineCommands.ApplyBoardChangeCard(scope, context, command);
                ThrowIfRefused(result);
                return new BoardChangeCardResult(result.Seq > 0, "local", action == "clear_done" ? "" : key, action);
            };
        }

        if (_mirror is not null && machine == _mirror.Name)
        {
            var remoteResult = await _mirror.ChangeCardAsync(args, call.Cancellation).ConfigureAwait(false);
            return _ => remoteResult;
        }

        if (FindRemote(machine) is { } remote)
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

    internal async Task<Func<IWriteScope, BoardAddNoteResult>> PrepareAddNoteAsync(
        BoardAddNoteArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        var machine = NormalizeMachine(args.MachineId);
        if (machine == "local")
        {
            if (_engineCommands is null || string.IsNullOrWhiteSpace(_engineMachine))
                throw new CallFailed("An owning Engine is required.", "configuration_unavailable");

            var target = (args.Target ?? "").Trim();
            var body = (args.Body ?? "").Trim();
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var createdAt = args.NowMs > 0 ? args.NowMs : now;
            var noteId = Guid.NewGuid().ToString("D");
            var command = new AddBoardNote(noteId, target, body, createdAt);

            return scope =>
            {
                var context = new CommandContext(
                    Guid.NewGuid(),
                    _engineMachine,
                    new EngineActor(ActorKind.Window, "owner"),
                    target,
                    0,
                    0,
                    now);
                var result = _engineCommands.ApplyBoardAddNote(scope, context, command);
                ThrowIfRefused(result);
                return new BoardAddNoteResult(result.Seq > 0, new BoardOwnerNote(noteId, "local", target, body, createdAt));
            };
        }

        if (_mirror is not null && machine == _mirror.Name)
        {
            var remoteResult = await _mirror.AddNoteAsync(args, call.Cancellation).ConfigureAwait(false);
            return _ => remoteResult;
        }

        if (FindRemote(machine) is { } remote)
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

    internal async Task<BoardOwnerStateResult> ReadOwnerStateAsync(BoardOwnerStateArgs args, CallContext call)
    {
        if (call.Peer is not OwnerPeer)
            throw new CallFailed("Owner access is required.", "forbidden");

        call.Cancellation.ThrowIfCancellationRequested();
        var filterMachine = string.IsNullOrWhiteSpace(args.MachineId) ? null : args.MachineId.Trim();
        var local = _ownerStore!.ReadOwnerState(filterMachine, call.Cancellation);
        if (filterMachine == "local")
            return local;

        var overrides = new List<BoardCardOverride>(local.CardOverrides);
        var notes = new List<BoardOwnerNote>(local.Notes);
        var queried = new HashSet<string>(StringComparer.Ordinal);

        void ReplaceMachineState(string machineName, IReadOnlyList<BoardCardOverride> freshOverrides, IReadOnlyList<BoardOwnerNote> freshNotes)
        {
            overrides.RemoveAll(o => string.Equals(o.MachineId, machineName, StringComparison.Ordinal));
            notes.RemoveAll(n => string.Equals(n.MachineId, machineName, StringComparison.Ordinal));
            overrides.AddRange(freshOverrides);
            notes.AddRange(freshNotes);
        }

        if (_mirror is not null && (filterMachine is null || filterMachine == _mirror.Name))
        {
            queried.Add(_mirror.Name);
            try
            {
                var remoteState = await _mirror.OwnerStateAsync(call.Cancellation).ConfigureAwait(false);
                ReplaceMachineState(_mirror.Name, remoteState.CardOverrides, remoteState.Notes);
            }
            catch (Exception error) when (error is MachineUnreachable or CallFailed)
            {
                // Offline remote board stays degraded rather than blocking local owner state.
            }
        }

        IEnumerable<(string Name, RemoteMachine Machine)> targets;
        if (filterMachine is not null)
        {
            targets = !queried.Contains(filterMachine) && FindRemote(filterMachine) is { } single
                ? [(filterMachine, single)]
                : [];
        }
        else
        {
            targets = ActiveRemotes().Where(entry => !queried.Contains(entry.Name));
        }

        var remoteArgs = JsonSerializer.SerializeToElement(
            new BoardOwnerStateArgs("local"),
            WorkflowJson.Default.BoardOwnerStateArgs);
        foreach (var (name, remote) in targets)
        {
            call.Cancellation.ThrowIfCancellationRequested();
            try
            {
                var raw = await remote.CallAsync("board", "ownerState", remoteArgs, false, call.Cancellation).ConfigureAwait(false);
                var remoteState = raw.Deserialize(WorkflowJson.Default.BoardOwnerStateResult);
                if (remoteState is null) continue;
                ReplaceMachineState(
                    name,
                    remoteState.CardOverrides.Select(o => o with { MachineId = name }).ToArray(),
                    remoteState.Notes.Select(n => n with { MachineId = name }).ToArray());
            }
            catch (Exception error) when (error is MachineUnreachable or CallFailed)
            {
                // Offline or older remote stays degraded rather than blocking local owner state.
            }
        }

        return new BoardOwnerStateResult(overrides, notes);
    }

    private static string NormalizeMachine(string? machineId)
    {
        var trimmed = string.IsNullOrWhiteSpace(machineId) ? "local" : machineId.Trim();
        return trimmed.Length <= 120 ? trimmed : throw new CallBadArguments("Invalid machine identifier.");
    }

    private static void ThrowIfRefused(CommandResult result)
    {
        if (result.Applied) return;
        if (result.Error == "bad_args")
            throw new CallBadArguments("Invalid build board mutation arguments.");
        if (result.Error == "forbidden")
            throw new CallFailed("Owner access is required.", "forbidden");
        throw new CallFailed($"Build board mutation was refused: {result.Error ?? "unknown"}.", result.Error);
    }
}
