using System.Text.Json;
using Assembly.Application.Common.Acp;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Infrastructure.Agents.OpenAi;

internal sealed partial class OpenAiAcpLink
{
    private static JsonElement BuildConfigOptions(IReadOnlyList<string> models, string currentModel)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("configId", "model");
            writer.WriteString("name", "Model");
            writer.WriteString("category", "model");
            writer.WriteString("type", "select");
            writer.WriteString("currentValue", currentModel);
            writer.WriteStartArray("options");
            foreach (var model in models)
            {
                writer.WriteStartObject();
                writer.WriteString("value", model);
                writer.WriteString("name", model);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
        }
        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    private Task NotifyChunkAsync(string sessionId, string kind, string messageId, string text, CancellationToken ct) =>
        NotifyUpdateAsync(sessionId, writer =>
        {
            writer.WriteString("sessionUpdate", kind);
            writer.WriteString("messageId", messageId);
            writer.WriteStartObject("content");
            writer.WriteString("type", "text");
            writer.WriteString("text", text);
            writer.WriteEndObject();
        }, ct);

    private Task NotifyUsageAsync(string sessionId, long used, CancellationToken ct) =>
        NotifyUpdateAsync(sessionId, writer =>
        {
            writer.WriteString("sessionUpdate", "usage_update");
            writer.WriteNumber("used", used);
        }, ct);

    private Task NotifyStateAsync(string sessionId, string state, string? stopReason, AcpError? error, UsageReport? usage, CancellationToken ct) =>
        NotifyUpdateAsync(sessionId, writer =>
        {
            writer.WriteString("sessionUpdate", "state_update");
            writer.WriteString("state", state);
            if (stopReason is not null) writer.WriteString("stopReason", stopReason);
            if (error is not null)
            {
                writer.WritePropertyName("error");
                JsonSerializer.Serialize(writer, error, OpenAiJson.Default.AcpError);
            }
            if (usage is not null)
            {
                writer.WritePropertyName("usage");
                JsonSerializer.Serialize(writer, usage, OpenAiJson.Default.UsageReport);
            }
        }, ct);

    private Task NotifyToolCallAsync(string sessionId, string toolCallId, string name, string status, JsonElement rawInput, string? output, CancellationToken ct) =>
        NotifyUpdateAsync(sessionId, writer =>
        {
            writer.WriteString("sessionUpdate", "tool_call_update");
            writer.WriteString("toolCallId", toolCallId);
            writer.WriteString("name", name);
            writer.WriteString("title", name);
            writer.WriteString("kind", "other");
            writer.WriteString("status", status);
            writer.WritePropertyName("rawInput");
            rawInput.WriteTo(writer);
            if (output is not null)
            {
                writer.WriteString("rawOutput", output);
                writer.WriteStartArray("content");
                writer.WriteStartObject();
                writer.WriteString("type", "content");
                writer.WriteStartObject("content");
                writer.WriteString("type", "text");
                writer.WriteString("text", output);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndArray();
            }
        }, ct);

    private static JsonElement BuildToolCallSnapshot(string toolCallId, string name, string status, JsonElement rawInput, string? output)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("toolCallId", toolCallId);
            writer.WriteString("name", name);
            writer.WriteString("title", name);
            writer.WriteString("kind", "other");
            writer.WriteString("status", status);
            writer.WritePropertyName("rawInput");
            rawInput.WriteTo(writer);
            if (output is not null) writer.WriteString("rawOutput", output);
            writer.WriteEndObject();
        }
        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    private async Task NotifyUpdateAsync(string sessionId, Action<Utf8JsonWriter> writeUpdate, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("sessionId", sessionId);
            writer.WriteStartObject("update");
            writeUpdate(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        using var doc = JsonDocument.Parse(buffer.ToArray());
        try
        {
            await _serverRpc.NotifyAsync(AcpMethods.SessionUpdate, doc.RootElement.Clone(), ct);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // Pipe closed concurrently during shutdown.
        }
    }

    private static JsonElement ParseJsonOrString(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(raw, OpenAiJson.Default.String);
        }
    }
}
