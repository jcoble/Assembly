using System.Text.Json;
using System.Text.Json.Serialization;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Infrastructure.Agents.OpenAi;

internal sealed record OpenAiStoredFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] string Arguments);

internal sealed record OpenAiStoredToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] OpenAiStoredFunction Function);

internal sealed record OpenAiStoredMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] JsonElement? Content = null,
    [property: JsonPropertyName("tool_call_id")] string? ToolCallId = null,
    [property: JsonPropertyName("tool_calls")] IReadOnlyList<OpenAiStoredToolCall>? ToolCalls = null)
{
    internal static OpenAiStoredMessage FromText(
        string role,
        string? text,
        string? toolCallId = null,
        IReadOnlyList<OpenAiStoredToolCall>? toolCalls = null) =>
        new(role, text is null ? null : JsonSerializer.SerializeToElement(text, OpenAiJson.Default.String), toolCallId, toolCalls);
}

internal sealed record OpenAiSessionRecord(
    string SessionId,
    string ProviderId,
    string Model,
    List<OpenAiStoredMessage> Messages);

internal sealed record OpenAiStreamOptions(
    [property: JsonPropertyName("include_usage")] bool IncludeUsage);

internal sealed record OpenAiToolFunctionSpec(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("parameters")] JsonElement Parameters);

internal sealed record OpenAiToolSpec(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] OpenAiToolFunctionSpec Function);

internal sealed record OpenAiChatRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("messages")] IReadOnlyList<OpenAiStoredMessage> Messages,
    [property: JsonPropertyName("stream")] bool Stream,
    [property: JsonPropertyName("stream_options")] OpenAiStreamOptions? StreamOptions = null,
    [property: JsonPropertyName("tools")] IReadOnlyList<OpenAiToolSpec>? Tools = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OpenAiSessionRecord))]
[JsonSerializable(typeof(OpenAiChatRequest))]
[JsonSerializable(typeof(AcpError))]
[JsonSerializable(typeof(UsageReport))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
internal sealed partial class OpenAiJson : JsonSerializerContext;
