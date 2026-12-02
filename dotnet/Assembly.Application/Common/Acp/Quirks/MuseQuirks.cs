using System.Text.Json;
using Assembly.Application.Common.Acp.JsonRpc;

namespace Assembly.Application.Common.Acp.Quirks;

/// <summary>
/// Wire quirks observed on <c>muse</c> (ACP V1, <c>Fixtures/acp-v1/muse-main.jsonl</c>,
/// <c>muse-resume.jsonl</c>, <c>muse-retry.jsonl</c>):
/// <list type="bullet">
/// <item>Muse advertises <c>protocolVersion: 1</c> with <c>loadSession: true</c> and
/// <c>sessionCapabilities.resume: {}</c>, omits <c>session/close</c> (returns <c>-32601</c> handled by V1 close
/// tolerance), and emits <c>current_mode_update</c> alongside <c>session/set_config_option</c> (normalized by
/// generic V1 <c>SessionNormalizer</c>).</item>
/// <item>Structured JSON-RPC errors nest the detail under <c>data.error.message</c>
/// (<c>muse-main.jsonl</c> line 10, <c>muse-retry.jsonl</c> line 9); <see cref="FormatError"/> surfaces that
/// message when the top-level error message omits it.</item>
/// </list>
/// </summary>
internal sealed class MuseQuirks : AcpQuirk
{
    public override JsonRpcException? FormatError(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object) return null;
        var code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var n) ? n : JsonRpcException.InternalError;
        var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
        if (error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object
            && nested.TryGetProperty("message", out var detail) && detail.ValueKind == JsonValueKind.String
            && detail.GetString() is { Length: > 0 } nestedMessage
            && !message.Contains(nestedMessage, StringComparison.Ordinal))
        {
            var combined = string.IsNullOrWhiteSpace(message) ? nestedMessage : $"{message}: {nestedMessage}";
            return new JsonRpcException(code, combined, data.Clone());
        }
        return null;
    }
}
