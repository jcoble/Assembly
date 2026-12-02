using System.Text.Json;

namespace Assembly.Application.Common.Acp.V1;

/// <summary>
/// Which ACP version an agent speaks, from the shape of its initialize reply. The number alone is not trusted: an agent
/// may echo the version it was asked for while sending version 1 fields. Version 1 names its fields
/// <c>agentInfo</c> and <c>agentCapabilities</c>; version 2 names them <c>info</c> and <c>capabilities</c>.
/// Non-1, non-2 declared versions are returned as-is so the client rejects them with <c>-32022</c>.
/// </summary>
internal static class ProtocolShape
{
    public const int Version1 = 1;

    public static int Of(JsonElement reply)
    {
        if (reply.ValueKind != JsonValueKind.Object) return 0;
        int? declared = reply.TryGetProperty("protocolVersion", out var version)
            && version.ValueKind == JsonValueKind.Number
            && version.TryGetInt32(out var number)
            ? number : null;
        if (declared is { } value && value != 0 && value != Version1 && value != AcpProtocol.Version)
            return value;
        if (declared == Version1 || HasV1Fields(reply))
            return Version1;
        return declared ?? 0;
    }

    private static bool HasV1Fields(JsonElement reply) =>
        reply.TryGetProperty("agentCapabilities", out _)
        || reply.TryGetProperty("agentInfo", out _)
        || reply.TryGetProperty("agent_capabilities", out _)
        || reply.TryGetProperty("agent_info", out _);
}
