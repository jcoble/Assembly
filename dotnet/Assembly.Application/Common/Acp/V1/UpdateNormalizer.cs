using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Application.Common.Acp.V1;

/// <summary>
/// Pure generic ACP V1 → V2 <c>session/update</c> translation. Converts V1 tool calls, diffs, message/thought
/// chunks without <c>messageId</c>, legacy <c>plan</c>, <c>current_mode_update</c>, <c>available_commands_update</c>,
/// <c>config_option_update</c>, <c>token_count</c>, <c>context_compaction</c>, terminal metadata, and sub-agent
/// notifications into canonical V2 notifications with zero provider-specific knowledge.
/// </summary>
internal sealed class UpdateNormalizer(SessionNormalizer sessions, SubagentNormalizer subagents, TerminalNormalizer terminals)
{
    private static readonly string[] V1PatchableToolFields =
        ["title", "kind", "status", "name", "locations", "rawInput", "rawOutput", "content", "_meta"];

    private static readonly string[] V1RestartResetFields =
        ["title", "kind", "status", "locations", "rawInput", "rawOutput", "content"];

    private sealed class SessionState
    {
        public readonly HashSet<string> SeenTools = new(StringComparer.Ordinal);
        public int MessageSeq;
        public int ThoughtSeq;
        public int UserSeq;
        public string? CurrentMessageId;
        public string? CurrentThoughtId;
        public string? CurrentPromptMessageId;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);

    /// <summary>Starts a new V1 prompt turn, resetting streaming segment IDs and recording the prompt's V1 messageId.</summary>
    public void BeginTurn(string sessionId, string promptMessageId)
    {
        lock (_gate)
        {
            var state = StateOf(sessionId);
            state.CurrentPromptMessageId = promptMessageId;
            state.CurrentMessageId = null;
            state.CurrentThoughtId = null;
        }
    }

    /// <summary>Ends a V1 prompt turn, closing active streaming segments so the next turn mints fresh IDs.</summary>
    public void EndTurn(string sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var state)) return;
            state.CurrentPromptMessageId = null;
            state.CurrentMessageId = null;
            state.CurrentThoughtId = null;
        }
    }

    public void Forget(string sessionId)
    {
        lock (_gate) _sessions.Remove(sessionId);
        sessions.Forget(sessionId);
        terminals.Forget(sessionId);
    }

    public void Clear()
    {
        lock (_gate) _sessions.Clear();
        sessions.Clear();
        subagents.Clear();
        terminals.Clear();
    }

    public IReadOnlyList<SessionNotification> Normalize(SessionNotification update)
    {
        if (update.Update.ValueKind != JsonValueKind.Object)
            return [update];

        if (subagents.TryNormalize(update) is { } subagentNotifications)
        {
            BreakMessageSegments(update.SessionId);
            return subagentNotifications;
        }

        return update.Kind switch
        {
            "tool_call" or "tool_call_update" => NormalizeToolUpdate(update),
            "agent_message_chunk" or "agent_message" => [EnsureMessageId(update, isThought: false, isUser: false)],
            "agent_thought_chunk" or "agent_thought" => [EnsureMessageId(update, isThought: true, isUser: false)],
            "user_message_chunk" or "user_message" => [EnsureMessageId(update, isThought: false, isUser: true)],
            "plan" => [NormalizeLegacyPlan(update)],
            "plan_update" or "plan_removed" => [update],
            "available_commands_update" => [SessionNormalizer.NormalizeAvailableCommandsUpdate(update)],
            "config_option_update" => [sessions.NormalizeConfigOptionUpdate(update)],
            "current_mode_update" => sessions.NormalizeCurrentModeUpdate(update) is { } modeUpdate ? [modeUpdate] : [],
            "token_count" or "token-count" => [NormalizeTokenCount(update)],
            "context_compaction" or "context-compaction" => [NormalizeCompaction(update)],
            _ => [update],
        };
    }

    private IReadOnlyList<SessionNotification> NormalizeToolUpdate(SessionNotification update)
    {
        BreakMessageSegments(update.SessionId);
        var tool = JsonNode.Parse(update.Update.GetRawText())!.AsObject();
        var toolCallId = Text(tool, "toolCallId");
        var isToolCall = update.Kind == "tool_call";

        bool isCreation;
        bool isRestart;
        lock (_gate)
        {
            var state = StateOf(update.SessionId);
            if (string.IsNullOrEmpty(toolCallId))
            {
                isCreation = isToolCall;
                isRestart = false;
            }
            else if (isToolCall)
            {
                isRestart = !state.SeenTools.Add(toolCallId);
                isCreation = true;
            }
            else
            {
                isCreation = state.SeenTools.Add(toolCallId);
                isRestart = false;
            }
        }

        NormalizeToolObject(tool, isCreation, isRestart);
        var (before, after) = terminals.Extract(update.SessionId, tool, isCreation);

        var normalized = update with { Update = Element(tool) };
        if (before.Count == 0 && after.Count == 0) return [normalized];

        var result = new List<SessionNotification>(before.Count + 1 + after.Count);
        result.AddRange(before);
        result.Add(normalized);
        result.AddRange(after);
        return result;
    }

    /// <summary>
    /// Normalizes a V1 tool object in place into canonical V2 <c>tool_call_update</c> shape: strips V1 null patch
    /// fields (so null does not clear V2 fields), coerces single-object <c>content</c> to an array, clamps
    /// <c>locations[*].line &lt; 1</c> to 1, synthesizes <c>name</c> ONLY on creation (never overwriting on patch),
    /// resets omitted fields on a repeated <c>tool_call</c>, and converts V1 snapshot diffs to V2 diffs.
    /// </summary>
    public static void NormalizeToolObject(JsonObject tool, bool isCreation, bool isRestart)
    {
        tool["sessionUpdate"] = "tool_call_update";

        foreach (var field in V1PatchableToolFields)
        {
            if (tool.TryGetPropertyValue(field, out var value)
                && (value is null || value.GetValueKind() == JsonValueKind.Null))
                tool.Remove(field);
        }

        if (tool["content"] is JsonObject singleContent)
        {
            tool.Remove("content");
            tool["content"] = new JsonArray(singleContent);
        }

        ClampLocationLines(tool);
        Diffs(tool);

        if (isCreation)
        {
            if (Text(tool, "name") is null && SynthesizedName(tool) is { } name)
                tool["name"] = name;
        }

        if (isRestart)
        {
            foreach (var field in V1RestartResetFields)
                if (!tool.ContainsKey(field))
                    tool[field] = null;
        }
    }

    private SessionNotification EnsureMessageId(SessionNotification update, bool isThought, bool isUser)
    {
        var obj = JsonNode.Parse(update.Update.GetRawText())!.AsObject();
        var existing = Text(obj, "messageId");
        string? minted = null;

        lock (_gate)
        {
            var state = StateOf(update.SessionId);
            if (isUser)
            {
                state.CurrentMessageId = null;
                state.CurrentThoughtId = null;
                if (existing is null)
                    minted = state.CurrentPromptMessageId ?? $"{AcpClient.Version1MessageIdPrefix}user:{++state.UserSeq}";
            }
            else if (isThought)
            {
                state.CurrentMessageId = null;
                if (existing is null)
                    minted = state.CurrentThoughtId ??= state.CurrentPromptMessageId is { } turn
                        ? $"{turn}:thought:{++state.ThoughtSeq}"
                        : $"{AcpClient.Version1MessageIdPrefix}thought:{++state.ThoughtSeq}";
                else
                    state.CurrentThoughtId = null;
            }
            else
            {
                state.CurrentThoughtId = null;
                if (existing is null)
                    minted = state.CurrentMessageId ??= state.CurrentPromptMessageId is { } turn
                        ? $"{turn}:msg:{++state.MessageSeq}"
                        : $"{AcpClient.Version1MessageIdPrefix}msg:{++state.MessageSeq}";
                else
                    state.CurrentMessageId = null;
            }
        }

        if (minted is null) return update;
        obj["messageId"] = minted;
        return update with { Update = Element(obj) };
    }

    private void BreakMessageSegments(string sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var state)) return;
            state.CurrentMessageId = null;
            state.CurrentThoughtId = null;
        }
    }

    private static SessionNotification NormalizeLegacyPlan(SessionNotification update)
    {
        var raw = JsonNode.Parse(update.Update.GetRawText())!.AsObject();
        var entries = raw["entries"] is JsonArray list ? list.DeepClone().AsArray() : new JsonArray();
        var canonical = new JsonObject
        {
            ["sessionUpdate"] = "plan_update",
            ["plan"] = new JsonObject
            {
                ["type"] = "items",
                ["planId"] = $"{AcpClient.Version1MessageIdPrefix}plan",
                ["entries"] = entries,
            },
        };
        if (raw["_meta"] is { } meta) canonical["_meta"] = meta.DeepClone();
        return update with { Update = Element(canonical) };
    }

    private static SessionNotification NormalizeTokenCount(SessionNotification update)
    {
        var raw = JsonNode.Parse(update.Update.GetRawText())!.AsObject();
        var canonical = new JsonObject { ["sessionUpdate"] = "usage_update" };
        var used = Long(raw, "used") ?? Long(raw, "usedTokens") ?? Long(raw, "totalTokens")
            ?? NestedLong(raw, "info", "total_token_usage", "total_tokens");
        var size = Long(raw, "size") ?? Long(raw, "contextWindow") ?? Long(raw, "maxTokens")
            ?? Long(raw, "model_context_window") ?? NestedLong(raw, "info", "model_context_window");
        if (used is not null) canonical["used"] = used.Value;
        if (size is not null) canonical["size"] = size.Value;
        if (raw["cost"] is { } cost) canonical["cost"] = cost.DeepClone();
        if (Text(raw, "model") is { } model) canonical["model"] = model;
        if (raw["_meta"] is { } meta) canonical["_meta"] = meta.DeepClone();
        return update with { Update = Element(canonical) };
    }

    private static SessionNotification NormalizeCompaction(SessionNotification update)
    {
        var raw = JsonNode.Parse(update.Update.GetRawText())!.AsObject();
        raw["sessionUpdate"] = "compaction_update";
        raw["status"] ??= "completed";
        if (raw["preTokens"] is null && raw["pre_tokens"] is { } pre) { raw.Remove("pre_tokens"); raw["preTokens"] = pre; }
        if (raw["postTokens"] is null && raw["post_tokens"] is { } post) { raw.Remove("post_tokens"); raw["postTokens"] = post; }
        return update with { Update = Element(raw) };
    }

    private static string? SynthesizedName(JsonObject tool) =>
        Text(tool, "title") ?? (Text(tool, "kind") is { } kind && kind != "other" ? kind : null);

    private static void ClampLocationLines(JsonObject tool)
    {
        if (tool["locations"] is not JsonArray locations) return;
        foreach (var location in locations.OfType<JsonObject>())
            if (location["line"] is JsonValue line && line.TryGetValue<long>(out var number) && number < 1)
                location["line"] = 1;
    }

    /// <summary>Turns version 1 file snapshots into V2 <c>changes</c> (with operation) and optional Git patch.</summary>
    public static void Diffs(JsonObject tool)
    {
        if (tool["content"] is not JsonArray content) return;
        foreach (var item in content.OfType<JsonObject>())
        {
            if (Text(item, "type") != "diff" || item["changes"] is not null || Text(item, "path") is not { } path)
                continue;
            var oldText = FileText(item, "oldText");
            var newText = FileText(item, "newText");
            var operation = oldText is null ? "add" : newText is null ? "delete" : "modify";
            item["changes"] = new JsonArray(new JsonObject { ["operation"] = operation, ["path"] = path });
            if (item["patch"] is null && DiffPatch.FromSnapshots(path, oldText, newText) is { } patch)
                item["patch"] = new JsonObject { ["format"] = "git_patch", ["text"] = patch };
        }
    }

    private SessionState StateOf(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var state))
            _sessions[sessionId] = state = new SessionState();
        return state;
    }

    private static string? FileText(JsonObject item, string key) =>
        item[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? Text(JsonObject node, string name) =>
        node[name]?.GetValueKind() == JsonValueKind.String && node[name]!.GetValue<string>() is { } text
        && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static long? Long(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<long>(out var n) ? n : null;

    private static long? NestedLong(JsonObject root, params string[] path)
    {
        JsonNode? current = root;
        foreach (var segment in path)
        {
            if (current is not JsonObject obj) return null;
            current = obj[segment];
        }
        return current is JsonValue value && value.TryGetValue<long>(out var n) ? n : null;
    }

    public static JsonElement Element(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
