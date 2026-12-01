using System.Text.Json.Serialization;

namespace Assembly.Application.Features.Workflows.Contracts;

public sealed record BoardChangeCardArgs(
    [property: JsonRequired] string MachineId,
    [property: JsonRequired] string Key,
    [property: JsonRequired] string Action,
    long At,
    string? Title = null,
    string? Summary = null,
    string? State = null);

public sealed record BoardChangeCardResult(bool Changed, string MachineId, string Key, string Action);

public sealed record BoardAddNoteArgs(
    [property: JsonRequired] string MachineId,
    [property: JsonRequired] string Target,
    [property: JsonRequired] string Body,
    long NowMs);

public sealed record BoardOwnerNote(string Id, string MachineId, string Target, string Body, long CreatedAtMs);

public sealed record BoardAddNoteResult(bool Added, BoardOwnerNote Note);

public sealed record BoardCardOverride(string MachineId, string TaskKey, long? SnoozedUntilMs, long? DroppedAtMs);

public sealed record BoardOwnerStateArgs(string? MachineId = null);

public sealed record BoardOwnerStateResult(
    IReadOnlyList<BoardCardOverride> CardOverrides,
    IReadOnlyList<BoardOwnerNote> Notes);
