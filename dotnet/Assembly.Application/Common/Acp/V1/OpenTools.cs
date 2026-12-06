using System.Text.Json;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Application.Common.Acp.V1;

/// <summary>
/// Tracks open tool calls for each session's version 1 turn. Version 1 may end a turn with a tool still open
/// (for example on a cancel during a long command), and an open tool keeps the session busy. At turn end,
/// <see cref="Close"/> emits canonical V2 <c>tool_call_update</c> notifications closing every tool still open
/// (<c>cancelled</c> on a cancel stop reason, <c>failed</c> otherwise).
/// </summary>
internal sealed class OpenTools
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HashSet<string>> _openBySession = new(StringComparer.Ordinal);

    /// <summary>Records open/closed state from an already-normalized <c>tool_call_update</c>.</summary>
    public void Observe(SessionNotification notification)
    {
        if (notification.Kind != "tool_call_update" || notification.Update.ValueKind != JsonValueKind.Object)
            return;
        if (!notification.Update.TryGetProperty("toolCallId", out var idElement)
            || idElement.ValueKind != JsonValueKind.String
            || idElement.GetString() is not { Length: > 0 } toolCallId)
            return;

        string? status = null;
        if (notification.Update.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.String)
            status = statusElement.GetString();

        lock (_gate)
        {
            if (!_openBySession.TryGetValue(notification.SessionId, out var open))
                _openBySession[notification.SessionId] = open = new HashSet<string>(StringComparer.Ordinal);

            if (status is "completed" or "failed" or "cancelled")
                open.Remove(toolCallId);
            else if (status is "pending" or "in_progress" || !open.Contains(toolCallId) && status is null)
                open.Add(toolCallId);
        }
    }

    /// <summary>The updates that close the session's open tools at the end of its turn, clearing turn state.</summary>
    public IReadOnlyList<SessionNotification> Close(string sessionId, string stopReason)
    {
        string[] open;
        lock (_gate)
        {
            if (!_openBySession.Remove(sessionId, out var set) || set.Count == 0)
                return [];
            open = [.. set];
        }
        var status = stopReason == "cancelled" ? "cancelled" : "failed";
        return [.. open.Select(id => new SessionNotification(sessionId, JsonSerializer.SerializeToElement(
            new ToolClosed("tool_call_update", id, status), AcpJsonContext.Default.ToolClosed)))];
    }

    public void Forget(string sessionId)
    {
        lock (_gate) _openBySession.Remove(sessionId);
    }

    public void Clear()
    {
        lock (_gate) _openBySession.Clear();
    }
}

/// <summary>A version 1 tool closed at the end of its turn.</summary>
internal sealed record ToolClosed(string SessionUpdate, string ToolCallId, string Status);
