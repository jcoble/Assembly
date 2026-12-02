using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Application.Common.Acp.V1;

/// <summary>
/// Per-connection V1 ↔ V2 translation for session setup, config options, legacy modes, and slash commands.
/// Caches normalized <c>configOptions</c> per session so legacy <c>current_mode_update</c> notifications and
/// <c>session/set_mode</c> calls produce canonical V2 <c>config_option_update</c> and <see cref="SetConfigOptionResponse"/>.
/// </summary>
internal sealed class SessionNormalizer
{
    private sealed class SessionState
    {
        public JsonArray? ConfigOptions;
        public bool ModeFromLegacyModes;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);

    /// <summary>V2 <see cref="NewSessionRequest"/> shaped for V1: non-null <c>mcpServers</c>, V1 stdio server format.</summary>
    public static JsonElement NormalizeNewSessionRequest(NewSessionRequest request)
    {
        var obj = new JsonObject
        {
            ["cwd"] = request.Cwd,
            ["mcpServers"] = NormalizeMcpServersForV1(request.McpServers),
        };
        return UpdateNormalizer.Element(obj);
    }

    /// <summary>V2 <see cref="ResumeSessionRequest"/> shaped for V1: strips <c>replayFrom</c>, normalizes <c>mcpServers</c>.</summary>
    public static JsonElement NormalizeResumeSessionRequest(ResumeSessionRequest request)
    {
        var obj = new JsonObject
        {
            ["sessionId"] = request.SessionId,
            ["cwd"] = request.Cwd,
            ["mcpServers"] = NormalizeMcpServersForV1(request.McpServers),
        };
        return UpdateNormalizer.Element(obj);
    }

    /// <summary>
    /// Shapes a V2 config-option change for V1. Omits <c>"type":"id"</c> for V1 string selects, keeps
    /// <c>"type":"boolean"</c>, and routes synthetic legacy modes to <c>session/set_mode</c>.
    /// </summary>
    public (string Method, JsonElement Params, bool UsesLegacySetMode) NormalizeSetConfigOptionRequest(
        string sessionId, string configId, string value, string type = "id")
    {
        bool legacyMode;
        lock (_gate)
            legacyMode = configId == "mode" && _sessions.TryGetValue(sessionId, out var state) && state.ModeFromLegacyModes;
        if (legacyMode)
            return (AcpMethods.SessionSetMode, BuildSetModeRequest(sessionId, value), true);

        var obj = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["configId"] = configId,
        };
        if (type == "boolean")
        {
            obj["type"] = "boolean";
            obj["value"] = bool.TryParse(value, out var flag) ? JsonValue.Create(flag) : JsonValue.Create(value);
        }
        else
        {
            if (!string.IsNullOrEmpty(type) && type != "id") obj["type"] = type;
            obj["value"] = value;
        }
        return (AcpMethods.SessionSetConfigOption, UpdateNormalizer.Element(obj), false);
    }

    public static JsonElement BuildSetModeRequest(string sessionId, string modeId) =>
        UpdateNormalizer.Element(new JsonObject { ["sessionId"] = sessionId, ["modeId"] = modeId });

    public JsonElement NormalizeNewSessionResponse(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return raw;
        var obj = JsonNode.Parse(raw.GetRawText())!.AsObject();
        var sessionId = Text(obj, "sessionId");
        NormalizeSetupPayload(sessionId, obj);
        return UpdateNormalizer.Element(obj);
    }

    public JsonElement NormalizeResumeSessionResponse(string sessionId, JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return raw;
        var obj = JsonNode.Parse(raw.GetRawText())!.AsObject();
        NormalizeSetupPayload(sessionId, obj);
        return UpdateNormalizer.Element(obj);
    }

    public JsonElement NormalizeSetConfigOptionResponse(string sessionId, JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return raw;
        var obj = JsonNode.Parse(raw.GetRawText())!.AsObject();
        if (obj["configOptions"] is JsonArray options)
        {
            NormalizeConfigOptionsArray(options);
            lock (_gate)
            {
                var state = StateOf(sessionId);
                if (state.ModeFromLegacyModes && !HasModeOption(options) && FindModeOption(state.ConfigOptions) is { } legacyMode)
                    options.Add(legacyMode.DeepClone());
                state.ConfigOptions = options.DeepClone().AsArray();
            }
        }
        return UpdateNormalizer.Element(obj);
    }

    /// <summary>Updates cached mode option after <c>session/set_mode</c> and returns canonical <see cref="SetConfigOptionResponse"/>.</summary>
    public SetConfigOptionResponse ApplyLegacySetModeResult(string sessionId, string modeId)
    {
        JsonArray snapshot;
        lock (_gate)
        {
            var state = StateOf(sessionId);
            state.ModeFromLegacyModes = true;
            state.ConfigOptions ??= new JsonArray();
            UpdateOrInsertModeOption(state.ConfigOptions, modeId);
            snapshot = state.ConfigOptions.DeepClone().AsArray();
        }
        return new SetConfigOptionResponse(UpdateNormalizer.Element(snapshot));
    }

    public SessionNotification NormalizeConfigOptionUpdate(SessionNotification notification)
    {
        if (notification.Update.ValueKind != JsonValueKind.Object) return notification;
        var obj = JsonNode.Parse(notification.Update.GetRawText())!.AsObject();
        if (obj["configOptions"] is JsonArray options)
        {
            NormalizeConfigOptionsArray(options);
            lock (_gate)
            {
                var state = StateOf(notification.SessionId);
                if (state.ModeFromLegacyModes && !HasModeOption(options) && FindModeOption(state.ConfigOptions) is { } legacyMode)
                    options.Add(legacyMode.DeepClone());
                state.ConfigOptions = options.DeepClone().AsArray();
            }
        }
        return notification with { Update = UpdateNormalizer.Element(obj) };
    }

    public SessionNotification? NormalizeCurrentModeUpdate(SessionNotification notification)
    {
        if (notification.Update.ValueKind != JsonValueKind.Object) return null;
        var obj = JsonNode.Parse(notification.Update.GetRawText())!.AsObject();
        var modeId = Text(obj, "currentModeId") ?? Text(obj, "modeId");
        if (string.IsNullOrEmpty(modeId)) return null;

        JsonArray snapshot;
        lock (_gate)
        {
            var state = StateOf(notification.SessionId);
            state.ConfigOptions ??= new JsonArray();
            UpdateOrInsertModeOption(state.ConfigOptions, modeId);
            snapshot = state.ConfigOptions.DeepClone().AsArray();
        }

        var canonical = new JsonObject
        {
            ["sessionUpdate"] = "config_option_update",
            ["configOptions"] = snapshot,
        };
        if (obj["_meta"] is { } meta) canonical["_meta"] = meta.DeepClone();
        return notification with { Update = UpdateNormalizer.Element(canonical) };
    }

    public static SessionNotification NormalizeAvailableCommandsUpdate(SessionNotification notification)
    {
        if (notification.Update.ValueKind != JsonValueKind.Object) return notification;
        var obj = JsonNode.Parse(notification.Update.GetRawText())!.AsObject();
        if (obj["availableCommands"] is null && obj["available_commands"] is { } snake)
        {
            obj.Remove("available_commands");
            obj["availableCommands"] = snake;
        }
        if (obj["availableCommands"] is JsonArray commands)
            NormalizeCommandsArray(commands);
        return notification with { Update = UpdateNormalizer.Element(obj) };
    }

    public void Forget(string sessionId)
    {
        lock (_gate) _sessions.Remove(sessionId);
    }

    public void Clear()
    {
        lock (_gate) _sessions.Clear();
    }

    private void NormalizeSetupPayload(string? sessionId, JsonObject obj)
    {
        var options = obj["configOptions"] as JsonArray;
        if (options is not null) NormalizeConfigOptionsArray(options);
        else if (obj.ContainsKey("configOptions")) obj.Remove("configOptions"); // V2 forbids null configOptions

        var synthesizedMode = false;
        if (obj["modes"] is JsonObject modes)
        {
            obj.Remove("modes");
            if (!HasModeOption(options) && SynthesizeModeOption(modes) is { } modeOption)
            {
                options ??= new JsonArray();
                options.Add((JsonNode)modeOption);
                obj["configOptions"] = options;
                synthesizedMode = true;
            }
        }

        if (obj["availableCommands"] is null && obj["available_commands"] is { } snakeCommands)
        {
            obj.Remove("available_commands");
            obj["availableCommands"] = snakeCommands;
        }
        if (obj["availableCommands"] is JsonArray commands) NormalizeCommandsArray(commands);
        else if (obj.ContainsKey("availableCommands")) obj.Remove("availableCommands");

        if (!string.IsNullOrEmpty(sessionId))
        {
            lock (_gate)
            {
                var state = StateOf(sessionId);
                state.ConfigOptions = options?.DeepClone().AsArray();
                state.ModeFromLegacyModes = synthesizedMode;
            }
        }
    }

    private static void NormalizeConfigOptionsArray(JsonArray options)
    {
        foreach (var option in options.OfType<JsonObject>())
        {
            if (option["configId"] is null && option["id"] is { } id)
            {
                option.Remove("id");
                option["configId"] = id;
            }
            if (option["groupId"] is null && option["group"] is { } group)
            {
                option.Remove("group");
                option["groupId"] = group;
            }
            if (option["options"] is JsonArray values)
            {
                foreach (var entry in values.OfType<JsonObject>())
                {
                    if (entry["groupId"] is null && entry["group"] is { } nestedGroup)
                    {
                        entry.Remove("group");
                        entry["groupId"] = nestedGroup;
                    }
                }
            }
        }
    }

    private static void NormalizeCommandsArray(JsonArray commands)
    {
        foreach (var command in commands.OfType<JsonObject>())
        {
            command["type"] ??= "command";
            if (command["input"] is JsonObject input)
                input["type"] ??= "text";
        }
    }

    private static JsonObject? SynthesizeModeOption(JsonObject modes)
    {
        var current = Text(modes, "currentModeId");
        var available = modes["availableModes"] as JsonArray;
        var entries = new JsonArray();
        if (available is not null)
        {
            foreach (var item in available.OfType<JsonObject>())
            {
                var id = Text(item, "id");
                if (string.IsNullOrEmpty(id)) continue;
                var entry = new JsonObject
                {
                    ["value"] = id,
                    ["name"] = Text(item, "name") ?? id,
                };
                if (Text(item, "description") is { Length: > 0 } description)
                    entry["description"] = description;
                entries.Add((JsonNode)entry);
            }
        }
        if (entries.Count == 0 && !string.IsNullOrEmpty(current))
            entries.Add((JsonNode)new JsonObject { ["value"] = current, ["name"] = current });
        if (entries.Count == 0) return null;

        return new JsonObject
        {
            ["configId"] = "mode",
            ["name"] = "Session Mode",
            ["category"] = "mode",
            ["type"] = "select",
            ["currentValue"] = current ?? Text(entries[0]!.AsObject(), "value"),
            ["options"] = entries,
        };
    }

    private static bool HasModeOption(JsonArray? options) => FindModeOption(options) is not null;

    private static JsonObject? FindModeOption(JsonArray? options) =>
        options?.OfType<JsonObject>().FirstOrDefault(o => Text(o, "category") == "mode" || Text(o, "configId") == "mode");

    private static void UpdateOrInsertModeOption(JsonArray options, string modeId)
    {
        if (FindModeOption(options) is { } existing)
        {
            existing["currentValue"] = modeId;
            return;
        }
        options.Add((JsonNode)new JsonObject
        {
            ["configId"] = "mode",
            ["name"] = "Session Mode",
            ["category"] = "mode",
            ["type"] = "select",
            ["currentValue"] = modeId,
            ["options"] = new JsonArray(new JsonObject { ["value"] = modeId, ["name"] = modeId }),
        });
    }

    private static JsonArray NormalizeMcpServersForV1(IReadOnlyList<JsonElement>? servers)
    {
        var result = new JsonArray();
        if (servers is null) return result;
        foreach (var server in servers)
        {
            if (server.ValueKind != JsonValueKind.Object) continue;
            var copy = JsonNode.Parse(server.GetRawText())!.AsObject();
            var type = Text(copy, "type");
            if (type is null or "stdio")
            {
                copy.Remove("type");
                if (copy["args"] is not JsonArray) copy["args"] = new JsonArray();
                if (copy["env"] is not JsonArray) copy["env"] = new JsonArray();
            }
            else if (type == "http")
            {
                if (copy["headers"] is not JsonArray) copy["headers"] = new JsonArray();
            }
            result.Add((JsonNode)copy);
        }
        return result;
    }

    private SessionState StateOf(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var state))
            _sessions[sessionId] = state = new SessionState();
        return state;
    }

    private static string? Text(JsonObject obj, string key) =>
        obj[key]?.GetValueKind() == JsonValueKind.String ? obj[key]!.GetValue<string>() : null;
}
