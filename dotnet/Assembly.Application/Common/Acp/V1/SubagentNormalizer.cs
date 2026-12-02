using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Application.Common.Acp.V1;

/// <summary>
/// Normalizes all generic V1 native sub-agent notifications (<c>subagent_update</c>, legacy <c>subagent_spawned</c>,
/// <c>subagent_state_update</c>, and <c>tool_call</c>/<c>tool_call_update</c> with <c>kind: "subagent"</c> and a
/// non-empty <c>childSessionId</c>) into canonical V2 <c>subagent_update</c> (+ optional <c>session_message</c>)
/// plus mirrored child <c>state_update</c> notifications on the child's <c>sessionId</c>.
/// Tracks active children per parent for V1 cancellation, permission routing, and non-replay resume filtering.
/// Generic tool calls without a <c>childSessionId</c> are left untouched as normal tools.
/// </summary>
internal sealed class SubagentNormalizer
{
    internal sealed record ChildState(string ChildId, string ParentId, bool Active, bool CanCancel);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ChildState> _children = new(StringComparer.Ordinal);

    public static string? AnnouncedChildId(SessionNotification notification)
    {
        if (notification.Update.ValueKind != JsonValueKind.Object) return null;
        var kind = notification.Kind;
        if (kind is not ("subagent_update" or "subagent_spawned" or "subagent_state_update")
            && !(kind is "tool_call" or "tool_call_update" && IsSubagentTool(notification.Update)))
            return null;
        foreach (var field in new[] { "sessionId", "subagentSessionId", "subagent_session_id", "childSessionId", "child_session_id" })
            if (notification.Update.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } id && id != notification.SessionId)
                return id;
        return null;
    }

    public IReadOnlyList<SessionNotification>? TryNormalize(SessionNotification notification)
    {
        if (notification.Update.ValueKind != JsonValueKind.Object) return null;
        return notification.Kind switch
        {
            "subagent_update" => NormalizeSubagentUpdate(notification),
            "subagent_spawned" => NormalizeSpawned(notification),
            "subagent_state_update" => NormalizeStateUpdate(notification),
            "tool_call" or "tool_call_update" when IsSubagentTool(notification.Update) => NormalizeSubagentTool(notification),
            _ => null,
        };
    }

    public string? ParentOf(string childSessionId)
    {
        lock (_gate) return _children.TryGetValue(childSessionId, out var child) ? child.ParentId : null;
    }

    public bool IsChild(string sessionId)
    {
        lock (_gate) return _children.ContainsKey(sessionId);
    }

    public IReadOnlyList<ChildState> ActiveChildrenOf(string parentSessionId)
    {
        lock (_gate)
            return _children.Values.Where(c => c.ParentId == parentSessionId && c.Active).ToArray();
    }

    public IReadOnlyList<string> ForgetChildrenOf(string parentSessionId)
    {
        lock (_gate)
        {
            var ids = _children.Values.Where(c => c.ParentId == parentSessionId).Select(c => c.ChildId).ToArray();
            foreach (var id in ids) _children.Remove(id);
            return ids;
        }
    }

    public void Clear()
    {
        lock (_gate) _children.Clear();
    }

    private static bool IsSubagentTool(JsonElement update) =>
        update.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String
        && kind.GetString() == "subagent"
        && (HasNonEmptyString(update, "childSessionId") || HasNonEmptyString(update, "child_session_id"));

    private IReadOnlyList<SessionNotification>? NormalizeSubagentUpdate(SessionNotification notification)
    {
        var raw = JsonNode.Parse(notification.Update.GetRawText())!.AsObject();
        var childId = ChildIdOf(raw);
        if (childId is null) return null;

        var canonical = new JsonObject
        {
            ["sessionUpdate"] = "subagent_update",
            ["sessionId"] = childId,
        };
        CopyIfPresent(raw, canonical, "title", "name");
        CopyIfPresent(raw, canonical, "description", "role");
        var canCancel = CopyCapabilities(raw, canonical);
        var stateObj = NormalizeStateField(raw, defaultState: null);
        if (stateObj is not null) canonical["state"] = stateObj;
        else if (raw.ContainsKey("state") && raw["state"] is null) canonical["state"] = null;
        if (raw["_meta"] is { } meta) canonical["_meta"] = meta.DeepClone();

        return Emit(notification.SessionId, childId, canonical, stateObj, canCancel, promptMessage: null);
    }

    private IReadOnlyList<SessionNotification>? NormalizeSpawned(SessionNotification notification)
    {
        var raw = JsonNode.Parse(notification.Update.GetRawText())!.AsObject();
        var childId = ChildIdOf(raw);
        if (childId is null) return null;

        var stateObj = NormalizeStateField(raw, defaultState: "running")!;
        var canonical = new JsonObject
        {
            ["sessionUpdate"] = "subagent_update",
            ["sessionId"] = childId,
            ["state"] = stateObj,
        };
        CopyIfPresent(raw, canonical, "title", "name");
        CopyIfPresent(raw, canonical, "description", "role");
        var canCancel = CopyCapabilities(raw, canonical);
        if (raw["_meta"] is { } meta) canonical["_meta"] = meta.DeepClone();

        SessionNotification? promptMessage = BuildPromptMessage(notification.SessionId, childId, raw);
        return Emit(notification.SessionId, childId, canonical, stateObj, canCancel, promptMessage);
    }

    private IReadOnlyList<SessionNotification>? NormalizeStateUpdate(SessionNotification notification)
    {
        var raw = JsonNode.Parse(notification.Update.GetRawText())!.AsObject();
        var childId = ChildIdOf(raw);
        if (childId is null) return null;

        var stateObj = NormalizeStateField(raw, defaultState: "running")!;
        var canonical = new JsonObject
        {
            ["sessionUpdate"] = "subagent_update",
            ["sessionId"] = childId,
            ["state"] = stateObj,
        };
        CopyIfPresent(raw, canonical, "title", "name");
        CopyIfPresent(raw, canonical, "description", "role");
        var canCancel = CopyCapabilities(raw, canonical);
        if (raw["_meta"] is { } meta) canonical["_meta"] = meta.DeepClone();

        return Emit(notification.SessionId, childId, canonical, stateObj, canCancel, promptMessage: null);
    }

    private IReadOnlyList<SessionNotification>? NormalizeSubagentTool(SessionNotification notification)
    {
        var raw = JsonNode.Parse(notification.Update.GetRawText())!.AsObject();
        var childId = ChildIdOf(raw);
        if (childId is null) return null;

        var status = Text(raw, "status") ?? (notification.Kind == "tool_call" ? "in_progress" : null);
        var errorText = status == "failed" ? RawErrorText(raw) : null;
        var stateObj = status is null ? null : MapStateString(status, Text(raw, "stopReason"), raw["error"], errorText);

        var canonical = new JsonObject
        {
            ["sessionUpdate"] = "subagent_update",
            ["sessionId"] = childId,
        };
        var title = Text(raw, "label") ?? Text(raw, "title");
        if (title is not null) canonical["title"] = title;
        if (Text(raw, "description") is { } description) canonical["description"] = description;
        var canCancel = CopyCapabilities(raw, canonical);
        if (stateObj is not null) canonical["state"] = stateObj;
        if (raw["_meta"] is { } meta) canonical["_meta"] = meta.DeepClone();

        return Emit(notification.SessionId, childId, canonical, stateObj, canCancel, promptMessage: null);
    }

    private List<SessionNotification> Emit(string parentSessionId, string childId, JsonObject subagentUpdate,
        JsonObject? stateObj, bool? canCancel, SessionNotification? promptMessage)
    {
        var stateName = stateObj is not null ? Text(stateObj, "state") : null;
        RecordChild(parentSessionId, childId, stateName, canCancel);

        var result = new List<SessionNotification>(3)
        {
            new(parentSessionId, UpdateNormalizer.Element(subagentUpdate)),
        };
        if (promptMessage is not null) result.Add(promptMessage);
        if (stateObj is not null)
        {
            var mirrored = stateObj.DeepClone().AsObject();
            mirrored["sessionUpdate"] = "state_update";
            result.Add(new(childId, UpdateNormalizer.Element(mirrored)));
        }
        return result;
    }

    private void RecordChild(string parentSessionId, string childId, string? stateName, bool? canCancel)
    {
        if (childId == parentSessionId) return;
        lock (_gate)
        {
            _children.TryGetValue(childId, out var existing);
            var active = stateName is not null
                ? stateName is "running" or "requires_action"
                : existing?.Active ?? false;
            var cancel = canCancel ?? existing?.CanCancel ?? false;
            _children[childId] = new ChildState(childId, parentSessionId, active, cancel);
        }
    }

    private static SessionNotification? BuildPromptMessage(string parentSessionId, string childId, JsonObject raw)
    {
        if (raw["prompt"] is not { } promptNode) return null;
        JsonArray? blocks = null;
        if (promptNode.GetValueKind() == JsonValueKind.String && promptNode.GetValue<string>() is { Length: > 0 } text)
            blocks = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        else if (promptNode is JsonArray array && array.Count > 0)
            blocks = array.DeepClone().AsArray();
        if (blocks is null) return null;

        var message = new JsonObject
        {
            ["sessionUpdate"] = "session_message",
            ["messageId"] = $"{AcpClient.Version1MessageIdPrefix}subagent:{childId}:prompt",
            ["senderSessionId"] = parentSessionId,
            ["recipientSessionId"] = childId,
            ["content"] = blocks,
        };
        return new SessionNotification(parentSessionId, UpdateNormalizer.Element(message));
    }

    private static bool? CopyCapabilities(JsonObject raw, JsonObject canonical)
    {
        if (raw.TryGetPropertyValue("capabilities", out var capsNode))
        {
            canonical["capabilities"] = capsNode?.DeepClone();
            return capsNode is JsonObject capsObj && capsObj["cancel"] is JsonObject;
        }
        if (raw["canCancel"] is JsonValue flag && flag.TryGetValue<bool>(out var canCancel))
        {
            canonical["capabilities"] = canCancel ? new JsonObject { ["cancel"] = new JsonObject() } : new JsonObject();
            return canCancel;
        }
        return null;
    }

    private static JsonObject? NormalizeStateField(JsonObject raw, string? defaultState)
    {
        if (raw["state"] is JsonObject obj)
        {
            var copy = obj.DeepClone().AsObject();
            if (Text(copy, "state") is { } inner && inner is not ("running" or "idle" or "requires_action" or "unknown"))
                return MapStateString(inner, Text(copy, "stopReason") ?? Text(raw, "stopReason"), copy["error"] ?? raw["error"], null);
            return copy;
        }
        var rawState = Text(raw, "state") ?? defaultState;
        return rawState is null ? null : MapStateString(rawState, Text(raw, "stopReason"), raw["error"], null);
    }

    private static JsonObject MapStateString(string rawState, string? stopReason, JsonNode? errorNode, string? fallbackErrorMessage)
    {
        var state = new JsonObject();
        switch (rawState)
        {
            case "running" or "started" or "in_progress" or "pending":
                state["state"] = "running";
                break;
            case "requires_action" or "waiting":
                state["state"] = "requires_action";
                break;
            case "completed" or "finished" or "done":
                state["state"] = "idle";
                state["stopReason"] = stopReason ?? "end_turn";
                break;
            case "idle":
                state["state"] = "idle";
                if (stopReason is not null) state["stopReason"] = stopReason;
                break;
            case "cancelled" or "canceled" or "stopped":
                state["state"] = "idle";
                state["stopReason"] = "cancelled";
                break;
            case "failed" or "error":
                state["state"] = "idle";
                state["stopReason"] = "error";
                if (errorNode is JsonObject errObj)
                    state["error"] = errObj.DeepClone();
                else if (errorNode is JsonValue errVal && errVal.TryGetValue<string>(out var errStr))
                    state["error"] = new JsonObject { ["code"] = -32603, ["message"] = errStr };
                else if (fallbackErrorMessage is { Length: > 0 })
                    state["error"] = new JsonObject { ["code"] = -32603, ["message"] = fallbackErrorMessage };
                break;
            case "unknown" or "disconnected":
                state["state"] = "unknown";
                break;
            default:
                state["state"] = rawState;
                if (stopReason is not null) state["stopReason"] = stopReason;
                break;
        }
        return state;
    }

    private static string? RawErrorText(JsonObject raw) =>
        Text(raw, "rawOutput") ?? Text(raw, "error");

    private static string? ChildIdOf(JsonObject raw) =>
        Text(raw, "sessionId")
        ?? Text(raw, "subagentSessionId")
        ?? Text(raw, "subagent_session_id")
        ?? Text(raw, "childSessionId")
        ?? Text(raw, "child_session_id");

    private static void CopyIfPresent(JsonObject raw, JsonObject target, string preferred, string alias)
    {
        if (raw.ContainsKey(preferred))
        {
            target[preferred] = raw[preferred]?.DeepClone();
            return;
        }
        if (raw.ContainsKey(alias))
            target[preferred] = raw[alias]?.DeepClone();
    }

    private static bool HasNonEmptyString(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrEmpty(value.GetString());

    private static string? Text(JsonObject obj, string key) =>
        obj[key]?.GetValueKind() == JsonValueKind.String && obj[key]!.GetValue<string>() is { Length: > 0 } text
            ? text : null;
}
