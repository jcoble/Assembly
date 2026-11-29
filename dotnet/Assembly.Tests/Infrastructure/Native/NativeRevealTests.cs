using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Assembly.Application.Common.Calls;
using Assembly.Desktop.Serve;
using Assembly.Infrastructure.Common.Processes;
using Assembly.Infrastructure.Native;
using Assembly.Tests.Features.Chat.Sessions;

namespace Assembly.Tests.Infrastructure.Native;

public sealed class NativeRevealTests
{
    [Fact]
    public async Task Refuses_non_owner_and_propagates_cancellation_before_touching_disk_or_launcher()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-reveal-owner-");
        try
        {
            var file = Path.Combine(temp.FullName, "sample.txt");
            await File.WriteAllTextAsync(file, "hello");
            var launched = 0;
            var feature = new NativeFeature(
                TimeProvider.System,
                run: (_, _) => { launched++; return Task.CompletedTask; },
                display: () => ":99",
                isMacOs: () => false,
                isLinux: () => true);

            var forbidden = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.RevealInFinderAsync(new(file), new(default, "t", Peer: new PhonePeer("p1"))));
            Assert.Equal("forbidden", forbidden.Reason);

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                feature.RevealInFinderAsync(new(file), new(cancelled.Token, "t", Peer: new OwnerPeer())));
            Assert.Equal(0, launched);

            var result = await feature.RevealInFinderAsync(new(file), new(default, "t", Peer: new OwnerPeer()));
            Assert.True(result.Revealed);
            Assert.Equal(file, result.Path);
            Assert.Equal(1, launched);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Rejects_traversal_relative_remote_and_missing_paths_without_launching()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-reveal-validate-");
        try
        {
            var file = Path.Combine(temp.FullName, "file.txt");
            await File.WriteAllTextAsync(file, "content");
            var launched = 0;
            var feature = new NativeFeature(
                TimeProvider.System,
                run: (_, _) => { launched++; return Task.CompletedTask; },
                display: () => ":99",
                isMacOs: () => false,
                isLinux: () => true);

            var owner = new CallContext(default, "t", Peer: new OwnerPeer());
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.RevealInFinderAsync(new(""), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.RevealInFinderAsync(new("   "), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.RevealInFinderAsync(new("relative/path.txt"), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.RevealInFinderAsync(new(temp.FullName + "/../etc/passwd"), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.RevealInFinderAsync(new(temp.FullName + "/./file.txt"), owner));
            await Assert.ThrowsAsync<CallBadArguments>(() => feature.RevealInFinderAsync(new(file + "\0bad"), owner));

            var remoteMachine = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.RevealInFinderAsync(new(file, "workbox-test"), owner));
            Assert.Equal("remote_path", remoteMachine.Reason);

            var remoteUri = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.RevealInFinderAsync(new("assembly-remote://workbox-test/home/user/repo"), owner));
            Assert.Equal("remote_path", remoteUri.Reason);

            var missing = await Assert.ThrowsAsync<CallFailed>(() =>
                feature.RevealInFinderAsync(new(Path.Combine(temp.FullName, "does-not-exist.txt")), owner));
            Assert.Equal("not_found", missing.Reason);

            Assert.Equal(0, launched);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Builds_macos_and_linux_commands_for_files_and_directories_and_refuses_headless_linux()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-reveal-os-");
        try
        {
            var file = Path.Combine(temp.FullName, "notes.md");
            await File.WriteAllTextAsync(file, "hi");
            var owner = new CallContext(default, "t", Peer: new OwnerPeer());

            var macCommands = new List<RevealCommand>();
            var mac = new NativeFeature(
                TimeProvider.System,
                run: (cmd, _) => { macCommands.Add(cmd); return Task.CompletedTask; },
                isMacOs: () => true,
                isLinux: () => false);

            await mac.RevealInFinderAsync(new(file), owner);
            await mac.RevealInFinderAsync(new(temp.FullName), owner);
            Assert.Equal("/usr/bin/open", macCommands[0].FileName);
            Assert.Equal(["-R", file], macCommands[0].Arguments);
            Assert.Equal("/usr/bin/open", macCommands[1].FileName);
            Assert.Equal(["-R", temp.FullName], macCommands[1].Arguments);

            var linuxCommands = new List<RevealCommand>();
            var linux = new NativeFeature(
                TimeProvider.System,
                run: (cmd, _) => { linuxCommands.Add(cmd); return Task.CompletedTask; },
                display: () => ":99",
                isMacOs: () => false,
                isLinux: () => true);

            await linux.RevealInFinderAsync(new(file), owner);
            await linux.RevealInFinderAsync(new(temp.FullName), owner);
            Assert.Equal("xdg-open", linuxCommands[0].FileName);
            Assert.Equal([temp.FullName], linuxCommands[0].Arguments);
            Assert.Equal("xdg-open", linuxCommands[1].FileName);
            Assert.Equal([temp.FullName], linuxCommands[1].Arguments);

            var headless = new NativeFeature(
                TimeProvider.System,
                run: (_, _) => Task.CompletedTask,
                display: () => null,
                isMacOs: () => false,
                isLinux: () => true);

            var noDisplay = await Assert.ThrowsAsync<CallFailed>(() => headless.RevealInFinderAsync(new(file), owner));
            Assert.Equal("no_display", noDisplay.Reason);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HostReveal_terminates_process_group_on_cancellation_and_timeout_and_reports_missing_launcher()
    {
        var temp = Directory.CreateTempSubdirectory("assembly-reveal-proc-");
        try
        {
            var pidFile = Path.Combine(temp.FullName, "child.pid");
            using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            var sleepCmd = new RevealCommand(
                "/bin/sh",
                ["-c", $"echo $$ > \"{pidFile}\"; exec /bin/sleep 30"],
                temp.FullName);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                HostReveal.RunAsync(sleepCmd, TimeProvider.System, cancelCts.Token, TimeSpan.FromSeconds(5)));

            if (File.Exists(pidFile) && int.TryParse((await File.ReadAllTextAsync(pidFile)).Trim(), out var cancelledPid))
                Assert.False(ProcessGroup.Listed(cancelledPid));

            var timeoutPidFile = Path.Combine(temp.FullName, "timeout.pid");
            var timeoutCmd = new RevealCommand(
                "/bin/sh",
                ["-c", $"echo $$ > \"{timeoutPidFile}\"; exec /bin/sleep 30"],
                temp.FullName);

            var timedOut = await Assert.ThrowsAsync<CallFailed>(() =>
                HostReveal.RunAsync(timeoutCmd, TimeProvider.System, CancellationToken.None, TimeSpan.FromMilliseconds(250)));
            Assert.Equal("timeout", timedOut.Reason);

            if (File.Exists(timeoutPidFile) && int.TryParse((await File.ReadAllTextAsync(timeoutPidFile)).Trim(), out var timeoutPid))
                Assert.False(ProcessGroup.Listed(timeoutPid));

            var missingCmd = new RevealCommand("assembly-nonexistent-launcher-xyz", [temp.FullName], temp.FullName);
            var missing = await Assert.ThrowsAsync<CallFailed>(() =>
                HostReveal.RunAsync(missingCmd, TimeProvider.System, CancellationToken.None, TimeSpan.FromSeconds(5)));
            Assert.Equal("launcher_missing", missing.Reason);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Real_DesktopBackend_socket_registers_native_revealInFinder_and_refuses_remote_and_traversal()
    {
        var home = Directory.CreateTempSubdirectory("assembly-reveal-socket-").FullName;
        try
        {
            await using var backend = await DesktopBackend.StartAsync(home, "reveal-token", 0, new FakeLauncher(), TextWriter.Null);
            using var socket = new ClientWebSocket();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(new Uri($"ws://{backend.Address.Authority}/socket"), timeout.Token);
            await Send(socket, new { t = "hello", protocol = 1, token = "reveal-token" });
            Assert.Equal("welcome", (await Read(socket)).GetProperty("t").GetString());

            await Send(socket, new { t = "call", id = 1, feature = "native", method = "revealInFinder", args = new { path = "/tmp/../etc/passwd" } });
            var traversal = await Read(socket);
            Assert.Equal("error", traversal.GetProperty("t").GetString());
            Assert.Equal("bad_args", traversal.GetProperty("code").GetString());

            await Send(socket, new { t = "call", id = 2, feature = "native", method = "revealInFinder", args = new { path = home, machine = "workbox-test" } });
            var remote = await Read(socket);
            Assert.Equal("error", remote.GetProperty("t").GetString());
            Assert.Equal("remote_path", remote.GetProperty("code").GetString());

            await Send(socket, new { t = "call", id = 3, feature = "native", method = "revealInFinder", args = new { path = Path.Combine(home, "missing-file.txt") } });
            var missing = await Read(socket);
            Assert.Equal("error", missing.GetProperty("t").GetString());
            Assert.Equal("not_found", missing.GetProperty("code").GetString());
            socket.Abort();
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    private static Task Send(ClientWebSocket socket, object value) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonElement> Read(ClientWebSocket socket)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), stop.Token);
            output.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(output.ToArray());
        return json.RootElement.Clone();
    }
}
