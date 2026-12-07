using System.Runtime.InteropServices;
using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Remote.Install;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Multi-machine coordinator for built-in provider detection, onboarding provisioning, per-component install/update,
/// live <c>provider_ops</c> streaming, Tier 1/2/3 uninstallation, and automatic remote catch-up sync.
/// </summary>
internal sealed partial class ProviderProvisioningService(
    ProviderPolicyStore policyStore,
    ProviderOpsStore opsStore,
    ProviderSafetyService safety,
    LoginEnvironmentSnapshot loginEnv,
    AgentsFile? agentsFile,
    IAgentLauncher launcher,
    MachineStore profiles,
    RemoteConnections connections,
    IUpdateSource updateSource,
    RemoteReleaseFeed releaseFeed,
    BackgroundWork work,
    TimeProvider time,
    HttpClient http,
    TextWriter log,
    string home,
    string owningHome,
    Func<IReadOnlyList<string>> pinnedBundles,
    Func<string?, string, CancellationToken, Task> triggerCheckProviderAsync,
    Func<string?, IReadOnlyList<string>, CancellationToken, Task> stopSessionsAsync,
    Func<string, CancellationToken, Task<ProviderInspectUninstallReply>>? inspectRemoteHostAsync = null)
{
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, IReadOnlyList<ProviderDetectionDto>> _cachedDetections = new(StringComparer.Ordinal);
    private readonly HashSet<string> _syncingRemotes = new(StringComparer.Ordinal);

    internal async Task<ProviderCatalogDto> CatalogAsync(CancellationToken ct)
    {
        var wanted = await TryReadWantedAsync(ct);
        var local = await DetectLocalAsync(refreshEnvironment: false, wanted, targetProvider: null, ct);

        var byMachine = new Dictionary<string, IReadOnlyList<ProviderDetectionDto>>(StringComparer.Ordinal)
        {
            ["local"] = local
        };

        foreach (var (name, _) in connections.ActiveMachines())
        {
            IReadOnlyList<ProviderDetectionDto>? cached;
            lock (_cacheGate) cached = _cachedDetections.GetValueOrDefault(name);
            if (cached is not null)
                byMachine[name] = EnrichRemoteDetections(name, cached, wanted);
        }

        return BuildCatalogDto(byMachine);
    }

    internal async Task<ProviderDetectNowReply> DetectNowAsync(ProviderDetectNowArgs args, CancellationToken ct)
    {
        var wanted = await TryReadWantedAsync(ct);
        var byMachine = new Dictionary<string, IReadOnlyList<ProviderDetectionDto>>(StringComparer.Ordinal);

        if (args.Machine is null or "" or "local")
        {
            byMachine["local"] = await DetectLocalAsync(refreshEnvironment: true, wanted, args.Provider, ct);
        }

        foreach (var (name, remote) in connections.ActiveMachines())
        {
            if (args.Machine is { Length: > 0 } filter && filter != "local" && !string.Equals(filter, name, StringComparison.Ordinal))
                continue;
            byMachine[name] = await DetectRemoteAsync(name, remote, wanted, args.Provider, ct);
        }

        // Preserve any other machines in catalog snapshot.
        var fullMap = new Dictionary<string, IReadOnlyList<ProviderDetectionDto>>(byMachine, StringComparer.Ordinal);
        if (!fullMap.ContainsKey("local"))
        {
            lock (_cacheGate)
            {
                if (_cachedDetections.TryGetValue("local", out var cachedLocal))
                    fullMap["local"] = cachedLocal;
            }
            if (!fullMap.ContainsKey("local"))
                fullMap["local"] = await DetectLocalAsync(refreshEnvironment: false, wanted, null, ct);
        }

        var snapshot = args.Machine is { Length: > 0 } target && fullMap.TryGetValue(target, out var scoped)
            ? scoped
            : fullMap.Values.SelectMany(x => x).ToArray();

        return new ProviderDetectNowReply(args.Machine, BuildCatalogDto(fullMap), snapshot, snapshot);
    }

    internal async Task<ProviderProvisionReply> ProvisionAsync(ProviderProvisionArgs args, CancellationToken ct)
    {
        if (!BuiltinProviderCatalog.TryGet(args.Provider, out var recipe))
            throw new CallFailed("Unknown provider.", "bad_args");

        var wasProvisioned = policyStore.ReadProvisioned().Contains(args.Provider, StringComparer.Ordinal);
        var alreadyInAgents = agentsFile?.Any(a => a.Id == args.Provider && !a.IsCustom) == true;
        var deferProvisionCommit = args.Provisioned && !wasProvisioned && !alreadyInAgents;
        if (!deferProvisionCommit)
            policyStore.SetProvisioned(args.Provider, args.Provisioned);
        var operations = new List<ProviderProvisionOpDto>();

        if (args.Provisioned)
        {
            var updateOutdated = args.IncludeOutdatedCliUpdate ?? args.UpdateOutdated ?? false;
            var targets = args.Machines is { Count: > 0 } explicitMachines
                ? explicitMachines.Distinct(StringComparer.Ordinal).ToArray()
                : ["local", .. connections.ActiveMachines().Select(m => m.Name)];

            var wanted = await TryReadWantedAsync(ct);
            foreach (var machine in targets)
            {
                policyStore.SetHold(machine, args.Provider, false);
                var current = machine == "local"
                    ? (await DetectLocalAsync(refreshEnvironment: false, wanted, args.Provider, ct)).FirstOrDefault()
                    : (connections.ByName(machine) is { } r
                        ? (await DetectRemoteAsync(machine, r, wanted, args.Provider, ct)).FirstOrDefault()
                        : null);

                if (current is null) continue;
                var needsCli = current.CliStatus == "missing" || (updateOutdated && current.CliStatus == "outdated");
                var needsAdapter = recipe.HasExternalAdapter
                    ? (current.AdapterStatus == "missing" || (updateOutdated && current.AdapterStatus == "outdated"))
                    : current.AdapterStatus == "missing";

                if (!needsCli && !needsAdapter)
                {
                    if (deferProvisionCommit)
                    {
                        policyStore.SetProvisioned(args.Provider, true);
                        deferProvisionCommit = false;
                    }
                    await SafeTriggerCheckProviderAsync(machine == "local" ? null : machine, recipe.Id, ct);
                    continue;
                }
                var component = needsCli && needsAdapter ? "missing" : needsCli ? "cli" : "adapter";
                var op = StartMachineInstallOp(machine, recipe, component, kind: "install", forceRepair: false, updateOutdated: updateOutdated, resetCustomPath: false, targetVersion: wanted?.Clis.GetValueOrDefault(recipe.Id), commitProvisionOnSuccess: deferProvisionCommit);
                operations.Add(op);
            }
        }

        var provisioned = policyStore.ReadProvisioned();
        var policy = BuildPolicyDto(args.Provider);
        return new ProviderProvisionReply(provisioned, policy, operations);
    }

    internal async Task<ProviderInstallReply> InstallAsync(ProviderInstallArgs args, CancellationToken ct)
    {
        if (!BuiltinProviderCatalog.TryGet(args.Provider, out var recipe))
            throw new CallFailed("Unknown provider.", "bad_args");

        var machine = string.IsNullOrEmpty(args.Machine) ? "local" : args.Machine;
        if (machine != "local" && connections.ByName(machine) is null)
            throw new CallFailed($"Remote machine {machine} is disconnected.", "disconnected");

        var wasProvisioned = policyStore.ReadProvisioned().Contains(args.Provider, StringComparer.Ordinal);
        var alreadyInAgents = agentsFile?.Any(a => a.Id == args.Provider && !a.IsCustom) == true;
        var deferProvisionCommit = !wasProvisioned && !alreadyInAgents;

        policyStore.SetHold(machine, args.Provider, false);
        if (!deferProvisionCommit)
            policyStore.SetProvisioned(args.Provider, true);

        var wanted = await TryReadWantedAsync(ct);
        var kind = args.ForceRepair ? "reinstall" : args.UpdateOutdated ? "update" : "install";
        var op = StartMachineInstallOp(
            machine,
            recipe,
            string.IsNullOrEmpty(args.Component) ? "all" : args.Component,
            kind,
            args.ForceRepair,
            args.UpdateOutdated,
            args.ResetCustomPath,
            wanted?.Clis.GetValueOrDefault(recipe.Id),
            commitProvisionOnSuccess: deferProvisionCommit);

        return new ProviderInstallReply(op.OpId, Started: true, Operation: op);
    }

    internal async Task<ProviderUpdateComponentReply> UpdateComponentAsync(ProviderUpdateComponentArgs args, CancellationToken ct)
    {
        if (!BuiltinProviderCatalog.TryGet(args.Provider, out _))
            throw new CallFailed("Unknown provider.", "bad_args");

        var machine = string.IsNullOrEmpty(args.Machine) ? "local" : args.Machine;
        if (machine != "local" && connections.ByName(machine) is null)
            throw new CallFailed($"Remote machine {machine} is disconnected.", "disconnected");

        if (!await safety.IsProviderIdleAsync(machine, args.Provider, ct))
        {
            return new ProviderUpdateComponentReply(
                "",
                Started: false,
                Deferred: true,
                DeferReason: $"Waiting for active {args.Provider} sessions to finish",
                Reason: "active_sessions_running");
        }

        var reply = await InstallAsync(new ProviderInstallArgs(machine, args.Provider, args.Component, UpdateOutdated: true), ct);
        return new ProviderUpdateComponentReply(reply.OpId, reply.Started, Reason: reply.Reason);
    }

    internal ProviderCancelOpReply CancelOp(ProviderCancelOpArgs args) =>
        new(opsStore.Cancel(args.OpId));

    internal void OnRemoteCaughtUpAsync(string machineName)
    {
        lock (_cacheGate)
        {
            if (!_syncingRemotes.Add(machineName)) return;
        }
        work.Start($"sync remote providers {machineName}", async stop =>
        {
            try
            {
                var remote = connections.ByName(machineName);
                if (remote is null) return;
                var wanted = await TryReadWantedAsync(stop);
                var detected = await DetectRemoteAsync(machineName, remote, wanted, targetProvider: null, stop);

                foreach (var item in detected)
                {
                    if (!BuiltinProviderCatalog.TryGet(item.Provider, out var recipe)) continue;
                    if (!policyStore.IsProvisionedAndEnabled(item.Provider)) continue;
                    if (policyStore.HasHold(machineName, item.Provider)) continue;

                    var needsCli = item.CliStatus == "missing";
                    var needsAdapter = item.AdapterStatus == "missing";
                    if (!needsCli && !needsAdapter)
                    {
                        await SafeTriggerCheckProviderAsync(machineName, recipe.Id, stop);
                        continue;
                    }

                    var component = needsCli && needsAdapter ? "missing" : needsCli ? "cli" : "adapter";
                    StartMachineInstallOp(machineName, recipe, component, kind: "sync", forceRepair: false, updateOutdated: false, resetCustomPath: false, targetVersion: wanted?.Clis.GetValueOrDefault(recipe.Id));
                }
            }
            catch (OperationCanceledException) { }
            catch (CallFailed error) { log.WriteLine($"remote provider sync {machineName}: {error.Message}"); }
            finally
            {
                lock (_cacheGate) _syncingRemotes.Remove(machineName);
            }
        });
    }

    private ProviderProvisionOpDto StartMachineInstallOp(
        string machine,
        BuiltinProviderRecipe recipe,
        string component,
        string kind,
        bool forceRepair,
        bool updateOutdated,
        bool resetCustomPath,
        string? targetVersion,
        bool commitProvisionOnSuccess = false)
    {
        var (op, opToken) = opsStore.Start(
            machine,
            recipe.Id,
            component,
            kind,
            phase: "prepare",
            stepIndex: 1,
            stepCount: 3,
            stepText: $"Preparing {recipe.Name}…",
            percent: 5);

        work.Start($"provider op {op.OpId}", async hostStop =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(opToken, hostStop);
            var ct = linked.Token;
            var sem = opsStore.MachinePackageLock(machine);
            try
            {
                await sem.WaitAsync(ct);
                try
                {
                    RemoteLocalOpReply result;
                    if (machine == "local")
                    {
                        result = await ExecuteLocalInstallAsync(op.OpId, recipe, component, forceRepair, updateOutdated, resetCustomPath, targetVersion, ct);
                    }
                    else
                    {
                        result = await ExecuteRemoteInstallAsync(op.OpId, machine, recipe, component, forceRepair, updateOutdated, resetCustomPath, targetVersion, ct);
                    }

                    if (result.Succeeded)
                    {
                        if (commitProvisionOnSuccess)
                            policyStore.SetProvisioned(recipe.Id, true);
                        var ownership = ResolveCliOwnershipAfterSuccess(
                            policyStore.GetCliOwnership(machine, recipe.Id),
                            result.CliInstalledByAssembly,
                            result.CliPath,
                            result.CliManager);
                        policyStore.SetCliOwnership(machine, recipe.Id, ownership.InstalledByAssembly, ownership.Path, ownership.Manager);
                        var wanted = await TryReadWantedAsync(CancellationToken.None);
                        if (machine == "local")
                            await DetectLocalAsync(refreshEnvironment: false, wanted, null, CancellationToken.None);
                        else if (connections.ByName(machine) is { } r)
                            await DetectRemoteAsync(machine, r, wanted, null, CancellationToken.None);

                        await SafeTriggerCheckProviderAsync(machine == "local" ? null : machine, recipe.Id, CancellationToken.None);
                        opsStore.Update(op.OpId, current => current with
                        {
                            State = "completed",
                            Phase = "done",
                            StepIndex = current.StepCount,
                            StepText = $"{recipe.Name} is ready",
                            Percent = 100,
                            Cancellable = false
                        });
                    }
                    else if (result.ErrorCode == "cancelled")
                    {
                        opsStore.Update(op.OpId, current => current with
                        {
                            State = "cancelled",
                            Cancellable = false,
                            ErrorCode = "cancelled",
                            StepText = "Cancelled"
                        });
                    }
                    else
                    {
                        var friendly = CliErrorSanitizer.SummarizeMessage(result.ErrorDetail, $"{recipe.Name} installation failed.");
                        opsStore.Update(op.OpId, current => current with
                        {
                            State = result.ErrorCode == "external_managed" ? "blocked" : "failed",
                            Cancellable = false,
                            ErrorCode = result.ErrorCode ?? "install_failed",
                            ErrorDetail = friendly,
                            RecoveryAction = result.RecoveryAction ?? "retry",
                            PrereqCommand = result.PrereqCommand,
                            StepText = friendly
                        });
                    }
                }
                finally
                {
                    sem.Release();
                }
            }
            catch (OperationCanceledException)
            {
                opsStore.Update(op.OpId, current => current.State == "cancelled"
                    ? current
                    : current with { State = "cancelled", Cancellable = false, ErrorCode = "cancelled", StepText = "Cancelled" });
            }
            catch (Exception ex) when (ex is CallFailed or IOException)
            {
                var code = ex is CallFailed cf ? cf.Reason ?? "install_failed" : "install_failed";
                var friendly = CliErrorSanitizer.SummarizeMessage(ex.Message, $"{recipe.Name} installation failed.");
                opsStore.Update(op.OpId, current => current with
                {
                    State = "failed",
                    Cancellable = false,
                    ErrorCode = code,
                    ErrorDetail = friendly,
                    RecoveryAction = "retry",
                    StepText = friendly
                });
            }
        });

        return op;
    }

    private async Task<RemoteLocalOpReply> ExecuteLocalInstallAsync(
        string opId,
        BuiltinProviderRecipe recipe,
        string component,
        bool forceRepair,
        bool updateOutdated,
        bool resetCustomPath,
        string? targetVersion,
        CancellationToken ct)
    {
        if (agentsFile is null)
            return new(false, ErrorCode: "configuration_unavailable", ErrorDetail: "Agents file is not configurable in this mode.");

        var executor = new ProviderInstallerExecutor(
            loginEnv, agentsFile, launcher, home, owningHome, http, time, pinnedBundles,
            () => policyStore.ReadEffectiveProvisionedCsvForMachine("local"), releaseFeed, policyStore: policyStore);

        var outcome = await executor.InstallAsync(
            recipe,
            "local",
            component,
            forceRepair,
            updateOutdated,
            resetCustomPath,
            adapterTagOverride: null,
            adapterManifestShaOverride: null,
            targetVersionOverride: targetVersion,
            wantProvidersOverride: policyStore.ReadEffectiveProvisionedCsvForMachine("local"),
            sample => opsStore.Update(opId, cur => cur with
            {
                State = sample.State,
                Phase = sample.Phase,
                StepIndex = sample.StepIndex,
                StepCount = sample.StepCount,
                StepText = sample.StepText,
                Percent = sample.Percent,
                BytesDownloaded = sample.BytesDownloaded,
                BytesTotal = sample.BytesTotal,
                Cancellable = sample.Cancellable
            }),
            ct);

        return new(outcome.Succeeded, outcome.CliInstalledByAssembly, outcome.CliPath, outcome.CliManager, agentsFile.Revision,
            outcome.ErrorCode, outcome.ErrorDetail, outcome.RecoveryAction, outcome.PrereqCommand);
    }

    internal static CliOwnershipRecord ResolveCliOwnershipAfterSuccess(
        CliOwnershipRecord? existing,
        bool cliInstalledByAssembly,
        string? cliPath,
        string? cliManager)
    {
        var preserveOwned = existing is { InstalledByAssembly: true } &&
                            !string.IsNullOrEmpty(cliPath) &&
                            LocalProviderDetector.EvaluateCliOwnership(existing, "installed", cliPath, cliManager) == true;
        return new CliOwnershipRecord(
            cliInstalledByAssembly || preserveOwned,
            cliPath ?? existing?.Path,
            cliManager ?? existing?.Manager);
    }

    private async Task<RemoteLocalOpReply> ExecuteRemoteInstallAsync(
        string opId,
        string machineName,
        BuiltinProviderRecipe recipe,
        string component,
        bool forceRepair,
        bool updateOutdated,
        bool resetCustomPath,
        string? targetVersion,
        CancellationToken ct)
    {
        var remote = connections.ByName(machineName);
        if (remote is null)
            return new(false, ErrorCode: "disconnected", ErrorDetail: $"{machineName} is disconnected.");

        opsStore.Update(opId, cur => cur with
        {
            State = "running",
            Phase = "remote",
            StepIndex = 2,
            StepCount = 3,
            StepText = $"Installing {recipe.Name} on {machineName}…",
            Percent = 40
        });

        string? tag = null;
        string? manifestSha = null;
        if (recipe.HasExternalAdapter && component != "cli")
        {
            try
            {
                var adapters = await releaseFeed.AdaptersForAsync("linux-x64", ct);
                tag = adapters.Tag;
                manifestSha = adapters.ManifestSha256;
            }
            catch (CallFailed) { }
        }

        var args = new RemoteLocalInstallArgs(
            recipe.Id,
            component,
            forceRepair,
            updateOutdated,
            resetCustomPath,
            tag,
            manifestSha,
            targetVersion,
            policyStore.ReadEffectiveProvisionedCsvForMachine(machineName));

        try
        {
            var reply = await RemoteProviderOpClient.RunInstallAsync(
                remote,
                args,
                status => opsStore.Update(opId, cur => cur with
                {
                    State = status.State is "queued" ? "running" : status.State,
                    Phase = status.Phase ?? cur.Phase,
                    StepIndex = status.StepIndex ?? cur.StepIndex,
                    StepCount = status.StepCount ?? cur.StepCount,
                    StepText = status.StepText ?? cur.StepText,
                    Percent = status.Percent ?? cur.Percent,
                    BytesDownloaded = status.BytesDownloaded ?? cur.BytesDownloaded,
                    BytesTotal = status.BytesTotal ?? cur.BytesTotal
                }),
                ct);
            if (reply.Succeeded)
                connections.RefreshCliLocator(machineName);
            return reply;
        }
        catch (CallFailed error) when (error.Reason == "not_found")
        {
            return new(false, ErrorCode: "backend_update_required",
                ErrorDetail: $"{machineName} is running an older backend. Update {machineName}'s backend first.",
                RecoveryAction: "update_backend");
        }
        catch (CallFailed error)
        {
            return new(false, ErrorCode: error.Reason ?? "install_failed", ErrorDetail: error.Message, RecoveryAction: "retry");
        }
    }
}
