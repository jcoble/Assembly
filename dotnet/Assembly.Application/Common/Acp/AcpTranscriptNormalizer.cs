using System.Text.Json;
using Assembly.Application.Common.Acp.Messages;
using Assembly.Application.Common.Acp.Quirks;

namespace Assembly.Application.Common.Acp;

/// <summary>
/// Public ACP facade for replaying recorded V2 transcripts through the same per-provider quirk boundary used on live
/// <see cref="AcpClient"/> connections, keeping <c>Common.Acp.Quirks</c> and <c>Common.Acp.V1</c> completely
/// unreferenced outside <c>Assembly.Application.Common.Acp</c>.
/// </summary>
public sealed class AcpTranscriptNormalizer
{
    private AcpQuirk _quirk = AcpQuirk.Default;

    public void ObserveInitialize(JsonElement initializeResult, string? vendorHint = null) =>
        _quirk = AcpQuirksRegistry.For(initializeResult, vendorHint);

    public JsonElement NormalizeInitialize(JsonElement initializeResult, int protocolVersion = AcpProtocol.Version) =>
        _quirk.NormalizeInitialize(initializeResult, protocolVersion);

    public SessionNotification? NormalizeUpdate(SessionNotification update) =>
        _quirk.NormalizeUpdate(update);
}
