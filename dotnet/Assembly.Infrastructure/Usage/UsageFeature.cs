using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;

namespace Assembly.Infrastructure.Usage;

/// <summary>
/// Owner-only Usage Analytics &amp; Provider Quota (<c>usage/*</c>) feature:
/// live current quota windows across configured providers, plus SQL-backed historical usage rollups
/// over <c>engine_usage</c> and incrementally indexed local provider transcripts.
/// </summary>
internal sealed class UsageFeature : IFeature, IDisposable
{
    internal const string FeatureName = "usage";

    private readonly UsageHistoryStore _store;
    private readonly UsageHistoryIndexer _indexer;
    private readonly ProviderQuotaService _quotas;

    public UsageFeature(
        IAppDatabase db,
        HttpClient http,
        Func<IReadOnlyList<AgentDescriptor>> agents,
        TimeProvider time,
        string? userHome = null,
        Func<string, string?>? env = null)
    {
        _store = new UsageHistoryStore(db);
        _indexer = new UsageHistoryIndexer(_store, time, userHome);
        _quotas = new ProviderQuotaService(http, agents, time, userHome, env);
    }

    public void Register(ICallRegistry calls)
    {
        calls.Read(FeatureName, "readCurrentProviderUsage", UsageJson.Default.ReadCurrentProviderUsageArgs, UsageJson.Default.ProviderUsageSnapshotDto, ReadCurrentProviderUsageAsync);
        calls.Read(FeatureName, "readSummary", UsageJson.Default.UsageHistoryQueryArgs, UsageJson.Default.UsageSummaryDto, ReadSummaryAsync);
        calls.Read(FeatureName, "readBreakdown", UsageJson.Default.UsageHistoryQueryArgs, UsageJson.Default.IReadOnlyListUsageBreakdownRowDto, ReadBreakdownAsync);
        calls.Read(FeatureName, "readProviderSummary", UsageJson.Default.UsageHistoryQueryArgs, UsageJson.Default.IReadOnlyListUsageProviderSummaryRowDto, ReadProviderSummaryAsync);
        calls.Read(FeatureName, "readDaily", UsageJson.Default.UsageHistoryQueryArgs, UsageJson.Default.IReadOnlyListUsageDailyRowDto, ReadDailyAsync);
        calls.Read(FeatureName, "readDailyTotals", UsageJson.Default.UsageHistoryQueryArgs, UsageJson.Default.IReadOnlyListUsageDailyTotalsRowDto, ReadDailyTotalsAsync);
        calls.Read(FeatureName, "readTokenBreakdown", UsageJson.Default.UsageHistoryQueryArgs, UsageJson.Default.UsageTokenBreakdownDto, ReadTokenBreakdownAsync);
        calls.Read(FeatureName, "readProviderDailyTotals", UsageJson.Default.UsageHistoryQueryArgs, UsageJson.Default.IReadOnlyListUsageProviderDailyTotalsRowDto, ReadProviderDailyTotalsAsync);
        calls.Read(FeatureName, "readCostInputs", UsageJson.Default.UsageHistoryQueryArgs, UsageJson.Default.IReadOnlyListUsageCostInputRowDto, ReadCostInputsAsync);
        calls.Write(FeatureName, "refreshHistory", UsageJson.Default.UsageEmptyArgs, UsageJson.Default.UsageRefreshResultDto, RefreshHistoryAsync);
    }

    internal async Task<ProviderUsageSnapshotDto> ReadCurrentProviderUsageAsync(
        ReadCurrentProviderUsageArgs args,
        CallContext call)
    {
        RequireOwner(call);
        return await _quotas.ReadCurrentAsync(args.Provider, args.InstanceId, call.Cancellation);
    }

    internal Task<UsageSummaryDto> ReadSummaryAsync(UsageHistoryQueryArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(_store.ReadSummary(args, call.Cancellation));
    }

    internal Task<IReadOnlyList<UsageBreakdownRowDto>> ReadBreakdownAsync(UsageHistoryQueryArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(_store.ReadBreakdown(args, call.Cancellation));
    }

    internal Task<IReadOnlyList<UsageProviderSummaryRowDto>> ReadProviderSummaryAsync(UsageHistoryQueryArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(_store.ReadProviderSummary(args, call.Cancellation));
    }

    internal Task<IReadOnlyList<UsageDailyRowDto>> ReadDailyAsync(UsageHistoryQueryArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(_store.ReadDaily(args, call.Cancellation));
    }

    internal Task<IReadOnlyList<UsageDailyTotalsRowDto>> ReadDailyTotalsAsync(UsageHistoryQueryArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(_store.ReadDailyTotals(args, call.Cancellation));
    }

    internal Task<UsageTokenBreakdownDto> ReadTokenBreakdownAsync(UsageHistoryQueryArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(_store.ReadTokenBreakdown(args, call.Cancellation));
    }

    internal Task<IReadOnlyList<UsageProviderDailyTotalsRowDto>> ReadProviderDailyTotalsAsync(UsageHistoryQueryArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(_store.ReadProviderDailyTotals(args, call.Cancellation));
    }

    internal Task<IReadOnlyList<UsageCostInputRowDto>> ReadCostInputsAsync(UsageHistoryQueryArgs args, CallContext call)
    {
        RequireOwner(call);
        return Task.FromResult(_store.ReadCostInputs(args, call.Cancellation));
    }

    internal async Task<Func<IWriteScope, UsageRefreshResultDto>> RefreshHistoryAsync(
        UsageEmptyArgs _,
        CallContext call)
    {
        RequireOwner(call);
        var updates = await _indexer.CollectUpdatesAsync(call.Cancellation);
        return scope => new UsageRefreshResultDto(UsageHistoryIndexer.ApplyUpdates(scope, updates));
    }

    private static void RequireOwner(CallContext call)
    {
        if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
        call.Cancellation.ThrowIfCancellationRequested();
        call.Closed.ThrowIfCancellationRequested();
    }

    public void Dispose() => _quotas.Dispose();
}
