using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Application.Common.Acp.Quirks;

/// <summary>
/// Wire quirks observed on <c>@agentclientprotocol/codex-acp</c>:
/// <list type="bullet">
/// <item>Turn usage (<c>@agentclientprotocol/codex-acp</c> 2.5.0, <c>Fixtures/acp/codex-tools.jsonl</c>): idle
/// <c>state_update</c> carries turn token totals under <c>_meta.quota.token_count</c> (<c>inputTokens</c>,
/// <c>outputTokens</c>, <c>cachedInputTokens</c>, <c>cacheWriteInputTokens</c>/<c>cachedWriteTokens</c>,
/// <c>totalTokens</c>) rather than top-level <c>usage</c>. Lifted into canonical <c>state_update.usage</c>.</item>
/// </list>
/// </summary>
internal sealed class CodexQuirks : AcpQuirk
{
    public override SessionNotification? NormalizeUpdate(SessionNotification update)
    {
        if (update.Kind != "state_update" || update.Update.ValueKind != JsonValueKind.Object)
            return update;
        if (update.Update.TryGetProperty("usage", out var existing) && existing.ValueKind == JsonValueKind.Object)
            return update;
        if (!update.Update.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("quota", out var quota) || quota.ValueKind != JsonValueKind.Object
            || !quota.TryGetProperty("token_count", out var count) || count.ValueKind != JsonValueKind.Object)
            return update;

        var usage = new JsonObject();
        CopyNumber(count, "inputTokens", usage, "inputTokens");
        CopyNumber(count, "outputTokens", usage, "outputTokens");
        CopyNumber(count, "cachedInputTokens", usage, "cachedReadTokens");
        if (!CopyNumber(count, "cacheWriteInputTokens", usage, "cachedWriteTokens"))
            CopyNumber(count, "cachedWriteTokens", usage, "cachedWriteTokens");
        CopyNumber(count, "totalTokens", usage, "totalTokens");
        if (usage.Count == 0) return update;

        var obj = JsonNode.Parse(update.Update.GetRawText())!.AsObject();
        obj["usage"] = usage;
        return update with { Update = Element(obj) };
    }

    private static bool CopyNumber(JsonElement source, string sourceKey, JsonObject target, string targetKey)
    {
        if (!source.TryGetProperty(sourceKey, out var value) || !value.TryGetInt64(out var number))
            return false;
        target[targetKey] = number;
        return true;
    }
}
