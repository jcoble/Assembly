using System.Text.Json;
using System.Text.Json.Nodes;
using Assembly.Application.Common.Acp.JsonRpc;
using Assembly.Application.Common.Acp.Messages;

namespace Assembly.Application.Common.Acp.Quirks;

/// <summary>
/// Per-provider adapter quirk boundary. One instance is attached to each <see cref="AcpClient"/> connection after
/// <c>initialize</c> (via <see cref="AcpQuirksRegistry"/>) so provider-specific wire quirks are rewritten into
/// canonical ACP V2 right at the transport boundary and never leak into generic V1 translation, V2 readers, or engine code.
/// </summary>
internal class AcpQuirk
{
    public static AcpQuirk Default { get; } = new DefaultQuirks();

    /// <summary>Normalizes adapter-specific fields on the initialize response (after V1 → V2 normalization on V1).</summary>
    public virtual JsonElement NormalizeInitialize(JsonElement normalizedInit, int protocolVersion) => normalizedInit;

    /// <summary>Normalizes adapter-specific fields on an outgoing <c>session/new</c> request.</summary>
    public virtual JsonElement NormalizeNewSessionRequest(JsonElement request) => request;

    /// <summary>Normalizes adapter-specific fields on an outgoing <c>session/resume</c> (or <c>session/load</c>) request.</summary>
    public virtual JsonElement NormalizeResumeSessionRequest(JsonElement request) => request;

    /// <summary>Normalizes an adapter-specific update into canonical shape, or returns null to drop quirk-only noise.</summary>
    public virtual SessionNotification? NormalizeUpdate(SessionNotification update) => update;

    /// <summary>Normalizes adapter-specific fields on a permission request (after V1 → V2 normalization on V1).</summary>
    public virtual JsonElement NormalizePermission(JsonElement normalizedPermission) => normalizedPermission;

    /// <summary>Normalizes adapter-specific turn-end usage fields.</summary>
    public virtual UsageReport? NormalizeTurnUsage(UsageReport? usage) => usage;

    /// <summary>Records an answered permission request when an adapter correlates later tool calls with the approved call.</summary>
    public virtual void AfterPermissionAnswered(string sessionId, JsonElement rawParameters, bool allowed) { }

    /// <summary>Notifies the quirk that <c>session/cancel</c> is being sent for <paramref name="sessionId"/>.</summary>
    public virtual void OnCancel(string sessionId) { }

    /// <summary>Whether an update arriving while <paramref name="update"/>'s session is cancelling is adapter noise to drop.</summary>
    public virtual bool ShouldDropUpdateOnCancel(SessionNotification update) => false;

    /// <summary>Clears turn-scoped quirk state when a turn ends.</summary>
    public virtual void OnTurnEnded(string sessionId) { }

    /// <summary>Clears session-scoped quirk state when a session closes.</summary>
    public virtual void OnSessionClosed(string sessionId) { }

    /// <summary>Optional adapter-specific JSON-RPC error formatting; return null to use default formatting.</summary>
    public virtual JsonRpcException? FormatError(JsonElement error) => null;

    /// <summary>Clears all per-connection quirk state on dispose.</summary>
    public virtual void Clear() { }

    protected static JsonElement Element(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    protected static string? Text(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    protected static string? NonEmptyText(JsonElement node, string name) =>
        Text(node, name) is { Length: > 0 } text ? text : null;
}

/// <summary>No-op pass-through quirk for standard and unknown/custom ACP adapters.</summary>
internal sealed class DefaultQuirks : AcpQuirk;
