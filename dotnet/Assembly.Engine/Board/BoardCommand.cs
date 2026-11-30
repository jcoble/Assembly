using System.Text.Json.Serialization;
using Assembly.Engine.Contracts;

namespace Assembly.Engine.Board;

public abstract record BoardCommand : EngineCommand;

public sealed record ChangeBoardCard(
    string Key,
    string Action,
    long At,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Summary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? State = null) : BoardCommand;

public sealed record AddBoardNote(
    string NoteId,
    string Target,
    string Body,
    long CreatedAtMs) : BoardCommand;
