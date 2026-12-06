using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Database;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Chat.Sessions;
using Assembly.Engine.Mirror;
using Assembly.Infrastructure.Remote;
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
    Func<string, IReadOnlyList<string>, CancellationToken, Task>? stopRemoteSessionsAsync = null)
{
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
                await stopRemoteSessionsAsync(args.Name, sessionIds, ct);
            if (blockers.Any(b => b.Kind == "terminal"))
                await safety.CloseOpenTerminalsAsync(args.Name, ct);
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
}
