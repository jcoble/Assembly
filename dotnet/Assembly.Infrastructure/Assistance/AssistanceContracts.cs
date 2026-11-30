using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.Assistance;

internal sealed record AssistanceTargetRefDto(
    string Surface,
    string Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedValueHash = null);

internal sealed record AssistanceFactRefDto(
    string Id,
    string Hash,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null);

internal sealed record AssistanceContextDto(
    string OwnedId,
    int Generation,
    string Surface,
    AssistanceTargetRefDto Target,
    IReadOnlyList<AssistanceFactRefDto> Facts,
    string FactsHash,
    IReadOnlyDictionary<string, string> BoundedFacts,
    long CapturedAt,
    long ExpiresAt);

internal sealed record AssistanceFieldPatchDto(
    string Id,
    string Surface,
    string Field,
    JsonElement Value,
    string ExpectedValueHash,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetId = null);

internal sealed record AssistanceStructuredOutputRequestArgs(
    string RequestId,
    string RecipeId,
    int RecipeVersion,
    AssistanceContextDto Context);

internal sealed record AssistanceStructuredOutputResponseDto(
    string Provenance,
    double Confidence,
    string OutputHash,
    IReadOnlyList<AssistanceFieldPatchDto> Patches);

internal sealed record AssistanceProposalDto(
    string RequestId,
    string RecipeId,
    int RecipeVersion,
    string OwnedId,
    int Generation,
    AssistanceContextDto Context,
    string OutputHash,
    string Provenance,
    double Confidence,
    IReadOnlyList<AssistanceFieldPatchDto> Patches,
    IReadOnlyList<string> SelectedPatchIds,
    long CreatedAt,
    long ExpiresAt,
    string Status);

internal sealed record ReadAssistanceFeedArgs(string? OwnedId = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AssistanceStructuredOutputRequestArgs))]
[JsonSerializable(typeof(AssistanceStructuredOutputResponseDto))]
[JsonSerializable(typeof(AssistanceProposalDto))]
[JsonSerializable(typeof(IReadOnlyList<AssistanceProposalDto>))]
[JsonSerializable(typeof(ReadAssistanceFeedArgs))]
[JsonSerializable(typeof(AssistanceContextDto))]
[JsonSerializable(typeof(IReadOnlyList<AssistanceFieldPatchDto>))]
internal sealed partial class AssistanceJson : JsonSerializerContext;
