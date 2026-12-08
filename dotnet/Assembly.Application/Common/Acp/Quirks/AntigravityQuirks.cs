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
/// </list>
/// </summary>
internal sealed class AntigravityQuirks : AcpQuirk
{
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
}
