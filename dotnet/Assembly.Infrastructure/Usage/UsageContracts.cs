using System.Text.Json.Serialization;

namespace Assembly.Infrastructure.Usage;

internal sealed record UsageEmptyArgs;

internal sealed record ReadCurrentProviderUsageArgs(string? Provider = null, string? InstanceId = null);

internal sealed record ProviderUsageWindowDto(
    string Label,
    double UsedPercent,
    string? ResetsAt,
    long? WindowMinutes);

internal sealed record ProviderUsageSnapshotDto(
    string Provider,
    string? Account,
    string InstanceId,
    string State,
    IReadOnlyList<ProviderUsageWindowDto> Windows,
    long CapturedAt,
    string? Source,
    string? SourceVersion,
    string? UnavailableReason);

internal sealed record UsageHistoryQueryArgs(
    string? Provider = null,
    string? Model = null,
    string? ProjectId = null,
    string? WorkflowId = null,
    long? StartMicros = null,
    long? EndMicros = null,
    int? Limit = null,
    int? Offset = null);

internal sealed record UsageSummaryDto(
    long EventCount,
    long ProviderCount,
    long ActiveDays,
    long SessionCount,
    long TurnCount,
    long WorkflowCount,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long ReasoningTokens,
    long TotalTokens,
    long CacheSharePercent,
    long? EstimatedCostMicros);

internal sealed record UsageBreakdownRowDto(
    string Provider,
    string Model,
    string? ProjectId,
    long EventCount,
    long SessionCount,
    long TurnCount,
    long WorkflowCount,
    long InputTokens,
    long OutputTokens,
    long TotalCount);

internal sealed record UsageProviderSummaryRowDto(
    string Provider,
    long ModelCount,
    long EventCount,
    long SessionCount,
    long TurnCount,
    long WorkflowCount,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long ReasoningTokens,
    long? EstimatedCostMicros,
    long UnpricedPercent,
    long TotalTokens,
    long RangeTotalTokens,
    long? RangeEstimatedCostMicros,
    long RangeUnpricedPercent,
    long RangeSharePercent,
    string LastModel,
    string? LastSessionId,
    string? LastProjectId,
    long? LastSeenAtMicros);

internal sealed record UsageDailyRowDto(
    string Day,
    string Provider,
    string Model,
    string? ProjectId,
    long EventCount,
    long SessionCount,
    long TurnCount,
    long WorkflowCount,
    long InputTokens,
    long OutputTokens,
    long? EstimatedCostMicros);

internal sealed record UsageDailyTotalsRowDto(
    string Day,
    long EventCount,
    long SessionCount,
    long TurnCount,
    long WorkflowCount,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long ReasoningTokens,
    long? EstimatedCostMicros,
    long TotalTokens,
    long RangeMaxTokens,
    string BestDay);

internal sealed record UsageTokenBreakdownDto(
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long ReasoningTokens,
    long TotalTokens);

internal sealed record UsageProviderDailyTotalsRowDto(
    string Day,
    string Provider,
    long EventCount,
    long SessionCount,
    long TurnCount,
    long WorkflowCount,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long ReasoningTokens,
    long? EstimatedCostMicros,
    long TotalTokens);

internal sealed record UsageCostInputRowDto(
    string Provider,
    string Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long ReasoningTokens);

internal sealed record UsageRefreshResultDto(int Indexed);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UsageEmptyArgs))]
[JsonSerializable(typeof(ReadCurrentProviderUsageArgs))]
[JsonSerializable(typeof(ProviderUsageSnapshotDto))]
[JsonSerializable(typeof(UsageHistoryQueryArgs))]
[JsonSerializable(typeof(UsageSummaryDto))]
[JsonSerializable(typeof(IReadOnlyList<UsageBreakdownRowDto>))]
[JsonSerializable(typeof(IReadOnlyList<UsageProviderSummaryRowDto>))]
[JsonSerializable(typeof(IReadOnlyList<UsageDailyRowDto>))]
[JsonSerializable(typeof(IReadOnlyList<UsageDailyTotalsRowDto>))]
[JsonSerializable(typeof(UsageTokenBreakdownDto))]
[JsonSerializable(typeof(IReadOnlyList<UsageProviderDailyTotalsRowDto>))]
[JsonSerializable(typeof(IReadOnlyList<UsageCostInputRowDto>))]
[JsonSerializable(typeof(UsageRefreshResultDto))]
internal sealed partial class UsageJson : JsonSerializerContext;
