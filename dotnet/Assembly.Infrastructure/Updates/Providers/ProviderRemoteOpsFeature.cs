using Assembly.Application.Common;
using Assembly.Application.Common.Agents;
using Assembly.Application.Common.Calls;
using Assembly.Infrastructure.Agents;
using Assembly.Infrastructure.Remote;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Registers remote-host local detection, provisioning, inspection, and uninstall RPCs so a Desktop owner executes
/// CLI/adapter changes natively on the remote host over the existing multiplexed WebSocket without raw SSH scripts.
/// Long-running install/uninstall work runs under <see cref="BackgroundWork"/> outside the 30-second socket call limit
/// and streams status/completion via <c>providers/waitRemoteOp</c> and <c>providers/cancelRemoteOp</c>.
/// Registered in <c>ServeRun</c> (and skipped on Desktop so Desktop owns the unified multi-machine <c>providers/*</c> routes).
/// </summary>
internal sealed class ProviderRemoteOpsFeature(
    LoginEnvironmentSnapshot loginEnv,
    AgentsFile agentsFile,
    IAgentLauncher launcher,
    ProviderOpsStore opsStore,
    ProviderSafetyService safety,
    BackgroundWork work,
    string home,
    string owningHome,
    HttpClient http,
    TimeProvider time,
    Func<IReadOnlyList<string>> pinnedBundles,
    Func<Task>? reloadCaptureAsync = null,
    string? agentsScriptPath = null,
    string? nodeDistBaseUrl = null,
    Func<IReadOnlyList<string>, CancellationToken, Task>? closeSessionsAsync = null,
    Func<string, CancellationToken, Task<bool>>? retireProviderAsync = null) : IFeature
{
    private const int MaxWaitMs = 20_000;
    private const long CompletedRetentionMs = 15 * 60 * 1000;

    private sealed class RemoteJob(string opId, long nowMs)
    {
        internal readonly string OpId = opId;
        internal int Seq = 1;
        internal string State = "queued";
        internal string? Phase = "prepare";
        internal int? StepIndex = 1;
        internal int? StepCount = 3;
        internal string? StepText;
        internal int? Percent = 5;
        internal long? BytesDownloaded;
        internal long? BytesTotal;
        internal RemoteLocalOpReply? Result;
        internal long UpdatedMs = nowMs;
        internal TaskCompletionSource<bool> Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal RemoteOpStatusReply Snapshot() => new(
            OpId, Seq, State, Phase, StepIndex, StepCount, StepText, Percent, BytesDownloaded, BytesTotal, Result);
    }

    private readonly Lock _jobsGate = new();
    private readonly Dictionary<string, RemoteJob> _jobs = new(StringComparer.Ordinal);

    public void Register(ICallRegistry calls)
    {
        calls.Read("providers", "detectLocal", ProviderOpsJson.Default.ProviderDetectNowArgs, ProviderOpsJson.Default.IReadOnlyListProviderDetectionDto,
            async (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
                var detector = new LocalProviderDetector(loginEnv, agentsFile, launcher, home, owningHome, time);
                return await detector.DetectAllAsync("local", refreshEnvironment: true, targetProvider: args.Provider, ct: call.Cancellation);
            });

        calls.Read("providers", "startProvisionOp", ProviderOpsJson.Default.RemoteLocalInstallArgs, ProviderOpsJson.Default.RemoteOpStartedReply,
            (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
                if (!BuiltinProviderCatalog.TryGet(args.Provider, out var recipe))
                    throw new CallFailed("Unknown provider.", "bad_args");

                var (op, opToken) = opsStore.Start("local", recipe.Id, args.Component, "install", "prepare", 1, 3,
                    $"Installing {recipe.Name}…", 5, cancellable: true);
                RegisterJob(op.OpId, $"Installing {recipe.Name}…", "prepare", 1, 3, 5);

                work.Start($"remote provision {op.OpId}", async hostStop =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(opToken, hostStop);
                    var ct = linked.Token;
                    var sem = opsStore.MachinePackageLock("local");
                    var lockAcquired = false;
                    try
                    {
                        await sem.WaitAsync(ct);
                        lockAcquired = true;
                        var executor = new ProviderInstallerExecutor(
                            loginEnv, agentsFile, launcher, home, owningHome, http, time,
                            pinnedBundles,
                            () => string.Join(',', agentsFile.Where(a => !a.IsCustom && BuiltinProviderCatalog.Contains(a.Id)).Select(a => a.Id)),
                            agentsScriptPath: agentsScriptPath,
                            nodeDistBaseUrl: nodeDistBaseUrl);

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
                            sample => UpdateJobProgress(op.OpId, sample),
                            ct);

                        if (result.Succeeded && reloadCaptureAsync is not null)
                            await reloadCaptureAsync();

                        var reply = new RemoteLocalOpReply(
                            result.Succeeded,
                            result.CliInstalledByAssembly,
                            result.CliPath,
                            result.CliManager,
                            agentsFile.Revision,
                            result.ErrorCode,
                            result.ErrorDetail,
                            result.RecoveryAction,
                            result.PrereqCommand);
                        FinishJob(op.OpId, recipe.Name, reply);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        FinishJob(op.OpId, recipe.Name, new RemoteLocalOpReply(false, ErrorCode: "cancelled", ErrorDetail: "Cancelled"));
                    }
                    catch (CallFailed error)
                    {
                        var friendly = CliErrorSanitizer.SummarizeMessage(error.Message, $"{recipe.Name} installation failed.");
                        FinishJob(op.OpId, recipe.Name, new RemoteLocalOpReply(false, ErrorCode: error.Reason ?? "install_failed", ErrorDetail: friendly, RecoveryAction: "retry"));
                    }
                    catch (Exception ex)
                    {
                        var friendly = CliErrorSanitizer.SummarizeMessage(ex.Message, $"{recipe.Name} installation failed.");
                        FinishJob(op.OpId, recipe.Name, new RemoteLocalOpReply(false, ErrorCode: "install_failed", ErrorDetail: friendly, RecoveryAction: "retry"));
                    }
                    finally
                    {
                        if (lockAcquired) sem.Release();
                    }
                });

                return Task.FromResult(new RemoteOpStartedReply(op.OpId));
            });

        calls.Read("providers", "startUninstallOp", ProviderOpsJson.Default.RemoteLocalUninstallArgs, ProviderOpsJson.Default.RemoteOpStartedReply,
            (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
                if (!BuiltinProviderCatalog.TryGet(args.Provider, out var recipe))
                    throw new CallFailed("Unknown provider.", "bad_args");

                var (op, opToken) = opsStore.Start("local", recipe.Id, args.Component, "uninstall", "uninstall", 1, 1,
                    $"Uninstalling {recipe.Name}…", 50, cancellable: true);
                RegisterJob(op.OpId, $"Uninstalling {recipe.Name}…", "uninstall", 1, 1, 50);

                work.Start($"remote uninstall {op.OpId}", async hostStop =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(opToken, hostStop);
                    var ct = linked.Token;
                    var sem = opsStore.MachinePackageLock("local");
                    var lockAcquired = false;
                    try
                    {
                        await sem.WaitAsync(ct);
                        lockAcquired = true;

                        var remoteBlockers = safety.FindProviderBlockers("local", recipe.Id, ct)
                            .Where(b => !string.Equals(b.SessionId, op.OpId, StringComparison.Ordinal))
                            .ToList();
                        var nonSessionBlockers = remoteBlockers.Where(b => b.Kind is not ("turn" or "helper")).ToList();
                        if (nonSessionBlockers.Count > 0)
                            throw new CallFailed($"Cannot uninstall {recipe.Name} while a sign-in, workflow, or provider operation is in progress on this host.", "provider_busy");

                        if (remoteBlockers.Count > 0)
                        {
                            if (!args.StopActiveSessions || closeSessionsAsync is null)
                                throw new CallFailed($"Active sessions are using {recipe.Name}.", "active_sessions_running");
                            var sids = remoteBlockers.Select(b => b.SessionId).Distinct(StringComparer.Ordinal).ToArray();
                            await closeSessionsAsync(sids, ct);
                            var remaining = safety.FindProviderBlockers("local", recipe.Id, ct)
                                .Where(b => !string.Equals(b.SessionId, op.OpId, StringComparison.Ordinal))
                                .ToList();
                            if (remaining.Any(b => b.Kind is not ("turn" or "helper")))
                                throw new CallFailed($"Cannot uninstall {recipe.Name} while a sign-in, workflow, or provider operation is in progress on this host.", "provider_busy");
                            if (remaining.Count > 0)
                                throw new CallFailed($"Active sessions are still using {recipe.Name}.", "active_sessions_running");
                        }

                        if (retireProviderAsync is not null)
                            await retireProviderAsync(recipe.Id, ct);

                        var uninstaller = new ProviderUninstaller(loginEnv, agentsFile, launcher, home, owningHome, time, pinnedBundles);
                        var storedOwnership = args.CliInstalledByAssembly
                            ? new CliOwnershipRecord(true, args.ExpectedCliPath, args.ExpectedCliManager)
                            : null;
                        var result = await uninstaller.UninstallAsync(
                            recipe,
                            "local",
                            args.Component,
                            args.CliInstalledByAssembly,
                            args.RemovePreexistingCli,
                            args.WipeConfigAndAuth,
                            ct,
                            storedOwnership: storedOwnership);

                        if (result.Succeeded && reloadCaptureAsync is not null)
                            await reloadCaptureAsync();

                        var reply = new RemoteLocalOpReply(
                            result.Succeeded,
                            false,
                            null,
                            null,
                            agentsFile.Revision,
                            result.ErrorCode,
                            result.ErrorDetail);
                        FinishJob(op.OpId, recipe.Name, reply);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        FinishJob(op.OpId, recipe.Name, new RemoteLocalOpReply(false, ErrorCode: "cancelled", ErrorDetail: "Cancelled"));
                    }
                    catch (CallFailed error)
                    {
                        var friendly = CliErrorSanitizer.SummarizeMessage(error.Message, $"Couldn't uninstall {recipe.Name}.");
                        FinishJob(op.OpId, recipe.Name, new RemoteLocalOpReply(false, ErrorCode: error.Reason ?? "uninstall_failed", ErrorDetail: friendly));
                    }
                    catch (Exception ex)
                    {
                        var friendly = CliErrorSanitizer.SummarizeMessage(ex.Message, $"Couldn't uninstall {recipe.Name}.");
                        FinishJob(op.OpId, recipe.Name, new RemoteLocalOpReply(false, ErrorCode: "uninstall_failed", ErrorDetail: friendly));
                    }
                    finally
                    {
                        if (lockAcquired) sem.Release();
                    }
                });

                return Task.FromResult(new RemoteOpStartedReply(op.OpId));
            });

        calls.Read("providers", "waitRemoteOp", ProviderOpsJson.Default.RemoteOpWaitArgs, ProviderOpsJson.Default.RemoteOpStatusReply,
            async (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");

                Task<bool> waitTask;
                lock (_jobsGate)
                {
                    if (!_jobs.TryGetValue(args.OpId, out var job))
                        throw new CallFailed("Remote operation was not found.", "not_found");
                    if (job.Result is not null || job.Seq > args.LastSeq)
                        return job.Snapshot();
                    waitTask = job.Changed.Task;
                }

                var waitMs = Math.Clamp(args.WaitMs, 0, MaxWaitMs);
                if (waitMs > 0)
                {
                    try { await waitTask.WaitAsync(TimeSpan.FromMilliseconds(waitMs), time, call.Cancellation); }
                    catch (TimeoutException) { }
                }

                lock (_jobsGate)
                {
                    if (!_jobs.TryGetValue(args.OpId, out var job))
                        throw new CallFailed("Remote operation was not found.", "not_found");
                    return job.Snapshot();
                }
            });

        calls.Read("providers", "cancelRemoteOp", ProviderOpsJson.Default.RemoteOpCancelArgs, ProviderOpsJson.Default.ProviderCancelOpReply,
            (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
                return Task.FromResult(new ProviderCancelOpReply(opsStore.Cancel(args.OpId)));
            });

        calls.Read("providers", "stopLocalSessions", ProviderOpsJson.Default.RemoteStopSessionsArgs, ProviderOpsJson.Default.ProviderCancelOpReply,
            async (args, call) =>
            {
                if (call.Peer is not OwnerPeer) throw new CallFailed("Owner access is required.", "forbidden");
                if (closeSessionsAsync is null) throw new CallFailed("Session closing is unavailable.", "unavailable");
                if (args.SessionIds is { Length: > 0 })
                    await closeSessionsAsync(args.SessionIds, call.Cancellation);
                return new ProviderCancelOpReply(true);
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
    }

    private void RegisterJob(string opId, string stepText, string phase, int stepIndex, int stepCount, int percent)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_jobsGate)
        {
            var expired = _jobs
                .Where(kv => kv.Value.Result is not null && now - kv.Value.UpdatedMs > CompletedRetentionMs)
                .Select(kv => kv.Key)
                .ToArray();
            foreach (var key in expired) _jobs.Remove(key);

            _jobs[opId] = new RemoteJob(opId, now)
            {
                Phase = phase,
                StepIndex = stepIndex,
                StepCount = stepCount,
                StepText = stepText,
                Percent = percent
            };
        }
    }

    private void UpdateJobProgress(string opId, ProviderProgressSample sample)
    {
        opsStore.Update(opId, cur => cur with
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
        });

        TaskCompletionSource<bool>? signal = null;
        lock (_jobsGate)
        {
            if (!_jobs.TryGetValue(opId, out var job) || job.Result is not null) return;
            job.Seq++;
            job.State = sample.State;
            job.Phase = sample.Phase;
            job.StepIndex = sample.StepIndex;
            job.StepCount = sample.StepCount;
            job.StepText = sample.StepText;
            job.Percent = sample.Percent;
            job.BytesDownloaded = sample.BytesDownloaded;
            job.BytesTotal = sample.BytesTotal;
            job.UpdatedMs = time.GetUtcNow().ToUnixTimeMilliseconds();
            signal = job.Changed;
            job.Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        signal?.TrySetResult(true);
    }

    private void FinishJob(string opId, string providerName, RemoteLocalOpReply reply)
    {
        var state = reply.Succeeded ? "completed"
            : reply.ErrorCode == "cancelled" ? "cancelled"
            : "failed";
        var stepText = reply.Succeeded ? $"{providerName} is ready"
            : reply.ErrorDetail ?? (state == "cancelled" ? "Cancelled" : $"{providerName} failed.");

        opsStore.Update(opId, cur => cur with
        {
            State = state,
            Phase = reply.Succeeded ? "done" : cur.Phase,
            Percent = reply.Succeeded ? 100 : cur.Percent,
            StepText = stepText,
            ErrorCode = reply.ErrorCode,
            ErrorDetail = reply.ErrorDetail,
            RecoveryAction = reply.RecoveryAction,
            PrereqCommand = reply.PrereqCommand,
            Cancellable = false
        });

        TaskCompletionSource<bool>? signal = null;
        lock (_jobsGate)
        {
            if (!_jobs.TryGetValue(opId, out var job)) return;
            job.Seq++;
            job.State = state;
            job.StepText = stepText;
            if (reply.Succeeded) job.Percent = 100;
            job.Result = reply;
            job.UpdatedMs = time.GetUtcNow().ToUnixTimeMilliseconds();
            signal = job.Changed;
        }
        signal?.TrySetResult(true);
    }

    internal static IReadOnlyList<string> BuildPreservedPaths(BuiltinProviderRecipe recipe, string home) =>
    [
        Path.Combine(home, "assembly.db"),
        recipe.KeptConfigNote
    ];
}
