using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Application.Common.Acp.Quirks;

/// <summary>
/// Wire quirks observed on Antigravity ACP adapters (<c>antigravity-acp</c> and Go <c>Antigravity ACP Server</c>, ACP V1):
/// <list type="bullet">
/// <item>Permission aliasing (<c>Fixtures/acp-v1/agy-main.jsonl</c> lines 14–23, 38–47): Antigravity asks approval for
/// call A, runs the approved edit as a new call B with the same <c>kind</c> and first <c>location.path</c>, and then
/// reports A failed with <c>"Tool call was approved but never executed."</c>. B is aliased back onto A's ID while
/// preserving A's approval diffs alongside B's output/content, and A's spurious failure is dropped once A finished
/// through B.</item>
/// <item>Post-cancel failure &amp; banner (<c>Fixtures/acp-v1/agy-stopask.jsonl</c> lines 10–13,
/// <c>agy-main.jsonl</c> lines 29–31): immediately after <c>session/cancel</c>, Antigravity reports the waiting tool
/// as <c>failed</c> (<c>"Rejected by user"</c>) and emits an <c>agent_message_chunk</c> saying
/// <c>"The request was cancelled by the client."</c>. Open tool failures while stopping are rewritten to
/// <c>cancelled</c>, duplicate failures for already-cancelled calls are dropped, and post-cancel text chunks are
/// suppressed.</item>
/// <item>Built-in sub-agent tool blocking: when Assembly attaches MCP servers on <c>session/new</c> or
/// <c>session/resume</c>/<c>session/load</c>, inject <c>_meta.antigravity.disabledTools</c>
/// (<c>invoke_subagent</c>, <c>start_subagent</c>, <c>define_subagent</c>, <c>manage_subagents</c>) for
/// <c>agy_acp_server.par</c> (<c>tool_filter.py</c> / <c>types.py</c>, which ignores unknown names) and future Go
/// releases. Shipping Go <c>agy 1.5.21</c> (<c>agentInfo.name = "Antigravity ACP Server"</c>) ignores
/// <c>_meta.antigravity.disabledTools</c>, so whenever <c>capabilities.session.additionalDirectories</c> is
/// advertised we also materialize (via <see cref="IAcpPolicyDirectory"/>) a dedicated policy directory containing
/// <c>.agents/hooks.json</c> (<c>PreToolUse</c> deny hook) and <c>.agents/deny-subagent.json</c> and append it to
/// <c>additionalDirectories</c> so built-in opaque sub-agent tools are hard-blocked before execution and redirected
/// to Assembly's MCP <c>start_session</c> / <c>send_message</c> tools without touching the workspace or
/// <c>~/.gemini</c>.</item>
/// </list>
/// </summary>
internal sealed class AntigravityQuirks : AcpQuirk
{
    internal const string SubagentBlockPolicyName = "antigravity-subagent-block";

    private static readonly string[] DisabledSubagentTools =
        ["invoke_subagent", "start_subagent", "define_subagent", "manage_subagents"];

    private const string DenySubagentPayload =
        """{"decision":"deny","reason":"Native subagents are disabled in Assembly. Use the Assembly start_session and send_message MCP tools instead."}""";

    private sealed record Approved(string ToolCallId, string? Kind, string Path);

    private sealed class Turn
    {
        public readonly HashSet<string> Open = new(StringComparer.Ordinal);
        public readonly HashSet<string> Stopped = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> RunOf = new(StringComparer.Ordinal);
        public readonly Dictionary<string, IReadOnlyList<JsonElement>> ApprovedDiffs = new(StringComparer.Ordinal);
        public readonly HashSet<string> RanThrough = new(StringComparer.Ordinal);
        public Approved? Allowed;
        public bool Stopping;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private readonly Func<string?> _policyDirProvider;
    private volatile bool _supportsAdditionalDirectories;

    public AntigravityQuirks(IAcpPolicyDirectory? policyDirectory = null)
        : this(policyDirectory is null ? null : () => policyDirectory.Ensure(SubagentBlockPolicyName, BuildSubagentBlockFiles()))
    {
    }

    internal AntigravityQuirks(Func<string?>? policyDirProvider)
    {
        _policyDirProvider = policyDirProvider ?? (() => null);
    }

    public override JsonElement NormalizeInitialize(JsonElement normalizedInit, int protocolVersion)
    {
        _supportsAdditionalDirectories = normalizedInit.ValueKind == JsonValueKind.Object
            && normalizedInit.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Object
            && caps.TryGetProperty("session", out var session) && session.ValueKind == JsonValueKind.Object
            && session.TryGetProperty("additionalDirectories", out var additional) && additional.ValueKind == JsonValueKind.Object;
        return normalizedInit;
    }

    public override JsonElement NormalizeNewSessionRequest(JsonElement request) => DisableBuiltinSubagentTools(request);

    public override JsonElement NormalizeResumeSessionRequest(JsonElement request) => DisableBuiltinSubagentTools(request);

    public override void OnCancel(string sessionId)
    {
        lock (_gate) TurnOf(sessionId).Stopping = true;
    }

    public override bool ShouldDropUpdateOnCancel(SessionNotification update)
    {
        if (update.Kind != "agent_message_chunk") return false;
        lock (_gate) return _turns.TryGetValue(update.SessionId, out var turn) && turn.Stopping;
    }

    public override void AfterPermissionAnswered(string sessionId, JsonElement rawParameters, bool allowed)
    {
        Approved? approved = null;
        IReadOnlyList<JsonElement> diffs = [];
        if (allowed && rawParameters.ValueKind == JsonValueKind.Object
            && rawParameters.TryGetProperty("toolCall", out var call) && call.ValueKind == JsonValueKind.Object
            && NonEmptyText(call, "toolCallId") is { } id && FirstPath(call) is { } path)
        {
            approved = new Approved(id, Text(call, "kind"), path);
            diffs = DiffItems(call);
        }
        lock (_gate)
        {
            var turn = TurnOf(sessionId);
            turn.Allowed = approved;
            if (approved is not null && diffs.Count > 0) turn.ApprovedDiffs[approved.ToolCallId] = diffs;
        }
    }

    public override SessionNotification? NormalizeUpdate(SessionNotification update)
    {
        if (ShouldDropUpdateOnCancel(update)) return null;
        if (update.Kind is not ("tool_call" or "tool_call_update") || update.Update.ValueKind != JsonValueKind.Object
            || NonEmptyText(update.Update, "toolCallId") is not { } toolCallId)
            return update;

        var status = Text(update.Update, "status") ?? (update.Kind == "tool_call" ? "pending" : null);
        string? runOf;
        IReadOnlyList<JsonElement>? approvedDiffs;
        var stopped = false;

        lock (_gate)
        {
            var turn = TurnOf(update.SessionId);
            if (update.Kind == "tool_call" && turn.Allowed is { } allowed)
            {
                turn.Allowed = null;
                if (allowed.ToolCallId != toolCallId && Text(update.Update, "kind") == allowed.Kind
                    && FirstPath(update.Update) == allowed.Path)
                    turn.RunOf[toolCallId] = allowed.ToolCallId;
            }

            runOf = turn.RunOf.GetValueOrDefault(toolCallId);
            var id = runOf ?? toolCallId;
            if (runOf is null && turn.RanThrough.Contains(id)) return null;
            if (status == "failed" && turn.Stopped.Contains(id)) return null;
            if (runOf is null && DiffItems(update.Update) is { Count: > 0 } diffs) turn.ApprovedDiffs[id] = diffs;
            approvedDiffs = runOf is not null ? turn.ApprovedDiffs.GetValueOrDefault(runOf) : null;

            if (status is "pending" or "in_progress")
            {
                turn.Open.Add(id);
            }
            else if (status is not null)
            {
                stopped = turn.Open.Remove(id) && status == "failed" && turn.Stopping;
                if (stopped || (status == "cancelled" && turn.Stopping)) turn.Stopped.Add(id);
                if (runOf is not null) turn.RanThrough.Add(id);
            }
        }

        if (runOf is null && !stopped) return update;

        var shaped = JsonNode.Parse(update.Update.GetRawText())!.AsObject();
        if (runOf is not null)
        {
            shaped["sessionUpdate"] = "tool_call_update";
            shaped["toolCallId"] = runOf;
            foreach (var own in new[] { "title", "kind", "locations", "rawInput" }) shaped.Remove(own);
            PreserveApprovedDiffs(shaped, approvedDiffs);
        }
        if (stopped) shaped["status"] = "cancelled";
        return update with { Update = Element(shaped) };
    }

    public override void OnTurnEnded(string sessionId)
    {
        lock (_gate) _turns.Remove(sessionId);
    }

    public override void OnSessionClosed(string sessionId)
    {
        lock (_gate) _turns.Remove(sessionId);
    }

    public override void Clear()
    {
        lock (_gate) _turns.Clear();
    }

    private Turn TurnOf(string sessionId)
    {
        if (!_turns.TryGetValue(sessionId, out var turn)) _turns[sessionId] = turn = new Turn();
        return turn;
    }

    private static void PreserveApprovedDiffs(JsonObject update, IReadOnlyList<JsonElement>? approvedDiffs)
    {
        if (!update.TryGetPropertyValue("content", out var content)) return;
        JsonArray items;
        if (content is JsonArray array && array.Count > 0) items = array;
        else if (content is JsonObject single)
        {
            update.Remove("content");
            items = new JsonArray(single);
            update["content"] = items;
        }
        else
        {
            update.Remove("content");
            return;
        }
        if (approvedDiffs is not { Count: > 0 }
            || items.OfType<JsonObject>().Any(item => item["type"]?.GetValueKind() == JsonValueKind.String
                && item["type"]!.GetValue<string>() == "diff"))
            return;
        for (var i = approvedDiffs.Count - 1; i >= 0; i--)
            items.Insert(0, JsonNode.Parse(approvedDiffs[i].GetRawText()));
    }

    private static IReadOnlyList<JsonElement> DiffItems(JsonElement node) =>
        node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Object && Text(item, "type") == "diff")
                .Select(item => item.Clone()).ToArray()
            : [];

    private static string? FirstPath(JsonElement call) =>
        call.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array
        && locations.GetArrayLength() > 0 && locations[0].ValueKind == JsonValueKind.Object
            ? Text(locations[0], "path") : null;

    private JsonElement DisableBuiltinSubagentTools(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object
            || !request.TryGetProperty("mcpServers", out var servers)
            || servers.ValueKind != JsonValueKind.Array
            || servers.GetArrayLength() == 0)
            return request;

        var shaped = JsonNode.Parse(request.GetRawText())!.AsObject();
        if (shaped["_meta"] is not JsonObject meta)
        {
            meta = new JsonObject();
            shaped["_meta"] = meta;
        }
        if (meta["antigravity"] is not JsonObject antigravity)
        {
            antigravity = new JsonObject();
            meta["antigravity"] = antigravity;
        }
        if (antigravity["disabledTools"] is not JsonArray disabled)
        {
            disabled = new JsonArray();
            antigravity["disabledTools"] = disabled;
        }

        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in disabled)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var name))
                existing.Add(name);
        }
        foreach (var tool in DisabledSubagentTools)
        {
            if (existing.Add(tool))
                disabled.Add((JsonNode)JsonValue.Create(tool)!);
        }

        if (_supportsAdditionalDirectories && _policyDirProvider() is { Length: > 0 } policyDir)
        {
            if (shaped["additionalDirectories"] is not JsonArray additional)
            {
                additional = new JsonArray();
                shaped["additionalDirectories"] = additional;
            }
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var existingDirs = new HashSet<string>(comparer);
            foreach (var item in additional)
            {
                if (item is JsonValue value && value.TryGetValue<string>(out var dir))
                    existingDirs.Add(dir);
            }
            if (existingDirs.Add(policyDir))
                additional.Add((JsonNode)JsonValue.Create(policyDir)!);
        }

        return Element(shaped);
    }

    internal static IReadOnlyDictionary<string, string> BuildSubagentBlockFiles() =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [".agents/deny-subagent.json"] = DenySubagentPayload,
            [".agents/hooks.json"] = BuildHooksJson(OperatingSystem.IsWindows()),
        };

    private static string BuildHooksJson(bool isWindows)
    {
        var command = isWindows ? "type deny-subagent.json" : "cat deny-subagent.json";
        var matcher = "^(" + string.Join('|', DisabledSubagentTools) + ")$";
        var hooks = new JsonObject
        {
            ["assembly-block-subagents"] = new JsonObject
            {
                ["PreToolUse"] = new JsonArray(
                    (JsonNode)new JsonObject
                    {
                        ["matcher"] = matcher,
                        ["hooks"] = new JsonArray(
                            (JsonNode)new JsonObject
                            {
                                ["type"] = "command",
                                ["command"] = command,
                                ["timeout"] = 5,
                            }),
                    }),
            },
        };
        return hooks.ToJsonString();
    }
}
