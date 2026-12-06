using Assembly.Infrastructure.Remote;

namespace Assembly.Tests.Infrastructure.Remote.Forwarding;

public sealed class RemoteReverseTunnelTests : IDisposable
{
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(10);
    private readonly string _work = Directory.CreateTempSubdirectory("assembly-rev-tunnel-").FullName;

    [Fact]
    public async Task Waits_for_both_interactive_session_and_allocated_port_and_rotates_on_reconnect()
    {
        var stateFile = Path.Combine(_work, "starts");
        var gateFile = Path.Combine(_work, "release-first");
        var script = Path.Combine(_work, "fake-ssh.sh");
        // Emulates real OpenSSH -R 0 stderr ordering:
        // "debug1: Entering interactive session." arrives BEFORE "Allocated port <N> for remote forward to ...".
        // First run allocates 41234 and exits when gateFile appears; second run allocates 49876 and stays open.
        File.WriteAllText(script, $$"""
            #!/usr/bin/env bash
            set -eu
            count=0
            if [ -f "{{stateFile}}" ]; then count=$(cat "{{stateFile}}"); fi
            count=$((count + 1))
            printf '%s\n' "$count" > "{{stateFile}}"
            echo "debug1: Entering interactive session." >&2
            sleep 0.1
            if [ "$count" -eq 1 ]; then
              echo "Allocated port 41234 for remote forward to 127.0.0.1:19999" >&2
              while [ ! -f "{{gateFile}}" ]; do sleep 0.05; done
              exit 255
            else
              echo "Allocated port 49876 for remote forward to 127.0.0.1:19999" >&2
              sleep 30
            fi
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var firstReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exitedOnce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rotatedReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenPorts = new List<int>();
        var log = new StringWriter();

        await using var tunnel = RemoteTunnel.Wrapped(["bash", script], log, restart: true, expectReversePort: true);
        tunnel.ReverseForwarding += port =>
        {
            lock (seenPorts) seenPorts.Add(port);
            if (!firstReady.Task.IsCompleted) firstReady.TrySetResult(port);
            else rotatedReady.TrySetResult(port);
        };
        tunnel.Exited += () => exitedOnce.TrySetResult();

        var initialPort = await tunnel.ReverseForwardReady.WaitAsync(Bounded);
        Assert.Equal(41234, initialPort);
        Assert.Equal(41234, await firstReady.Task.WaitAsync(Bounded));
        Assert.Equal(41234, tunnel.ReversePort);

        // Trigger the first fake ssh process to exit; supervisor clears ReversePort, raises Exited, and rotates to 49876.
        File.WriteAllText(gateFile, "go");
        await exitedOnce.Task.WaitAsync(Bounded);
        tunnel.TryNow();

        var secondPort = await rotatedReady.Task.WaitAsync(Bounded);
        Assert.Equal(49876, secondPort);
        Assert.Equal(49876, tunnel.ReversePort);
        Assert.Equal([41234, 49876], seenPorts);
    }

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { }
    }
}
