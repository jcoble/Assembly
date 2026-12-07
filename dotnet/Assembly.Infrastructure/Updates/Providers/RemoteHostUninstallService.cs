using System.Text.Json;
using Assembly.Application.Common;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Application.Features.Preferences;
using Assembly.Engine.Mirror;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Remote.Forwarding;
using Assembly.Infrastructure.Remote.Install;

namespace Assembly.Infrastructure.Updates.Providers;

/// <summary>
/// Tier 3 uninstall: inspects and cleanly tears down a remote <c>assembly-host</c> systemd service and files,
/// closes tunnels, retires mirrored Engine state, preserves or purges cached history as requested,
/// and falls back gracefully when SSH is unreachable.
/// </summary>
internal sealed class RemoteHostUninstallService(
    IAppDatabase db,
    MachineStore profiles,
    RemoteConnections connections,
    RemoteReleaseInstall remoteInstall,
    ProviderSafetyService safety,
    ProviderPolicyStore policyStore,
    TimeProvider time,
    Func<string, IReadOnlyList<string>, CancellationToken, Task>? stopRemoteSessionsAsync = null,
    Func<string, string?, CancellationToken, Task>? clearUsProxyAsync = null,
    BackgroundWork? work = null)
{
    private const int MaxWaitMs = 20_000;
    private const long CompletedRetentionMs = 15 * 60 * 1000;

    private sealed class HostUninstallJob(string opId, long nowMs)
    {
        internal readonly string OpId = opId;
        internal readonly TaskCompletionSource<UninstallRemoteReply> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long UpdatedMs = nowMs;
    }

    private readonly Lock _jobsGate = new();
    private readonly Dictionary<string, HostUninstallJob> _jobs = new(StringComparer.Ordinal);

    internal async Task<RemoteOpStartedReply> StartUninstallAsync(UninstallRemoteArgs args, CancellationToken ct)
    {
        if (profiles.Get(args.Name, ct) is null)
            throw new CallFailed("Unknown remote machine.", "unknown_machine");
        var blockers = await safety.FindMachineBlockersAsync(args.Name, includeTerminals: true, ct);
        if (blockers.Count > 0 && !args.StopActiveSessions)
            throw new CallFailed($"Active sessions or terminals are running on {args.Name}.", "active_sessions_running");

        var opId = $"rmhost_{Guid.NewGuid():N}"[..16];
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var job = new HostUninstallJob(opId, now);
        lock (_jobsGate)
        {
            foreach (var key in _jobs.Where(kv => kv.Value.Done.Task.IsCompleted && now - kv.Value.UpdatedMs > CompletedRetentionMs).Select(kv => kv.Key).ToArray())
                _jobs.Remove(key);
            _jobs[opId] = job;
        }

        async Task RunDetachedAsync(CancellationToken hostStop)
        {
            try
            {
                var reply = await UninstallAsync(args, hostStop);
                job.UpdatedMs = time.GetUtcNow().ToUnixTimeMilliseconds();
                job.Done.TrySetResult(reply);
            }
            catch (OperationCanceledException)
            {
                job.UpdatedMs = time.GetUtcNow().ToUnixTimeMilliseconds();
                job.Done.TrySetResult(new UninstallRemoteReply(false, null, 0, ErrorCode: "cancelled", ErrorDetail: "Cancelled"));
            }
            catch (CallFailed error)
            {
                job.UpdatedMs = time.GetUtcNow().ToUnixTimeMilliseconds();
                job.Done.TrySetResult(new UninstallRemoteReply(false, null, 0,
                    SshUnreachable: error.Reason == "ssh_unreachable",
                    ErrorCode: error.Reason ?? "uninstall_failed",
                    ErrorDetail: error.Message));
            }
            catch (Exception ex)
            {
                job.UpdatedMs = time.GetUtcNow().ToUnixTimeMilliseconds();
                job.Done.TrySetResult(new UninstallRemoteReply(false, null, 0,
                    ErrorCode: "uninstall_failed",
                    ErrorDetail: CliErrorSanitizer.SummarizeMessage(ex.Message, $"Couldn't uninstall Assembly from {args.Name}.")));
            }
        }

        if (work is not null)
            work.Start($"remote host uninstall {args.Name}", RunDetachedAsync);
        else
            await RunDetachedAsync(CancellationToken.None);

        return new RemoteOpStartedReply(opId);
    }

    internal async Task<UninstallRemoteStatusReply> WaitUninstallAsync(string opId, int waitMs, CancellationToken ct)
    {
        HostUninstallJob job;
        lock (_jobsGate)
        {
            if (!_jobs.TryGetValue(opId, out job!))
                throw new CallFailed("Remote uninstall operation was not found.", "not_found");
        }

        var clamped = Math.Clamp(waitMs, 0, MaxWaitMs);
        if (!job.Done.Task.IsCompleted && clamped > 0)
        {
            try { await job.Done.Task.WaitAsync(TimeSpan.FromMilliseconds(clamped), time, ct); }
            catch (TimeoutException) { }
        }

        return job.Done.Task.IsCompletedSuccessfully
            ? new UninstallRemoteStatusReply(opId, Done: true, Result: job.Done.Task.Result)
            : new UninstallRemoteStatusReply(opId, Done: false);
    }
    internal async Task<ProviderInspectUninstallReply> InspectAsync(string machineName, CancellationToken ct)
    {
        var profile = profiles.Get(machineName, ct) ?? throw new CallFailed("Unknown remote machine.", "unknown_machine");
        var blockers = await safety.FindMachineBlockersAsync(machineName, includeTerminals: true, ct);
        var openTerminals = blockers.Count(b => b.Kind == "terminal");
        var connected = connections.ByName(machineName) is not null;
        var sshReachable = connected || await remoteInstall.ProbeSshReachableAsync(profile, ct);

        var impact = new ProviderUninstallMachineImpactDto(
            machineName,
            machineName,
            connected,
            CliInstalled: false,
            AdapterInstalled: false,
            CliInstalledByAssembly: false,
            CliManager: null,
            CliPath: null,
            HasSharedBundle: false);

        return new ProviderInspectUninstallReply(
            CanProceedSafely: blockers.Count == 0,
            BlockingSessions: blockers,
            OpenTerminalsCount: openTerminals,
            AffectedMachines: [impact],
            OfflineMachines: connected ? [] : [machineName],
            PreservedPaths:
            [
                "Provider CLIs and chat transcripts on the remote host (~/.claude, ~/.codex, etc.)",
                "Cached session history in local assembly.db (unless purged)"
            ],
            OptionalWipePaths:
            [
                $"{profile.Ssh}:~/assembly-host",
                $"{profile.Ssh}:~/.config/assembly-host",
                $"{profile.Ssh}:~/.local/share/assembly"
            ],
            CliInstalledByAssembly: false,
            CliManager: null,
            CliPath: null,
            HasExternalAdapter: false,
            KeptConfigNote: "Provider CLIs, chat transcripts, git repositories, and ~/.ssh/config on the remote machine are untouched.",
            ShellCommandName: null,
            SshUnreachable: !sshReachable);
    }

    internal async Task<UninstallRemoteReply> UninstallAsync(UninstallRemoteArgs args, CancellationToken ct)
    {
        var profile = profiles.Get(args.Name, ct) ?? throw new CallFailed("Unknown remote machine.", "unknown_machine");
        var blockers = await safety.FindMachineBlockersAsync(args.Name, includeTerminals: true, ct);
        var nonStoppableBlockers = blockers.Where(b => b.Kind is not ("turn" or "helper" or "terminal")).ToList();
        if (nonStoppableBlockers.Count > 0)
            throw new CallFailed($"Cannot uninstall Assembly from {args.Name} while a sign-in, workflow, or provider operation is in progress. Wait for it to finish or cancel it first.", "provider_busy");
        if (blockers.Count > 0 && !args.StopActiveSessions)
            throw new CallFailed($"Active sessions or terminals are running on {args.Name}.", "active_sessions_running");

        if (args.StopActiveSessions && blockers.Count > 0)
        {
            var sessionIds = blockers
                .Where(b => b.Kind is "turn" or "helper")
                .Select(b => b.SessionId)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (sessionIds.Length > 0 && stopRemoteSessionsAsync is not null)
            {
                try { await stopRemoteSessionsAsync(args.Name, sessionIds, ct); }
                catch (Exception ex) when (ex is CallFailed or MachineUnreachable or IOException or TimeoutException) { }
            }
            if (blockers.Any(b => b.Kind == "terminal"))
            {
                try { await safety.CloseOpenTerminalsAsync(args.Name, ct); }
                catch (Exception ex) when (ex is CallFailed or MachineUnreachable or IOException or TimeoutException) { }
            }
            var remainingNonStoppable = (await safety.FindMachineBlockersAsync(args.Name, includeTerminals: false, ct))
                .Where(b => b.Kind is not ("turn" or "helper" or "terminal"))
                .ToList();
            if (remainingNonStoppable.Count > 0)
                throw new CallFailed($"Cannot uninstall Assembly from {args.Name} while a sign-in, workflow, or provider operation is in progress. Wait for it to finish or cancel it first.", "provider_busy");
        }

        var retiredMachineId = db.QueryFirst(
            "SELECT machine FROM engine_mirror WHERE name=$name AND state<>'retired'",
            row => row.Text(0), ct, new SqlArg("$name", args.Name));
        var preservedCount = (int)db.QueryFirst(
            "SELECT COUNT(*) FROM session_info WHERE machine=$name",
            row => row.Long(0), ct, new SqlArg("$name", args.Name));

        // Disconnect WebSocket & tunnel cleanly before removing remote systemd unit.
        try { await connections.ConnectionAsync(args.Name, connect: false, ct); }
        catch (CallFailed) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

        bool sshUnreachable = false;
        string? sshErrorCode = null;
        string? sshErrorDetail = null;
        try
        {
            await remoteInstall.UninstallRemoteHostAsync(profile, args.DeleteRemoteData, ct);
        }
        catch (CallFailed error)
        {
            sshUnreachable = true;
            sshErrorCode = error.Reason ?? "ssh_unreachable";
            sshErrorDetail = error.Message;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            sshUnreachable = true;
            sshErrorCode = "ssh_unreachable";
            sshErrorDetail = ex.Message;
        }

        if (sshUnreachable)
        {
            return new UninstallRemoteReply(
                Uninstalled: false,
                RetiredMachineId: null,
                PreservedHistoryCount: preservedCount,
                SshUnreachable: true,
                ErrorCode: sshErrorCode,
                ErrorDetail: sshErrorDetail);
        }

        policyStore.ClearHoldsForMachine(args.Name);
        policyStore.ClearCliOwnershipForMachine(args.Name);
        if (clearUsProxyAsync is not null)
            await clearUsProxyAsync(args.Name, retiredMachineId, ct);
        else
            ClearUsProxyPreferencesFallback(args.Name, retiredMachineId);
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        db.Writer.Write("machines.uninstallRemote", scope =>
        {
            MirrorApply.RetireByName(scope, args.Name, nowMs);
            profiles.Remove(scope, args.Name, purgeHistory: args.PurgeLocalCache);
            return 0;
        });

        return new UninstallRemoteReply(
            Uninstalled: true,
            RetiredMachineId: retiredMachineId,
            PreservedHistoryCount: args.PurgeLocalCache ? 0 : preservedCount,
            SshUnreachable: sshUnreachable,
            ErrorCode: sshErrorCode,
            ErrorDetail: sshErrorDetail);
    }

    private void ClearUsProxyPreferencesFallback(string routeName, string? retiredMachineId)
    {
        var preferences = new PreferenceStore(db);
        var raw = preferences.Read(UsProxyCoordinator.PreferenceKey);
        if (string.IsNullOrWhiteSpace(raw)) return;
        Dictionary<string, Dictionary<string, string>>? parsed;
        try { parsed = JsonSerializer.Deserialize(raw, ProxyJsonContext.Default.DictionaryStringDictionaryStringString); }
        catch (JsonException) { return; }
        if (parsed is null) return;
        var map = new Dictionary<string, Dictionary<string, string>>(parsed, StringComparer.Ordinal);
        var changed = map.Remove(routeName);
        if (!string.IsNullOrEmpty(retiredMachineId))
            changed |= map.Remove(retiredMachineId);
        if (!changed) return;
        var wrapper = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(StringComparer.Ordinal)
        {
            [UsProxyCoordinator.PreferenceKey] = map
        };
        preferences.Save(JsonSerializer.SerializeToElement(wrapper, ProxyJsonContext.Default.DictionaryStringDictionaryStringDictionaryStringString));
    }
}
