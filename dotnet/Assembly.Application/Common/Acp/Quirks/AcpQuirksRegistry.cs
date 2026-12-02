using System.Text.Json;

namespace Assembly.Application.Common.Acp.Quirks;

/// <summary>
/// Resolves the per-connection <see cref="AcpQuirk"/> instance from the normalized <c>initialize</c> response's
/// wire <c>info.name</c>, falling back to <paramref name="vendorHint"/> ONLY when <c>info.name</c> is absent.
/// Unknown adapters always receive <see cref="AcpQuirk.Default"/>.
/// </summary>
internal static class AcpQuirksRegistry
{
    public static AcpQuirk For(JsonElement normalizedInit, string? vendorHint = null, IAcpPolicyDirectory? policyDirectory = null)
    {
        var wireName = WireInfoName(normalizedInit);
        if (!string.IsNullOrWhiteSpace(wireName))
        {
            return wireName.Trim().ToLowerInvariant() switch
            {
                "@agentclientprotocol/claude-agent-acp" or "claude-agent-acp" => new ClaudeQuirks(),
                "@agentclientprotocol/codex-acp" or "codex-acp" => new CodexQuirks(),
                "antigravity-acp" or "antigravity acp server" => new AntigravityQuirks(policyDirectory),
                "muse" => new MuseQuirks(),
                _ => AcpQuirk.Default,
            };
        }

        if (string.IsNullOrWhiteSpace(vendorHint))
            return AcpQuirk.Default;

        return vendorHint.Trim().ToLowerInvariant() switch
        {
            "claude" => new ClaudeQuirks(),
            "codex" => new CodexQuirks(),
            "antigravity" or "agy" => new AntigravityQuirks(policyDirectory),
            "muse" => new MuseQuirks(),
            _ => AcpQuirk.Default,
        };
    }

    private static string? WireInfoName(JsonElement normalizedInit) =>
        normalizedInit.ValueKind == JsonValueKind.Object
        && normalizedInit.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
        && info.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString() : null;
}
