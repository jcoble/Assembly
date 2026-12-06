using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assembly.Application.Common.Acp.Messages;

public sealed record StateUpdate(string State, string? StopReason = null, AcpError? Error = null,
    UsageReport? Usage = null,
    [property: JsonPropertyName("_meta")] JsonElement? Meta = null);

public sealed record UsageReport(long? InputTokens = null, long? OutputTokens = null,
    long? CachedReadTokens = null, long? CachedWriteTokens = null, decimal? CostUsd = null,
    string? Model = null, long? Used = null, long? Size = null, long? TotalTokens = null);
