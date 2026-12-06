using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Registers remote-host local detection, provisioning, inspection, and uninstall RPCs so a Desktop owner executes
/// CLI/adapter changes natively on the remote host over the existing multiplexed WebSocket without raw SSH scripts.
/// Registered in <c>ServeRun</c> (and skipped on Desktop so Desktop owns the unified multi-machine <c>providers/*</c> routes).
/// </summary>
internal sealed class ProviderRemoteOpsFeature(
    LoginEnvironmentSnapshot loginEnv,
    AgentsFile agentsFile,
    IAgentLauncher launcher,
    ProviderOpsStore opsStore,
    ProviderSafetyService safety,
    string home,
    string owningHome,
    HttpClient http,
    TimeProvider time,
    Func<IReadOnlyList<string>> pinnedBundles,
    Func<Task>? reloadCaptureAsync = null) : IFeature
{
    public void Register(ICallRegistry calls)
    {
        calls.Read("providers", "detectLocal", ProviderOpsJson.Default.ProviderDetectNowArgs, ProviderOpsJson.Default.IReadOnlyListProviderDetectionDto,
            async (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
                var detector = new LocalProviderDetector(loginEnv, agentsFile, launcher, home, owningHome, time);
                return await detector.DetectAllAsync("local", refreshEnvironment: true, targetProvider: args.Provider, ct: call.Cancellation);
            });

        calls.Read("providers", "runProvisionOp", ProviderOpsJson.Default.RemoteLocalInstallArgs, ProviderOpsJson.Default.RemoteLocalOpReply,
            async (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
                if (!BuiltinProviderCatalog.TryGet(args.Provider, out var recipe))
                    throw new CallFailed("Unknown provider.", "bad_args");

                var sem = opsStore.MachinePackageLock("local");
                await sem.WaitAsync(call.Cancellation);
                try
                {
                    var executor = new ProviderInstallerExecutor(
                        loginEnv, agentsFile, launcher, home, owningHome, http, time,
                        pinnedBundles,
                        () => string.Join(',', agentsFile.Where(a => !a.IsCustom && BuiltinProviderCatalog.Contains(a.Id)).Select(a => a.Id)));

                    var result = await executor.InstallAsync(
                        recipe,
                        "local",
                        args.Component,
                        args.ForceRepair,
                        args.UpdateOutdated,
                        args.ResetCustomPath,
                        args.AdapterTag,
                        args.AdapterManifestSha256,
                        args.TargetVersion,
                        args.WantProvidersCsv,
                        _ => { },
                        call.Cancellation);

                    if (result.Succeeded && reloadCaptureAsync is not null)
                        await reloadCaptureAsync();

                    return new RemoteLocalOpReply(
                        result.Succeeded,
                        result.CliInstalledByAssembly,
                        result.CliPath,
                        result.CliManager,
                        agentsFile.Revision,
                        result.ErrorCode,
                        result.ErrorDetail,
                        result.RecoveryAction,
                        result.PrereqCommand);
                }
                finally
                {
                    sem.Release();
                }
            });

        calls.Read("providers", "inspectLocalUninstall", ProviderOpsJson.Default.ProviderInspectUninstallArgs, ProviderOpsJson.Default.ProviderInspectUninstallReply,
            async (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
                var providerId = args.Provider ?? throw new CallFailed("Provider id is required.", "bad_args");
                if (!BuiltinProviderCatalog.TryGet(providerId, out var recipe))
                    throw new CallFailed("Unknown provider.", "bad_args");

                var blockers = safety.FindProviderBlockers("local", providerId, call.Cancellation);
                var detector = new LocalProviderDetector(loginEnv, agentsFile, launcher, home, owningHome, time);
                var detected = (await detector.DetectAllAsync("local", refreshEnvironment: false, targetProvider: providerId, ct: call.Cancellation))[0];

                var preserved = BuildPreservedPaths(recipe, home);
                var optionalWipe = recipe.SafeOptionalWipeFiles
                    .Select(p => BuiltinProviderCatalog.ExpandUserPath(p, owningHome))
                    .Where(File.Exists)
                    .ToArray();

                var hasSharedBundle = agentsFile.Any(a => a.Id != recipe.Id && !a.IsCustom &&
                    BuiltinProviderCatalog.TryGet(a.Id, out var other) && other.HasExternalAdapter);

                var impact = new ProviderUninstallMachineImpactDto(
                    "local",
                    MachineLabel.Local(),
                    true,
                    detected.CliStatus != "missing",
                    recipe.HasExternalAdapter ? detected.AdapterStatus == "installed" || detected.AdapterStatus == "outdated" : detected.CliStatus != "missing",
                    detected.CliInstalledByAssembly ?? false,
                    detected.Manager,
                    detected.CliPath,
                    hasSharedBundle);

                return new ProviderInspectUninstallReply(
                    CanProceedSafely: blockers.Count == 0,
                    BlockingSessions: blockers,
                    OpenTerminalsCount: 0,
                    AffectedMachines: [impact],
                    OfflineMachines: [],
                    PreservedPaths: preserved,
                    OptionalWipePaths: optionalWipe,
                    CliInstalledByAssembly: detected.CliInstalledByAssembly ?? false,
                    CliManager: detected.Manager,
                    CliPath: detected.CliPath,
                    HasExternalAdapter: recipe.HasExternalAdapter,
                    KeptConfigNote: recipe.KeptConfigNote,
                    ShellCommandName: recipe.CliBinaryName);
            });

        calls.Read("providers", "runUninstallOp", ProviderOpsJson.Default.RemoteLocalUninstallArgs, ProviderOpsJson.Default.RemoteLocalOpReply,
            async (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
                if (!BuiltinProviderCatalog.TryGet(args.Provider, out var recipe))
                    throw new CallFailed("Unknown provider.", "bad_args");

                var sem = opsStore.MachinePackageLock("local");
                await sem.WaitAsync(call.Cancellation);
                try
                {
                    var uninstaller = new ProviderUninstaller(loginEnv, agentsFile, launcher, home, owningHome, time, pinnedBundles);
                    var result = await uninstaller.UninstallAsync(
                        recipe,
                        "local",
                        args.Component,
                        args.CliInstalledByAssembly,
                        args.RemovePreexistingCli,
                        args.WipeConfigAndAuth,
                        call.Cancellation);

                    if (result.Succeeded && reloadCaptureAsync is not null)
                        await reloadCaptureAsync();

                    return new RemoteLocalOpReply(
                        result.Succeeded,
                        false,
                        null,
                        null,
                        agentsFile.Revision,
                        result.ErrorCode,
                        result.ErrorDetail);
                }
                finally
                {
                    sem.Release();
                }
            });
    }

    internal static IReadOnlyList<string> BuildPreservedPaths(BuiltinProviderRecipe recipe, string home) =>
    [
        Path.Combine(home, "assembly.db"),
        recipe.KeptConfigNote
    ];
}
