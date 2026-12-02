using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Application.Common.Acp.V1;

/// <summary>
/// Extracts V1 <c>_meta.terminal_info</c>, <c>_meta.terminal_output</c>, <c>_meta.terminal_output_delta</c>, and
/// <c>_meta.terminal_exit</c> carried on <c>tool_call</c>/<c>tool_call_update</c> notifications into canonical V2
/// <c>terminal_update</c> and <c>terminal_output_chunk</c> notifications, normalizing bare <c>\n</c> to <c>\r\n</c>
/// statefully across chunks and encoding bytes as RFC 4648 base64 while stripping only the processed terminal keys.
/// </summary>
internal sealed class TerminalNormalizer
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, bool> _lastWasCr = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _sessionTerminals = new(StringComparer.Ordinal);
    private readonly Dictionary<(string SessionId, string ToolCallId), HashSet<string>> _attachedTools = new();

    public (List<SessionNotification> BeforeTool, List<SessionNotification> AfterTool) Extract(
        string sessionId, JsonObject tool, bool isCreation)
    {
        List<SessionNotification> before = [];
        List<SessionNotification> after = [];
        if (tool["_meta"] is not JsonObject meta) return (before, after);

        var info = meta["terminal_info"] as JsonObject;
        var output = meta["terminal_output"] as JsonObject;
        var delta = meta["terminal_output_delta"] as JsonObject;
        var exit = meta["terminal_exit"] as JsonObject;
        if (info is null && output is null && delta is null && exit is null) return (before, after);

        var toolCallId = Text(tool, "toolCallId");
        var terminalId = TerminalIdOf(info) ?? TerminalIdOf(output) ?? TerminalIdOf(delta) ?? TerminalIdOf(exit) ?? toolCallId;
        if (string.IsNullOrEmpty(terminalId)) return (before, after);

        meta.Remove("terminal_info");
        meta.Remove("terminal_output");
        meta.Remove("terminal_output_delta");
        meta.Remove("terminal_exit");
        if (meta.Count == 0) tool.Remove("_meta");

        RegisterTerminal(sessionId, terminalId);

        if (!string.IsNullOrEmpty(toolCallId))
            EnsureToolAnchor(sessionId, toolCallId, terminalId, tool, isCreation, after);

        var hasDelta = delta is not null && TryGetString(delta, "data", out var deltaText) && deltaText.Length > 0;

        // Metadata and replacement snapshot precede the tool update so V2 readers know command/cwd/output first.
        if (info is not null || output is not null || (exit is not null && !hasDelta))
        {
            var update = BuildTerminalUpdate(sessionId, terminalId, info, output, hasDelta ? null : exit);
            if (update is not null) before.Add(update);
        }

        if (hasDelta)
        {
            var chunk = new JsonObject
            {
                ["sessionUpdate"] = "terminal_output_chunk",
                ["terminalId"] = terminalId,
                ["data"] = EncodeBytes(terminalId, delta!["data"]!.GetValue<string>(), resetState: false),
            };
            after.Add(new SessionNotification(sessionId, UpdateNormalizer.Element(chunk)));
            // When exit accompanies a final delta on the same frame, emit exit after the final output chunk.
            if (exit is not null && BuildTerminalUpdate(sessionId, terminalId, null, null, exit) is { } exitUpdate)
                after.Add(exitUpdate);
        }

        return (before, after);
    }

    public void Forget(string sessionId)
    {
        lock (_gate)
        {
            if (_sessionTerminals.Remove(sessionId, out var terminals))
                foreach (var terminalId in terminals) _lastWasCr.Remove(terminalId);
            foreach (var key in _attachedTools.Keys.Where(k => k.SessionId == sessionId).ToArray())
                _attachedTools.Remove(key);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _lastWasCr.Clear();
            _sessionTerminals.Clear();
            _attachedTools.Clear();
        }
    }

    private SessionNotification? BuildTerminalUpdate(string sessionId, string terminalId,
        JsonObject? info, JsonObject? output, JsonObject? exit)
    {
        var update = new JsonObject
        {
            ["sessionUpdate"] = "terminal_update",
            ["terminalId"] = terminalId,
        };
        var any = false;

        if (info is not null)
        {
            if (Text(info, "command") is { } command) { update["command"] = command; any = true; }
            if (Text(info, "cwd") is { } cwd) { update["cwd"] = cwd; any = true; }
            if (PositiveInt(info, "cols") is { } cols && PositiveInt(info, "rows") is { } rows)
            {
                update["size"] = new JsonObject { ["cols"] = cols, ["rows"] = rows };
                any = true;
            }
            if (!any) any = true; // terminal_info announcing a terminalId is itself a valid terminal_update
        }

        if (output is not null && TryGetString(output, "data", out var snapshot))
        {
            update["output"] = new JsonObject { ["data"] = EncodeBytes(terminalId, snapshot, resetState: true) };
            any = true;
        }

        if (exit is not null)
        {
            var exitStatus = new JsonObject();
            if ((Long(exit, "exitCode") ?? Long(exit, "exit_code")) is { } code) exitStatus["exitCode"] = code;
            if (Text(exit, "signal") is { } signal) exitStatus["signal"] = signal;
            else exitStatus["signal"] = null;
            update["exitStatus"] = exitStatus;
            any = true;
        }

        return any ? new SessionNotification(sessionId, UpdateNormalizer.Element(update)) : null;
    }

    private void EnsureToolAnchor(string sessionId, string toolCallId, string terminalId,
        JsonObject tool, bool isCreation, List<SessionNotification> after)
    {
        var existing = tool["content"] as JsonArray;
        var alreadyInContent = existing is not null
            && existing.OfType<JsonObject>().Any(item => Text(item, "type") == "terminal" && Text(item, "terminalId") == terminalId);

        bool newlyAttached;
        lock (_gate)
        {
            if (!_attachedTools.TryGetValue((sessionId, toolCallId), out var set))
                _attachedTools[(sessionId, toolCallId)] = set = new HashSet<string>(StringComparer.Ordinal);
            newlyAttached = set.Add(terminalId);
        }

        if (alreadyInContent || (!newlyAttached && existing is null)) return;

        JsonNode reference = new JsonObject { ["type"] = "terminal", ["terminalId"] = terminalId };
        if (existing is not null)
            existing.Add(reference);
        else if (isCreation)
            tool["content"] = new JsonArray(reference);
        else
            after.Add(new SessionNotification(sessionId, UpdateNormalizer.Element(new JsonObject
            {
                ["sessionUpdate"] = "tool_call_content_chunk",
                ["toolCallId"] = toolCallId,
                ["content"] = reference,
            })));
    }

    private string EncodeBytes(string terminalId, string data, bool resetState)
    {
        var normalized = new StringBuilder(data.Length + 8);
        lock (_gate)
        {
            var lastWasCr = !resetState && _lastWasCr.GetValueOrDefault(terminalId);
            foreach (var ch in data)
            {
                if (ch == '\n' && !lastWasCr)
                {
                    normalized.Append("\r\n");
                    lastWasCr = false;
                }
                else
                {
                    normalized.Append(ch);
                    lastWasCr = ch == '\r';
                }
            }
            _lastWasCr[terminalId] = lastWasCr;
        }
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(normalized.ToString()));
    }

    private void RegisterTerminal(string sessionId, string terminalId)
    {
        lock (_gate)
        {
            if (!_sessionTerminals.TryGetValue(sessionId, out var set))
                _sessionTerminals[sessionId] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(terminalId);
        }
    }

    private static string? TerminalIdOf(JsonObject? obj) =>
        obj is null ? null : Text(obj, "terminalId") ?? Text(obj, "terminal_id");

    private static bool TryGetString(JsonObject obj, string key, out string text)
    {
        if (obj[key]?.GetValueKind() == JsonValueKind.String)
        {
            text = obj[key]!.GetValue<string>();
            return true;
        }
        text = "";
        return false;
    }

    private static string? Text(JsonObject obj, string key) =>
        obj[key]?.GetValueKind() == JsonValueKind.String && obj[key]!.GetValue<string>() is { Length: > 0 } text
            ? text : null;

    private static int? PositiveInt(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<int>(out var n) && n > 0 ? n : null;

    private static long? Long(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<long>(out var n) ? n : null;
}
