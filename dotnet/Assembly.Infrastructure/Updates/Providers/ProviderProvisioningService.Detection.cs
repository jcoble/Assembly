using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Updates.Providers;

internal sealed partial class ProviderProvisioningService
{
    private async Task<IReadOnlyList<ProviderDetectionDto>> DetectLocalAsync(
        bool refreshEnvironment,
        UpdateWanted? wanted,
        string? targetProvider,
        CancellationToken ct)
    {
        var detector = new LocalProviderDetector(loginEnv, agentsFile, launcher, home, owningHome, time, policyStore);
        var detected = await detector.DetectAllAsync("local", refreshEnvironment, wanted?.Clis, wanted?.Adapters, targetProvider, ct);
        lock (_cacheGate)
        {
            if (string.IsNullOrEmpty(targetProvider))
                _cachedDetections["local"] = detected;
            else
                _cachedDetections["local"] = MergeTargetDetection(_cachedDetections.GetValueOrDefault("local"), detected);
        }
        return detected;
    }

    private async Task<IReadOnlyList<ProviderDetectionDto>> DetectRemoteAsync(
        string machineName,
        RemoteMachine remote,
        UpdateWanted? wanted,
        string? targetProvider,
        CancellationToken ct)
    {
        IReadOnlyList<ProviderDetectionDto> detected;
        try
        {
            var payload = JsonSerializer.SerializeToElement(new ProviderDetectNowArgs(Machine: null, Provider: targetProvider), ProviderOpsJson.Default.ProviderDetectNowArgs);
            var raw = await remote.CallFeatureAsync("providers", "detectLocal", payload, ct);
            detected = raw.Deserialize(ProviderOpsJson.Default.IReadOnlyListProviderDetectionDto) ?? [];
        }
        catch (CallFailed error) when (error.Reason == "not_found")
        {
            detected = await FallbackDetectRemoteAsync(machineName, remote, targetProvider, ct);
        }
        catch (Exception ex) when (ex is CallFailed or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            lock (_cacheGate)
                return _cachedDetections.GetValueOrDefault(machineName) ?? [];
        }

        var enriched = EnrichRemoteDetections(machineName, detected, wanted);
        lock (_cacheGate)
        {
            if (string.IsNullOrEmpty(targetProvider))
                _cachedDetections[machineName] = enriched;
            else
                _cachedDetections[machineName] = MergeTargetDetection(_cachedDetections.GetValueOrDefault(machineName), enriched);
        }
        return enriched;
    }

    private async Task<IReadOnlyList<ProviderDetectionDto>> FallbackDetectRemoteAsync(
        string machineName,
        RemoteMachine remote,
        string? targetProvider,
        CancellationToken ct)
    {
        InstalledTools? tools = null;
        try { tools = await remote.InstalledToolsAsync(ct); }
        catch (Exception ex) when (ex is CallFailed or IOException) { }

        return
        [
            .. BuiltinProviderCatalog.Ordered
                .Where(r => string.IsNullOrEmpty(targetProvider) || r.Id == targetProvider)
                .Select(r =>
                {
                    var cli = tools?.Clis.FirstOrDefault(c => string.Equals(c.Family, r.Id, StringComparison.Ordinal));
                    var adapterVer = r.ShortAdapterName is { } k ? tools?.Adapters.GetValueOrDefault(k) : null;
                    return new ProviderDetectionDto(
                        Machine: machineName,
                        Provider: r.Id,
                        CliStatus: cli?.Version is not null ? "installed" : "missing",
                        CliVersion: cli?.Version,
                        LatestVersion: null,
                        CliPath: null,
                        Manager: cli?.Manager,
                        CliInstalledByAssembly: null,
                        AdapterStatus: !r.HasExternalAdapter ? "builtin" : adapterVer is not null ? "installed" : "missing",
                        AdapterVersion: adapterVer,
                        LatestAdapterVersion: null,
                        NodeStatus: null,
                        EstimatedDownloadMb: r.EstimatedDownloadMb);
                })
        ];
    }

    private IReadOnlyList<ProviderDetectionDto> EnrichRemoteDetections(
        string machineName,
        IReadOnlyList<ProviderDetectionDto> items,
        UpdateWanted? wanted) =>
        [
            .. items.Select(d =>
            {
                var ownership = policyStore.GetCliOwnership(machineName, d.Provider);
                var latestCli = wanted?.Clis.GetValueOrDefault(d.Provider) ?? d.LatestVersion;
                var latestAdapter = BuiltinProviderCatalog.TryGet(d.Provider, out var r) && r.ShortAdapterName is { } k
                    ? wanted?.Adapters.GetValueOrDefault(k) ?? d.LatestAdapterVersion
                    : d.LatestAdapterVersion;
                var cliStatus = d.CliStatus != "missing" && d.CliVersion is not null && latestCli is not null &&
                                CliVersion.Compare(d.CliVersion, latestCli) == "update_available"
                    ? "outdated"
                    : d.CliStatus;
                var adapterStatus = d.AdapterStatus is "installed" or "outdated" && d.AdapterVersion is not null && latestAdapter is not null &&
                                    CliVersion.IsStable(d.AdapterVersion) &&
                                    CliVersion.Compare(d.AdapterVersion, latestAdapter) == "update_available"
                    ? "outdated"
                    : d.AdapterStatus;
                return d with
                {
                    Machine = machineName,
                    LatestVersion = latestCli,
                    LatestAdapterVersion = latestAdapter,
                    CliStatus = cliStatus,
                    AdapterStatus = adapterStatus,
                    CliInstalledByAssembly = LocalProviderDetector.EvaluateCliOwnership(ownership, cliStatus, d.CliPath, d.Manager)
                        ?? d.CliInstalledByAssembly,
                    PausedSync = policyStore.HasHold(machineName, d.Provider)
                };
            })
        ];

    private ProviderCatalogDto BuildCatalogDto(IReadOnlyDictionary<string, IReadOnlyList<ProviderDetectionDto>> byMachine)
    {
        var os = OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "other";
        var recipes = BuiltinProviderCatalog.Ordered
            .Select(r => new ProviderCatalogRecipeDto(
                r.Id, r.Name, r.Icon, r.HasExternalAdapter, r.AdapterKind, r.AdapterName,
                r.CliBinaryName, r.SupportsProxy, r.EstimatedDownloadMb, r.InstallSummary,
                r.KeptConfigNote, r.LaunchArgs, r.SortOrder))
            .ToArray();
        var policies = BuiltinProviderCatalog.Ordered
            .Select(r => BuildPolicyDto(r.Id))
            .ToArray();
        return new ProviderCatalogDto(
            os,
            MachineLabel.Local(),
            policyStore.ReadProvisioned(),
            policyStore.ReadDisabled(),
            policyStore.ReadMachineHolds(),
            policyStore.AutoUpdateTools(),
            policyStore.AutoDownloadUpdates(),
            recipes,
            policies,
            byMachine.Values.SelectMany(x => x).ToArray(),
            byMachine);
    }

    private ProviderPolicyDto BuildPolicyDto(string providerId)
    {
        var holds = policyStore.ReadMachineHolds()
            .Where(pair => pair.Value.Contains(providerId, StringComparer.Ordinal))
            .Select(pair => pair.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return new ProviderPolicyDto(
            providerId,
            policyStore.ReadProvisioned().Contains(providerId, StringComparer.Ordinal),
            !policyStore.IsDisabled(providerId),
            AutoSyncRemotes: true,
            holds,
            holds);
    }

    private async Task<UpdateWanted?> TryReadWantedAsync(CancellationToken ct)
    {
        try
        {
            using var shortCts = new CancellationTokenSource(TimeSpan.FromSeconds(4), time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, shortCts.Token);
            return await updateSource.WantedAsync(linked.Token, fresh: false);
        }
        catch (Exception ex) when (ex is CallFailed or OperationCanceledException or IOException or HttpRequestException)
        {
            return null;
        }
    }

    private async Task SafeTriggerCheckProviderAsync(string? machine, string provider, CancellationToken ct)
    {
        try { await triggerCheckProviderAsync(machine, provider, ct); }
        catch (Exception ex) when (ex is CallFailed or OperationCanceledException or IOException)
        { log.WriteLine($"check_provider after install ({machine ?? "local"}/{provider}): {ex.Message}"); }
    }

    private static IReadOnlyList<ProviderDetectionDto> MergeTargetDetection(
        IReadOnlyList<ProviderDetectionDto>? existing,
        IReadOnlyList<ProviderDetectionDto> updates)
    {
        if (existing is null or { Count: 0 }) return updates;
        var map = updates.ToDictionary(d => d.Provider, StringComparer.Ordinal);
        return [.. existing.Select(d => map.GetValueOrDefault(d.Provider, d))
            .Concat(updates.Where(u => existing.All(e => e.Provider != u.Provider)))];
    }
}
