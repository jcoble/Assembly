using System.Text.Json;

namespace Assembly.Application.Common.Acp;

public sealed record AcpError(int Code, string Message, JsonElement? Data = null)
{
    private const string RegionBlockedPhrase = "does not exist or you lack access";

    public bool IsAuthRequired => Code == -32000;

    /// <summary>
    /// True when the provider returned an internal <c>modelError</c> indicating the requested model does not exist
    /// or access is unavailable (such as regional availability restrictions). Preserves numeric JSON-RPC code -32603.
    /// </summary>
    public bool IsRegionBlocked => Code == -32603 && MatchesRegionBlockedModelError();

    private bool MatchesRegionBlockedModelError()
    {
        if (Data is not { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("error", out var error)
            || error.ValueKind != JsonValueKind.Object
            || !error.TryGetProperty("kind", out var kind)
            || kind.ValueKind != JsonValueKind.String
            || !string.Equals(kind.GetString(), "modelError", StringComparison.Ordinal))
            return false;

        if (Message.Contains(RegionBlockedPhrase, StringComparison.OrdinalIgnoreCase))
            return true;

        return error.TryGetProperty("message", out var nested)
            && nested.ValueKind == JsonValueKind.String
            && nested.GetString()?.Contains(RegionBlockedPhrase, StringComparison.OrdinalIgnoreCase) == true;
    }
}
