using Assembly.Application.Common.Calls;
using Assembly.Application.Common.Machines;
using Assembly.Application.Features.Preferences;
using Assembly.Infrastructure.Persistence;
using Assembly.Infrastructure.Remote;
using Assembly.Infrastructure.Remote.Forwarding;
using Assembly.Infrastructure.Topics;

namespace Assembly.Tests.Infrastructure.Remote.Forwarding;

public sealed class UsProxyCoordinatorTests : IDisposable
{
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(10);
    private readonly string _work = Directory.CreateTempSubdirectory("assembly-usproxy-coord-").FullName;

    [Fact]
    public async Task Failed_mode_switch_does_not_persist_or_teardown_working_lease_and_shutdown_clears_with_live_token()
    {
        using var db = AppDatabase.Open(Path.Combine(_work, "assembly.db"), TimeProvider.System, new Topics());
        var preferences = new PreferenceStore(db);
        var script = WriteFakeReverseSshScript(43101);
        var clearedCalls = new List<(string Machine, string Provider, bool TokenWasCancelled)>();

        var coordinator = new UsProxyCoordinator(
            localMachine: "local-desktop",
            preferences: preferences,
            connections: null,
            db: null,
            forward: null,
            log: TextWriter.Null,
            probeTailscale: (_, _) => Task.FromResult(new TailscaleProbe(false, false, null, null, null, false, null)),
            createReverseTunnel: (_, _, log) => RemoteTunnel.Wrapped(["bash", script], log, restart: false, expectReversePort: true),
            resolveRemote: (machine, _) => new UsProxyCoordinator.ResolvedRemote(
                machine,
                machine,
                new SavedMachine(machine, machine),
                Connected: true),
            pushRemoteLease: (_, provider, _, mode, _, _) =>
                Task.FromResult(new ProxyLeaseReply(provider, Active: true, mode, Reachable: true)),
            clearRemoteLease: (machine, provider, ct) =>
            {
                clearedCalls.Add((machine, provider, ct.IsCancellationRequested));
                return Task.CompletedTask;
            });

        // Bug 4 (from off): failed tailscale enable must NOT persist "tailscale" in PreferenceStore.
        var initialFail = await Assert.ThrowsAsync<CallFailed>(() =>
            coordinator.SaveModeAsync("workbox-test", "muse", "tailscale", CancellationToken.None));
        Assert.Equal("us_proxy_unavailable", initialFail.Reason);
        Assert.Equal("off", (await coordinator.GetStatusAsync("workbox-test", "muse", CancellationToken.None)).Mode);
        Assert.Empty(coordinator.ReadSavedProvidersForMachineLocked("workbox-test"));

        // Enable SSH successfully.
        var sshStatus = await coordinator.SaveModeAsync("workbox-test", "muse", "ssh", CancellationToken.None);
        Assert.True(sshStatus.Active);
        Assert.Equal("ssh", sshStatus.Mode);
        Assert.Equal("ssh", sshStatus.ActiveTransport);

        // Bug 4 (from working ssh): failed switch to tailscale must preserve BOTH saved "ssh" AND the active SSH lease.
        var switchFail = await Assert.ThrowsAsync<CallFailed>(() =>
            coordinator.SaveModeAsync("workbox-test", "muse", "tailscale", CancellationToken.None));
        Assert.Equal("us_proxy_unavailable", switchFail.Reason);
        var afterFailedSwitch = await coordinator.GetStatusAsync("workbox-test", "muse", CancellationToken.None);
        Assert.Equal("ssh", afterFailedSwitch.Mode);
        Assert.True(afterFailedSwitch.Active);
        Assert.Equal("ssh", afterFailedSwitch.ActiveTransport);

        // Bug 2: DisposeAsync must clear remote lease with a NON-cancelled token (independent bounded deadline).
        await coordinator.DisposeAsync();
        Assert.Contains(clearedCalls, call => call.Machine == "workbox-test" && call.Provider == "muse" && !call.TokenWasCancelled);
    }

    [Fact]
    public async Task Nested_preference_storage_prevents_colon_machine_id_prefix_collision()
    {
        using var db = AppDatabase.Open(Path.Combine(_work, "colon.db"), TimeProvider.System, new Topics());
        var preferences = new PreferenceStore(db);
        var script = WriteFakeReverseSshScript(43102);

        await using var coordinator = new UsProxyCoordinator(
            localMachine: "local-desktop",
            preferences: preferences,
            connections: null,
            db: null,
            forward: null,
            log: TextWriter.Null,
            probeTailscale: (_, _) => Task.FromResult(new TailscaleProbe(false, false, null, null, null, false, null)),
            createReverseTunnel: (_, _, log) => RemoteTunnel.Wrapped(["bash", script], log, restart: false, expectReversePort: true),
            resolveRemote: (machine, _) => new UsProxyCoordinator.ResolvedRemote(
                machine,
                machine,
                new SavedMachine(machine, machine),
                Connected: true),
            pushRemoteLease: (_, provider, _, mode, _, _) =>
                Task.FromResult(new ProxyLeaseReply(provider, Active: true, mode, Reachable: true)),
            clearRemoteLease: (_, _, _) => Task.CompletedTask);

        // Bug 3: saving for "box:2" must NEVER match or leak into machine "box".
        await coordinator.SaveModeAsync("box:2", "muse", "ssh", CancellationToken.None);

        Assert.Empty(coordinator.ReadSavedProvidersForMachineLocked("box"));
        Assert.Equal([("muse", "ssh")], coordinator.ReadSavedProvidersForMachineLocked("box:2"));
        var boxStatus = await coordinator.GetStatusAsync("box", "muse", CancellationToken.None);
        Assert.Equal("off", boxStatus.Mode);
        Assert.False(boxStatus.Active);
    }

    [Fact]
    public async Task Reconciles_remote_lease_when_reverse_ssh_tunnel_rotates_during_initial_push()
    {
        using var db = AppDatabase.Open(Path.Combine(_work, "rotate.db"), TimeProvider.System, new Topics());
        var preferences = new PreferenceStore(db);
        var stateFile = Path.Combine(_work, "rot-starts");
        var gateFile = Path.Combine(_work, "rot-gate");
        var script = Path.Combine(_work, "fake-rotate-ssh.sh");
        File.WriteAllText(script, $$"""
            #!/usr/bin/env bash
            set -eu
            count=0
            if [ -f "{{stateFile}}" ]; then count=$(cat "{{stateFile}}"); fi
            count=$((count + 1))
            printf '%s\n' "$count" > "{{stateFile}}"
            echo "debug1: Entering interactive session." >&2
            if [ "$count" -eq 1 ]; then
              echo "Allocated port 44111 for remote forward to 127.0.0.1:19999" >&2
              while [ ! -f "{{gateFile}}" ]; do sleep 0.02; done
              exit 255
            else
              echo "Allocated port 44222 for remote forward to 127.0.0.1:19999" >&2
              sleep 30
            fi
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        RemoteTunnel? createdTunnel = null;
        var rotatedToSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pushedUrls = new List<string>();
        var firstPushObserved = 0;

        await using var coordinator = new UsProxyCoordinator(
            localMachine: "local-desktop",
            preferences: preferences,
            connections: null,
            db: null,
            forward: null,
            log: TextWriter.Null,
            probeTailscale: (_, _) => Task.FromResult(new TailscaleProbe(false, false, null, null, null, false, null)),
            createReverseTunnel: (_, _, log) =>
            {
                createdTunnel = RemoteTunnel.Wrapped(["bash", script], log, restart: true, expectReversePort: true);
                createdTunnel.Exited += () => createdTunnel.TryNow();
                createdTunnel.ReverseForwarding += port =>
                {
                    if (port == 44222) rotatedToSecond.TrySetResult();
                };
                return createdTunnel;
            },
            resolveRemote: (machine, _) => new UsProxyCoordinator.ResolvedRemote(
                machine,
                machine,
                new SavedMachine(machine, machine),
                Connected: true),
            pushRemoteLease: async (_, provider, proxyUrl, mode, _, ct) =>
            {
                lock (pushedUrls) pushedUrls.Add(proxyUrl);
                if (Interlocked.Increment(ref firstPushObserved) == 1)
                {
                    // Force the SSH tunnel to exit and rotate to 44222 WHILE the first push is still in flight.
                    File.WriteAllText(gateFile, "rotate");
                    await rotatedToSecond.Task.WaitAsync(Bounded, ct);
                }
                return new ProxyLeaseReply(provider, Active: true, mode, Reachable: true);
            },
            clearRemoteLease: (_, _, _) => Task.CompletedTask);

        // Bug 1: coordinator reconciles the rotation during setup so remote ends up with port 44222, never stale 44111.
        var status = await coordinator.SaveModeAsync("workbox-test", "muse", "ssh", CancellationToken.None);
        Assert.True(status.Active);
        Assert.Equal("ssh", status.ActiveTransport);
        lock (pushedUrls)
        {
            Assert.Contains(pushedUrls, url => url.EndsWith("@127.0.0.1:44111", StringComparison.Ordinal));
            Assert.EndsWith("@127.0.0.1:44222", pushedUrls[^1], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SaveModeAsync_failed_replacement_restores_previous_remote_lease_instead_of_clearing()
    {
        using var db = AppDatabase.Open(Path.Combine(_work, "assembly-rollback.db"), TimeProvider.System, new Topics());
        var preferences = new PreferenceStore(db);
        var stableScript = WriteFakeReverseSshScript(45111);
        var dropGate = Path.Combine(_work, "drop.gate");
        var droppingScript = Path.Combine(_work, "fake-ssh-drop.sh");
        File.WriteAllText(droppingScript, $$"""
            #!/usr/bin/env bash
            set -eu
            echo "debug1: Entering interactive session." >&2
            echo "Allocated port 45222 for remote forward to 127.0.0.1:19999" >&2
            while [ ! -f "{{dropGate}}" ]; do sleep 0.02; done
            exit 1
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(droppingScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var tunnelIndex = 0;
        var pushedUrls = new List<string>();
        var clearCalls = 0;
        var dropExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var coordinator = new UsProxyCoordinator(
            localMachine: "local-desktop",
            preferences: preferences,
            connections: null,
            db: null,
            forward: null,
            log: TextWriter.Null,
            probeTailscale: (_, _) => Task.FromResult(new TailscaleProbe(false, false, null, null, null, false, null)),
            createReverseTunnel: (_, _, log) =>
            {
                if (Interlocked.Increment(ref tunnelIndex) == 1)
                    return RemoteTunnel.Wrapped(["bash", stableScript], log, restart: false, expectReversePort: true);
                var dropping = RemoteTunnel.Wrapped(["bash", droppingScript], log, restart: false, expectReversePort: true);
                dropping.Exited += () => dropExited.TrySetResult();
                return dropping;
            },
            resolveRemote: (machine, _) => new UsProxyCoordinator.ResolvedRemote(
                machine,
                machine,
                new SavedMachine(machine, machine),
                Connected: true),
            pushRemoteLease: async (_, provider, proxyUrl, mode, _, ct) =>
            {
                lock (pushedUrls) pushedUrls.Add(proxyUrl);
                if (proxyUrl.EndsWith("@127.0.0.1:45222", StringComparison.Ordinal))
                {
                    File.WriteAllText(dropGate, "drop");
                    await dropExited.Task.WaitAsync(Bounded, ct);
                }
                return new ProxyLeaseReply(provider, Active: true, mode, Reachable: true);
            },
            clearRemoteLease: (_, _, _) =>
            {
                Interlocked.Increment(ref clearCalls);
                return Task.CompletedTask;
            });

        var initial = await coordinator.SaveModeAsync("workbox-test", "muse", "ssh", CancellationToken.None);
        Assert.True(initial.Active);

        // Switching to "auto" (which falls back to SSH and fails after initial lease push) must restore 45111, not clear.
        var err = await Assert.ThrowsAsync<CallFailed>(
            () => coordinator.SaveModeAsync("workbox-test", "muse", "auto", CancellationToken.None));
        Assert.Equal("us_proxy_unavailable", err.Reason);
        Assert.Equal(0, Volatile.Read(ref clearCalls));
        lock (pushedUrls)
        {
            Assert.Contains(pushedUrls, url => url.EndsWith("@127.0.0.1:45222", StringComparison.Ordinal));
            Assert.EndsWith("@127.0.0.1:45111", pushedUrls[^1], StringComparison.Ordinal);
        }

        var statusAfter = await coordinator.GetStatusAsync("workbox-test", "muse", CancellationToken.None);
        Assert.True(statusAfter.Active);
        Assert.Equal("ssh", statusAfter.Mode);
        Assert.Equal("ssh", statusAfter.ActiveTransport);
    }

    private string WriteFakeReverseSshScript(int port)
    {
        var path = Path.Combine(_work, $"fake-ssh-{port}.sh");
        File.WriteAllText(path, $$"""
            #!/usr/bin/env bash
            set -eu
            echo "debug1: Entering interactive session." >&2
            echo "Allocated port {{port}} for remote forward to 127.0.0.1:19999" >&2
            sleep 30
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { }
    }
}
