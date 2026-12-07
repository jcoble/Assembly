using System.Text.Json;
using Assembly.Application.Common.Calls;

namespace Assembly.Infrastructure.Updates.Providers;

internal sealed partial class ProviderProvisioningService
{
    internal async Task<ProviderInspectUninstallReply> InspectUninstallAsync(ProviderInspectUninstallArgs args, CancellationToken ct)
    {
        if (args.Scope == "remote_host")
        {
            var hostName = args.Machine ?? throw new CallFailed("Machine name is required.", "bad_args");
            if (inspectRemoteHostAsync is null)
                throw new CallFailed("Remote host uninstall is unavailable.", "unavailable");
            return await inspectRemoteHostAsync(hostName, ct);
        }

        var providerId = args.Provider ?? throw new CallFailed("Provider id is required.", "bad_args");
        if (!BuiltinProviderCatalog.TryGet(providerId, out var recipe))
            throw new CallFailed("Unknown provider.", "bad_args");

        var targets = ResolveUninstallMachines(args.Scope, args.Machine, ct);
        var blockers = new List<ActiveSessionBlockRef>();
        var affected = new List<ProviderUninstallMachineImpactDto>();
        var offline = new List<string>();
        var preserved = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.Combine(home, "assembly.db"),
            recipe.KeptConfigNote
        };
        var optionalWipe = new HashSet<string>(StringComparer.Ordinal);
        var anyOwned = false;
        string? cliManager = null;
        string? cliPath = null;

        foreach (var machine in targets)
        {
            blockers.AddRange(safety.FindProviderBlockers(machine, providerId, ct));
            if (machine == "local")
            {
                var localDet = (await DetectLocalAsync(refreshEnvironment: false, wanted: null, providerId, ct))[0];
                var owned = localDet.CliInstalledByAssembly ?? false;
                anyOwned |= owned;
                cliManager ??= localDet.Manager;
                cliPath ??= localDet.CliPath;
                var hasShared = agentsFile?.Any(a => a.Id != recipe.Id && !a.IsCustom &&
                    BuiltinProviderCatalog.TryGet(a.Id, out var other) && other.HasExternalAdapter) ?? false;

                affected.Add(new(
                    "local",
                    MachineLabel.Local(),
                    true,
                    localDet.CliStatus != "missing",
                    recipe.HasExternalAdapter ? localDet.AdapterStatus is "installed" or "outdated" : localDet.CliStatus != "missing",
                    owned,
                    localDet.Manager,
                    localDet.CliPath,
                    hasShared));

                foreach (var p in recipe.SafeOptionalWipeFiles.Select(f => BuiltinProviderCatalog.ExpandUserPath(f, owningHome)).Where(File.Exists))
                    optionalWipe.Add(p);
                continue;
            }

            var remote = connections.ByName(machine);
            if (remote is null)
            {
                offline.Add(machine);
                affected.Add(new(machine, machine, false, false, false, false, null, null, false));
                continue;
            }

            try
            {
                var payload = JsonSerializer.SerializeToElement(
                    new ProviderInspectUninstallArgs("provider_machine", "local", providerId, args.Component),
                    ProviderOpsJson.Default.ProviderInspectUninstallArgs);
                var raw = await remote.CallFeatureAsync("providers", "inspectLocalUninstall", payload, ct);
                var remoteReply = raw.Deserialize(ProviderOpsJson.Default.ProviderInspectUninstallReply);
                if (remoteReply is not null)
                {
                    blockers.AddRange(remoteReply.BlockingSessions.Where(b => blockers.All(x => x.SessionId != b.SessionId)));
                    foreach (var m in remoteReply.AffectedMachines)
                    {
                        var mapped = m with { Machine = machine, Label = machine };
                        affected.Add(mapped);
                        anyOwned |= mapped.CliInstalledByAssembly;
                        cliManager ??= mapped.CliManager;
                        cliPath ??= mapped.CliPath;
                    }
                    foreach (var p in remoteReply.PreservedPaths) preserved.Add(p);
                    foreach (var w in remoteReply.OptionalWipePaths) optionalWipe.Add($"{machine}:{w}");
                }
            }
            catch (CallFailed error) when (error.Reason == "not_found")
            {
                var detected = (await DetectRemoteAsync(machine, remote, null, providerId, ct)).FirstOrDefault();
                affected.Add(new(machine, machine, true, detected?.CliStatus != "missing",
                    detected?.AdapterStatus is "installed" or "outdated", detected?.CliInstalledByAssembly ?? false,
                    detected?.Manager, detected?.CliPath, false));
            }
            catch (CallFailed)
            {
                offline.Add(machine);
                affected.Add(new(machine, machine, false, false, false, false, null, null, false));
            }
        }

        return new ProviderInspectUninstallReply(
            CanProceedSafely: blockers.Count == 0,
            BlockingSessions: blockers,
            OpenTerminalsCount: 0,
            AffectedMachines: affected,
            OfflineMachines: offline,
            PreservedPaths: [.. preserved],
            OptionalWipePaths: [.. optionalWipe],
            CliInstalledByAssembly: anyOwned,
            CliManager: cliManager,
            CliPath: cliPath,
            HasExternalAdapter: recipe.HasExternalAdapter,
            KeptConfigNote: recipe.KeptConfigNote,
            ShellCommandName: recipe.CliBinaryName);
    }

    internal async Task<ProviderUninstallReply> UninstallAsync(ProviderUninstallArgs args, CancellationToken ct)
    {
        if (!BuiltinProviderCatalog.TryGet(args.Provider, out var recipe))
            throw new CallFailed("Unknown provider.", "bad_args");

        var targets = ResolveUninstallMachines(args.Scope, args.Machine, ct);
        var allBlockers = new List<ActiveSessionBlockRef>();
        foreach (var machine in targets)
            allBlockers.AddRange(safety.FindProviderBlockers(machine, recipe.Id, ct));

        if (allBlockers.Count > 0 && !args.StopActiveSessions)
            throw new CallFailed($"Active sessions are using {recipe.Name}.", "active_sessions_running");

        if (args.StopActiveSessions && allBlockers.Count > 0)
        {
            foreach (var group in allBlockers.Where(b => b.Kind is "turn" or "helper").GroupBy(b => b.Machine ?? "local", StringComparer.Ordinal))
            {
                var sessionIds = group.Select(b => b.SessionId).Distinct(StringComparer.Ordinal).ToArray();
                await stopSessionsAsync(group.Key == "local" ? null : group.Key, sessionIds, ct);
            }
        }

        var offlineMarkedDisabled = new List<string>();
        var component = args.Component ?? "all";
        var wasProvisioned = policyStore.ReadProvisioned().Contains(recipe.Id, StringComparer.Ordinal);
        var wasDisabled = policyStore.IsDisabled(recipe.Id);
        var holdMachine = args.Scope is "provider_machine" or "component"
            ? (string.IsNullOrEmpty(args.Machine) ? "local" : args.Machine)
            : null;
        bool? wasHeld = holdMachine is not null ? policyStore.HasHold(holdMachine, recipe.Id) : null;

        // Disable global provisioning BEFORE disconnecting / acting on online hosts so offline machines don't re-sync later.
        if (args.Scope == "provider_all")
        {
            policyStore.SetProvisioned(recipe.Id, false);
            foreach (var machine in targets.Where(m => m != "local" && connections.ByName(m) is null))
                offlineMarkedDisabled.Add(machine);
        }
        else if (holdMachine is not null)
        {
            policyStore.SetHold(holdMachine, recipe.Id, true);
        }

        var operations = new List<ProviderProvisionOpDto>();
        var succeededMachines = new List<string>();
        try
        {
            foreach (var machine in targets)
            {
                if (machine != "local" && connections.ByName(machine) is null) continue;

                var (op, opToken) = opsStore.Start(machine, recipe.Id, component, "uninstall", "uninstall", 1, 1, $"Uninstalling {recipe.Name}…", 50, cancellable: false);
                var sem = opsStore.MachinePackageLock(machine);
                var lockAcquired = false;
                try
                {
                    await sem.WaitAsync(ct);
                    lockAcquired = true;
                    var ownedByAssembly = policyStore.GetCliOwnership(machine, recipe.Id)?.InstalledByAssembly ?? false;
                    if (machine == "local")
                    {
                        if (agentsFile is not null)
                        {
                            var uninstaller = new ProviderUninstaller(loginEnv, agentsFile, launcher, home, owningHome, time, pinnedBundles);
                            var res = await uninstaller.UninstallAsync(recipe, "local", component, ownedByAssembly, args.RemovePreexistingCli, args.WipeConfigAndAuth, ct);
                            if (!res.Succeeded)
                                throw new CallFailed(res.ErrorDetail ?? "Uninstall failed.", res.ErrorCode ?? "uninstall_failed");
                        }
                        if (component != "adapter") policyStore.ClearCliOwnership("local", recipe.Id);
                        await DetectLocalAsync(refreshEnvironment: false, wanted: null, recipe.Id, ct);
                        await SafeTriggerCheckProviderAsync(null, recipe.Id, CancellationToken.None);
                    }
                    else if (connections.ByName(machine) is { } remote)
                    {
                        var payload = JsonSerializer.SerializeToElement(
                            new RemoteLocalUninstallArgs(recipe.Id, component, args.RemovePreexistingCli, args.WipeConfigAndAuth, ownedByAssembly),
                            ProviderOpsJson.Default.RemoteLocalUninstallArgs);
                        var raw = await remote.CallFeatureAsync("providers", "runUninstallOp", payload, ct);
                        var reply = raw.Deserialize(ProviderOpsJson.Default.RemoteLocalOpReply);
                        if (reply is { Succeeded: false })
                            throw new CallFailed(reply.ErrorDetail ?? "Remote uninstall failed.", reply.ErrorCode ?? "uninstall_failed");
                        connections.RefreshCliLocator(machine);
                        if (component != "adapter") policyStore.ClearCliOwnership(machine, recipe.Id);
                        await DetectRemoteAsync(machine, remote, null, recipe.Id, ct);
                        await SafeTriggerCheckProviderAsync(machine, recipe.Id, CancellationToken.None);
                    }

                    succeededMachines.Add(machine);
                    opsStore.Update(op.OpId, cur => cur with { State = "completed", StepText = $"{recipe.Name} uninstalled", Percent = 100 });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    opsStore.Update(op.OpId, cur => cur with { State = "cancelled", ErrorCode = "cancelled", ErrorDetail = "Cancelled", StepText = "Cancelled" });
                    throw;
                }
                catch (CallFailed error)
                {
                    var friendly = CliErrorSanitizer.SummarizeMessage(error.Message, $"Couldn't uninstall {recipe.Name}.");
                    opsStore.Update(op.OpId, cur => cur with { State = "failed", ErrorCode = error.Reason ?? "uninstall_failed", ErrorDetail = friendly, StepText = friendly });
                    throw new CallFailed(friendly, error.Reason);
                }
                catch (Exception ex)
                {
                    var friendly = CliErrorSanitizer.SummarizeMessage(ex.Message, $"Couldn't uninstall {recipe.Name}.");
                    opsStore.Update(op.OpId, cur => cur with { State = "failed", ErrorCode = "uninstall_failed", ErrorDetail = friendly, StepText = friendly });
                    throw;
                }
                finally
                {
                    if (lockAcquired) sem.Release();
                    _ = opToken;
                }
                if (opsStore.Get(op.OpId) is { } finalOp) operations.Add(finalOp);
            }
        }
        catch
        {
            RollbackUninstallPolicy(recipe.Id, args.Scope, wasProvisioned, wasDisabled, holdMachine, wasHeld, succeededMachines);
            throw;
        }

        return new ProviderUninstallReply(operations, offlineMarkedDisabled, offlineMarkedDisabled, Uninstalled: true);
    }

    private void RollbackUninstallPolicy(
        string providerId,
        string scope,
        bool wasProvisioned,
        bool wasDisabled,
        string? holdMachine,
        bool? wasHeld,
        IReadOnlyList<string> succeededMachines)
    {
        if (scope == "provider_all")
        {
            if (wasProvisioned)
            {
                policyStore.SetProvisioned(providerId, true);
                if (wasDisabled)
                    policyStore.SetDisabled(providerId, true);
                foreach (var machine in succeededMachines)
                    policyStore.SetHold(machine, providerId, true);
            }
        }
        else if (holdMachine is not null && wasHeld == false && succeededMachines.Count == 0)
        {
            policyStore.SetHold(holdMachine, providerId, false);
        }
    }

    private string[] ResolveUninstallMachines(string scope, string? machine, CancellationToken ct) => scope switch
    {
        "provider_all" => ["local", .. profiles.All(ct).Select(p => p.Name)],
        _ => [string.IsNullOrEmpty(machine) ? "local" : machine]
    };
}
