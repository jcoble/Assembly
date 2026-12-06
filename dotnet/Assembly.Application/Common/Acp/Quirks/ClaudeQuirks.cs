using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Application.Common.Acp.Quirks;

/// <summary>
/// Wire quirks observed on <c>@agentclientprotocol/claude-agent-acp</c>:
/// <list type="bullet">
/// <item>Steering advertisement (<c>@agentclientprotocol/claude-agent-acp</c> 0.110+): earlier builds advertised
/// <c>capabilities._meta.claudeCode.promptQueueing: true</c> and 0.110+ at protocol 2 omits the legacy flag while
/// supporting mid-turn <c>session/prompt</c> queueing. Rewritten to canonical
/// <c>_meta.steering: { supported: true, route: "promptQueue" }</c> unless canonical <c>_meta.steering.supported</c>
/// is already set or <c>promptQueueing</c> is explicitly <c>false</c>.</item>
/// <item>Tool name (<c>Fixtures/acp/tools.jsonl</c>): legacy updates carry the tool name under
/// <c>_meta.claudeCode.toolName</c> when top-level <c>name</c> is absent. Lifted to canonical <c>name</c>.</item>
/// <item>Usage model (<c>Fixtures/acp/tools.jsonl</c> line 86): <c>usage_update</c> carries the model under
/// <c>_meta._claude/model</c>. Lifted to canonical <c>usage_update.model</c>.</item>
/// </list>
/// </summary>
internal sealed class ClaudeQuirks : AcpQuirk
{
    public override JsonElement NormalizeInitialize(JsonElement normalizedInit, int protocolVersion)
    {
        if (normalizedInit.ValueKind != JsonValueKind.Object) return normalizedInit;
        if (HasExplicitCanonicalSteering(normalizedInit)) return normalizedInit;

        var promptQueueing = ReadPromptQueueing(normalizedInit);
        var supportsPromptQueue = promptQueueing switch
        {
            true => true,
            false => false,
            null => protocolVersion >= AcpProtocol.Version,
        };
        if (!supportsPromptQueue) return normalizedInit;

        var obj = JsonNode.Parse(normalizedInit.GetRawText())!.AsObject();
        var meta = obj["_meta"] as JsonObject ?? new JsonObject();
        meta["steering"] = new JsonObject
        {
            ["supported"] = true,
            ["route"] = "promptQueue",
        };
        obj["_meta"] = meta;
        return Element(obj);
    }

    public override SessionNotification? NormalizeUpdate(SessionNotification update)
    {
        if (update.Update.ValueKind != JsonValueKind.Object) return update;
        return update.Kind switch
        {
            "tool_call_update" or "tool_call" => LiftToolName(update),
            "usage_update" => LiftUsageModel(update),
            _ => update,
        };
    }

    private static SessionNotification LiftToolName(SessionNotification update)
    {
        if (NonEmptyText(update.Update, "name") is not null) return update;
        if (!update.Update.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("claudeCode", out var claude) || claude.ValueKind != JsonValueKind.Object
            || NonEmptyText(claude, "toolName") is not { } toolName)
            return update;

        var obj = JsonNode.Parse(update.Update.GetRawText())!.AsObject();
        obj["name"] = toolName;
        return update with { Update = Element(obj) };
    }

    private static SessionNotification LiftUsageModel(SessionNotification update)
    {
        if (NonEmptyText(update.Update, "model") is not null) return update;
        if (!update.Update.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || NonEmptyText(meta, "_claude/model") is not { } model)
            return update;

        var obj = JsonNode.Parse(update.Update.GetRawText())!.AsObject();
        obj["model"] = model;
        return update with { Update = Element(obj) };
    }

    private static bool HasExplicitCanonicalSteering(JsonElement init) =>
        init.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
        && meta.TryGetProperty("steering", out var steering) && steering.ValueKind == JsonValueKind.Object
        && steering.TryGetProperty("supported", out var supported)
        && supported.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static bool? ReadPromptQueueing(JsonElement init)
    {
        if (!init.TryGetProperty("capabilities", out var caps) || caps.ValueKind != JsonValueKind.Object
            || !caps.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("claudeCode", out var claude) || claude.ValueKind != JsonValueKind.Object
            || !claude.TryGetProperty("promptQueueing", out var flag))
            return null;
        return flag.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }
}
