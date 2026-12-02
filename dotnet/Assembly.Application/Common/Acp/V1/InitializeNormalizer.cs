using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Application.Common.Acp.V1;

/// <summary>Internal V1 capability flags extracted at initialize without leaking V1 keys into V2 capabilities.</summary>
internal sealed record V1Capabilities(bool CanLoad, bool CanResume, bool CanClose, bool CanLogout)
{
    public static V1Capabilities Empty { get; } = new(false, false, false, false);
}

/// <summary>
/// A version 1 initialize reply in the version 2 shape, so callers read one shape: <c>agentInfo</c> becomes
/// <c>info</c>; <c>agentCapabilities</c> becomes <c>capabilities</c>, with <c>promptCapabilities</c> and
/// <c>mcpCapabilities</c> moved under <c>capabilities.session</c> as object markers; each auth method's <c>id</c>
/// becomes <c>methodId</c>, missing <c>type</c> defaults to <c>agent</c>, and V1 terminal <c>env</c> objects become
/// V2 <c>[{ name, value }]</c> arrays.
/// </summary>
internal static class InitializeNormalizer
{
    public static JsonElement Normalize(JsonElement reply) => NormalizeWithCapabilities(reply).Normalized;

    public static (JsonElement Normalized, V1Capabilities Capabilities) NormalizeWithCapabilities(JsonElement reply)
    {
        var shaped = JsonNode.Parse(reply.GetRawText())!.AsObject();
        if (shaped["protocolVersion"] is null || shaped["protocolVersion"]?.GetValueKind() == JsonValueKind.Number
            && shaped["protocolVersion"]!.GetValue<int>() == 0)
            shaped["protocolVersion"] = ProtocolShape.Version1;

        MoveAlias(shaped, "agent_info", "agentInfo");
        if (shaped["agentInfo"] is { } info)
        {
            shaped.Remove("agentInfo");
            shaped["info"] ??= info;
        }

        MoveAlias(shaped, "agent_capabilities", "agentCapabilities");
        var v1Caps = V1Capabilities.Empty;
        if (shaped["agentCapabilities"] is JsonObject capabilities)
        {
            shaped.Remove("agentCapabilities");
            var (normalizedCaps, extracted) = NormalizeCapabilities(capabilities);
            v1Caps = extracted;
            shaped["capabilities"] ??= normalizedCaps;
        }

        MoveAlias(shaped, "auth_methods", "authMethods");
        if (shaped["authMethods"] is JsonArray methods)
            NormalizeAuthMethods(methods);

        return (UpdateNormalizer.Element(shaped), v1Caps);
    }

    /// <summary>Canonical ACP v1 initialize params for opt-in V1 reconnect when V1 clientCapabilities are needed.</summary>
    public static JsonElement BuildV1InitializeRequest(Implementation clientInfo, bool terminalAuthentication)
    {
        var info = new JsonObject
        {
            ["name"] = clientInfo.Name,
            ["version"] = clientInfo.Version,
        };
        if (clientInfo.Title is { Length: > 0 } title) info["title"] = title;

        var capabilities = new JsonObject
        {
            ["elicitation"] = new JsonObject
            {
                ["form"] = new JsonObject(),
                ["url"] = new JsonObject(),
            },
            ["plan"] = new JsonObject(),
            ["subagents"] = new JsonObject(),
            ["session"] = new JsonObject
            {
                ["compaction"] = new JsonObject(),
                ["notices"] = new JsonObject(),
            },
        };
        if (terminalAuthentication)
            capabilities["auth"] = new JsonObject { ["terminal"] = true };

        var request = new JsonObject
        {
            ["protocolVersion"] = ProtocolShape.Version1,
            ["clientInfo"] = info,
            ["clientCapabilities"] = capabilities,
        };
        return UpdateNormalizer.Element(request);
    }

    private static (JsonObject Normalized, V1Capabilities Extracted) NormalizeCapabilities(JsonObject raw)
    {
        MoveAlias(raw, "load_session", "loadSession");
        MoveAlias(raw, "session_capabilities", "sessionCapabilities");
        MoveAlias(raw, "prompt_capabilities", "promptCapabilities");
        MoveAlias(raw, "mcp_capabilities", "mcpCapabilities");

        var canLoad = raw["loadSession"]?.GetValueKind() == JsonValueKind.True;
        var rawSession = raw["sessionCapabilities"] as JsonObject;
        if (rawSession is not null)
        {
            MoveAlias(rawSession, "additional_directories", "additionalDirectories");
            MoveAlias(rawSession, "system_prompt", "systemPrompt");
        }
        var canResume = rawSession?["resume"] is JsonObject;
        var canClose = rawSession?["close"] is JsonObject;
        var canLogout = (raw["auth"] as JsonObject)?["logout"] is JsonObject;

        var v2 = new JsonObject();
        foreach (var entry in raw.ToArray())
        {
            if (entry.Key is "loadSession" or "sessionCapabilities" or "promptCapabilities" or "mcpCapabilities")
                continue;
            v2[entry.Key] = entry.Value?.DeepClone();
        }

        var session = new JsonObject();
        if (rawSession is not null)
        {
            foreach (var entry in rawSession.ToArray())
            {
                if (entry.Key is "list" or "resume" or "close") continue;
                session[entry.Key] = entry.Value?.DeepClone();
            }
        }

        if (raw["promptCapabilities"] is JsonObject prompt)
        {
            MoveAlias(prompt, "embedded_context", "embeddedContext");
            var v2Prompt = new JsonObject();
            foreach (var key in new[] { "image", "audio", "embeddedContext" })
            {
                var value = prompt[key];
                if (value?.GetValueKind() == JsonValueKind.True) v2Prompt[key] = new JsonObject();
                else if (value is JsonObject obj) v2Prompt[key] = obj.DeepClone();
            }
            if (prompt["_meta"] is { } promptMeta) v2Prompt["_meta"] = promptMeta.DeepClone();
            if (v2Prompt.Count > 0) session["prompt"] = v2Prompt;
        }

        var v2Mcp = new JsonObject();
        var rawMcp = raw["mcpCapabilities"] as JsonObject;
        var stdioValue = rawMcp?["stdio"];
        if (stdioValue?.GetValueKind() != JsonValueKind.False)
            v2Mcp["stdio"] = stdioValue is JsonObject stdioObj ? stdioObj.DeepClone() : new JsonObject();
        if (rawMcp is not null)
        {
            foreach (var key in new[] { "http", "acp" })
            {
                var value = rawMcp[key];
                if (value?.GetValueKind() == JsonValueKind.True) v2Mcp[key] = new JsonObject();
                else if (value is JsonObject obj) v2Mcp[key] = obj.DeepClone();
            }
            if (rawMcp["_meta"] is { } mcpMeta) v2Mcp["_meta"] = mcpMeta.DeepClone();
        }
        session["mcp"] = v2Mcp;

        v2["session"] = session;
        return (v2, new V1Capabilities(canLoad, canResume, canClose, canLogout));
    }

    private static void NormalizeAuthMethods(JsonArray methods)
    {
        foreach (var method in methods.OfType<JsonObject>())
        {
            if (method["methodId"] is null && method["id"] is { } id)
            {
                method.Remove("id");
                method["methodId"] = id;
            }
            method["type"] ??= "agent";
            if (method["env"] is JsonObject envObject)
            {
                var entries = new JsonArray();
                foreach (var pair in envObject)
                    if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text))
                        entries.Add((JsonNode)new JsonObject { ["name"] = pair.Key, ["value"] = text });
                method["env"] = entries;
            }
        }
    }

    private static void MoveAlias(JsonObject node, string snakeCase, string camelCase)
    {
        if (node[camelCase] is null && node[snakeCase] is { } value)
        {
            node.Remove(snakeCase);
            node[camelCase] = value;
        }
        else
        {
            node.Remove(snakeCase);
        }
    }
}
