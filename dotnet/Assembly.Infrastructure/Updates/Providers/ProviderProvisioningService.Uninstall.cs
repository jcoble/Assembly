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
                        var mapped = EnrichRemoteImpactOwnership(machine, providerId, m);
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
                var rawImpact = new ProviderUninstallMachineImpactDto(machine, machine, true, detected?.CliStatus != "missing",
                    detected?.AdapterStatus is "installed" or "outdated", detected?.CliInstalledByAssembly ?? false,
                    detected?.Manager, detected?.CliPath, false);
                var mapped = EnrichRemoteImpactOwnership(machine, providerId, rawImpact);
                affected.Add(mapped);
                anyOwned |= mapped.CliInstalledByAssembly;
                cliManager ??= mapped.CliManager;
                cliPath ??= mapped.CliPath;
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

        var nonSessionBlockers = allBlockers.Where(b => b.Kind is not ("turn" or "helper")).ToList();
        if (nonSessionBlockers.Count > 0)
            throw new CallFailed(BuildNonSessionBlockerMessage(recipe.Name, nonSessionBlockers), "provider_busy");

        if (allBlockers.Count > 0 && !args.StopActiveSessions)
            throw new CallFailed($"Active sessions are using {recipe.Name}.", "active_sessions_running");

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

        var onlineTargets = new List<(string Machine, ProviderProvisionOpDto Op, CancellationToken Token)>();
        foreach (var machine in targets)
        {
            if (machine != "local" && connections.ByName(machine) is null) continue;
            var (op, opToken) = opsStore.Start(machine, recipe.Id, component, "uninstall", "uninstall", 1, 1,
                $"Uninstalling {recipe.Name}…", 20, cancellable: true);
            onlineTargets.Add((machine, op, opToken));
        }

        if (onlineTargets.Count > 0)
        {
            work.Start($"provider uninstall {recipe.Id}", async hostStop =>
            {
                var succeededMachines = new List<string>();
                var failed = false;
                string? failureCode = null;
                string? failureDetail = null;

                for (var index = 0; index < onlineTargets.Count; index++)
                {
                    var (machine, op, opToken) = onlineTargets[index];
                    if (failed)
                    {
                        var remainingState = failureCode == "cancelled" ? "cancelled" : "failed";
                        opsStore.Update(op.OpId, cur => cur with
                        {
                            State = remainingState,
                            Cancellable = false,
                            ErrorCode = failureCode ?? "uninstall_failed",
                            ErrorDetail = failureDetail ?? $"Couldn't uninstall {recipe.Name}.",
                            StepText = failureDetail ?? "Cancelled"
                        });
                        continue;
                    }

                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(opToken, hostStop);
                    var opCt = linked.Token;
                    var sem = opsStore.MachinePackageLock(machine);
                    var lockAcquired = false;
                    try
                    {
                        await sem.WaitAsync(opCt);
                        lockAcquired = true;
                        opCt.ThrowIfCancellationRequested();
                        opsStore.Update(op.OpId, cur => cur with { State = "running", Percent = 50 });

                        var storedOwnership = policyStore.GetCliOwnership(machine, recipe.Id);
                        var ownedByAssembly = storedOwnership?.InstalledByAssembly ?? false;
                        if (machine == "local")
                        {
                            var localBlockers = safety.FindProviderBlockers("local", recipe.Id, opCt)
                                .Where(b => !string.Equals(b.SessionId, op.OpId, StringComparison.Ordinal))
                                .ToList();
                            var localNonSession = localBlockers.Where(b => b.Kind is not ("turn" or "helper")).ToList();
                            if (localNonSession.Count > 0)
                                throw new CallFailed(BuildNonSessionBlockerMessage(recipe.Name, localNonSession), "provider_busy");
                            if (localBlockers.Count > 0)
                            {
                                if (!args.StopActiveSessions)
                                    throw new CallFailed($"Active sessions are using {recipe.Name}.", "active_sessions_running");
                                var localSids = localBlockers.Select(b => b.SessionId).Distinct(StringComparer.Ordinal).ToArray();
                                await stopSessionsAsync(null, localSids, opCt);
                                var remainingLocal = safety.FindProviderBlockers("local", recipe.Id, opCt)
                                    .Where(b => !string.Equals(b.SessionId, op.OpId, StringComparison.Ordinal))
                                    .ToList();
                                var remainingNonSession = remainingLocal.Where(b => b.Kind is not ("turn" or "helper")).ToList();
                                if (remainingNonSession.Count > 0)
                                    throw new CallFailed(BuildNonSessionBlockerMessage(recipe.Name, remainingNonSession), "provider_busy");
                                if (remainingLocal.Count > 0)
                                    throw new CallFailed($"Active sessions are still using {recipe.Name}.", "active_sessions_running");
                            }
                            await safety.RetireLocalAdapterIfIdleAsync(recipe.Id, opCt);

                            if (agentsFile is not null)
                            {
                                var uninstaller = new ProviderUninstaller(loginEnv, agentsFile, launcher, home, owningHome, time, pinnedBundles);
                                var res = await uninstaller.UninstallAsync(
                                    recipe, "local", component, ownedByAssembly, args.RemovePreexistingCli, args.WipeConfigAndAuth,
                                    opCt, storedOwnership: storedOwnership);
                                if (!res.Succeeded)
                                    throw new CallFailed(res.ErrorDetail ?? "Uninstall failed.", res.ErrorCode ?? "uninstall_failed");
                            }
                            if (component != "adapter") policyStore.ClearCliOwnership("local", recipe.Id);
                            await DetectLocalAsync(refreshEnvironment: false, wanted: null, recipe.Id, opCt);
                            await SafeTriggerCheckProviderAsync(null, recipe.Id, CancellationToken.None);
                        }
                        else if (connections.ByName(machine) is { } remote)
                        {
                            var remoteArgs = new RemoteLocalUninstallArgs(
                                recipe.Id, component, args.RemovePreexistingCli, args.WipeConfigAndAuth,
                                ownedByAssembly, storedOwnership?.Path, storedOwnership?.Manager, args.StopActiveSessions);
                            RemoteLocalOpReply reply;
                            try
                            {
                                reply = await RemoteProviderOpClient.RunUninstallAsync(remote, remoteArgs, opCt);
                            }
                            catch (CallFailed error) when (args.StopActiveSessions && error.Reason == "bad_args")
                            {
                                var remoteSids = safety.FindProviderBlockers(machine, recipe.Id, opCt)
                                    .Where(b => b.Kind is "turn" or "helper")
                                    .Select(b => b.SessionId)
                                    .Distinct(StringComparer.Ordinal)
                                    .ToArray();
                                if (remoteSids.Length > 0)
                                    await stopSessionsAsync(machine, remoteSids, opCt);
                                reply = await RemoteProviderOpClient.RunUninstallAsync(
                                    remote, remoteArgs with { StopActiveSessions = false }, opCt);
                            }
                            if (!reply.Succeeded)
                                throw new CallFailed(reply.ErrorDetail ?? "Remote uninstall failed.", reply.ErrorCode ?? "uninstall_failed");
                            connections.RefreshCliLocator(machine);
                            if (component != "adapter") policyStore.ClearCliOwnership(machine, recipe.Id);
                            await DetectRemoteAsync(machine, remote, null, recipe.Id, opCt);
                            await SafeTriggerCheckProviderAsync(machine, recipe.Id, CancellationToken.None);
                        }

                        succeededMachines.Add(machine);
                        opsStore.Update(op.OpId, cur => cur with
                        {
                            State = "completed",
                            Phase = "done",
                            StepText = $"{recipe.Name} uninstalled",
                            Percent = 100,
                            Cancellable = false
                        });
                    }
                    catch (OperationCanceledException) when (opCt.IsCancellationRequested)
                    {
                        failed = true;
                        failureCode = "cancelled";
                        failureDetail = "Cancelled";
                        opsStore.Update(op.OpId, cur => cur with
                        {
                            State = "cancelled",
                            Cancellable = false,
                            ErrorCode = "cancelled",
                            ErrorDetail = "Cancelled",
                            StepText = "Cancelled"
                        });
                    }
                    catch (CallFailed error)
                    {
                        failed = true;
                        failureCode = error.Reason ?? "uninstall_failed";
                        failureDetail = CliErrorSanitizer.SummarizeMessage(error.Message, $"Couldn't uninstall {recipe.Name}.");
                        opsStore.Update(op.OpId, cur => cur with
                        {
                            State = "failed",
                            Cancellable = false,
                            ErrorCode = failureCode,
                            ErrorDetail = failureDetail,
                            StepText = failureDetail
                        });
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        failureCode = "uninstall_failed";
                        failureDetail = CliErrorSanitizer.SummarizeMessage(ex.Message, $"Couldn't uninstall {recipe.Name}.");
                        opsStore.Update(op.OpId, cur => cur with
                        {
                            State = "failed",
                            Cancellable = false,
                            ErrorCode = failureCode,
                            ErrorDetail = failureDetail,
                            StepText = failureDetail
                        });
                    }
                    finally
                    {
                        if (lockAcquired) sem.Release();
                    }
                }

                if (failed)
                    RollbackUninstallPolicy(recipe.Id, args.Scope, wasProvisioned, wasDisabled, holdMachine, wasHeld, succeededMachines);
            });
        }

        return new ProviderUninstallReply([.. onlineTargets.Select(x => x.Op)], offlineMarkedDisabled, offlineMarkedDisabled, Uninstalled: true);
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

    internal ProviderUninstallMachineImpactDto EnrichRemoteImpactOwnership(
        string machine,
        string providerId,
        ProviderUninstallMachineImpactDto remoteImpact)
    {
        var stored = policyStore.GetCliOwnership(machine, providerId);
        var owned = LocalProviderDetector.EvaluateCliOwnership(
            stored,
            remoteImpact.CliInstalled ? "installed" : "missing",
            remoteImpact.CliPath,
            remoteImpact.CliManager) == true;
        return remoteImpact with { Machine = machine, Label = machine, CliInstalledByAssembly = owned };
    }

    private static string BuildNonSessionBlockerMessage(string providerName, IReadOnlyList<ActiveSessionBlockRef> blockers)
    {
        var labels = blockers
            .Select(b => b.Kind switch
            {
                "sign_in" => "sign-in",
                "workflow" => "workflow",
                _ => "provider operation"
            })
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return $"Cannot uninstall {providerName} while an active {string.Join(", ", labels)} is in progress. Wait for it to finish or cancel it first.";
    }

    private string[] ResolveUninstallMachines(string scope, string? machine, CancellationToken ct) => scope switch
    {
        "provider_all" => ["local", .. profiles.All(ct).Select(p => p.Name)],
        _ => [string.IsNullOrEmpty(machine) ? "local" : machine]
    };
}
