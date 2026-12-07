using System.Globalization;
using System.Text.RegularExpressions;
using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Infrastructure.Updates;

namespace Assembly.Infrastructure.Remote.Install;

internal sealed record RemoteReleaseReceipt(string Version, string Commit);
internal sealed record StagedRemoteRelease(string Version, string Commit, string ServerSha256, string StageDirectory, AdapterArguments Adapters);

/// <summary>
/// Installs the latest signed backend on a saved machine. The desktop verifies the signed record; the remote downloads
/// the archive and the adapters straight from GitHub, checks them, then installs, starts and is read back.
/// </summary>
internal sealed partial class RemoteReleaseInstall(RemoteReleaseFeed feed, RemoteReleaseShell shell, TimeProvider time, string? version = null, IRemotePackages? packages = null, UpdateProgress? updateProgress = null)
{
    private readonly IRemotePackages _packages = packages ?? new ReleasePackages(feed, shell, version, updateProgress);

    /// <summary>
    /// Strictly scoped cleanup for an explicitly confirmed unrecognized <c>~/assembly-host</c> install.
    /// Never touches <c>~/.local/share/assembly</c>, git repos, <c>~/.ssh/config</c>, or provider CLI homes.
    /// </summary>
    internal const string ResetUnrecognizedCommand =
        "set -eu; " +
        "systemctl --user stop assembly-host.service >/dev/null 2>&1 || true; " +
        "systemctl --user disable assembly-host.service >/dev/null 2>&1 || true; " +
        "rm -f \"$HOME/.config/systemd/user/assembly-host.service\"; " +
        "systemctl --user daemon-reload >/dev/null 2>&1 || true; " +
        "rm -rf \"$HOME/assembly-host\" \"$HOME/.config/assembly-host\"";

    /// <summary>
    /// Puts the backend on the machine, with its adapters unless <paramref name="keepAdapters"/> says the machine's are
    /// newer, after making sure what's there is an install of this form.
    /// </summary>
    internal async Task<RemoteReleaseReceipt> InstallLatestAsync(SavedMachine machine, Action<string> phase, CancellationToken ct, bool keepAdapters = false, string? wantProviders = null, bool resetUnrecognized = false)
    {
        ReceivedPackage? inspected = null;
        string? serverSha = null;
        await WithPackageAsync(machine, phase, false, async (target, stage, quoted, source, package) =>
        {
            inspected = package;
            await WhenIdleAsync(target, stage, phase, async () =>
            {
                var adapters = await source.InstallAdaptersAsync(target, quoted, keepAdapters, phase, ct);
                phase("Installing and starting the backend…");
                var wantEnv = wantProviders is null ? "" : $"ASSEMBLY_WANT_PROVIDERS={Quote(wantProviders)} ";
                await shell.RunAsync(target, $"set -eu; cd {quoted}; {wantEnv}sh install.sh {Arguments(machine, adapters)}", null, ct);
            }, ct);
            phase("Verifying the service, database, and loopback listener…");
            serverSha = await shell.RunAsync(target, ReceiptCommand(machine.Port), null, ct);
        }, ct, resetUnrecognized);
        if (serverSha != inspected!.ServerSha256) throw new CallFailed("Installed backend checksum does not match the package.", "install_mismatch");
        return new(inspected.Version, inspected.Commit);
    }

    /// <summary>Downloads and verifies a remote backend package into a remote staging folder without stopping or restarting the host.</summary>
    internal async Task<StagedRemoteRelease> StageLatestAsync(SavedMachine machine, Action<string> phase, CancellationToken ct, bool keepAdapters = false)
    {
        StagedRemoteRelease? staged = null;
        await WithPackageAsync(machine, phase, false, async (target, _, quoted, source, package) =>
        {
            var adapters = await source.InstallAdaptersAsync(target, quoted, keepAdapters, phase, ct);
            var home = await shell.RunAsync(target, "printf '%s' \"$HOME\"", null, ct);
            var stageDir = $"{home}/.cache/.assembly-staged-{package.Version}";
            phase($"Staging backend {package.Version} on {machine.Name}…");
            await shell.RunAsync(target, $"set -eu; find \"$HOME/.cache\" -maxdepth 1 -type d -name '.assembly-staged-*' ! -path {Quote(stageDir)} -exec rm -rf {{}} + 2>/dev/null || true; cd {quoted}; sh install.sh --stage {Quote(stageDir)}", null, ct);
            staged = new(package.Version, package.Commit, package.ServerSha256, stageDir, adapters);
        }, ct);
        return staged!;
    }

    /// <summary>Applies a previously staged remote backend release atomically and verifies the service startup receipt.</summary>
    internal async Task<RemoteReleaseReceipt> ApplyStagedAsync(SavedMachine machine, StagedRemoteRelease staged, Action<string> phase, CancellationToken ct, bool keepAdapters = false, string? wantProviders = null)
    {
        Validate(machine);
        var target = machine.Ssh;
        var quotedStage = Quote(staged.StageDirectory);
        var adapters = keepAdapters ? staged.Adapters with { Keep = true } : staged.Adapters;
        await WhenIdleAtAsync(target, staged.StageDirectory, phase, async () =>
        {
            phase("Installing and starting the staged backend…");
            var wantEnv = wantProviders is null ? "" : $"ASSEMBLY_WANT_PROVIDERS={Quote(wantProviders)} ";
            await shell.RunAsync(target, $"set -eu; cd {quotedStage}; {wantEnv}sh install.sh --from-stage {quotedStage} {Arguments(machine, adapters)}", null, ct);
        }, ct);
        phase("Verifying the service, database, and loopback listener…");
        var serverSha = await shell.RunAsync(target, ReceiptCommand(machine.Port), null, ct);
        if (serverSha != staged.ServerSha256) throw new CallFailed("Installed backend checksum does not match the package.", "install_mismatch");
        return new(staged.Version, staged.Commit);
    }

    /// <summary>Cleanly removes the systemd unit and Assembly runtime from a remote host, optionally deleting remote data.</summary>
    internal async Task UninstallRemoteHostAsync(SavedMachine machine, bool deleteData, CancellationToken ct)
    {
        if (!SafeTarget().IsMatch(machine.Ssh)) throw new CallFailed("The machine's SSH target is invalid.", "bad_args");
        var deleteFlags = deleteData
            ? "rm -rf \"$HOME/assembly-host\" \"$HOME/.config/assembly-host\" \"$HOME/.local/share/assembly\""
            : "rm -rf \"$HOME/assembly-host/bin\" \"$HOME/assembly-host/adapters\" \"$HOME/assembly-host/runtimes\" \"$HOME/assembly-host/before-update\" \"$HOME/assembly-host/before-update.kept\" \"$HOME/assembly-host/.made-by-assembly\" \"$HOME/assembly-host/serve/backend-manifest.json\" \"$HOME/.local/bin/assembly-remote-server\" \"$HOME/.local/bin/assembly-adapters\" \"$HOME/.cache/.assembly-staged-\"* \"$HOME/.cache/.assembly-install-\"*";
        var script =
            "set -eu; " +
            "systemctl --user stop assembly-host.service >/dev/null 2>&1 || true; " +
            "systemctl --user disable assembly-host.service >/dev/null 2>&1 || true; " +
            "systemctl --user stop assembly-remote.service >/dev/null 2>&1 || true; " +
            "systemctl --user disable assembly-remote.service >/dev/null 2>&1 || true; " +
            "rm -f \"$HOME/.config/systemd/user/assembly-host.service\" \"$HOME/.config/systemd/user/assembly-remote.service\"; " +
            "systemctl --user daemon-reload >/dev/null 2>&1 || true; " +
            deleteFlags;
        await shell.RunAsync(machine.Ssh, script, null, ct);
    }

    /// <summary>Probes raw SSH reachability with a bounded timeout without modifying remote files.</summary>
    internal async Task<bool> ProbeSshReachableAsync(SavedMachine machine, CancellationToken ct)
    {
        if (!SafeTarget().IsMatch(machine.Ssh)) return false;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await shell.RunAsync(machine.Ssh, "true", null, linked.Token);
            return true;
        }
        catch (CallFailed) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or TimeoutException) { return false; }
    }

    /// <summary>
    /// Updates what's behind on a machine whose backend is current, and leaves that backend's files alone. A new adapter
    /// needs the running host to restart; a CLI doesn't, since each session starts its own.
    /// </summary>
    internal Task UpdateToolsAsync(SavedMachine machine, ToolsBehind tools, Action<string> phase, CancellationToken ct, string? wantProviders = null) =>
        WithPackageAsync(machine, phase, true, (target, stage, quoted, source, _) => WhenIdleAsync(target, stage, phase, async () =>
        {
            if (await source.UpdateToolsAsync(target, quoted, tools, phase, ct) is not { } adapters) return;
            phase("Installing adapters and restarting the backend…");
            var wantEnv = wantProviders is null ? "" : $"ASSEMBLY_WANT_PROVIDERS={Quote(wantProviders)} ";
            try { await shell.RunAsync(target, $"set -eu; cd {quoted}; {wantEnv}sh install.sh --adapters {Arguments(machine, adapters)}", null, ct); }
            catch (CallFailed failed) { throw new CallFailed($"Adapters: {failed.Message}", failed.Reason); }
        }, ct), ct);

    private static string Arguments(SavedMachine machine, AdapterArguments adapters) =>
        $"{(adapters.Keep ? "--keep-adapters " : "")}{machine.Port.ToString(CultureInfo.InvariantCulture)} {Quote(adapters.Tag)} {Quote(adapters.ManifestSha256)}";

    // Everything that needs the signed package on the machine: the installer comes in it. The stage goes with the call.
    private async Task WithPackageAsync(SavedMachine machine, Action<string> phase, bool toolsOnly, Func<string, string, string, IRemotePackage, ReceivedPackage, Task> act, CancellationToken ct, bool resetUnrecognized = false)
    {
        Validate(machine);
        phase("Finding the signed release…");
        var source = await _packages.PrepareAsync(ct);
        var target = machine.Ssh;

        phase("Checking the remote operating system and download tools…");
        var platform = await shell.RunAsync(target, "printf '%s %s' \"$(uname -s)\" \"$(uname -m)\"", null, ct);
        if (platform != "Linux x86_64") throw new CallFailed($"Unsupported remote platform: {platform}", "unsupported_platform");
        await shell.RunAsync(target, RequireToolsCommand, null, ct);
        var home = await shell.RunAsync(target, "printf '%s' \"$HOME\"", null, ct);
        if (!home.StartsWith('/') || home == "/" || home.Contains('\n') || home.Contains('\r'))
            throw new CallFailed("Remote home directory is invalid.", "remote_invalid");
        phase("Checking what's on the remote machine…");
        var initialState = await shell.RunAsync(target, RemoteMachineCheck.Command(machine.Port), null, ct);
        if (!toolsOnly && resetUnrecognized)
        {
            // Refuse before wiping if a non-Assembly process holds the requested port.
            RemoteMachineCheck.RequirePortAvailable(initialState, machine);
            phase("Removing unrecognized ~/assembly-host installation…");
            await shell.RunAsync(target, ResetUnrecognizedCommand, null, ct);
            initialState = await shell.RunAsync(target, RemoteMachineCheck.Command(machine.Port), null, ct);
        }
        RemoteMachineCheck.Require(initialState, machine, toolsOnly);
        if (!toolsOnly) await shell.RunAsync(target, RemoteMachineCheck.Claim, null, ct);

        var stage = $"{home}/.cache/.assembly-install-{Guid.NewGuid():N}";
        var quoted = Quote(stage);
        try
        {
            await shell.RunAsync(target, $"install -d -m 700 {quoted}", null, ct);
            await act(target, stage, quoted, source, await source.ReceiveAsync(target, stage, phase, ct));
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20), time);
            await shell.RunAsync(target, CleanupCommand(stage), null, cleanup.Token);
        }
    }

    // Waits on the machine for running sessions to end, then acts. Nothing here stops one: install.sh checks again directly
    // before it stops anything and refuses, which comes back here to wait again. Cancelling terminates wait-idle cleanly.
    private async Task WhenIdleAsync(string target, string stage, Action<string> phase, Func<Task> act, CancellationToken ct) =>
        await WhenIdleCoreAsync(target, stage, phase, act, ct);

    private Task WhenIdleAtAsync(string target, string stage, Action<string> phase, Func<Task> act, CancellationToken ct) =>
        WhenIdleCoreAsync(target, stage, phase, act, ct);

    private async Task WhenIdleCoreAsync(string target, string stage, Action<string> phase, Func<Task> act, CancellationToken ct)
    {
        var quotedStage = Quote(stage);
        for (; ; )
        {
            try
            {
                await shell.RunAsync(target, WaitIdleCommand(quotedStage), _ => phase(WaitingWords), ct);
            }
            catch (OperationCanceledException)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10), time);
                try { await shell.RunAsync(target, CleanupWaitIdleCommand(stage), null, cleanup.Token); }
                catch (Exception error) when (error is CallFailed or OperationCanceledException or IOException) { }
                throw;
            }
            updateProgress?.Installing(target);
            try { await act(); return; }
            catch (CallFailed busy) when (busy.Reason == "remote_busy")
            {
                updateProgress?.ClearInstalling(target);
                phase(WaitingWords);
            }
        }
    }

    private static string WaitIdleCommand(string quotedStage) =>
        $"set -eu; cd {quotedStage}; sh {quotedStage}/install.sh --wait-idle & child=$!; printf '%s\\n' \"$child\" > wait-idle.pid; rc=0; wait \"$child\" || rc=$?; rm -f wait-idle.pid; exit \"$rc\"";

    private static string CleanupWaitIdleCommand(string stage) =>
        $"stage={Quote(stage)}; " +
        "if test -r \"$stage/wait-idle.pid\"; then " +
        "pid=$(cat \"$stage/wait-idle.pid\"); " +
        "case \"$pid\" in ''|*[!0-9]*) ;; *) " +
        $"if test -r \"/proc/$pid/cmdline\" && grep -aFq -- {Quote(stage + "/install.sh")} \"/proc/$pid/cmdline\" && grep -aFq -- \"--wait-idle\" \"/proc/$pid/cmdline\"; then " +
        "for child in $(awk -v p=\"$pid\" '$1==\"PPid:\" && $2==p { split(FILENAME,a,\"/\"); print a[3] }' /proc/[0-9]*/status 2>/dev/null || true); do kill -KILL \"$child\" 2>/dev/null || true; done; " +
        "kill -KILL \"$pid\" 2>/dev/null || true; " +
        "fi;; esac; " +
        "rm -f \"$stage/wait-idle.pid\"; fi; " +
        "rm -f \"$stage\"/.idle.* 2>/dev/null || true";

    internal const string WaitingWords = "Waiting for running sessions and open terminals to finish…";

    private const string RequireToolsCommand = "set -eu; PATH=$HOME/.local/bin:$PATH; for tool in python3 sha256sum systemctl install ss awk grep bash curl tar pidwait; do command -v \"$tool\" >/dev/null || { echo \"Missing remote install tool: $tool\" >&2; exit 1; }; done; python3 -c 'import ssl, tarfile, urllib.request, sys; sys.exit(0 if sys.version_info >= (3, 11) else 1)' || { echo 'Remote install requires Python 3.11 or newer with SSL support' >&2; exit 1; }";

    private static string ReceiptCommand(int port)
    {
        var value = port.ToString(CultureInfo.InvariantCulture);
        return "set -eu; systemctl --user is-active --quiet assembly-host.service; test -f \"$HOME/assembly-host/serve/assembly.db\"; " +
            $"listeners=$(ss -ltnH 'sport = :{value}'); test -n \"$listeners\"; printf '%s\\n' \"$listeners\" | awk '$4 != \"127.0.0.1:{value}\" {{ exit 1 }} END {{ if (NR == 0) exit 1 }}'; " +
            "sha256sum \"$HOME/assembly-host/bin/assembly-remote-server\" | awk '{print $1}'";
    }

    private static string CleanupCommand(string stage) =>
        CleanupWaitIdleCommand(stage) + "; " +
        $"if test -r \"$stage/download.pid\"; then pid=$(cat \"$stage/download.pid\"); case \"$pid\" in ''|*[!0-9]*) ;; *) if test -r \"/proc/$pid/cmdline\" && grep -aFq -- {Quote(stage + "/package.tar.gz")} \"/proc/$pid/cmdline\"; then kill -KILL \"$pid\" 2>/dev/null || true; fi;; esac; fi; find \"$stage\" -depth -delete 2>/dev/null || true";

    private static void Validate(SavedMachine machine)
    {
        if (!SafeTarget().IsMatch(machine.Ssh)) throw new CallFailed("The machine's SSH target is invalid.", "bad_args");
        if (machine.Port is <= 0 or > 65535) throw new CallFailed("The machine's port is invalid.", "bad_args");
        // The new install shares nothing with an old one, whose token file a machine saved earlier may still name. That
        // machine keeps connecting to what it reaches now, and this says what to change before it can have an install.
        if (machine.TokenFile != SavedMachine.InstalledTokenFile)
            throw new CallFailed($"{machine.Name} is saved with the token file {machine.TokenFile}, and an install only uses its own, {SavedMachine.InstalledTokenFile}, so nothing was changed. Clear the token file in Settings and install again.", "token_file_not_ours");
    }

    internal static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    [GeneratedRegex(@"^[A-Za-z0-9_.@][A-Za-z0-9_.@:-]*$")]
    internal static partial Regex SafeTarget();
}
